namespace Moirce.Windows;

/// <summary>One-shot WGC capture, kept warm only while a stream or preview holds a lease.</summary>
public sealed class WgcCaptureHost : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private WgcCapture? capture;
    private int disposed, resetPending, users;

    public void Invalidate() => Interlocked.Exchange(ref resetPending, 1);

    public async ValueTask<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            users++;
            return new Lease(this);
        }
        finally { gate.Release(); }
    }

    private async ValueTask ReleaseAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (--users == 0) { capture?.Dispose(); capture = null; }
        }
        finally { gate.Release(); }
    }

    public async ValueTask<GameFrame> CaptureAsync(nint window, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            nint root = WindowNative.GetAncestor(window, 2);
            if (Interlocked.Exchange(ref resetPending, 0) != 0 || (capture != null && capture.RootWindow != root))
            {
                capture?.Dispose();
                capture = null;
            }
            capture ??= await WgcCapture.CreateAsync(window, linked.Token).ConfigureAwait(false);
            return await capture.CaptureAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            if (users == 0) { capture?.Dispose(); capture = null; }
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        await gate.WaitAsync().ConfigureAwait(false);
        try { capture?.Dispose(); capture = null; }
        finally { gate.Release(); lifetime.Dispose(); }
    }
    private sealed class Lease(WgcCaptureHost owner) : IAsyncDisposable
    {
        private int disposed;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref disposed, 1) == 0 ? owner.ReleaseAsync() : ValueTask.CompletedTask;
    }
}
