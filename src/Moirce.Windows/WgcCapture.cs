using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Moirce.Windows;

// A retained WGC frame is the latest image. Snapshots make one GPU copy, never a CPU readback.
public sealed class WgcCapture : IDisposable
{
    private readonly object gate = new();
    private readonly Queue<ID3D11Texture2D> textures = new();
    private TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ID3D11Device device = null!;
    private ID3D11DeviceContext context = null!;
    private ID3D11Query completed = null!;
    private IDirect3DDevice projected = null!;
    private Direct3D11CaptureFramePool pool = null!;
    private GraphicsCaptureSession session = null!;
    private Direct3D11CaptureFrame? latest;
    private bool disposed;
    private int outstanding;
    private readonly nint window, root;
    internal nint RootWindow => root;

    public static async ValueTask<WgcCapture> CreateAsync(nint window, CancellationToken token = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return new WgcCapture(window); }
            catch (ArgumentException error) when (error.HResult == unchecked((int)0x80070057) && attempt < 10 && WindowNative.IsWindow(window))
            { await Task.Delay(50, token).ConfigureAwait(false); }
        }
    }

    public WgcCapture(nint window)
    {
        this.window = window;
        root = WindowNative.GetAncestor(window, 2);
        try
        {
            var item = CreateItem(root);
            device = GpuSync.CreateDevice(out context);
            completed = device.CreateQuery(QueryType.Event);
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out nint native));
            try { projected = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(native); }
            finally { Marshal.Release(native); }
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(projected, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, item.Size);
            pool.FrameArrived += Arrived;
            session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            session.StartCapture();
        }
        catch { Dispose(); throw; }
    }

    private void Arrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (gate)
        {
            if (disposed) return;
            try
            {
                while (sender.TryGetNextFrame() is { } frame)
                {
                    latest?.Dispose(); latest = frame;
                    ready.TrySetResult();
                }
            }
            catch (Exception error) { ready.TrySetException(error); }
        }
    }

    public async ValueTask<GameFrame> CaptureAsync(CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            var waiter = Volatile.Read(ref ready);
            await waiter.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            bool retry = false;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                token.ThrowIfCancellationRequested();
                if (outstanding >= 3) throw new InvalidOperationException("Dispose a GPU frame before acquiring another; maximum three outstanding snapshots.");
                if (latest == null) { retry = true; }
                else
                {
                    using var source = Texture(latest.Surface);
                    var description = source.Description;
                    var content = latest.ContentSize;
                    if (content.Width > 0 && content.Height > 0 && (content.Width != description.Width || content.Height != description.Height))
                    {
                        latest.Dispose(); latest = null;
                        Volatile.Write(ref ready, new(TaskCreationOptions.RunContinuationsAsynchronously));
                        pool.Recreate(projected, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, content);
                        if (attempt >= 5) throw new IOException("Window render size changed continuously during capture.");
                        retry = true;
                    }
                    else
                    {
                        var region = ClientRegion();
                        int width = region.Right - region.Left, height = region.Bottom - region.Top;
                        if (width <= 0 || height <= 0) throw new IOException("Window client area is empty.");
                        if (region.Left < 0 || region.Top < 0 || region.Right > description.Width || region.Bottom > description.Height)
                        {
                            if (attempt < 5) { retry = true; }
                            else throw new IOException("Window client bounds changed; acquire a new capture session.");
                        }
                        else
                        {
                            ID3D11Texture2D? output = null;
                            while (textures.TryDequeue(out var candidate))
                            {
                                var size = candidate.Description;
                                if (size.Width == width && size.Height == height && size.Format == description.Format) { output = candidate; break; }
                                candidate.Dispose();
                            }
                            if (output == null)
                            {
                                description.Width = (uint)width; description.Height = (uint)height;
                                description.BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget;
                                description.MiscFlags = ResourceOptionFlags.None;
                                description.Usage = ResourceUsage.Default; description.CPUAccessFlags = CpuAccessFlags.None;
                                output = device.CreateTexture2D(description);
                            }
                            try
                            {
                                context.CopySubresourceRegion(output, 0, 0, 0, 0, source, 0,
                                    new Vortice.Mathematics.Box(region.Left, region.Top, 0, region.Right, region.Bottom, 1));
                                GpuSync.WaitForQuery(context, completed, static () => "WGC GPU snapshot timed out.");
                                outstanding++;
                                return new GpuFrame(output, device.NativePointer, latest.SystemRelativeTime, texture =>
                                {
                                    lock (gate) { outstanding--; if (disposed) texture.Dispose(); else textures.Enqueue(texture); }
                                });
                            }
                            catch { output.Dispose(); throw; }
                        }
                    }
                }
            }
            if (retry) await Task.Delay(10, token).ConfigureAwait(false);
        }
    }

    private WindowNative.Rect ClientRegion()
    {
        nint previous = WindowNative.SetThreadDpiAwarenessContext((nint)(-4));
        try
        {
            WindowNative.Check(WindowNative.GetClientRect(window, out var client));
            var origin = new WindowNative.Point(); WindowNative.Check(WindowNative.ClientToScreen(window, ref origin));
            if (DwmGetWindowAttribute(root, 9, out var bounds, Marshal.SizeOf<WindowNative.Rect>()) < 0)
                WindowNative.Check(WindowNative.GetWindowRect(root, out bounds));
            return new WindowNative.Rect { Left = origin.X - bounds.Left, Top = origin.Y - bounds.Top,
                Right = origin.X - bounds.Left + client.Right, Bottom = origin.Y - bounds.Top + client.Bottom };
        }
        finally { if (previous != 0) WindowNative.SetThreadDpiAwarenessContext(previous); }
    }

    private static unsafe ID3D11Texture2D Texture(IDirect3DSurface surface)
    {
        nint inspectable = WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        Guid accessId = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
        nint access = 0;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(inspectable, in accessId, out access));
            Guid textureId = typeof(ID3D11Texture2D).GUID; nint texture = 0;
            var get = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)access)[3];
            Marshal.ThrowExceptionForHR(get(access, &textureId, &texture));
            return new(texture);
        }
        finally { if (access != 0) Marshal.Release(access); Marshal.Release(inspectable); }
    }

    private static unsafe GraphicsCaptureItem CreateItem(nint window)
    {
        const string name = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Guid factoryId = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), itemId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        nint text = 0, factory = 0, item = 0;
        try
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(name, name.Length, out text));
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(text, in factoryId, out factory));
            var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)factory)[3];
            Marshal.ThrowExceptionForHR(create(factory, window, &itemId, &item));
            return WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(item);
        }
        finally
        {
            if (item != 0) Marshal.Release(item);
            if (factory != 0) Marshal.Release(factory);
            if (text != 0) WindowsDeleteString(text);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return; disposed = true;
            ready.TrySetException(new ObjectDisposedException(nameof(WgcCapture)));
            if (pool != null) pool.FrameArrived -= Arrived;
            latest?.Dispose(); latest = null;
            while (textures.TryDequeue(out var texture)) texture.Dispose();
        }
        session?.Dispose(); pool?.Dispose(); projected?.Dispose(); completed?.Dispose(); context?.Dispose(); device?.Dispose();
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string source, int length, out nint value);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint result);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, uint attribute, out WindowNative.Rect rectangle, int size);
}
