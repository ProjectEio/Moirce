using System.Runtime.InteropServices;

namespace Moirce.Windows;

/// <summary>Reparents an existing same-desktop HWND and restores it on disposal. Does not own the source process.</summary>
public sealed class WindowEmbedding : IDisposable
{
    private readonly nint source, parent, owner, style;
    private readonly WindowNative.Rect rectangle;
    private readonly bool visible;
    private bool disposed;
    public nint Source => source;
    public WindowEmbedding(nint source, nint host)
    {
        if (!WindowNative.IsWindow(source) || !WindowNative.IsWindow(host) || source == host || IsChild(source, host)) throw new ArgumentException("Invalid source or parent HWND.");
        uint sourceThread = WindowNative.GetWindowThreadProcessId(source, out _), hostThread = WindowNative.GetWindowThreadProcessId(host, out _);
        if (WindowNative.ObjectName(WindowNative.GetThreadDesktop(sourceThread)) != WindowNative.ObjectName(WindowNative.GetThreadDesktop(hostThread)))
            throw new CapabilityUnavailableException("Native embedding requires the same Windows desktop. Use GPU preview for an isolated desktop.");
        if (!AreDpiAwarenessContextsEqual(WindowNative.GetWindowDpiAwarenessContext(source), WindowNative.GetWindowDpiAwarenessContext(host)))
            throw new CapabilityUnavailableException("Native embedding requires matching DPI awareness contexts.");
        this.source = source; style = GetWindowLongPtr(source, -16);
        parent = ((long)style & 0x40000000) != 0 ? GetParent(source) : 0;
        owner = WindowNative.GetWindow(source, 4); visible = WindowNative.IsWindowVisible(source);
        WindowNative.Check(WindowNative.GetWindowRect(source, out rectangle));
        try
        {
            WindowNative.SetWindowLongPtr(source, -16, (nint)(((long)style | 0x40000000L) & ~(0x80000000L | 0x00CF0000L)));
            WindowNative.SetParentChecked(source, host);
            ResizeToHost(host);
            ShowWindow(source, 5);
        }
        catch { Dispose(); throw; }
    }
    public void ResizeToHost(nint host)
    {
        WindowNative.Check(WindowNative.GetClientRect(host, out var rect));
        WindowNative.Check(WindowNative.SetWindowPos(source, 0, 0, 0, rect.Right, rect.Bottom, 0x0034));
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        if (!WindowNative.IsWindow(source)) return;
        ShowWindow(source, 0);
        WindowNative.SetParentChecked(source, parent);
        WindowNative.SetWindowLongPtr(source, -16, style);
        if (parent == 0 && owner != 0) WindowNative.SetWindowLongPtr(source, -8, owner);
        var position = new WindowNative.Point(rectangle.Left, rectangle.Top);
        if (parent != 0) MapWindowPoints(0, parent, ref position, 1);
        WindowNative.Check(WindowNative.SetWindowPos(source, 0, position.X, position.Y, rectangle.Right - rectangle.Left, rectangle.Bottom - rectangle.Top, 0x0034));
        if (visible) ShowWindow(source, 8);
        RedrawWindow(source, 0, 0, 0x0585);
    }
    [DllImport("user32")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32")] private static extern nint GetParent(nint window);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32")] private static extern int MapWindowPoints(nint from, nint to, ref WindowNative.Point point, uint count);
    [DllImport("user32")] private static extern bool AreDpiAwarenessContextsEqual(nint a, nint b);
    [DllImport("user32")] private static extern bool RedrawWindow(nint window, nint rectangle, nint region, uint flags);
}
