using System.Text.Json;

namespace Moirce.Verification;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--verify-core"]) return ContractChecks.RunAsync().GetAwaiter().GetResult();
        if (args is ["--verify-display"]) return PresentationChecks.RunAsync(false).GetAwaiter().GetResult();
        if (args is ["--verify-window"]) return PresentationChecks.WindowAsync().GetAwaiter().GetResult();
        if (args is ["--verify-android-display"]) return PresentationChecks.RunAsync(true).GetAwaiter().GetResult();
        if (args is ["--guard", var original, var owned, var parent, var seconds, var signal])
            return DesktopChecks.Guard(original, owned, int.Parse(parent), int.Parse(seconds), signal);
        if (args is ["--verify-input"]) return DesktopChecks.RunAsync(false, 0).GetAwaiter().GetResult();
        if (args is ["--verify-mouse"]) return DesktopChecks.MouseIsolationAsync().GetAwaiter().GetResult();
        if (args is ["--verify-switch"]) return DesktopChecks.RunAsync(true, 0).GetAwaiter().GetResult();
        if (args is ["--demo", var duration]) return DesktopChecks.RunAsync(true, int.Parse(duration)).GetAwaiter().GetResult();
        if (args is ["--verify"]) return BackendSmoke.RunAsync().GetAwaiter().GetResult();
        if (args is ["--verify-android"]) return BackendSmoke.AndroidAsync().GetAwaiter().GetResult();
        if (args is ["--verify-web"]) return BackendSmoke.WebAsync().GetAwaiter().GetResult();
        if (args is ["--launcher", var childDirectory]) return DesktopChecks.LaunchChildWorker(Path.GetFullPath(childDirectory));
        if (args is not ["--worker", var directory]) return 2;
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            using var window = new FixtureWindow(Path.GetFullPath(directory));
            Application.Run(window);
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(directory, "worker-error.txt"), error.ToString());
            return 1;
        }
    }

    internal static void WriteJson(string path, object value)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
        File.Move(temporary, path, true);
    }
}
