using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Moirce.Windows;

namespace Moirce.Android;

internal sealed class AndroidVideoHub(DeviceClient device) : IAsyncDisposable
{
    private readonly SemaphoreSlim changes = new(1, 1);
    private readonly object sync = new();
    private readonly List<PacketSink> packets = [];
    private readonly List<Channel<GameFrame>> frames = [];
    private CancellationTokenSource? stop;
    private Task? pump;
    private VideoOptions? activeOptions;
    private bool disposed;

    internal async IAsyncEnumerable<VideoPacket> Packets(VideoOptions? options, [EnumeratorCancellation] CancellationToken token)
    {
        var sink = new PacketSink();
        await Add(sink, null, options, token).ConfigureAwait(false);
        try { await foreach (var packet in sink.Channel.Reader.ReadAllAsync(token).ConfigureAwait(false)) yield return packet; }
        finally { await Remove(sink, null).ConfigureAwait(false); }
    }

    internal async IAsyncEnumerable<GameFrame> Frames([EnumeratorCancellation] CancellationToken token, int framesPerSecond = 60)
    {
        if (framesPerSecond is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        var sink = Channel.CreateBounded<GameFrame>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest }, dropped => dropped.Dispose());
        await Add(null, sink, null, token).ConfigureAwait(false);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double next = 0;
        double period = 1d / framesPerSecond;
        try
        {
            await foreach (var frame in sink.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (framesPerSecond < 60)
                {
                    double now = clock.Elapsed.TotalSeconds;
                    if (now < next - period * 0.25) { frame.Dispose(); continue; }
                    next = Math.Max(next + period, now);
                }
                yield return frame;
            }
        }
        finally { await Remove(null, sink).ConfigureAwait(false); }
    }

    private async Task Add(PacketSink? packet, Channel<GameFrame>? frame, VideoOptions? options, CancellationToken token)
    {
        await changes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (pump != null && pump.IsCompleted) throw new IOException("The Android video transport stopped; close its consumers before restarting.");
            if (pump != null && options != null && options != activeOptions)
                throw new InvalidOperationException("Active Android consumers share one encoder. Stop them before changing video options.");
            options?.Validate();
            bool keyframe;
            lock (sync)
            {
                keyframe = packet != null || frames.Count == 0;
                if (packet != null) packets.Add(packet); if (frame != null) frames.Add(frame);
            }
            if (pump != null && keyframe)
            {
                try { await device.CommandAsync(new { command = "keyframe" }, token).ConfigureAwait(false); }
                catch
                {
                    lock (sync)
                    {
                        if (packet != null) packets.Remove(packet);
                        if (frame != null) { frames.Remove(frame); while (frame.Reader.TryRead(out var pending)) pending.Dispose(); }
                    }
                    throw;
                }
            }
            if (pump == null)
            {
                activeOptions = options ?? new VideoOptions(FramesPerSecond: 60);
                stop = new();
                pump = Task.Run(() => Run(activeOptions, stop.Token));
            }
        }
        finally { changes.Release(); }
    }

    private async Task Run(VideoOptions options, CancellationToken token)
    {
        var decodeChannel = Channel.CreateBounded<VideoPacket>(new BoundedChannelOptions(16)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        using var decodeStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Exception? decodeFailure = null;
        Task decoderTask = Task.Run(async () =>
        {
            H264GpuDecoder? decoder = null;
            bool decodeStarted = false;
            try
            {
                await foreach (var packet in decodeChannel.Reader.ReadAllAsync(decodeStop.Token).ConfigureAwait(false))
                {
                    bool hasSubscribers;
                    lock (sync) hasSubscribers = frames.Count > 0;
                    if (!hasSubscribers)
                    {
                        decoder?.Dispose(); decoder = null; decodeStarted = false;
                        continue;
                    }
                    decoder ??= new H264GpuDecoder();
                    if (packet.IsKeyFrame) decodeStarted = true;
                    if (!decodeStarted) continue;
                    if (decoder.Decode(packet) is not { } decoded) continue;
                    var shared = new SharedFrame(decoded);
                    lock (sync)
                    {
                        foreach (var sink in frames)
                        {
                            var lease = shared.Lease();
                            if (!sink.Writer.TryWrite(lease)) lease.Dispose();
                        }
                    }
                    shared.Release();
                }
            }
            catch (OperationCanceledException) when (decodeStop.IsCancellationRequested) { }
            catch (Exception error) { decodeFailure = error; decodeStop.Cancel(); }
            finally { decoder?.Dispose(); }
        });

        Exception? failure = null;
        try
        {
            await foreach (var packet in device.VideoAsync(options, decodeStop.Token).ConfigureAwait(false))
            {
                bool needDecode;
                lock (sync)
                {
                    foreach (var sink in packets)
                    {
                        if (packet.IsKeyFrame) sink.Started = true;
                        if (!sink.Started || sink.Failed) continue;
                        if (!sink.Channel.Writer.TryWrite(packet))
                        {
                            sink.Failed = true;
                            sink.Channel.Writer.TryComplete(new IOException("Encoded-packet consumer is too slow; restart it to resume from a keyframe."));
                        }
                    }
                    needDecode = frames.Count > 0;
                    if (!needDecode && packets.All(p => p.Failed)) throw new IOException("No active video consumers remain.");
                }
                if (needDecode) await decodeChannel.Writer.WriteAsync(packet, decodeStop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (OperationCanceledException) when (decodeFailure != null) { failure = decodeFailure; }
        catch (Exception error) { failure = error; }
        finally
        {
            decodeChannel.Writer.TryComplete();
            await decoderTask.ConfigureAwait(false);
            failure ??= decodeFailure;
            lock (sync)
            {
                foreach (var sink in packets) sink.Channel.Writer.TryComplete(failure);
                foreach (var sink in frames) sink.Writer.TryComplete(failure);
            }
        }
    }

    private async Task Remove(PacketSink? packet, Channel<GameFrame>? frame)
    {
        await changes.WaitAsync().ConfigureAwait(false);
        try
        {
            bool empty;
            lock (sync)
            {
                if (packet != null) { packets.Remove(packet); packet.Channel.Writer.TryComplete(); while (packet.Channel.Reader.TryRead(out _)) { } }
                if (frame != null) { frames.Remove(frame); frame.Writer.TryComplete(); while (frame.Reader.TryRead(out var item)) item.Dispose(); }
                empty = packets.Count == 0 && frames.Count == 0;
            }
            if (empty) await StopCore().ConfigureAwait(false);
        }
        finally { changes.Release(); }
    }

    private async Task StopCore()
    {
        if (stop == null) return;
        stop.Cancel(); if (pump != null) await pump.ConfigureAwait(false);
        stop.Dispose(); stop = null; pump = null; activeOptions = null;
    }

    public async ValueTask DisposeAsync()
    {
        await changes.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return; disposed = true;
            await StopCore().ConfigureAwait(false);
            lock (sync) { foreach (var sink in frames) while (sink.Reader.TryRead(out var frame)) frame.Dispose(); }
        }
        finally { changes.Release(); }
    }

    private sealed class PacketSink
    {
        internal readonly Channel<VideoPacket> Channel = System.Threading.Channels.Channel.CreateBounded<VideoPacket>(4);
        internal bool Started, Failed;
    }
    private sealed class SharedFrame(GameFrame frame)
    {
        private int references = 1;
        internal GameFrame Lease() { Interlocked.Increment(ref references); return new FrameLease(this, frame); }
        internal void Release() { if (Interlocked.Decrement(ref references) == 0) frame.Dispose(); }
    }
    private sealed class FrameLease(SharedFrame owner, GameFrame frame) : GameFrame
    {
        private int disposed;
        public override int Width => frame.Width;
        public override int Height => frame.Height;
        public override TimeSpan Timestamp => frame.Timestamp;
        public override GpuPixelFormat Format => frame.Format;
        public override uint SubresourceIndex => frame.SubresourceIndex;
        public override nint Texture { get { ObjectDisposedException.ThrowIf(disposed != 0, this); return frame.Texture; } }
        public override nint Device { get { ObjectDisposedException.ThrowIf(disposed != 0, this); return frame.Device; } }
        public override void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release(); }
    }
}
