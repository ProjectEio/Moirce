using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Moirce.Windows;

namespace Moirce.Desktop;

public sealed record WindowLaunchOptions(nint WindowHandle = 0, string? ExecutablePath = null,
    IReadOnlyList<string>? Arguments = null, string? WorkingDirectory = null);
public sealed record NativeWindowInfo(nint Handle, int ProcessId, string Title, string ClassName, int ClientWidth, int ClientHeight);
public interface INativeWindowExtension { nint WindowHandle { get; } bool OwnsProcess { get; } }

/// <summary>Attach or launch on the normal desktop, including MuMu. Attaching never owns the emulator process.</summary>
public sealed class WindowBackend : IGameBackend<WindowLaunchOptions>
{
    public static IReadOnlyList<NativeWindowInfo> ListWindows()
    {
        var result = new List<NativeWindowInfo>();
        EnumWindows((window, _) =>
        {
            if (!WindowNative.IsWindowVisible(window)) return true;
            WindowNative.GetWindowThreadProcessId(window, out uint pid);
            if (!WindowNative.GetClientRect(window, out var rectangle) || rectangle.Right < 1 || rectangle.Bottom < 1) return true;
            var title = new StringBuilder(512); var name = new StringBuilder(256);
            GetWindowText(window, title, title.Capacity); GetClassName(window, name, name.Capacity);
            result.Add(new(window, (int)pid, title.ToString(), name.ToString(), rectangle.Right, rectangle.Bottom)); return true;
        }, 0);
        return result;
    }
    public async ValueTask<IGameSession> LaunchAsync(WindowLaunchOptions? launch = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (launch.WindowHandle != 0 && launch.ExecutablePath != null) throw new ArgumentException("Specify an existing HWND or an executable, not both.");
        OwnedProcess? process = null;
        try
        {
            nint window = launch.WindowHandle;
            if (window == 0)
            {
                if (launch.ExecutablePath == null || !File.Exists(launch.ExecutablePath)) throw new FileNotFoundException("Specify an existing HWND or executable.");
                process = new OwnedProcess(Path.GetFullPath(launch.ExecutablePath), launch.Arguments ?? [], WindowNative.InputDesktopName(), launch.WorkingDirectory);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(30));
                while (window == 0)
                {
                    window = ListWindows().Where(w => w.ProcessId == process.Id).OrderByDescending(w => (long)w.ClientWidth * w.ClientHeight).FirstOrDefault()?.Handle ?? 0;
                    if (window == 0) await Task.Delay(25, timeout.Token).ConfigureAwait(false);
                }
            }
            if (!WindowNative.IsWindow(window)) throw new ArgumentException("The selected HWND no longer exists.");
            uint thread = WindowNative.GetWindowThreadProcessId(window, out _);
            if (WindowNative.ObjectName(WindowNative.GetThreadDesktop(thread)) != WindowNative.InputDesktopName())
                throw new CapabilityUnavailableException("WindowBackend attaches to the current desktop; use DesktopBackend for an isolated desktop.");
            return new WindowSession(window, process);
        }
        catch { process?.Dispose(); throw; }
    }
    [DllImport("user32")] private static extern bool EnumWindows(WindowNative.EnumWindow callback, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int capacity);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder text, int capacity);
}

internal sealed class WindowSession(nint window, OwnedProcess? process) : IGameSession, INativeWindowExtension
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim inputGate = new(1, 1);
    private readonly WindowInput input = new();
    private readonly string desktopName = WindowNative.ObjectName(WindowNative.GetThreadDesktop(WindowNative.GetWindowThreadProcessId(window, out _)));
    private readonly VideoWindowSet windows = new();
    private readonly WgcCaptureHost capture = new();
    private int streaming;
    private bool disposed;
    private nint previousForeground;
    public nint WindowHandle => window;
    public bool OwnsProcess => process != null;
    public PresentationMode Presentation { get; private set; } = PresentationMode.Foreground;
    public SessionCapabilities Capabilities { get; } = new(true, true, false, true, true, true, true,
        "Normal desktop window: Foreground activates it; Background sends it behind other windows without minimizing.",
        ["Minimized/protected windows may not produce WGC frames.", "Background messages depend on the application's input implementation.",
         "Native embedding requires compatible DPI awareness and restores the source on close."]);
    public ValueTask<GameFrame> CaptureFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return capture.CaptureAsync(window, cancellationToken);
    }
    public async IAsyncEnumerable<GameFrame> StreamFramesAsync(int framesPerSecond = 60, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await using var lease = await capture.AcquireAsync(linked.Token).ConfigureAwait(false);
        await foreach (var frame in VideoWindow.CaptureFrames(CaptureFrameAsync, framesPerSecond, linked.Token).ConfigureAwait(false)) yield return frame;
    }
    public async IAsyncEnumerable<VideoPacket> StreamVideoAsync(VideoOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Interlocked.Exchange(ref streaming, 1) != 0) throw new InvalidOperationException("One encoded stream is allowed per session.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        try
        {
            await using var lease = await capture.AcquireAsync(linked.Token).ConfigureAwait(false);
            await foreach (var packet in GpuVideoEncoder.StreamAsync(CaptureFrameAsync, options ?? new(), linked.Token).ConfigureAwait(false)) yield return packet;
        }
        finally { Volatile.Write(ref streaming, 0); }
    }
    public ValueTask<IVideoWindow> CreateVideoWindowAsync(VideoWindowOptions? options = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this); options ??= new();
        if (options.Mode == VideoWindowMode.EmbedNativeWindow) capture.Invalidate();
        return windows.AddAsync(() => VideoWindow.CreateAsync(token => StreamFramesAsync(options.FramesPerSecond, token), options, window, lifetime.Token, cancellationToken,
            options.Mode == VideoWindowMode.EmbedNativeWindow ? capture.Invalidate : null));
    }
    public async ValueTask SendInputAsync(GameInput operation, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { input.Send(window, operation, Presentation == PresentationMode.Foreground && WindowNative.GetForegroundWindow() == window, desktopName); }
        finally { inputGate.Release(); }
    }
    public async ValueTask SetPresentationAsync(PresentationMode mode, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (mode == PresentationMode.Background)
            {
                input.Release(window, desktopName);
                WindowNative.Check(WindowNative.SetWindowPos(window, 1, 0, 0, 0, 0, 0x0013));
                if (WindowNative.GetForegroundWindow() == window && previousForeground != 0 && previousForeground != window)
                    WindowNative.SetForegroundWindow(previousForeground);
            }
            else
            {
                if (WindowNative.GetForegroundWindow() != window) previousForeground = WindowNative.GetForegroundWindow();
                WindowNative.SetForegroundWindow(window);
            }
            Presentation = mode;
        }
        finally { inputGate.Release(); }
    }
    public TExtension? GetExtension<TExtension>() where TExtension : class => this as TExtension;
    public ValueTask<IVideoStream> StartVideoAsync(VideoOptions? options = null, CancellationToken cancellationToken = default) =>
        VideoStream.StartAsync(this, options, cancellationToken, lifetime.Token);
    public async ValueTask DisposeAsync()
    {
        if (disposed) return; disposed = true; lifetime.Cancel();
        try { await windows.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            try { await capture.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try { input.Release(window, desktopName); }
                finally
                {
                    process?.Dispose();
                    if (previousForeground != 0 && previousForeground != window) WindowNative.SetForegroundWindow(previousForeground);
                    lifetime.Dispose();
                }
            }
        }
    }
}
