using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;

namespace Moirce.Windows;

public sealed class H264GpuDecoder : IDisposable
{
    private readonly ID3D11Device device = null!;
    private readonly IMFDXGIDeviceManager manager = null!;
    private readonly IMFTransform transform = null!;
    private IMFSample? inputSample;
    private IMFMediaBuffer? inputBuffer;
    private int inputCapacity;
    private bool started;
    private int width, height;
    private bool disposed;
    public H264GpuDecoder()
    {
        try
        {
        MFStartup().CheckError(); started = true;
        device = GpuSync.CreateDevice(out var context);
        context.Dispose();
        manager = MFCreateDXGIDeviceManager(); manager.ResetDevice(device).CheckError();
        using var available = MFTEnumEx(TransformCategoryGuids.VideoDecoder, 0x41,
            new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 },
            new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 });
        var activation = available.FirstOrDefault() ?? throw new CapabilityUnavailableException("H.264 Media Foundation decoder is unavailable.");
        transform = activation.ActivateObject<IMFTransform>();
        using var attributes = transform.Attributes;
        if (attributes.GetUInt32(TransformAttributeKeys.D3D11Aware) == 0)
            throw new CapabilityUnavailableException("H.264 decoder is not D3D11-aware.");
        attributes.Set(new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee"), 1u).CheckError();
        transform.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)manager.NativePointer);
        using var input = MFCreateMediaType();
        input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        input.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264).CheckError();
        transform.SetInputType(0, input, 0);
        SelectOutputType();
        transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        }
        catch { Dispose(); throw; }
    }
    private void SelectOutputType()
    {
        for (int i = 0; ; i++)
        {
            using var type = transform.GetOutputAvailableType(0, i);
            if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12) continue;
            transform.SetOutputType(0, type, 0);
            ulong size = type.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            width = (int)(size >> 32); height = (int)(size & 0xffffffff);
            foreach (Guid aperture in new[] { MediaTypeAttributeKeys.MinimumDisplayAperture, MediaTypeAttributeKeys.GeometricAperture })
            {
                if (type.GetBlobSize(aperture, out uint length).Failure || length != 16) continue;
                byte[] area = type.GetBlob(aperture);
                int visibleWidth = BitConverter.ToInt32(area, 8), visibleHeight = BitConverter.ToInt32(area, 12);
                if (visibleWidth > 0 && visibleHeight > 0 && visibleWidth <= width && visibleHeight <= height)
                { width = visibleWidth; height = visibleHeight; break; }
            }
            return;
        }
    }
    public GameFrame? Decode(VideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (inputSample == null || inputBuffer == null || packet.Data.Length > inputCapacity)
        {
            inputSample?.Dispose();
            inputBuffer?.Dispose();
            inputCapacity = Math.Max(packet.Data.Length, 256 * 1024);
            inputSample = MFCreateSample();
            inputBuffer = MFCreateMemoryBuffer(inputCapacity);
            inputSample.AddBuffer(inputBuffer);
        }
        inputBuffer.Lock(out nint address, out _, out _);
        try
        {
            unsafe { packet.Data.Span.CopyTo(new Span<byte>((void*)address, packet.Data.Length)); }
        }
        finally { inputBuffer.Unlock(); }
        inputBuffer.CurrentLength = packet.Data.Length;
        inputSample.SampleTime = packet.Timestamp.Ticks;
        _ = inputSample.DeleteAllItems();
        if (packet.IsKeyFrame) inputSample.Set(SampleAttributeKeys.CleanPoint, 1u).CheckError();
        if (packet.Discontinuity) inputSample.Set(SampleAttributeKeys.Discontinuity, 1u).CheckError();
        transform.ProcessInput(0, inputSample, 0);
        while (true)
        {
            var output = new OutputDataBuffer { StreamID = 0 };
            var result = transform.ProcessOutput(ProcessOutputFlags.None, 1, ref output, out _);
            output.Events?.Dispose();
            if (result.Code == unchecked((int)0xC00D6D72)) { output.Sample?.Dispose(); return null; }
            if (result.Code == unchecked((int)0xC00D6D61)) { output.Sample?.Dispose(); SelectOutputType(); continue; }
            result.CheckError();
            var sample = output.Sample;
            try
            {
                using var buffer = sample.GetBufferByIndex(0);
                using var gpuBuffer = buffer.QueryInterfaceOrNull<IMFDXGIBuffer>();
                if (gpuBuffer == null) throw new CapabilityUnavailableException("Decoder produced CPU pixels; this backend requires hardware GPU output.");
                nint texture = gpuBuffer.GetResource(typeof(ID3D11Texture2D).GUID);
                uint subresource = gpuBuffer.SubresourceIndex;
                return new GpuFrame(new ID3D11Texture2D(texture), device.NativePointer, packet.Timestamp,
                    owned => { owned.Dispose(); sample.Dispose(); }, width, height, subresource);
            }
            catch { sample.Dispose(); throw; }
        }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        try { transform?.ProcessMessage(TMessageType.MessageCommandFlush, 0); }
        finally
        {
            inputSample?.Dispose();
            inputBuffer?.Dispose();
            transform?.Dispose();
            manager?.Dispose();
            device?.Dispose();
            if (started) { MFShutdown(); started = false; }
        }
    }
}
