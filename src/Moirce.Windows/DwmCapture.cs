using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Moirce.Windows;

/// <summary>Capture the client area as an owned GPU snapshot. Thread must belong to the target desktop.</summary>
public sealed class DwmCapture : IDisposable
{
    private readonly object gate = new();
    private readonly GetSurface getSurface;
    private readonly nint module;
    private readonly Queue<ID3D11Texture2D> pool = new();
    private ID3D11Device? device;
    private ID3D11DeviceContext? context;
    private ID3D11Texture2D? source;
    private ID3D11Query? completed;
    private nint sharedHandle;
    private long adapterLuid;
    private int outstanding;
    private bool disposed;
    public ulong UpdateId { get; private set; }

    public DwmCapture()
    {
        module = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "user32.dll"));
        if (!NativeLibrary.TryGetExport(module, "DwmGetDxSharedSurface", out nint address))
        {
            NativeLibrary.Free(module);
            throw new CapabilityUnavailableException("This Windows build has no DwmGetDxSharedSurface export.");
        }
        getSurface = Marshal.GetDelegateForFunctionPointer<GetSurface>(address);
    }

    public GameFrame Capture(nint window, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (outstanding >= 3) throw new InvalidOperationException("Dispose a GPU frame before acquiring another; maximum three outstanding snapshots.");
            nint handle = 0; long luid = 0; uint format = 0, flags = 0; ulong update = 0;
            if (getSurface(window, ref handle, ref luid, ref format, ref flags, ref update) == 0 || handle == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DWM shared surface unavailable for this window.");
            if (device == null || luid != adapterLuid)
            {
                ReleaseDevice();
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (uint index = 0; ; index++)
                {
                    var found = factory.EnumAdapters1(index, out var adapter);
                    if (found.Failure) throw new CapabilityUnavailableException("No adapter matches the DWM surface.");
                    using (adapter)
                    {
                        if (adapter.Description1.Luid != luid) continue;
                        device = GpuSync.CreateDevice(out context, adapter);
                    }
                    completed = device.CreateQuery(QueryType.Event);
                    adapterLuid = luid;
                    break;
                }
            }
            if (source == null || sharedHandle != handle)
            {
                source?.Dispose(); source = device.OpenSharedResource<ID3D11Texture2D>(handle); sharedHandle = handle;
            }
            UpdateId = update;
            var region = WindowNative.ClientArea(window);
            var sourceDesc = source.Description;
            if (region.Width <= 0 || region.Height <= 0 || region.X < 0 || region.Y < 0 ||
                region.X + region.Width > sourceDesc.Width || region.Y + region.Height > sourceDesc.Height)
                throw new IOException("Window geometry changed during capture; retry on the next frame.");
            ID3D11Texture2D? output = null;
            while (pool.TryDequeue(out var candidate))
            {
                var desc = candidate.Description;
                if (desc.Width == region.Width && desc.Height == region.Height && desc.Format == sourceDesc.Format)
                { output = candidate; break; }
                candidate.Dispose();
            }
            output ??= device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)region.Width, Height = (uint)region.Height, MipLevels = 1, ArraySize = 1,
                Format = sourceDesc.Format, SampleDescription = new SampleDescription(1, 0),
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget
            });
            try
            {
                // One GPU crop/copy gives the caller stable ownership; no staging texture or image readback.
                context!.CopySubresourceRegion(output, 0, 0, 0, 0, source, 0,
                    new Box(region.X, region.Y, 0, region.X + region.Width, region.Y + region.Height, 1));
                GpuSync.WaitForQuery(context, completed!, () => $"GPU snapshot did not finish (device status: {device.DeviceRemovedReason}).");
                outstanding++;
                long frameLuid = adapterLuid;
                return new GpuFrame(output, device.NativePointer, TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency),
                    texture =>
                    {
                        lock (gate)
                        {
                            outstanding--;
                            if (disposed || adapterLuid != frameLuid) texture.Dispose(); else pool.Enqueue(texture);
                        }
                    });
            }
            catch { output.Dispose(); throw; }
        }
    }
    private void ReleaseDevice()
    {
        while (pool.TryDequeue(out var texture)) texture.Dispose();
        completed?.Dispose(); completed = null;
        source?.Dispose(); source = null; sharedHandle = 0;
        context?.Dispose(); context = null;
        device?.Dispose(); device = null;
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true; ReleaseDevice(); NativeLibrary.Free(module);
        }
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    private delegate int GetSurface(nint window, ref nint surface, ref long adapterLuid,
        ref uint format, ref uint flags, ref ulong updateId);
}
