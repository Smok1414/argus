using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using Argus.Core;
using Argus.Mcp;
using Microsoft.Win32;

namespace Argus.Safety;

/// <summary>
/// The notification-area icon of one running Argus session: who is connected, whether it is working, and a menu
/// to stop it. Several Argus processes (one per MCP client) each own one, in their agent's colour, so the person can
/// see every agent that is connected.
///
///  • The icon is drawn at runtime: a ring in the agent's colour, a filled centre while a tool call runs, and a red
///    ring with a stop square while the agent is halted. Its size follows the Windows small-icon size (DPI).
///  • Left or right click opens the same dark menu (rendered like the on-screen overlay): who this is, Stop, the last
///    actions, the report, the journal, the log, diagnostics. Resuming is deliberately absent — only the physical
///    hotkey or a physical click on the overlay's Resume button may resume, so the menu can only stop.
///  • When the agent is halted a balloon says how to resume (at most once every 10 s).
///
/// Threading: construct it on the guard's UI thread (an STA thread running a message loop) — <see cref="Create"/> does
/// not do that for you. Every other public member may be called from any thread; they marshal to the UI thread.
/// </summary>
internal sealed class Tray : IDisposable
{
    private enum Mode { Idle, Working, Halted }
    private enum Look { Normal, Header, Alert }

    private static readonly Color Accent = Color.FromArgb(45, 212, 191);
    private static readonly Color Red = Color.FromArgb(239, 68, 68);
    private static readonly Color RedText = Color.FromArgb(248, 113, 113);
    private static readonly Color Panel = Color.FromArgb(17, 19, 25);
    private static readonly Color Edge = Color.FromArgb(44, 49, 60);
    private static readonly Color TextMain = Color.FromArgb(241, 245, 249);
    private static readonly Color TextDim = Color.FromArgb(148, 163, 184);

    private static readonly int[] IconSizes = [16, 20, 24, 32];
    private const int TooltipMax = 63;           // NotifyIcon text limit we keep to (Windows allows 127, older shells 63)
    private const int RecentMax = 8;
    private const long BalloonGapMs = 10_000;
    private static readonly MethodInfo? ShowContextMenuMethod = FindShowContextMenu();

    private readonly Config _cfg;
    private readonly Guard _guard;
    private readonly Identity _identity;
    private readonly Func<string> _clientName;
    private readonly Func<string[]> _recentActions;
    private readonly Strings _t = Strings.ForUser();
    private readonly Control _sync;               // hidden control: its handle belongs to the UI thread, so BeginInvoke works from anywhere
    private readonly NotifyIcon _notify;
    private readonly ContextMenuStrip _menu;
    private readonly DarkRenderer _renderer;
    private readonly Font _font, _fontBold;
    private readonly Action _onHalt, _onResumed, _onIdentity;
    private readonly EventHandler _onDisplay, _onProcessExit;

    private int _busy;                            // tool calls in flight (calls may nest or overlap)
    private int _disposed;
    private Icon? _icon;
    private IntPtr _hIcon;
    private string _iconSig = "", _tip = "";
    private long _lastBalloonTick = -BalloonGapMs;

    /// <summary>
    /// Create the icon on the calling thread, which must be the guard's UI thread. Returns null when the tray is
    /// switched off in the config (overlay.tray = false) or when Windows refuses the icon; the agent works without it.
    /// </summary>
    /// <param name="clientName">The MCP client's name (e.g. "claude-code"); may change after the handshake.</param>
    /// <param name="recentActions">Short descriptions of the latest tool calls, oldest first; the menu shows the newest <c>8</c>, newest on top.</param>
    public static Tray? Create(Config cfg, Guard guard, Identity identity, Func<string> clientName, Func<string[]> recentActions)
    {
        if (!cfg.Overlay.Tray) return null;
        try { return new Tray(cfg, guard, identity, clientName, recentActions); }
        catch (Exception ex)
        {
            Log.Warn("Notification-area icon unavailable: " + ex.Message);
            return null;
        }
    }

    /// <summary>Must run on the guard's UI thread. Prefer <see cref="Create"/>.</summary>
    public Tray(Config cfg, Guard guard, Identity identity, Func<string> clientName, Func<string[]> recentActions)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Tray must be created on the guard's UI thread (an STA thread with a message loop).");
        _cfg = cfg;
        _guard = guard;
        _identity = identity;
        _clientName = clientName;
        _recentActions = recentActions;

        _sync = new Control();
        _ = _sync.Handle; // create the HWND now, on this thread: later BeginInvoke calls from any thread land here

        _font = UiFont(FontStyle.Regular);
        _fontBold = UiFont(FontStyle.Bold);
        _renderer = new DarkRenderer(() => _identity.Color);
        _menu = new ContextMenuStrip
        {
            Renderer = _renderer, Font = _font, ShowImageMargin = false, ShowCheckMargin = false,
            BackColor = Panel, ForeColor = TextMain,
        };
        _menu.MinimumSize = new Size((int)(250 * _menu.DeviceDpi / 96f), 0);
        _menu.Opening += (_, _) => Try("build the menu", Rebuild);
        _menu.HandleCreated += (_, _) => RoundCorners(_menu.Handle);

        _notify = new NotifyIcon { ContextMenuStrip = _menu };
        _notify.MouseUp += OnNotifyMouseUp;
        Redraw();
        _notify.Visible = true;

        _onHalt = () => Post(() => { Redraw(); BalloonOnHalt(); });
        _onResumed = () => Post(Redraw);
        _onIdentity = () => Post(Redraw);
        _onDisplay = (_, _) => Post(Redraw);   // DPI / resolution change: the icon may need another size
        _onProcessExit = (_, _) => { try { _notify.Visible = false; } catch { } };  // never leave a ghost icon, even when nobody disposes us
        _guard.HaltRequested += _onHalt;
        _guard.Resumed += _onResumed;
        _identity.Changed += _onIdentity;
        try { SystemEvents.DisplaySettingsChanged += _onDisplay; } catch (Exception ex) { Log.Debug("tray: display events unavailable: " + ex.Message); }
        AppDomain.CurrentDomain.ProcessExit += _onProcessExit;
        Redraw(); // a halt or an identity change may have happened while we were wiring up
    }

    // ---- public, thread-safe ------------------------------------------------------------------

    /// <summary>
    /// A tool call started (<c>true</c>) or ended (<c>false</c>): the icon gets a filled centre while any call is running.
    /// Calls nest, so every <c>SetBusy(true)</c> must be paired with a <c>SetBusy(false)</c>.
    /// </summary>
    public void SetBusy(bool busy)
    {
        if (busy) Interlocked.Increment(ref _busy);
        else
        {
            int cur, next;
            do { cur = Volatile.Read(ref _busy); next = Math.Max(0, cur - 1); }
            while (Interlocked.CompareExchange(ref _busy, next, cur) != cur);
        }
        Post(Redraw);
    }

    /// <summary>
    /// Removes the icon at once (from any thread) so no ghost stays in the notification area, then releases the
    /// menu, the fonts and the icon handle on the UI thread.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _guard.HaltRequested -= _onHalt;
        _guard.Resumed -= _onResumed;
        _identity.Changed -= _onIdentity;
        try { SystemEvents.DisplaySettingsChanged -= _onDisplay; } catch { }
        AppDomain.CurrentDomain.ProcessExit -= _onProcessExit;
        try { _notify.Visible = false; } catch { } // Shell_NotifyIcon(NIM_DELETE) works from any thread

        try
        {
            if (_sync.IsHandleCreated && _sync.InvokeRequired)
            {
                _sync.BeginInvoke(new Action(Teardown)); // queued before Application.ExitThread, so it runs first
                return;
            }
        }
        catch (InvalidOperationException) { /* the loop is gone (or the window is disposed): release what we can here */ }
        Teardown();
    }

    private void Teardown()
    {
        Try("dispose the icon", () => _notify.Dispose());
        Try("dispose the menu", () => _menu.Dispose());
        Try("dispose the sync control", () => _sync.Dispose());
        Try("dispose the fonts", () => { _font.Dispose(); _fontBold.Dispose(); });
        Try("release the icon", () =>
        {
            _icon?.Dispose();
            _icon = null;
            if (_hIcon != IntPtr.Zero) { DestroyIcon(_hIcon); _hIcon = IntPtr.Zero; }
        });
    }

    // ---- marshalling ------------------------------------------------------------------------------

    private void Post(Action action)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (_sync.IsDisposed) return;
            if (_sync.InvokeRequired) _sync.BeginInvoke(new Action(() => Try("update", action)));
            else Try("update", action);
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { } // no window handle any more: the UI thread has ended
    }

    /// <summary>An exception escaping a WinForms callback would take the guard thread down: contain everything.</summary>
    private static void Try(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Warn($"Tray: could not {what}: {ex.Message}"); }
    }

    // ---- icon and tooltip (UI thread) ---------------------------------------------------------------

    private void Redraw()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Mode mode = _guard.Halted ? Mode.Halted : Volatile.Read(ref _busy) > 0 ? Mode.Working : Mode.Idle;
        SetIcon(mode);
        string tip = Tooltip(mode);
        if (tip != _tip) { _tip = tip; _notify.Text = tip; }
    }

    private void SetIcon(Mode mode)
    {
        int size = IconSize();
        Color color = mode == Mode.Halted ? Red : _identity.Color;
        string sig = $"{size}|{color.ToArgb()}|{mode}";
        if (sig == _iconSig) return;
        _iconSig = sig;

        IntPtr handle = CreateIcon(size, color, mode);
        var icon = Icon.FromHandle(handle); // a wrapper: it does not own the handle, we destroy it ourselves
        _notify.Icon = icon;                // the shell copies the image, so the previous handle can go now
        var oldIcon = _icon;
        IntPtr oldHandle = _hIcon;
        _icon = icon;
        _hIcon = handle;
        oldIcon?.Dispose();
        if (oldHandle != IntPtr.Zero) DestroyIcon(oldHandle);
    }

    /// <summary>The small-icon size of this display (16 / 20 / 24 / 32 for 100 / 125 / 150 / 200 % scaling).</summary>
    private static int IconSize()
    {
        int want = SystemInformation.SmallIconSize.Width;
        int best = IconSizes[0];
        foreach (int s in IconSizes)
            if (Math.Abs(s - want) <= Math.Abs(best - want)) best = s;
        return best;
    }

    /// <summary>Ring on transparent; a filled centre while working; a stop square when halted. Returns an HICON the caller must destroy.</summary>
    private static IntPtr CreateIcon(int size, Color color, Mode mode)
    {
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float stroke = Math.Max(2f, size * 0.15f);
            float c = size / 2f;
            float r = c - stroke / 2f - 0.8f;                 // leaves room for the dark edge
            var ring = new RectangleF(c - r, c - r, 2 * r, 2 * r);
            // A faint dark edge keeps light colours (yellow, grey) readable on a light taskbar.
            using (var edge = new Pen(Color.FromArgb(90, 0, 0, 0), stroke + 1.4f)) g.DrawEllipse(edge, ring);
            using (var pen = new Pen(color, stroke)) g.DrawEllipse(pen, ring);

            float inner = r - stroke / 2f;
            using var fill = new SolidBrush(color);
            if (mode == Mode.Working)
            {
                float d = inner * 0.62f;
                g.FillEllipse(fill, c - d, c - d, 2 * d, 2 * d);
            }
            else if (mode == Mode.Halted)
            {
                float h = inner * 0.55f;
                g.FillRectangle(fill, c - h, c - h, 2 * h, 2 * h);
            }
        }
        return bmp.GetHicon();
    }

    private string Tooltip(Mode mode)
    {
        string status = mode switch { Mode.Halted => _t.Stopped, Mode.Working => _t.Working, _ => _t.Idle };
        string tail = " — " + status;
        return Cut(Head(), TooltipMax - tail.Length) + tail;
    }

    /// <summary>"Atlas · Claude Code"; just the name when the agent is called like its client.</summary>
    private string Head()
    {
        string name = _identity.Name;
        string client = Identity.Pretty(Read(_clientName));
        return client.Length == 0 || client.Equals(name, StringComparison.OrdinalIgnoreCase) ? name : $"{name} · {client}";
    }

    private static string Read(Func<string> f)
    {
        try { return f() ?? ""; } catch { return ""; }
    }

    // ---- balloon ----------------------------------------------------------------------------------------

    private void BalloonOnHalt()
    {
        long now = Environment.TickCount64;
        if (!_guard.Halted || now - _lastBalloonTick < BalloonGapMs) return;
        _lastBalloonTick = now;
        ShowBalloon(ResumeByKey ? string.Format(_t.BalloonKey, Hotkey) : _t.BalloonButton, ToolTipIcon.Warning);
    }

    private void ShowBalloon(string text, ToolTipIcon icon)
    {
        try { _notify.ShowBalloonTip(6000, Cut("Argus · " + _identity.Name, 63), text, icon); }
        catch (Exception ex) { Log.Debug("tray balloon: " + ex.Message); }
    }

    private string Hotkey => PrettyCombo(_cfg.Guard.KillSwitch);
    private bool ResumeByKey => _guard.HotkeyActive && Hotkey.Length > 0;

    // ---- menu (UI thread) ---------------------------------------------------------------------------------

    private void OnNotifyMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) Try("open the menu", ShowMenu);
    }

    /// <summary>The right button gets the menu from NotifyIcon itself; the left button asks for the same thing.</summary>
    private void ShowMenu()
    {
        if (ShowContextMenuMethod != null)
        {
            // NotifyIcon's own routine: foreground fix, placement beside the taskbar, dismissal on an outside click.
            try { ShowContextMenuMethod.Invoke(_notify, null); return; }
            catch (Exception ex) { Log.Debug("tray: NotifyIcon.ShowContextMenu failed: " + ex.Message); }
        }
        Native.SetForegroundWindow(_sync.Handle); // without it an outside click would not close the menu
        _menu.Show(Cursor.Position);
    }

    private void Rebuild()
    {
        var old = _menu.Items.Cast<ToolStripItem>().ToArray();
        _menu.Items.Clear();
        foreach (var it in old) it.Dispose();

        _menu.Items.Add(Item(Head(), null, Look.Header));
        _menu.Items.Add(new ToolStripSeparator());
        if (_guard.Halted)
            _menu.Items.Add(Item(ResumeByKey ? string.Format(_t.StoppedKey, Hotkey) : _t.StoppedButton, null, Look.Alert));
        else
            _menu.Items.Add(Item(_t.StopAgent, () => _guard.RequestStop("the tray menu")));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(RecentItem());
        _menu.Items.Add(Item(_t.Report, OpenReport));
        _menu.Items.Add(Item(_t.Journal, OpenJournal));
        _menu.Items.Add(Item(_t.OpenLog, OpenLog));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item(_t.Diagnostics, RunDiagnostics));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Item(string.Format(_t.About, McpServer.Version), null));
    }

    private ToolStripMenuItem Item(string text, Action? onClick, Look look = Look.Normal, bool? enabled = null)
    {
        float k = _menu.DeviceDpi / 96f;
        var item = new ToolStripMenuItem(text.Replace("&", "&&"))
        {
            Enabled = enabled ?? onClick != null,
            Tag = look,
            Font = look == Look.Header ? _fontBold : _font,
            // The header leaves room on the left for the agent's colour dot.
            Padding = new Padding((int)((look == Look.Header ? 18 : 4) * k), (int)(5 * k), (int)(10 * k), (int)(5 * k)),
        };
        if (onClick != null) item.Click += (_, _) => onClick();
        return item;
    }

    private ToolStripMenuItem RecentItem()
    {
        string[] actions;
        try { actions = _recentActions() ?? []; } catch { actions = []; }
        var lines = new List<string>();
        for (int i = actions.Length - 1; i >= 0 && lines.Count < RecentMax; i--)
        {
            string line = Clean(actions[i]);
            if (line.Length > 0) lines.Add(line);
        }

        var parent = Item(_t.Recent, null, Look.Normal, enabled: true);
        if (parent.DropDown is ToolStripDropDownMenu dd)
        {
            dd.Renderer = _renderer;
            dd.Font = _font;
            dd.ShowImageMargin = false;
            dd.ShowCheckMargin = false;
            dd.BackColor = Panel;
            dd.ForeColor = TextMain;
            dd.HandleCreated += (_, _) => RoundCorners(dd.Handle);
        }
        if (lines.Count == 0) parent.DropDownItems.Add(Item(_t.Nothing, null));
        foreach (var line in lines) parent.DropDownItems.Add(Item(line, null));
        return parent;
    }

    // ---- menu actions -----------------------------------------------------------------------------------------

    private static string LocalApp() => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>The config file this session runs with, so the helper processes see the same journal and policy.</summary>
    private string? ConfigPath => File.Exists(_cfg.SourcePath) ? _cfg.SourcePath : null;

    private void OpenReport()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                // This process speaks MCP on its own stdout: the child must never inherit it, or the report's
                // "path printed" line would land in the protocol stream. Redirect and discard all three.
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            if (ConfigPath is { } cfgPath) { psi.ArgumentList.Add("--config"); psi.ArgumentList.Add(cfgPath); }
            psi.ArgumentList.Add("report");
            var p = Process.Start(psi);
            if (p == null) return;
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            p.StandardInput.Close();
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) =>
            {
                int code = -1;
                try { code = p.ExitCode; } catch { }
                try { p.Dispose(); } catch { }
                if (code == 1) Post(() => ShowBalloon(_t.NoReport, ToolTipIcon.Info)); // report exits 1 when the journal has no calls
            };
        }
        catch (Exception ex) { Log.Warn("Tray: could not open the report: " + ex.Message); }
    }

    private void OpenJournal()
    {
        try
        {
            string dir = Path.GetFullPath(_cfg.Audit.Dir ?? Path.Combine(LocalApp(), "Argus", "audit"));
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { Log.Warn("Tray: could not open the journal folder: " + ex.Message); }
    }

    private void OpenLog()
    {
        try
        {
            string path = Path.GetFullPath(Path.Combine(_cfg.LogDir ?? Path.Combine(LocalApp(), "Argus", "logs"), "argus.log"));
            if (!File.Exists(path))
            {
                string? dir = Path.GetDirectoryName(path);
                if (dir != null && Directory.Exists(dir)) Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })?.Dispose();
                return;
            }
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
            catch (Exception)
            {
                // No application is associated with .log files.
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
            }
        }
        catch (Exception ex) { Log.Warn("Tray: could not open the log: " + ex.Message); }
    }

    private void RunDiagnostics()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            string cfgPart = ConfigPath is { } cfgPath ? $" --config \"{cfgPath}\"" : "";
            // A shell launch gets its own console window that stays open (/k). The doubled outer quotes are cmd's rule
            // for a quoted program path: it strips the first and the last quote and keeps the rest.
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"\"{exe}\"{cfgPart} doctor\"") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { Log.Warn("Tray: could not start the diagnostics: " + ex.Message); }
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------

    private static MethodInfo? FindShowContextMenu()
    {
        try
        {
            var m = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
            return m != null && m.GetParameters().Length == 0 ? m : null;
        }
        catch (AmbiguousMatchException) { return null; }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("kernel32.dll")] private static extern ushort GetUserDefaultUILanguage();

    /// <summary>Windows 11: the small rounded corners its own menus have. Elsewhere the call just fails.</summary>
    private static void RoundCorners(IntPtr hwnd)
    {
        try { int roundSmall = 3; DwmSetWindowAttribute(hwnd, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, ref roundSmall, sizeof(int)); }
        catch { /* older Windows */ }
    }

    /// <summary>The Windows 11 UI face (Segoe UI Variable Text) when present, else Segoe UI.</summary>
    private static Font UiFont(FontStyle style)
    {
        foreach (var name in new[] { "Segoe UI Variable Text", "Segoe UI" })
        {
            try
            {
                using var family = new FontFamily(name);
                if (family.IsStyleAvailable(style)) return new Font(family, 9.5f, style, GraphicsUnit.Point);
            }
            catch (ArgumentException) { /* not installed */ }
        }
        return new Font(SystemFonts.MenuFont ?? Control.DefaultFont, style);
    }

    private static string Cut(string s, int max)
    {
        if (s.Length <= max) return s;
        int n = Math.Max(0, max - 1);
        if (n > 0 && char.IsHighSurrogate(s[n - 1])) n--;
        return s[..n] + "…";
    }

    private static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        return Cut(new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim(), 70);
    }

    private static string PrettyCombo(string combo) =>
        string.Join("+", combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(PrettyKey));

    private static string PrettyKey(string k) => k.ToLowerInvariant() switch
    {
        "ctrl" or "control" => "Ctrl", "shift" => "Shift", "alt" => "Alt", "win" or "super" or "cmd" or "meta" => "Win",
        "esc" or "escape" => "Esc", "enter" or "return" => "Enter", "tab" => "Tab", "space" => "Space",
        var o when o.Length == 1 => o.ToUpperInvariant(),
        var o when o.Length <= 3 && o[0] == 'f' => o.ToUpperInvariant(),
        var o => char.ToUpperInvariant(o[0]) + o[1..],
    };

    // ---- text ---------------------------------------------------------------------------------------------------------------

    private sealed class Strings
    {
        public string StopAgent = "", StoppedKey = "", StoppedButton = "", BalloonKey = "", BalloonButton = "",
            Recent = "", Nothing = "", Report = "", Journal = "", OpenLog = "", Diagnostics = "", About = "", NoReport = "",
            Working = "", Idle = "", Stopped = "";

        public static Strings ForUser() => Environment.GetEnvironmentVariable("ARGUS_LANG")?.ToLowerInvariant() switch
        {
            "ru" => Ru(), "uk" => Uk(), "en" => En(),
            _ => (GetUserDefaultUILanguage() & 0x3FF) switch { 0x19 => Ru(), 0x22 => Uk(), _ => En() },
        };

        private static Strings En() => new()
        {
            StopAgent = "Stop the agent", StoppedKey = "Stopped — resume with {0}", StoppedButton = "Stopped — press Resume on the screen",
            BalloonKey = "Agent stopped. Resume with {0}.", BalloonButton = "Agent stopped. Press Resume on the screen.",
            Recent = "Recent actions", Nothing = "Nothing yet", Report = "Open today's report", Journal = "Open the journal folder",
            OpenLog = "Open the log", Diagnostics = "Run diagnostics", About = "About Argus {0}", NoReport = "Nothing to report yet.",
            Working = "working", Idle = "idle", Stopped = "STOPPED",
        };

        private static Strings Ru() => new()
        {
            StopAgent = "Остановить агента", StoppedKey = "Остановлен — продолжить: {0}", StoppedButton = "Остановлен — нажмите «Продолжить» на экране",
            BalloonKey = "Агент остановлен. Продолжить: {0}.", BalloonButton = "Агент остановлен. Нажмите «Продолжить» на экране.",
            Recent = "Последние действия", Nothing = "Пока ничего", Report = "Открыть отчёт за сегодня", Journal = "Открыть папку журнала",
            OpenLog = "Открыть лог", Diagnostics = "Запустить диагностику", About = "Об Argus {0}", NoReport = "Пока нечего показывать в отчёте.",
            Working = "работает", Idle = "ждёт", Stopped = "ОСТАНОВЛЕН",
        };

        private static Strings Uk() => new()
        {
            StopAgent = "Зупинити агента", StoppedKey = "Зупинено — продовжити: {0}", StoppedButton = "Зупинено — натисніть «Продовжити» на екрані",
            BalloonKey = "Агента зупинено. Продовжити: {0}.", BalloonButton = "Агента зупинено. Натисніть «Продовжити» на екрані.",
            Recent = "Останні дії", Nothing = "Поки нічого", Report = "Відкрити звіт за сьогодні", Journal = "Відкрити теку журналу",
            OpenLog = "Відкрити лог", Diagnostics = "Запустити діагностику", About = "Про Argus {0}", NoReport = "Поки нічого показувати у звіті.",
            Working = "працює", Idle = "чекає", Stopped = "ЗУПИНЕНО",
        };
    }

    // ---- dark menu ----------------------------------------------------------------------------------------------------------------

    private sealed class DarkColors : ProfessionalColorTable
    {
        public DarkColors() { UseSystemColors = false; }
        private static readonly Color Hover = Color.FromArgb(24, 62, 66);
        public override Color ToolStripDropDownBackground => Panel;
        public override Color ImageMarginGradientBegin => Panel;
        public override Color ImageMarginGradientMiddle => Panel;
        public override Color ImageMarginGradientEnd => Panel;
        public override Color ImageMarginRevealedGradientBegin => Panel;
        public override Color ImageMarginRevealedGradientMiddle => Panel;
        public override Color ImageMarginRevealedGradientEnd => Panel;
        public override Color MenuBorder => Edge;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientMiddle => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        public override Color SeparatorDark => Edge;
        public override Color SeparatorLight => Edge;
    }

    /// <summary>Near-black panel (#111319), light text, a teal highlight: the look of the on-screen island.</summary>
    private sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        private readonly Func<Color> _agent;

        public DarkRenderer(Func<Color> agent) : base(new DarkColors())
        {
            _agent = agent;
            RoundedEdges = false;
        }

        private static float Scale(ToolStripItem item) => (item.Owner?.DeviceDpi ?? 96) / 96f;

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var b = new SolidBrush(Panel);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is not ToolStripDropDown) return;
            using var p = new Pen(Edge);
            e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { /* no icon column */ }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var item = e.Item;
            if (!item.Enabled || !(item.Selected || item.Pressed)) return; // the panel is already painted
            float k = Scale(item);
            var r = new Rectangle(Point.Empty, item.Size);
            r.Inflate(-(int)(4 * k), -(int)(1 * k));
            var g = e.Graphics;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = RoundRect(r, (int)(5 * k)))
            using (var b = new SolidBrush(Color.FromArgb(item.Pressed ? 74 : 54, Accent)))
                g.FillPath(b, path);
            g.SmoothingMode = old;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var item = e.Item;
            var look = item.Tag is Look l ? l : Look.Normal;
            Color color = look switch
            {
                Look.Header => TextMain,
                Look.Alert => RedText,
                _ => !item.Enabled ? TextDim : item.Selected || item.Pressed ? Color.White : TextMain,
            };
            if (look == Look.Header)
            {
                // The agent's own colour, so the person sees which agent this icon belongs to.
                float k = Scale(item);
                int d = (int)(8 * k);
                var dot = new Rectangle(e.TextRectangle.X - (int)(14 * k), e.TextRectangle.Y + (e.TextRectangle.Height - d) / 2, d, d);
                var g = e.Graphics;
                var old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(_agent())) g.FillEllipse(b, dot);
                g.SmoothingMode = old;
            }
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, color, e.TextFormat);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            if (e.Vertical) return;
            float k = Scale(e.Item);
            int y = e.Item.Height / 2, inset = (int)(10 * k);
            using var p = new Pen(Color.FromArgb(34, 255, 255, 255));
            e.Graphics.DrawLine(p, inset, y, e.Item.Width - inset, y);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item is { Enabled: false } ? TextDim : TextMain;
            base.OnRenderArrow(e);
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = Math.Min(Math.Max(1, radius * 2), Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
