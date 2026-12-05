using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Moirce.Android;

namespace Moirce.Verification;

internal static class ContractChecks
{
    internal static async Task<int> RunAsync()
    {
        try
        {
            using var fixture = new MemoryStream();
            Write(fixture, 0, 2, [0,0,0,1,0x67,0x42]);
            Write(fixture, 1000, 1, [0,0,0,1,0x65,0x80]);
            Write(fixture, 17667, 0, [0,0,0,1,0x41,0x80]);
            foreach (int chunk in new[] { 1, 2, 3, 7, 65536 })
            {
                using var source = new ChunkedStream(fixture.ToArray(), chunk);
                await using var reader = DeviceProtocol.ReadVideoAsync(source, CancellationToken.None).GetAsyncEnumerator();
                Require(await reader.MoveNextAsync(), "Missing keyframe.");
                var first = reader.Current;
                Require(first.IsKeyFrame && first.Discontinuity && first.Data.Length == 12 && first.Timestamp == TimeSpan.Zero, "Configuration/keyframe framing failed.");
                Require(await reader.MoveNextAsync() && !reader.Current.IsKeyFrame && !reader.Current.Discontinuity && reader.Current.Timestamp.Ticks == 166670, "Device PTS was lost.");
                Require(first.Data.Span[4] == 0x67, "Packet ownership changed after the next read.");
            }
            byte[] invalid = new byte[16]; BinaryPrimitives.WriteInt32BigEndian(invalid.AsSpan(12), 40 * 1024 * 1024);
            using (var stream = new MemoryStream(invalid))
            {
                try { await foreach (var _ in DeviceProtocol.ReadVideoAsync(stream, CancellationToken.None)) { } throw new IOException("Unbounded video size accepted."); }
                catch (InvalidDataException) { }
            }
            using (var truncated = new MemoryStream(fixture.ToArray()[..20]))
            {
                try { await foreach (var _ in DeviceProtocol.ReadVideoAsync(truncated, CancellationToken.None)) { } throw new IOException("Truncated frame accepted."); }
                catch (EndOfStreamException) { }
            }
            await using IGameSession session = new FakeSession();
            for (int i = 0; i < 2; i++)
            {
                await using var stream = await session.StartVideoAsync();
                await Task.Delay(80); // Fill the bounded channel without reading, then stop.
                await stream.StopAsync();
                Require(stream.Completion.IsCompletedSuccessfully && ((FakeSession)session).Stopped, "Stopping a paused consumer leaked its producer.");
            }
            Console.WriteLine("Core: fragmented device packets, PTS, size/truncation bounds, and paused start/stop/restart passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static void Write(Stream stream, long time, int flags, byte[] bytes)
    {
        byte[] header = new byte[16]; BinaryPrimitives.WriteInt64BigEndian(header, time);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), flags); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(12), bytes.Length);
        stream.Write(header); stream.Write(bytes);
    }
    private static void Require(bool value, string message) { if (!value) throw new IOException(message); }
    private sealed class ChunkedStream(byte[] bytes, int count) : MemoryStream(bytes)
    { public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => base.ReadAsync(buffer[..Math.Min(count, buffer.Length)], token); }
    private sealed class FakeSession : IGameSession
    {
        internal bool Stopped;
        public SessionCapabilities Capabilities => new(false, false, false, false, false, false, false, "test", []);
        public PresentationMode Presentation => PresentationMode.Background;
        public async IAsyncEnumerable<VideoPacket> StreamVideoAsync(VideoOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Stopped = false;
            try { while (true) { await Task.Delay(1, cancellationToken); yield return new(new byte[] { 1 }, TimeSpan.Zero, true); } }
            finally { Stopped = true; }
        }
        public ValueTask<GameFrame> CaptureFrameAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<GameFrame> StreamFramesAsync(int framesPerSecond = 60, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<IVideoWindow> CreateVideoWindowAsync(VideoWindowOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask SetPresentationAsync(PresentationMode mode, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SendInputAsync(GameInput input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public TExtension? GetExtension<TExtension>() where TExtension : class => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
