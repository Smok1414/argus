using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Mcp;
using Argus.Safety;
using Microsoft.Win32;

namespace Argus.Tools;

/// <summary>
/// `argus doctor`: the self-check to run when "it does not work". Looks at this install, this PC, the browser bridge and the
/// MCP clients, prints one finding per line (with a "do this" hint when something is off) and exits with
/// 0 (all good), 1 (warnings) or 2 (problems). Read-only, except that `--fix` re-registers the browser bridge for this exe.
/// </summary>
internal static class Doctor
{
    private const string Usage =
        "argus doctor [--json] [--fix]\n" +
        "  Checks this install and this PC, and says what to do when something is wrong.\n" +
        "  --json   machine-readable report on stdout\n" +
        "  --fix    apply the safe fixes (re-register the browser bridge for this exe)\n" +
        "  Exit code: 0 all good, 1 warnings, 2 problems.";

    private static readonly JsonSerializerOptions JsonOut = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions JsonIn = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    private const string GroupArgus = "Argus";
    private const string GroupSystem = "System";
    private const string GroupBrowser = "Browser";
    private const string GroupClients = "Clients";
    private const string GroupSafety = "Safety and data";

    // ---- model ------------------------------------------------------------------------------------------------

    private enum Level { Ok, Info, Warn, Fail }

    private sealed class Check
    {
        public required string Group { get; init; }
        public required string Id { get; init; }
        public required string Name { get; init; }
        public Level Level { get; set; } = Level.Ok;
        public string Finding { get; set; } = "";
        /// <summary>One line: what to do about it.</summary>
        public string? Hint { get; set; }
        /// <summary>`argus doctor --fix` would repair this.</summary>
        public bool Fixable { get; set; }
        /// <summary>`--fix` repaired this just now.</summary>
        public bool Fixed { get; set; }
        public List<string> Details { get; } = [];
        public JsonObject? Data { get; set; }

        public void Raise(Level level) { if (level > Level) Level = level; }
    }

    private sealed record Browser(string Name, string Exe, string? Version)
    {
        public int Major => int.TryParse(Version?.Split('.')[0], out var m) ? m : 0;
    }

    private sealed class Ctx(Config cfg, bool fix, string? explicitConfig, string? loadError)
    {
        public Config Cfg { get; } = cfg;
        public bool Fix { get; } = fix;
        public string? ExplicitConfig { get; } = explicitConfig;
        public string? LoadError { get; } = loadError;
        public string Exe { get; } = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "argus.exe");
        public string InstalledDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Argus");
        public string InstalledExe => Path.Combine(InstalledDir, "argus.exe");
        public bool IsInstalled => SamePath(Exe, InstalledExe);
        public bool HostedByDotnet => Path.GetFileNameWithoutExtension(Exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        /// <summary>The exe to recommend registering: this one when installed, else the installed copy, else this one.</summary>
        public string PreferredExe => IsInstalled || !File.Exists(InstalledExe) ? Exe : InstalledExe;

        // Filled by the checks, in display order.
        public List<Browser> Browsers { get; set; } = [];
        public bool BridgeRegistered { get; set; }
        public int[]? BridgePids { get; set; }
    }

    private sealed record Options(bool Json, bool Fix, bool Help, string? ConfigPath);

    // ---- entry points -----------------------------------------------------------------------------------------

    /// <summary>Entry point that survives a broken config file: it loads the config itself and reports a failure as a finding.</summary>
    public static int Run(string? configPath, string[] args)
    {
        var o = Parse(args, allowConfig: true, out var error);
        if (o == null) return UsageError(error);
        configPath = o.ConfigPath ?? configPath;
        Config cfg;
        string? loadError = null;
        try { cfg = Config.Load(configPath); }
        catch (Exception e) { cfg = new Config(); loadError = e.Message; }
        return Execute(cfg, o, configPath, loadError);
    }

    /// <summary>Entry point for an already loaded config. Flags: --json, --fix.</summary>
    public static int Run(Config cfg, string[] args)
    {
        var o = Parse(args, allowConfig: false, out var error);
        if (o == null) return UsageError(error);
        return Execute(cfg, o, null, null);
    }

    private static Options? Parse(string[] args, bool allowConfig, out string? error)
    {
        bool json = false, fix = false, help = false;
        string? config = null;
        error = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json": json = true; break;
                case "--fix": fix = true; break;
                case "--help" or "-h" or "/?": help = true; break;
                case "--config" when allowConfig && i + 1 < args.Length: config = args[++i]; break;
                case "--config": error = "--config belongs before the command: argus --config <path> doctor"; return null;
                default: error = $"unknown option '{args[i]}'"; return null;
            }
        }
        return new Options(json, fix, help, config);
    }

    private static int UsageError(string? error)
    {
        Console.Error.WriteLine("argus doctor: " + error);
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private static int Execute(Config cfg, Options o, string? explicitConfig, string? loadError)
    {
        if (o.Help) { Console.Out.WriteLine(Usage); return 0; }

        var x = new Ctx(cfg, o.Fix, explicitConfig, loadError);
        var checks = Collect(x);
        int fails = checks.Count(c => c.Level == Level.Fail), warns = checks.Count(c => c.Level == Level.Warn);
        int exit = fails > 0 ? 2 : warns > 0 ? 1 : 0;
        var next = NextSteps(checks);

        bool redirected = Console.IsOutputRedirected;
        Encoding? previous = null;
        TextWriter w;
        if (redirected)
        {
            // A file or a pipe gets UTF-8 whatever the console code page says; the marks and arrows survive.
            w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
        }
        else
        {
            try { previous = Console.OutputEncoding; Console.OutputEncoding = new UTF8Encoding(false); }
            catch { previous = null; }
            w = Console.Out;
        }

        try
        {
            if (o.Json) RenderJson(w, x, checks, exit, next);
            else
            {
                bool color = !redirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
                int width = 0;
                if (!redirected) { try { width = Console.WindowWidth - 1; } catch { width = 0; } }
                RenderText(new Printer(w, color), width, x, checks, fails, warns, next);
            }
        }
        finally
        {
            try { w.Flush(); } catch { /* the reader went away */ }
            // The code page is console-wide and outlives this process: put it back.
            if (previous != null) { try { Console.OutputEncoding = previous; } catch { } }
        }
        return exit;
    }

    // ---- the checks -------------------------------------------------------------------------------------------

    private static List<Check> Collect(Ctx x)
    {
        var list = new List<Check>();

        void Add(string group, string id, string name, Action<Check> fill)
        {
            var c = new Check { Group = group, Id = id, Name = name };
            try { fill(c); }
            catch (Exception e)
            {
                // A doctor must never crash: a check that cannot run says so.
                c.Level = Level.Warn;
                c.Finding = "could not be checked: " + Brief(e.Message);
                c.Hint = null;
                c.Fixable = false;
                c.Fixed = false;
                c.Details.Clear();
            }
            list.Add(c);
        }

        Add(GroupArgus, "version", "Version", c => CheckVersion(x, c));
        Add(GroupArgus, "config", "Config", c => CheckConfig(x, c));
        Add(GroupArgus, "mode", "Mode", c => CheckMode(x, c));

        Add(GroupSystem, "windows", "Windows", CheckWindows);
        Add(GroupSystem, "display", "Display", CheckDisplay);
        Add(GroupSystem, "rights", "Rights", CheckRights);
        Add(GroupSystem, "ocr", "OCR", CheckOcr);

        Add(GroupBrowser, "browsers", "Browsers", c => CheckBrowsers(x, c));
        if (x.Cfg.Browser.Extension)
        {
            Add(GroupBrowser, "bridge", "Bridge", c => CheckBridge(x, c));
            Add(GroupBrowser, "extension", "Extension", c => CheckExtension(x, c));
            Add(GroupBrowser, "live_bridges", "Live bridges", c => CheckLiveBridges(x, c));
        }
        else
        {
            Add(GroupBrowser, "extension", "Extension", c =>
            {
                c.Level = Level.Info;
                c.Finding = "switched off in the config (browser.extension is false)";
                c.Hint = "Set browser.extension to true to let the agent work in your own Chrome / Edge tabs.";
            });
        }

        Add(GroupClients, "claude_code", "Claude Code", c => CheckClaude(x, c));
        Add(GroupClients, "opencode", "opencode", c => CheckOpencode(x, c));
        Add(GroupClients, "processes", "Other Argus", c => CheckProcesses(x, c));
        Add(GroupClients, "http_service", "HTTP daemon", c => CheckHttpService(x, c));

        Add(GroupSafety, "journal", "Journal", c => CheckJournal(x, c));
        Add(GroupSafety, "log", "Log", c => CheckLog(x, c));
        Add(GroupSafety, "redaction", "Redaction", c => CheckRedaction(x, c));
        Add(GroupSafety, "kill_switch", "Kill switch", c => CheckKillSwitch(x, c));
        Add(GroupSafety, "quick_stop", "Quick stop", c => CheckQuickStop(x, c));
        return list;
    }

    // 1. Version and exe

    private static void CheckVersion(Ctx x, Check c)
    {
        string kind = x.IsInstalled ? "the installed copy"
            : x.HostedByDotnet ? "running through dotnet (development)"
            : IsDevBuildPath(x.Exe) ? "development build, not the installed copy"
            : "a copy outside the install folder, not the installed one";
        c.Finding = $"{McpServer.Version} · {kind}";
        c.Level = x.IsInstalled ? Level.Ok : Level.Info;
        c.Data = new JsonObject
        {
            ["version"] = McpServer.Version,
            ["exe"] = x.Exe,
            ["installed"] = x.IsInstalled,
            ["installed_exe"] = x.InstalledExe,
        };
        if (!x.IsInstalled)
        {
            c.Details.Add(File.Exists(x.InstalledExe)
                ? $"installed copy: {FileVer(x.InstalledExe) ?? "unknown version"} at {x.InstalledExe}"
                : $"no installed copy yet ({x.InstalledExe}); install.ps1 puts one there");
        }
    }

    private static bool IsDevBuildPath(string exe)
    {
        var p = exe.Replace('/', '\\');
        return p.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase)
            || p.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase) || p.Contains(@"\publish\", StringComparison.OrdinalIgnoreCase);
    }

    // 2. Config and mode

    private static void CheckConfig(Ctx x, Check c)
    {
        if (x.LoadError != null)
        {
            c.Level = Level.Fail;
            c.Finding = "invalid: " + Brief(x.LoadError, 200);
            c.Hint = "Fix the file (JSON syntax, snake_case names) or remove it; `argus --print-config` shows what is read.";
            return;
        }

        string source = x.Cfg.SourcePath;
        bool defaults = source == "(defaults)";
        c.Finding = defaults ? "defaults (no config file found)" : source;
        c.Data = new JsonObject { ["source"] = defaults ? null : source };
        if (defaults)
        {
            c.Details.Add("looked for: --config, ARGUS_CONFIG, " + Path.Combine(AppContext.BaseDirectory, "argus.config.json")
                + ", " + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Argus", "config.json"));
        }

        string? env = Environment.GetEnvironmentVariable("ARGUS_CONFIG");
        if (!string.IsNullOrWhiteSpace(x.ExplicitConfig) && !File.Exists(x.ExplicitConfig))
        {
            c.Level = Level.Warn;
            c.Finding += $" · the --config file does not exist: {x.ExplicitConfig}";
            c.Hint = "Check the path after --config.";
        }
        else if (!string.IsNullOrWhiteSpace(env) && !File.Exists(env))
        {
            c.Level = Level.Warn;
            c.Finding += $" · ARGUS_CONFIG points to a missing file ({env}), so it is ignored";
            c.Hint = "Fix or clear the ARGUS_CONFIG environment variable.";
        }
    }

    private static void CheckMode(Ctx x, Check c)
    {
        var cfg = x.Cfg;
        string mode = (cfg.Mode ?? "").Trim();
        bool envMode = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ARGUS_MODE"));
        bool envShell = Environment.GetEnvironmentVariable("ARGUS_SHELL") is "0" or "false";
        string shell = cfg.Shell.Enabled ? "shell on" : "shell off" + (envShell ? " (ARGUS_SHELL)" : "");
        c.Data = new JsonObject { ["mode"] = mode, ["shell"] = cfg.Shell.Enabled };

        if (cfg.ReadOnlyMode)
        {
            c.Level = Level.Warn;
            c.Finding = $"observe{(envMode ? " (from ARGUS_MODE)" : "")}: read-only, the agent can look but not click, type or run commands · {shell}";
            c.Hint = envMode
                ? "Unset the ARGUS_MODE environment variable (or set it to full) to let the agent act."
                : "Set \"mode\": \"full\" in the config to let the agent act (leave it if read-only is what you want).";
        }
        else if (mode.Equals("full", StringComparison.OrdinalIgnoreCase))
        {
            c.Finding = $"full (observe and act) · {shell}";
        }
        else
        {
            c.Level = Level.Warn;
            c.Finding = $"unknown mode \"{mode}\", treated as full · {shell}";
            c.Hint = "Use \"full\" or \"observe\" for mode in the config.";
        }
        if (!cfg.Shell.Enabled) c.Raise(Level.Info);
    }

    // 3. Windows, display, rights

    private static void CheckWindows(Check c)
    {
        var v = Environment.OSVersion.Version;
        const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        string? display = Registry.GetValue(key, "DisplayVersion", null) as string;
        object? ubr = Registry.GetValue(key, "UBR", null);
        string product = v.Build >= 22000 ? "Windows 11" : "Windows 10";
        c.Finding = $"{product}{(string.IsNullOrWhiteSpace(display) ? "" : " " + display)} · build {v.Build}{(ubr is int u ? "." + u : "")}";
        c.Data = new JsonObject { ["major"] = v.Major, ["build"] = v.Build, ["display_version"] = display };
        if (v.Major < 10 || v.Build < 19041)
        {
            c.Level = Level.Fail;
            c.Finding += " · Argus needs build 19041 (Windows 10 version 2004) or newer";
            c.Hint = "Update Windows (Settings > Windows Update).";
        }
    }

    private static void CheckDisplay(Check c)
    {
        var mons = DisplayApi.List();
        c.Data = new JsonObject { ["count"] = mons.Count };
        if (mons.Count == 0)
        {
            c.Level = Level.Fail;
            c.Finding = "no display found";
            c.Hint = "Argus needs a signed-in desktop session: run it in your own session, not from a service or an SSH login.";
            return;
        }
        string Fmt(DisplayApi.Mon m) => $"{m.Width}x{m.Height} @{m.ScalePercent}%{(m.Primary ? " primary" : "")}";
        c.Finding = $"{mons.Count} {(mons.Count == 1 ? "monitor" : "monitors")} · {string.Join(", ", mons.Select(Fmt))}";
        if (mons.Count > 1)
        {
            foreach (var m in mons)
                c.Details.Add($"{m.Device}  {m.Width}x{m.Height} at {m.X},{m.Y}, scale {m.ScalePercent}%{(m.Primary ? ", primary" : "")}");
        }
    }

    private static void CheckRights(Check c)
    {
        bool elevated = Elevation.WeAreElevated;
        c.Data = new JsonObject { ["elevated"] = elevated };
        c.Finding = elevated
            ? "elevated (administrator): can drive elevated windows too"
            : "normal user rights · windows running as administrator can be driven only after you allow it in the Windows prompt (window action=allow_admin)";
    }

    // 4. OCR

    private static void CheckOcr(Check c)
    {
        var langs = Ocr.Languages();
        c.Data = new JsonObject { ["languages"] = Arr(langs) };
        if (langs.Length == 0)
        {
            c.Level = Level.Warn;
            c.Finding = "no OCR language installed: reading text from images, canvases and games will not work";
            c.Hint = "Settings > Time & language > Language & region > add a language (OCR comes with it).";
            return;
        }
        c.Finding = string.Join(", ", langs);
    }

    // 5. Browsers

    /// <summary>
    /// Values of browser.extension_browser, matched against the brand the extension reports
    /// (navigator.userAgentData.brands). Other Chromium browsers find the bridge through the Chrome registration:
    /// Chromium's launch_context_win.cc reads SOFTWARE\Chromium\NativeMessagingHosts, then
    /// SOFTWARE\Google\Chrome\NativeMessagingHosts, and Brave does not patch it.
    /// </summary>
    private static readonly string[] ExtensionBrowsers = ["auto", "chrome", "edge", "brave", "opera", "opera gx", "vivaldi"];

    private static void CheckBrowsers(Ctx x, Check c)
    {
        var chrome = FindBrowser("Chrome", "chrome.exe", true, @"Google\Chrome\Application\chrome.exe");
        var edge = FindBrowser("Edge", "msedge.exe", true, @"Microsoft\Edge\Application\msedge.exe");
        // Per-user installs go to %LOCALAPPDATA%, per-machine ones to Program Files. Opera and Opera GX share an exe
        // name, so App Paths cannot tell them apart.
        var brave = FindBrowser("Brave", "brave.exe", true, @"BraveSoftware\Brave-Browser\Application\brave.exe");
        var vivaldi = FindBrowser("Vivaldi", "vivaldi.exe", true, @"Vivaldi\Application\vivaldi.exe");
        var opera = FindBrowser("Opera", "opera.exe", false, @"Programs\Opera\opera.exe", @"Opera\opera.exe");
        var operaGx = FindBrowser("Opera GX", "opera.exe", false, @"Programs\Opera GX\opera.exe", @"Opera GX\opera.exe");
        x.Browsers = new[] { chrome, edge, brave, vivaldi, opera, operaGx }.Where(b => b != null).Select(b => b!).ToList();
        string preferred = x.Cfg.Browser.ExtensionBrowser.Trim().ToLowerInvariant();
        c.Data = new JsonObject
        {
            ["chrome"] = chrome?.Version, ["chrome_exe"] = chrome?.Exe,
            ["edge"] = edge?.Version, ["edge_exe"] = edge?.Exe,
            ["brave_exe"] = brave?.Exe, ["vivaldi_exe"] = vivaldi?.Exe, ["opera_exe"] = opera?.Exe, ["opera_gx_exe"] = operaGx?.Exe,
            ["extension_browser"] = preferred,
        };

        if (chrome == null && edge == null)
        {
            // The agent's own browser (in="agent") is started as Edge or Chrome only.
            c.Level = Level.Warn;
            c.Finding = "neither Chrome nor Edge found" + (x.Browsers.Count > 0 ? $" ({string.Join(", ", x.Browsers.Select(b => b.Name))} found)" : "");
            c.Hint = "Install Edge or Chrome: the agent's own browser needs one.";
        }
        else c.Finding = string.Join(" · ", x.Browsers.Select(b => $"{b.Name} {b.Version ?? "(version unknown)"}"));
        foreach (var b in x.Browsers) c.Details.Add($"{b.Name}: {b.Exe}");
        foreach (var missing in new[] { ("Chrome", chrome), ("Edge", edge) }.Where(t => t.Item2 == null))
            c.Details.Add($"{missing.Item1}: not found");

        if (x.Cfg.Browser.Extension && preferred.Length > 0)
        {
            if (!ExtensionBrowsers.Contains(preferred))
            {
                c.Raise(Level.Warn);
                c.Finding += $" · browser.extension_browser \"{preferred}\" matches no supported browser";
                c.Hint ??= $"Set browser.extension_browser to one of: {string.Join(", ", ExtensionBrowsers)}. Firefox is not supported (no debugger API for extensions).";
            }
            else if (preferred == "vivaldi")
            {
                c.Raise(Level.Warn);
                c.Finding += " · Vivaldi reports itself as Chrome or Chromium by default, so \"vivaldi\" may match nothing";
                c.Hint ??= "Use \"auto\" (or \"chrome\"), or name Vivaldi in its Settings > Network > User-Agent Brand Masking.";
            }
            else if (preferred != "auto" && !x.Browsers.Any(b => b.Name.Contains(preferred, StringComparison.OrdinalIgnoreCase)))
            {
                c.Raise(Level.Warn);
                c.Finding += $" · browser.extension_browser is \"{preferred}\", which was not found in the usual places";
                c.Hint ??= "Install that browser, or set browser.extension_browser to the browser that has the Argus extension (or \"auto\").";
            }
        }

        string? configured = x.Cfg.Browser.Executable;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured)) c.Details.Add($"browser.executable: {configured}");
            else
            {
                c.Level = Level.Warn;
                c.Finding += " · browser.executable points to a missing file";
                c.Details.Add($"browser.executable: {configured} (missing)");
                c.Hint = "Fix browser.executable in the config, or remove it to use Edge / Chrome automatically.";
            }
        }
    }

    private static Browser? FindBrowser(string name, string exeName, bool appPaths, params string[] relatives)
    {
        var candidates = new List<string>();
        foreach (var hive in appPaths ? new[] { Registry.CurrentUser, Registry.LocalMachine } : [])
        {
            try
            {
                using var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName);
                if (k?.GetValue("") is string p && p.Trim('"').Length > 0) candidates.Add(p.Trim('"'));
            }
            catch { /* not readable: fall through to the usual folders */ }
        }
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData })
        {
            var dir = Environment.GetFolderPath(root);
            if (dir.Length > 0) candidates.AddRange(relatives.Select(r => Path.Combine(dir, r)));
        }
        var found = candidates.FirstOrDefault(File.Exists);
        return found == null ? null : new Browser(name, found, FileVer(found));
    }

    // 6. Browser bridge

    private enum BridgeState { Ok, Missing, ManifestGone, ManifestUnreadable, ExeGone, Elsewhere, Origins }

    private sealed record BridgeRow(string Browser, BridgeState State, string? Exe, string? Manifest, string[] MissingIds);

    private static BridgeRow[] ReadBridges(Ctx x) =>
    [
        ReadBridge(x, "Chrome", @"Software\Google\Chrome\NativeMessagingHosts\" + BridgeRegistry.HostName),
        ReadBridge(x, "Edge", @"Software\Microsoft\Edge\NativeMessagingHosts\" + BridgeRegistry.HostName),
    ];

    private static BridgeRow ReadBridge(Ctx x, string browser, string keyPath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath);
        if (key?.GetValue("") is not string manifest || manifest.Length == 0) return new(browser, BridgeState.Missing, null, null, []);
        if (!File.Exists(manifest)) return new(browser, BridgeState.ManifestGone, null, manifest, []);

        string? exe;
        var missingIds = new List<string>();
        try
        {
            using var doc = ParseFile(manifest);
            exe = TryGet(doc.RootElement, "path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (TryGet(doc.RootElement, "allowed_origins", out var ao) && ao.ValueKind == JsonValueKind.Array)
            {
                foreach (var o in ao.EnumerateArray())
                    if (o.ValueKind == JsonValueKind.String) origins.Add(o.GetString()!);
            }
            foreach (var id in x.Cfg.Browser.ExtensionIds)
                if (!origins.Contains($"chrome-extension://{id}/")) missingIds.Add(id);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(browser, BridgeState.ManifestUnreadable, null, manifest, []);
        }

        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return new(browser, BridgeState.ExeGone, exe, manifest, []);
        if (!SamePath(exe, x.Exe)) return new(browser, BridgeState.Elsewhere, exe, manifest, []);
        if (missingIds.Count > 0) return new(browser, BridgeState.Origins, exe, manifest, [.. missingIds]);
        return new(browser, BridgeState.Ok, exe, manifest, []);
    }

    private static string Describe(BridgeRow[] rows)
    {
        static string One(BridgeRow r) => r.State switch
        {
            BridgeState.Ok => "this exe",
            BridgeState.Missing => "not registered",
            BridgeState.ManifestGone => "its manifest file is gone",
            BridgeState.ManifestUnreadable => "its manifest is unreadable",
            BridgeState.ExeGone => "points to a file that no longer exists",
            BridgeState.Elsewhere => "starts another copy of Argus",
            BridgeState.Origins => "manifest does not allow extension id " + string.Join(", ", r.MissingIds),
            _ => "unknown",
        };
        if (rows.Select(r => r.State).Distinct().Count() == 1)
            return $"{string.Join(" and ", rows.Select(r => r.Browser))}: {One(rows[0])}";
        return string.Join(" · ", rows.Select(r => $"{r.Browser}: {One(r)}"));
    }

    private static void CheckBridge(Ctx x, Check c)
    {
        var rows = ReadBridges(x);
        x.BridgeRegistered = rows.Any(r => r.State != BridgeState.Missing);
        bool none = rows.All(r => r.State == BridgeState.Missing);
        // One browser registered, the other (installed) not: install.ps1 registers both, so somebody removed one.
        // Brave, Opera and Vivaldi read the Chrome registration, so it is needed when any of them is installed.
        bool partial = !none && rows.Any(r => r.State == BridgeState.Missing && x.Browsers.Any(b => b.Name == r.Browser || (r.Browser == "Chrome" && b.Name != "Edge")));
        bool broken = rows.Any(r => r.State is BridgeState.ManifestGone or BridgeState.ManifestUnreadable or BridgeState.ExeGone or BridgeState.Origins);
        bool elsewhere = rows.Any(r => r.State == BridgeState.Elsewhere);
        // Re-pointing the bridge from one existing copy to another is only automatic when this is the installed copy.
        bool needsFix = none || partial || broken || (elsewhere && x.IsInstalled);
        string before = Describe(rows);

        var data = new JsonObject();
        foreach (var r in rows) data[r.Browser.ToLowerInvariant()] = r.State.ToString();
        data["this_exe"] = x.Exe;
        c.Data = data;

        if (needsFix && x.Fix)
        {
            if (x.HostedByDotnet)
            {
                c.Level = Level.Fail;
                c.Finding = before + " · cannot register from a process hosted by dotnet";
                c.Hint = "Run the built argus.exe (not `dotnet argus.dll`) with: doctor --fix";
                return;
            }
            try { BridgeRegistry.Register(x.Exe, x.Cfg.Browser.ExtensionIds); }
            catch (Exception e)
            {
                c.Level = Level.Fail;
                c.Finding = "could not register this exe: " + Brief(e.Message);
                c.Hint = "Run `argus --register-browser` to see the error.";
                return;
            }
            var after = ReadBridges(x);
            x.BridgeRegistered = true;
            if (after.All(r => r.State == BridgeState.Ok))
            {
                c.Fixed = true;
                c.Finding = $"fixed: registered this exe for Chrome and Edge (was: {before})";
                c.Details.Add(BridgeRegistry.ManifestPath);
                c.Details.Add("Restart the browser (or reload the extension) so it starts the new bridge.");
            }
            else
            {
                c.Level = Level.Warn;
                c.Finding = "registered, but it still looks wrong: " + Describe(after);
                c.Hint = "Run `argus --register-browser` and check for errors.";
            }
            return;
        }

        c.Finding = before;
        foreach (var r in rows)
        {
            if (r.Exe != null) c.Details.Add($"{r.Browser} starts {r.Exe}");
            else if (r.Manifest != null) c.Details.Add($"{r.Browser} manifest: {r.Manifest}");
        }
        foreach (var b in x.Browsers.Where(b => b.Name is not ("Chrome" or "Edge")))
            c.Details.Add($"{b.Name} uses the Chrome registration");
        if (needsFix)
        {
            c.Level = Level.Warn;
            c.Fixable = true;
            c.Hint = "Run: argus doctor --fix (registers this exe as the browser bridge for Chrome and Edge).";
        }
        else if (elsewhere)
        {
            c.Level = Level.Warn;
            c.Hint = "To switch the bridge to this copy, run: argus --register-browser (or ignore this if the other copy is the one you use).";
        }
    }

    // 7. Extension folder

    private static void CheckExtension(Ctx x, Check c)
    {
        var folders = new[] { Path.Combine(x.InstalledDir, "extension"), Path.Combine(AppContext.BaseDirectory, "extension") }
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string? folder = folders.FirstOrDefault(f => File.Exists(Path.Combine(f, "manifest.json")));
        if (folder == null)
        {
            c.Level = x.BridgeRegistered ? Level.Warn : Level.Info;
            c.Finding = $"folder not found next to the installed exe ({folders[0]})";
            c.Hint = x.BridgeRegistered
                ? "Run install.ps1 (it copies the folder), then in chrome://extensions switch on Developer mode and Load unpacked."
                : "Optional (your own browser tabs): run install.ps1 (it copies the folder), then load it in chrome://extensions with Developer mode > Load unpacked.";
            return;
        }

        using var doc = ParseFile(Path.Combine(folder, "manifest.json"));
        string? version = TryGet(doc.RootElement, "version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int minMajor = TryGet(doc.RootElement, "minimum_chrome_version", out var mv) && mv.ValueKind == JsonValueKind.String
            && int.TryParse(mv.GetString()?.Split('.')[0], out var mm) ? mm : 0;
        c.Details.Add(folder);
        c.Data = new JsonObject { ["folder"] = folder, ["version"] = version, ["argus_version"] = McpServer.Version };

        bool parsed = TryVer(version, out var folderVer) & TryVer(McpServer.Version, out var argusVer);
        bool same = parsed ? folderVer == argusVer : string.Equals(version, McpServer.Version, StringComparison.OrdinalIgnoreCase);
        if (same)
        {
            c.Finding = $"{version} (matches Argus)";
        }
        else
        {
            c.Level = Level.Warn;
            c.Finding = $"folder is {version ?? "unversioned"}, Argus is {McpServer.Version}";
            c.Hint = parsed && folderVer < argusVer
                ? "Run install.ps1 to refresh the folder, then press Reload on the extension card in chrome://extensions."
                : "Press Reload on the extension card in chrome://extensions so the browser picks up this version.";
        }

        // Only Chrome and Edge number their releases like Chromium; Opera and Vivaldi have their own version numbers.
        var tooOld = x.Browsers.Where(b => b.Name is "Chrome" or "Edge" && minMajor > 0 && b.Major > 0 && b.Major < minMajor).ToList();
        if (tooOld.Count > 0)
        {
            c.Level = Level.Warn;
            c.Finding += $" · {string.Join(", ", tooOld.Select(b => $"{b.Name} {b.Major}"))} is older than the extension's minimum ({minMajor})";
            c.Hint ??= "Update the browser.";
        }
    }

    // 8. Live bridges

    private static void CheckLiveBridges(Ctx x, Check c)
    {
        int[] pids;
        try
        {
            pids = Directory.GetFiles(@"\\.\pipe\")
                .Select(Path.GetFileName)
                .Where(n => n != null && n.StartsWith(NativeHost.PipePrefix, StringComparison.Ordinal))
                .Select(n => int.TryParse(n![NativeHost.PipePrefix.Length..], out var pid) ? pid : 0)
                .OrderBy(p => p)
                .ToArray();
        }
        catch (Exception e)
        {
            c.Level = Level.Info;
            c.Finding = "could not list the named pipes: " + Brief(e.Message);
            return;
        }
        x.BridgePids = pids;
        c.Data = new JsonObject { ["count"] = pids.Length, ["pids"] = Arr(pids) };
        if (pids.Length == 0)
        {
            c.Level = Level.Info;
            c.Finding = "none: no browser with the Argus extension is running (or its switch is off)";
            c.Hint = "Open Chrome / Edge with the Argus extension loaded and switched on (its popup has an on/off switch).";
            return;
        }
        c.Finding = $"{pids.Length} running (pid {string.Join(", ", pids)})";
    }

    // 9. MCP clients

    private sealed record Registration(string Where, string? Command, bool Enabled);

    private sealed record ClientProbe(
        string? Cli, bool AnyConfig, string ConfigName, Registration? Registered, string? ProjectOnly, string? ReadError, string AddHint, string EnableHint);

    private static void CheckClaude(Ctx x, Check c)
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string cfgPath = Path.Combine(userProfile, ".claude.json");
        Registration? user = null;
        var projects = new List<string>();
        string? readError = null;
        bool exists = File.Exists(cfgPath);
        if (exists)
        {
            try
            {
                using var doc = ParseFile(cfgPath);
                var root = doc.RootElement;
                if (TryGet(root, "mcpServers", out var servers) && TryGet(servers, "argus", out var entry))
                    user = new Registration("user scope", CommandOf(entry), true);
                if (TryGet(root, "projects", out var all) && all.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in all.EnumerateObject())
                        if (TryGet(p.Value, "mcpServers", out var ps) && TryGet(ps, "argus", out _)) projects.Add(p.Name);
                }
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                readError = Brief(e.Message, 100);
            }
        }
        string? projectOnly = projects.Count == 0 ? null : projects.Count == 1 ? $"one project ({projects[0]})" : $"{projects.Count} projects";
        ReportClient(c, new ClientProbe(OnPath("claude"), exists, ".claude.json", user, projectOnly, readError,
            $"Run: claude mcp add argus --scope user -- \"{x.PreferredExe}\"", "Re-register it: claude mcp add argus --scope user -- \"" + x.PreferredExe + "\""));
    }

    private static void CheckOpencode(Ctx x, Check c)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new List<string>
        {
            Path.Combine(profile, ".config", "opencode"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "opencode"),
        };
        if (Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg) dirs.Add(Path.Combine(xdg, "opencode"));
        var files = dirs.Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(d => new[] { Path.Combine(d, "opencode.json"), Path.Combine(d, "opencode.jsonc") })
            .Where(File.Exists).ToList();

        Registration? found = null;
        string? readError = null;
        foreach (var file in files)
        {
            try
            {
                using var doc = ParseFile(file);
                if (TryGet(doc.RootElement, "mcp", out var mcp) && TryGet(mcp, "argus", out var entry))
                {
                    bool enabled = !(TryGet(entry, "enabled", out var en) && en.ValueKind == JsonValueKind.False);
                    found = new Registration("global config", CommandOf(entry), enabled);
                    break;
                }
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                readError = $"{Path.GetFileName(file)}: {Brief(e.Message, 100)}";
            }
        }
        ReportClient(c, new ClientProbe(OnPath("opencode"), files.Count > 0, "opencode.json", found, null, found == null ? readError : null,
            $"Run: opencode mcp add argus --global -- \"{x.PreferredExe}\" (or install.ps1)",
            files.Count > 0 ? $"Set \"enabled\": true for argus in {files[0]}" : "Re-register it with install.ps1"));
    }

    private static void ReportClient(Check c, ClientProbe p)
    {
        string path = p.Cli != null ? "on PATH" : "not on PATH";
        c.Data = new JsonObject { ["on_path"] = p.Cli != null, ["cli"] = p.Cli, ["registered"] = p.Registered != null };
        if (p.Cli != null) c.Details.Add(p.Cli);

        if (p.Registered is { } r)
        {
            string text = $"{path} · argus registered ({r.Where})";
            if (!r.Enabled)
            {
                c.Level = Level.Warn;
                text += ", but switched off";
                c.Hint = p.EnableHint;
            }
            else if (!string.IsNullOrWhiteSpace(r.Command))
            {
                c.Details.Add("starts " + r.Command);
                if (LooksLikePath(r.Command) && !File.Exists(Environment.ExpandEnvironmentVariables(r.Command)))
                {
                    c.Level = Level.Warn;
                    text += ", but the file it starts is gone";
                    c.Hint = p.AddHint;
                }
            }
            c.Finding = text;
            return;
        }
        if (p.ReadError != null)
        {
            c.Level = Level.Info;
            c.Finding = $"{path} · registration unknown (could not read {p.ConfigName}: {p.ReadError})";
            return;
        }
        if (p.ProjectOnly != null)
        {
            c.Level = Level.Warn;
            c.Finding = $"{path} · argus is registered only for {p.ProjectOnly}, not user-wide";
            c.Hint = p.AddHint;
            return;
        }
        if (p.Cli != null)
        {
            c.Level = Level.Warn;
            c.Finding = "on PATH · argus is not registered";
            c.Hint = p.AddHint;
            return;
        }
        c.Level = Level.Info;
        c.Finding = p.AnyConfig ? "not on PATH · argus is not registered" : "not installed";
    }

    private static string? CommandOf(JsonElement entry)
    {
        if (!TryGet(entry, "command", out var cmd)) return null;
        if (cmd.ValueKind == JsonValueKind.String) return cmd.GetString();
        if (cmd.ValueKind == JsonValueKind.Array)
        {
            foreach (var first in cmd.EnumerateArray()) return first.ValueKind == JsonValueKind.String ? first.GetString() : null;
        }
        return null;
    }

    private static bool LooksLikePath(string command) => command.IndexOfAny(new[] { '\\', '/', ':' }) >= 0;

    /// <summary>Looks a command up the way cmd.exe would (PATH x PATHEXT) without running anything.</summary>
    private static string? OnPath(string name)
    {
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = raw.Trim('"');
            if (dir.Length == 0) continue;
            foreach (var ext in exts)
            {
                try
                {
                    var candidate = Path.Combine(dir, name + ext);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { /* a malformed PATH entry */ }
            }
        }
        return null;
    }

    // 10. Other Argus processes

    private static void CheckProcesses(Ctx x, Check c)
    {
        var all = Process.GetProcessesByName("argus");
        try
        {
            int self = Environment.ProcessId;
            var others = all.Where(p => p.Id != self).OrderBy(p => p.Id).ToList();
            var bridgePids = x.BridgePids;
            c.Data = new JsonObject { ["count"] = others.Count, ["pids"] = Arr(others.Select(p => p.Id)) };
            if (others.Count == 0)
            {
                c.Finding = "no other Argus process is running";
                return;
            }

            // The command line is not available without WMI; a bridge is recognisable by the pipe it owns.
            int bridges = bridgePids == null ? 0 : others.Count(p => bridgePids.Contains(p.Id));
            c.Finding = bridgePids == null
                ? $"{Count(others.Count, "other process", "other processes")} running"
                : $"{Count(others.Count, "other process", "other processes")} running: {Count(bridges, "browser bridge", "browser bridges")}, {Count(others.Count - bridges, "server", "servers")}";
            foreach (var p in others.Take(8))
            {
                string role = bridgePids == null ? "" : bridgePids.Contains(p.Id) ? "bridge" : "server";
                string started = "", exe = "";
                try { started = p.StartTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); } catch { }
                try { exe = p.MainModule?.FileName ?? ""; } catch { }
                c.Details.Add(string.Join("  ", new[] { $"pid {p.Id}", role, started, exe }.Where(s => s.Length > 0)));
            }
            if (others.Count > 8) c.Details.Add($"... and {others.Count - 8} more");
        }
        finally
        {
            foreach (var p in all) p.Dispose();
        }
    }

    // 10b. The logon task that runs argus --http (argus install-service)

    private static void CheckHttpService(Ctx x, Check c)
    {
        var t = HttpService.Query();
        if (t == null)
        {
            c.Level = Level.Info;
            c.Finding = "not installed (optional)";
            c.Hint = "`argus install-service` starts Argus over HTTP at every sign-in, for clients that cannot start a process.";
            return;
        }
        bool listening = false;
        try
        {
            using var probe = new System.Net.Sockets.TcpClient();
            listening = probe.ConnectAsync(System.Net.IPAddress.Loopback, t.Port).Wait(500) && probe.Connected;
        }
        catch { listening = false; }
        bool? tokenPrivate = HttpToken.IsPrivate(t.TokenFile);
        c.Data = new JsonObject
        {
            ["task"] = t.Name, ["command"] = t.Command, ["arguments"] = t.Arguments, ["enabled"] = t.Enabled,
            ["running"] = t.Running, ["port"] = t.Port, ["listening"] = listening,
            ["token_file"] = t.TokenFile, ["token_private"] = tokenPrivate,
        };
        c.Details.Add($"Scheduled Task \"{t.Name}\" runs \"{t.Command}\" {t.Arguments}");
        c.Details.Add($"token file: {t.TokenFile}" + tokenPrivate switch
        {
            null => " (not created yet; the daemon creates it)",
            true => " (only your account can open it)",
            false => " (other accounts can open it)",
        });

        if (!File.Exists(t.Command))
        {
            c.Level = Level.Fail;
            c.Finding = "the task starts an argus.exe that no longer exists";
            c.Hint = $"Run `\"{x.PreferredExe}\" install-service` again, or `argus uninstall-service`.";
            return;
        }
        if (tokenPrivate == false)
        {
            c.Level = Level.Warn;
            c.Finding = "the HTTP token file can be opened by other accounts";
            c.Hint = "Delete the token file; the daemon creates a new private one on its next start.";
            return;
        }
        if (!t.Enabled)
        {
            c.Level = Level.Warn;
            c.Finding = "installed but the task is disabled";
            c.Hint = "Enable it in Task Scheduler, or run `argus install-service` again.";
            return;
        }
        if (!SamePath(t.Command, x.PreferredExe))
        {
            c.Raise(Level.Warn);
            c.Hint = $"The task starts a different argus.exe; run `\"{x.PreferredExe}\" install-service` to point it at this one.";
        }
        c.Finding = t.Running && listening ? $"running, listening on 127.0.0.1:{t.Port}"
            : listening ? $"installed; something is listening on 127.0.0.1:{t.Port} but the task is not running"
            : $"installed, not running (starts at the next sign-in; now: schtasks /Run /TN \"{t.Name}\")";
        if (!t.Running && listening) c.Raise(Level.Warn);
    }

    // 11. Journal, log, redaction

    private static void CheckJournal(Ctx x, Check c)
    {
        var a = x.Cfg.Audit;
        string dir = a.Dir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "audit");
        c.Data = new JsonObject { ["enabled"] = a.Enabled, ["dir"] = dir, ["retention_days"] = a.RetentionDays };
        if (!a.Enabled)
        {
            c.Level = Level.Warn;
            c.Finding = "off: nothing the agent does is recorded";
            c.Hint = "Set audit.enabled to true in the config to keep a journal (`argus report` reads it).";
            return;
        }
        if (!Directory.Exists(dir))
        {
            c.Level = Level.Info;
            c.Finding = "no journal yet (it starts with the first action)";
            c.Details.Add(dir);
            return;
        }
        var files = new DirectoryInfo(dir).EnumerateFiles("*.jsonl").ToList();
        long total = files.Sum(f => f.Length);
        var newest = files.OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
        string keep = a.RetentionDays > 0 ? $"kept {a.RetentionDays} days" : "kept forever";
        c.Finding = newest == null
            ? $"empty · {keep}"
            : $"{Count(files.Count, "day file", "day files")}, {Size(total)} · newest {newest.LastWriteTime:yyyy-MM-dd HH:mm} ({Ago(newest.LastWriteTime)}) · {keep}";
        c.Details.Add(dir);
        c.Data["files"] = files.Count;
        c.Data["bytes"] = total;
    }

    private static void CheckLog(Ctx x, Check c)
    {
        string dir = x.Cfg.LogDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "logs");
        string file = Path.Combine(dir, "argus.log");
        c.Data = new JsonObject { ["file"] = file };
        if (!File.Exists(file))
        {
            c.Level = Level.Info;
            c.Finding = "no log yet";
            c.Details.Add(file);
            return;
        }
        var info = new FileInfo(file);
        c.Finding = $"{Size(info.Length)} · updated {info.LastWriteTime:yyyy-MM-dd HH:mm} ({Ago(info.LastWriteTime)})";
        c.Details.Add(file);
        c.Data["bytes"] = info.Length;

        var error = LastError(file);
        if (error is { } e)
        {
            c.Details.Add($"last error {e.When:yyyy-MM-dd HH:mm}: {e.Text}");
            c.Data["last_error"] = e.Text;
            if (DateTime.Now - e.When < TimeSpan.FromHours(24))
            {
                c.Level = Level.Warn;
                c.Finding += $" · error {Ago(e.When)}";
                c.Hint = $"Open the log and look for the lines marked ERR: {file}";
            }
        }
    }

    private static (DateTime When, string Text)? LastError(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int take = (int)Math.Min(fs.Length, 256 * 1024);
            if (take == 0) return null;
            fs.Seek(-take, SeekOrigin.End);
            var buf = new byte[take];
            int read = 0;
            while (read < take)
            {
                int n = fs.Read(buf, read, take - read);
                if (n <= 0) break;
                read += n;
            }
            // Lines look like "yyyy-MM-dd HH:mm:ss.fff ERR message".
            var lines = Encoding.UTF8.GetString(buf, 0, read).Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.Length < 28 || line[23] != ' ' || line[27] != ' ' || line.Substring(24, 3) != "ERR") continue;
                if (!DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp)) continue;
                return (stamp, Brief(line[28..], 140));
            }
        }
        catch { /* an unreadable log is not worth failing the doctor over */ }
        return null;
    }

    private static void CheckRedaction(Ctx x, Check c)
    {
        var a = x.Cfg.Audit;
        c.Data = new JsonObject { ["redact_text"] = a.RedactText };
        if (!a.Enabled)
        {
            c.Finding = "not applicable: the journal is off";
        }
        else if (a.RedactText)
        {
            c.Finding = "on: typed text, clipboard and field values stay out of the journal (only their length)";
        }
        else
        {
            c.Level = Level.Warn;
            c.Finding = "off: typed text, clipboard and field values are written to the journal in clear";
            c.Hint = "Set audit.redact_text to true in the config.";
        }
    }

    // 12. Kill switch and quick stop

    private static void CheckKillSwitch(Ctx x, Check c)
    {
        string combo = x.Cfg.Guard.KillSwitch ?? "";
        c.Data = new JsonObject { ["kill_switch"] = combo };
        if (!KeyMap.TryParseHotkey(combo, out uint mods, out _))
        {
            c.Level = Level.Fail;
            c.Finding = $"\"{combo}\" is not a valid hotkey: the global stop key cannot be armed";
            c.Hint = "Set guard.kill_switch in the config to something like \"ctrl+alt+shift+k\".";
        }
        else if (mods == 0)
        {
            c.Level = Level.Warn;
            c.Finding = $"{combo} · has no modifier key, so it would fire while you type";
            c.Hint = "Add ctrl, alt or shift to guard.kill_switch in the config.";
        }
        else
        {
            c.Finding = $"{combo} · press once to stop everything, again to resume";
        }
    }

    private static void CheckQuickStop(Ctx x, Check c)
    {
        string value = (x.Cfg.Guard.QuickStop ?? "").Trim();
        c.Data = new JsonObject { ["quick_stop"] = value };
        if (value.Equals("esc esc", StringComparison.OrdinalIgnoreCase))
        {
            c.Finding = "Esc twice within half a second (physical keys only)";
        }
        else if (value.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            c.Level = Level.Info;
            c.Finding = "off: only the kill switch and the Stop button stop the agent";
        }
        else
        {
            c.Level = Level.Warn;
            c.Finding = $"\"{value}\" is not understood, so quick stop is off";
            c.Hint = "Use \"esc esc\" or \"off\" for guard.quick_stop in the config.";
        }
    }

    // ---- verdict ----------------------------------------------------------------------------------------------

    /// <summary>The two most useful hints: problems before warnings, and what `--fix` can repair first.</summary>
    private static List<string> NextSteps(List<Check> checks) =>
        checks.Where(c => c.Level >= Level.Warn && !string.IsNullOrEmpty(c.Hint))
            .OrderByDescending(c => c.Level)
            .ThenByDescending(c => c.Fixable)
            .Select(c => c.Hint!)
            .Distinct()
            .Take(2)
            .ToList();

    // ---- output -----------------------------------------------------------------------------------------------

    private sealed class Printer(TextWriter writer, bool color)
    {
        public void Write(string text, ConsoleColor? c = null)
        {
            if (color && c is { } col)
            {
                Console.ForegroundColor = col;
                try { writer.Write(text); writer.Flush(); }
                finally { Console.ResetColor(); }
            }
            else writer.Write(text);
        }

        public void Line(string text = "", ConsoleColor? c = null)
        {
            Write(text, c);
            writer.WriteLine();
        }
    }

    private static string Mark(Level l) => l switch { Level.Ok => "✓", Level.Info => "·", Level.Warn => "!", _ => "✗" };

    private static ConsoleColor LevelColor(Level l) => l switch
    {
        Level.Ok => ConsoleColor.Green,
        Level.Info => ConsoleColor.DarkGray,
        Level.Warn => ConsoleColor.Yellow,
        _ => ConsoleColor.Red,
    };

    private static void RenderText(Printer p, int width, Ctx x, List<Check> checks, int fails, int warns, List<string> next)
    {
        int nameWidth = Math.Max(8, checks.Max(c => c.Name.Length));
        int indent = 2 + 1 + 2 + nameWidth + 2;
        string pad = new(' ', indent);

        // Wrapped text with a hanging indent; width 0 means "do not wrap".
        void Block(string prefix, string text, ConsoleColor? color)
        {
            int room = width <= 0 ? 0 : Math.Max(30, width - indent - prefix.Length);
            bool firstLine = true;
            foreach (var line in Wrap(text, room))
            {
                p.Line(pad + (firstLine ? prefix : new string(' ', prefix.Length)) + line, color);
                firstLine = false;
            }
        }

        p.Line($"Argus doctor {McpServer.Version}", ConsoleColor.Cyan);
        p.Line(x.Exe, ConsoleColor.DarkGray);

        string? group = null;
        foreach (var c in checks)
        {
            if (c.Group != group)
            {
                group = c.Group;
                p.Line();
                p.Line(group, ConsoleColor.DarkCyan);
            }

            p.Write("  ");
            p.Write(Mark(c.Level), LevelColor(c.Level));
            p.Write("  " + c.Name.PadRight(nameWidth) + "  ");
            ConsoleColor? findingColor = c.Fixed ? ConsoleColor.Green
                : c.Level >= Level.Warn ? LevelColor(c.Level)
                : (ConsoleColor?)null;
            int room = width <= 0 ? 0 : Math.Max(30, width - indent);
            bool firstLine = true;
            foreach (var line in Wrap(c.Finding, room))
            {
                p.Line(firstLine ? line : pad + line, findingColor);
                firstLine = false;
            }
            foreach (var d in c.Details) Block("", d, ConsoleColor.DarkGray);
            if (!string.IsNullOrEmpty(c.Hint)) Block("→ ", c.Hint, ConsoleColor.Cyan);
        }

        int fixes = checks.Count(c => c.Fixed);
        string applied = fixes > 0 ? $" ({Count(fixes, "fix", "fixes")} applied)" : "";
        p.Line();
        p.Write("Verdict: ", ConsoleColor.DarkGray);
        if (fails > 0)
            p.Line($"{Count(fails, "problem", "problems")}{(warns > 0 ? $" and {Count(warns, "warning", "warnings")}" : "")} — Argus will not work properly until the ✗ items are fixed.{applied}", ConsoleColor.Red);
        else if (warns > 0)
            p.Line($"{Count(warns, "warning", "warnings")} — Argus should work, but look at the ! items.{applied}", ConsoleColor.Yellow);
        else
            p.Line($"all good — Argus is ready to use.{applied}", ConsoleColor.Green);

        if (next.Count > 0)
        {
            p.Line("Next:", ConsoleColor.DarkGray);
            for (int i = 0; i < next.Count; i++) p.Line($"  {i + 1}. {next[i]}", ConsoleColor.Cyan);
        }
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        if (width <= 0 || text.Length <= width)
        {
            yield return text;
            yield break;
        }
        var line = new StringBuilder();
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width)
            {
                yield return line.ToString();
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) yield return line.ToString();
    }

    private static void RenderJson(TextWriter w, Ctx x, List<Check> checks, int exit, List<string> next)
    {
        var items = new JsonArray();
        foreach (var c in checks)
        {
            items.Add(new JsonObject
            {
                ["id"] = c.Id,
                ["group"] = c.Group,
                ["name"] = c.Name,
                ["status"] = c.Level.ToString().ToLowerInvariant(),
                ["finding"] = c.Finding,
                ["hint"] = c.Hint,
                ["details"] = Arr(c.Details),
                ["fixable"] = c.Fixable,
                ["fixed"] = c.Fixed,
                ["data"] = c.Data,
            });
        }
        var root = new JsonObject
        {
            ["argus"] = McpServer.Version,
            ["exe"] = x.Exe,
            ["installed"] = x.IsInstalled,
            ["verdict"] = exit == 0 ? "ok" : exit == 1 ? "warnings" : "problems",
            ["exit_code"] = exit,
            ["fixes_applied"] = checks.Count(c => c.Fixed),
            ["checks"] = items,
            ["next_steps"] = Arr(next),
        };
        w.WriteLine(root.ToJsonString(JsonOut));
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static JsonArray Arr<T>(IEnumerable<T> values)
    {
        var a = new JsonArray();
        foreach (var v in values) a.Add(v);
        return a;
    }

    private static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    private static string Brief(string? text, int max = 160)
    {
        if (string.IsNullOrWhiteSpace(text)) return "unknown error";
        var line = text.Trim().Split('\n', '\r')[0].Trim();
        return line.Length > max ? line[..(max - 1)] + "…" : line;
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };

    private static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} h ago";
        if (d.TotalDays < 60) return $"{(int)d.TotalDays} d ago";
        return t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>The product version of an exe (build metadata after '+' dropped), or null when it cannot be read.</summary>
    private static string? FileVer(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var v = string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion : info.ProductVersion;
            return string.IsNullOrWhiteSpace(v) ? null : v.Split('+')[0].Trim();
        }
        catch { return null; }
    }

    /// <summary>"2.0.0-rc.1" → 2.0.0.0: only the numeric core is compared.</summary>
    private static bool TryVer(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var core = new string(text.Trim().TrimStart('v', 'V').TakeWhile(ch => char.IsDigit(ch) || ch == '.').ToArray());
        var parts = core.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        var n = new int[4];
        for (int i = 0; i < Math.Min(4, parts.Length); i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i])) return false;
        version = new Version(n[0], n[1], n[2], n[3]);
        return true;
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        return false;
    }

    /// <summary>Parses a JSON(C) file that another program may be writing right now; never throws for a BOM or comments.</summary>
    private static JsonDocument ParseFile(string path)
    {
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var ms = new MemoryStream())
        {
            fs.CopyTo(ms);
            bytes = ms.ToArray();
        }
        int skip = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return JsonDocument.Parse(bytes.AsMemory(skip), JsonIn);
    }

    // ---- display ----------------------------------------------------------------------------------------------

    private static class DisplayApi
    {
        public sealed record Mon(string Device, int X, int Y, int Width, int Height, int ScalePercent, bool Primary);

        private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MonitorInfo
        {
            public int Size;
            public Rect Monitor;
            public Rect Work;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        }

        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

        /// <summary>Every monitor with its pixel size and scale; the primary first, then left to right.</summary>
        public static List<Mon> List()
        {
            var list = new List<Mon>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(monitor, ref info)) return true;
                uint dpi = 96;
                try { if (GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var dx, out _) == 0 && dx > 0) dpi = dx; }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { /* pre-8.1: 100% */ }
                list.Add(new Mon(info.Device ?? "", info.Monitor.Left, info.Monitor.Top, info.Monitor.Right - info.Monitor.Left,
                    info.Monitor.Bottom - info.Monitor.Top, (int)Math.Round(dpi * 100.0 / 96.0), (info.Flags & 1) != 0));
                return true;
            }, IntPtr.Zero);
            return list.OrderByDescending(m => m.Primary).ThenBy(m => m.X).ToList();
        }
    }
}
