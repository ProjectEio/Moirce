using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Moirce.Windows;

namespace Moirce.WebView;

public sealed record WebViewLaunchOptions(Uri? Address = null, string? Html = null,
    string? UserDataFolder = null, int Width = 1280, int Height = 720);

public interface IWebViewExtension
{
    ValueTask NavigateAsync(Uri address, CancellationToken cancellationToken = default);
    ValueTask<string> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default);
    ValueTask<string> DevToolsAsync(string method, string parametersJson, CancellationToken cancellationToken = default);
}

public sealed class WebViewBackend : IGameBackend<WebViewLaunchOptions>
{
    public async ValueTask<IGameSession> LaunchAsync(WebViewLaunchOptions? launch = null, CancellationToken cancellationToken = default)
    {
        launch ??= new();
        if (launch.Width is < 64 or > 7680 || launch.Height is < 64 or > 4320) throw new ArgumentOutOfRangeException(nameof(launch));
        if (launch.Address != null && launch.Html != null) throw new ArgumentException("Specify Address or Html, not both.");
        var session = new WebViewSession(launch);
        try { await session.Ready.WaitAsync(cancellationToken).ConfigureAwait(false); return session; }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }
}

internal sealed class WebViewSession : IGameSession, IWebViewExtension
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    private readonly VideoWindowSet windows = new();
    private readonly SemaphoreSlim inputGate = new(1, 1);
    private readonly Dictionary<int, (double X, double Y)> touches = [];
    private readonly WebViewLaunchOptions options;
    private readonly Thread thread;
    private readonly WgcCaptureHost capture = new();
    private Form? form;
    private nint formHandle;
    private WebView2? browser;
    private double scale = 1;
    private volatile bool scaleDirty = true;
    private int buttons, modifiers, streaming;
    private nint previousForeground;
    private bool disposed;
    private string? temporaryProfile;
    internal Task Ready => ready.Task;
    public PresentationMode Presentation { get; private set; }
    public SessionCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true,
        "Foreground shows and activates the browser window; Background moves its render window off-screen while retaining the page.",
        ["Requires an installed WebView2 Evergreen Runtime.", "Background rendering behavior depends on the web game's own visibility/focus policy."]);

    public WebViewSession(WebViewLaunchOptions options)
    {
        this.options = options;
        thread = new Thread(Run) { IsBackground = true, Name = "Moirce WebView2" };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
    }
    private void Run()
    {
        try
        {
            using var window = new BrowserWindow { Text = "Moirce WebView", StartPosition = FormStartPosition.Manual,
                Location = new(-16000, -16000), ClientSize = new(options.Width, options.Height), ShowInTaskbar = true,
                FormBorderStyle = FormBorderStyle.None, AutoScaleMode = AutoScaleMode.None };
            using var view = new WebView2 { Dock = DockStyle.Fill };
            formHandle = window.Handle;
            form = window; browser = view; window.Controls.Add(view);
            window.DpiChanged += (_, _) => scaleDirty = true;
            view.ZoomFactorChanged += (_, _) => scaleDirty = true;
            window.Shown += async (_, _) =>
            {
                try
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    string profile = options.UserDataFolder ?? (temporaryProfile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Moirce", "WebView", Guid.NewGuid().ToString("N")));
                    var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.GetFullPath(profile),
                        options: new CoreWebView2EnvironmentOptions("--disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-background-timer-throttling"));
                    await view.EnsureCoreWebView2Async(environment);
                    view.CoreWebView2.NavigationCompleted += (_, _) => scaleDirty = true;
                    await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", "{\"enabled\":true}");
                    var navigation = WaitNavigation(view.CoreWebView2);
                    if (options.Html != null) view.CoreWebView2.NavigateToString(options.Html);
                    else view.CoreWebView2.Navigate(options.Address?.AbsoluteUri ?? "about:blank");
                    await navigation.WaitAsync(TimeSpan.FromSeconds(30), lifetime.Token);
                    ready.TrySetResult();
                }
                catch (Exception error) { ready.TrySetException(error); window.Close(); }
            };
            Application.Run(window);
        }
        catch (Exception error) { ready.TrySetException(error); }
        finally
        {
            lifetime.Cancel(); capture.DisposeAsync().AsTask().GetAwaiter().GetResult();
            // Explicit user profiles persist; only our unique temporary profile is disposable.
            if (temporaryProfile != null)
            {
                long deadline = Environment.TickCount64 + 3000;
                while (true)
                {
                    try { Directory.Delete(temporaryProfile, true); break; }
                    catch (DirectoryNotFoundException) { break; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        if (Environment.TickCount64 >= deadline) break;
                        Thread.Sleep(50);
                    }
                }
            }
            ready.TrySetException(new ObjectDisposedException(nameof(WebViewSession)));
            closed.TrySetResult();
        }
    }
    private static Task WaitNavigation(CoreWebView2 core)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            core.NavigationCompleted -= Done;
            if (args.IsSuccess) completion.TrySetResult(); else completion.TrySetException(new IOException("Navigation failed: " + args.WebErrorStatus));
        }
        core.NavigationCompleted += Done;
        return completion.Task;
    }
    private async ValueTask<T> OnUi<T>(Func<Task<T>> action, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await ready.Task.WaitAsync(token).ConfigureAwait(false);
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.Token.Register(() => result.TrySetException(new ObjectDisposedException(nameof(WebViewSession))));
        if (form == null || form.IsDisposed) throw new ObjectDisposedException(nameof(WebViewSession));
        form.BeginInvoke(new Action(async () =>
        {
            if (result.Task.IsCompleted) return;
            if (token.IsCancellationRequested) { result.TrySetCanceled(token); return; }
            try
            {
                T value = await action();
                if (!result.TrySetResult(value) && value is IDisposable owned) owned.Dispose();
            }
            catch (Exception error) { result.TrySetException(error); }
        }));
        return await result.Task.ConfigureAwait(false);
    }
    public async ValueTask<GameFrame> CaptureFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await capture.CaptureAsync(formHandle, cancellationToken).ConfigureAwait(false);
    }
    public async IAsyncEnumerable<GameFrame> StreamFramesAsync(int framesPerSecond = 60,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        await using var lease = await capture.AcquireAsync(linked.Token).ConfigureAwait(false);
        await foreach (var frame in VideoWindow.CaptureFrames(CaptureFrameAsync, framesPerSecond, linked.Token).ConfigureAwait(false))
            yield return frame;
    }
    public async IAsyncEnumerable<VideoPacket> StreamVideoAsync(VideoOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Interlocked.Exchange(ref streaming, 1) != 0) throw new InvalidOperationException("One video stream is allowed per session.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        try
        {
            await using var lease = await capture.AcquireAsync(linked.Token).ConfigureAwait(false);
            await foreach (var packet in GpuVideoEncoder.StreamAsync(CaptureFrameAsync, options ?? new(), linked.Token).ConfigureAwait(false))
                yield return packet;
        }
        finally { Volatile.Write(ref streaming, 0); }
    }
    public ValueTask<IVideoStream> StartVideoAsync(VideoOptions? options = null, CancellationToken cancellationToken = default) =>
        VideoStream.StartAsync(this, options, cancellationToken, lifetime.Token);
    public async ValueTask SetPresentationAsync(PresentationMode mode, CancellationToken cancellationToken = default)
    {
        await OnUi(() =>
        {
            if (mode == Presentation) return Task.FromResult(true);
            if (mode == PresentationMode.Foreground)
            {
                previousForeground = WindowNative.GetForegroundWindow();
                var area = Screen.PrimaryScreen!.WorkingArea;
                form!.Location = new(area.Left + Math.Max(0, (area.Width - form.Width) / 2), area.Top + Math.Max(0, (area.Height - form.Height) / 2));
                form.Activate();
            }
            else
            {
                bool wasForeground = WindowNative.GetForegroundWindow() == form!.Handle;
                form.Location = new(-16000, -16000);
                if (wasForeground && previousForeground != 0) WindowNative.SetForegroundWindow(previousForeground);
            }
            Presentation = mode; return Task.FromResult(true);
        }, cancellationToken).ConfigureAwait(false);
    }
    public async ValueTask SendInputAsync(GameInput input, CancellationToken cancellationToken = default)
    {
        await inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await OnUi(async () =>
            {
                var core = browser!.CoreWebView2;
                if (scaleDirty && input is PointerInput or ScrollInput)
                {
                    scale = JsonSerializer.Deserialize<double>(await core.ExecuteScriptAsync("window.devicePixelRatio || 1"));
                    scaleDirty = false;
                }
                async Task Dispatch(string method, object parameters) => _ = await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters));
                switch (input)
                {
                    case PointerInput p when p.Kind == PointerKind.Touch:
                        if (p.Phase is PointerPhase.Down or PointerPhase.Move) touches[p.PointerId] = (p.X / scale, p.Y / scale);
                        else if (p.Phase == PointerPhase.Up) touches.Remove(p.PointerId); else touches.Clear();
                        await Dispatch("Input.dispatchTouchEvent", new { type = p.Phase switch
                        { PointerPhase.Down => "touchStart", PointerPhase.Move => "touchMove", PointerPhase.Up => "touchEnd", _ => "touchCancel" },
                            touchPoints = touches.Select(t => new { id = t.Key, x = t.Value.X, y = t.Value.Y }).ToArray(), modifiers });
                        break;
                    case PointerInput p:
                        int mask = p.Button switch { PointerButton.Left => 1, PointerButton.Right => 2, PointerButton.Middle => 4, _ => 0 };
                        if (p.Phase == PointerPhase.Down) buttons |= mask;
                        if (p.Phase is PointerPhase.Up or PointerPhase.Cancel) buttons &= ~mask;
                        await Dispatch("Input.dispatchMouseEvent", new { type = p.Phase switch
                        { PointerPhase.Down => "mousePressed", PointerPhase.Up or PointerPhase.Cancel => "mouseReleased", _ => "mouseMoved" },
                            x = p.X / scale, y = p.Y / scale, button = p.Button.ToString().ToLowerInvariant(), buttons,
                            clickCount = p.Phase == PointerPhase.Move ? 0 : 1, modifiers });
                        break;
                    case ScrollInput s:
                        await Dispatch("Input.dispatchMouseEvent", new { type = "mouseWheel", x = s.X / scale, y = s.Y / scale,
                            deltaX = (double)s.DeltaX, deltaY = -(double)s.DeltaY, modifiers });
                        break;
                    case TextInput text: await Dispatch("Input.insertText", new { text = text.Text }); break;
                    case KeyInput key:
                        int vk = WindowInput.KeyCode(key.Key);
                        int modifier = vk switch { 16 => 8, 17 => 2, 18 => 1, 91 or 92 => 4, _ => 0 };
                        foreach (bool up in key.Phase == KeyPhase.Press ? new[] { false, true } : new[] { key.Phase == KeyPhase.Up })
                        {
                            modifiers = up ? modifiers & ~modifier : modifiers | modifier;
                            await Dispatch("Input.dispatchKeyEvent", new { type = up ? "keyUp" : "rawKeyDown", key = key.Key,
                                windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, modifiers });
                        }
                        break;
                    default: throw new ArgumentOutOfRangeException(nameof(input));
                }
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { inputGate.Release(); }
    }
    public async ValueTask NavigateAsync(Uri address, CancellationToken cancellationToken = default)
    {
        await OnUi(async () =>
        {
            Task navigation = WaitNavigation(browser!.CoreWebView2);
            browser.CoreWebView2.Navigate(address.AbsoluteUri);
            await navigation.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }
    public ValueTask<string> ExecuteScriptAsync(string script, CancellationToken cancellationToken = default) =>
        OnUi(() => browser!.CoreWebView2.ExecuteScriptAsync(script), cancellationToken);
    public ValueTask<string> DevToolsAsync(string method, string parametersJson, CancellationToken cancellationToken = default) =>
        OnUi(() => browser!.CoreWebView2.CallDevToolsProtocolMethodAsync(method, parametersJson), cancellationToken);
    public TExtension? GetExtension<TExtension>() where TExtension : class => this as TExtension;
    public async ValueTask<IVideoWindow> CreateVideoWindowAsync(VideoWindowOptions? options = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        options ??= new();
        await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (options.Mode == VideoWindowMode.EmbedNativeWindow) capture.Invalidate();
        return await windows.AddAsync(() => VideoWindow.CreateAsync(token => StreamFramesAsync(options.FramesPerSecond, token), options, formHandle,
            lifetime.Token, cancellationToken, options.Mode == VideoWindowMode.EmbedNativeWindow ? capture.Invalidate : null)).ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return; disposed = true; lifetime.Cancel();
        try { await windows.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            await capture.DisposeAsync().ConfigureAwait(false);
            if (form is { IsDisposed: false })
            {
                try { form.BeginInvoke(new Action(form.Close)); }
                catch (InvalidOperationException) when (closed.Task.IsCompleted || form.Disposing || form.IsDisposed) { }
            }
            await closed.Task.ConfigureAwait(false);
            thread.Join();
            lifetime.Dispose();
        }
    }
    private sealed class BrowserWindow : Form { protected override bool ShowWithoutActivation => true; }
}
