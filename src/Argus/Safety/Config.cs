using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Argus.Core;

namespace Argus.Safety;

/// <summary>
/// Server configuration + access policy. Loaded once from JSON (see README), every field has a safe default.
/// Lookup order: --config path, ARGUS_CONFIG env, argus.config.json next to the exe, %APPDATA%\Argus\config.json.
/// </summary>
public sealed class Config
{
    /// <summary>"full" = observe and act; "observe" = read-only (no input, no shell, no file writes).</summary>
    public string Mode { get; set; } = "full";
    public AppPolicy Apps { get; set; } = new();
    public ShellPolicy Shell { get; set; } = new();
    public FilePolicy Files { get; set; } = new();
    public KeyPolicy Keys { get; set; } = new();
    public GuardConfig Guard { get; set; } = new();
    public AuditConfig Audit { get; set; } = new();
    public RecordingConfig Recording { get; set; } = new();
    public OverlayConfig Overlay { get; set; } = new();
    public BrowserConfig Browser { get; set; } = new();
    public LinksConfig Links { get; set; } = new();
    public ServerConfig Server { get; set; } = new();

    public sealed class ServerConfig
    {
        /// <summary>Exit when the MCP client that started this session disappears, so orphaned servers do not pile up.</summary>
        public bool ExitWithClient { get; set; } = true;
    }

    public sealed class LinksConfig
    {
        /// <summary>Exact absolute executable paths whose advertised argus-links/v1 endpoint may receive writes. Empty denies all writes.</summary>
        public List<string> WriteApps { get; set; } = [];
    }

    public sealed class BrowserConfig
    {
        /// <summary>Edge or Chrome to run for the browser tool (default: Edge, then Chrome).</summary>
        public string? Executable { get; set; }
        /// <summary>The agent browser's own profile folder (default %LOCALAPPDATA%\Argus\browser-profile). Never point this at your everyday profile.</summary>
        public string? Profile { get; set; }
        /// <summary>Uploading local files to web pages: "confirm" (ask the person each time), "allow", or "deny".</summary>
        public string Uploads { get; set; } = "confirm";
        /// <summary>Let the Argus browser extension connect, so the agent can work in the person's own Chrome / Edge tabs.</summary>
        public bool Extension { get; set; } = true;
        /// <summary>Preferred everyday browser for the extension transport: chrome (default), edge, or auto. A session never switches an existing tab to another browser.</summary>
        public string ExtensionBrowser { get; set; } = "chrome";
        /// <summary>Ids of the Argus extension the browser bridge accepts (its native-messaging allowed_origins).</summary>
        public List<string> ExtensionIds { get; set; } = ["dfoocgbldkhfdloamimmdkingidpanpp"];
        /// <summary>Sites the agent may never open or act on, in either browser. Globs on the host ("*bank*"); a pattern with '/' is matched against "host/path".
        /// The default covers banking, payment, password-manager and account pages; set an explicit list (or []) to change it.</summary>
        public List<string> DenySites { get; set; } =
        [
            "*bank*", "*paypal.*", "accounts.google.com*", "passwords.google.com*", "myaccount.google.com*",
            "*1password.*", "*bitwarden.*", "*lastpass.*", "*dashlane.*",
            "login.live.com*", "account.live.com*", "login.microsoftonline.com*",
        ];
        /// <summary>browser action=evaluate runs the agent's JavaScript in a page with the page's own rights (cookies, session):
        /// "confirm" (ask the person each time, showing the script), "allow", or "deny".</summary>
        public string Evaluate { get; set; } = "confirm";
    }
    public ScreenshotConfig Screenshot { get; set; } = new();
    public SettleConfig Settle { get; set; } = new();
    public TreeConfig Tree { get; set; } = new();
    public string? LogDir { get; set; }
    public bool Verbose { get; set; }

    public sealed class AppPolicy
    {
        /// <summary>Process-name globs the agent may touch. "*" = everything not denied.</summary>
        public List<string> Allow { get; set; } = ["*"];
        /// <summary>Process-name globs that are always off limits (credential stores by default).</summary>
        public List<string> Deny { get; set; } = ["keepass*", "1password*", "bitwarden*", "lastpass*", "dashlane*", "keeper*", "credentialuibroker*"];
        /// <summary>Window-title globs that are off limits regardless of process.</summary>
        public List<string> DenyTitles { get; set; } = [];
        /// <summary>Process-name globs where every action needs human confirmation (via MCP elicitation).</summary>
        public List<string> Confirm { get; set; } = [];
    }

    public sealed class ShellPolicy
    {
        public bool Enabled { get; set; } = true;
        /// <summary>Regexes; a matching command is refused outright.</summary>
        public List<string> Deny { get; set; } =
        [
            @"\bformat(\.com)?\s+[a-z]:", @"\bdiskpart\b", @"\bbcdedit\b", @"\bcipher\s+/w",
            @"\bvssadmin\s+delete", @"\breg(\.exe)?\s+delete\s+hk(lm|ey_local_machine)\\(system|sam|security)",
            @"\b(rd|rmdir|del|erase|rm|remove-item)\b[^|;&]*\s[""']?(?:[a-z]:)?[\\/](?:windows|users)?[\\/]?[""']?(?:\s|$)",
        ];
        /// <summary>Regexes; a matching command needs human confirmation (via MCP elicitation).</summary>
        public List<string> Confirm { get; set; } =
        [
            @"\b(shutdown|restart-computer|stop-computer|logoff)\b", @"\bnet\s+user\b", @"\b(rd|rmdir)\b.*\s/s\b", @"\bremove-item\b.*-recurse",
            @"\brm\s+-[a-z]*r", @"\bgit\s+(push\s+.*--force|reset\s+--hard|clean\s+-[a-z]*f)", @"\bschtasks\b.*/create", @"\bset-executionpolicy\b",
        ];
        public int DefaultTimeoutMs { get; set; } = 30_000;
        public int MaxOutputChars { get; set; } = 12_000;
    }

    public sealed class FilePolicy
    {
        public bool Enabled { get; set; } = true;
        /// <summary>Path globs that can never be read or written.</summary>
        public List<string> Deny { get; set; } = [@"*\.ssh\*", @"*\.aws\*", @"*\.gnupg\*", @"*\Login Data*", @"*\Cookies", @"*\config\SAM", @"*.kdbx", @"*\.env", @"*\.env.*"];
        /// <summary>Path globs that are read-only for the agent.</summary>
        public List<string> ReadOnly { get; set; } = [@"C:\Windows\*", @"C:\Program Files\*", @"C:\Program Files (x86)\*"];
    }

    public sealed class KeyPolicy
    {
        /// <summary>Key combos the agent may never send.</summary>
        public List<string> Deny { get; set; } = ["win+l", "ctrl+alt+delete"];
    }

    public sealed class GuardConfig
    {
        /// <summary>Global emergency-stop hotkey. Press to halt every action, press again to resume. Only a human can resume.</summary>
        public string KillSwitch { get; set; } = "ctrl+alt+shift+k";
        /// <summary>
        /// The quick way to stop: "esc esc" = press Esc twice within half a second (physical keys only — the agent's own
        /// Esc presses never count). It only stops; resuming still needs the kill switch or the Resume button. "off" disables it.
        /// </summary>
        public string QuickStop { get; set; } = "esc esc";
        /// <summary>How a confirmation is asked: "auto" (client elicitation, or the on-screen island when the client
        /// cannot show it properly), "elicitation" (only the MCP dialog), "overlay" (only the island's Allow/Deny buttons).</summary>
        public string Approval { get; set; } = "auto";
        /// <summary>How long a confirmation waits for the person before it is denied.</summary>
        public int ApprovalTimeoutMs { get; set; } = 180_000;
        /// <summary>How long a call waits while another Argus session uses the mouse and keyboard, before it answers BUSY.</summary>
        public int InputLockWaitMs { get; set; } = 30_000;
        /// <summary>How far (physical pixels) the person must move the mouse during an action for the agent to yield mid-action. A bump does not count.</summary>
        public int TakeoverMovePx { get; set; } = 40;
        /// <summary>
        /// Windows the agent did not open belong to the person. Closing, minimizing, moving or resizing them, closing
        /// keys (Alt+F4, Ctrl+W…) and their close buttons need: "confirm" (ask the person; refused if the client cannot
        /// ask), "deny" (always refused) or "allow".
        /// </summary>
        public string ForeignWindows { get; set; } = "confirm";
        /// <summary>
        /// Windows that run as administrator: "ask" — the agent may ask for them, and Windows shows its own UAC prompt
        /// (once per session); "off" — it may not even ask.
        /// </summary>
        public string AdminWindows { get; set; } = "ask";
        /// <summary>
        /// Give the person their window back: "agent_windows" — when an agent action took the foreground from one of the
        /// person's windows and left a window the agent opened in front, the focus returns to the person's window once
        /// no tool call has run for return_focus_idle_ms and nobody touched the mouse or keyboard since; "off" — never.
        /// It sends no input: if Windows refuses the switch, the focus stays where it is.
        /// </summary>
        public string ReturnFocus { get; set; } = "agent_windows";
        public int ReturnFocusIdleMs { get; set; } = 20_000;
        /// <summary>Before injecting input, wait for the human to stop typing / moving the mouse.</summary>
        public bool YieldToUser { get; set; } = true;
        public int UserIdleMs { get; set; } = 400;
        public int UserWaitMaxMs { get; set; } = 8000;
        /// <summary>Flag on-screen text that looks like instructions aimed at the model.</summary>
        public bool InjectionScan { get; set; } = true;
        /// <summary>Hard cap on actions per minute (0 = unlimited). A runaway loop hits this, not your desktop.</summary>
        public int MaxActionsPerMinute { get; set; } = 240;
    }

    public sealed class OverlayConfig
    {
        /// <summary>Show this session in the Windows notification area.</summary>
        public bool Tray { get; set; } = true;
        /// <summary>Show that an agent is working: a status badge and a glowing pointer halo. Never appears in screenshots.</summary>
        public bool Enabled { get; set; } = true;
        /// <summary>The status island at the top centre of the screen (state, current activity, Stop button).</summary>
        public bool Badge { get; set; } = true;
        /// <summary>The reticle that marks each click target.</summary>
        public bool Halo { get; set; } = true;
        /// <summary>Move the real pointer to click targets smoothly (≈70–220 ms) instead of teleporting.</summary>
        public bool GlideMouse { get; set; } = true;
        /// <summary>"auto" follows Windows (Settings → Accessibility → Visual effects → Animation effects), or "on" / "off".</summary>
        public string Animations { get; set; } = "auto";
        /// <summary>Draw the agent's own pointer (an arrow with its name, in its colour) where it acts.</summary>
        public bool AgentPointer { get; set; } = true;
        /// <summary>The agent's colour until it picks one with the identity tool: a palette name or #RRGGBB.</summary>
        public string AgentColor { get; set; } = "teal";
        /// <summary>The agent's name until it picks one (default: its client's name, e.g. "Claude Code").</summary>
        public string? AgentName { get; set; }
    }

    public sealed class AuditConfig
    {
        public bool Enabled { get; set; } = true;
        public string? Dir { get; set; }
        /// <summary>
        /// Keep typed text, clipboard and field values out of the audit log (only their length), at any depth (batch
        /// steps too), and store only the first line of each result (the content of clipboard / file / page reads stays out).
        /// </summary>
        public bool RedactText { get; set; } = true;
        /// <summary>Daily journal files older than this are deleted at startup (0 = keep forever).</summary>
        public int RetentionDays { get; set; } = 30;
    }

    public sealed class ScreenshotConfig
    {
        /// <summary>Longest edge of screenshots sent to the model. 1280 ≈ 1.2k tokens for a full 16:9 screen.</summary>
        public int MaxDim { get; set; } = 1280;
        public int JpegQuality { get; set; } = 72;
    }

    public sealed class SettleConfig
    {        /// <summary>Upper bound for waiting until the UI stops changing after an action.</summary>
        public int MaxMs { get; set; } = 1500;
        public int PollMs { get; set; } = 60;
    }

    public sealed class TreeConfig
    {
        public int MaxLines { get; set; } = 160;
        public int TimeoutMs { get; set; } = 4000;
        public int DeltaMaxLines { get; set; } = 24;
    }

    [JsonIgnore] public string SourcePath { get; private set; } = "(defaults)";
    [JsonIgnore] public bool ReadOnlyMode => Mode.Equals("observe", StringComparison.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static Config Load(string? explicitPath)
    {
        // A path that was explicitly requested must exist: silently falling back to permissive defaults would drop the whole policy.
        foreach (var requested in new[] { explicitPath, Environment.GetEnvironmentVariable("ARGUS_CONFIG") })
            if (!string.IsNullOrWhiteSpace(requested) && !File.Exists(requested))
                throw new InvalidOperationException($"Config file {requested} was requested but does not exist. Nothing was started.");
        var candidates = new[]
        {
            explicitPath,
            Environment.GetEnvironmentVariable("ARGUS_CONFIG"),
            Path.Combine(AppContext.BaseDirectory, "argus.config.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Argus", "config.json"),
        };
        Config cfg = new();
        foreach (var path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            try
            {
                cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), JsonOpts) ?? new Config();
                cfg.SourcePath = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                // A broken policy file must not silently degrade to "allow everything".
                throw new InvalidOperationException($"Config file {path} is invalid: {ex.Message}");
            }
            break;
        }
        // Env overrides for the two switches people flip most.
        var mode = Environment.GetEnvironmentVariable("ARGUS_MODE");
        if (!string.IsNullOrWhiteSpace(mode)) cfg.Mode = mode;
        // A typo must never silently grant full access: only these two values mean anything.
        cfg.Mode = (cfg.Mode ?? "").Trim().ToLowerInvariant();
        if (cfg.Mode is not ("full" or "observe"))
            throw new InvalidOperationException($"Config mode must be \"full\" or \"observe\", not \"{cfg.Mode}\". Nothing was started.");
        if (Environment.GetEnvironmentVariable("ARGUS_SHELL") is "0" or "false") cfg.Shell.Enabled = false;
        if (Environment.GetEnvironmentVariable("ARGUS_VERBOSE") is "1" or "true") cfg.Verbose = true;
        cfg.Compile();
        return cfg;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    private List<Regex> _shellDeny = [], _shellConfirm = [];

    private void Compile()
    {
        static List<Regex> Rx(List<string> src) => src.Select(s => new Regex(s, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))).ToList();
        _shellDeny = Rx(Shell.Deny);
        _shellConfirm = Rx(Shell.Confirm);
    }

    // ---- policy decisions -------------------------------------------------

    public void RequireWritable(string what)
    {
        if (ReadOnlyMode) throw ToolError.Refused($"Refused: server is in observe (read-only) mode, so '{what}' is disabled. Only a human can change this (config mode=full).");
    }

    /// <summary>Throws when the given process / window is outside the policy.</summary>
    public void CheckApp(string process, string title)
    {
        var p = process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? process[..^4] : process;
        if (Apps.Deny.Any(g => Txt.Wild(g, p)))
            throw ToolError.Refused($"Refused by policy: application '{process}' is on the deny list. Do not try to work around this; tell the user.");
        if (Apps.DenyTitles.Any(g => Txt.Wild(g, title)))
            throw ToolError.Refused("Refused by policy: this window's title is on the deny list. Do not try to work around this; tell the user.");
        if (!Apps.Allow.Any(g => Txt.Wild(g, p)))
            throw ToolError.Refused($"Refused by policy: application '{process}' is not on the allow list ({string.Join(", ", Apps.Allow)}).");
    }

    public bool AppNeedsConfirm(string process)
    {
        var p = process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? process[..^4] : process;
        return Apps.Confirm.Any(g => Txt.Wild(g, p));
    }

    public enum Verdict { Allow, Confirm, Deny }

    public Verdict CheckShell(string command)
    {
        if (_shellDeny.Any(r => SafeMatch(r, command))) return Verdict.Deny;
        if (_shellConfirm.Any(r => SafeMatch(r, command))) return Verdict.Confirm;
        return Verdict.Allow;
    }

    private static bool SafeMatch(Regex r, string s)
    {
        try { return r.IsMatch(s); } catch (RegexMatchTimeoutException) { return true; } // fail closed
    }

    public void CheckPath(string fullPath, bool write)
    {
        if (!Files.Enabled) throw ToolError.Refused("Refused: the file tool is disabled by policy.");
        if (Files.Deny.Any(g => Txt.Wild(g, fullPath)))
            throw ToolError.Refused($"Refused by policy: path '{fullPath}' is protected (secrets). Do not try another route to it; tell the user.");
        if (write && Files.ReadOnly.Any(g => Txt.Wild(g, fullPath)))
            throw ToolError.Refused($"Refused by policy: path '{fullPath}' is read-only for the agent.");
    }
}
