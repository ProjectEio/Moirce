using System.Runtime.CompilerServices;

namespace Moirce.Windows;

public sealed class VideoWindow : IVideoWindow
{
    private readonly VideoWindowOptions options;
    private readonly CancellationTokenSource stop;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<CancellationToken, IAsyncEnumerable<GameFrame>> frames;
    private readonly Action? onNativeRestored;
    private readonly nint nativeWindow;
    private readonly string desktopName;
    private readonly Thread thread;
    private nint desktop;
    private Form? form;
    private int disposed;
    public nint Handle { get; private set; }
    public VideoWindowMode Mode => options.Mode;
    public Task Completion => completed.Task;
    private VideoWindow(Func<CancellationToken, IAsyncEnumerable<GameFrame>> frames, VideoWindowOptions options, nint nativeWindow, CancellationToken lifetime, Action? onNativeRestored)
    {
        this.frames = frames; this.options = options; this.nativeWindow = nativeWindow; this.onNativeRestored = onNativeRestored;
        desktopName = options.ParentWindow != 0
            ? WindowNative.ObjectName(WindowNative.GetThreadDesktop(WindowNative.GetWindowThreadProcessId(options.ParentWindow, out _)))
            : WindowNative.InputDesktopName();
        stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        thread = new Thread(Run) { IsBackground = true, Name = "Moirce video window" };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
    }
    public static async ValueTask<IVideoWindow> CreateAsync(Func<CancellationToken, IAsyncEnumerable<GameFrame>> frames,
        VideoWindowOptions options, nint nativeWindow = 0, CancellationToken lifetime = default, CancellationToken cancellationToken = default, Action? onNativeRestored = null)
    {
        if (options.Width is < 16 or > 7680 || options.Height is < 16 or > 4320 || options.FramesPerSecond is < 1 or > 120)
            throw new ArgumentOutOfRangeException(nameof(options));
        if (options.Mode == VideoWindowMode.EmbedNativeWindow && nativeWindow == 0)
            throw new CapabilityUnavailableException("This session has no native window to embed.");
        var window = new VideoWindow(frames, options, nativeWindow, lifetime, onNativeRestored);
        try { await window.ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false); return window; }
        catch { await window.DisposeAsync().ConfigureAwait(false); throw; }
    }
    private void Run()
    {
        Task render = Task.CompletedTask;
        try
        {
            desktop = WindowNative.Check(WindowNative.OpenDesktop(desktopName, 0, false, WindowNative.DesktopAccess));
            WindowNative.Check(WindowNative.SetThreadDesktop(desktop));
            nint dpiSource = options.ParentWindow != 0 ? options.ParentWindow : options.Mode == VideoWindowMode.EmbedNativeWindow ? nativeWindow : 0;
            if (dpiSource != 0) WindowNative.SetThreadDpiAwarenessContext(WindowNative.GetWindowDpiAwarenessContext(dpiSource));
            using var window = new PreviewForm { Text = options.Title, ClientSize = new(options.Width, options.Height),
                StartPosition = FormStartPosition.Manual, Location = options.Visible ? new(120, 120) : new(-16000, -16000),
                ShowInTaskbar = options.Visible && options.ParentWindow == 0, AutoScaleMode = AutoScaleMode.None,
                FormBorderStyle = options.ParentWindow == 0 ? FormBorderStyle.Sizable : FormBorderStyle.None };
            form = window; Handle = window.Handle;
            if (options.ParentWindow != 0)
            {
                WindowNative.SetWindowLongPtr(Handle, -16, (nint)0x50000000);
                WindowNative.SetParentChecked(Handle, options.ParentWindow);
                WindowNative.SetWindowPos(Handle, 0, 0, 0, options.Width, options.Height, 0x0034);
            }
            WindowEmbedding? embedded = null;
            try
            {
                if (Mode == VideoWindowMode.EmbedNativeWindow) embedded = new(nativeWindow, Handle);
                window.ClientSizeChanged += (_, _) => embedded?.ResizeToHost(Handle);
                bool waitingForRenderer = false;
                window.FormClosing += async (_, args) =>
                {
                    stop.Cancel();
                    if (!render.IsCompleted)
                    {
                        // Keep the HWND alive until the renderer releases its swap chain.
                        args.Cancel = true;
                        if (waitingForRenderer) return;
                        waitingForRenderer = true;
                        try { await render; } catch { /* Run observes and publishes the render failure. */ }
                        window.Close();
                        return;
                    }
                    embedded?.Dispose();
                };
                using var cancellation = stop.Token.Register(() =>
                {
                    try { if (!window.IsDisposed) window.BeginInvoke(new Action(window.Close)); }
                    catch (InvalidOperationException) { }
                });
                window.Shown += (_, _) =>
                {
                    if (stop.IsCancellationRequested) { window.Close(); return; }
                    if (Mode == VideoWindowMode.GpuPreview)
                    {
                        render = Task.Run(async () =>
                        {
                            GpuPresenter? presenter = null;
                            try
                            {
                                await foreach (var frame in frames(stop.Token).WithCancellation(stop.Token).ConfigureAwait(false))
                                {
                                    using (frame) { presenter ??= new(Handle, frame); presenter.Present(frame); }
                                    ready.TrySetResult();
                                }
                            }
                            catch (Exception) when (stop.IsCancellationRequested) { }
                            finally
                            {
                                presenter?.Dispose();
                                try { if (!window.IsDisposed) window.BeginInvoke(new Action(window.Close)); } catch (InvalidOperationException) { }
                            }
                        });
                    }
                    else ready.TrySetResult();
                };
                Application.Run(window);
            }
            finally { embedded?.Dispose(); onNativeRestored?.Invoke(); stop.Cancel(); render.GetAwaiter().GetResult(); }
            ready.TrySetException(new ObjectDisposedException(nameof(VideoWindow))); completed.TrySetResult();
        }
        catch (Exception error) { ready.TrySetException(error); completed.TrySetException(error); }
    }
    public async ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default)
    {
        if (width is < 16 or > 7680 || height is < 16 or > 4320) throw new ArgumentOutOfRangeException(nameof(width));
        await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (Completion.IsCompleted || form == null || form.IsDisposed) throw new ObjectDisposedException(nameof(VideoWindow));
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        form.BeginInvoke(new Action(() => { try { form.ClientSize = new(width, height); result.TrySetResult(); } catch (Exception e) { result.TrySetException(e); } }));
        // Closing the HWND can discard an already queued UI callback.
        if (await Task.WhenAny(result.Task, Completion).WaitAsync(cancellationToken).ConfigureAwait(false) == Completion)
        {
            await Completion.ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(VideoWindow));
        }
        await result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) { await Completion.ConfigureAwait(false); return; }
        stop.Cancel();
        try { await Completion.ConfigureAwait(false); }
        finally
        {
            // CloseDesktop fails while its associated UI thread still exists.
            thread.Join();
            if (desktop != 0) WindowNative.CloseDesktop(desktop);
            stop.Dispose();
        }
    }
    public static async IAsyncEnumerable<GameFrame> CaptureFrames(Func<CancellationToken, ValueTask<GameFrame>> capture, int fps,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (fps is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(fps));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1d / fps));
        while (true)
        {
            token.ThrowIfCancellationRequested();
            yield return await capture(token).ConfigureAwait(false);
            if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) yield break;
        }
    }
    private sealed class PreviewForm : Form { protected override bool ShowWithoutActivation => true; }
}
