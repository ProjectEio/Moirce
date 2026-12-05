using System.Threading.Channels;

namespace Moirce;

/// <summary>Explicit start/stop ownership around the lazy encoded-packet API.</summary>
public sealed class VideoStream : IVideoStream
{
    private readonly CancellationTokenSource stop;
    private readonly Channel<VideoPacket> packets = Channel.CreateBounded<VideoPacket>(4);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task pump;
    private readonly object gate = new();
    private Task? disposal;
    public Task Completion => pump;
    private VideoStream(IGameSession session, VideoOptions? options, CancellationToken token, CancellationToken lifetime)
    {
        stop = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        pump = Task.Run(async () =>
        {
            try
            {
                await foreach (var packet in session.StreamVideoAsync(options, stop.Token).ConfigureAwait(false))
                {
                    await packets.Writer.WriteAsync(packet, stop.Token).ConfigureAwait(false);
                    ready.TrySetResult();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) { ready.TrySetException(error); packets.Writer.TryComplete(error); throw; }
            finally { ready.TrySetCanceled(); packets.Writer.TryComplete(); }
        });
    }
    public static async ValueTask<IVideoStream> StartAsync(IGameSession session, VideoOptions? options, CancellationToken token, CancellationToken lifetime = default)
    {
        var stream = new VideoStream(session, options, token, lifetime);
        try { await stream.ready.Task.WaitAsync(token).ConfigureAwait(false); return stream; }
        catch { await stream.StopAsync().ConfigureAwait(false); throw; }
    }
    public IAsyncEnumerable<VideoPacket> ReadPacketsAsync(CancellationToken cancellationToken = default) => packets.Reader.ReadAllAsync(cancellationToken);
    public ValueTask StopAsync() { lock (gate) return new(disposal ??= StopCore()); }
    private async Task StopCore() { stop.Cancel(); try { await pump.ConfigureAwait(false); } finally { stop.Dispose(); } }
    public ValueTask DisposeAsync() => StopAsync();
}
