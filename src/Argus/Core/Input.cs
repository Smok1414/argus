using System.Runtime.InteropServices;
using static Argus.Core.Native;

namespace Argus.Core;

/// <summary>Key names → virtual keys. Letters/digits map to layout-independent VKs so "ctrl+c" works on any keyboard layout.</summary>
public static class KeyMap
{
    private static readonly Dictionary<string, ushort> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["lctrl"] = 0xA2, ["rctrl"] = 0xA3,
        ["shift"] = 0x10, ["lshift"] = 0xA0, ["rshift"] = 0xA1,
        ["alt"] = 0x12, ["menu"] = 0x12, ["lalt"] = 0xA4, ["ralt"] = 0xA5, ["altgr"] = 0xA5,
        ["win"] = 0x5B, ["super"] = 0x5B, ["cmd"] = 0x5B, ["meta"] = 0x5B, ["lwin"] = 0x5B, ["rwin"] = 0x5C,
        ["enter"] = 0x0D, ["return"] = 0x0D, ["esc"] = 0x1B, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20, ["spacebar"] = 0x20,
        ["backspace"] = 0x08, ["bksp"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["arrowup"] = 0x26, ["arrowdown"] = 0x28, ["arrowleft"] = 0x25, ["arrowright"] = 0x27,
        ["capslock"] = 0x14, ["numlock"] = 0x90, ["scrolllock"] = 0x91, ["printscreen"] = 0x2C, ["prtsc"] = 0x2C, ["pause"] = 0x13,
        ["apps"] = 0x5D, ["contextmenu"] = 0x5D,
        ["plus"] = 0xBB, ["minus"] = 0xBD, ["comma"] = 0xBC, ["period"] = 0xBE, ["dot"] = 0xBE, ["slash"] = 0xBF, ["backslash"] = 0xDC,
        ["semicolon"] = 0xBA, ["quote"] = 0xDE, ["backtick"] = 0xC0, ["grave"] = 0xC0, ["lbracket"] = 0xDB, ["rbracket"] = 0xDD, ["equals"] = 0xBB,
        ["="] = 0xBB, ["-"] = 0xBD, [","] = 0xBC, ["."] = 0xBE, ["/"] = 0xBF, ["\\"] = 0xDC, [";"] = 0xBA, ["'"] = 0xDE, ["`"] = 0xC0, ["["] = 0xDB, ["]"] = 0xDD,
        ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["volumemute"] = 0xAD, ["medianext"] = 0xB0, ["mediaprev"] = 0xB1, ["mediaplay"] = 0xB3,
        ["browserback"] = 0xA6, ["browserforward"] = 0xA7, ["browserrefresh"] = 0xA8,
        ["num0"] = 0x60, ["num1"] = 0x61, ["num2"] = 0x62, ["num3"] = 0x63, ["num4"] = 0x64, ["num5"] = 0x65, ["num6"] = 0x66, ["num7"] = 0x67, ["num8"] = 0x68, ["num9"] = 0x69,
        ["multiply"] = 0x6A, ["add"] = 0x6B, ["subtract"] = 0x6D, ["decimal"] = 0x6E, ["divide"] = 0x6F,
    };

    private static readonly HashSet<ushort> Extended =
        [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0xA3, 0xA5, 0x6F, 0x90, 0x2C, 0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB3, 0xA6, 0xA7, 0xA8];

    public static bool IsExtended(ushort vk) => Extended.Contains(vk);
    public static bool IsModifier(ushort vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);

    public static bool TryVk(string name, out ushort vk)
    {
        name = name.Trim();
        if (Map.TryGetValue(name, out vk)) return true;
        if (name.Length == 1)
        {
            char c = char.ToUpperInvariant(name[0]);
            if (c is (>= 'A' and <= 'Z') or (>= '0' and <= '9')) { vk = c; return true; }
        }
        if (name.Length is 2 or 3 && (name[0] is 'f' or 'F') && int.TryParse(name.AsSpan(1), out int f) && f is >= 1 and <= 24) { vk = (ushort)(0x70 + f - 1); return true; }
        vk = 0; return false;
    }

    /// <summary>Parses "ctrl+shift+s" into VKs (modifiers first, in the given order).</summary>
    public static ushort[] ParseCombo(string combo)
    {
        var parts = combo.Trim() == "+" ? ["plus"] : combo.Replace("++", "+plus").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) throw new ToolError($"Empty key combo. Examples: \"enter\", \"ctrl+s\", \"alt+f4\", \"win+r\".");
        var vks = new ushort[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            if (!TryVk(parts[i], out vks[i]))
                throw new ToolError($"Unknown key '{parts[i]}' in \"{combo}\". Use names like ctrl, shift, alt, win, enter, esc, tab, space, backspace, delete, home, end, pageup, pagedown, up/down/left/right, f1-f24, a-z, 0-9. To enter text use the type tool.");
        return vks;
    }

    public static string Canonical(string combo) => CanonicalVks(ParseCombo(combo));

    public static string CanonicalVks(ushort[] vks)
    {
        static string N(ushort v) => v switch { 0x11 or 0xA2 or 0xA3 => "ctrl", 0x10 or 0xA0 or 0xA1 => "shift", 0x12 or 0xA4 or 0xA5 => "alt", 0x5B or 0x5C => "win", 0x2E => "delete", _ => "vk" + v };
        return string.Join("+", vks.Select(N).Distinct().OrderBy(s => s, StringComparer.Ordinal));
    }

    public static bool TryParseHotkey(string combo, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        try
        {
            foreach (var k in ParseCombo(combo))
            {
                switch (k)
                {
                    case 0x11 or 0xA2 or 0xA3: mods |= 0x2; break;
                    case 0x10 or 0xA0 or 0xA1: mods |= 0x4; break;
                    case 0x12 or 0xA4 or 0xA5: mods |= 0x1; break;
                    case 0x5B or 0x5C: mods |= 0x8; break;
                    default: vk = k; break;
                }
            }
            return vk != 0;
        }
        catch { return false; }
    }
}

/// <summary>Synthetic mouse and keyboard via SendInput. Tracks what is held so an abort can always release it.</summary>
public sealed class InputDriver
{
    private readonly HashSet<ushort> _heldKeys = [];
    private readonly HashSet<string> _heldButtons = [];
    private readonly object _gate = new();
    // Keys and buttons the agent asked to keep down between calls, released by a timer if it never lets go.
    private readonly HashSet<ushort> _latchedKeys = [];
    private readonly HashSet<string> _latchedButtons = [];
    private System.Threading.Timer? _latchTimer;

    public ushort[] LatchedKeys { get { lock (_gate) return [.. _latchedKeys]; } }
    public string[] LatchedButtons { get { lock (_gate) return [.. _latchedButtons]; } }

    public void Latch(ushort[] keys, string? button, int timeoutMs)
    {
        lock (_gate)
        {
            _latchTimer?.Dispose();
            _latchTimer = new System.Threading.Timer(_ => Unlatch(null, null), null, timeoutMs, System.Threading.Timeout.Infinite);
        }
        foreach (var k in keys) { lock (_gate) _latchedKeys.Add(k); KeyDown(k); Thread.Sleep(8); }
        if (button != null) { lock (_gate) _latchedButtons.Add(button); ButtonDown(button); }
    }

    /// <summary>Release latched input: the given keys/button, or everything latched when both are null.</summary>
    public void Unlatch(ushort[]? keys, string? button)
    {
        bool all = keys == null && button == null;
        foreach (var k in all ? LatchedKeys : keys ?? [])
        {
            try { KeyUp(k); } catch (ToolError) { }
            lock (_gate) _latchedKeys.Remove(k);
        }
        foreach (var b in all ? LatchedButtons : button != null ? [button] : [])
        {
            try { ButtonUp(b); } catch (ToolError) { }
            lock (_gate) _latchedButtons.Remove(b);
        }
        lock (_gate) if (_latchedKeys.Count == 0 && _latchedButtons.Count == 0) { _latchTimer?.Dispose(); _latchTimer = null; }
    }

    /// <summary>Raw relative motion (games, 3D viewports). Windows pointer acceleration applies.</summary>
    public void MoveBy(int dx, int dy)
    {
        var mi = new INPUT { type = INPUT_MOUSE };
        mi.u.mi.dx = dx; mi.u.mi.dy = dy; mi.u.mi.dwFlags = MOUSEEVENTF_MOVE;
        Send(mi);
    }

    /// <summary>Set by the guard: true when the person touched the mouse or keyboard after the current action began.</summary>
    public static Func<bool>? HumanTookOver;

    public const string TookOverMessage =
        "Stopped mid-action: the user moved the mouse or pressed a key — the person always has priority. Nothing more was sent, " +
        "and every held key and button was released (an unfinished drag was dropped where the pointer was). Do not repeat the action right away: " +
        "the next one waits until the user is idle. Call see to check what state things are in first.";

    /// <summary>Presses and moves. Refuses as soon as the person takes over.</summary>
    private static void Send(params INPUT[] inputs)
    {
        if (HumanTookOver?.Invoke() == true) throw new ToolError(TookOverMessage);
        SendRaw(inputs);
    }

    /// <summary>Releases and restores: must always go through, whatever happens.</summary>
    private static void SendRaw(params INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        if (Safety.AdminBroker.TrySend(inputs)) return;
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
            throw new ToolError($"Windows rejected the synthetic input (SendInput sent {sent}/{inputs.Length}, error {Marshal.GetLastWin32Error()}). This happens on the secure desktop (UAC prompt / lock screen) or when the target runs elevated; a human has to handle that window.");
    }

    // ---- mouse -------------------------------------------------------------

    public static Point CursorPos() { GetCursorPos(out var p); return new Point(p.X, p.Y); }

    public void MoveTo(int x, int y)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        x = Math.Clamp(x, vx, vx + vw - 1); y = Math.Clamp(y, vy, vy + vh - 1);
        var mi = new INPUT { type = INPUT_MOUSE };
        mi.u.mi.dx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1));
        mi.u.mi.dy = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        mi.u.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        Send(mi);
        // Normalised coordinates can land one pixel off; make it exact.
        GetCursorPos(out var p);
        if (p.X != x || p.Y != y) SetCursorPos(x, y);
    }

    /// <summary>Human-like interpolated movement; required for drag-and-drop targets that track WM_MOUSEMOVE.</summary>
    public void GlideTo(int x, int y, int durationMs, CancellationToken ct)
    {
        var from = CursorPos();
        int steps = Math.Clamp(durationMs / 12, 4, 60);
        for (int i = 1; i <= steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            double t = i / (double)steps;
            t = t * t * (3 - 2 * t); // smoothstep
            MoveTo((int)Math.Round(from.X + (x - from.X) * t), (int)Math.Round(from.Y + (y - from.Y) * t));
            Thread.Sleep(Math.Max(1, durationMs / steps));
        }
    }

    private static (uint down, uint up) ButtonFlags(string button) => button switch
    {
        "left" => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
        "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
        _ => throw new ToolError($"Unknown mouse button '{button}'. Use left, right or middle."),
    };

    public void ButtonDown(string button)
    {
        var mi = new INPUT { type = INPUT_MOUSE }; mi.u.mi.dwFlags = ButtonFlags(button).down;
        lock (_gate) _heldButtons.Add(button);
        Send(mi);
    }

    public void ButtonUp(string button)
    {
        var mi = new INPUT { type = INPUT_MOUSE }; mi.u.mi.dwFlags = ButtonFlags(button).up;
        SendRaw(mi);
        lock (_gate) _heldButtons.Remove(button);
    }

    /// <summary>Raised on every synthetic click (screen coordinates); drives the visual ripple.</summary>
    public static event Action<int, int>? Clicked;

    /// <summary>Press, keep the button down for <paramref name="holdMs"/>, release. The release always happens.</summary>
    public void Press(int x, int y, string button, int holdMs, CancellationToken ct)
    {
        MoveTo(x, y);
        Thread.Sleep(25);
        Clicked?.Invoke(x, y);
        ButtonDown(button);
        try { ct.WaitHandle.WaitOne(holdMs); }
        finally { ButtonUp(button); }
        ct.ThrowIfCancellationRequested();
    }

    public void Click(int x, int y, string button, int count)
    {
        MoveTo(x, y);
        Thread.Sleep(25); // let hover state register
        Clicked?.Invoke(x, y);
        for (int i = 0; i < count; i++)
        {
            ButtonDown(button);
            Thread.Sleep(18);
            ButtonUp(button);
            if (i + 1 < count) Thread.Sleep(Math.Min(70, (int)GetDoubleClickTime() / 4));
        }
    }

    public void Wheel(int notchesVertical, int notchesHorizontal)
    {
        // One event per notch: many apps ignore large single deltas.
        void Spin(int notches, uint flag)
        {
            int dir = Math.Sign(notches);
            for (int i = 0; i < Math.Abs(notches); i++)
            {
                var mi = new INPUT { type = INPUT_MOUSE };
                mi.u.mi.dwFlags = flag; mi.u.mi.mouseData = unchecked((uint)(120 * dir));
                Send(mi);
                Thread.Sleep(12);
            }
        }
        Spin(notchesVertical, MOUSEEVENTF_WHEEL);
        Spin(notchesHorizontal, MOUSEEVENTF_HWHEEL);
    }

    // ---- keyboard ----------------------------------------------------------

    private static INPUT KeyEvent(ushort vk, bool up)
    {
        var ki = new INPUT { type = INPUT_KEYBOARD };
        ki.u.ki.wVk = vk;
        ki.u.ki.wScan = (ushort)MapVirtualKeyW(vk, 0);
        ki.u.ki.dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (KeyMap.IsExtended(vk) ? KEYEVENTF_EXTENDEDKEY : 0);
        return ki;
    }

    public void KeyDown(ushort vk) { lock (_gate) _heldKeys.Add(vk); Send(KeyEvent(vk, false)); }
    public void KeyUp(ushort vk) { SendRaw(KeyEvent(vk, true)); lock (_gate) _heldKeys.Remove(vk); }

    /// <summary>Press a chord: all keys down in order, then up in reverse.</summary>
    public void Chord(ushort[] vks, int holdMs = 0)
    {
        try
        {
            foreach (var vk in vks) { KeyDown(vk); Thread.Sleep(8); }
            if (holdMs > 0) Thread.Sleep(holdMs);
        }
        finally
        {
            for (int i = vks.Length - 1; i >= 0; i--) { try { KeyUp(vks[i]); } catch { } Thread.Sleep(4); }
        }
    }

    /// <summary>Outcome of a typing run, for the tool's report.</summary>
    public sealed record TypeStats(int Keys, int Packets, int LayoutSwitches, bool LayoutLeftSwitched = false);

    /// <summary>
    /// Types text the way a person does: real key presses in the keyboard layout that has each character,
    /// switching the target's layout when the text changes script (e.g. Russian ↔ English), and restoring it afterwards.
    /// Characters no installed layout can produce (emoji, typographic symbols) go through <paramref name="pasteRun"/>
    /// (clipboard, exact) when given, otherwise as Unicode packets.
    ///
    /// Why not Unicode packets for everything (what most automation does)? Text-framework editors — modern Notepad,
    /// RichEdit, some WinUI fields — auto-switch the input language when a packet's script differs from the active
    /// layout and drop or duplicate the characters that arrive meanwhile. Real keys never hit that path.
    /// Newlines become Enter, tabs become Tab.
    /// </summary>
    public TypeStats TypeText(string text, int perCharDelayMs, bool packetsOnly, CancellationToken ct, Action<string>? pasteRun = null, Func<string, bool>? beforeLayoutSwitch = null)
    {
        text = text.Replace("\r\n", "\n");
        int keys = 0, packets = 0, switches = 0;

        // The thread that owns keyboard focus decides the layout.
        var fg = GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        IntPtr focusHwnd = fg;
        if (fgThread != 0 && GetGUIThreadInfo(fgThread, ref gti) && gti.hwndFocus != IntPtr.Zero) focusHwnd = gti.hwndFocus;
        uint focusThread = focusHwnd != IntPtr.Zero ? GetWindowThreadProcessId(focusHwnd, out _) : 0;
        IntPtr original = focusThread != 0 ? GetKeyboardLayout(focusThread) : IntPtr.Zero;
        IntPtr current = original;
        IntPtr[] layouts = [];
        if (!packetsOnly && original != IntPtr.Zero)
        {
            int n = GetKeyboardLayoutList(0, null);
            if (n > 0) { layouts = new IntPtr[n]; GetKeyboardLayoutList(n, layouts); }
        }
        bool canSwitch = layouts.Length > 1;
        bool capsOn = false;
        if (!packetsOnly && fgThread != 0)
        {
            // Toggle state lives in the focused thread's input queue; attach briefly to read it.
            uint me = GetCurrentThreadId();
            bool attached = fgThread != me && AttachThreadInput(me, fgThread, true);
            capsOn = (GetKeyState(0x14) & 1) != 0;
            if (attached) AttachThreadInput(me, fgThread, false);
        }

        static bool Typeable(char ch, IntPtr hkl, out ushort vk, out bool shift)
        {
            vk = 0; shift = false;
            if (hkl == IntPtr.Zero) return false;
            short r = VkKeyScanExW(ch, hkl);
            if (r == -1) return false;
            int state = (r >> 8) & 0xFF;
            if (state is not (0 or 1)) return false; // AltGr / dead-key combinations: leave to packets
            vk = (ushort)(r & 0xFF); shift = state == 1;
            if (vk == 0) return false;
            // VkKeyScanEx is optimistic (it maps Latin letters onto Cyrillic layouts, for one). Trust only a round trip:
            // would pressing this key in this layout really produce this character?
            var keyState = new byte[256];
            if (shift) keyState[0x10] = 0x80;
            var sb = new System.Text.StringBuilder(8);
            int n = ToUnicodeEx(vk, MapVirtualKeyExW(vk, 0, hkl), keyState, sb, sb.Capacity, 4, hkl);
            return n == 1 && sb[0] == ch;
        }

        bool SwitchTo(IntPtr hkl)
        {
            ReleaseShift();
            // Keys already sent are still in the target's queue and are translated with whatever layout is active
            // when the app gets to them: let the queue drain before changing the layout under it.
            Thread.Sleep(90);
            if (!Safety.AdminBroker.TryWindow("layout", focusHwnd, hkl.ToInt64())) PostMessageW(focusHwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, hkl);
            for (int t = 0; t < 150; t++)
            {
                Thread.Sleep(10);
                if (GetKeyboardLayout(focusThread) == hkl) { Thread.Sleep(30); return true; }
            }
            Log.Debug($"layout switch to {hkl:x} not confirmed; thread {focusThread} reports {GetKeyboardLayout(focusThread):x}; installed: {string.Join(',', layouts.Select(l => l.ToString("x")))}");
            return false;
        }

        bool shiftHeld = false, capsFlipped = false, layoutLeft = false, bailToPaste = false;
        void ReleaseShift()
        {
            if (!shiftHeld) return;
            Thread.Sleep(14);
            SendRaw(KeyEvent(0x10, true));
            shiftHeld = false;
            Thread.Sleep(6);
        }

        int sent = 0; // characters fully sent so far (the rest never left, if the run is cut short)
        timeBeginPeriod(1);
        try
        {
            if (capsOn) { Send(KeyEvent(0x14, false), KeyEvent(0x14, true)); capsFlipped = true; Thread.Sleep(20); }
            bool lastWasPacket = false;
            for (int i = 0; i < text.Length; i++)
            {
                sent = i;
                if ((i & 15) == 0) ct.ThrowIfCancellationRequested();
                // Keystrokes follow the focus. If another window grabbed it mid-text (the user, a popup), stop at once
                // instead of pouring the rest of the text into the wrong place.
                if ((i & 3) == 0 && fg != IntPtr.Zero && GetForegroundWindow() != fg)
                {
                    ReleaseShift();
                    throw new ToolError($"Typing stopped after {i} of {text.Length} characters: another window took the focus mid-text ({Txt.Q(WindowText(GetForegroundWindow()), 50)}). The first {i} characters went to the intended window; nothing more was sent. Look at both windows before continuing.");
                }
                char ch = text[i];
                if (shiftHeld && (ch == '\n' || ch == '\t' || char.IsSurrogate(ch))) ReleaseShift();
                if (ch == '\n' || ch == '\t')
                {
                    ushort k = ch == '\n' ? (ushort)0x0D : (ushort)0x09;
                    Send(KeyEvent(k, false), KeyEvent(k, true));
                    Thread.Sleep(Math.Max(perCharDelayMs, 8));
                    lastWasPacket = false;
                    continue;
                }
                ushort vk = 0; bool shift = false; bool viaKey = false;
                if (!packetsOnly && !char.IsSurrogate(ch))
                {
                    if (Typeable(ch, current, out vk, out shift)) viaKey = true;
                    else if (canSwitch)
                    {
                        foreach (var hkl in layouts)
                        {
                            if (hkl == current || !Typeable(ch, hkl, out vk, out shift)) continue;
                            beforeLayoutSwitch?.Invoke(text[..i]);
                            if (SwitchTo(hkl)) { current = hkl; switches++; viaKey = true; }
                            else
                            {
                                // The window did not confirm the layout change. It may still apply it later, in the middle
                                // of the next keys — so stop pressing keys altogether and paste the rest, which no layout
                                // can garble.
                                canSwitch = false;
                                if (pasteRun != null) bailToPaste = true;
                            }
                            break;
                        }
                    }
                }
                if (bailToPaste)
                {
                    ReleaseShift();
                    Thread.Sleep(40);
                    pasteRun!(text[i..]);
                    packets += text.Length - i;
                    break;
                }
                if (viaKey)
                {
                    if (lastWasPacket) Thread.Sleep(25);
                    ushort scan = (ushort)MapVirtualKeyExW(vk, 0, current);
                    var down = new INPUT { type = INPUT_KEYBOARD }; down.u.ki.wVk = vk; down.u.ki.wScan = scan;
                    var up = down; up.u.ki.dwFlags = KEYEVENTF_KEYUP;
                    // Editors read the Shift state when they process the key, not when it was sent: Shift must be held
                    // with a margin on both sides, or capitals and symbols silently lose it.
                    if (shift != shiftHeld)
                    {
                        Thread.Sleep(shiftHeld ? 14 : 2);
                        Send(KeyEvent(0x10, shiftHeld));
                        shiftHeld = shift;
                        Thread.Sleep(14);
                    }
                    Send(down, up);
                    keys++;
                    lastWasPacket = false;
                    Thread.Sleep(perCharDelayMs);
                    continue;
                }
                ReleaseShift();
                if (pasteRun != null && !packetsOnly)
                {
                    // Collect the whole run of untypeable characters and paste it in one go: packets mixed into real
                    // keystrokes get mangled by editors that route them through the layout's code page (✓ → ?).
                    int end = i;
                    while (end < text.Length && text[end] != '\n' && text[end] != '\t'
                           && (char.IsSurrogate(text[end]) || !layouts.Any(h => Typeable(text[end], h, out _, out _)) || end == i)) end++;
                    Thread.Sleep(40);
                    pasteRun(text[i..end]);
                    packets += end - i;
                    i = end - 1;
                    lastWasPacket = false;
                    continue;
                }
                // Not on any installed layout: Unicode packet, paced generously so lazy editors keep up.
                if (!lastWasPacket && !packetsOnly) Thread.Sleep(25);
                if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    Send(Unicode(ch, false), Unicode(text[i + 1], false), Unicode(ch, true), Unicode(text[i + 1], true));
                    i++;
                }
                else Send(Unicode(ch, false), Unicode(ch, true));
                packets++;
                lastWasPacket = true;
                Thread.Sleep(packetsOnly ? Math.Max(perCharDelayMs, 2) : 22);
            }
            sent = text.Length;
        }
        finally
        {
            try
            {
                if (shiftHeld) { Thread.Sleep(14); SendRaw(KeyEvent(0x10, true)); }
                if (capsFlipped) { Thread.Sleep(15); SendRaw(KeyEvent(0x14, false), KeyEvent(0x14, true)); }
                if (current != original && original != IntPtr.Zero)
                {
                    // Restoring the layout while the app still has unprocessed keys would turn them into the other
                    // script. Correct text beats the person's layout: if the app has not caught up, leave it switched.
                    // Except when the person took over: they are about to type, so they get their layout back at once.
                    bool caughtUp = true;
                    if (HumanTookOver?.Invoke() != true)
                        try { caughtUp = beforeLayoutSwitch?.Invoke(text[..sent]) ?? true; } catch { /* best effort */ }
                    if (caughtUp) SwitchTo(original);
                    else layoutLeft = true;
                }
            }
            catch { }
            timeEndPeriod(1);
        }
        return new TypeStats(keys, packets, switches, layoutLeft);
    }

    private static INPUT Unicode(char ch, bool up)
    {
        var ki = new INPUT { type = INPUT_KEYBOARD };
        ki.u.ki.wScan = ch;
        ki.u.ki.dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0);
        return ki;
    }

    /// <summary>
    /// Release whatever is held down right now, whoever pressed it (another Argus process that died mid-drag, say):
    /// only keys and buttons that are actually down get an "up".
    /// </summary>
    public void ReleaseStuck()
    {
        static bool Down(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
        foreach (ushort vk in new ushort[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
            if (Down(vk)) { try { SendRaw(KeyEvent(vk, true)); } catch { } }
        foreach (var (vk, name) in new[] { (0x01, "left"), (0x02, "right"), (0x04, "middle") })
            if (Down(vk)) { try { var mi = new INPUT { type = INPUT_MOUSE }; mi.u.mi.dwFlags = ButtonFlags(name).up; SendRaw(mi); } catch { } }
    }

    /// <summary>Release anything still held. Called on abort, kill switch and shutdown so no modifier is ever left stuck.</summary>
    public void ReleaseAll()
    {
        ushort[] keys; string[] buttons;
        lock (_gate) { keys = [.. _heldKeys]; buttons = [.. _heldButtons]; _heldKeys.Clear(); _heldButtons.Clear(); _latchedKeys.Clear(); _latchedButtons.Clear(); _latchTimer?.Dispose(); _latchTimer = null; }
        foreach (var k in keys) { try { SendRaw(KeyEvent(k, true)); } catch { } }
        foreach (var b in buttons)
        {
            try { var mi = new INPUT { type = INPUT_MOUSE }; mi.u.mi.dwFlags = ButtonFlags(b).up; SendRaw(mi); } catch { }
        }
    }
}
