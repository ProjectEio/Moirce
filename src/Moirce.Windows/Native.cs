using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Moirce.Windows;

public static class WindowNative
{
    public const uint DesktopAccess = 0x000F01FF;
    public static void Check(bool result) { if (!result) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    public static nint Check(nint result) { if (result == 0) throw new Win32Exception(Marshal.GetLastWin32Error()); return result; }
    public static string ObjectName(nint value)
    {
        var name = new StringBuilder(256);
        Check(GetUserObjectInformation(value, 2, name, 512, out _));
        return name.ToString();
    }
    public static string InputDesktopName()
    {
        nint desktop = Check(OpenInputDesktop(0, false, 1));
        try { return ObjectName(desktop); } finally { CloseDesktop(desktop); }
    }
    public static T OnDesktop<T>(nint desktop, Func<T> action)
    {
        nint previous = GetThreadDesktop(GetCurrentThreadId());
        Check(SetThreadDesktop(desktop));
        try { return action(); } finally { Check(SetThreadDesktop(previous)); }
    }
    public static (int X, int Y, int Width, int Height) ClientArea(nint window)
    {
        Check(GetClientRect(window, out var client));
        Check(GetWindowRect(window, out var outer));
        var origin = new Point(); Check(ClientToScreen(window, ref origin));
        return (origin.X - outer.Left, origin.Y - outer.Top, client.Right, client.Bottom);
    }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; public Point(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct GuiInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public Rect CaretRect;
    }
    public delegate bool EnumWindow(nint window, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern nint OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("user32", SetLastError = true)] public static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32", SetLastError = true)] public static extern bool CloseDesktop(nint desktop);
    [DllImport("user32", SetLastError = true)] public static extern bool SwitchDesktop(nint desktop);
    [DllImport("user32", SetLastError = true)] public static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32")] public static extern nint GetThreadDesktop(uint tid);
    [DllImport("kernel32")] public static extern uint GetCurrentThreadId();
    [DllImport("user32")] public static extern nint GetProcessWindowStation();
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern nint OpenWindowStation(string name, bool inherit, uint access);
    [DllImport("user32", SetLastError = true)] public static extern bool CloseWindowStation(nint station);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder text, uint size, out uint needed);
    [DllImport("user32", SetLastError = true)] public static extern bool EnumDesktopWindows(nint desktop, EnumWindow callback, nint data);
    [DllImport("user32")] public static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] public static extern nint GetWindow(nint window, uint command);
    [DllImport("user32", SetLastError = true)] public static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32", SetLastError = true)] public static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32", SetLastError = true)] public static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32", SetLastError = true)] public static extern bool GetCursorPos(out Point point);
    [DllImport("user32", SetLastError = true)] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32", SetLastError = true)] public static extern bool GetClipCursor(out Rect rect);
    [DllImport("user32", SetLastError = true)] public static extern bool ClipCursor(nint rect);
    [DllImport("user32")] public static extern nint GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32", SetLastError = true)] public static extern bool GetGUIThreadInfo(uint tid, ref GuiInfo info);
    [DllImport("user32", SetLastError = true)] public static extern bool PostMessage(nint window, uint message, nuint wparam, nint lparam);
    [DllImport("user32", SetLastError = true)] public static extern nint SendMessageTimeout(nint window, uint message, nuint wparam, nint lparam, uint flags, uint timeout, out nuint result);
    public static void SetParentChecked(nint source, nint parent)
    {
        Marshal.SetLastPInvokeError(0);
        if (SetParent(source, parent) == 0 && Marshal.GetLastPInvokeError() != 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    [DllImport("user32")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32")] public static extern bool IsWindow(nint window);
    [DllImport("user32", SetLastError = true)] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] public static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32", SetLastError = true)] private static extern nint SetParent(nint window, nint parent);
    [DllImport("user32")] public static extern nint GetWindowDpiAwarenessContext(nint window);
    [DllImport("user32")] public static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")] public static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32")] public static extern uint MapVirtualKey(uint code, uint type);
    [DllImport("user32", SetLastError = true)] public static extern uint SendInput(uint count, Input[] input, int size);
    [StructLayout(LayoutKind.Explicit, Size = 40)] public struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public uint MouseData;
        [FieldOffset(20)] public uint MouseFlags;
        [FieldOffset(8)] public ushort VirtualKey;
        [FieldOffset(10)] public ushort ScanCode;
        [FieldOffset(12)] public uint KeyFlags;
        [FieldOffset(32)] public nuint Extra;
        [FieldOffset(24)] public nuint KeyboardExtra;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Hwnd; public uint Message; public nuint WParam; public nint LParam; public uint Time; public Point Pt; }
    private delegate void WinEventProc(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint eventThread, uint time);
    [DllImport("user32", SetLastError = true)] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] private static extern int GetMessage(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32")] private static extern bool PeekMessage(out Msg msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32", SetLastError = true)] private static extern bool PostThreadMessage(uint tid, uint msg, nuint wparam, nint lparam);

    public static async Task<nint> WaitForWindowAsync(int processId, Func<nint> find, string? desktopName = null, CancellationToken cancellationToken = default)
    {
        nint existing = find();
        if (existing != 0) return existing;
        if (desktopName != null && ObjectName(GetThreadDesktop(GetCurrentThreadId())) != desktopName)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(15));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                nint found = find();
                if (found != 0) return found;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
        var tcs = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            nint hook = 0;
            uint tid = GetCurrentThreadId();
            CancellationTokenRegistration cancel = default;
            try
            {
                _ = PeekMessage(out _, 0, 0, 0, 0);
                cancel = cancellationToken.Register(() => PostThreadMessage(tid, 0x0012, 0, 0));
                if (cancellationToken.IsCancellationRequested) { tcs.TrySetCanceled(cancellationToken); return; }
                WinEventProc callback = (_, _, hwnd, idObject, idChild, _, _) =>
                {
                    if (idObject != 0 || idChild != 0 || hwnd == 0) return;
                    nint found = find();
                    if (found != 0 && tcs.TrySetResult(found)) PostThreadMessage(tid, 0x0012, 0, 0);
                };
                hook = Check(SetWinEventHook(0x8000, 0x8002, 0, callback, (uint)processId, 0, 0));
                nint afterHook = find();
                if (afterHook != 0) { tcs.TrySetResult(afterHook); return; }
                while (!cancellationToken.IsCancellationRequested && GetMessage(out _, 0, 0, 0) > 0 && !tcs.Task.IsCompleted) { }
                tcs.TrySetCanceled(cancellationToken);
                GC.KeepAlive(callback);
            }
            catch (Exception error) { tcs.TrySetException(error); }
            finally
            {
                cancel.Dispose();
                if (hook != 0) UnhookWinEvent(hook);
            }
        }) { IsBackground = true, Name = "Moirce window wait" };
        // The out-of-context WinEvent hook needs a message loop, not a single-threaded apartment.
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        try { return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally { thread.Join(); }
    }
}
