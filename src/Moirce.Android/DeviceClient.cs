using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Moirce.Android;

internal sealed class DeviceClient : IAsyncDisposable
{
    private readonly AdbClient adb;
    private readonly string serial, name = "moirce_" + Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim controlGate = new(1, 1);
    private readonly SemaphoreSlim inputGate = new(1, 1);
    private NetworkStream control = null!;
    private NetworkStream? inputStream;
    private NetworkStream? directInputStream;
    private UdpClient? inputUdp;
    private IPEndPoint? udpEndpoint;
    private IPAddress? directAddress;
    private int tcpPort;
    private byte[] secret = [];
    private Process process = null!;
    private Task<string> errors = null!, output = null!;
    private bool disposed;

    internal string TransportName => udpEndpoint != null ? "udp" : directAddress != null ? "tcp" : "adb";
    internal byte[]? UdpSecret => inputUdp != null ? secret : null;

    private DeviceClient(AdbClient adb, string serial) { this.adb = adb; this.serial = serial; }

    public static async Task<DeviceClient> ConnectAsync(AdbClient adb, string serial, CancellationToken cancellationToken)
    {
        var client = new DeviceClient(adb, serial);
        try { await client.StartAsync(cancellationToken).ConfigureAwait(false); return client; }
        catch { await client.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task StartAsync(CancellationToken cancellationToken)
    {
        using var resource = typeof(DeviceClient).Assembly.GetManifestResourceStream("Moirce.Android.device.jar")
            ?? throw new IOException("The packaged Android device service is missing.");
        using var memory = new MemoryStream(); await resource.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        byte[] bytes = memory.ToArray(); string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Moirce", "device");
        Directory.CreateDirectory(folder);
        string local = Path.Combine(folder, hash + ".jar"), remote = "/data/local/tmp/moirce-device-" + hash + ".jar";
        if (!File.Exists(local)) await File.WriteAllBytesAsync(local, bytes, cancellationToken).ConfigureAwait(false);
        string present = await adb.ShellAsync(serial, ["sh", "-c", $"[ -f {remote} ] && echo present || true"], cancellationToken).ConfigureAwait(false);
        if (present != "present") await adb.ExecuteAsync(["-s", serial, "push", local, remote], cancellationToken).ConfigureAwait(false);
        process = adb.Start(["-s", serial, "shell", "--", "sh", "-c", AdbClient.ShellQuote($"CLASSPATH={remote} exec app_process / io.moirce.DeviceService {name}")]);
        errors = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(TimeSpan.FromSeconds(12));
        while (true)
        {
            string? line = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (line == null) throw new IOException("Android device service exited: " + await errors.ConfigureAwait(false));
            if (line.TrimEnd('\r') == "READY") break;
        }
        output = process.StandardOutput.ReadToEndAsync();
        control = await OpenSocketAsync("control", deadline.Token).ConfigureAwait(false);

        var hello = await CommandAsync(new { command = "hello" }, cancellationToken).ConfigureAwait(false);
        if (hello.GetProperty("version").GetInt32() != 1) throw new IOException("Unsupported Moirce device protocol version.");

        secret = Convert.FromHexString(hello.GetProperty("secret").GetString()!);
        bool isLoopback = serial.StartsWith("127.0.0.1:", StringComparison.Ordinal) || serial.StartsWith("localhost:", StringComparison.Ordinal)
            || serial.StartsWith("emulator-", StringComparison.Ordinal);
        if (!isLoopback)
        {
            int udpPort = hello.GetProperty("udpPort").GetInt32();
            tcpPort = hello.GetProperty("tcpPort").GetInt32();
            var ips = new List<string>();
            if (TryExtractIp(serial, out string serialIp)) ips.Add(serialIp);
            foreach (var item in hello.GetProperty("ips").EnumerateArray())
            {
                if (item.GetString() is { } ip && !ips.Contains(ip)) ips.Add(ip);
            }
            if (ips.Count > 0)
            {
                await Task.WhenAll(
                    TryConnectUdpAsync(ips, udpPort, cancellationToken),
                    TryConnectTcpAsync(ips, tcpPort, cancellationToken)).ConfigureAwait(false);
            }
        }
        if (inputUdp == null && directInputStream == null)
            inputStream = await OpenSocketAsync("input", cancellationToken).ConfigureAwait(false);
    }

    private static bool TryExtractIp(string serial, out string ip)
    {
        ip = "";
        int colon = serial.LastIndexOf(':');
        if (colon <= 0) return false;
        string candidate = serial[..colon];
        if (!IPAddress.TryParse(candidate, out _)) return false;
        ip = candidate;
        return true;
    }

    private static void DisableConnReset(UdpClient udp)
    {
        if (OperatingSystem.IsWindows())
            udp.Client.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, [0], null);
    }

    private async Task TryConnectUdpAsync(List<string> ips, int udpPort, CancellationToken cancellationToken)
    {
        if (ips.Count == 0 || udpPort <= 0 || secret.Length != 16) return;
        var udp = new UdpClient(0);
        try
        {
            DisableConnReset(udp);
            udp.Client.SendBufferSize = 256 * 1024;
            udp.Client.ReceiveBufferSize = 256 * 1024;
            var targets = new List<IPEndPoint>();
            foreach (string text in ips)
            {
                if (IPAddress.TryParse(text, out var addr)) targets.Add(new IPEndPoint(addr, udpPort));
            }
            if (targets.Count == 0 || targets.Count > 64) { udp.Dispose(); return; }

            long baseTicks = Stopwatch.GetTimestamp() & 0x00FF_FFFF_FFFF_FFFFL;
            using var udpTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            udpTimeout.CancelAfter(180);
            for (int round = 0; round < 2; round++)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    byte[] ping = DeviceProtocol.BuildPing(secret, baseTicks | ((long)i << 56));
                    try { await udp.SendAsync(ping, targets[i], udpTimeout.Token).ConfigureAwait(false); }
                    catch (SocketException) { }
                }
                while (!udpTimeout.IsCancellationRequested)
                {
                    try
                    {
                        using var step = CancellationTokenSource.CreateLinkedTokenSource(udpTimeout.Token);
                        step.CancelAfter(90);
                        var reply = await udp.ReceiveAsync(step.Token).ConfigureAwait(false);
                        if (reply.Buffer.Length >= 17 && reply.Buffer[0] == 0x81)
                        {
                            long echoed = BinaryPrimitives.ReadInt64BigEndian(reply.Buffer.AsSpan(1));
                            int idx = (int)((ulong)echoed >> 56);
                            if ((echoed & 0x00FF_FFFF_FFFF_FFFFL) == baseTicks && idx >= 0 && idx < targets.Count)
                            {
                                udpEndpoint = targets[idx];
                                inputUdp = udp;
                                return;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!udpTimeout.IsCancellationRequested) { break; }
                    catch (SocketException) { }
                }
            }
            udp.Dispose();
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException)
        {
            udp.Dispose();
        }
    }

    private async Task TryConnectTcpAsync(List<string> ips, int port, CancellationToken cancellationToken)
    {
        if (ips.Count == 0 || port <= 0 || secret.Length != 16) return;
        foreach (string text in ips)
        {
            if (!IPAddress.TryParse(text, out var addr)) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(200);
            try
            {
                var stream = await OpenDirectTcpAsync(addr, port, role: 1, receiveBufferSize: 65536, timeout.Token).ConfigureAwait(false);
                directAddress = addr;
                directInputStream = stream;
                return;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException) { }
        }
    }

    private Task<NetworkStream> OpenDirectTcpAsync(IPAddress address, int port, byte role, int receiveBufferSize, CancellationToken cancellationToken) =>
        ConnectStreamAsync(s => s.ConnectAsync(address, port, cancellationToken), receiveBufferSize, async stream =>
        {
            byte[] handshake = new byte[17];
            secret.CopyTo(handshake, 0);
            handshake[16] = role;
            await stream.WriteAsync(handshake, cancellationToken).ConfigureAwait(false);
            if (role == 1)
            {
                byte[] ack = new byte[1];
                await stream.ReadExactlyAsync(ack, cancellationToken).ConfigureAwait(false);
                if (ack[0] != 0x80) throw new IOException("Invalid direct TCP handshake reply.");
            }
        });

    private Task<NetworkStream> OpenSocketAsync(string kind, CancellationToken cancellationToken) =>
        ConnectStreamAsync(s => s.ConnectAsync(adb.ServerHost, adb.ServerPort, cancellationToken), kind == "video" ? 4 * 1024 * 1024 : 65536, async stream =>
        {
            await Request(stream, "host:transport:" + serial, cancellationToken).ConfigureAwait(false);
            await Request(stream, "localabstract:" + name + "_" + kind, cancellationToken).ConfigureAwait(false);
        });

    private static async Task<NetworkStream> ConnectStreamAsync(Func<Socket, ValueTask> connect, int receiveBufferSize, Func<NetworkStream, Task> setup)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveBufferSize = receiveBufferSize
        };
        NetworkStream? stream = null;
        try
        {
            await connect(socket).ConfigureAwait(false);
            stream = new NetworkStream(socket, true);
            await setup(stream).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            if (stream != null) stream.Dispose();
            else socket.Dispose();
            throw;
        }
    }

    private static async Task Request(NetworkStream stream, string request, CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(request);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(payload.Length.ToString("X4")), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        byte[] status = new byte[4];
        await stream.ReadExactlyAsync(status, cancellationToken).ConfigureAwait(false);
        if (Encoding.ASCII.GetString(status) == "OKAY") return;
        if (Encoding.ASCII.GetString(status) != "FAIL") throw new IOException("Invalid ADB server response.");
        await stream.ReadExactlyAsync(status, cancellationToken).ConfigureAwait(false);
        int length = Convert.ToInt32(Encoding.ASCII.GetString(status), 16);
        byte[] error = new byte[length];
        await stream.ReadExactlyAsync(error, cancellationToken).ConfigureAwait(false);
        throw new IOException(Encoding.UTF8.GetString(error));
    }

    public async Task<TimeSpan> PingAsync(CancellationToken cancellationToken)
    {
        await inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(2000);
            long t0 = Stopwatch.GetTimestamp();
            if (inputUdp != null && udpEndpoint != null)
            {
                await inputUdp.SendAsync(DeviceProtocol.BuildPing(secret, t0), udpEndpoint, timeout.Token).ConfigureAwait(false);
                while (true)
                {
                    var reply = await inputUdp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    if (reply.Buffer.Length >= 17 && reply.Buffer[0] == 0x81 &&
                        BinaryPrimitives.ReadInt64BigEndian(reply.Buffer.AsSpan(1)) == t0)
                    {
                        return Stopwatch.GetElapsedTime(t0);
                    }
                }
            }
            NetworkStream stream = directInputStream ?? inputStream!;
            byte[] framed = new byte[11];
            BinaryPrimitives.WriteUInt16BigEndian(framed, 9);
            framed[2] = 0x01;
            BinaryPrimitives.WriteInt64BigEndian(framed.AsSpan(3), t0);
            await stream.WriteAsync(framed, timeout.Token).ConfigureAwait(false);
            byte[] pong = new byte[17];
            await stream.ReadExactlyAsync(pong, timeout.Token).ConfigureAwait(false);
            if (pong[0] != 0x81) throw new IOException("Invalid device ping reply.");
            return Stopwatch.GetElapsedTime(t0);
        }
        finally { inputGate.Release(); }
    }

    public async ValueTask SendInputPacketAsync(byte[] packet, CancellationToken cancellationToken)
    {
        if (inputUdp != null && udpEndpoint != null)
        {
            await inputUdp.SendAsync(packet, udpEndpoint, cancellationToken).ConfigureAwait(false);
            return;
        }
        NetworkStream targetStream = directInputStream ?? inputStream!;
        await inputGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] framed = new byte[2 + packet.Length];
            BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)packet.Length);
            packet.CopyTo(framed, 2);
            await targetStream.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
        }
        finally { inputGate.Release(); }
    }

    public async Task<JsonElement> CommandAsync(object message, CancellationToken cancellationToken)
    {
        await controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(5));
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(message);
            if (json.Length > 65536) throw new ArgumentException("Control message exceeds 64 KiB.");
            byte[] header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, json.Length);
            byte[] request = new byte[json.Length + 4]; header.CopyTo(request, 0); json.CopyTo(request, 4);
            await control.WriteAsync(request, timeout.Token).ConfigureAwait(false);
            await control.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length is < 1 or > 65536) throw new IOException("Invalid device service control reply.");
            byte[] reply = new byte[length]; await control.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(reply);
            var result = document.RootElement.Clone();
            if (!result.GetProperty("ok").GetBoolean()) throw new CapabilityUnavailableException(result.GetProperty("error").GetString()!);
            return result;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or SocketException)
        {
            control.Dispose(); throw;
        }
        finally { controlGate.Release(); }
    }

    public async IAsyncEnumerable<VideoPacket> VideoAsync(VideoOptions options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (udpEndpoint != null && secret.Length == 16)
        {
            UdpClient? videoUdp = null;
            bool udpReady = false;
            try
            {
                videoUdp = new UdpClient(0);
                DisableConnReset(videoUdp);
                videoUdp.Client.ReceiveBufferSize = 4 * 1024 * 1024;
                videoUdp.Client.SendBufferSize = 256 * 1024;
                byte[] reg = DeviceProtocol.BuildPing(secret, 0, opcode: 0x08);
                await videoUdp.SendAsync(reg, udpEndpoint, cancellationToken).ConfigureAwait(false);
                using var pongTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                pongTimeout.CancelAfter(200);
                while (true)
                {
                    var ack = await videoUdp.ReceiveAsync(pongTimeout.Token).ConfigureAwait(false);
                    if (ack.Buffer.Length >= 17 && ack.Buffer[0] == 0x88) { udpReady = true; break; }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is OperationCanceledException or SocketException)
            {
                videoUdp?.Dispose();
                videoUdp = null;
            }
            if (udpReady && videoUdp != null)
            {
                using var boundUdp = videoUdp;
                await CommandAsync(new { command = "start", fps = options.FramesPerSecond, bitrate = options.Bitrate, gop = options.KeyFrameInterval, transport = "udp" }, cancellationToken).ConfigureAwait(false);
                bool completed = false;
                try
                {
                    await foreach (var packet in DeviceProtocol.ReadUdpVideoAsync(boundUdp, secret, udpEndpoint,
                        () => _ = CommandAsync(new { command = "keyframe" }, CancellationToken.None), cancellationToken).ConfigureAwait(false))
                    {
                        yield return packet;
                    }
                    completed = true;
                }
                finally
                {
                    await StopVideoSafeAsync(completed, cancellationToken).ConfigureAwait(false);
                }
                yield break;
            }
        }

        bool directTcp = directAddress != null && tcpPort > 0 && secret.Length == 16;
        NetworkStream stream = directTcp
            ? await OpenDirectTcpAsync(directAddress!, tcpPort, role: 2, receiveBufferSize: 4 * 1024 * 1024, cancellationToken).ConfigureAwait(false)
            : await OpenSocketAsync("video", cancellationToken).ConfigureAwait(false);

        bool streamCompleted = false;
        try
        {
            await CommandAsync(new { command = "start", fps = options.FramesPerSecond, bitrate = options.Bitrate, gop = options.KeyFrameInterval, transport = directTcp ? "tcp" : "adb" }, cancellationToken).ConfigureAwait(false);
            await foreach (var packet in DeviceProtocol.ReadVideoAsync(stream, cancellationToken).ConfigureAwait(false))
                yield return packet;
            streamCompleted = true;
        }
        finally
        {
            stream.Dispose();
            await StopVideoSafeAsync(streamCompleted, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask StopVideoSafeAsync(bool completed, CancellationToken cancellationToken)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await CommandAsync(new { command = "stop" }, cleanup.Token).ConfigureAwait(false); }
        catch when (!completed && !cancellationToken.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return; disposed = true;
        try
        {
            if (control != null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await CommandAsync(new { command = "quit" }, timeout.Token).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
                control.Dispose();
            }
            inputStream?.Dispose();
            directInputStream?.Dispose();
            inputUdp?.Dispose();
            if (process != null)
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await process.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { if (!process.HasExited) process.Kill(true); }
                await process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(errors, output).ConfigureAwait(false);
                process.Dispose();
            }
        }
        finally { controlGate.Dispose(); inputGate.Dispose(); }
    }
}
