using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;

namespace Moirce.Windows;

/// <summary>GPU BGRA -> NV12 -> hardware H.264. Only compressed packets are copied to managed memory.</summary>
public sealed class GpuVideoEncoder : IDisposable
{
    private bool started;
    private readonly ID3D11Device device = null!;
    private readonly ID3D11DeviceContext context = null!;
    private readonly ID3D11VideoDevice videoDevice = null!;
    private readonly ID3D11VideoContext videoContext = null!;
    private readonly ID3D11VideoProcessorEnumerator enumerator = null!;
    private readonly ID3D11VideoProcessor processor = null!;
    private readonly ID3D11Query finished = null!;
    private readonly IMFDXGIDeviceManager manager = null!;
    private readonly IMFTransform transform = null!;
    private readonly IMFMediaEventGenerator events = null!;
    private readonly IMFVideoSampleAllocatorEx allocator = null!;
    private IMFActivate? selectedActivation;
    private bool streamingStarted, drained;
    private readonly VideoOptions options;
    private readonly int width, height;
    private int inputTickets, outputTickets;
    private long frames, outputs;
    private bool disposed;
    public string EncoderName { get; }

    public GpuVideoEncoder(GameFrame first, VideoOptions options)
    {
        options.Validate(); this.options = options;
        width = first.Width & ~1; height = first.Height & ~1;
        if (width < 2 || height < 2) throw new ArgumentException("Video dimensions must be at least 2x2.");
        try
        {
        MFStartup().CheckError(); started = true;
        Marshal.AddRef(first.Device); device = new ID3D11Device(first.Device);
        context = device.ImmediateContext;
        videoDevice = device.QueryInterface<ID3D11VideoDevice>();
        videoContext = context.QueryInterface<ID3D11VideoContext>();
        enumerator = videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputWidth = (uint)first.Width, InputHeight = (uint)first.Height,
            OutputWidth = (uint)width, OutputHeight = (uint)height,
            InputFrameRate = new Rational((uint)options.FramesPerSecond, 1),
            OutputFrameRate = new Rational((uint)options.FramesPerSecond, 1), Usage = VideoUsage.PlaybackNormal
        });
        processor = videoDevice.CreateVideoProcessor(enumerator, 0);
        videoContext.VideoProcessorSetStreamAutoProcessingMode(processor, 0, false);
        videoContext.VideoProcessorSetStreamColorSpace(processor, 0, new VideoProcessorColorSpace { RGB_Range = 0 });
        videoContext.VideoProcessorSetOutputColorSpace(processor, new VideoProcessorColorSpace { YCbCr_Matrix = 1, Nominal_Range = 1 });
        finished = device.CreateQuery(QueryType.Event);
        manager = MFCreateDXGIDeviceManager(); manager.ResetDevice(device).CheckError();
        allocator = new IMFVideoSampleAllocatorEx(MFCreateVideoSampleAllocatorEx(typeof(IMFVideoSampleAllocatorEx).GUID));
        allocator.SetDirectXManager(manager);
        using var allocatorAttributes = MFCreateAttributes(2);
        allocatorAttributes.Set(TransformAttributeKeys.D3D11Bindflags, (uint)BindFlags.RenderTarget).CheckError();
        allocatorAttributes.Set(TransformAttributeKeys.D3D11Usage, (uint)ResourceUsage.Default).CheckError();
        using var allocatorType = VideoType(VideoFormatGuids.NV12, width, height, options.FramesPerSecond);
        allocator.InitializeSampleAllocatorEx(4, 8, allocatorAttributes, allocatorType);
        (transform, EncoderName) = CreateTransform();
        events = transform.QueryInterface<IMFMediaEventGenerator>();
        transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        streamingStarted = true;
        }
        catch { Dispose(); throw; }
    }

    private (IMFTransform, string) CreateTransform()
    {
        using var available = MFTEnumEx(TransformCategoryGuids.VideoEncoder, 0x44,
            new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 },
            new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 });
        var failures = new List<string>();
        foreach (var activation in available)
        {
            IMFTransform? candidate = null;
            string name = activation.GetString(TransformAttributeKeys.MftFriendlyNameAttribute);
            string stage = "activate";
            try
            {
                candidate = activation.ActivateObject<IMFTransform>();
                stage = "attributes";
                using var attributes = candidate.Attributes;
                if (attributes.GetUInt32(TransformAttributeKeys.D3D11Aware) == 0)
                    throw new CapabilityUnavailableException("Encoder cannot accept D3D11 surfaces.");
                attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u).CheckError();
                attributes.Set(new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee"), 1u).CheckError();
                stage = "device manager";
                candidate.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)manager.NativePointer);
                stage = "GOP size";
                SetCodecValue(candidate.NativePointer, new("95f31b26-95a4-41aa-9303-246a7fc6eef1"), (uint)options.KeyFrameInterval);
                using var output = VideoType(VideoFormatGuids.H264, width, height, options.FramesPerSecond);
                output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)options.Bitrate).CheckError();
                // Baseline excludes B pictures without relying on a vendor-specific codec option.
                output.Set(MediaTypeAttributeKeys.Mpeg2Profile, 66u).CheckError();
                stage = "output type";
                candidate.SetOutputType(0, output, 0);
                using var input = VideoType(VideoFormatGuids.NV12, width, height, options.FramesPerSecond);
                stage = "input type";
                candidate.SetInputType(0, input, 0);
                Marshal.AddRef(activation.NativePointer);
                selectedActivation = new IMFActivate(activation.NativePointer);
                return (candidate, name);
            }
            catch (Exception error)
            {
                try { if (candidate != null) activation.ShutdownObject(); }
                finally { candidate?.Dispose(); }
                failures.Add($"{name} ({stage}): {error.Message}");
            }
        }
        throw new CapabilityUnavailableException("No compatible D3D11 hardware H.264 encoder. " + string.Join("; ", failures));
    }

    internal static IMFMediaType VideoType(Guid format, int width, int height, int fps)
    {
        var type = MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        type.Set(MediaTypeAttributeKeys.Subtype, format).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)(uint)width << 32) | (uint)height).CheckError();
        type.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)(uint)fps << 32) | 1).CheckError();
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, (1UL << 32) | 1).CheckError();
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u).CheckError();
        return type;
    }

    private void PollEvents()
    {
        while (true)
        {
            IMFMediaEvent notification;
            try { notification = events.GetEvent(1); }
            catch (Exception error) when (error.HResult == unchecked((int)0xC00D3E80)) { return; }
            using (notification)
            {
                notification.Status.CheckError();
                if (notification.EventType == MediaEventTypes.TransformNeedInput) inputTickets++;
                else if (notification.EventType == MediaEventTypes.TransformHaveOutput) outputTickets++;
                else if (notification.EventType == MediaEventTypes.TransformDrainComplete) drained = true;
            }
        }
    }

    private void Submit(GameFrame frame)
    {
        if ((frame.Width & ~1) != width || (frame.Height & ~1) != height || frame.Device != device.NativePointer)
            throw new IOException("Video size or GPU changed. Restart the video stream to renegotiate its format.");
        Marshal.AddRef(frame.Texture);
        using var source = new ID3D11Texture2D(frame.Texture);
        // MF recycles these surfaces only after all encoder references have been released.
        using var sample = allocator.AllocateSample();
        using var buffer = sample.GetBufferByIndex(0);
        using var dxgiBuffer = buffer.QueryInterface<IMFDXGIBuffer>();
        using var converted = new ID3D11Texture2D(dxgiBuffer.GetResource(typeof(ID3D11Texture2D).GUID));
        using var sourceView = videoDevice.CreateVideoProcessorInputView(source, enumerator,
            new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView { ArraySlice = frame.SubresourceIndex / source.Description.MipLevels,
                    MipSlice = frame.SubresourceIndex % source.Description.MipLevels } });
        using var targetView = videoDevice.CreateVideoProcessorOutputView(converted, enumerator,
            new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        videoContext.VideoProcessorBlt(processor, targetView, 0,
            [new VideoProcessorStream { Enable = true, InputSurface = sourceView }]).CheckError();
        // Ensure the caller can recycle its frame once Submit returns.
        GpuSync.WaitForQuery(context, finished,
            () => $"GPU color conversion timed out. Device: {device.DeviceRemovedReason}; query: {context.GetData(finished, 0, 0, AsyncGetDataFlags.None)}");
        sample.SampleTime = frames * TimeSpan.TicksPerSecond / options.FramesPerSecond;
        sample.SampleDuration = TimeSpan.TicksPerSecond / options.FramesPerSecond;
        transform.ProcessInput(0, sample, 0);
        frames++; inputTickets--;
    }

    private VideoPacket ReadOutput()
    {
        var data = new OutputDataBuffer { StreamID = 0 };
        var info = transform.GetOutputStreamInfo(0);
        if ((info.Flags & 0x100) == 0)
        {
            data.Sample = MFCreateSample();
            using var memory = MFCreateMemoryBuffer(Math.Max(info.Size, width * height));
            data.Sample.AddBuffer(memory);
        }
        try
        {
            transform.ProcessOutput(ProcessOutputFlags.None, 1, ref data, out _).CheckError();
            outputTickets--;
            outputs++;
            using var buffer = data.Sample.ConvertToContiguousBuffer();
            buffer.Lock(out nint bytes, out _, out int count);
            byte[] result = new byte[count];
            try { Marshal.Copy(bytes, result, 0, count); } finally { buffer.Unlock(); }
            bool key = data.Sample.GetUInt32(SampleAttributeKeys.CleanPoint, out uint clean).Success && clean != 0;
            return new VideoPacket(result, TimeSpan.FromTicks(data.Sample.SampleTime), key);
        }
        finally { data.Sample?.Dispose(); data.Events?.Dispose(); }
    }

    public static async IAsyncEnumerable<VideoPacket> StreamAsync(
        Func<CancellationToken, ValueTask<GameFrame>> capture, VideoOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var first = await capture(cancellationToken).ConfigureAwait(false);
        using var encoder = new GpuVideoEncoder(first, options);
        var clock = Stopwatch.StartNew();
        bool firstPending = true; long lastProgress = Environment.TickCount64;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            encoder.PollEvents();
            if (encoder.outputTickets > 0)
            {
                yield return encoder.ReadOutput(); lastProgress = Environment.TickCount64;
            }
            else if (encoder.inputTickets > 0 && encoder.frames - encoder.outputs < 8 && clock.Elapsed.TotalSeconds >= (double)encoder.frames / options.FramesPerSecond)
            {
                if (firstPending) { encoder.Submit(first); first.Dispose(); firstPending = false; }
                else { using var frame = await capture(cancellationToken).ConfigureAwait(false); encoder.Submit(frame); }
            }
            else
            {
                if (Environment.TickCount64 - lastProgress > 5000) throw new TimeoutException("Hardware encoder stopped producing events.");
                await Task.Delay(2, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void SetCodecValue(nint transform, Guid key, uint value)
    {
        Guid iid = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(transform, in iid, out nint codec));
        try
        {
            var set = Marshal.GetDelegateForFunctionPointer<SetCodec>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(codec), 9 * IntPtr.Size));
            var variant = new CodecVariant { Type = 19, Value = value };
            Marshal.ThrowExceptionForHR(set(codec, in key, ref variant));
        }
        finally { Marshal.Release(codec); }
    }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct CodecVariant
    { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public uint Value; }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetCodec(nint self, in Guid key, ref CodecVariant value);

    public void Dispose()
    {
        if (disposed) return; disposed = true;
        try
        {
            if (transform != null)
            {
                try
                {
                    if (streamingStarted)
                    {
                        transform.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0);
                        transform.ProcessMessage(TMessageType.MessageCommandDrain, 0);
                        long deadline = Environment.TickCount64 + 3000;
                        while (!drained || outputTickets > 0)
                        {
                            PollEvents();
                            if (outputTickets > 0) _ = ReadOutput();
                            else if (!drained)
                            {
                                if (Environment.TickCount64 >= deadline) throw new TimeoutException("Hardware encoder did not finish draining during stop.");
                                Thread.Sleep(1);
                            }
                        }
                        transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0);
                    }
                }
                finally { selectedActivation?.ShutdownObject(); }
            }
        }
        finally
        {
            events?.Dispose(); transform?.Dispose(); selectedActivation?.Dispose(); allocator?.Dispose(); manager?.Dispose();
            finished?.Dispose(); processor?.Dispose(); enumerator?.Dispose(); videoContext?.Dispose(); videoDevice?.Dispose(); context?.Dispose(); device?.Dispose();
            if (started) { MFShutdown(); started = false; }
        }
    }
}
