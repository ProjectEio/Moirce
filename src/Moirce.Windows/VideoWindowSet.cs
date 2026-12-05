namespace Moirce.Windows;

/// <summary>Session lifetime also owns its display windows, including native restoration.</summary>
public sealed class VideoWindowSet : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly HashSet<IVideoWindow> windows = [];
    private bool disposed;
    public async ValueTask<IVideoWindow> AddAsync(Func<ValueTask<IVideoWindow>> create)
    {
        lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
        var window = await create().ConfigureAwait(false);
        bool rejected;
        lock (gate) { rejected = disposed; if (!rejected) windows.Add(window); }
        if (rejected) { await window.DisposeAsync().ConfigureAwait(false); throw new ObjectDisposedException(nameof(VideoWindowSet)); }
        _ = ReleaseClosedAsync(window);
        return window;
    }
    private async Task ReleaseClosedAsync(IVideoWindow window)
    {
        try { await window.Completion.ConfigureAwait(false); }
        catch { /* The owner can observe the rendering error through Completion. */ }
        finally
        {
            try { await window.DisposeAsync().ConfigureAwait(false); }
            catch { /* Completion retains the original failure. */ }
            lock (gate) windows.Remove(window);
        }
    }
    public async ValueTask DisposeAsync()
    {
        IVideoWindow[] owned;
        lock (gate) { if (disposed) return; disposed = true; owned = windows.ToArray(); windows.Clear(); }
        await Task.WhenAll(owned.Select(w => w.DisposeAsync().AsTask())).ConfigureAwait(false);
    }
}
