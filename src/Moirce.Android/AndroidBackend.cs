using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Moirce.Windows;

namespace Moirce.Android;

public sealed record AndroidLaunchOptions(string? Serial = null, string? PackageName = null,
    string? Activity = null, string? ApkPath = null);
public sealed record AndroidDeviceStatus(bool VideoRunning, int VideoStarts, long EncodedFrames, int Width, int Height,
    string Transport = "adb", string Encoder = "");

public interface IAndroidDeviceExtension
{
    string Serial { get; }
    AdbClient Adb { get; }
    Task<AndroidDeviceStatus> GetDeviceStatusAsync(CancellationToken cancellationToken = default);
    Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default);
    Task<string> InstallApkAsync(string path, CancellationToken cancellationToken = default);
    Task<string> ShellAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
    Task TapAsync(int x, int y, CancellationToken cancellationToken = default);
    Task SwipeAsync(int x1, int y1, int x2, int y2, int milliseconds = 300, CancellationToken cancellationToken = default);
}

public sealed class AndroidBackend(AdbClient? adb = null) : IGameBackend<AndroidLaunchOptions>
{
    public AdbClient Adb { get; } = adb ?? new();
    public async ValueTask<IGameSession> LaunchAsync(AndroidLaunchOptions? launch = null, CancellationToken cancellationToken = default)
    {
        launch ??= new();
        var devices = await Adb.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        string serial = launch.Serial ?? (devices.Count(d => d.State == "device") == 1
            ? devices.Single(d => d.State == "device").Serial
            : throw new InvalidOperationException("Specify a device serial when zero or multiple authorized devices are connected."));
        if (!devices.Any(d => d.Serial == serial && d.State == "device")) throw new IOException("The selected Android device is offline or unauthorized.");
        var session = new AndroidSession(Adb, serial, launch);
        try { await session.StartAsync(cancellationToken).ConfigureAwait(false); return session; }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
    }
}

internal sealed class AndroidSession(AdbClient adb, string serial, AndroidLaunchOptions launch) : IGameSession, IAndroidDeviceExtension
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly VideoWindowSet windows = new();
    private readonly SemaphoreSlim inputGate = new(1, 1);
    private AndroidVideoHub hub = null!;
    private DeviceClient device = null!;
    private bool disposed;
    private string? component;
    public string Serial => serial;
    public AdbClient Adb => adb;
    public PresentationMode Presentation { get; private set; } = PresentationMode.Foreground;
    public SessionCapabilities Capabilities { get; } = new(false, false, true, true, true, true, true);
    internal async Task StartAsync(CancellationToken token)
    {
        device = await DeviceClient.ConnectAsync(adb, serial, token).ConfigureAwait(false);
        hub = new AndroidVideoHub(device);
        if (launch.ApkPath != null) await InstallApkAsync(launch.ApkPath, token).ConfigureAwait(false);
        if (launch.PackageName != null)
        {
            if (!Regex.IsMatch(launch.PackageName, "^[A-Za-z0-9_.]+$")) throw new ArgumentException("Invalid Android package name.");
            component = launch.Activity == null
                ? await ShellAsync(["cmd", "package", "resolve-activity", "--brief", launch.PackageName], token).ConfigureAwait(false)
                : launch.PackageName + "/" + launch.Activity;
            component = component.Split('\n').Last().Trim();
            if (!component.Contains('/')) throw new IOException("The package has no launchable activity.");
            await StartActivity(token).ConfigureAwait(false);
        }
        else
        {
            string activity = await ShellAsync(["dumpsys", "activity", "activities"], token).ConfigureAwait(false);
            var match = Regex.Match(activity, @"(?:mResumedActivity|topResumedActivity)[^\r\n]*? ([A-Za-z0-9_.]+/[A-Za-z0-9_.$]+)");
            if (match.Success) component = match.Groups[1].Value;
        }
    }
    private async Task StartActivity(CancellationToken token)
    {
        if (component == null) throw new CapabilityUnavailableException("No target activity is known; supply PackageName to enable foreground restoration.");
        string result = await ShellAsync(["am", "start", "-W", "-n", component], token).ConfigureAwait(false);
        if (result.Contains("Error:", StringComparison.OrdinalIgnoreCase)) throw new IOException(result);
    }
    public async ValueTask<GameFrame> CaptureFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await foreach (var frame in hub.Frames(timeout.Token).ConfigureAwait(false)) return frame;
        throw new IOException("The Android stream ended before producing a GPU frame.");
    }
    public async IAsyncEnumerable<GameFrame> StreamFramesAsync(int framesPerSecond = 60,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (framesPerSecond is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        await foreach (var frame in hub.Frames(linked.Token, framesPerSecond).ConfigureAwait(false)) yield return frame;
    }
    public async IAsyncEnumerable<VideoPacket> StreamVideoAsync(VideoOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        options?.Validate();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        await foreach (var packet in hub.Packets(options, linked.Token).ConfigureAwait(false)) yield return packet;
    }
    public async ValueTask SetPresentationAsync(PresentationMode mode, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (mode == Presentation) return;
        if (mode == PresentationMode.Foreground) await StartActivity(cancellationToken).ConfigureAwait(false);
        else await SendInputAsync(new KeyInput("Home"), cancellationToken).ConfigureAwait(false);
        Presentation = mode;
    }
    public async ValueTask SendInputAsync(GameInput input, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[]? secret = device.UdpSecret;
            switch (input)
            {
                case KeyInput key:
                {
                    int code = AndroidKey(key.Key);
                    foreach (byte action in key.Phase == KeyPhase.Press ? new byte[] { 0, 1 } : new[] { (byte)(key.Phase == KeyPhase.Down ? 0 : 1) })
                        await device.SendInputPacketAsync(DeviceProtocol.BuildKey(secret, code, action), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case PointerInput p when p.PointerId is >= 0 and <= 9 && (p.Kind == PointerKind.Touch || p.Button is PointerButton.Left or PointerButton.None):
                {
                    byte action = p.Phase switch { PointerPhase.Down => 0, PointerPhase.Up => 1, PointerPhase.Move => 2, _ => 3 };
                    await device.SendInputPacketAsync(DeviceProtocol.BuildPointer(secret, action, (byte)p.PointerId, p.X, p.Y), cancellationToken).ConfigureAwait(false);
                    return;
                }
                case TextInput t:
                    await device.SendInputPacketAsync(DeviceProtocol.BuildText(secret, t.Text), cancellationToken).ConfigureAwait(false);
                    return;
                case ScrollInput s:
                    await device.SendInputPacketAsync(DeviceProtocol.BuildScroll(secret, s.X, s.Y, s.DeltaX / 120f, s.DeltaY / 120f), cancellationToken).ConfigureAwait(false);
                    return;
                default:
                    throw new CapabilityUnavailableException("The Android device service supports touch contacts (0..9) and primary mouse input.");
            }
        }
        finally { inputGate.Release(); }
    }
    private static int AndroidKey(string key)
    {
        key = key.ToUpperInvariant().Replace("KEYCODE_", "");
        if (key.Length == 1 && key[0] is >= 'A' and <= 'Z') return key[0] - 'A' + 29;
        if (key.Length == 1 && key[0] is >= '0' and <= '9') return key[0] - '0' + 7;
        if (int.TryParse(key, out int numeric)) return numeric;
        return key switch { "HOME" => 3, "BACK" => 4, "ARROWUP" or "DPAD_UP" => 19, "ARROWDOWN" or "DPAD_DOWN" => 20,
            "ARROWLEFT" or "DPAD_LEFT" => 21, "ARROWRIGHT" or "DPAD_RIGHT" => 22, "ENTER" => 66, "BACKSPACE" or "DEL" => 67,
            "ESCAPE" => 111, "TAB" => 61, "SPACE" => 62, "SHIFT" => 59, "CONTROL" => 113, "ALT" => 57,
            _ => throw new ArgumentException("Unknown Android key; a numeric Android keycode is also accepted: " + key) };
    }
    public Task<string> InstallApkAsync(string path, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!File.Exists(path)) throw new FileNotFoundException("APK file does not exist.", path);
        return adb.ExecuteAsync(["-s", serial, "install", "-r", Path.GetFullPath(path)], cancellationToken);
    }
    public async Task<string> ShellAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        return await adb.ShellAsync(serial, arguments, linked.Token).ConfigureAwait(false);
    }
    public async Task TapAsync(int x, int y, CancellationToken cancellationToken = default)
    {
        await SendInputAsync(new PointerInput(PointerPhase.Down, x, y), cancellationToken).ConfigureAwait(false);
        try { await SendInputAsync(new PointerInput(PointerPhase.Up, x, y), cancellationToken).ConfigureAwait(false); }
        catch { await SendInputAsync(new PointerInput(PointerPhase.Cancel, x, y), CancellationToken.None).ConfigureAwait(false); throw; }
    }
    public async Task SwipeAsync(int x1, int y1, int x2, int y2, int milliseconds = 300, CancellationToken cancellationToken = default)
    {
        if (milliseconds is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        await SendInputAsync(new PointerInput(PointerPhase.Down, x1, y1), cancellationToken).ConfigureAwait(false);
        bool released = false;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < milliseconds)
            {
                double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / milliseconds);
                await SendInputAsync(new PointerInput(PointerPhase.Move, (int)(x1 + (x2 - x1) * t), (int)(y1 + (y2 - y1) * t)), cancellationToken).ConfigureAwait(false);
                await Task.Delay(8, cancellationToken).ConfigureAwait(false);
            }
            await SendInputAsync(new PointerInput(PointerPhase.Up, x2, y2), cancellationToken).ConfigureAwait(false); released = true;
        }
        finally { if (!released) await SendInputAsync(new PointerInput(PointerPhase.Cancel, x2, y2), CancellationToken.None).ConfigureAwait(false); }
    }
    public async Task<AndroidDeviceStatus> GetDeviceStatusAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var result = await device.CommandAsync(new { command = "status" }, cancellationToken).ConfigureAwait(false);
        string encoder = result.TryGetProperty("encoder", out var enc) ? enc.GetString() ?? "" : "";
        string transport = result.GetProperty("videoRunning").GetBoolean() && result.TryGetProperty("transport", out var tr)
            ? tr.GetString() ?? device.TransportName
            : device.TransportName;
        return new(result.GetProperty("videoRunning").GetBoolean(), result.GetProperty("videoStarts").GetInt32(),
            result.GetProperty("encodedFrames").GetInt64(), result.GetProperty("width").GetInt32(), result.GetProperty("height").GetInt32(),
            transport, encoder);
    }
    public Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return device.PingAsync(cancellationToken);
    }
    public TExtension? GetExtension<TExtension>() where TExtension : class => this as TExtension;
    public ValueTask<IVideoStream> StartVideoAsync(VideoOptions? options = null, CancellationToken cancellationToken = default) =>
        VideoStream.StartAsync(this, options, cancellationToken, lifetime.Token);
    public ValueTask<IVideoWindow> CreateVideoWindowAsync(VideoWindowOptions? options = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this); options ??= new();
        return windows.AddAsync(() => VideoWindow.CreateAsync(token => hub.Frames(token, options.FramesPerSecond), options,
            lifetime: lifetime.Token, cancellationToken: cancellationToken));
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return; disposed = true;
        lifetime.Cancel();
        try { await windows.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            try { if (hub != null) await hub.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try { if (device != null) await device.DisposeAsync().ConfigureAwait(false); }
                finally { lifetime.Dispose(); }
            }
        }
    }
}
