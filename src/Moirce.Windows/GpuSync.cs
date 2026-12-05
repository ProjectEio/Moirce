using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Moirce.Windows;

internal static class GpuSync
{
    internal static ID3D11Device CreateDevice(out ID3D11DeviceContext context, IDXGIAdapter1? adapter = null)
    {
        D3D11.D3D11CreateDevice(adapter, adapter == null ? DriverType.Hardware : DriverType.Unknown,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [FeatureLevel.Level_11_0], out var device, out context).CheckError();
        try
        {
            using var multithread = device.QueryInterface<ID3D11Multithread>();
            multithread.SetMultithreadProtected(true);
            return device;
        }
        catch
        {
            context.Dispose();
            device.Dispose();
            throw;
        }
    }

    internal static void WaitForQuery(ID3D11DeviceContext context, ID3D11Query query, Func<string> timeoutMessage,
        AsyncGetDataFlags flags = AsyncGetDataFlags.None, int timeoutMs = 2000)
    {
        context.End(query);
        context.Flush();
        var spin = new SpinWait();
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!context.IsDataAvailable(query, flags))
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException(timeoutMessage());
            if (spin.Count < 32) spin.SpinOnce();
            else Thread.Sleep(1);
        }
    }
}
