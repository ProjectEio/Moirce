using System.Threading.Channels;

namespace Moirce.Windows;

/// <summary>Serial native calls on a dedicated thread, never rebind a caller's UI thread.</summary>
public sealed class DesktopDispatcher : IAsyncDisposable
{
    private readonly Channel<Action> work = Channel.CreateBounded<Action>(new BoundedChannelOptions(64)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly TaskCompletionSource<nint> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread thread;
    private int disposed;
    public nint Desktop => ready.Task.GetAwaiter().GetResult();
    public DesktopDispatcher(string desktopName)
    {
        thread = new Thread(() =>
        {
            try
            {
                // CreateDesktop also assigns the calling thread: keep it off caller/UI/pool threads.
                nint desktop = WindowNative.Check(WindowNative.CreateDesktop(desktopName, 0, 0, 0, WindowNative.DesktopAccess, 0));
                ready.TrySetResult(desktop);
                while (work.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                    while (work.Reader.TryRead(out var action)) action();
            }
            catch (Exception error) { ready.TrySetException(error); stopped.TrySetException(error); }
            finally { stopped.TrySetResult(); }
        }) { IsBackground = true, Name = "Moirce desktop" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }
    public async ValueTask<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        await work.Writer.WriteAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested) { completion.TrySetCanceled(cancellationToken); return; }
            try { completion.TrySetResult(action()); } catch (Exception error) { completion.TrySetException(error); }
        }, cancellationToken).ConfigureAwait(false);
        // Once native work begins, await ownership transfer instead of abandoning a newly-created resource.
        return await completion.Task.ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) { await stopped.Task.ConfigureAwait(false); return; }
        work.Writer.TryComplete();
        try { await stopped.Task.ConfigureAwait(false); }
        finally { thread.Join(); }
    }
}
