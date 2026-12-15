using System.Runtime.InteropServices;
using RemoteDesktop.Shared.Models;

namespace RemoteDesktop.Host.Input;

/// <summary>
/// Injects mouse/keyboard events received from the client into the host session via SendInput.
/// Client coordinates are normalized to 0..65535 over the *captured display*, so they stay correct
/// even when the client resizes its window or the stream is scaled — we map them to that monitor's
/// slice of the virtual desktop here.
/// </summary>
public sealed class InputInjector
{
    private readonly DisplayInfo _display;

    // What the remote side currently holds down, so a session that dies mid-press can release it
    // instead of leaving the local user with a stuck modifier or mouse button.
    private readonly object _heldLock = new();
    private readonly HashSet<(ushort Scan, ushort Vk, bool Extended)> _heldKeys = new();
    private readonly HashSet<Shared.Models.MouseButton> _heldButtons = new();
    private ushort _lastNx, _lastNy;

    public InputInjector(DisplayInfo display) => _display = display;

    public void MouseMove(in MouseMoveEvent e)
    {
        _lastNx = e.Nx; _lastNy = e.Ny;
        SendMouseAbsolute(e.Nx, e.Ny, MOUSEEVENTF_MOVE, 0, 0);
    }

    public void MouseButton(in MouseButtonEvent e)
    {
        _lastNx = e.Nx; _lastNy = e.Ny;
        lock (_heldLock)
        {
            if (e.Down) _heldButtons.Add(e.Button);
            else _heldButtons.Remove(e.Button);
        }
        SendButton(e.Button, e.Down, e.Nx, e.Ny);
    }

    /// <summary>Sends an up event for every key and mouse button the remote side still holds.</summary>
    public void ReleaseAll()
    {
        (ushort Scan, ushort Vk, bool Extended)[] keys;
        Shared.Models.MouseButton[] buttons;
        lock (_heldLock)
        {
            keys = _heldKeys.ToArray();
            buttons = _heldButtons.ToArray();
            _heldKeys.Clear();
            _heldButtons.Clear();
        }
        foreach (var k in keys) SendKey(k.Scan, k.Vk, k.Extended, down: false);
        foreach (var b in buttons) SendButton(b, down: false, _lastNx, _lastNy);
    }

    private void SendButton(Shared.Models.MouseButton button, bool down, ushort nx, ushort ny)
    {
        var e = (Button: button, Down: down);

        var (flag, data) = e.Button switch
        {
            Shared.Models.MouseButton.Left => (e.Down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP, 0u),
            Shared.Models.MouseButton.Right => (e.Down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP, 0u),
            Shared.Models.MouseButton.Middle => (e.Down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP, 0u),
            Shared.Models.MouseButton.X1 => (e.Down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP, (uint)XBUTTON1),
            Shared.Models.MouseButton.X2 => (e.Down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP, (uint)XBUTTON2),
            _ => (0u, 0u),
        };
        if (flag != 0) SendMouseAbsolute(nx, ny, MOUSEEVENTF_MOVE | flag, data, 0);
    }

    public void MouseWheel(in MouseWheelEvent e)
    {
        if (e.DeltaY != 0) SendMouseAbsolute(e.Nx, e.Ny, MOUSEEVENTF_MOVE | MOUSEEVENTF_WHEEL, 0, e.DeltaY);
        if (e.DeltaX != 0) SendMouseAbsolute(e.Nx, e.Ny, MOUSEEVENTF_MOVE | MOUSEEVENTF_HWHEEL, 0, e.DeltaX);
    }

    public void Key(in KeyEventData e)
    {
        ushort vk = e.ScanCode == 0 ? e.VirtualKey : (ushort)0;
        var id = (e.ScanCode, vk, e.Extended);
        lock (_heldLock)
        {
            if (e.Down) _heldKeys.Add(id);
            else _heldKeys.Remove(id);
            // Ctrl+Alt+Del can't be injected with SendInput — Windows reserves it (Secure Attention
            // Sequence). Detect the chord and raise it through SendSAS instead.
            if (e.Down && IsDelete(e) && HeldMatch(IsCtrl) && HeldMatch(IsAlt))
            {
                RaiseSas();
                return;
            }
        }
        SendKey(e.ScanCode, e.VirtualKey, e.Extended, e.Down);
    }

    private static bool IsDelete(in KeyEventData e) => e.ScanCode == 0 ? e.VirtualKey == 0x2E : e.ScanCode == 0x53;
    private static bool IsCtrl((ushort Scan, ushort Vk, bool Ext) k) => k.Scan == 0 ? k.Vk is 0x11 or 0xA2 or 0xA3 : k.Scan == 0x1D;
    private static bool IsAlt((ushort Scan, ushort Vk, bool Ext) k) => k.Scan == 0 ? k.Vk is 0x12 or 0xA4 or 0xA5 : k.Scan == 0x38;
    private bool HeldMatch(Func<(ushort, ushort, bool), bool> f) => _heldKeys.Any(k => f(k));

    /// <summary>Ctrl+Alt+Del via sas.dll. Works from the SYSTEM agent (login support) when the
    /// SoftwareSASGeneration policy allows services; from a normal user host it is refused by Windows.</summary>
    private static void RaiseSas()
    {
        try
        {
            SendSAS(false);
            Service.AgentDiag.Log("SendSAS(Ctrl+Alt+Del) dipanggil");
        }
        catch (Exception ex) { Service.AgentDiag.Log("SendSAS gagal: " + ex.Message); }
    }

    [DllImport("sas.dll")] private static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);

    private static void SendKey(ushort scanCode, ushort virtualKey, bool extended, bool down)
    {
        var input = new INPUT { type = INPUT_KEYBOARD };
        input.U.ki = new KEYBDINPUT
        {
            wVk = 0,
            wScan = scanCode,
            dwFlags = KEYEVENTF_SCANCODE
                      | (down ? 0u : KEYEVENTF_KEYUP)
                      | (extended ? KEYEVENTF_EXTENDEDKEY : 0u),
        };
        // No scancode (e.g. the Android viewer sends VKs): inject by VK, but KEEP the extended bit and give
        // apps a real scancode too — otherwise arrows/Home/End/Del/Win look like their numpad twins and
        // Shift+Arrow selection breaks with NumLock on.
        if (scanCode == 0)
        {
            input.U.ki.wVk = virtualKey;
            input.U.ki.wScan = (ushort)MapVirtualKey(virtualKey, MAPVK_VK_TO_VSC);
            input.U.ki.dwFlags = (down ? 0u : KEYEVENTF_KEYUP) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u);
        }
        SendOne(input);
    }

    private void SendMouseAbsolute(ushort nx, ushort ny, uint flags, uint mouseData, int scroll)
    {
        // 1) normalized-over-display -> host pixel on that monitor
        double px = _display.X + (nx / 65535.0) * _display.Width;
        double py = _display.Y + (ny / 65535.0) * _display.Height;

        // 2) host pixel -> 0..65535 over the whole virtual desktop (what SendInput expects)
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN) - 1);
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN) - 1);

        int ax = (int)Math.Round((px - vx) * 65535.0 / vw);
        int ay = (int)Math.Round((py - vy) * 65535.0 / vh);

        var input = new INPUT { type = INPUT_MOUSE };
        input.U.mi = new MOUSEINPUT
        {
            dx = ax,
            dy = ay,
            mouseData = (flags & (MOUSEEVENTF_WHEEL | MOUSEEVENTF_HWHEEL)) != 0 ? unchecked((uint)scroll) : mouseData,
            dwFlags = flags | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
        };
        SendOne(input);
    }

    private static void SendOne(INPUT input)
    {
        var arr = new[] { input };
        uint sent = SendInput(1, arr, Marshal.SizeOf<INPUT>());
        if (Capture.DesktopFollow.Enabled && Capture.DesktopFollow.BoundThreadDesktop == "Winlogon" && _diagCount < 60)
        {
            // Login-screen diagnostics: what was injected, whether Windows took it, and which window has
            // focus there — tells "blocked" apart from "accepted but nothing focused".
            _diagCount++;
            int le = Marshal.GetLastWin32Error();
            IntPtr fg = GetForegroundWindow();
            var cls = new System.Text.StringBuilder(128);
            if (fg != IntPtr.Zero) GetClassName(fg, cls, cls.Capacity);
            string what = input.type == INPUT_KEYBOARD
                ? $"key vk=0x{input.U.ki.wVk:X2} scan=0x{input.U.ki.wScan:X2} flags=0x{input.U.ki.dwFlags:X}"
                : $"mouse flags=0x{input.U.mi.dwFlags:X}";
            Service.AgentDiag.Log($"inject {what} -> sent={sent} err={le} fg=0x{fg:X} '{cls}'");
        }
        if (sent == 0 && Capture.DesktopFollow.Enabled)
        {
            // Agent mode: make a blocked injection visible in agent.log (rate-limited) instead of silent.
            int err = Marshal.GetLastWin32Error();
            long now = Environment.TickCount64;
            if (now - _lastFailLog > 3000)
            {
                _lastFailLog = now;
                Service.AgentDiag.Log($"SendInput FAILED err={err} on '{Capture.DesktopFollow.BoundThreadDesktop}'");
            }
        }
    }

    private static long _lastFailLog;
    private static int _diagCount;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    // ---------- P/Invoke ----------

    private const int INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080, MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const int XBUTTON1 = 0x0001, XBUTTON2 = 0x0002;

    private const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_SCANCODE = 0x0008, KEYEVENTF_EXTENDEDKEY = 0x0001;

    private const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private const uint MAPVK_VK_TO_VSC = 0;
    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public int type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
}
