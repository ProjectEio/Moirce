using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;

namespace Moirce.Android;

public sealed record AndroidDevice(string Serial, string State, string Description);
public sealed class AdbClient
{
    private static readonly Lazy<string> Bundled = new(Extract);
    public string ExecutablePath { get; }
    public string ServerHost { get; }
    public int ServerPort { get; }
    public AdbClient(string? executablePath = null, string serverHost = "127.0.0.1", int serverPort = 5037)
    {
        ExecutablePath = Path.GetFullPath(executablePath ?? Bundled.Value);
        ServerHost = serverHost; ServerPort = serverPort;
    }
    private static string Extract()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Moirce", "adb", "37.0.3");
        Directory.CreateDirectory(folder);
        using var mutex = new Mutex(false, "Local\\Moirce.Adb.37.0.3");
        try { mutex.WaitOne(); } catch (AbandonedMutexException) { }
        try
        {
            foreach (string name in new[] { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "NOTICE.txt", "source.properties" })
            {
                using var source = typeof(AdbClient).Assembly.GetManifestResourceStream("Moirce.Android.adb." + name)
                    ?? throw new IOException($"Bundled ADB resource missing: {name}");
                byte[] expected = SHA256.HashData(source); source.Position = 0;
                string destination = Path.Combine(folder, name);
                if (File.Exists(destination))
                {
                    using var existing = File.OpenRead(destination);
                    if (SHA256.HashData(existing).AsSpan().SequenceEqual(expected)) continue;
                }
                string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { using (var output = File.Create(temporary)) source.CopyTo(output); File.Move(temporary, destination, true); }
                finally { File.Delete(temporary); }
            }
        }
        finally { mutex.ReleaseMutex(); }
        return Path.Combine(folder, "adb.exe");
    }
    internal Process Start(IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(ExecutablePath) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        info.ArgumentList.Add("-H"); info.ArgumentList.Add(ServerHost);
        info.ArgumentList.Add("-P"); info.ArgumentList.Add(ServerPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new IOException("Could not start bundled ADB.");
    }
    public async Task<string> ExecuteAsync(IEnumerable<string> arguments, CancellationToken cancellationToken = default)
    {
        using var process = Start(arguments);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string text = await output.ConfigureAwait(false), error = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException($"ADB exited with {process.ExitCode}: {error.Trim()}");
            return text.Trim();
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } }
    }
    public async Task<IReadOnlyList<AndroidDevice>> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        string text = await ExecuteAsync(["devices", "-l"], cancellationToken).ConfigureAwait(false);
        return text.Split('\n').Skip(1).Select(line => line.Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length >= 2 && !p[0].StartsWith('*')).Select(p => new AndroidDevice(p[0], p[1], p.Length == 3 ? p[2] : "")).ToArray();
    }
    public Task<string> ConnectAsync(string endpoint, CancellationToken cancellationToken = default) => ExecuteAsync(["connect", endpoint], cancellationToken);
    public Task<string> DisconnectAsync(string endpoint, CancellationToken cancellationToken = default) => ExecuteAsync(["disconnect", endpoint], cancellationToken);
    public async Task<string> PairAsync(string endpoint, string code, CancellationToken cancellationToken = default)
    {
        using var process = Start(["pair", endpoint]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // Keep one-time pairing codes off command lines and logs.
            await process.StandardInput.WriteLineAsync(code.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string result = await output.ConfigureAwait(false), error = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0 || !result.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase))
                throw new IOException("ADB pairing failed: " + error.Trim());
            return result.Trim();
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } }
    }
    internal Task<string> ShellAsync(string serial, IEnumerable<string> arguments, CancellationToken token) =>
        ExecuteAsync(new[] { "-s", serial, "shell", "--" }.Concat(arguments.Select(ShellQuote)), token);
    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
