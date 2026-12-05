using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Moirce.Android;

internal static class DeviceProtocol
{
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
}
