using System.Runtime.CompilerServices;
using Moirce.Windows;

namespace Moirce.Desktop;

public sealed record DesktopLaunchOptions(string ExecutablePath, IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectory = null, TimeSpan? WindowTimeout = null, bool CaptureRenderedClient = false);

public interface IIsolatedDesktopExtension
{
    string DesktopName { get; }
    string OriginalDesktopName { get; }
    nint WindowHandle { get; }
    int ProcessId { get; }
    ValueTask<nuint> SendWindowMessageAsync(uint message, nuint wparam = 0, nint lparam = 0,
        CancellationToken cancellationToken = default);
}

public sealed class DesktopBackend : IGameBackend<DesktopLaunchOptions>
{
    public async ValueTask<IGameSession> LaunchAsync(DesktopLaunchOptions? launch = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (!File.Exists(launch.ExecutablePath)) throw new FileNotFoundException("Game executable does not exist.", launch.ExecutablePath);
        var session = new DesktopSession();
        try { await session.StartAsync(launch, cancellationToken).ConfigureAwait(false); return session; }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }
}

internal sealed class DesktopSession : IGameSession, IIsolatedDesktopExtension
{
    private readonly nint desktop, original;
    private readonly DesktopDispatcher dispatcher;
    private readonly DwmCapture capture = new();
    private RenderedWindowCapture? rendered;
    private readonly WindowInput input = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly VideoWindowSet windows = new();
    private OwnedProcess? process;
    private WindowNative.Point savedCursor;
    private bool disposed;
    private int streaming;
    public string DesktopName { get; } = "Moirce-" + Guid.NewGuid().ToString("N");
    public string OriginalDesktopName { get; }
    public nint WindowHandle { get; private set; }
    public int ProcessId => process?.Id ?? 0;
    public PresentationMode Presentation { get; private set; }
    public SessionCapabilities Capabilities { get; } = new(true, true, false, true, true, true, true);

    public DesktopSession()
    {
        try
        {
            OriginalDesktopName = WindowNative.InputDesktopName();
            original = WindowNative.Check(WindowNative.OpenDesktop(OriginalDesktopName, 0, false, WindowNative.DesktopAccess));
            dispatcher = new DesktopDispatcher(DesktopName);
            desktop = dispatcher.Desktop;
        }
        catch
        {
            if (desktop != 0) WindowNative.CloseDesktop(desktop);
            if (original != 0) WindowNative.CloseDesktop(original);
            capture.Dispose(); lifetime.Dispose(); throw;
        }
    }
    internal async ValueTask StartAsync(DesktopLaunchOptions options, CancellationToken token)
    {
        process = new OwnedProcess(Path.GetFullPath(options.ExecutablePath), options.Arguments ?? [], DesktopName,
            options.WorkingDirectory, isolateCursorAttributes: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        timeout.CancelAfter(options.WindowTimeout ?? TimeSpan.FromSeconds(30));
        WindowHandle = await WindowNative.WaitForWindowAsync(process.Id, FindMainWindow, DesktopName, timeout.Token).ConfigureAwait(false);
        process.SetCursorAttributesAllowed(false, WindowHandle);
        await dispatcher.InvokeAsync(() =>
        {
            if (Presentation == PresentationMode.Background && WindowNative.InputDesktopName() == OriginalDesktopName)
                WindowNative.OnDesktop(original, () => WindowNative.ClipCursor(0));
            return true;
        }, timeout.Token).ConfigureAwait(false);
        if (options.CaptureRenderedClient) rendered = new RenderedWindowCapture(DesktopName, WindowHandle);
    }
    private nint FindMainWindow()
    {
        nint selected = 0; long largest = 0;
        bool enumerated = WindowNative.EnumDesktopWindows(desktop, (window, _) =>
        {
            if (!WindowNative.IsWindowVisible(window) || WindowNative.GetWindow(window, 4) != 0) return true;
            if (WindowNative.GetClientRect(window, out var rect) && (long)rect.Right * rect.Bottom > largest)
            { selected = window; largest = (long)rect.Right * rect.Bottom; }
            return true;
        }, 0);
        int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        if (!enumerated && error != 0) throw new System.ComponentModel.Win32Exception(error);
        return selected;
    }
    private nint EnsureWindow()
    {
        if (WindowHandle != 0 && WindowNative.IsWindow(WindowHandle)) return WindowHandle;
        nint next = FindMainWindow();
        if (next == 0) throw new IOException("The target window is no longer available.");
        return WindowHandle = next;
    }
    public ValueTask<GameFrame> CaptureFrameAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (rendered != null) return rendered.CaptureAsync(cancellationToken);
        return dispatcher.InvokeAsync(() => capture.Capture(EnsureWindow(), cancellationToken), cancellationToken);
    }
    public async IAsyncEnumerable<GameFrame> StreamFramesAsync(int framesPerSecond = 60,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        await foreach (var frame in VideoWindow.CaptureFrames(CaptureFrameAsync, framesPerSecond, linked.Token).ConfigureAwait(false))
            yield return frame;
    }
    public async IAsyncEnumerable<VideoPacket> StreamVideoAsync(VideoOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (Interlocked.Exchange(ref streaming, 1) != 0) throw new InvalidOperationException("One video stream is allowed per session.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try
        {
            await foreach (var packet in GpuVideoEncoder.StreamAsync(CaptureFrameAsync, options ?? new(), linked.Token).ConfigureAwait(false))
                yield return packet;
        }
        finally { Volatile.Write(ref streaming, 0); }
    }
    public async ValueTask SetPresentationAsync(PresentationMode mode, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await dispatcher.InvokeAsync(() =>
        {
            if (mode == PresentationMode.Foreground)
            {
                if (mode == Presentation) return true;
                if (WindowNative.InputDesktopName() != OriginalDesktopName)
                    throw new InvalidOperationException("Another desktop is active; refusing to replace it.");
                WindowNative.OnDesktop(original, () => { WindowNative.Check(WindowNative.GetCursorPos(out savedCursor)); return true; });
                process?.SetCursorAttributesAllowed(true, WindowHandle);
                try
                {
                    WindowNative.Check(WindowNative.SwitchDesktop(desktop));
                }
                catch
                {
                    process?.SetCursorAttributesAllowed(false, WindowHandle);
                    throw;
                }
                Presentation = PresentationMode.Foreground;
                WindowNative.OnDesktop(desktop, () => WindowNative.SetForegroundWindow(WindowHandle));
                return true;
            }

            process?.SetCursorAttributesAllowed(false, WindowHandle);
            if (WindowNative.InputDesktopName() == DesktopName)
            {
                WindowNative.OnDesktop(desktop, () => { input.Release(WindowHandle, DesktopName); return true; });
                WindowNative.Check(WindowNative.SwitchDesktop(original));
                WindowNative.OnDesktop(original, () =>
                {
                    WindowNative.ClipCursor(0);
                    WindowNative.SetCursorPos(savedCursor.X, savedCursor.Y);
                    return true;
                });
            }
            Presentation = PresentationMode.Background;
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }
    public async ValueTask SendInputAsync(GameInput operation, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await dispatcher.InvokeAsync(() =>
        {
            nint target = EnsureWindow();
            if (Presentation == PresentationMode.Foreground)
            {
                WindowNative.OnDesktop(desktop, () => { input.Send(target, operation, true, DesktopName); return true; });
            }
            else
            {
                input.Send(target, operation, false, DesktopName);
                process?.SetCursorAttributesAllowed(false, target);
            }
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }
    public ValueTask<nuint> SendWindowMessageAsync(uint message, nuint wparam = 0, nint lparam = 0, CancellationToken cancellationToken = default) =>
        dispatcher.InvokeAsync(() =>
        {
            WindowNative.Check(WindowNative.SendMessageTimeout(EnsureWindow(), message, wparam, lparam, 2, 1500, out nuint result));
            return result;
        }, cancellationToken);
    public TExtension? GetExtension<TExtension>() where TExtension : class => this as TExtension;
    public ValueTask<IVideoStream> StartVideoAsync(VideoOptions? options = null, CancellationToken cancellationToken = default) =>
        VideoStream.StartAsync(this, options, cancellationToken, lifetime.Token);
    public ValueTask<IVideoWindow> CreateVideoWindowAsync(VideoWindowOptions? options = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed(); options ??= new();
        if (options.Mode == VideoWindowMode.EmbedNativeWindow)
            throw new CapabilityUnavailableException("An isolated desktop cannot be embedded across desktops. Use GPU preview or attach a normal desktop window.");
        return windows.AddAsync(() => VideoWindow.CreateAsync(token => VideoWindow.CaptureFrames(CaptureFrameAsync, options.FramesPerSecond, token),
            options, lifetime: lifetime.Token, cancellationToken: cancellationToken));
    }
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        lifetime.Cancel();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        async ValueTask Step(Func<ValueTask> action)
        {
            try { await action().ConfigureAwait(false); }
            catch (Exception error) { failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); }
        }
        await Step(() => windows.DisposeAsync()).ConfigureAwait(false);
        if (rendered != null) await Step(() => rendered.DisposeAsync()).ConfigureAwait(false);
        await Step(() => SetPresentationAsync(PresentationMode.Background)).ConfigureAwait(false);
        disposed = true;
        await Step(async () => await dispatcher.InvokeAsync(() => { capture.Dispose(); return true; }).ConfigureAwait(false)).ConfigureAwait(false);
        await Step(() => dispatcher.DisposeAsync()).ConfigureAwait(false);
        process?.Dispose();
        WindowNative.CloseDesktop(desktop);
        WindowNative.CloseDesktop(original);
        lifetime.Dispose();
        failure?.Throw();
    }
}
