using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Moirce.Desktop;
using Moirce.Windows;

namespace Moirce.Verification;

internal static class DesktopChecks
{
    private static string Executable => Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
    internal static async Task<int> RunAsync(bool switchDesktop, int demoSeconds)
    {
        if (demoSeconds != 0 && demoSeconds is < 5 or > 120) throw new ArgumentOutOfRangeException(nameof(demoSeconds));
        string directory = Path.Combine(Path.GetTempPath(), "Moirce-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var report = new Dictionary<string, object>();
        try
        {
            await using var session = await new DesktopBackend().LaunchAsync(new(Executable, ["--worker", directory]));
            var desktop = session.GetExtension<IIsolatedDesktopExtension>()!;
            var before = Foreground();
            await session.SendInputAsync(new PointerInput(PointerPhase.Down, 40, 60));
            var held = await WaitState(desktop, directory, s => s.GetProperty("capture").GetInt64() == desktop.WindowHandle);
            var during = Foreground();
            Require(before == during, $"Foreground changed during background capture. Before={before}; During={during}");
            await session.SendInputAsync(new PointerInput(PointerPhase.Move, 400, 300));
            await session.SendInputAsync(new PointerInput(PointerPhase.Up, 400, 300));
            await session.SendInputAsync(new ScrollInput(40, 60, 0, 120));
            var released = await WaitState(desktop, directory, s => s.GetProperty("capture").GetInt64() == 0 && s.GetProperty("events").GetArrayLength() >= 5);
            Require(released.GetProperty("events").EnumerateArray().Any(e => e.GetProperty("message").GetInt32() == 0x200 && e.GetProperty("x").GetInt32() == 400 && e.GetProperty("capture").GetInt64() == desktop.WindowHandle), "Outside drag did not retain capture.");
            var after = Foreground();
            Require(before == after, $"Foreground changed during background input. Before={before}; After={after}");
            report["backgroundMouseCapture"] = true;
            report["foregroundUnaffected"] = true;
            Console.WriteLine("Background down / captured outside drag / up / wheel: passed; foreground state unchanged.");
            await VerifyBackground3DMouseCaptureIsolationAsync(session, desktop, directory);
            report["background3DMouseIsolation"] = true;
            Console.WriteLine("Background 3D ClipCursor / SetCursorPos / ShowCursor isolation: passed.");
            if (switchDesktop)
            {
                using var guard = StartGuard(desktop, Math.Max(15, demoSeconds + 5));
                try
                {
                    if (demoSeconds > 0) await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 6, demoSeconds);
                    var timings = new List<object>();
                    for (int cycle = 0; cycle < (demoSeconds > 0 ? 1 : 3); cycle++)
                    {
                        var clock = Stopwatch.StartNew();
                        await session.SetPresentationAsync(PresentationMode.Foreground);
                        Require(WindowNative.InputDesktopName() == desktop.DesktopName, "Isolated desktop was not activated.");
                        double activateMs = clock.Elapsed.TotalMilliseconds;
                        await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 3);
                        await WaitState(desktop, directory, s => s.GetProperty("foreground").GetInt64() == desktop.WindowHandle);
                        if (demoSeconds > 0)
                        {
                            var shown = Stopwatch.StartNew();
                            while (shown.Elapsed.TotalSeconds < demoSeconds)
                            {
                                if ((await State(desktop, directory)).GetProperty("returnRequested").GetBoolean()) break;
                                await Task.Delay(50);
                            }
                            report["demo"] = await State(desktop, directory);
                        }
                        else
                        {
                            await session.SendInputAsync(new PointerInput(PointerPhase.Down, 60, 80));
                            await WaitState(desktop, directory, s => s.GetProperty("capture").GetInt64() == desktop.WindowHandle);
                            await session.SendInputAsync(new PointerInput(PointerPhase.Move, 400, 300));
                            await session.SendInputAsync(new PointerInput(PointerPhase.Up, 400, 300));
                            await session.SendInputAsync(new ScrollInput(60, 80, 0, 120));
                            var state = await WaitState(desktop, directory, s => s.GetProperty("events").EnumerateArray().Any(e => e.GetProperty("extraInfo").GetInt64() == 0x4D4F4952));
                            Require(state.GetProperty("events").EnumerateArray().Any(e => e.GetProperty("extraInfo").GetInt64() == 0x4D4F4952), "SendInput marker missing.");
                            if (cycle == 0)
                            {
                                nint clipArg = PackPoint(150, 150);
                                await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 8, clipArg);
                                await Task.Delay(60);
                                WindowNative.Check(WindowNative.GetClipCursor(out var fgClip));
                                Require(fgClip.Left == 150 && fgClip.Top == 150 && fgClip.Right == 151 && fgClip.Bottom == 151,
                                    $"3D ClipCursor did not apply in Foreground mode: ({fgClip.Left},{fgClip.Top},{fgClip.Right},{fgClip.Bottom})");
                            }
                        }
                        clock.Restart();
                        await session.SetPresentationAsync(PresentationMode.Background);
                        Require(WindowNative.InputDesktopName() == desktop.OriginalDesktopName, "Original desktop was not restored.");
                        if (demoSeconds == 0 && cycle == 0)
                        {
                            Require(IsFullVirtualScreenClip(), "Main desktop ClipCursor remained restricted after returning to Background.");
                            await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 8, 0);
                        }
                        double returnMs = clock.Elapsed.TotalMilliseconds;
                        long deadline = Environment.TickCount64 + 1500;
                        while (Foreground() != before && Environment.TickCount64 < deadline) await Task.Delay(20);
                        Require(Foreground() == before, "Foreground state was not restored.");
                        timings.Add(new { activateMs, returnMs });
                    }
                    report["switchCycles"] = timings;
                    Console.WriteLine(JsonSerializer.Serialize(timings));
                }
                finally { await session.SetPresentationAsync(PresentationMode.Background); }
            }
            Directory.CreateDirectory("artifacts");
            Program.WriteJson(Path.GetFullPath(demoSeconds > 0 ? "artifacts/demo-report.json" : switchDesktop ? "artifacts/desktop-report.json" : "artifacts/input-report.json"), report);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { Directory.Delete(directory, true); }
    }
    internal static async Task<int> MouseIsolationAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "Moirce-Mouse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // Verify ThreadPool continuations from LaunchAsync never inherit the isolated desktop.
            string poolDesktop = await Task.Run(async () =>
            {
                await using var session = await new DesktopBackend().LaunchAsync(new(Executable, ["--worker", directory]));
                var desktop = session.GetExtension<IIsolatedDesktopExtension>()!;
                string currentDesktop = WindowNative.ObjectName(WindowNative.GetThreadDesktop(WindowNative.GetCurrentThreadId()));
                Require(currentDesktop == desktop.OriginalDesktopName, $"ThreadPool continuation inherited isolated desktop: {currentDesktop}");
                await VerifyBackground3DMouseCaptureIsolationAsync(session, desktop, directory);
                return currentDesktop;
            });
            Console.WriteLine($"ThreadPool desktop check ({poolDesktop}) and 3D mouse capture isolation: passed.");

            // Verify launcher -> child process ClipCursor isolation via JobObject enumeration.
            string childDir = Path.Combine(directory, "child");
            Directory.CreateDirectory(childDir);
            await using (var launcherSession = await new DesktopBackend().LaunchAsync(new(Executable, ["--launcher", childDir])))
            {
                var desktop = launcherSession.GetExtension<IIsolatedDesktopExtension>()!;
                await VerifyBackground3DMouseCaptureIsolationAsync(launcherSession, desktop, childDir);
            }
            Console.WriteLine("Launcher -> child process 3D ClipCursor isolation (kernel WINSTA_WRITEATTRIBUTES): passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { Directory.Delete(directory, true); }
    }

    internal static int LaunchChildWorker(string directory)
    {
        var child = Process.Start(new ProcessStartInfo(Executable)
        {
            ArgumentList = { "--worker", directory },
            UseShellExecute = false
        })!;
        child.WaitForExit();
        return child.ExitCode;
    }

    private static async Task VerifyBackground3DMouseCaptureIsolationAsync(IGameSession session, IIsolatedDesktopExtension desktop, string directory)
    {
        var before = Foreground();
        int targetX = before.X > 300 ? 150 : 450;
        int targetY = before.Y > 300 ? 150 : 450;
        nint packed = PackPoint(targetX, targetY);
        await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 8, packed);
        try
        {
            for (int i = 0; i < 25; i++)
            {
                await Task.Delay(16);
                Require(IsFullVirtualScreenClip(), $"Main desktop ClipCursor leaked during 3D capture loop (sample {i}).");
                var current = Foreground();
                Require(current.Desktop == before.Desktop && current.Window == before.Window && current.Focus == before.Focus && current.Capture == before.Capture,
                    $"Main desktop state changed during 3D mouse capture loop. Before={before}; Current={current}");
                Require(current.X < targetX || current.X > targetX + 1 || current.Y < targetY || current.Y > targetY + 1,
                    $"Main desktop cursor ({current.X},{current.Y}) was warped into isolated 1x1 clip box ({targetX},{targetY}).");
            }
            var state = await WaitState(desktop, directory, s => s.GetProperty("clipDenied").GetInt32() >= 10);
            Require(state.GetProperty("clipCalls").GetInt32() == 0, "ClipCursor succeeded on isolated desktop in background mode.");
            Require(state.GetProperty("lastClipError").GetInt32() == 5, $"Expected ERROR_ACCESS_DENIED (5), got {state.GetProperty("lastClipError").GetInt32()}.");

            await session.SendInputAsync(new PointerInput(PointerPhase.Down, 40, 60));
            await session.SendInputAsync(new PointerInput(PointerPhase.Up, 40, 60));
            Require(IsFullVirtualScreenClip(), "Main desktop ClipCursor leaked after background pointer input.");
        }
        finally
        {
            await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 8, 0);
        }

        // Verify direct win32u!NtUserClipCursor syscall is immediately denied by the NT kernel.
        await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 9, packed);
        var directState = await State(desktop, directory);
        Require(directState.GetProperty("ntClipBlocked").GetBoolean(), "Direct NtUserClipCursor syscall was not denied by kernel.");
        Require(IsFullVirtualScreenClip(), "Main desktop ClipCursor changed after direct NtUserClipCursor call.");
    }

    private static bool IsFullVirtualScreenClip()
    {
        WindowNative.Check(WindowNative.GetClipCursor(out var clip));
        int vLeft = WindowNative.GetSystemMetrics(76), vTop = WindowNative.GetSystemMetrics(77);
        int vRight = vLeft + WindowNative.GetSystemMetrics(78), vBottom = vTop + WindowNative.GetSystemMetrics(79);
        return clip.Left <= vLeft && clip.Top <= vTop && clip.Right >= vRight && clip.Bottom >= vBottom;
    }

    private static nint PackPoint(int x, int y) => (nint)((x & 0xffff) | ((y & 0xffff) << 16));

    private static void Require(bool condition, string error) { if (!condition) throw new IOException(error); }
    private static async Task<JsonElement> State(IIsolatedDesktopExtension desktop, string directory)
    {
        await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 1);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "state.json")));
        return document.RootElement.Clone();
    }
    private static async Task<JsonElement> WaitState(IIsolatedDesktopExtension desktop, string directory, Func<JsonElement, bool> predicate)
    {
        long deadline = Environment.TickCount64 + 2500;
        while (true)
        {
            var state = await State(desktop, directory);
            if (predicate(state)) return state;
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("Fixture did not reach expected input state.");
            await Task.Delay(20);
        }
    }
    private static (string Desktop, nint Window, nint Focus, nint Capture, int X, int Y) Foreground()
    {
        string desktop = WindowNative.InputDesktopName();
        nint handle = WindowNative.Check(WindowNative.OpenDesktop(desktop, 0, false, WindowNative.DesktopAccess));
        try
        {
            return WindowNative.OnDesktop(handle, () =>
            {
                var window = WindowNative.GetForegroundWindow();
                uint thread = WindowNative.GetWindowThreadProcessId(window, out _);
                var info = new WindowNative.GuiInfo { Size = (uint)Marshal.SizeOf<WindowNative.GuiInfo>() };
                WindowNative.Check(WindowNative.GetGUIThreadInfo(thread, ref info));
                WindowNative.Check(WindowNative.GetCursorPos(out var cursor));
                return (desktop, window, info.Focus, info.Capture, cursor.X, cursor.Y);
            });
        }
        finally { WindowNative.CloseDesktop(handle); }
    }
    private static ReturnGuard StartGuard(IIsolatedDesktopExtension desktop, int seconds)
    {
        string signal = "Local\\Moirce.Guard." + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, signal + ".ready");
        var cancel = new EventWaitHandle(false, EventResetMode.ManualReset, signal + ".cancel");
        var info = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string arg in new[] { "--guard", desktop.OriginalDesktopName, desktop.DesktopName, Environment.ProcessId.ToString(), seconds.ToString(), signal }) info.ArgumentList.Add(arg);
        var process = Process.Start(info)!;
        if (!ready.WaitOne(3000)) { process.Kill(); process.Dispose(); cancel.Dispose(); throw new TimeoutException("Return guard did not arm."); }
        return new(process, cancel);
    }
    internal static int Guard(string originalName, string ownedName, int parentPid, int seconds, string signal)
    {
        try
        {
            nint original = WindowNative.Check(WindowNative.OpenDesktop(originalName, 0, false, WindowNative.DesktopAccess));
            nint owned = WindowNative.Check(WindowNative.OpenDesktop(ownedName, 0, false, WindowNative.DesktopAccess));
            try
            {
                WindowNative.Check(WindowNative.GetCursorPos(out var cursor));
                using var ready = EventWaitHandle.OpenExisting(signal + ".ready");
                using var cancel = EventWaitHandle.OpenExisting(signal + ".cancel");
                using var parent = Process.GetProcessById(parentPid);
                using var parentExited = new ManualResetEvent(false);
                parent.EnableRaisingEvents = true;
                parent.Exited += (_, _) => parentExited.Set();
                if (parent.HasExited) parentExited.Set();
                ready.Set();
                WaitHandle.WaitAny([cancel, parentExited], seconds * 1000);
                if (WindowNative.InputDesktopName() == ownedName)
                {
                    WindowNative.OnDesktop(owned, () => WindowNative.SetCursorPos(cursor.X, cursor.Y));
                    WindowNative.Check(WindowNative.SwitchDesktop(original));
                }
            }
            finally { WindowNative.CloseDesktop(owned); WindowNative.CloseDesktop(original); }
            return 0;
        }
        catch { return 1; }
    }
    private sealed class ReturnGuard(Process process, EventWaitHandle cancel) : IDisposable
    {
        public void Dispose()
        {
            cancel.Set();
            if (!process.WaitForExit(3000)) throw new TimeoutException("Return guard did not exit.");
            try { if (process.ExitCode != 0) throw new IOException("Return guard failed."); }
            finally { process.Dispose(); cancel.Dispose(); }
        }
    }
}
