using System.Runtime.InteropServices;
using Moirce.Windows;

namespace Moirce.Verification;

internal sealed class FixtureWindow : Form
{
    private readonly string directory;
    private readonly List<object> events = [];
    private int tick;
    private int demoSeconds;
    private long demoStarted;
    private bool returnRequested;
    private int clicks, wheelEvents;
    private int clipCalls, clipDenied, lastClipError, clipX, clipY;
    private bool ntClipBlocked;
    private bool captureLoop;
    private Point mousePosition;
    private readonly List<(Point From, Point To)> strokes = [];
    private readonly System.Windows.Forms.Timer demoTimer = new() { Interval = 50 };
    private readonly System.Windows.Forms.Timer captureLoopTimer = new() { Interval = 16 };
    internal const int CommandMessage = 0x8001;

    internal FixtureWindow(string directory)
    {
        this.directory = directory;
        Text = "Moirce isolated desktop test";
        StartPosition = FormStartPosition.Manual;
        Location = new Point(80, 80);
        ClientSize = new Size(320, 240);
        demoTimer.Tick += (_, _) => Invalidate();
        captureLoopTimer.Tick += (_, _) =>
        {
            if (!captureLoop) return;
            var rect = new WindowNative.Rect { Left = clipX, Top = clipY, Right = clipX + 1, Bottom = clipY + 1 };
            if (ClipCursor(ref rect)) clipCalls++;
            else { clipDenied++; lastClipError = Marshal.GetLastWin32Error(); }
            WindowNative.SetCursorPos(clipX, clipY);
            while (ShowCursor(false) >= 0) { }
        };
    }

    protected override bool ShowWithoutActivation => true;
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        WindowNative.SetWindowPos(Handle, 1, 0, 0, 0, 0, 0x0013);
        WriteState();
    }

    internal void RenderDwmFixture(int index)
    {
        tick = index;
        if (index == 0) ClientSize = new Size(320, 240);
        if (index == 6) ClientSize = new Size(460, 300);
        Refresh();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (demoSeconds > 0)
        {
            PaintDemo(e.Graphics);
            base.OnPaint(e);
            return;
        }
        e.Graphics.Clear(tick % 2 == 0 ? Color.DarkBlue : Color.DarkGreen);
        e.Graphics.DrawString("Moirce: automatic return to original desktop", SystemFonts.DefaultFont,
            Brushes.White, 12, 12);
        base.OnPaint(e);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == CommandMessage)
        {
            switch (message.WParam.ToInt32())
            {
                case 1: WriteState(); break;
                case 3: WindowNative.SetForegroundWindow(Handle); WriteState(); break;
                case 6: StartDemo(message.LParam.ToInt32()); WriteState(); break;
                case 7: RenderDwmFixture(message.LParam.ToInt32()); WriteState(); break;
                case 8: SetCaptureLoop(message.LParam); WriteState(); break;
                case 9: DirectSyscallClip(message.LParam); WriteState(); break;
            }
            message.Result = 1;
            return;
        }

        if (message.Msg is 0x200 or 0x201 or 0x202 or 0x20A or 0x215)
        {
            var point = new Point((short)(message.LParam.ToInt64() & 0xffff),
                (short)((message.LParam.ToInt64() >> 16) & 0xffff));
            if (message.Msg == 0x201) SetCapture(Handle);
            if (message.Msg == 0x202) ReleaseCapture();
            if (demoSeconds > 0)
            {
                if (message.Msg == 0x201) clicks++;
                if (message.Msg == 0x20A) wheelEvents++;
                if (message.Msg == 0x200 && (message.WParam.ToInt64() & 1) != 0)
                {
                    if (strokes.Count >= 2000) strokes.RemoveAt(0);
                    strokes.Add((mousePosition, point));
                }
                if (message.Msg is 0x200 or 0x201 or 0x202) mousePosition = point;
                Invalidate();
            }
            if (events.Count < 512)
                events.Add(new { message = message.Msg, x = (short)(message.LParam.ToInt64() & 0xffff),
                    y = (short)((message.LParam.ToInt64() >> 16) & 0xffff),
                    keys = message.WParam.ToInt64(), extraInfo = GetMessageExtraInfo().ToInt64(),
                    capture = GetCapture().ToInt64(),
                    foreground = WindowNative.GetForegroundWindow().ToInt64() });
        }
        base.WndProc(ref message);
    }

    private void SetCaptureLoop(nint packedPoint)
    {
        if (packedPoint == 0)
        {
            captureLoop = false;
            captureLoopTimer.Stop();
            WindowNative.ClipCursor(0);
            while (ShowCursor(true) < 0) { }
            ReleaseCapture();
            return;
        }
        clipX = (short)(packedPoint.ToInt64() & 0xffff);
        clipY = (short)((packedPoint.ToInt64() >> 16) & 0xffff);
        clipCalls = 0;
        clipDenied = 0;
        lastClipError = 0;
        captureLoop = true;
        SetCapture(Handle);
        captureLoopTimer.Start();
    }

    private void DirectSyscallClip(nint packedPoint)
    {
        int x = (short)(packedPoint.ToInt64() & 0xffff);
        int y = (short)((packedPoint.ToInt64() >> 16) & 0xffff);
        var rect = new WindowNative.Rect { Left = x, Top = y, Right = x + 1, Bottom = y + 1 };
        ntClipBlocked = !NtUserClipCursor(ref rect);
    }

    private void WriteState() => Program.WriteJson(Path.Combine(directory, "state.json"),
        new { hwnd = Handle.ToInt64(), pid = Environment.ProcessId, desktop = WindowNative.ObjectName(WindowNative.GetThreadDesktop(WindowNative.GetCurrentThreadId())),
            capture = GetCapture().ToInt64(), foreground = WindowNative.GetForegroundWindow().ToInt64(),
            width = ClientSize.Width, height = ClientSize.Height, demoSeconds, returnRequested,
            clicks, wheelEvents, clipCalls, clipDenied, lastClipError, ntClipBlocked, strokeSegments = strokes.Count, events });

    private void StartDemo(int seconds)
    {
        DoubleBuffered = true;
        demoSeconds = Math.Clamp(seconds, 5, 120);
        demoStarted = Environment.TickCount64;
        returnRequested = false;
        events.Clear();
        FormBorderStyle = FormBorderStyle.None;
        WindowState = FormWindowState.Normal;
        Bounds = SystemInformation.VirtualScreen;
        TopMost = true;
        demoTimer.Start();
        Refresh();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (demoSeconds > 0 && keyData == Keys.Escape)
        {
            returnRequested = true;
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void PaintDemo(Graphics graphics)
    {
        graphics.Clear(Color.FromArgb(12, 22, 42));
        using var title = new Font("Microsoft YaHei UI", 32, FontStyle.Bold);
        using var body = new Font("Microsoft YaHei UI", 18);
        using var countdown = new Font("Microsoft YaHei UI", 64, FontStyle.Bold);
        using var muted = new SolidBrush(Color.FromArgb(177, 197, 218));
        using var accent = new SolidBrush(Color.FromArgb(64, 222, 187));
        using var stroke = new Pen(Color.FromArgb(64, 222, 187), 5);
        int remaining = Math.Max(0, (int)Math.Ceiling(demoSeconds - (Environment.TickCount64 - demoStarted) / 1000d));
        foreach (var screen in Screen.AllScreens)
        {
            int x = screen.Bounds.Left - Left + 70, y = screen.Bounds.Top - Top + 90;
            graphics.DrawString("你现在位于隔离桌面", title, Brushes.White, x, y);
            graphics.DrawString("原桌面仍在后台，结束后会自动返回", body, muted, x, y + 75);
            graphics.DrawString(returnRequested ? "正在返回…" : $"{remaining} 秒", countdown, accent, x, y + 135);
            graphics.DrawString("移动鼠标 · 左键点击 · 按住拖动画线 · 滚轮", body, Brushes.White, x, y + 275);
            graphics.DrawString("按 Esc 可立即返回原桌面", body, muted, x, y + 320);
            string capture = GetCapture() == Handle ? "已捕获（拖动中）" : "已释放";
            graphics.DrawString($"点击 {clicks} 次    滚轮 {wheelEvents} 次    鼠标 {capture}", body, accent, x, y + 390);
            graphics.DrawString($"坐标 {mousePosition.X}, {mousePosition.Y}", body, muted, x, y + 435);
        }
        foreach (var segment in strokes) graphics.DrawLine(stroke, segment.From, segment.To);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            captureLoopTimer.Dispose();
            demoTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] private static extern nint GetCapture();
    [DllImport("user32")] private static extern nint GetMessageExtraInfo();
    [DllImport("user32")] private static extern bool ReleaseCapture();
    [DllImport("user32", SetLastError = true)] private static extern bool ClipCursor(ref WindowNative.Rect rect);
    [DllImport("user32")] private static extern int ShowCursor(bool show);
    [DllImport("win32u", SetLastError = true)] private static extern bool NtUserClipCursor(ref WindowNative.Rect rect);
}
