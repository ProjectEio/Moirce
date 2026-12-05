using System.Globalization;
using Moirce;
using Moirce.Android;
using Moirce.Desktop;
using Moirce.WebView;

if (args is ["windows"])
{
    foreach (var window in WindowBackend.ListWindows())
        Console.WriteLine($"0x{window.Handle:X}  PID={window.ProcessId}  {window.ClientWidth}x{window.ClientHeight}  {window.Title}");
    return;
}

// Optional prefix: preview (GPU display) or embed (native HWND). Close the window or press Ctrl+C to stop.
VideoWindowMode? displayMode = args.FirstOrDefault() switch
{
    "preview" => VideoWindowMode.GpuPreview,
    "embed" => VideoWindowMode.EmbedNativeWindow,
    _ => null
};
if (displayMode != null) args = args[1..];
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    await using IGameSession session = args switch
    {
        ["desktop", var path, .. var gameArguments] => await new DesktopBackend().LaunchAsync(new(path, gameArguments), stop.Token),
        ["window", var handle] => await new WindowBackend().LaunchAsync(new(WindowHandle: ParseHandle(handle)), stop.Token),
        ["android"] => await new AndroidBackend().LaunchAsync(cancellationToken: stop.Token),
        ["android", var serial] => await new AndroidBackend().LaunchAsync(new(serial), stop.Token),
        ["android", var serial, var package] => await new AndroidBackend().LaunchAsync(new(serial, package), stop.Token),
        ["web", var address] => await new WebViewBackend().LaunchAsync(new(new Uri(address)), stop.Token),
        [] or ["web"] => await new WebViewBackend().LaunchAsync(new(Html: "<body style='background:#163040;color:white'><h1>Moirce</h1><input placeholder='Game input'></body>"), stop.Token),
        _ => throw new ArgumentException("Usage: windows | [preview|embed] web [URL] | desktop EXE [ARGS...] | window HWND | android [SERIAL [PACKAGE]]")
    };
    Console.WriteLine(session.Capabilities.PresentationSemantics);
    using (GameFrame frame = await session.CaptureFrameAsync(stop.Token))
    {
        Console.WriteLine($"One GPU frame: {frame.Width}x{frame.Height}, {frame.Format}, subresource {frame.SubresourceIndex}");
        // Borrow frame.Texture/Device for GPU work. Wait for that work to finish before disposing frame.
    }

    await using IVideoWindow? display = displayMode is { } mode
        ? await session.CreateVideoWindowAsync(new(Mode: mode, Title: "Moirce sample"), stop.Token)
        : null;

    // The encoded stream is independent of the display. Start and stop it twice.
    for (int round = 1; round <= 2; round++)
    {
        await using var video = await session.StartVideoAsync(cancellationToken: stop.Token);
        int count = 0;
        await foreach (VideoPacket packet in video.ReadPacketsAsync(stop.Token))
        {
            Console.WriteLine($"Stream {round}: {packet.Data.Length} bytes, key={packet.IsKeyFrame}, pts={packet.Timestamp.TotalMilliseconds:F1} ms");
            if (++count == 5) break;
        }
        await video.StopAsync();
    }
    if (display != null)
    {
        Console.WriteLine("Display remains active. Close its window or press Ctrl+C to stop.");
        await display.Completion.WaitAsync(stop.Token);
    }
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

static nint ParseHandle(string text) => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
    ? (nint)long.Parse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
    : (nint)long.Parse(text, CultureInfo.InvariantCulture);
