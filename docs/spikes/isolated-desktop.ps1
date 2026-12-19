# Spike: can Argus work on a second desktop (CreateDesktop) without admin rights?
# Creates a hidden desktop on WinSta0, starts a Win32 window there (Character Map and a WinForms text box), and
# measures what works from a thread attached to that desktop and from a thread on the person's desktop:
# window enumeration, UI Automation, value setting through UI Automation, and PrintWindow capture.
# It never calls SendInput: synthetic input goes to the input desktop, which is the person's screen.
# Nothing is shown on the person's desktop. Set ARGUS_SPIKE_SAVE to a folder to keep the captures. Run: powershell -NoProfile -ExecutionPolicy Bypass -File isolated-desktop.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -ReferencedAssemblies UIAutomationClient, UIAutomationTypes, System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

public static class DesktopSpike
{
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devmode, uint flags, uint access, IntPtr sa);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseDesktop(IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr h);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr d, EnumProc f, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int pid, tid; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    const uint GENERIC_ALL = 0x10000000, CREATE_NO_WINDOW = 0x08000000;

    static List<string> log = new List<string>();
    static void Say(string s) { lock (log) log.Add(s); }

    static IntPtr Start(string desktop, string cmdline, out int pid)
    {
        var si = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)), lpDesktop = "WinSta0\\" + desktop };
        PROCESS_INFORMATION pi;
        if (!CreateProcess(null, new StringBuilder(cmdline), IntPtr.Zero, IntPtr.Zero, false, CREATE_NO_WINDOW, IntPtr.Zero, null, ref si, out pi))
            throw new Exception("CreateProcess failed: " + Marshal.GetLastWin32Error());
        CloseHandle(pi.hThread);
        pid = pi.pid;
        return pi.hProcess;
    }

    static List<IntPtr> Windows(IntPtr desk, int pid)
    {
        var found = new List<IntPtr>();
        // Only titled top-level windows: apps also own small untitled helper windows.
        EnumDesktopWindows(desk, (h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h) && Title(h).Length > 0) found.Add(h); return true; }, IntPtr.Zero);
        return found;
    }

    static string Title(IntPtr h) { var sb = new StringBuilder(256); GetWindowText(h, sb, 256); return sb.ToString(); }

    static string Capture(IntPtr h)
    {
        RECT r; GetWindowRect(h, out r);
        int w = Math.Max(1, r.R - r.L), ht = Math.Max(1, r.B - r.T);
        using (var bmp = new Bitmap(w, ht, PixelFormat.Format32bppArgb))
        {
            bool ok;
            using (var g = Graphics.FromImage(bmp)) { var dc = g.GetHdc(); ok = PrintWindow(h, dc, 2 /*PW_RENDERFULLCONTENT*/); g.ReleaseHdc(dc); }
            string dir = Environment.GetEnvironmentVariable("ARGUS_SPIKE_SAVE");
            if (!string.IsNullOrEmpty(dir)) bmp.Save(System.IO.Path.Combine(dir, "capture-" + h.ToInt64() + "-" + Thread.CurrentThread.ManagedThreadId + ".png"), ImageFormat.Png);
            var colours = new HashSet<int>();
            for (int y = 0; y < ht; y += 3) for (int x = 0; x < w; x += 3) colours.Add(bmp.GetPixel(x, y).ToArgb());
            return string.Format("PrintWindow={0}, {1}x{2}, {3} distinct colours in a 1/9 sample", ok, w, ht, colours.Count);
        }
    }

    static string Uia(IntPtr h, string setValue)
    {
        try
        {
            var root = AutomationElement.FromHandle(h);
            int n = root.FindAll(TreeScope.Descendants, Condition.TrueCondition).Count;
            string s = string.Format("UIA root \"{0}\", {1} descendants", root.Current.Name, n);
            if (setValue != null)
            {
                var edit = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                if (edit == null) return s + "; no edit control";
                var vp = (ValuePattern)edit.GetCurrentPattern(ValuePattern.Pattern);
                vp.SetValue(setValue);
                s += "; ValuePattern.SetValue -> \"" + vp.Current.Value + "\"";
            }
            return s;
        }
        catch (Exception e) { return "UIA failed: " + e.GetType().Name + ": " + e.Message; }
    }

    static void OnThread(IntPtr desk, Action work)
    {
        var t = new Thread(() =>
        {
            if (desk != IntPtr.Zero && !SetThreadDesktop(desk)) { Say("  SetThreadDesktop failed: " + Marshal.GetLastWin32Error()); return; }
            try { work(); } catch (Exception e) { Say("  " + e.GetType().Name + ": " + e.Message); }
        });
        t.SetApartmentState(ApartmentState.MTA);
        t.Start(); t.Join();
    }

    public static string Run(string formScript)
    {
        string name = "ArgusSpike" + Environment.TickCount;
        IntPtr desk = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, GENERIC_ALL, IntPtr.Zero);
        Say(desk == IntPtr.Zero ? "CreateDesktop failed: error " + Marshal.GetLastWin32Error() : "CreateDesktop " + name + ": ok (no admin rights)");
        if (desk == IntPtr.Zero) return string.Join("\n", log);
        IntPtr input = OpenInputDesktop(0, false, 0x0001);
        Say("the person's screen is still the input desktop: " + (input != IntPtr.Zero));
        if (input != IntPtr.Zero) CloseDesktop(input);

        var procs = new List<IntPtr>();
        try
        {
            foreach (var app in new[] {
                new { label = "Character Map (classic Win32)", cmd = "charmap.exe", form = false },
                new { label = "WinForms text box", cmd = "powershell.exe -NoProfile -WindowStyle Hidden -EncodedCommand " + formScript, form = true } })
            {
                int pid; procs.Add(Start(name, app.cmd, out pid));
                List<IntPtr> wins = new List<IntPtr>();
                for (int i = 0; i < 80 && wins.Count == 0; i++) { Thread.Sleep(150); wins = Windows(desk, pid); }
                Say(app.label + ": " + (wins.Count == 0 ? "no visible window on the hidden desktop within 12 s" : "window \"" + Title(wins[0]) + "\" on the hidden desktop"));
                if (wins.Count == 0) continue;
                Thread.Sleep(800); // let it finish painting
                IntPtr h = wins[0];
                OnThread(IntPtr.Zero, () => Say("  from the person's desktop: " + Uia(h, app.form ? "set from the person's desktop" : null)));
                OnThread(IntPtr.Zero, () => Say("  from the person's desktop: " + Capture(h)));
                OnThread(desk, () => Say("  from a thread on the hidden desktop: " + Uia(h, app.form ? "set from the hidden desktop" : null)));
                OnThread(desk, () => Say("  from a thread on the hidden desktop: " + Capture(h)));
            }
        }
        finally
        {
            foreach (var p in procs) { TerminateProcess(p, 0); CloseHandle(p); }
            Thread.Sleep(300);
            Say("CloseDesktop: " + CloseDesktop(desk));
        }
        return string.Join("\n", log);
    }
}
'@
$form = "Add-Type -AssemblyName System.Windows.Forms; `$f = New-Object System.Windows.Forms.Form; `$f.Text = 'Argus spike form'; `$t = New-Object System.Windows.Forms.TextBox; `$t.Width = 300; `$f.Controls.Add(`$t); [void]`$f.ShowDialog()"
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($form))
"Windows $([Environment]::OSVersion.Version), elevated: $(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))"
[DesktopSpike]::Run($encoded)
