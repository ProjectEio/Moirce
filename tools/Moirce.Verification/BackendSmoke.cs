using Moirce;
using Moirce.Desktop;

namespace Moirce.Verification;

internal static class BackendSmoke
{
    internal static async Task<int> WebAsync()
    {
        try
        {
            await using var session = await new Moirce.WebView.WebViewBackend().LaunchAsync(new(Html:
                "<html style='background:rgb(0,0,139);height:100%'><body><input id='text'><script>window.clicks=0;document.addEventListener('mousedown',()=>window.clicks++);</script></body></html>",
                Width: 640, Height: 480));
            await Task.Delay(500);
            using (var frame = await session.CaptureFrameAsync())
            {
                GpuFixtureVerifier.AssertBlue(frame, "Web GPU color mismatch.");
                Console.WriteLine($"WebView GPU frame: {frame.Width}x{frame.Height}, 64 color checks passed.");
            }
            await session.SendInputAsync(new PointerInput(PointerPhase.Down, 40, 20));
            await session.SendInputAsync(new PointerInput(PointerPhase.Up, 40, 20));
            await session.SendInputAsync(new TextInput("Moirce中文"));
            var web = session.GetExtension<Moirce.WebView.IWebViewExtension>()!;
            string state = await web.ExecuteScriptAsync("JSON.stringify({clicks:window.clicks,text:document.querySelector('input').value})");
            Console.WriteLine("Web input: " + state);
            if (!state.Contains("Moirce")) throw new IOException("Web input did not reach the text field.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            int packets = 0;
            await foreach (var packet in session.StreamVideoAsync(cancellationToken: timeout.Token))
                if (++packets >= 4) break;
            Console.WriteLine("WebView hardware H.264: 4 packets passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    internal static async Task<int> AndroidAsync()
    {
        try
        {
            var backend = new Moirce.Android.AndroidBackend();
            var devices = await backend.Adb.ListDevicesAsync();
            Console.WriteLine($"Bundled ADB: {devices.Count} device(s).");
            await using var session = await backend.LaunchAsync();
            var android = session.GetExtension<Moirce.Android.IAndroidDeviceExtension>()!;
            const string literal = "Moirce ' \" $HOME ; echo INJECTED";
            if (await android.ShellAsync(["printf", "%s", literal]) != literal) throw new IOException("ADB shell argument escaping failed.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using (var frame = await session.CaptureFrameAsync(timeout.Token))
                Console.WriteLine($"Android GPU frame: {frame.Width}x{frame.Height}, {frame.Format}, subresource={frame.SubresourceIndex}, texture={frame.Texture != 0}");
            int packets = 0;
            await foreach (var packet in session.StreamVideoAsync(cancellationToken: timeout.Token))
            {
                Console.WriteLine($"Android packet {packets}: {packet.Data.Length} bytes, key={packet.IsKeyFrame}");
                if (++packets == 4) break;
            }
            await using (var paused = session.StreamVideoAsync(cancellationToken: timeout.Token).GetAsyncEnumerator())
            {
                if (!await paused.MoveNextAsync()) throw new IOException("Video did not start for disposal check.");
                await session.DisposeAsync();
                Console.WriteLine("Android session disposal stopped a paused video consumer.");
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    internal static async Task<int> RunAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "Moirce-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string executable = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
            await using var session = await new DesktopBackend().LaunchAsync(new(executable, ["--worker", directory]));
            var desktop = session.GetExtension<IIsolatedDesktopExtension>()!;
            for (int i = 0; i < 12; i++)
            {
                await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 7, i);
                await Task.Delay(50);
                using var frame = await session.CaptureFrameAsync();
                var counts = GpuFixtureVerifier.CheckFrame(frame);
                if (i % 2 == 0 ? counts.Blue != 64 || counts.Green != 0 : counts.Green != 64 || counts.Blue != 0)
                    throw new IOException($"GPU snapshot {i} contains unexpected colors: {counts}");
            }
            Console.WriteLine("Desktop GPU snapshots: 12/12 passed.");
            await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 7, 0);
            await Task.Delay(50);
            using (var retained = await session.CaptureFrameAsync())
            {
                await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 7, 1);
                await Task.Delay(50);
                using var second = await session.CaptureFrameAsync();
                using var third = await session.CaptureFrameAsync();
                try
                {
                    using var unexpected = await session.CaptureFrameAsync();
                    throw new IOException("The outstanding snapshot bound was not enforced.");
                }
                catch (InvalidOperationException) { }
                GpuFixtureVerifier.AssertBlue(retained, "A later capture overwrote the retained GPU frame.");
            }
            Console.WriteLine("GPU snapshot ownership and 3-frame bound: passed.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await desktop.SendWindowMessageAsync(FixtureWindow.CommandMessage, 7, 0);
            await Task.Delay(50, timeout.Token);
            await using var preview = await session.CreateVideoWindowAsync(new(Width: 640, Height: 480, Visible: false), timeout.Token);
            string previewDesktop = Moirce.Windows.WindowNative.ObjectName(Moirce.Windows.WindowNative.GetThreadDesktop(Moirce.Windows.WindowNative.GetWindowThreadProcessId(preview.Handle, out _)));
            if (previewDesktop != desktop.OriginalDesktopName) throw new IOException("The preview escaped onto the isolated desktop.");
            using (var previewCapture = await Moirce.Windows.WgcCapture.CreateAsync(preview.Handle, timeout.Token))
            using (var presented = await previewCapture.CaptureAsync(timeout.Token))
                GpuFixtureVerifier.AssertBlue(presented, "The isolated desktop GPU preview was not rendered.");
            Console.WriteLine("Isolated desktop GPU preview: 64 color checks passed.");
            string videoPath = Path.GetFullPath("artifacts/desktop.h264");
            Directory.CreateDirectory(Path.GetDirectoryName(videoPath)!);
            await using var output = File.Create(videoPath);
            for (int round = 0; round < 2; round++)
            {
                await using var video = await session.StartVideoAsync(cancellationToken: timeout.Token);
                int packets = 0;
                await foreach (var packet in video.ReadPacketsAsync(timeout.Token))
                {
                    await output.WriteAsync(packet.Data, timeout.Token);
                    if (++packets >= 12) break;
                }
                await video.StopAsync();
                await Task.Delay(300, timeout.Token);
                if (preview.Completion.IsCompleted) { await preview.Completion; throw new IOException("Encoder shutdown stopped the preview."); }
                using var snapshot = await session.CaptureFrameAsync(timeout.Token);
                GpuFixtureVerifier.AssertBlue(snapshot);
                Console.WriteLine($"Desktop hardware H.264 cycle {round + 1}: 12 packets; preview and capture remain active.");
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { Directory.Delete(directory, true); }
    }
}
