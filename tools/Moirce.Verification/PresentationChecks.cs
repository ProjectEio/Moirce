using System.Diagnostics;
using Moirce.WebView;
using Moirce.Windows;

namespace Moirce.Verification;

internal static class PresentationChecks
{
    internal static async Task<int> RunAsync(bool android)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await using IGameSession session = android
                ? await new Moirce.Android.AndroidBackend().LaunchAsync(cancellationToken: timeout.Token)
                : await new WebViewBackend().LaunchAsync(new(Html: "<body style='background:rgb(0,0,139)'>", Width: 640, Height: 480), timeout.Token);
            var clock = Stopwatch.StartNew();
            var device = session.GetExtension<Moirce.Android.IAndroidDeviceExtension>();
            if (device != null)
            {
                if ((await device.GetDeviceStatusAsync()).VideoRunning) throw new IOException("Launch started video without a request.");
                var pings = new List<double>();
                for (int i = 0; i < 12; i++) pings.Add((await device.PingAsync(timeout.Token)).TotalMilliseconds);
                pings.Sort(); Console.WriteLine($"Control ping RTT median={pings[6]:F1} ms, max={pings[^1]:F1} ms (not display latency).");
                clock.Restart();
            }
            using (var frame = await session.CaptureFrameAsync(timeout.Token))
                Console.WriteLine($"One-shot GPU frame: {frame.Width}x{frame.Height}, {clock.Elapsed.TotalMilliseconds:F1} ms (includes start/stop).");
            if (device != null && (await device.GetDeviceStatusAsync()).VideoRunning) throw new IOException("One-shot capture left video running.");
            await using (var preview = await session.CreateVideoWindowAsync(new(Width: 640, Height: 480, Visible: false), timeout.Token))
            {
                Console.WriteLine($"GPU preview ready: HWND=0x{preview.Handle:X}");
                if (!android)
                {
                    using var capture = await WgcCapture.CreateAsync(preview.Handle, timeout.Token);
                    using var frame = await capture.CaptureAsync(timeout.Token);
                    GpuFixtureVerifier.AssertBlue(frame);
                    Console.WriteLine("GPU preview rendered the source: 64 blue samples passed.");
                }
                await preview.ResizeAsync(800, 600, timeout.Token);
                for (int round = 0; round < 2; round++)
                {
                    await using var video = await session.StartVideoAsync(cancellationToken: timeout.Token);
                    int packets = 0;
                    await foreach (var packet in video.ReadPacketsAsync(timeout.Token)) if (++packets == 3) break;
                    clock.Restart();
                    using (var frame = await session.CaptureFrameAsync(timeout.Token))
                        Console.WriteLine($"Preview + encoded stream + one-shot: {frame.Width}x{frame.Height}, {clock.Elapsed.TotalMilliseconds:F1} ms");
                    await video.StopAsync();
                    if (preview.Completion.IsCompleted) await preview.Completion;
                    if (preview.Completion.IsCompleted) throw new IOException("Stopping encoded video also stopped the GPU preview.");
                    if (device != null)
                    {
                        var status = await device.GetDeviceStatusAsync();
                        if (!status.VideoRunning || status.VideoStarts != 2) throw new IOException("Preview/packets/snapshot did not share the same encoder.");
                    }
                }
            }
            Console.WriteLine("Preview and two explicit video start/stop cycles passed.");
            if (device != null && (await device.GetDeviceStatusAsync()).VideoRunning) throw new IOException("Closing the last preview did not stop the device encoder.");
            if (!android)
            {
                await using (var embedded = await session.CreateVideoWindowAsync(new(Width: 640, Height: 480, Mode: VideoWindowMode.EmbedNativeWindow, Visible: false), timeout.Token))
                {
                    await Task.Delay(200, timeout.Token);
                    Console.WriteLine($"Native host: 0x{embedded.Handle:X}, completion={embedded.Completion.Status}, visible={WindowNative.IsWindowVisible(embedded.Handle)}");
                    using var capture = await WgcCapture.CreateAsync(embedded.Handle, timeout.Token);
                    using var frame = await capture.CaptureAsync(timeout.Token); GpuFixtureVerifier.AssertBlue(frame);
                }
                using var restored = await session.CaptureFrameAsync(timeout.Token); GpuFixtureVerifier.AssertBlue(restored);
                Console.WriteLine("Native embed, composed display and restoration passed.");
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    internal static async Task<int> WindowAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "Moirce-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string executable = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
            await using var owner = await new Moirce.Desktop.WindowBackend().LaunchAsync(new(ExecutablePath: executable, Arguments: ["--worker", directory]), timeout.Token);
            await owner.SetPresentationAsync(PresentationMode.Background, timeout.Token);
            nint handle = owner.GetExtension<Moirce.Desktop.INativeWindowExtension>()!.WindowHandle;
            WindowNative.Check(WindowNative.SendMessageTimeout(handle, FixtureWindow.CommandMessage, 7, 0, 2, 1500, out var response));
            if (response != 1) throw new IOException("The selected normal window is not the fixture.");
            await Task.Delay(100, timeout.Token);
            await using var attached = await new Moirce.Desktop.WindowBackend().LaunchAsync(new(WindowHandle: handle), timeout.Token);
            using (var frame = await attached.CaptureFrameAsync(timeout.Token)) { GpuFixtureVerifier.AssertBlue(frame); Console.WriteLine($"Attached normal window GPU client frame: {frame.Width}x{frame.Height}"); }
            await using (var preview = await attached.CreateVideoWindowAsync(new(Visible: false), timeout.Token))
            { await preview.ResizeAsync(640, 480, timeout.Token); }
            await using (var embedded = await attached.CreateVideoWindowAsync(new(Mode: VideoWindowMode.EmbedNativeWindow, Width: 640, Height: 480, Title: "Moirce integration check"), timeout.Token))
            {
                await Task.Delay(150, timeout.Token);
                using var frame = await attached.CaptureFrameAsync(timeout.Token); GpuFixtureVerifier.AssertBlue(frame);
                Console.WriteLine($"Embedded child GPU client capture: {frame.Width}x{frame.Height}");
            }
            await using var active = await attached.StartVideoAsync(cancellationToken: timeout.Token);
            await attached.DisposeAsync();
            await active.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var area = WindowNative.ClientArea(handle);
            if (area.Width != 320 || area.Height != 240) throw new IOException("Embedding failed to restore the original client size.");
            await Task.Delay(200, timeout.Token);
            using (var frame = await owner.CaptureFrameAsync(timeout.Token)) GpuFixtureVerifier.AssertBlue(frame);
            Console.WriteLine("Attach, client capture, native restoration, session-stop and non-owned process survival passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { Directory.Delete(directory, true); }
    }
}
