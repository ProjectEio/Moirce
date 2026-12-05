using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Moirce.Windows;

internal sealed class GpuPresenter : IDisposable
{
    private ID3D11Device device = null!;
    private ID3D11DeviceContext context = null!;
    private ID3D11VideoDevice videoDevice = null!;
    private ID3D11VideoContext videoContext = null!;
    private IDXGISwapChain1 swapChain = null!;
    private ID3D11VideoProcessorEnumerator? enumerator;
    private ID3D11VideoProcessor? processor;
    private ID3D11Query query = null!;
    private int outputWidth, outputHeight, inputWidth, inputHeight;
    private Format inputFormat;
    private readonly nint window;
    public GpuPresenter(nint window, GameFrame first)
    {
        this.window = window;
        try
        {
            Marshal.AddRef(first.Device);
            device = new(first.Device);
            context = device.ImmediateContext;
            videoDevice = device.QueryInterface<ID3D11VideoDevice>();
            videoContext = context.QueryInterface<ID3D11VideoContext>();
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
            swapChain = factory.CreateSwapChainForHwnd(device, window, new SwapChainDescription1
            {
                Format = Format.B8G8R8A8_UNorm, BufferCount = 2, BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = new(1, 0), SwapEffect = SwapEffect.FlipDiscard, Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Ignore
            });
            using var dxgiDevice = device.QueryInterface<IDXGIDevice1>();
            dxgiDevice.MaximumFrameLatency = 1;
            query = device.CreateQuery(QueryType.Event);
        }
        catch { Dispose(); throw; }
    }
    public void Present(GameFrame frame)
    {
        if (frame.Device != device.NativePointer) throw new IOException("Preview GPU changed; recreate the video window.");
        WindowNative.Check(WindowNative.GetClientRect(window, out var client));
        if (client.Right < 2 || client.Bottom < 2) return;
        Marshal.AddRef(frame.Texture);
        using var source = new ID3D11Texture2D(frame.Texture);
        var description = source.Description;
        if (outputWidth != client.Right || outputHeight != client.Bottom || inputWidth != description.Width || inputHeight != description.Height || inputFormat != description.Format)
        {
            processor?.Dispose();
            enumerator?.Dispose();
            outputWidth = client.Right;
            outputHeight = client.Bottom;
            inputWidth = (int)description.Width;
            inputHeight = (int)description.Height;
            inputFormat = description.Format;
            swapChain.ResizeBuffers(2, (uint)outputWidth, (uint)outputHeight, Format.Unknown, SwapChainFlags.None).CheckError();
            enumerator = videoDevice.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive, InputWidth = (uint)inputWidth, InputHeight = (uint)inputHeight,
                OutputWidth = (uint)outputWidth, OutputHeight = (uint)outputHeight,
                InputFrameRate = new(60, 1), OutputFrameRate = new(60, 1), Usage = VideoUsage.PlaybackNormal
            });
            processor = videoDevice.CreateVideoProcessor(enumerator, 0);
            videoContext.VideoProcessorSetStreamAutoProcessingMode(processor, 0, false);
        }
        using var backBuffer = swapChain.GetBuffer<ID3D11Texture2D>(0);
        using var renderTarget = device.CreateRenderTargetView(backBuffer);
        context.ClearRenderTargetView(renderTarget, new Color4(0, 0, 0, 1));
        using var input = videoDevice.CreateVideoProcessorInputView(source, enumerator!, new VideoProcessorInputViewDescription
        {
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new() { ArraySlice = frame.SubresourceIndex / description.MipLevels, MipSlice = frame.SubresourceIndex % description.MipLevels }
        });
        using var output = videoDevice.CreateVideoProcessorOutputView(backBuffer, enumerator!, new VideoProcessorOutputViewDescription
        { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        double scale = Math.Min((double)outputWidth / frame.Width, (double)outputHeight / frame.Height);
        int w = (int)(frame.Width * scale), h = (int)(frame.Height * scale);
        int x = (outputWidth - w) / 2, y = (outputHeight - h) / 2;
        var destination = new RawRect(x, y, x + w, y + h);
        videoContext.VideoProcessorSetStreamSourceRect(processor!, 0, true, new RawRect(0, 0, frame.Width, frame.Height));
        videoContext.VideoProcessorSetStreamDestRect(processor!, 0, true, destination);
        videoContext.VideoProcessorSetOutputTargetRect(processor!, true, destination);
        videoContext.VideoProcessorBlt(processor!, output, 0, [new VideoProcessorStream { Enable = true, InputSurface = input }]).CheckError();
        GpuSync.WaitForQuery(context, query, static () => "Preview GPU did not finish using its frame.");
        swapChain.Present(1, PresentFlags.None).CheckError();
    }
    public void Dispose()
    {
        query?.Dispose();
        processor?.Dispose();
        enumerator?.Dispose();
        swapChain?.Dispose();
        videoContext?.Dispose();
        videoDevice?.Dispose();
        context?.Dispose();
        device?.Dispose();
    }
}
