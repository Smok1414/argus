using System.Diagnostics;
using static Argus.Core.Native;

namespace Argus.Core;

public sealed record WinInfo(IntPtr Hwnd, string Ref, string Title, string Class, uint Pid, string Process, Rectangle Bounds,
    bool Minimized, bool Maximized, bool Foreground, bool Hung, bool Dialog, IntPtr Owner, bool Admin = false)
{
    public string Describe()
    {
        var state = new List<string>(4);
        if (Foreground) state.Add("active");
        if (Minimized) state.Add("minimized");
        if (Maximized) state.Add("maximized");
        if (Dialog) state.Add("dialog");
        if (Hung) state.Add("NOT RESPONDING");
        if (Admin) state.Add(Safety.AdminBroker.Active ? "admin" : "admin: input blocked");
        var s = $"{Ref} {Txt.Q(Title, 70)} {Process}";
        if (!Minimized) s += $" {Bounds.Width}x{Bounds.Height}@{Bounds.X},{Bounds.Y}";
        if (state.Count > 0) s += " [" + string.Join(" ", state) + "]";
        return s;
    }
}

/// <summary>Top-level window enumeration, stable short refs (w1, w2…), focus and geometry management.</summary>
public sealed class WinMgr
{
    private readonly Dictionary<IntPtr, int> _refs = [];
    private readonly Dictionary<uint, (string name, long tick)> _procCache = [];
    private int _next = 1;
    private readonly object _gate = new();

    public string RefOf(IntPtr hwnd)
    {
        lock (_gate)
        {
            if (!_refs.TryGetValue(hwnd, out int n)) _refs[hwnd] = n = _next++;
            return "w" + n;
        }
    }

    public IntPtr HwndOfRef(string r)
    {
        if (r.Length > 1 && (r[0] is 'w' or 'W') && int.TryParse(r.AsSpan(1), out int n))
            lock (_gate) foreach (var kv in _refs) if (kv.Value == n) return kv.Key;
        return IntPtr.Zero;
    }

    public string ProcessName(uint pid)
    {
        lock (_gate)
            if (_procCache.TryGetValue(pid, out var c) && Environment.TickCount64 - c.tick < 30_000) return c.name;
        string name;
        var path = ProcessPath(pid);
        if (path != null) name = Path.GetFileName(path);
        else
        {
            try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName + ".exe"; }
            catch { name = "pid" + pid; }
        }
        lock (_gate) _procCache[pid] = (name, Environment.TickCount64);
        return name;
    }

    public static Rectangle BoundsOf(IntPtr hwnd)
    {
        // DWM frame bounds exclude the invisible resize border that GetWindowRect includes.
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, 16) != 0 || r.Right <= r.Left)
            GetWindowRect(hwnd, out r);
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    private static bool IsCloaked(IntPtr hwnd) => DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0;

    private static bool IsUserWindow(IntPtr h)
    {
        if (!IsWindowVisible(h) || IsCloaked(h)) return false;
        long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        var owner = GetWindow(h, GW_OWNER);
        bool tool = (ex & WS_EX_TOOLWINDOW) != 0;
        bool app = (ex & WS_EX_APPWINDOW) != 0;
        if (tool && !app) return false;
        if (GetWindowTextLengthW(h) == 0 && owner == IntPtr.Zero) return false;
        GetWindowRect(h, out var rc);
        if (!IsIconic(h) && (rc.Right - rc.Left < 40 || rc.Bottom - rc.Top < 24)) return false;
        var cls = ClassName(h);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        return true;
    }

    public WinInfo Info(IntPtr h)
    {
        GetWindowThreadProcessId(h, out uint pid);
        var owner = GetWindow(h, GW_OWNER);
        var cls = ClassName(h);
        var fg = GetForegroundWindow();
        long style = GetWindowLongPtr(h, GWL_STYLE).ToInt64();
        bool dialog = cls == "#32770" || (owner != IntPtr.Zero && IsWindowVisible(owner));
        return new WinInfo(h, RefOf(h), WindowText(h), cls, pid, ProcessName(pid), BoundsOf(h), IsIconic(h), IsZoomed(h),
            h == fg, IsHungAppWindow(h), dialog, owner, Elevation.AboveUs(pid));
    }

    /// <summary>Visible top-level windows in Z-order (front first).</summary>
    public List<WinInfo> List()
    {
        var hwnds = new List<IntPtr>();
        EnumWindows((h, _) => { if (IsUserWindow(h)) hwnds.Add(h); return true; }, IntPtr.Zero);
        var list = hwnds.Select(Info).ToList();
        lock (_gate)
        {
            // Forget refs of destroyed windows so the table cannot grow without bound.
            if (_refs.Count > 512)
                foreach (var dead in _refs.Keys.Where(k => !IsWindow(k)).ToList()) _refs.Remove(dead);
        }
        return list;
    }

    public WinInfo? Foreground()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return null;
        return Info(h);
    }

    /// <summary>True when input cannot reach the desktop at all (UAC secure desktop, lock screen).</summary>
    public static bool SecureDesktopActive()
    {
        var d = OpenInputDesktop(0, false, 0x0001 /*DESKTOP_READOBJECTS*/);
        if (d == IntPtr.Zero) return true;
        CloseDesktop(d);
        return false;
    }

    /// <summary>
    /// Resolve a window selector: ref ("w3"), "active"/null, "taskbar", "desktop", or a title / process fragment.
    /// Ambiguity is an error — a wrong window is worse than a retry.
    /// </summary>
    public WinInfo Resolve(string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector) || selector is "active" or "foreground" or "current")
            return Foreground() ?? throw new ToolError(SecureDesktopActive()
                ? "No accessible foreground window: the secure desktop (UAC prompt or lock screen) is active. A human must handle it."
                : "There is no foreground window right now. Use window(action=list) and focus one.");
        selector = selector.Trim();
        var byRef = HwndOfRef(selector);
        if (byRef != IntPtr.Zero)
        {
            if (!IsWindow(byRef)) throw new ToolError($"Window {selector} no longer exists (it was closed). Use window(action=list) to see current windows.");
            return Info(byRef);
        }
        if (selector.Equals("taskbar", StringComparison.OrdinalIgnoreCase)) return Info(FindByClass("Shell_TrayWnd"));
        if (selector.Equals("desktop", StringComparison.OrdinalIgnoreCase)) return Info(FindByClass("Progman"));

        var all = List();
        List<WinInfo> Tier(Func<WinInfo, bool> f) => all.Where(f).ToList();
        string noExt = selector.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? selector[..^4] : selector;
        foreach (var tier in new[]
        {
            Tier(w => w.Title.Equals(selector, StringComparison.OrdinalIgnoreCase)),
            Tier(w => Path.GetFileNameWithoutExtension(w.Process).Equals(noExt, StringComparison.OrdinalIgnoreCase)),
            Tier(w => w.Title.Contains(selector, StringComparison.OrdinalIgnoreCase)),
            Tier(w => w.Process.Contains(noExt, StringComparison.OrdinalIgnoreCase)),
            Tier(w => selector.Contains('*') && Txt.Wild(selector, w.Title)),
        })
        {
            if (tier.Count == 1) return tier[0];
            if (tier.Count > 1)
            {
                // Same-process dialogs: prefer the front-most one (Z-order), that is what a human would mean.
                if (tier.Select(t => t.Pid).Distinct().Count() == 1) return tier[0];
                throw new ToolError($"Window selector \"{selector}\" is ambiguous ({tier.Count} matches). Use a ref:\n" + string.Join("\n", tier.Select(t => "  " + t.Describe())));
            }
        }
        throw new ToolError($"No window matches \"{selector}\". Open windows:\n" + string.Join("\n", all.Take(15).Select(t => "  " + t.Describe())));
    }

    private static IntPtr FindByClass(string cls)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) => { if (ClassName(h) == cls) { found = h; return false; } return true; }, IntPtr.Zero);
        if (found == IntPtr.Zero) throw new ToolError($"Shell window '{cls}' not found.");
        return found;
    }

    /// <summary>Bring a window to the foreground, defeating the foreground lock. Verifies the result.</summary>
    public bool Focus(IntPtr hwnd, InputDriver input)
    {
        if (!IsWindow(hwnd)) throw new ToolError("That window no longer exists.");
        if (Safety.AdminBroker.TryWindow("focus", hwnd)) return true;
        if (IsIconic(hwnd)) { ShowWindow(hwnd, SW_RESTORE); Thread.Sleep(120); }
        if (FocusWithoutInput(hwnd)) return true;

        // Last resort: a synthetic Alt tap makes this process the last input owner, which always unlocks SetForegroundWindow.
        input.Chord([0x12]);
        SetForegroundWindow(hwnd);
        if (WaitForeground(hwnd, 300)) return true;

        // Minimise/restore forces activation on stubborn shells.
        ShowWindow(hwnd, SW_MINIMIZE); Thread.Sleep(60); ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
        return WaitForeground(hwnd, 400);
    }

    /// <summary>Bring a window to the foreground without sending any input; false when Windows refuses.</summary>
    public static bool FocusWithoutInput(IntPtr hwnd)
    {
        if (IsForegroundOrOwned(hwnd)) return true;
        SetForegroundWindow(hwnd);
        if (WaitForeground(hwnd, 150)) return true;

        // Foreground lock: attach to the current foreground thread's input queue, which lifts the restriction.
        var fg = GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
        uint me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally { if (attached) AttachThreadInput(me, fgThread, false); }
        return WaitForeground(hwnd, 200);
    }

    private static bool IsForegroundOrOwned(IntPtr hwnd)
    {
        var fg = GetForegroundWindow();
        if (fg == hwnd) return true;
        // A modal child dialog of the requested window owning the foreground counts as focused.
        return fg != IntPtr.Zero && GetAncestor(fg, GA_ROOTOWNER) == hwnd && GetWindow(fg, GW_OWNER) != IntPtr.Zero;
    }

    private static bool WaitForeground(IntPtr hwnd, int ms)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            if (IsForegroundOrOwned(hwnd)) return true;
            Thread.Sleep(15);
        } while (sw.ElapsedMilliseconds < ms);
        return false;
    }

    public static IntPtr RootOf(IntPtr hwnd) => GetAncestor(hwnd, GA_ROOT);

    public static IntPtr TopLevelAt(int x, int y)
    {
        var h = WindowFromPoint(new POINT { X = x, Y = y });
        return h == IntPtr.Zero ? IntPtr.Zero : GetAncestor(h, GA_ROOT);
    }

    public static List<(string device, Rectangle bounds, Rectangle work, bool primary)> Monitors()
    {
        var list = new List<(string, Rectangle, Rectangle, bool)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hMon, ref mi))
                list.Add((mi.szDevice, Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
                    Rectangle.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom), (mi.dwFlags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        return list.OrderByDescending(m => m.Item4).ThenBy(m => m.Item2.X).ToList();
    }

    public static Rectangle VirtualScreen() => new(GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
        GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN));
}
