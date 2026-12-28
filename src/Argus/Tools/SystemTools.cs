using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Argus.Core;
using Argus.Mcp;
using Argus.Safety;

namespace Argus.Tools;

/// <summary>Clipboard access on a short-lived STA thread (the clipboard API requires STA).</summary>
internal static class Clip
{
    private static T Sta<T>(Func<T> f)
    {
        T result = default!;
        Exception? error = null;
        var th = new Thread(() => { try { result = f(); } catch (Exception e) { error = e; } });
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        if (!th.Join(4000)) throw new ToolError("The clipboard is locked by another application. Retry in a moment.");
        if (error != null) throw new ToolError("Clipboard error: " + error.Message);
        return result;
    }
    public static string? Get()
    {
        // Another program can hold the clipboard or still be rendering its data: an empty read is retried briefly.
        for (int attempt = 0; ; attempt++)
        {
            var text = Sta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
            if (text is not "" || attempt >= 3) return text;
            Thread.Sleep(60);
        }
    }

    public static void Set(string text)
    {
        // Read back to verify: clipboard managers and cloud sync sometimes replace the data right after it is set.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            Sta(() => { if (text.Length == 0) Clipboard.Clear(); else Clipboard.SetText(text); return 0; });
            if (text.Length == 0) return;
            Thread.Sleep(30);
            if (Sta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null) == text) return;
        }
        throw new ToolError("The clipboard did not keep the text (another program keeps replacing it). Retry, or type the text instead.");
    }

    /// <summary>Text placed only to be pasted by us: kept out of clipboard history and cloud sync.</summary>
    public static void SetTransient(string text)
    {
        // Raw Win32 on purpose: exactly one text rendition (CF_UNICODETEXT). Managed data objects also advertise an ANSI
        // rendition, and some editors take that one — turning "✓" into "?" and "→" into ">".
        static IntPtr Global(byte[] bytes)
        {
            var mem = Native.GlobalAlloc(0x0002 /*GMEM_MOVEABLE*/, (UIntPtr)(uint)bytes.Length);
            if (mem == IntPtr.Zero) throw new ToolError("Clipboard error: out of memory.");
            var p = Native.GlobalLock(mem);
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, p, bytes.Length);
            Native.GlobalUnlock(mem);
            return mem;
        }
        bool open = false;
        for (int attempt = 0; attempt < 20 && !(open = Native.OpenClipboard(IntPtr.Zero)); attempt++) Thread.Sleep(15);
        if (!open) throw new ToolError("The clipboard is locked by another application. Retry in a moment.");
        try
        {
            Native.EmptyClipboard();
            Native.SetClipboardData(13 /*CF_UNICODETEXT*/, Global(System.Text.Encoding.Unicode.GetBytes(text + "\0")));
            foreach (var fmt in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
                Native.SetClipboardData(Native.RegisterClipboardFormatW(fmt), Global(new byte[4]));
        }
        finally { Native.CloseClipboard(); }
    }
    public static byte[]? GetImagePng() => Sta(() =>
    {
        if (!Clipboard.ContainsImage()) return null;
        using var image = Clipboard.GetImage()!;
        // Keep the reply small: nothing above 1600 px on the long side.
        double scale = Math.Min(1.0, 1600.0 / Math.Max(image.Width, image.Height));
        using var small = new Bitmap(image, Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
        using var buffer = new MemoryStream();
        small.Save(buffer, System.Drawing.Imaging.ImageFormat.Png);
        return buffer.ToArray();
    });
    public static void SetImage(string path) => Sta(() =>
    {
        try { using var image = Image.FromFile(path); Clipboard.SetImage(image); }
        catch (OutOfMemoryException) { throw new ToolError("That file is not a picture Windows can read."); }
        return 0;
    });
    public static void Clear() => Sta(() => { Clipboard.Clear(); return 0; });
    public static string Describe() => Sta(() =>
    {
        if (Clipboard.ContainsText()) return "text";
        if (Clipboard.ContainsFileDropList()) return "files: " + string.Join("; ", Clipboard.GetFileDropList().Cast<string>().Take(20));
        if (Clipboard.ContainsImage()) return "an image (not text)";
        return "empty";
    });
}

/// <summary>Windows, apps, clipboard, shell, files, batching and server status.</summary>
internal static class SystemTools
{
    public static void Register(McpServer s)
    {
        s.Register(new ToolDef("window", "Manage windows",
            "List, focus, close, minimize, maximize, restore, move or resize windows. allow_admin: only when the task needs a window marked \"admin: input blocked\" — Windows asks the person whether Argus may send input to such windows, for this session. links_preview plans a private table transfer to a supported argus-links/v1 target; links_apply applies an approved, fresh plan using conditional writes.",
            S.Obj(["action"],
                ("action", S.Enum("What to do.", "list", "focus", "close", "minimize", "maximize", "restore", "move", "resize", "allow_admin", "links_preview", "links_apply")),
                S.Window,
                ("source", S.Obj(["in", "tab", "table", "key"], ("in", S.Enum("Browser source.", "agent", "yours")), ("tab", S.Str("Tab selector.")), ("table", S.Str("Table id.")), ("key", S.Str("Source key header.")))),
                ("target", S.Obj(["window"], ("window", S.Str("Concrete window ref of a supported target.")))),
                ("fields", new System.Text.Json.Nodes.JsonObject { ["type"] = "object", ["description"] = "Source header to target field mapping.", ["additionalProperties"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "string" } }),
                ("plan_id", S.Str("Unexpired plan returned by links_preview.")),
                ("x", S.Int("move: new left edge in screen pixels.")), ("y", S.Int("move: new top edge in screen pixels.")),
                ("width", S.Int("resize: new width in screen pixels.")), ("height", S.Int("resize: new height in screen pixels."))),
            ReadOnly: false, Destructive: true, Window));

        s.Register(new ToolDef("app", "Launch apps",
            "Start an application, open a file or a URL, and wait for its window. name can be an app name as in the Start menu (\"Notepad\", \"Calculator\", \"Chrome\"), an executable, a file path or a URL. " +
            "Returns the new window's UI tree. action=list searches installed apps.",
            S.Obj(["action"],
                ("action", S.Enum("launch (default use), list = search installed apps, running = processes that own windows.", "launch", "list", "running")),
                ("name", S.Str("App name, executable, file path or URL. For list: optional filter.")),
                ("args", S.Str("Command-line arguments for launch.")),
                ("cwd", S.Str("Working directory for launch.")),
                ("wait_ms", S.Int("How long to wait for a window (default 10000; 0 = don't wait).")),
                ("reuse", S.Bool("If the app already has an open window, focus that one instead of starting another instance. Default false: a fresh instance, so you never type into the user's existing document by accident.")),
                ("focus", S.Bool("Default true: bring the new window to the front. false: leave the person's window active where Windows allows it — then work in the new window with element actions and refs, or pass window= to type."))),
            ReadOnly: false, Destructive: false, App));

        s.Register(new ToolDef("clipboard", "Clipboard",
            "Read or write the clipboard text or picture (get_image returns it; set_image copies an image file). Copy with key(\"ctrl+c\") then clipboard(get) to pull out large selections exactly.",
            S.Obj(["action"],
                ("action", S.Enum("What to do.", "get", "set", "get_image", "set_image")),
                ("text", S.Str("Text for set.")),
                ("path", S.Str("Image file for set_image."))),
            ReadOnly: false, Destructive: false, Clipboard));

        s.Register(new ToolDef("shell", "Run a command",
            "Run a command line and get its output — for anything a terminal does faster than a GUI (files, git, installs, system info). Does not use the screen. " +
            "Output is truncated in the middle if huge. Dangerous commands are blocked or need the user's approval.",
            S.Obj(["command"],
                ("command", S.Str("The command line.")),
                ("shell", S.Enum("Interpreter (default powershell). bash is WSL: it does not understand C:\\ paths the way you wrote them; prefer powershell/cmd.", "powershell", "cmd", "bash")),
                ("cwd", S.Str("Working directory (default: user profile).")),
                ("timeout_ms", S.Int("Kill the command after this long (default 30000, max 600000)."))),
            ReadOnly: false, Destructive: true, Shell));

        s.Register(new ToolDef("file", "Files",
            "Read, write and manage files directly (exact Unicode, no escaping issues). delete sends to the Recycle Bin, so it is recoverable.",
            S.Obj(["action", "path"],
                ("action", S.Enum("What to do.", "read", "write", "append", "list", "stat", "move", "copy", "delete", "mkdir")),
                ("path", S.Str("File or directory path (absolute, or relative to the user profile; ~ and %VAR% are expanded).")),
                ("content", S.Str("Text for write / append.")),
                ("dest", S.Str("Destination path for move / copy.")),
                ("offset", S.Int("read: first line to return (1-based).")),
                ("limit", S.Int("read: maximum lines (default 400). list: maximum entries (default 200)."))),
            ReadOnly: false, Destructive: true, File));

        s.Register(new ToolDef("batch", "Batch of actions",
            "Run several tool calls in one round-trip when you already know the sequence (fill a form, a menu path, type-then-shortcut). " +
            "Stops at the first failure unless a step sets continue_on_error. Returns one line per step and a single delta for the whole batch. Use refs from a previous see, or names.",
            S.Obj(["steps"],
                ("steps", new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "array", ["minItems"] = 1,
                    ["description"] = "Steps in order, e.g. [{\"tool\":\"click\",\"args\":{\"target\":\"File name\"}},{\"tool\":\"type\",\"args\":{\"text\":\"a.txt\",\"submit\":true}}].",
                    ["items"] = S.Obj(["tool"], ("tool", S.Str("Tool name (any tool except batch).")), ("args", new System.Text.Json.Nodes.JsonObject { ["type"] = "object", ["description"] = "Arguments for that tool." }), ("continue_on_error", S.Bool("If this step fails, log it and run the next step instead of stopping the batch (e.g. a wait on a dynamic page)."))),
                }),
                S.Observe),
            ReadOnly: false, Destructive: true, Batch));

        s.Register(new ToolDef("identity", "Your name and colour",
            "How the person sees you on this computer: the name and colour of your on-screen pointer and target reticle, of your entries in the Argus panel " +
            "and of your browser tab group — so several agents at once can be told apart. Pick a short name for your role (\"Researcher\", \"Tester\") and a colour. " +
            "Without arguments it tells you the current ones.",
            S.Obj(null,
                ("name", S.Str("Up to 24 characters.")),
                ("color", S.Str("teal, blue, purple, pink, red, orange, yellow, green, grey — or #RRGGBB."))),
            ReadOnly: false, Destructive: false, IdentityTool));

        s.Register(new ToolDef("status", "Server status",
            "Server and desktop status: monitors, active window, cursor, safety mode and policy, emergency-stop state, recent actions. Call it when something behaves unexpectedly.",
            S.Obj(null),
            ReadOnly: true, Destructive: false, Status));
    }

    // ---- window ------------------------------------------------------------

    private static ToolResult Window(ToolCtx c)
    {
        var desk = c.Desk;
        string action = c.Need("action");
        if (action is "links_preview" or "links_apply") return Links.Run(c, action);
        if (action == "list")
        {
            var sb = new StringBuilder();
            foreach (var w in desk.Wins.List()) sb.Append(w.Describe()).Append(desk.IsOwned(w) ? "  (opened by the agent)" : "").Append('\n');
            if (sb.Length == 0) sb.Append("(no windows)\n");
            var mons = WinMgr.Monitors();
            for (int i = 0; i < mons.Count; i++)
                sb.Append($"monitor {i + 1}: {mons[i].bounds.Width}x{mons[i].bounds.Height} @{mons[i].bounds.X},{mons[i].bounds.Y}{(mons[i].primary ? " primary" : "")}\n");
            if (WinMgr.SecureDesktopActive()) sb.Append("⚠ the secure desktop (UAC prompt / lock screen) is active: input is blocked until a human deals with it\n");
            return ToolResult.Of(sb.ToString());
        }
        desk.Cfg.RequireWritable("window." + action);
        desk.Guard.BeforeAction(c.Ct);
        if (action == "allow_admin") return AllowAdmin(c);
        var win = Kit.CheckedWindow(c);
        if (action != "focus") desk.RequireInputAllowed(win); // close/move/resize messages to an elevated window are dropped too
        if (action is "close" or "minimize" or "move" or "resize") Kit.GuardForeign(c, win, action);
        Kit.ConfirmApp(c, win.Hwnd, $"{action} window");
        var res = new ToolResult();
        switch (action)
        {
            case "focus":
            {
                if (!desk.Wins.Focus(win.Hwnd, desk.Input))
                    throw new ToolError($"Could not bring {win.Ref} {Txt.Q(win.Title, 40)} to the foreground (Windows refused; a modal dialog or an elevated window may be in the way). Active now: {desk.Wins.Foreground()?.Describe() ?? "none"}");
                desk.Settle(600, c.Ct);
                var now = desk.Wins.Foreground() ?? desk.Wins.Info(win.Hwnd);
                desk.NoteActive(now);
                res.Text.Append("OK focused\n").Append(desk.RenderWindowHeader(now)).Append('\n');
                if (!c.InBatch) res.Text.Append(desk.RenderTrees(Observe.StateFor(desk, now, false), new RenderOptions { MaxLines = desk.Cfg.Tree.MaxLines }));
                return res;
            }
            case "close":
            {
                var before = desk.Wins.List();
                if (!AdminBroker.TryWindow("close", win.Hwnd)) Native.PostMessageW(win.Hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2500 && Native.IsWindow(win.Hwnd) && Native.IsWindowVisible(win.Hwnd))
                {
                    // A "save changes?" prompt means the app is waiting for a decision, not that close failed.
                    if (sw.ElapsedMilliseconds > 350 && desk.Wins.List().Any(w => before.All(b => b.Hwnd != w.Hwnd))) break;
                    Thread.Sleep(60);
                }
                desk.Settle(500, c.Ct);
                if (!Native.IsWindow(win.Hwnd) || !Native.IsWindowVisible(win.Hwnd)) res.Text.Append($"OK closed {win.Ref} {Txt.Q(win.Title, 40)}\n");
                else res.Text.Append($"Close requested, but {win.Ref} is still open — it is probably asking something:\n");
                var fg = desk.Wins.Foreground();
                desk.NoteActive(fg);
                if (fg != null)
                {
                    res.Text.Append("active: ").Append(fg.Describe()).Append('\n');
                    if (Native.IsWindow(win.Hwnd) && Native.IsWindowVisible(win.Hwnd) && !desk.IsDenied(fg))
                        res.Text.Append(desk.RenderTrees(Observe.StateFor(desk, fg, false), new RenderOptions { MaxLines = 40 }));
                }
                return res;
            }
            case "minimize": Show(win.Hwnd, Native.SW_MINIMIZE); break;
            case "maximize": Show(win.Hwnd, Native.SW_MAXIMIZE); break;
            case "restore": Show(win.Hwnd, Native.SW_RESTORE); break;
            case "move":
            case "resize":
            {
                if (win.Maximized || win.Minimized) { Show(win.Hwnd, Native.SW_RESTORE); Thread.Sleep(150); }
                Native.GetWindowRect(win.Hwnd, out var rc);
                int x = c.Int("x", rc.Left), y = c.Int("y", rc.Top);
                int w = c.Int("width", rc.Right - rc.Left), h = c.Int("height", rc.Bottom - rc.Top);
                if (w < 120 || h < 60) throw new ToolError("width/height too small (minimum 120x60).");
                if (!AdminBroker.TryWindow("place", win.Hwnd, x, y, w, h)) Native.SetWindowPos(win.Hwnd, IntPtr.Zero, x, y, w, h, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                break;
            }
            default: throw new ToolError($"Unknown action \"{action}\". Use list, focus, close, minimize, maximize, restore, move or resize.");
        }
        Thread.Sleep(200);
        res.Text.Append("OK ").Append(action).Append(": ").Append(desk.Wins.Info(win.Hwnd).Describe()).Append('\n');
        return res;
    }

    private static void Show(IntPtr hwnd, int how) { if (!AdminBroker.TryWindow("show", hwnd, how)) Native.ShowWindow(hwnd, how); }

    /// <summary>Let the person decide, in Windows' own prompt, whether this session may send input to administrator windows.</summary>
    private static ToolResult AllowAdmin(ToolCtx c)
    {
        var desk = c.Desk;
        if (Elevation.WeAreElevated) return ToolResult.Of("OK Argus already runs as administrator: such windows can be driven.\n");
        if (AdminBroker.Active) return ToolResult.Of("OK already allowed for this session.\n");
        if (desk.Cfg.Guard.AdminWindows.Equals("off", StringComparison.OrdinalIgnoreCase))
            throw new ToolError("The user's configuration keeps Argus away from windows running as administrator (guard.admin_windows is off). Ask them to do this step.");
        // The prompt may stay open for minutes: other sessions can work meanwhile.
        bool held = c.HoldsInputLock;
        if (held) InputLock.Release();
        desk.Guard.Overlay?.Waiting("Windows asks whether Argus may control administrator windows. If you do not see the question, look for a flashing shield on the taskbar.");
        try { AdminBroker.Start(desk.Guard, desk.Cfg.Guard.QuickStop.Trim().Equals("esc esc", StringComparison.OrdinalIgnoreCase), c.Ct); }
        finally
        {
            desk.Guard.Overlay?.Waiting(null);
            if (held) InputLock.Acquire(c.Server.ClientName, c.Tool, desk.Cfg.Guard.InputLockWaitMs, c.Ct, () => desk.Guard.Halted);
        }
        return ToolResult.Of("OK the user allowed input to windows running as administrator, for this session. Use click, type, key, scroll and drag there. Their UI tree is often empty: read them with screenshot or see(mode=ocr). element actions do not reach them.\n");
    }

    // ---- app ---------------------------------------------------------------

    private static List<(string name, string id)>? _apps;
    private static long _appsTick;

    private static List<(string name, string id)> InstalledApps()
    {
        if (_apps != null && Environment.TickCount64 - _appsTick < 300_000) return _apps;
        var list = new List<(string, string)>();
        var th = new Thread(() =>
        {
            try
            {
                var type = Type.GetTypeFromProgID("Shell.Application");
                if (type == null) return;
                dynamic shell = Activator.CreateInstance(type)!;
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                foreach (dynamic item in folder.Items())
                {
                    string name = item.Name, path = item.Path;
                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(path)) list.Add((name, path));
                }
            }
            catch (Exception e) { Log.Warn("AppsFolder enumeration failed: " + e.Message); }
        });
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        th.Join(8000);
        _apps = list; _appsTick = Environment.TickCount64;
        return list;
    }

    private static (string name, string id)? MatchApp(string query)
    {
        var apps = InstalledApps();
        foreach (var pick in new Func<(string name, string id), bool>[]
        {
            a => a.name.Equals(query, StringComparison.OrdinalIgnoreCase),
            a => a.name.StartsWith(query, StringComparison.OrdinalIgnoreCase),
            a => a.name.Contains(query, StringComparison.OrdinalIgnoreCase),
            // The package id is language-independent ("Microsoft.WindowsCalculator_…!App"), the display name is not.
            a => a.id.Contains(query, StringComparison.OrdinalIgnoreCase),
        })
        {
            var hits = apps.Where(pick).OrderBy(a => a.name.Length).ToList();
            if (hits.Count > 0) return hits[0];
        }
        return null;
    }

    /// <summary>An open window belonging to the app the agent named: same executable, or titled like its Start-menu entry.</summary>
    private static WinInfo? FindAppWindow(Desk desk, string name)
    {
        if (name.Contains("://") || name.Contains('\\') || name.Contains('/')) return null; // files and URLs are not "an app"
        var windows = desk.Wins.List();
        string exe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
        var byExe = windows.FirstOrDefault(w => w.Process.Equals(exe, StringComparison.OrdinalIgnoreCase));
        if (byExe != null) return byExe;
        // Packaged apps run under a host process (ApplicationFrameHost): match the window title to the app's display name.
        var probe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        var app = MatchApp(probe);
        if (app == null) return null;
        string display = app.Value.name;
        return windows.FirstOrDefault(w => w.Title.Equals(display, StringComparison.OrdinalIgnoreCase)
                                        || w.Title.EndsWith(" - " + display, StringComparison.OrdinalIgnoreCase)
                                        || w.Title.EndsWith(" \u2014 " + display, StringComparison.OrdinalIgnoreCase));
    }

    private static ToolResult App(ToolCtx c)
    {
        var desk = c.Desk;
        string action = c.Str("action", "launch");
        if (action == "list")
        {
            string? filter = c.Str("name");
            var apps = InstalledApps().Where(a => filter == null || a.name.Contains(filter, StringComparison.OrdinalIgnoreCase) || a.id.Contains(filter, StringComparison.OrdinalIgnoreCase)).OrderBy(a => a.name).ToList();
            var sb = new StringBuilder($"{apps.Count} installed app(s){(filter != null ? $" matching \"{filter}\"" : "")}:\n");
            foreach (var a in apps.Take(80)) sb.Append(a.name).Append('\n');
            if (apps.Count > 80) sb.Append($"… +{apps.Count - 80} more — pass name to filter\n");
            return ToolResult.Of(sb.ToString());
        }
        if (action == "running")
        {
            var sb = new StringBuilder();
            foreach (var g in desk.Wins.List().GroupBy(w => w.Process)) sb.Append($"{g.Key}: {string.Join(", ", g.Select(w => w.Ref + " " + Txt.Q(w.Title, 30)))}\n");
            return ToolResult.Of(sb.Length == 0 ? "(no apps with windows)" : sb.ToString());
        }
        if (action != "launch") throw new ToolError($"Unknown action \"{action}\". Use launch, list or running.");

        desk.Cfg.RequireWritable("app.launch");
        desk.Guard.BeforeAction(c.Ct, yieldToUser: false); // launching injects no input: no reason to wait for the user's hands
        string name = c.Need("name").Trim();
        string? args = c.Str("args");
        // Everyday names in English and Russian map straight to what they run, whatever the Start menu calls them in this Windows language.
        name = name.ToLowerInvariant() switch
        {
            "calculator" or "calc" or "калькулятор" => "calc.exe",
            "notepad" or "блокнот" => "notepad.exe",
            "paint" or "mspaint" => "mspaint.exe",
            "explorer" or "file explorer" or "проводник" => "explorer.exe",
            "cmd" or "command prompt" or "командная строка" => "cmd.exe",
            "powershell" => "powershell.exe",
            "task manager" or "диспетчер задач" => "taskmgr.exe",
            "snipping tool" or "ножницы" => "snippingtool.exe",
            _ => name,
        };
        var probe = Path.GetFileNameWithoutExtension(name.Trim('"'));
        desk.Cfg.CheckApp(probe.Length > 0 ? probe : name, "");
        if (desk.Cfg.AppNeedsConfirm(probe)) c.Confirm($"launch {name} {args}");

        var before = desk.Wins.List();
        var beforeSet = before.Select(w => w.Hwnd).ToHashSet();
        desk.Guard.Overlay?.Activity("app", Path.GetFileNameWithoutExtension(name.Trim('"')) is { Length: > 0 } shown && !name.Contains("://") ? shown : name);
        if (c.Bool("reuse") && string.IsNullOrEmpty(args) && FindAppWindow(desk, name) is { } open)
        {
            if (!desk.Wins.Focus(open.Hwnd, desk.Input)) throw new ToolError($"{open.Ref} {Txt.Q(open.Title, 40)} is already open but could not be brought to the front.");
            desk.Settle(600, c.Ct);
            var now = desk.Wins.Info(open.Hwnd);
            desk.NoteActive(now);
            var r = ToolResult.Of($"OK {Txt.Q(name, 40)} was already open — focused it (pass reuse=false for a new instance)\n{desk.RenderWindowHeader(now)}\n");
            if (!desk.IsDenied(now) && !c.InBatch) r.Text.Append(desk.RenderTrees(Observe.StateFor(desk, now, false), new RenderOptions { MaxLines = 30, IncludeText = false }));
            return r;
        }
        IntPtr fgAtStart = Native.GetForegroundWindow();
        string titleAtStart = Native.WindowText(fgAtStart);
        bool isUrl = name.Contains("://");
        string how;
        try
        {
            var psi = new ProcessStartInfo(Environment.ExpandEnvironmentVariables(name)) { UseShellExecute = true };
            if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
            if (c.Str("cwd") is { } cwd) psi.WorkingDirectory = cwd;
            using var _ = Process.Start(psi);
            how = name;
        }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            // Not an executable / path / URL the shell knows: look it up the way the Start menu does.
            var app = MatchApp(name) ?? throw new ToolError($"Cannot launch \"{name}\": it is not an executable on PATH, a file path, a URL, or an installed app name (Windows said: {e.Message.TrimEnd('.', ' ')}). Try app(action=list, name=part-of-name) — names follow the Windows display language, so also try the Russian/local name.");
            desk.Cfg.CheckApp(app.name, "");
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + app.id) { UseShellExecute = false });
            how = app.name;
        }

        int waitMs = Math.Clamp(c.Int("wait_ms", 10_000), 0, 120_000);
        var res = new ToolResult();
        if (waitMs == 0) { res.Text.Append($"OK launched {how} (not waiting for a window)\n"); return res; }
        var sw = Stopwatch.StartNew();
        WinInfo? opened = null;
        IntPtr fgBefore = fgAtStart;
        while (sw.ElapsedMilliseconds < waitMs)
        {
            c.Ct.ThrowIfCancellationRequested();
            Thread.Sleep(120);
            var now = desk.Wins.List();
            opened = now.FirstOrDefault(w => !beforeSet.Contains(w.Hwnd) && w.Title.Length > 0);
            if (opened != null) break;
            // Single-instance apps just activate their existing window: accept a foreground change, but only after
            // giving a genuinely new window a fair chance to appear first.
            var fg = now.FirstOrDefault(w => w.Foreground);
            if (fg != null && fg.Hwnd != fgBefore && beforeSet.Contains(fg.Hwnd) && sw.ElapsedMilliseconds > 2500) { opened = fg; break; }
            // A URL handed to an already-running browser opens a tab in its window: the title changes, no window appears.
            if (isUrl && fg != null && sw.ElapsedMilliseconds > 1200 && fg.Process is "chrome.exe" or "msedge.exe" or "firefox.exe" or "brave.exe" or "opera.exe"
                && (fg.Hwnd != fgBefore || fg.Title != titleAtStart)) { opened = fg; break; }
        }
        if (opened == null)
        {
            res.Text.Append($"Launched {how}, but no new window appeared within {waitMs} ms. It may still be loading, run in the background, or have reused an existing window.\n");
            res.Text.Append(Kit.OtherWindows(desk, desk.Wins.List(), IntPtr.Zero));
            return res;
        }
        // "A window exists" is not "the app accepts input": wait for its message loop to answer and for its UI tree to stop growing.
        Native.SendMessageTimeoutW(opened.Hwnd, Native.WM_NULL, IntPtr.Zero, IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 3000, out _);
        desk.Settle(1500, c.Ct, 150);
        bool focus = c.Bool("focus", true);
        if (focus) desk.Wins.Focus(opened.Hwnd, desk.Input);
        if (!desk.IsDenied(opened))
        {
            int lastCount = -1;
            var ready = Stopwatch.StartNew();
            while (ready.ElapsedMilliseconds < 3000 && Native.IsWindow(opened.Hwnd))
            {
                int count;
                try { count = desk.Uia.Snapshot(desk.Wins.Info(opened.Hwnd), timeoutMs: 1500).All.Count; } catch (ToolError) { break; }
                if (count > 3 && count == lastCount) break;
                lastCount = count;
                Thread.Sleep(180);
            }
        }
        // Only a window that did not exist before is the agent's; a single-instance app that just raised its old window stays the person's.
        if (!beforeSet.Contains(opened.Hwnd)) desk.Own(opened.Hwnd);
        string? stayed = null;
        if (!focus && Native.GetForegroundWindow() == opened.Hwnd && fgAtStart != opened.Hwnd && Native.IsWindow(fgAtStart)
            && Native.IsWindowVisible(fgAtStart) && !Native.IsIconic(fgAtStart))
        {
            // The new window took the foreground by itself: give it back without sending input, where Windows allows it.
            if (WinMgr.FocusWithoutInput(fgAtStart)) stayed = Native.WindowText(fgAtStart);
        }
        else if (!focus && Native.GetForegroundWindow() != opened.Hwnd) stayed = Native.WindowText(Native.GetForegroundWindow());
        var info = Native.IsWindow(opened.Hwnd) ? desk.Wins.Info(opened.Hwnd) : desk.Wins.Foreground() ?? opened;
        // Without focus the agent's next blind keystroke must not land in the person's window: it is refused until window= is given.
        if (focus) desk.NoteActive(); else desk.NoteActive(info);
        res.Text.Append($"OK launched {how} in {sw.ElapsedMilliseconds} ms\n").Append(desk.RenderWindowHeader(info)).Append('\n');
        if (!focus)
            res.Text.Append(stayed != null
                ? $"focus: left {Txt.Q(stayed, 40)} active; use element actions and refs here, or pass window=\"{info.Ref}\" to type\n"
                : "focus: Windows brought the new window to the front anyway\n");
        var twins = desk.Wins.List().Where(w => w.Hwnd != info.Hwnd && w.Title == info.Title && w.Process == info.Process).ToList();
        if (twins.Count > 0)
            res.Text.Append($"note: this started ANOTHER instance — {twins.Count + 1} windows are now titled {Txt.Q(info.Title, 40)} ({string.Join(", ", twins.Select(t => t.Ref).Append(info.Ref))}). Use refs, not the title; close the extra one if you did not mean to open it (window(action=focus) reuses an open window).\n");
        if (!desk.IsDenied(info) && !c.InBatch) res.Text.Append(desk.RenderTrees(Observe.StateFor(desk, info, false), new RenderOptions { MaxLines = 30, IncludeText = false }));
        return res;
    }

    // ---- clipboard ---------------------------------------------------------

    private static ToolResult Clipboard(ToolCtx c)
    {
        string action = c.Need("action");
        if (action == "get")
        {
            var text = Clip.Get();
            if (text == null) return ToolResult.Of($"clipboard holds {Clip.Describe()}");
            var r = ToolResult.Of($"clipboard ({text.Length} chars):\n{(text.Length > 20000 ? text[..20000] + "\n… (truncated)" : text)}\n");
            var warn = c.Desk.Guard.ScanForInjection(text);
            if (warn != null) r.Text.Append(warn).Append('\n');
            return r;
        }
        if (action == "set")
        {
            c.Desk.Cfg.RequireWritable("clipboard.set");
            c.Desk.Guard.EnsureRunning();
            var text = c.Need("text");
            Clip.Set(text);
            return ToolResult.Of($"OK clipboard set ({text.Length} chars)");
        }
        if (action == "get_image")
        {
            var png = Clip.GetImagePng();
            if (png == null) return ToolResult.Of($"clipboard holds {Clip.Describe()}, not a picture");
            var r = ToolResult.Of("clipboard picture:");
            r.Images.Add((png, "image/png"));
            return r;
        }
        if (action == "set_image")
        {
            c.Desk.Cfg.RequireWritable("clipboard.set");
            c.Desk.Guard.EnsureRunning();
            var path = Path.GetFullPath(c.Need("path"));
            c.Desk.Cfg.CheckPath(path, write: false);
            if (!System.IO.File.Exists(path)) throw new ToolError("No such image file.");
            Clip.SetImage(path);
            return ToolResult.Of("OK clipboard holds the picture");
        }
        throw new ToolError($"Unknown action \"{action}\". Use get, set, get_image or set_image.");
    }

    // ---- shell -------------------------------------------------------------

    private static ToolResult Shell(ToolCtx c)
    {
        var cfg = c.Desk.Cfg;
        cfg.RequireWritable("shell");
        c.Desk.Guard.EnsureRunning();
        if (!cfg.Shell.Enabled) throw ToolError.Refused("Refused: the shell tool is disabled by policy.");
        string command = c.Need("command");
        switch (cfg.CheckShell(command))
        {
            case Config.Verdict.Deny:
                throw ToolError.Refused("Refused by policy: this command matches a blocked pattern (destructive system operation). Do not rephrase it to get around the block; tell the user what you needed.");
            case Config.Verdict.Confirm:
                c.Confirm("run shell command:\n" + command);
                break;
        }
        string shell = c.Str("shell", "powershell");
        int timeout = Math.Clamp(c.Int("timeout_ms", cfg.Shell.DefaultTimeoutMs), 500, 600_000);
        string cwd = c.Str("cwd") is { Length: > 0 } d ? ExpandPath(d) : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Directory.Exists(cwd)) throw new ToolError($"cwd does not exist: {cwd}");

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, CreateNoWindow = true,
            WorkingDirectory = cwd, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        // Redirected Python streams otherwise use the Windows locale code page, while we decode UTF-8.
        // Respect an explicitly configured encoding, including one set by the caller inside the command.
        if (!psi.Environment.ContainsKey("PYTHONIOENCODING")) psi.Environment["PYTHONIOENCODING"] = "utf-8";
        switch (shell)
        {
            case "powershell":
                psi.FileName = "powershell.exe";
                psi.ArgumentList.Add("-NoLogo"); psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-NonInteractive");
                psi.ArgumentList.Add("-OutputFormat"); psi.ArgumentList.Add("Text");
                psi.ArgumentList.Add("-ExecutionPolicy"); psi.ArgumentList.Add("Bypass");
                // -EncodedCommand forces CLIXML on the error stream even with -OutputFormat Text.
                // Decode inside -Command instead, retaining safe transport for arbitrary command text.
                psi.ArgumentList.Add("-Command");
                var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding=[Text.Encoding]::UTF8;$ProgressPreference='SilentlyContinue';\n" + command + "\nif (-not $?) { exit 1 }"));
                psi.ArgumentList.Add("& ([ScriptBlock]::Create([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('" + encoded + "'))))");
                break;
            case "cmd":
                psi.FileName = "cmd.exe";
                psi.Arguments = "/d /s /c \"chcp 65001>nul & " + command + "\"";
                break;
            case "bash":
                psi.FileName = "bash.exe";
                psi.ArgumentList.Add("-lc"); psi.ArgumentList.Add(command);
                break;
            default: throw new ToolError($"Unknown shell \"{shell}\". Use powershell, cmd or bash.");
        }

        var sw = Stopwatch.StartNew();
        using var proc = new Process { StartInfo = psi };
        var output = new StringBuilder();
        var gate = new object();
        void OnData(string? line) { if (line == null) return; lock (gate) { if (output.Length < 4_000_000) output.Append(line).Append('\n'); } }
        proc.OutputDataReceived += (_, e) => OnData(e.Data);
        proc.ErrorDataReceived += (_, e) => OnData(e.Data);
        try { proc.Start(); }
        catch (Win32Exception e) { throw new ToolError($"Cannot start {psi.FileName}: {e.Message}"); }
        proc.StandardInput.Close();
        proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
        bool timedOut = false, cancelled = false;
        while (!proc.WaitForExit(100))
        {
            if (c.Ct.IsCancellationRequested) { cancelled = true; break; }
            if (sw.ElapsedMilliseconds > timeout) { timedOut = true; break; }
        }
        if (timedOut || cancelled) { try { proc.Kill(entireProcessTree: true); } catch { } }
        proc.WaitForExit(2000);
        // Only the parameterless overload waits for the async output handlers: without it the last lines can be lost.
        if (proc.HasExited) proc.WaitForExit();
        if (cancelled) throw new OperationCanceledException();

        string text;
        lock (gate) text = output.ToString().TrimEnd();
        int max = cfg.Shell.MaxOutputChars;
        if (text.Length > max)
        {
            int head = max / 3, tail = max - head;
            text = text[..head] + $"\n… [{text.Length - max} chars omitted] …\n" + text[^tail..];
        }
        var res = new ToolResult();
        if (timedOut) { res.IsError = true; res.Text.Append($"ERROR: timed out after {timeout} ms and was killed. Partial output:\n"); }
        else
        {
            int code = proc.ExitCode;
            res.Text.Append($"exit {code} in {sw.ElapsedMilliseconds} ms\n");
            if (code != 0) res.IsError = true;
        }
        res.Text.Append(text.Length == 0 ? "(no output)" : text).Append('\n');
        return res;
    }

    // ---- file --------------------------------------------------------------

    private static string ExpandPath(string p)
    {
        p = Environment.ExpandEnvironmentVariables(p.Trim().Trim('"'));
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (p == "~") p = home;
        else if (p.StartsWith("~/") || p.StartsWith("~\\")) p = Path.Combine(home, p[2..]);
        if (!Path.IsPathRooted(p)) p = Path.Combine(home, p);
        return Path.GetFullPath(p);
    }

    private static string NotFound(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir == null || !Directory.Exists(dir)) return $"File not found: {path} (the folder {dir} does not exist either — check the path, or file(action=list) a parent folder).";
        var stem = Path.GetFileNameWithoutExtension(path);
        var near = Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).Where(n => n != null && (n.Contains(stem, StringComparison.OrdinalIgnoreCase) || stem.Contains(Path.GetFileNameWithoutExtension(n)!, StringComparison.OrdinalIgnoreCase))).Take(6).ToList();
        return $"File not found: {path}." + (near.Count > 0 ? " Similar names in that folder: " + string.Join(", ", near) : $" The folder exists; file(action=list, path=\"{dir}\") shows what is in it.");
    }

    private static string Size(long b) => b < 1024 ? b + " B" : b < 1 << 20 ? $"{b / 1024.0:0.#} KB" : b < 1 << 30 ? $"{b / 1048576.0:0.#} MB" : $"{b / 1073741824.0:0.##} GB";

    private static ToolResult File(ToolCtx c)
    {
        var cfg = c.Desk.Cfg;
        string action = c.Need("action");
        string path = ExpandPath(c.Need("path"));
        bool write = action is not ("read" or "list" or "stat");
        if (write) { cfg.RequireWritable("file." + action); c.Desk.Guard.EnsureRunning(); }
        cfg.CheckPath(path, write);
        try
        {
            switch (action)
            {
                case "read":
                {
                    if (!System.IO.File.Exists(path)) throw new ToolError(Directory.Exists(path) ? $"{path} is a directory; use action=list." : NotFound(path));
                    var fi = new FileInfo(path);
                    if (fi.Length > 50 << 20) throw new ToolError($"{path} is {Size(fi.Length)} — too large to read whole. Use shell with Select-String / Get-Content -TotalCount.");
                    var bytes = System.IO.File.ReadAllBytes(path);
                    if (bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).Contains((byte)0) && !(bytes.Length > 1 && (bytes[0] == 0xFF && bytes[1] == 0xFE || bytes[0] == 0xFE && bytes[1] == 0xFF)))
                        return ToolResult.Of($"{path} is a binary file ({Size(fi.Length)}); not shown.");
                    using var sr = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var lines = sr.ReadToEnd().Replace("\r\n", "\n").Split('\n');
                    int offset = Math.Max(1, c.Int("offset", 1)), limit = Math.Clamp(c.Int("limit", 400), 1, 20000);
                    var slice = lines.Skip(offset - 1).Take(limit).ToArray();
                    var sb = new StringBuilder($"{path} — {lines.Length} lines, {Size(fi.Length)}");
                    if (offset > 1 || slice.Length < lines.Length - offset + 1) sb.Append($", showing {offset}-{offset + slice.Length - 1}");
                    sb.Append('\n');
                    int budget = 60_000;
                    foreach (var l in slice)
                    {
                        if ((budget -= l.Length + 1) < 0) { sb.Append("… (output capped at 60k chars; use offset/limit)\n"); break; }
                        sb.Append(l).Append('\n');
                    }
                    var r = ToolResult.Of(sb.ToString());
                    var warn = c.Desk.Guard.ScanForInjection(sb.ToString(0, Math.Min(sb.Length, 20000)));
                    if (warn != null) r.Text.Append(warn.Replace("on-screen text", "file content")).Append('\n');
                    return r;
                }
                case "write":
                case "append":
                {
                    string content = c.Need("content");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    bool existed = System.IO.File.Exists(path);
                    if (action == "write") System.IO.File.WriteAllText(path, content, new UTF8Encoding(false));
                    else System.IO.File.AppendAllText(path, content, new UTF8Encoding(false));
                    return ToolResult.Of($"OK {(action == "append" ? "appended to" : existed ? "overwrote" : "created")} {path} ({Size(new FileInfo(path).Length)})");
                }
                case "list":
                {
                    if (!Directory.Exists(path)) throw new ToolError(System.IO.File.Exists(path) ? $"{path} is a file; use action=read or stat." : $"Directory not found: {path}");
                    int limit = Math.Clamp(c.Int("limit", 200), 1, 5000);
                    var di = new DirectoryInfo(path);
                    var entries = di.EnumerateFileSystemInfos().OrderBy(e => e is FileInfo).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    var sb = new StringBuilder($"{path} — {entries.Count} entries\n");
                    foreach (var e in entries.Take(limit))
                        sb.Append(e is DirectoryInfo ? $"[dir]  {e.Name}\\\n" : $"{Size(((FileInfo)e).Length),9}  {e.LastWriteTime:yyyy-MM-dd HH:mm}  {e.Name}\n");
                    if (entries.Count > limit) sb.Append($"… +{entries.Count - limit} more (raise limit)\n");
                    return ToolResult.Of(sb.ToString());
                }
                case "stat":
                {
                    if (System.IO.File.Exists(path)) { var f = new FileInfo(path); return ToolResult.Of($"file {path}\nsize {Size(f.Length)} ({f.Length} bytes)\nmodified {f.LastWriteTime:yyyy-MM-dd HH:mm:ss}\ncreated {f.CreationTime:yyyy-MM-dd HH:mm:ss}\nattributes {f.Attributes}"); }
                    if (Directory.Exists(path)) { var dd = new DirectoryInfo(path); return ToolResult.Of($"directory {path}\nmodified {dd.LastWriteTime:yyyy-MM-dd HH:mm:ss}\nentries {dd.EnumerateFileSystemInfos().Count()}"); }
                    return ToolResult.Of($"{path} does not exist");
                }
                case "mkdir": { bool existed = Directory.Exists(path); Directory.CreateDirectory(path); return ToolResult.Of(existed ? $"OK (already existed, nothing created): {path}" : $"OK created directory {path}"); }
                case "move":
                case "copy":
                {
                    string dest = ExpandPath(c.Need("dest"));
                    cfg.CheckPath(dest, true);
                    if (Directory.Exists(dest)) dest = Path.Combine(dest, Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
                    if (System.IO.File.Exists(dest) || Directory.Exists(dest)) throw new ToolError($"Destination already exists: {dest}. Delete it first or choose another name (nothing was overwritten).");
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (System.IO.File.Exists(path)) { if (action == "move") System.IO.File.Move(path, dest); else System.IO.File.Copy(path, dest); }
                    else if (Directory.Exists(path))
                    {
                        if (action == "move") Directory.Move(path, dest);
                        else Microsoft.VisualBasic.FileIO.FileSystem.CopyDirectory(path, dest);
                    }
                    else throw new ToolError($"Source not found: {path}");
                    return ToolResult.Of($"OK {(action == "move" ? "moved" : "copied")} {path} → {dest}");
                }
                case "delete":
                {
                    if (System.IO.File.Exists(path))
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    else if (Directory.Exists(path))
                    {
                        if (Path.GetPathRoot(path) == path || path.TrimEnd('\\').Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase))
                            throw ToolError.Refused("Refused: will not delete a drive root or the user profile.");
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    }
                    else throw new ToolError($"Nothing to delete: {path} does not exist.");
                    return ToolResult.Of($"OK moved to Recycle Bin: {path} (recoverable)");
                }
                default: throw new ToolError($"Unknown action \"{action}\". Use read, write, append, list, stat, move, copy, delete or mkdir.");
            }
        }
        catch (UnauthorizedAccessException e) { throw new ToolError($"Access denied: {e.Message}"); }
        catch (IOException e) { throw new ToolError($"I/O error: {e.Message}"); }
    }

    // ---- batch -------------------------------------------------------------

    private static ToolResult Batch(ToolCtx c)
    {
        var desk = c.Desk;
        if (c.InBatch) throw new ToolError("batch cannot be nested.");
        if (!c.Has("steps") || c.Args.GetProperty("steps").ValueKind != JsonValueKind.Array) throw new ToolError("steps must be an array of {tool, args}.");
        var steps = c.Args.GetProperty("steps").EnumerateArray().ToList();
        if (steps.Count == 0 || steps.Count > 100) throw new ToolError($"batch takes 1 to 100 steps; this one has {steps.Count}. Split it into several batches.");
        string observe = c.Str("observe", "delta");
        desk.Guard.EnsureRunning();

        var pre = observe == "none" ? null : desk.Capture(keepShot: true);
        var res = new ToolResult();
        int done = 0;
        bool failed = false, awaitResult = false;
        int lateMs = Desk.LateMs;
        var sw = Stopwatch.StartNew();
        foreach (var step in steps)
        {
            c.Ct.ThrowIfCancellationRequested();
            string name = step.ValueKind == JsonValueKind.Object && step.TryGetProperty("tool", out var tn) ? tn.GetString() ?? "" : "";
            bool continueOnError = step.ValueKind == JsonValueKind.Object && step.TryGetProperty("continue_on_error", out var coe) &&
                (coe.ValueKind == JsonValueKind.True || coe.ValueKind == JsonValueKind.String && coe.GetString() is "true" or "1");
            var tool = c.Server.Tool(name);
            if (tool == null || name == "batch")
            {
                res.Text.Append($"{done + 1}. ERROR: unknown tool \"{name}\"\n");
                if (continueOnError) { done++; continue; }
                failed = true; break;
            }
            JsonElement args = step.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : JsonDocument.Parse("{}").RootElement;
            var sub = new ToolCtx { Server = c.Server, Desk = desk, Tool = name, Args = args, Ct = c.Ct, InBatch = true, ConfirmImpl = c.ConfirmImpl };
            ToolResult r;
            if (!tool.ReadOnly) { awaitResult = Kit.AwaitsResult(sub); lateMs = Math.Max(done > 0 ? lateMs : 0, Kit.LateMs(sub)); }
            try { r = c.Server.Invoke(tool, sub); }
            catch (InputRequired) when (done > 0)
            {
                // The approval would come back as a new call of the whole batch, which would run steps 1..done again.
                res.Text.Append($"{done + 1}. ERROR: this step needs the person's approval, and an approval cannot resume a batch half-way " +
                    $"(steps 1–{done} are done and would run again). Nothing more was done. Call step {done + 1} on its own — the person is asked there.\n");
                res.Failure = "not_approved";
                failed = true;
                break;
            }
            var text = r.Text.ToString().TrimEnd();
            // Inside a batch every step is one line, unless it is a read whose whole point is its output.
            bool keepAll = r.IsError || tool.ReadOnly || name is "shell" or "file" or "clipboard";
            res.Text.Append(done + 1).Append(". ").Append(keepAll ? text : text.Split('\n')[0]).Append('\n');
            res.Images.AddRange(r.Images);
            if (r.IsError)
            {
                if (continueOnError) { res.Text.Append($"(step {done + 1} failed but continue_on_error is set — going on)\n"); done++; continue; }
                res.Failure = r.Failure;
                failed = true; break;
            }
            done++;
        }
        if (failed)
        {
            res.IsError = true;
            res.Text.Append($"BATCH STOPPED at step {done + 1} of {steps.Count}; steps {done + 2}..{steps.Count} were NOT run. State after the completed steps:\n");
        }
        if (pre != null)
        {
            var (ms, stable) = desk.Settle(desk.Cfg.Settle.MaxMs, c.Ct);
            var (delta, post) = desk.Observe(pre, () => desk.Capture(keepShot: true), noisy: false, awaitResult, desk.Cfg.Settle.MaxMs, c.Ct, severalSteps: done > 1, lateMs: lateMs);
            res.Text.Append(delta);
            if (!stable) res.Text.Append($"(screen was still changing after {ms} ms)\n");
            Kit.AppendObservation(c, res, post, observe);
        }
        desk.NoteActive();
        return res;
    }

    // ---- status ------------------------------------------------------------

    private static ToolResult IdentityTool(ToolCtx c)
    {
        var id = c.Desk.Identity;
        string? name = c.Str("name");
        if (name != null && string.IsNullOrWhiteSpace(name)) throw new ToolError("name must not be empty.");
        Color? color = null;
        if (c.Str("color") is { Length: > 0 } cs)
        {
            if (!Identity.TryParse(cs, out var parsed))
                throw new ToolError($"Unknown colour \"{cs}\". Use one of {string.Join(", ", Identity.Palette.Keys)}, or #RRGGBB.");
            color = parsed;
        }
        bool changed = name != null || color != null;
        if (changed) id.Set(name, color);
        return ToolResult.Of($"{(changed ? "OK " : "")}you are {Txt.Q(id.Name, 30)} in {id.ColorName} ({id.Hex}): your pointer and target reticle on screen, " +
            $"your entries in the Argus panel{(id.NameChosen ? " and your browser tab group" : "")} show it." +
            (id.NameChosen ? "" : " Your tab group is called \"Argus\" until you pick a name.") + "\n");
    }

    private static ToolResult Status(ToolCtx c)
    {
        var desk = c.Desk;
        var cfg = desk.Cfg;
        var sb = new StringBuilder();
        sb.Append($"argus {McpServer.Version} — client {c.Server.ClientName}\n");
        sb.Append($"you: {Txt.Q(c.Desk.Identity.Name, 30)} in {c.Desk.Identity.ColorName} (identity changes it)\n");
        sb.Append($"mode: {(cfg.ReadOnlyMode ? "observe (read-only)" : "full control")}; config: {cfg.SourcePath}\n");
        sb.Append("administrator windows: ").Append(Elevation.WeAreElevated || AdminBroker.Active ? "allowed" : cfg.Guard.AdminWindows.Equals("off", StringComparison.OrdinalIgnoreCase) ? "off (guard.admin_windows)" : "input blocked until the user allows it (window action=allow_admin)").Append('\n');
        sb.Append($"emergency stop: {(desk.Guard.Halted ? "HALTED — only the user can resume" : "armed")} ({cfg.Guard.KillSwitch}{(desk.Guard.HotkeyActive ? "" : ", NOT REGISTERED")}{(cfg.Guard.QuickStop.Equals("off", StringComparison.OrdinalIgnoreCase) ? "" : $"; quick stop: {cfg.Guard.QuickStop}")})");
        sb.Append($"; yields to user input: {(cfg.Guard.YieldToUser && desk.Guard.HooksActive ? "yes" : "no")}\n");
        sb.Append($"policy: apps deny [{string.Join(", ", cfg.Apps.Deny)}], allow [{string.Join(", ", cfg.Apps.Allow)}]; shell {(cfg.Shell.Enabled ? "on" : "off")}; files {(cfg.Files.Enabled ? "on" : "off")}; reserved keys [{string.Join(", ", cfg.Keys.Deny)}]\n");
        var mons = WinMgr.Monitors();
        for (int i = 0; i < mons.Count; i++) sb.Append($"monitor {i + 1}: {mons[i].bounds.Width}x{mons[i].bounds.Height} @{mons[i].bounds.X},{mons[i].bounds.Y}{(mons[i].primary ? " primary" : "")}\n");
        var cur = InputDriver.CursorPos();
        sb.Append($"cursor: {cur.X},{cur.Y} (screen px)\n");
        var fg = desk.Wins.Foreground();
        desk.NoteActive(fg);
        sb.Append("active: ").Append(fg == null ? (WinMgr.SecureDesktopActive() ? "none — secure desktop (UAC / lock screen) is showing" : "none") : fg.Describe()).Append('\n');
        var shot = desk.Cap.LastShot;
        if (shot != null) sb.Append($"latest screenshot: {shot.Id} {shot.Width}x{shot.Height}, scale {shot.Scale:0.###}, screen origin {shot.Screen.X},{shot.Screen.Y}\n");
        var hub = ExtensionHub.Instance;
        hub?.Refresh();
        sb.Append("browser extension: ").Append(hub == null ? "link off (config browser.extension)"
            : hub.Connected ? $"connected — {hub.BrowserName}; browser(…) works in your tabs"
            : hub.AnyConnectedButSwitchedOff ? "installed but switched off in the browser (its popup)"
            : BridgeRegistry.RegisteredExe() == null ? "not set up (the browser bridge is not registered: run install.cmd, or argus --register-browser); browser(…) uses the agent's own browser"
            : "not connected (no Chrome/Edge with the Argus extension is running); browser(…) uses the agent's own browser").Append('\n');
        sb.Append($"ocr languages: {string.Join(", ", Ocr.Languages())}\n");
        var recent = c.Server.RecentActions();
        if (recent.Length > 0) sb.Append("recent calls:\n  ").Append(string.Join("\n  ", recent)).Append('\n');
        return ToolResult.Of(sb.ToString());
    }
}
