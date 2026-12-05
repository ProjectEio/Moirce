namespace Moirce;

public enum PresentationMode { Background, Foreground }
public enum PointerPhase { Move, Down, Up, Cancel }
public enum PointerButton { None, Left, Right, Middle }
public enum PointerKind { Mouse, Touch }
public enum KeyPhase { Down, Up, Press }
public enum VideoCodec { H264 }
public enum FrameStorage { D3D11Texture }
public enum GpuPixelFormat { Rgba8 = 28, Bgra8 = 87, Nv12 = 103 }

public abstract record GameInput;
public sealed record PointerInput(PointerPhase Phase, int X, int Y,
    PointerButton Button = PointerButton.Left, int PointerId = 0, PointerKind Kind = PointerKind.Mouse) : GameInput;
public sealed record ScrollInput(int X, int Y, int DeltaX, int DeltaY) : GameInput;
public sealed record KeyInput(string Key, KeyPhase Phase = KeyPhase.Press) : GameInput;
public sealed record TextInput(string Text) : GameInput;

public sealed record SessionCapabilities(bool BackgroundCapture, bool BackgroundInput,
    bool Touch, bool Mouse, bool Keyboard, bool Text, bool Scroll,
    string PresentationSemantics, IReadOnlyList<string> Limitations);

public sealed record VideoOptions(int FramesPerSecond = 30, int Bitrate = 8_000_000,
    int KeyFrameInterval = 60)
{
    public void Validate()
    {
        if (FramesPerSecond is < 1 or > 120 || Bitrate is < 64_000 or > 100_000_000 || KeyFrameInterval < 1)
            throw new ArgumentOutOfRangeException(nameof(VideoOptions));
    }
}

/// <summary>A compressed access unit. Data contains owned bytes and remains valid after the next read.</summary>
public sealed record VideoPacket(ReadOnlyMemory<byte> Data, TimeSpan Timestamp,
    bool IsKeyFrame, bool Discontinuity = false, VideoCodec Codec = VideoCodec.H264);

/// <summary>Caller owns each frame. Dispose only after GPU work using it has completed.</summary>
public abstract class GameFrame : IDisposable
{
    public abstract int Width { get; }
    public abstract int Height { get; }
    public abstract TimeSpan Timestamp { get; }
    public abstract GpuPixelFormat Format { get; }
    public abstract uint SubresourceIndex { get; }
    public FrameStorage Storage => FrameStorage.D3D11Texture;
    /// <summary>Borrowed ID3D11Texture2D pointer. Never Marshal.Release this pointer.</summary>
    public abstract nint Texture { get; }
    /// <summary>Borrowed ID3D11Device pointer, on the same adapter as Texture.</summary>
    public abstract nint Device { get; }
    public abstract void Dispose();
}

public interface IGameSession : IAsyncDisposable
{
    SessionCapabilities Capabilities { get; }
    PresentationMode Presentation { get; }
    ValueTask<GameFrame> CaptureFrameAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<GameFrame> StreamFramesAsync(int framesPerSecond = 60, CancellationToken cancellationToken = default);
    IAsyncEnumerable<VideoPacket> StreamVideoAsync(VideoOptions? options = null, CancellationToken cancellationToken = default);
    ValueTask<IVideoStream> StartVideoAsync(VideoOptions? options = null, CancellationToken cancellationToken = default) =>
        VideoStream.StartAsync(this, options, cancellationToken);
    ValueTask<IVideoWindow> CreateVideoWindowAsync(VideoWindowOptions? options = null, CancellationToken cancellationToken = default);
    ValueTask SetPresentationAsync(PresentationMode mode, CancellationToken cancellationToken = default);
    ValueTask SendInputAsync(GameInput input, CancellationToken cancellationToken = default);
    TExtension? GetExtension<TExtension>() where TExtension : class;
}

public interface IGameBackend<in TLaunch> where TLaunch : class
{
    ValueTask<IGameSession> LaunchAsync(TLaunch? launch = null, CancellationToken cancellationToken = default);
}

public sealed class CapabilityUnavailableException(string message) : NotSupportedException(message);

public enum VideoWindowMode { GpuPreview, EmbedNativeWindow }
public sealed record VideoWindowOptions(int Width = 960, int Height = 540, string Title = "Moirce",
    nint ParentWindow = 0, VideoWindowMode Mode = VideoWindowMode.GpuPreview, int FramesPerSecond = 60, bool Visible = true);
public interface IVideoWindow : IAsyncDisposable
{
    nint Handle { get; }
    VideoWindowMode Mode { get; }
    Task Completion { get; }
    ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default);
}
public interface IVideoStream : IAsyncDisposable
{
    IAsyncEnumerable<VideoPacket> ReadPacketsAsync(CancellationToken cancellationToken = default);
    Task Completion { get; }
    ValueTask StopAsync();
}
