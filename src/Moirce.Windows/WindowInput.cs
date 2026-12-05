using System.Runtime.InteropServices;

namespace Moirce.Windows;

public sealed class WindowInput
{
    private uint buttons;
    private uint injectedButtons;
    private readonly HashSet<ushort> injectedKeys = [];
    public void Send(nint window, GameInput input, bool systemInput, string desktopName)
    {
        if (systemInput && WindowNative.InputDesktopName() != desktopName)
            throw new InvalidOperationException("The session desktop is not active; refusing global input.");
        if (systemInput && WindowNative.GetForegroundWindow() != window)
            throw new InvalidOperationException("The game window is not foreground; refusing global input.");
        switch (input)
        {
            case PointerInput pointer:
                if (pointer.Kind != PointerKind.Mouse) throw new CapabilityUnavailableException("Desktop message input supports a mouse; native touch injection is not enabled.");
                if (pointer.PointerId != 0) throw new CapabilityUnavailableException("Windows mouse injection has one pointer.");
                uint mask = pointer.Button switch { PointerButton.Left => 1u, PointerButton.Right => 2u, PointerButton.Middle => 16u, _ => 0u };
                if (pointer.Phase == PointerPhase.Down) buttons |= mask;
                if (pointer.Phase == PointerPhase.Up) buttons &= ~mask;
                if (systemInput)
                {
                    var at = new WindowNative.Point(pointer.X, pointer.Y);
                    WindowNative.Check(WindowNative.ClientToScreen(window, ref at));
                    int width = WindowNative.GetSystemMetrics(78), height = WindowNative.GetSystemMetrics(79);
                    uint action = pointer.Phase switch
                    {
                        PointerPhase.Down => pointer.Button switch { PointerButton.Right => 8u, PointerButton.Middle => 32u, _ => 2u },
                        PointerPhase.Up => pointer.Button switch { PointerButton.Right => 16u, PointerButton.Middle => 64u, _ => 4u },
                        PointerPhase.Cancel => 4u | 16u | 64u, _ => 0u
                    };
                    Inject(new() { X = (int)((long)(at.X - WindowNative.GetSystemMetrics(76)) * 65535 / Math.Max(1, width - 1)),
                        Y = (int)((long)(at.Y - WindowNative.GetSystemMetrics(77)) * 65535 / Math.Max(1, height - 1)),
                        MouseFlags = 0xC001 | action });
                    injectedButtons = pointer.Phase == PointerPhase.Cancel ? 0 : buttons;
                }
                else
                {
                    uint message = pointer.Phase switch
                    {
                        PointerPhase.Down => pointer.Button switch { PointerButton.Right => 0x204u, PointerButton.Middle => 0x207u, _ => 0x201u },
                        PointerPhase.Up => pointer.Button switch { PointerButton.Right => 0x205u, PointerButton.Middle => 0x208u, _ => 0x202u },
                        PointerPhase.Cancel => 0x1Fu, _ => 0x200u
                    };
                    WindowNative.Check(WindowNative.PostMessage(window, message, buttons, Pack(pointer.X, pointer.Y)));
                }
                if (pointer.Phase == PointerPhase.Cancel) buttons = 0;
                break;
            case ScrollInput scroll:
                if (systemInput)
                {
                    Send(window, new PointerInput(PointerPhase.Move, scroll.X, scroll.Y, PointerButton.None), true, desktopName);
                    if (scroll.DeltaY != 0) Inject(new() { MouseFlags = 0x800, MouseData = unchecked((uint)scroll.DeltaY) });
                    if (scroll.DeltaX != 0) Inject(new() { MouseFlags = 0x1000, MouseData = unchecked((uint)scroll.DeltaX) });
                }
                else
                {
                    var at = new WindowNative.Point(scroll.X, scroll.Y); WindowNative.Check(WindowNative.ClientToScreen(window, ref at));
                    if (scroll.DeltaY != 0) Post(0x20A, unchecked((uint)(scroll.DeltaY << 16)) | buttons, Pack(at.X, at.Y));
                    if (scroll.DeltaX != 0) Post(0x20E, unchecked((uint)(scroll.DeltaX << 16)) | buttons, Pack(at.X, at.Y));
                }
                break;
            case KeyInput key:
                ushort code = KeyCode(key.Key);
                foreach (bool up in key.Phase == KeyPhase.Press ? new[] { false, true } : new[] { key.Phase == KeyPhase.Up })
                {
                    if (systemInput)
                    {
                        Inject(new() { Type = 1, VirtualKey = code, KeyFlags = (up ? 2u : 0u) | (IsExtended(code) ? 1u : 0u) });
                        if (up) injectedKeys.Remove(code); else injectedKeys.Add(code);
                    }
                    else Post(up ? 0x101u : 0x100u, code, (nint)(1u | WindowNative.MapVirtualKey(code, 0) << 16 | (up ? 0xC0000000u : 0)));
                }
                break;
            case TextInput text:
                foreach (char character in text.Text)
                {
                    if (systemInput)
                    {
                        Inject(new() { Type = 1, ScanCode = character, KeyFlags = 4 });
                        Inject(new() { Type = 1, ScanCode = character, KeyFlags = 6 });
                    }
                    else Post(0x102, character, 1);
                }
                break;
            default: throw new ArgumentOutOfRangeException(nameof(input));
        }
        void Post(uint message, nuint wp, nint lp) => WindowNative.Check(WindowNative.PostMessage(window, message, wp, lp));
    }
    // Release only keys/buttons injected by this session while its desktop is still active.
    public void Release(nint window, string desktopName)
    {
        if (WindowNative.InputDesktopName() == desktopName)
        {
            foreach (ushort key in injectedKeys)
                Inject(new() { Type = 1, VirtualKey = key, KeyFlags = 2u | (IsExtended(key) ? 1u : 0u) });
            uint flags = ((injectedButtons & 1) != 0 ? 4u : 0u) | ((injectedButtons & 2) != 0 ? 16u : 0u) | ((injectedButtons & 16) != 0 ? 64u : 0u);
            if (flags != 0) Inject(new() { MouseFlags = flags });
        }
        injectedKeys.Clear(); injectedButtons = 0; buttons = 0;
        if (window != 0) WindowNative.PostMessage(window, 0x1F, 0, 0);
    }
    private static bool IsExtended(ushort key) => key is >= 0x21 and <= 0x2E or 0x5B or 0x5C or 0x6F or 0xA3 or 0xA5;
    public static ushort KeyCode(string key)
    {
        key = key switch { "ArrowUp" => "Up", "ArrowDown" => "Down", "ArrowLeft" => "Left", "ArrowRight" => "Right",
            "Backspace" => "Back", "Control" => "ControlKey", "Shift" => "ShiftKey", "Alt" => "Menu", _ => key };
        if (!Enum.TryParse<Keys>(key, true, out var result) || (int)result is < 1 or > 255)
            throw new ArgumentException($"Unknown key: {key}");
        return (ushort)result;
    }
    private static nint Pack(int x, int y) => (nint)((x & 0xffff) | (y & 0xffff) << 16);
    private static void Inject(WindowNative.Input input)
    {
        if (input.Type == 1) input.KeyboardExtra = 0x4D4F4952; else input.Extra = 0x4D4F4952;
        if (WindowNative.SendInput(1, [input], Marshal.SizeOf<WindowNative.Input>()) != 1)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
}
