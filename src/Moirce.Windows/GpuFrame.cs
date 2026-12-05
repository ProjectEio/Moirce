using System.Runtime.InteropServices;
using Vortice.Direct3D11;

namespace Moirce.Windows;

public sealed class GpuFrame : GameFrame
{
    private ID3D11Texture2D? texture;
    private nint device;
    private readonly Action<ID3D11Texture2D> release;
    public override int Width { get; }
    public override int Height { get; }
    public override TimeSpan Timestamp { get; }
    public override GpuPixelFormat Format { get; }
    public override uint SubresourceIndex { get; }
    public override nint Texture => texture?.NativePointer ?? throw new ObjectDisposedException(nameof(GpuFrame));
    public override nint Device => device != 0 ? device : throw new ObjectDisposedException(nameof(GpuFrame));
    public GpuFrame(ID3D11Texture2D texture, nint device, TimeSpan timestamp, Action<ID3D11Texture2D>? release = null,
        int? width = null, int? height = null, uint subresourceIndex = 0)
    {
        this.texture = texture;
        this.device = device;
        Marshal.AddRef(device);
        this.release = release ?? (t => t.Dispose());
        var description = texture.Description;
        Width = width ?? (int)description.Width;
        Height = height ?? (int)description.Height;
        Timestamp = timestamp;
        Format = (GpuPixelFormat)description.Format;
        SubresourceIndex = subresourceIndex;
    }
    public override void Dispose()
    {
        var owned = Interlocked.Exchange(ref texture, null);
        if (owned == null) return;
        try { release(owned); } finally { Marshal.Release(Interlocked.Exchange(ref device, 0)); }
    }
}
