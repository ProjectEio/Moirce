using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Moirce.Windows;

/// <summary>Reads the rendered client of a window on its owning desktop, including flip-model Unity windows.</summary>
public sealed class RenderedWindowCapture : IAsyncDisposable
{
    private readonly Channel<TaskCompletionSource<GameFrame>> requests = Channel.CreateBounded<TaskCompletionSource<GameFrame>>(1);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly nint window;
    private readonly string desktop;

    public RenderedWindowCapture(string desktopName, nint windowHandle)
    {
        desktop = desktopName;
        window = windowHandle;
        var thread = new Thread(Run) { IsBackground = true, Name = "Moirce rendered client" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public async ValueTask<GameFrame> CaptureAsync(CancellationToken token = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var result = new TaskCompletionSource<GameFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = deadline.Token.Register(() => result.TrySetCanceled(deadline.Token));
        await requests.Writer.WriteAsync(result, deadline.Token).ConfigureAwait(false);
        return await result.Task.ConfigureAwait(false);
    }

    private void Run()
    {
        nint handle = 0;
        Bitmap? bitmap = null;
        try
        {
            handle = WindowNative.Check(WindowNative.OpenDesktop(desktop, 0, false, WindowNative.DesktopAccess));
            WindowNative.Check(WindowNative.SetThreadDesktop(handle));
            using var device = GpuSync.CreateDevice(out var context);
            using var ownedContext = context;
            while (requests.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                while (requests.Reader.TryRead(out var request))
                {
                    if (request.Task.IsCompleted) continue;
                    try
                    {
                        WindowNative.Check(WindowNative.GetClientRect(window, out var rect));
                        if (rect.Right <= 0 || rect.Bottom <= 0) throw new IOException("窗口客户区为空。");
                        if (bitmap == null || bitmap.Width != rect.Right || bitmap.Height != rect.Bottom)
                        {
                            bitmap?.Dispose();
                            bitmap = new Bitmap(rect.Right, rect.Bottom, PixelFormat.Format32bppRgb);
                        }
                        using (var graphics = Graphics.FromImage(bitmap))
                        {
                            var dc = graphics.GetHdc();
                            try { WindowNative.Check(PrintWindow(window, dc, 3)); }
                            finally { graphics.ReleaseHdc(dc); }
                        }
                        var pixels = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                        try
                        {
                            var texture = device.CreateTexture2D(new Texture2DDescription
                            {
                                Width = (uint)bitmap.Width,
                                Height = (uint)bitmap.Height,
                                ArraySize = 1,
                                MipLevels = 1,
                                SampleDescription = new(1, 0),
                                Format = Format.B8G8R8A8_UNorm,
                                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
                            }, new SubresourceData(pixels.Scan0, (uint)pixels.Stride));
                            var frame = new GpuFrame(texture, device.NativePointer, Stopwatch.GetElapsedTime(0));
                            if (!request.TrySetResult(frame)) frame.Dispose();
                        }
                        finally { bitmap.UnlockBits(pixels); }
                    }
                    catch (Exception ex) { request.TrySetException(ex); }
                }
        }
        catch (Exception ex)
        {
            requests.Writer.TryComplete(ex);
            while (requests.Reader.TryRead(out var pending)) pending.TrySetException(ex);
        }
        finally { bitmap?.Dispose(); if (handle != 0) WindowNative.CloseDesktop(handle); stopped.TrySetResult(); }
    }

    [DllImport("user32", SetLastError = true)] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);

    public async ValueTask DisposeAsync()
    {
        requests.Writer.TryComplete();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
    }
}
