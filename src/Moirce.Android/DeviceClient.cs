using System.Buffers.Binary;
using System.Diagnostics;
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
    private NetworkStream control = null!;
    private Process process = null!;
    private Task<string> errors = null!, output = null!;
    private bool disposed;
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
        errors = process.StandardError.ReadToEndAsync(); output = process.StandardOutput.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(TimeSpan.FromSeconds(12));
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (process.HasExited) throw new IOException("Android device service exited: " + await errors.ConfigureAwait(false));
            try { control = await OpenSocketAsync("control", deadline.Token).ConfigureAwait(false); break; }
            catch (IOException) { await Task.Delay(40, deadline.Token).ConfigureAwait(false); }
        }
        var hello = await CommandAsync(new { command = "hello" }, cancellationToken).ConfigureAwait(false);
        if (hello.GetProperty("version").GetInt32() != 1) throw new IOException("Unsupported Moirce device protocol version.");
    }
    private async Task<NetworkStream> OpenSocketAsync(string kind, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        NetworkStream? stream = null;
        try
        {
            await socket.ConnectAsync(adb.ServerHost, adb.ServerPort, cancellationToken).ConfigureAwait(false);
            stream = new NetworkStream(socket, true);
            await Request(stream, "host:transport:" + serial, cancellationToken).ConfigureAwait(false);
            await Request(stream, "localabstract:" + name + "_" + kind, cancellationToken).ConfigureAwait(false);
            return stream;
        }
        catch { if (stream != null) stream.Dispose(); else socket.Dispose(); throw; }
    }
    private static async Task Request(NetworkStream stream, string request, CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(request);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(payload.Length.ToString("X4")), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        byte[] status = new byte[4]; await stream.ReadExactlyAsync(status, cancellationToken).ConfigureAwait(false);
        if (Encoding.ASCII.GetString(status) == "OKAY") return;
        if (Encoding.ASCII.GetString(status) != "FAIL") throw new IOException("Invalid ADB server response.");
        await stream.ReadExactlyAsync(status, cancellationToken).ConfigureAwait(false);
        int length = Convert.ToInt32(Encoding.ASCII.GetString(status), 16);
        byte[] error = new byte[length]; await stream.ReadExactlyAsync(error, cancellationToken).ConfigureAwait(false);
        throw new IOException(Encoding.UTF8.GetString(error));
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
            // One write prevents a tiny header from waiting behind a separate TCP payload.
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
            // A partially read response cannot be reused for a later command.
            control.Dispose(); throw;
        }
        finally { controlGate.Release(); }
    }
    public async IAsyncEnumerable<VideoPacket> VideoAsync(VideoOptions options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stream = await OpenSocketAsync("video", cancellationToken).ConfigureAwait(false);
        await CommandAsync(new { command = "start", fps = options.FramesPerSecond, bitrate = options.Bitrate, gop = options.KeyFrameInterval }, cancellationToken).ConfigureAwait(false);
        bool completed = false;
        try
        {
            await foreach (var packet in DeviceProtocol.ReadVideoAsync(stream, cancellationToken).ConfigureAwait(false)) yield return packet;
            completed = true;
        }
        finally
        {
            stream.Dispose();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await CommandAsync(new { command = "stop" }, cleanup.Token).ConfigureAwait(false); }
            catch when (!completed && !cancellationToken.IsCancellationRequested) { }
        }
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
        finally { controlGate.Dispose(); }
    }
}
