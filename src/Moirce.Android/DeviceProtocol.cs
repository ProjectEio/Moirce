using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace Moirce.Android;

internal static class DeviceProtocol
{
    private static byte[] AllocPacket(byte[]? secret, byte opcode, int bodySize, out Span<byte> body)
    {
        int head = secret?.Length ?? 0;
        byte[] buf = new byte[head + 1 + bodySize];
        secret?.CopyTo(buf, 0);
        buf[head] = opcode;
        body = buf.AsSpan(head + 1);
        return buf;
    }

    internal static byte[] BuildPing(byte[]? secret, long hostTicks, byte opcode = 0x01)
    {
        byte[] buf = AllocPacket(secret, opcode, 8, out var body);
        BinaryPrimitives.WriteInt64BigEndian(body, hostTicks);
        return buf;
    }

    internal static byte[] BuildPointer(byte[]? secret, byte action, byte pointerId, float x, float y)
    {
        byte[] buf = AllocPacket(secret, 0x02, 10, out var body);
        body[0] = action;
        body[1] = pointerId;
        BinaryPrimitives.WriteSingleBigEndian(body[2..], x);
        BinaryPrimitives.WriteSingleBigEndian(body[6..], y);
        return buf;
    }

    internal static byte[] BuildScroll(byte[]? secret, float x, float y, float dx, float dy)
    {
        byte[] buf = AllocPacket(secret, 0x03, 16, out var body);
        BinaryPrimitives.WriteSingleBigEndian(body, x);
        BinaryPrimitives.WriteSingleBigEndian(body[4..], y);
        BinaryPrimitives.WriteSingleBigEndian(body[8..], dx);
        BinaryPrimitives.WriteSingleBigEndian(body[12..], dy);
        return buf;
    }

    internal static byte[] BuildKey(byte[]? secret, int keycode, byte action)
    {
        byte[] buf = AllocPacket(secret, 0x04, 5, out var body);
        BinaryPrimitives.WriteInt32BigEndian(body, keycode);
        body[4] = action;
        return buf;
    }

    internal static byte[] BuildText(byte[]? secret, string text)
    {
        int len = Encoding.UTF8.GetByteCount(text);
        if (len > 16000) throw new ArgumentException("Text payload is too large.");
        byte[] buf = AllocPacket(secret, 0x05, 2 + len, out var body);
        BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)len);
        Encoding.UTF8.GetBytes(text, body[2..]);
        return buf;
    }

    internal static byte[] BuildNack(byte[] secret, int frameId, ushort baseChunk, uint mask)
    {
        byte[] buf = AllocPacket(secret, 0x06, 10, out var body);
        BinaryPrimitives.WriteInt32BigEndian(body, frameId);
        BinaryPrimitives.WriteUInt16BigEndian(body[4..], baseChunk);
        BinaryPrimitives.WriteUInt32BigEndian(body[6..], mask);
        return buf;
    }

    internal static async IAsyncEnumerable<VideoPacket> ReadVideoAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        byte[] header = new byte[16], config = [];
        long firstTimestamp = -1; bool first = true;
        while (true)
        {
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            long microseconds = BinaryPrimitives.ReadInt64BigEndian(header);
            int flags = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8)), size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12));
            if (microseconds < 0 || size is < 1 or > 32 * 1024 * 1024) throw new InvalidDataException("Invalid device video header.");
            byte[] data = new byte[size]; await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            if ((flags & 2) != 0) { config = data; continue; }
            bool key = (flags & 1) != 0;
            if (key && config.Length != 0)
            {
                byte[] combined = new byte[config.Length + data.Length]; config.CopyTo(combined, 0); data.CopyTo(combined, config.Length); data = combined;
            }
            if (firstTimestamp < 0) firstTimestamp = microseconds;
            yield return new(data, TimeSpan.FromTicks(checked((microseconds - firstTimestamp) * 10)), key, first);
            first = false;
        }
    }

    internal static async IAsyncEnumerable<VideoPacket> ReadUdpVideoAsync(UdpClient udp, byte[] secret, IPEndPoint target,
        Action requestKeyframe, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var partials = new Dictionary<int, PartialFrame>();
        int nextFrame = -1;
        long firstTimestamp = -1;
        bool first = true, discontinuity = false;
        long lastKeyframeReq = 0;

        while (true)
        {
            var received = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            byte[] buf = received.Buffer;
            if (buf.Length < 26 || buf[0] != (byte)'M' || buf[1] != (byte)'V' || buf[2] != (byte)'0' || buf[3] != (byte)'1') continue;

            int frameId = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(4));
            long ptsUs = BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(8));
            byte flags = buf[16];
            int chunkIdx = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(17));
            int totalChunks = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(19));
            int totalSize = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(21));
            int payloadLen = buf.Length - 25;

            if (ptsUs < 0 || totalSize is < 1 or > 32 * 1024 * 1024 || totalChunks < 1 || chunkIdx >= totalChunks) continue;
            if (nextFrame < 0) nextFrame = frameId;
            if (unchecked(frameId - nextFrame) < 0) continue;

            if (!partials.TryGetValue(frameId, out var partial))
            {
                partial = new PartialFrame(ptsUs, flags, totalChunks, totalSize);
                partials[frameId] = partial;
            }
            partial.AddChunk(chunkIdx, buf.AsSpan(25, payloadLen));
            long now = Environment.TickCount64;
            if (unchecked(frameId - nextFrame) > 0)
            {
                if (unchecked(frameId - nextFrame) > 8)
                {
                    while (unchecked(frameId - nextFrame) > 4)
                    {
                        partials.Remove(nextFrame);
                        nextFrame++;
                    }
                    discontinuity = true;
                    if (now - lastKeyframeReq > 150) { lastKeyframeReq = now; requestKeyframe(); }
                }
                else
                {
                    for (int id = nextFrame; unchecked(id - frameId) < 0; id++)
                    {
                        if (!partials.TryGetValue(id, out var stalled) || now - stalled.LastNackMs < 4) continue;
                        stalled.LastNackMs = now;
                        for (int baseChunk = 0; baseChunk < stalled.TotalChunks; baseChunk += 32)
                        {
                            uint mask = stalled.MissingMask(baseChunk);
                            if (mask == 0) continue;
                            byte[] nack = BuildNack(secret, id, (ushort)baseChunk, mask);
                            _ = udp.SendAsync(nack, target, CancellationToken.None);
                        }
                    }
                }
            }

            while (partials.TryGetValue(nextFrame, out var ready) && ready.IsComplete)
            {
                partials.Remove(nextFrame);
                nextFrame++;
                if (firstTimestamp < 0) firstTimestamp = ready.PtsUs;
                bool isKey = (ready.Flags & 1) != 0;
                yield return new VideoPacket(ready.Data, TimeSpan.FromTicks(checked((ready.PtsUs - firstTimestamp) * 10)), isKey, first || discontinuity);
                first = false;
                discontinuity = false;
            }
        }
    }

    private sealed class PartialFrame(long ptsUs, byte flags, int totalChunks, int totalSize)
    {
        private readonly bool[] received = new bool[totalChunks];
        private int count;
        internal long LastNackMs;
        internal readonly long PtsUs = ptsUs;
        internal readonly byte Flags = flags;
        internal readonly int TotalChunks = totalChunks;
        internal readonly byte[] Data = new byte[totalSize];
        internal bool IsComplete => count == TotalChunks;

        internal void AddChunk(int index, ReadOnlySpan<byte> payload)
        {
            if (received[index]) return;
            int offset = index * 1360;
            if (offset + payload.Length > Data.Length) return;
            payload.CopyTo(Data.AsSpan(offset));
            received[index] = true;
            count++;
        }

        internal uint MissingMask(int baseChunk)
        {
            uint mask = 0;
            int end = Math.Min(32, TotalChunks - baseChunk);
            for (int i = 0; i < end; i++)
            {
                if (!received[baseChunk + i]) mask |= 1u << i;
            }
            return mask;
        }
    }
}
