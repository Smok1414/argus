using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Argus.Safety;

namespace Argus.Tools;

/// <summary>
/// `argus report`: what did the agent do while I was away? Turns the audit journal into one self-contained HTML page:
/// a summary, collapsible session timelines, a failure digest with jump links, local filters, and recorded frames
/// linked by explicit action IDs. Journal strings are untrusted and escaped; sensitive arguments are never rendered verbatim.
/// </summary>
internal static class Report
{
    private const int MaxStepsPerSession = 2000;
    private const int SessionGapMinutes = 15;
    private const int MaxFramesEmbedded = 120;
    private const long MaxFrameBytes = 1024 * 1024;
    private const long FrameBudgetBytes = 24 * 1024 * 1024;
    private const string PendingText = "awaiting human confirmation";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] ClientColors = ["#2dd4bf", "#60a5fa", "#c084fc", "#f472b6", "#fbbf24", "#a3e635", "#fb923c", "#94a3b8"];
    private static readonly HashSet<string> SafeWords = new(StringComparer.Ordinal)
    {
        "open", "close", "launch", "list", "read", "write", "append", "mkdir", "delete", "copy", "move", "info", "exists",
        "click", "type", "select", "navigate", "back", "forward", "reload", "tabs", "elements", "screenshot", "wait", "dialog",
        "upload", "downloads", "diagnostics", "scroll", "drag", "hover", "key", "get", "set", "status", "reset", "invoke",
        "toggle", "expand", "collapse", "set_value", "focus", "scroll_into_view", "text", "ocr", "tree", "table", "minimize",
        "maximize", "restore", "resize", "start", "stop", "problems", "all", "auto", "mouse", "physical", "uia", "keys",
        "paste", "unicode", "left", "right", "middle", "none", "down", "up", "delta", "agent", "yours", "load", "element",
        "gone", "url", "change", "download", "appears", "window", "window_gone", "clipboard", "batch", "shell", "file", "app", "browser", "see", "find",
    };

    private enum Outcome { Ok, Failed, Pending }

    private sealed record Entry(DateTimeOffset Ts, string Client, string Tool, JsonElement Args, bool Ok, long Ms, string Result, string? Event,
        string? SessionId, string? ActionId)
    {
        public bool IsCall => Event == null;

        /// <summary>The journal stamps a call when it finishes, so it began Ms earlier.</summary>
        public DateTimeOffset Start => Ts - TimeSpan.FromMilliseconds(Ms);

        /// <summary>A call parked on a human approval is journalled as not-ok, but nothing failed.</summary>
        public Outcome Status => Ok ? Outcome.Ok :
            (Result.Trim().Equals(PendingText, StringComparison.OrdinalIgnoreCase) ||
             Result.EndsWith(" · awaiting approval", StringComparison.OrdinalIgnoreCase)) ? Outcome.Pending : Outcome.Failed;
    }

    private sealed class Step(Entry e, int id)
    {
        public Entry E { get; } = e;
        public int Id { get; } = id;
        public string? Thumb { get; set; }
        public int MaskedWindows { get; set; }
    }

    private sealed class Session
    {
        public int Id;
        public string? SessionId;
        public string Client = "";
        public DateTimeOffset Start, End;
        public List<Entry> Calls = [];
        public List<Entry> Marks = [];
        public List<Step> Steps = [];
        public int FailedCount => Calls.Count(c => c.Status == Outcome.Failed);
        public int PendingCount => Calls.Count(c => c.Status == Outcome.Pending);
        public int ExecutedCount => Calls.Count - PendingCount;
    }

    private sealed record ErrKind(string Label, string Hint, int Order);
    private sealed record ToolStat(string Tool, int Calls, int Failed, long TotalMs);
    private sealed record ClientStat(string Client, int Sessions, int Calls, int Failed, TimeSpan Worked);
    private sealed record FrameStats(int Matched, int Embedded);
    private sealed record View(string Period, string? Hours, bool MultiDay, bool MultiClient, bool FailuresOnly, int TotalSessions, int Unreadable, FrameStats Frames);

    private static readonly ErrKind Busy = new("BUSY", "Another Argus session was using the mouse and keyboard, so nothing was done.", 0);
    private static readonly ErrKind Halted = new("HALTED", "The person pressed the emergency stop; input stayed blocked until they resumed.", 1);
    private static readonly ErrKind Expectation = new("EXPECTATION NOT MET", "The action ran, but the outcome the agent expected did not show up.", 2);
    private static readonly ErrKind Refused = new("Refused by policy", "Blocked by the safety policy: a deny list, a protected path or a reserved key.", 3);
    private static readonly ErrKind Declined = new("Declined", "The person declined the action, left it unanswered, or could not be asked.", 4);
    private static readonly ErrKind Foreground = new("Could not bring a window to the foreground", "Windows refused to raise the window, often because of a modal dialog.", 5);
    private static readonly ErrKind PersonActive = new("Person was at the keyboard", "The person was using the mouse or keyboard, so the agent held back.", 6);
    private static readonly ErrKind Crash = new("Unexpected error", "A tool failed unexpectedly; the desktop state may have changed.", 7);
    private static readonly ErrKind Other = new("Other", "Errors that do not match a known group.", 8);

    // ---- entry point ---------------------------------------------------------------------------------------------

    public static int Run(Config cfg, string[] args)
    {
        string dir = cfg.Audit.Dir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "audit");
        int days = 1;
        string? date = null, outPath = null, client = null;
        bool open = true, failuresOnly = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--date" when i + 1 < args.Length: date = args[++i]; break;
                case "--days" when i + 1 < args.Length: days = Math.Clamp(int.TryParse(args[++i], out var d) ? d : 1, 1, 366); break;
                case "--out" when i + 1 < args.Length: outPath = args[++i]; break;
                case "--no-open": open = false; break;
                case "--client" when i + 1 < args.Length: client = args[++i]; break;
                case "--failures": failuresOnly = true; break;
            }
        }
        if (!Directory.Exists(dir)) { Console.Error.WriteLine($"No audit journal yet ({dir})."); return 1; }

        string[] files = date != null
            ? [Path.Combine(dir, date + ".jsonl")]
            : Directory.EnumerateFiles(dir, "*.jsonl").OrderByDescending(f => f).Take(days).OrderBy(f => f).ToArray();
        var (entries, unreadable) = ReadJournal(files.Where(File.Exists));
        if (client is { } needle) entries = entries.Where(e => e.Event != null || e.Client.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!entries.Any(e => e.IsCall))
        {
            Console.Error.WriteLine("The audit journal has no calls for that period" + (client != null ? $" from \"{client}\"." : "."));
            return 1;
        }

        var events = entries.Where(e => !e.IsCall).OrderBy(e => e.Ts).ToList();
        var sessions = BuildSessions(entries.Where(e => e.IsCall), events, out var orphans);
        if (client != null) orphans = [];
        int totalSessions = sessions.Count;
        if (failuresOnly)
        {
            sessions = sessions.Where(s => s.FailedCount > 0).ToList();
            orphans = [];
            if (sessions.Count == 0) { Console.Error.WriteLine("No failed calls for that period."); return 0; }
        }
        sessions = sessions.OrderByDescending(s => s.Start).ThenByDescending(s => s.Id).ToList();

        int nextId = 0;
        foreach (var s in sessions) s.Steps = SelectSteps(s, ref nextId);
        var frames = AttachFrames(sessions);
        var dayList = sessions.SelectMany(s => s.Calls).Select(c => c.Ts.LocalDateTime.Date).Distinct().OrderBy(d => d).ToList();
        var allCalls = sessions.SelectMany(s => s.Calls).ToList();
        string period = dayList.Count == 1 ? dayList[0].ToString("yyyy-MM-dd", Inv) : $"{dayList[0]:yyyy-MM-dd} to {dayList[^1]:yyyy-MM-dd}";
        string? hours = dayList.Count == 1 ? $"{allCalls.Min(c => c.Start).LocalDateTime:HH:mm} – {allCalls.Max(c => c.Ts).LocalDateTime:HH:mm}" : null;
        var view = new View(period, hours, dayList.Count > 1, sessions.Select(s => s.Client).Distinct().Count() > 1, failuresOnly, totalSessions, unreadable, frames);

        string html = Render(sessions, orphans, events, view);
        outPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "reports", $"argus-report-{DateTime.Now:yyyy-MM-dd-HHmmss}.html");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, html, new UTF8Encoding(false));
        Console.Out.WriteLine(Path.GetFullPath(outPath));
        if (open) { try { Process.Start(new ProcessStartInfo(Path.GetFullPath(outPath)) { UseShellExecute = true })?.Dispose(); } catch { } }
        return 0;
    }

    // ---- reading the journal -------------------------------------------------------------------------------------

    private static (List<Entry> Entries, int Unreadable) ReadJournal(IEnumerable<string> files)
    {
        var list = new List<Entry>();
        int unreadable = 0;
        foreach (var file in files)
        {
            try
            {
                // The agent may still be appending: share the file instead of insisting on exclusive access.
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Trim().Length == 0) continue;
                    if (TryParse(line, out var entry)) list.Add(entry); else unreadable++;
                }
            }
            catch (IOException ex) { Console.Error.WriteLine($"Could not read {file}: {ex.Message}"); }
            catch (UnauthorizedAccessException ex) { Console.Error.WriteLine($"Could not read {file}: {ex.Message}"); }
        }
        return (list, unreadable);
    }

    /// <summary>One journal line. A torn line from a crash, or anything that is not a call or an event, is rejected.</summary>
    private static bool TryParse(string line, out Entry entry)
    {
        entry = null!;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return false;
            string S(string key) => r.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            if (!DateTimeOffset.TryParse(S("ts"), Inv, DateTimeStyles.None, out var ts)) return false;
            string ev = S("event");
            string? sessionId = S("session_id") is { Length: > 0 } sid ? sid : null;
            if (ev.Length > 0) { entry = new Entry(ts, "", "", default, true, 0, "", ev, sessionId, null); return true; }
            string tool = S("tool");
            if (tool.Length == 0) return false;
            long ms = r.TryGetProperty("ms", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetDouble(out var duration) && double.IsFinite(duration)
                ? (long)Math.Clamp(duration, 0, 86_400_000) : 0;
            bool ok = !(r.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False);
            var args = r.TryGetProperty("args", out var a) ? a.Clone() : default;
            string? actionId = S("action_id") is { Length: > 0 } aid ? aid : null;
            entry = new Entry(ts, S("client"), tool, args, ok, ms, S("result"), null, sessionId, actionId);
            return true;
        }
        catch (Exception) { return false; }
    }

    // ---- sessions ------------------------------------------------------------------------------------------------

    /// <summary>
    /// A session is one client's run of work. An explicit session ID keeps two processes of the same client apart (older
    /// records have none and are grouped per client); either way, a pause longer than 15 minutes starts a new session, so
    /// a server that stays alive overnight does not count the idle hours as work.
    /// </summary>
    private static List<Session> BuildSessions(IEnumerable<Entry> calls, List<Entry> events, out List<Entry> orphans)
    {
        var sessions = new List<Session>();
        var current = new Dictionary<string, Session>(StringComparer.OrdinalIgnoreCase);
        var identified = new Dictionary<(string Client, string SessionId), Session>();
        foreach (var e in calls.OrderBy(c => c.Ts))
        {
            Session? s;
            if (e.SessionId is { } id)
                identified.TryGetValue((e.Client, id), out s);
            else
                current.TryGetValue(e.Client, out s);
            if (s == null || (e.Start - s.End).TotalMinutes > SessionGapMinutes)
            {
                s = new Session { Id = sessions.Count + 1, SessionId = e.SessionId, Client = e.Client.Length > 0 ? e.Client : "unknown", Start = e.Start, End = e.Ts };
                sessions.Add(s);
                if (e.SessionId is { } explicitId) identified[(e.Client, explicitId)] = s;
                else current[e.Client] = s;
            }
            s.Calls.Add(e);
            if (e.Ts > s.End) s.End = e.Ts;
            if (e.Start < s.Start) s.Start = e.Start;
        }

        // A stop or resume becomes a marker in the sessions that were running at that moment (only those of the same
        // process when the event carries a session ID). One that falls in a pause sticks to the session it interrupted,
        // as long as that ended within the gap; anything else is shown on its own.
        orphans = [];
        var slack = TimeSpan.FromSeconds(2);
        var gap = TimeSpan.FromMinutes(SessionGapMinutes);
        foreach (var ev in events)
        {
            if (ev.Event is not ("halt" or "resume")) continue;
            var candidates = ev.SessionId is { } id ? sessions.Where(c => c.SessionId == id).ToList() : sessions;
            var hit = candidates.Where(c => ev.Ts >= c.Start - slack && ev.Ts <= c.End + slack).ToList();
            if (hit.Count == 0)
            {
                var before = candidates.Where(c => c.End <= ev.Ts && ev.Ts - c.End <= gap).OrderByDescending(c => c.End).FirstOrDefault();
                if (before != null) hit.Add(before);
            }
            if (hit.Count == 0) orphans.Add(ev);
            foreach (var target in hit) target.Marks.Add(ev);
        }
        return sessions;
    }

    /// <summary>At most MaxStepsPerSession steps: failures first, then the earliest of the rest, kept in order.</summary>
    private static List<Step> SelectSteps(Session s, ref int nextId)
    {
        int n = s.Calls.Count;
        var keep = new bool[n];
        int kept = 0;
        for (int i = 0; i < n && kept < MaxStepsPerSession; i++)
            if (s.Calls[i].Status == Outcome.Failed) { keep[i] = true; kept++; }
        for (int i = 0; i < n && kept < MaxStepsPerSession; i++)
            if (!keep[i]) { keep[i] = true; kept++; }
        var steps = new List<Step>(kept);
        for (int i = 0; i < n; i++)
            if (keep[i]) steps.Add(new Step(s.Calls[i], ++nextId));
        return steps;
    }

    // A sidecar is the recorder's commit marker. Neither a filename nor a nearby timestamp proves which action
    // produced a frame, so legacy calls without both IDs never receive a screenshot.
    private sealed record FrameCandidate(DateTimeOffset CapturedAt, string ImagePath, string Tool, int MaskedWindows);

    private static string FrameToolName(string tool)
    {
        if (tool.Length == 0) return "action";
        return new string(tool.Take(32).Select(ch =>
        {
            char c = char.ToLowerInvariant(ch);
            return c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' ? c : '_';
        }).ToArray());
    }

    private static FrameStats AttachFrames(List<Session> sessions)
    {
        var steps = sessions.SelectMany(s => s.Steps)
            .Where(st => st.E.SessionId is { Length: > 0 } && st.E.ActionId is { Length: > 0 } && st.E.Status != Outcome.Pending)
            .ToList();
        if (steps.Count == 0) return new FrameStats(0, 0);

        var keys = steps.Select(st => (st.E.SessionId!, st.E.ActionId!)).ToHashSet();
        var found = new Dictionary<(string, string), FrameCandidate>();
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "frames");
        var days = steps.SelectMany(st =>
        {
            var day = st.E.Ts.LocalDateTime.Date;
            return new[] { day.AddDays(-1), day, day.AddDays(1) };
        }).Distinct();
        foreach (var day in days)
        {
            string folder = Path.Combine(root, day.ToString("yyyy-MM-dd", Inv));
            if (!Directory.Exists(folder)) continue;
            try
            {
                foreach (var sidecar in Directory.EnumerateFiles(folder, "*.json"))
                {
                    var item = ReadFrameSidecar(sidecar);
                    if (item == null || !keys.Contains(item.Value.Key)) continue;
                    if (!found.TryGetValue(item.Value.Key, out var previous) || item.Value.Frame.CapturedAt > previous.CapturedAt)
                        found[item.Value.Key] = item.Value.Frame;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        long used = 0;
        int embedded = 0;
        var paired = steps.Where(st => found.TryGetValue((st.E.SessionId!, st.E.ActionId!), out var candidate)
            && candidate.Tool == FrameToolName(st.E.Tool)).ToList();
        foreach (var st in paired.OrderBy(p => p.E.Status == Outcome.Failed ? 0 : 1).ThenByDescending(p => p.E.Ts))
        {
            if (embedded >= MaxFramesEmbedded || used >= FrameBudgetBytes) break;
            var candidate = found[(st.E.SessionId!, st.E.ActionId!)];
            try
            {
                var info = new FileInfo(candidate.ImagePath);
                if (info.Length < 4 || info.Length > MaxFrameBytes) continue;
                byte[] bytes = File.ReadAllBytes(candidate.ImagePath);
                if (bytes.LongLength != info.Length || bytes[0] != 0xff || bytes[1] != 0xd8 ||
                    bytes[^2] != 0xff || bytes[^1] != 0xd9) continue;
                long encoded = (bytes.LongLength + 2) / 3 * 4;
                if (used + encoded > FrameBudgetBytes) continue;
                st.Thumb = "data:image/jpeg;base64," + Convert.ToBase64String(bytes);
                st.MaskedWindows = candidate.MaskedWindows;
                used += encoded;
                embedded++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new FrameStats(paired.Count, embedded);
    }

    private static ((string, string) Key, FrameCandidate Frame)? ReadFrameSidecar(string sidecar)
    {
        try
        {
            if ((File.GetAttributes(sidecar) & FileAttributes.ReparsePoint) != 0) return null;
            if (new FileInfo(sidecar).Length > 16 * 1024) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(sidecar, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string? S(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int schema) || schema != 1) return null;
            string? session = S("session_id"), action = S("action_id"), image = S("image"), tool = S("tool");
            if (string.IsNullOrEmpty(session) || string.IsNullOrEmpty(action) || string.IsNullOrEmpty(tool) ||
                image != Path.GetFileNameWithoutExtension(sidecar) + ".jpg" ||
                !DateTimeOffset.TryParse(S("captured_at"), Inv, DateTimeStyles.None, out var capturedAt) ||
                !root.TryGetProperty("masked_windows", out var masked) || masked.ValueKind != JsonValueKind.Number || !masked.TryGetInt32(out int maskedWindows) || maskedWindows < 0)
                return null;
            string imagePath = Path.Combine(Path.GetDirectoryName(sidecar)!, image);
            if (!File.Exists(imagePath) || (File.GetAttributes(imagePath) & FileAttributes.ReparsePoint) != 0) return null;
            return ((session, action), new FrameCandidate(capturedAt, imagePath, tool, maskedWindows));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    // ---- classification and wording ------------------------------------------------------------------------------

    private static ErrKind Classify(Entry e)
    {
        string t = e.Result.Trim();
        bool prefixed = t.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase);
        if (t.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) t = t[6..].TrimStart();
        string head = t.Length > 200 ? t[..200] : t;
        if (t.Contains("EXPECTATION NOT MET", StringComparison.OrdinalIgnoreCase)) return Expectation;
        if (t.EndsWith(" · busy", StringComparison.OrdinalIgnoreCase)) return Busy;
        if (t.EndsWith(" · halted", StringComparison.OrdinalIgnoreCase)) return Halted;
        if (t.EndsWith(" · refused by policy", StringComparison.OrdinalIgnoreCase)) return Refused;
        if (t.EndsWith(" · approval declined", StringComparison.OrdinalIgnoreCase)) return Declined;
        if (head.StartsWith("BUSY", StringComparison.Ordinal)) return Busy;
        if (head.StartsWith("HALTED", StringComparison.Ordinal)) return Halted;
        if (head.StartsWith("Refused by policy", StringComparison.OrdinalIgnoreCase)) return Refused;
        if (head.Contains("declined", StringComparison.OrdinalIgnoreCase) || head.Contains("without ticking", StringComparison.OrdinalIgnoreCase)
            || head.Contains("dismissed the approval", StringComparison.OrdinalIgnoreCase) || head.Contains("Nobody answered", StringComparison.OrdinalIgnoreCase)
            || head.Contains("cannot ask the person", StringComparison.OrdinalIgnoreCase) || head.Contains("could not ask the person", StringComparison.OrdinalIgnoreCase)
            || head.Contains("cannot ask them", StringComparison.OrdinalIgnoreCase)) return Declined;
        if (head.StartsWith("Could not bring", StringComparison.OrdinalIgnoreCase)) return Foreground;
        if (head.Contains("actively using the mouse", StringComparison.OrdinalIgnoreCase)) return PersonActive;
        if (head.Contains("failed unexpectedly", StringComparison.OrdinalIgnoreCase)) return Crash;
        // A redacted journal keeps only the first line of a result, which for a missed expectation is the action's own
        // summary; the failure is then only visible as "not ok, but not an error, and the call carried an expect".
        if (!prefixed && e.Args.ValueKind == JsonValueKind.Object && e.Args.TryGetProperty("expect", out var x) && x.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return Expectation;
        return Other;
    }

    private static string Cat(string tool) => tool switch
    {
        "click" or "type" or "key" or "scroll" or "drag" or "element" => "input",
        "see" or "screenshot" or "find" or "wait" => "see",
        "shell" or "file" or "app" or "window" or "clipboard" => "system",
        "browser" => "web",
        "batch" => "batch",
        _ => "other",
    };

    private static readonly string[] MainKeys = ["target", "query", "keys", "url", "command", "path", "name"];
    private static readonly string[] MetaKeys = ["from", "to", "window", "tab", "in", "direction", "amount", "button", "count", "modifiers", "text", "value", "content", "files", "dest", "level", "repeat", "hold_ms", "wait_ms", "timeout_ms", "expect"];
    private static readonly string[] FlagKeys = ["submit", "clear", "reuse", "ocr", "marks", "show"];

    /// <summary>What a call was about, as HTML. Redacted values show as "N chars", never as text.</summary>
    private static string Describe(Entry e)
    {
        var a = e.Args;
        if (a.ValueKind != JsonValueKind.Object) return "";
        var parts = new List<string>();

        if (e.Tool == "batch" && a.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            var names = steps.EnumerateArray()
                .Select(st => st.ValueKind == JsonValueKind.Object && st.TryGetProperty("tool", out var tn) && tn.ValueKind == JsonValueKind.String &&
                    SafeWords.Contains(tn.GetString() ?? "") ? tn.GetString()! : "unrecognized tool")
                .ToList();
            string seq = string.Join(" → ", names.Take(8)) + (names.Count > 8 ? " …" : "");
            parts.Add($"<span class='main'>{names.Count} step{(names.Count == 1 ? "" : "s")}</span> <span class='kv'>{E(seq)}</span>");
        }

        string? verb = ScalarText(a, "action") ?? (e.Tool == "wait" ? ScalarText(a, "until") : null) ?? (e.Tool == "see" ? ScalarText(a, "mode") : null);
        if (verb != null && SafeDisplayToken(verb)) parts.Add($"<span class='verb'>{E(verb)}</span>");

        foreach (var key in MainKeys)
            if (a.TryGetProperty(key, out var v) && Value(v, key) is { } html) parts.Add($"<span class='main'>{html}</span>");

        string? x = Coordinate(a, "x"), y = Coordinate(a, "y");
        if (x != null && y != null) parts.Add(Kv("at", E($"{x}, {y}")));
        string? fx = Coordinate(a, "from_x"), fy = Coordinate(a, "from_y"), tx = Coordinate(a, "to_x"), ty = Coordinate(a, "to_y");
        if (fx != null && fy != null) parts.Add(Kv("from", E($"{fx}, {fy}")));
        if (tx != null && ty != null) parts.Add(Kv("to", E($"{tx}, {ty}")));
        if (a.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.Array && pathEl.GetArrayLength() > 0) parts.Add(Kv("path", $"{pathEl.GetArrayLength()} points"));

        foreach (var key in MetaKeys)
            if (a.TryGetProperty(key, out var v) && Value(v, key) is { } html) parts.Add(Kv(key, html));
        foreach (var key in FlagKeys)
            if (a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True) parts.Add($"<span class='kv flag'>{E(key)}</span>");

        if (parts.Count > 9)
        {
            int more = parts.Count - 8;
            parts = parts.Take(8).ToList();
            parts.Add($"<span class='kv more'>+{more} more</span>");
        }
        return string.Join(" ", parts);
    }

    private static string Kv(string key, string html) => $"<span class='kv'><i>{E(key)}</i>{html}</span>";

    private static string? ScalarText(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() is { Length: > 0 } s ? s : null,
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static string? Coordinate(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number)) return number.ToString("0.##", Inv);
        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, Inv, out number) && double.IsFinite(number))
            return number.ToString("0.##", Inv);
        return null;
    }

    /// <summary>One argument value as HTML (already escaped), or null when there is nothing worth showing.</summary>
    private static string? Value(JsonElement v, string key)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.String:
            {
                string s = v.GetString() ?? "";
                if (s.Length == 0) return null;
                if (RedactedLength(s) is { } length) return $"<b class='chars'>{length} chars</b>";
                if (SensitiveKey(key)) return $"<b class='chars'>{s.Length} chars hidden</b>";
                if (key == "url" && Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https"))
                    return E(uri.Host);
                if (key == "url") return "<span class='redacted'>URL hidden</span>";
                if (!SafeDisplayToken(s)) return $"<b class='chars'>{s.Length} chars hidden</b>";
                string flat = s.ReplaceLineEndings(" ");
                string shown = Clip(flat, 80);
                return s.Length > 80 ? $"<span title='{E(Clip(flat, 400))}'>{E(shown)}</span>" : E(shown);
            }
            case JsonValueKind.Number: return E(v.GetRawText());
            case JsonValueKind.True: return "yes";
            case JsonValueKind.Array: return SensitiveKey(key) ? "<span class='redacted'>hidden</span>" : v.GetArrayLength() == 0 ? null : E(Compact(v, key, 0));
            case JsonValueKind.Object: return SensitiveKey(key) ? "<span class='redacted'>hidden</span>" : E(Compact(v, key, 0));
            default: return null;
        }
    }

    private static string Compact(JsonElement v, string key, int depth)
    {
        if (SensitiveKey(key) && v.ValueKind is (JsonValueKind.Array or JsonValueKind.Object)) return "[hidden]";
        switch (v.ValueKind)
        {
            case JsonValueKind.String:
            {
                string s = v.GetString() ?? "";
                if (RedactedLength(s) is { } length) return $"{length} chars";
                if (SensitiveKey(key) || key == "url" || !SafeDisplayToken(s)) return $"{s.Length} chars hidden";
                return Clip(s.ReplaceLineEndings(" "), 40);
            }
            case JsonValueKind.Number: return v.GetRawText();
            case JsonValueKind.True: return "true";
            case JsonValueKind.False: return "false";
            case JsonValueKind.Array:
                if (depth >= 2) return "[…]";
                return "[" + string.Join(", ", v.EnumerateArray().Take(4).Select(i => Compact(i, key, depth + 1))) + (v.GetArrayLength() > 4 ? ", …" : "") + "]";
            case JsonValueKind.Object:
                if (depth >= 2) return "{…}";
                return string.Join(", ", v.EnumerateObject().Take(4).Select(p => p.Name + "=" + Compact(p.Value, p.Name, depth + 1))) + (v.EnumerateObject().Count() > 4 ? ", …" : "");
            default: return "";
        }
    }

    private static string ResultHtml(Entry e)
    {
        string r = SafeResult(e);
        if (e.Status == Outcome.Failed && r.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) r = r[6..].TrimStart();
        return E(Clip(r, 300)).Replace("&lt;redacted&gt;", "<span class='redacted'>redacted</span>", StringComparison.Ordinal);
    }

    private static int? RedactedLength(string value)
    {
        if (!value.StartsWith('<') || !value.EndsWith(" chars redacted>", StringComparison.Ordinal)) return null;
        return int.TryParse(value.AsSpan(1, value.Length - "< chars redacted>".Length), out int length) && length >= 0 ? length : null;
    }

    private static bool SensitiveKey(string key) => key.ToLowerInvariant() is
        "text" or "content" or "value" or "command" or "query" or "password" or "token" or "secret" or "authorization" or "cookie" or "headers";

    private static bool SafeDisplayToken(string value) => SafeWords.Contains(value) ||
        (value.Length is > 1 and <= 12 && value[0] is ('e' or 'd' or 'w' or 't' or 's') &&
         value.AsSpan(1).ContainsAnyExceptInRange('0', '9') == false);

    private static string NormalizeCharacterCount(string summary) =>
        Regex.Replace(summary, @"\b[0-9]+ characters\b", "# characters", RegexOptions.CultureInvariant);

    private static bool IsSafeRecordedSummary(Entry e)
    {
        string summary = e.Result;
        foreach (var reason in new[] { "halted", "busy", "expectation not met", "awaiting approval", "refused by policy", "approval declined", "cancelled" })
        {
            string suffix = " · " + reason;
            if (!summary.EndsWith(suffix, StringComparison.Ordinal)) continue;
            summary = summary[..^suffix.Length];
            break;
        }
        return NormalizeCharacterCount(summary) == NormalizeCharacterCount(Audit.SafeSummary(e.Tool, e.Args, e.Ok));
    }

    private static string SafeResult(Entry e) => e.Status == Outcome.Pending ? PendingText
        : IsSafeRecordedSummary(e) ? e.Result
        : e.Status == Outcome.Failed ? "Failure details omitted from this report." : "Completed; details omitted from this report.";

    // ---- small formatting helpers --------------------------------------------------------------------------------

    private static string E(string s) => WebUtility.HtmlEncode(s);

    private static string F(double d) => d.ToString("0.##", Inv);

    private static string N(int n) => n.ToString("N0", Inv);

    private static string Clip(string s, int n)
    {
        if (s.Length <= n) return s;
        int cut = n - 1;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut] + "…";
    }

    private static string Dur(TimeSpan t)
    {
        if (t.TotalSeconds < 1) return "under 1 s";
        if (t.TotalSeconds < 60) return $"{(int)t.TotalSeconds} s";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes} min" + (t.TotalMinutes < 10 && t.Seconds > 0 ? $" {t.Seconds} s" : "");
        return $"{(int)t.TotalHours} h {t.Minutes:00} min";
    }

    private static string Ms(long ms) => ms < 1000 ? $"{ms} ms" : ms < 60_000 ? $"{ms / 1000.0:0.0} s" : Dur(TimeSpan.FromMilliseconds(ms));

    private static string Plural(int n, string one) => $"{N(n)} {one}{(n == 1 ? "" : "s")}";

    // ---- rendering -----------------------------------------------------------------------------------------------

    private static string Render(List<Session> sessions, List<Entry> orphans, List<Entry> events, View v)
    {
        var calls = sessions.SelectMany(s => s.Calls).ToList();
        var executed = calls.Where(c => c.Status != Outcome.Pending).ToList();
        int failed = executed.Count(c => c.Status == Outcome.Failed);
        int pending = calls.Count - executed.Count;
        int stops = events.Count(m => m.Event == "halt" && (orphans.Contains(m) || sessions.Any(s => s.Marks.Contains(m))));
        var worked = sessions.Aggregate(TimeSpan.Zero, (t, s) => t + (s.End - s.Start));
        var busy = TimeSpan.FromMilliseconds(executed.Sum(c => c.Ms));
        var stepOf = new Dictionary<Entry, Step>(ReferenceEqualityComparer.Instance);
        foreach (var st in sessions.SelectMany(s => s.Steps)) stepOf[st.E] = st;

        var tools = executed.GroupBy(c => c.Tool)
            .Select(g => new ToolStat(g.Key, g.Count(), g.Count(c => c.Status == Outcome.Failed), g.Sum(c => c.Ms)))
            .OrderByDescending(t => t.Calls).ThenBy(t => t.Tool, StringComparer.Ordinal).ToList();
        var toolChips = calls.GroupBy(c => c.Tool).Select(g => (Tool: g.Key, Count: g.Count())).OrderByDescending(t => t.Count).ThenBy(t => t.Tool, StringComparer.Ordinal).ToList();
        var clients = sessions.GroupBy(s => s.Client).Select(g =>
        {
            var cs = g.SelectMany(s => s.Calls).Where(c => c.Status != Outcome.Pending).ToList();
            return new ClientStat(g.Key, g.Count(), cs.Count, cs.Count(c => c.Status == Outcome.Failed), g.Aggregate(TimeSpan.Zero, (t, s) => t + (s.End - s.Start)));
        }).OrderByDescending(c => c.Calls).ThenBy(c => c.Client, StringComparer.Ordinal).ToList();
        var colorOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in sessions.Select(s => s.Client).Distinct().OrderBy(c => c, StringComparer.Ordinal)) colorOf[name] = ClientColors[colorOf.Count % ClientColors.Length];

        var sb = new StringBuilder(1 << 16);
        sb.Append("""
<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="color-scheme" content="dark"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; connect-src 'none'">
<title>Argus — activity report</title>
<link rel="icon" href="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32'%3E%3Ccircle cx='16' cy='16' r='14' fill='%23090d12' stroke='%232dd4bf' stroke-width='3'/%3E%3Ccircle cx='16' cy='16' r='5' fill='%232dd4bf'/%3E%3C/svg%3E">
<style>
""");
        sb.Append(Css);
        sb.Append("</style></head><body><main>");

        // Header.
        sb.Append("<header class='top'><div class='brand'>");
        sb.Append("<svg class='logo' viewBox='0 0 32 32' aria-hidden='true'><path d='M2 16s5-9 14-9 14 9 14 9-5 9-14 9S2 16 2 16Z' fill='none' stroke='#2dd4bf' stroke-width='2.2' stroke-linejoin='round'/><circle cx='16' cy='16' r='4.2' fill='#2dd4bf'/></svg>");
        sb.Append($"<div><h1>Argus <span>activity report</span></h1><p class='sub'>{E(v.Period)}{(v.Hours != null ? " · " + E(v.Hours) : "")}</p></div></div><div class='pills'>");
        if (v.FailuresOnly) sb.Append($"<span class='pill acc'>Failures only · {N(sessions.Count)} of {N(v.TotalSessions)} sessions</span>");
        if (v.Unreadable > 0) sb.Append($"<span class='pill warn'>{Plural(v.Unreadable, "unreadable line")} skipped</span>");
        if (v.Frames.Embedded > 0) sb.Append($"<span class='pill'>{Plural(v.Frames.Embedded, "recorded frame")} attached</span>");
        sb.Append("</div></header>");

        if (v.FailuresOnly) { Problems(sb, sessions, stepOf, v); Summary(sb, sessions, executed.Count, failed, pending, stops, worked, busy, tools, clients, colorOf); }
        else { Summary(sb, sessions, executed.Count, failed, pending, stops, worked, busy, tools, clients, colorOf); Problems(sb, sessions, stepOf, v); }

        // Sessions with the filter bar.
        sb.Append("<div id='sessions'>");
        Toolbar(sb, clients, toolChips, failed > 0);
        int shown = 0;
        foreach (var s in sessions)
            SessionCard(sb, s, shown++ < (v.FailuresOnly ? 3 : 2), events, colorOf.GetValueOrDefault(s.Client, ClientColors[0]));
        sb.Append("<div id='empty' class='empty' hidden>No step matches these filters.</div>");
        if (orphans.Count > 0)
        {
            sb.Append("<section class='sess orphans'><h2 class='orph-h'>Stop and resume events outside any session</h2><ol class='tl'>");
            foreach (var m in orphans) MarkRow(sb, m, events, true);
            sb.Append("</ol></section>");
        }
        sb.Append("</div>");

        // Footer.
        sb.Append($"<footer><span>Generated by argus {E(Mcp.McpServer.Version)} on {DateTime.Now:yyyy-MM-dd HH:mm} from the local audit journal. Nothing in this page was sent anywhere.</span>");
        if (v.Unreadable > 0) sb.Append($"<span>{Plural(v.Unreadable, "unreadable line")} in the journal {(v.Unreadable == 1 ? "was" : "were")} skipped.</span>");
        if (v.Frames.Matched > v.Frames.Embedded) sb.Append($"<span>{N(v.Frames.Matched - v.Frames.Embedded)} matching frames could not be embedded because of size, integrity, or report limits.</span>");
        if (v.Frames.Embedded > 0) sb.Append("<span>Recorded frames are local and may show sensitive content in allowed windows.</span>");
        if (sessions.Any(s => s.Calls.Count > s.Steps.Count)) sb.Append($"<span>Sessions longer than {N(MaxStepsPerSession)} steps are trimmed in the timeline; the counts above still cover every call.</span>");
        sb.Append("</footer></main><div id='tip' role='tooltip' hidden></div>");
        if (v.Frames.Embedded > 0) sb.Append("""
<dialog id="frame-viewer" aria-label="Recorded frame"><div class="viewer">
<div class="viewer-head"><span id="frame-position"></span><span class="grow"></span><button type="button" class="btn" id="frame-close">Close</button></div>
<div class="viewer-stage"><button type="button" class="viewer-nav" id="frame-prev" aria-label="Previous frame">‹</button><img id="frame-image" alt=""><button type="button" class="viewer-nav" id="frame-next" aria-label="Next frame">›</button></div>
<p id="frame-caption"></p>
</div></dialog>
""");
        sb.Append("<script>");
        sb.Append(Script);
        sb.Append("</script></body></html>");
        return sb.ToString();
    }

    private static void Tile(StringBuilder sb, string label, string value, string? sub = null, string cls = "", string? href = null)
    {
        string tag = href != null ? "a" : "div";
        string link = href != null ? $" href='{E(href)}'" : "";
        sb.Append($"<{tag} class='tile {cls}'{link}><span>{E(label)}</span><b>{E(value)}</b>{(sub != null ? $"<small>{E(sub)}</small>" : "")}</{tag}>");
    }

    private static void Summary(StringBuilder sb, List<Session> sessions, int executed, int failed, int pending, int stops, TimeSpan worked, TimeSpan busy,
        List<ToolStat> tools, List<ClientStat> clients, Dictionary<string, string> colorOf)
    {
        sb.Append("<div class='tiles'>");
        Tile(sb, "Sessions", N(sessions.Count));
        Tile(sb, "Calls", N(executed), pending > 0 ? $"+ {N(pending)} waiting for approval" : null);
        Tile(sb, "Failures", N(failed), executed > 0 ? $"{(failed * 100.0 / executed).ToString("0.#", Inv)}% of calls" : null, failed > 0 ? "bad" : "good", failed > 0 ? "#problems" : null);
        Tile(sb, "Emergency stops", N(stops), stops > 0 ? "the person pulled the plug" : "none", stops > 0 ? "bad" : "good");
        Tile(sb, "Session span", Dur(worked), $"{Dur(busy)} inside tool calls");
        sb.Append("</div><div class='grid2'>");

        // Busiest tools: one series, so no legend box; failures are split off in red and named when there are any.
        sb.Append("<section class='panel'><h2>Busiest tools</h2>");
        if (tools.Count > 0)
        {
            ToolsChart(sb, tools);
            if (tools.Any(t => t.Failed > 0)) sb.Append("<div class='legend'><span><i style='background:var(--acc)'></i>succeeded</span><span><i style='background:var(--bad)'></i>failed</span></div>");
            sb.Append("<details class='tv'><summary>Table view</summary><table><thead><tr><th>Tool</th><th>Calls</th><th>Failed</th><th>Average time</th></tr></thead><tbody>");
            foreach (var t in tools)
                sb.Append($"<tr><td>{E(t.Tool)}</td><td>{N(t.Calls)}</td><td>{N(t.Failed)}</td><td>{Ms(t.Calls == 0 ? 0 : t.TotalMs / t.Calls)}</td></tr>");
            sb.Append("</tbody></table></details>");
        }
        else sb.Append("<p class='muted'>No tool calls.</p>");
        sb.Append("</section>");

        sb.Append("<section class='panel'><h2>Clients</h2><ul class='clients'>");
        int maxCalls = Math.Max(1, clients.Max(c => c.Calls));
        foreach (var c in clients)
        {
            double okW = (c.Calls - c.Failed) * 100.0 / maxCalls, badW = c.Failed == 0 ? 0 : Math.Max(1.5, c.Failed * 100.0 / maxCalls);
            sb.Append($"<li class='cl'><div class='cl-h'><span class='dot' style='background:{colorOf.GetValueOrDefault(c.Client, ClientColors[0])}'></span><b>{E(c.Client)}</b>");
            sb.Append($"<span class='cl-n'>{Plural(c.Sessions, "session")} · {Plural(c.Calls, "call")} · {N(c.Failed)} failed · {Dur(c.Worked)}</span></div>");
            sb.Append($"<div class='seg' role='img' aria-label='{E($"{c.Client}: {c.Calls - c.Failed} succeeded, {c.Failed} failed")}'><span class='s-ok' style='width:{F(okW)}%'></span>{(badW > 0 ? $"<span class='s-bad' style='width:{F(badW)}%'></span>" : "")}</div></li>");
        }
        sb.Append("</ul></section></div>");
    }

    private static string BarPath(double x, double y, double w, double h, bool roundEnd)
    {
        double r = roundEnd ? Math.Min(4, w / 2) : 0;
        if (r <= 0) return $"M{F(x)} {F(y)}h{F(w)}v{F(h)}h{F(-w)}Z";
        return $"M{F(x)} {F(y)}h{F(w - r)}a{F(r)} {F(r)} 0 0 1 {F(r)} {F(r)}v{F(h - 2 * r)}a{F(r)} {F(r)} 0 0 1 {F(-r)} {F(r)}h{F(-(w - r))}Z";
    }

    private static void ToolsChart(StringBuilder sb, List<ToolStat> tools)
    {
        var top = tools.Take(10).ToList();
        const int labelW = 104, left = labelW + 10, barMax = 450, rowH = 30, barH = 14, width = 640;
        int max = Math.Max(1, top.Max(t => t.Calls));
        int height = top.Count * rowH + 8;
        string label = "Busiest tools: " + string.Join(", ", top.Select(t => $"{t.Tool} {t.Calls}"));
        sb.Append($"<div class='chart-wrap'><svg class='chart' viewBox='0 0 {width} {height}' role='group' aria-label='{E(label)}'>");
        sb.Append($"<line class='axis' x1='{left}' y1='2' x2='{left}' y2='{height - 2}'/>");
        for (int i = 0; i < top.Count; i++)
        {
            var t = top[i];
            double rowY = 4 + i * rowH, barY = rowY + (rowH - barH) / 2.0;
            double w = Math.Max(3.0, t.Calls * (double)barMax / max);
            string tip = $"{t.Tool}: {N(t.Calls)} call{(t.Calls == 1 ? "" : "s")}" + (t.Failed > 0 ? $", {N(t.Failed)} failed" : "") + $", average {Ms(t.Calls == 0 ? 0 : t.TotalMs / t.Calls)}";
            sb.Append($"<g class='bar' tabindex='0' role='button' aria-pressed='false' data-tool='{E(t.Tool)}' data-tip='{E(tip + " · click to filter the timeline")}' aria-label='{E(tip + ". Activate to filter the timeline by this tool")}'>");
            sb.Append($"<rect class='hit' x='0' y='{F(rowY)}' width='{width}' height='{rowH}' rx='6'/>");
            sb.Append($"<text class='lbl' x='{labelW}' y='{F(barY + 11)}' text-anchor='end'>{E(Clip(t.Tool, 14))}</text>");
            if (t.Failed == 0) sb.Append($"<path class='b-ok' d='{BarPath(left, barY, w, barH, true)}'/>");
            else
            {
                double fw = Math.Max(3.0, t.Failed * (double)barMax / max);
                double ow = w - fw - 2;
                if (ow > 0)
                {
                    sb.Append($"<path class='b-ok' d='{BarPath(left, barY, ow, barH, false)}'/>");
                    sb.Append($"<path class='b-bad' d='{BarPath(left + ow + 2, barY, fw, barH, true)}'/>");
                }
                else sb.Append($"<path class='b-bad' d='{BarPath(left, barY, Math.Max(w, fw), barH, true)}'/>");
            }
            sb.Append($"<text class='val' x='{F(left + w + 8)}' y='{F(barY + 11)}'>{N(t.Calls)}</text></g>");
        }
        sb.Append("</svg></div>");
    }

    private static void Problems(StringBuilder sb, List<Session> sessions, Dictionary<Entry, Step> stepOf, View v)
    {
        var failed = sessions.SelectMany(s => s.Calls.Where(c => c.Status == Outcome.Failed).Select(c => (Session: s, Call: c))).ToList();
        sb.Append($"<section class='panel' id='problems'><h2>What went wrong<span class='badge{(failed.Count > 0 ? " bad" : "")}'>{N(failed.Count)}</span></h2>");
        if (failed.Count == 0)
        {
            sb.Append("<div class='allgood'><svg viewBox='0 0 24 24' width='26' height='26' fill='none' stroke='#2dd4bf' stroke-width='2' stroke-linecap='round' stroke-linejoin='round' aria-hidden='true'><circle cx='12' cy='12' r='10'/><path d='m7.5 12.5 3 3 6-7'/></svg><span>No call failed in this period.</span></div></section>");
            return;
        }

        string Link((Session Session, Entry Call) f)
        {
            var local = f.Call.Start.LocalDateTime;
            string label = (v.MultiDay ? local.ToString("MM-dd HH:mm:ss", Inv) : local.ToString("HH:mm:ss", Inv)) + " " + f.Call.Tool + (v.MultiClient ? " · " + Clip(f.Session.Client, 18) : "");
            if (stepOf.TryGetValue(f.Call, out var st)) return $"<a class='jump' href='#s{st.Id}' title='{E(f.Session.Client)}'>{E(label)}</a>";
            return $"<span class='jump off' title='Not in the timeline: the session is over the {N(MaxStepsPerSession)} step limit'>{E(label)}</span>";
        }

        sb.Append("<div class='pgs'>");
        foreach (var g in failed.GroupBy(f => Classify(f.Call)).OrderByDescending(grp => grp.Count()).ThenBy(grp => grp.Key.Order))
        {
            var items = g.OrderBy(f => f.Call.Ts).ToList();
            sb.Append($"<article class='pg'><div class='pg-h'><span class='pg-n'>{N(items.Count)}</span><div><h3>{E(g.Key.Label)}</h3><p>{E(g.Key.Hint)}</p></div></div>");
            foreach (var ex in items.GroupBy(f => ErrorText(f.Call)).OrderByDescending(x => x.Count()).Take(2))
                sb.Append($"<div class='ex'><code>{E(Clip(ex.Key, 150)).Replace("&lt;redacted&gt;", "…", StringComparison.Ordinal)}</code>{(ex.Count() > 1 ? $" <span class='x'>× {ex.Count()}</span>" : "")}</div>");
            sb.Append("<div class='jumps'>");
            foreach (var f in items.Take(8)) sb.Append(Link(f));
            if (items.Count > 8)
            {
                sb.Append($"<details class='more'><summary>+{items.Count - 8} more</summary><div class='jumps'>");
                foreach (var f in items.Skip(8)) sb.Append(Link(f));
                sb.Append("</div></details>");
            }
            sb.Append("</div></article>");
        }
        sb.Append("</div></section>");
    }

    private static string ErrorText(Entry e)
    {
        string r = SafeResult(e).Trim();
        return r.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase) ? r[6..].TrimStart() : r;
    }

    private static void Toolbar(StringBuilder sb, List<ClientStat> clients, List<(string Tool, int Count)> toolChips, bool hasFailure)
    {
        sb.Append("<div class='toolbar' role='search'><div class='tb-row'>");
        sb.Append("<label class='search'><svg viewBox='0 0 16 16' fill='none' stroke='currentColor' stroke-width='1.6' aria-hidden='true'><circle cx='7' cy='7' r='4.5'/><path d='M10.5 10.5 14 14' stroke-linecap='round'/></svg>");
        sb.Append("<input id='q' type='search' placeholder='Search steps, windows, errors' autocomplete='off' spellcheck='false' aria-label='Search steps'><kbd aria-hidden='true'>/</kbd></label>");
        sb.Append("<select id='client' aria-label='Filter by client'><option value=''>All clients</option>");
        foreach (var c in clients.OrderBy(c => c.Client, StringComparer.Ordinal)) sb.Append($"<option value='{E(c.Client)}'>{E(c.Client)}</option>");
        sb.Append("</select>");
        sb.Append("<button type='button' id='prob' class='sw' role='switch' aria-checked='false'><span class='knob' aria-hidden='true'></span>Problems only</button>");
        if (hasFailure) sb.Append("<button type='button' class='btn first' id='first-failure'>First failure</button>");
        sb.Append("<span class='grow'></span>");
        sb.Append("<button type='button' class='btn' id='expand'>Expand all</button><button type='button' class='btn' id='collapse'>Collapse all</button><button type='button' class='btn' id='reset'>Reset</button></div>");
        sb.Append("<div class='tb-row tchips' role='group' aria-label='Filter by tool'>");
        foreach (var (tool, count) in toolChips)
            sb.Append($"<button type='button' class='tchip' aria-pressed='false' data-tool='{E(tool)}'>{E(tool)}<small>{N(count)}</small></button>");
        sb.Append("</div><div class='tb-status'><span id='status' aria-live='polite'></span><span><kbd>/</kbd> search · <kbd>j</kbd>/<kbd>k</kbd> steps · <kbd>f</kbd> first failure · <kbd>e</kbd>/<kbd>c</kbd> sessions · <kbd>p</kbd> problems</span></div></div>");
    }

    private static string Pulse(Session s)
    {
        double span = Math.Max(1, (s.End - s.Start).TotalMilliseconds);
        var ok = new SortedSet<int>();
        var bad = new SortedSet<int>();
        foreach (var c in s.Calls)
        {
            if (c.Status == Outcome.Pending) continue;
            int x = (int)Math.Round((c.Ts - s.Start).TotalMilliseconds / span * 136) + 2;
            (c.Status == Outcome.Failed ? bad : ok).Add(x);
        }
        string Path(SortedSet<int> xs) => string.Concat(xs.Select(x => $"M{x} 2v10"));
        return $"<svg class='pulse' viewBox='0 0 140 14' aria-hidden='true'><path d='{Path(ok)}' stroke='#2dd4bf' stroke-opacity='.55' stroke-width='1.4' fill='none'/><path d='{Path(bad)}' stroke='#f87171' stroke-width='2' fill='none'/></svg>";
    }

    private static void SessionCard(StringBuilder sb, Session s, bool open, List<Entry> events, string color)
    {
        int failed = s.FailedCount, pending = s.PendingCount;
        int halts = s.Marks.Count(m => m.Event == "halt");
        var start = s.Start.LocalDateTime;
        var end = s.End.LocalDateTime;
        string when = $"{start.ToString("yyyy-MM-dd HH:mm:ss", Inv)} – {end.ToString(end.Date == start.Date ? "HH:mm:ss" : "yyyy-MM-dd HH:mm:ss", Inv)}";

        sb.Append($"<section class='sess{(failed > 0 ? " hasfail" : "")}' id='sess{s.Id}' data-client='{E(s.Client)}'{(s.SessionId != null ? $" data-session-id='{E(s.SessionId)}'" : "")} style='--agent:{color}'><details{(open ? " open" : "")}><summary>");
        sb.Append($"<span class='chev'></span><span class='who'><span class='dot' style='background:{color}'></span>{E(s.Client)}</span>");
        sb.Append($"<span class='when'>{when}</span><span class='dur'>{Dur(s.End - s.Start)}</span>");
        sb.Append($"<span class='counts'><span>{Plural(s.ExecutedCount, "call")}</span><span class='{(failed > 0 ? "bad" : "")}'>{N(failed)} failed</span>");
        if (pending > 0) sb.Append($"<span class='warnt'>{Plural(pending, "approval")} asked</span>");
        if (halts > 0) sb.Append($"<span class='bad'>{Plural(halts, "stop")}</span>");
        sb.Append("</span><span class='vis' hidden></span>");
        sb.Append(Pulse(s));
        sb.Append("</summary><div class='sc-chips'>");
        foreach (var g in s.Calls.GroupBy(c => c.Tool).OrderByDescending(grp => grp.Count()).ThenBy(grp => grp.Key, StringComparer.Ordinal))
            sb.Append($"<span class='tool' data-cat='{Cat(g.Key)}'>{E(g.Key)}<small>{N(g.Count())}</small></span>");
        sb.Append("</div><ol class='tl'>");

        var rows = s.Steps.Select(st => (T: st.E.Start, Step: (Step?)st, Mark: (Entry?)null))
            .Concat(s.Marks.Select(m => (T: m.Ts, Step: (Step?)null, Mark: (Entry?)m)))
            .OrderBy(r => r.T);
        foreach (var r in rows)
        {
            if (r.Step != null) StepRow(sb, r.Step);
            else if (r.Mark != null) MarkRow(sb, r.Mark, events, false);
        }
        sb.Append("</ol>");
        if (s.Calls.Count > s.Steps.Count)
            sb.Append($"<p class='note'>Showing {N(s.Steps.Count)} of {N(s.Calls.Count)} steps (the timeline holds {N(MaxStepsPerSession)} per session). Failed steps are kept first; the remaining places go to the earliest steps, so {N(s.Calls.Count - s.Steps.Count)} later steps are not listed.</p>");
        sb.Append("</details></section>");
    }

    private static void StepRow(StringBuilder sb, Step st)
    {
        var e = st.E;
        string state = e.Status switch { Outcome.Failed => "fail", Outcome.Pending => "ask", _ => "ok" };
        string sr = state == "fail" ? "<span class='sr'>Failed: </span>" : state == "ask" ? "<span class='sr'>Waiting for approval: </span>" : "";
        var local = e.Start.LocalDateTime;
        sb.Append($"<li class='step {state}' id='s{st.Id}' data-tool='{E(e.Tool)}' data-st='{state}'{(e.ActionId != null ? $" data-action-id='{E(e.ActionId)}'" : "")}>");
        sb.Append($"<time datetime='{e.Start.ToString("o", Inv)}'>{local.ToString("HH:mm:ss", Inv)}</time>");
        sb.Append($"<span class='tool' data-cat='{Cat(e.Tool)}'>{sr}{E(e.Tool)}</span>");
        sb.Append("<div class='what'>");
        string desc = Describe(e);
        if (desc.Length > 0) sb.Append($"<div class='desc'>{desc}</div>");
        if (e.Result.Length > 0) sb.Append($"<div class='res' title='{E(Clip(SafeResult(e), 600))}'>{ResultHtml(e)}</div>");
        if (st.Thumb != null)
            sb.Append($"<button type='button' class='thumb' aria-label='Open recorded frame for {E(e.Tool)} at {local.ToString("HH:mm:ss", Inv)}' data-masked='{st.MaskedWindows}'><img alt='' src='{st.Thumb}' loading='lazy' decoding='async'></button>");
        sb.Append($"</div><span class='ms{(e.Ms >= 5000 ? " slow" : "")}'>{Ms(e.Ms)}</span></li>");
    }

    private static void MarkRow(StringBuilder sb, Entry m, List<Entry> events, bool withDate)
    {
        var local = m.Ts.LocalDateTime;
        string time = local.ToString(withDate ? "yyyy-MM-dd HH:mm:ss" : "HH:mm:ss", Inv);
        switch (m.Event)
        {
            case "halt":
                var resume = events.FirstOrDefault(x => x.Event == "resume" && x.Ts > m.Ts);
                sb.Append($"<li class='mark halt'><time>{time}</time><span class='txt'>■ Emergency stop — the person stopped the agent{(resume != null ? $" · stopped for {Dur(resume.Ts - m.Ts)}" : "")}</span></li>");
                break;
            case "resume":
                sb.Append($"<li class='mark resume'><time>{time}</time><span class='txt'>▶ Resumed by the person</span></li>");
                break;
            default:
                sb.Append($"<li class='mark'><time>{time}</time><span class='txt'>{E(m.Event ?? "event")}</span></li>");
                break;
        }
    }

    // ---- static assets -------------------------------------------------------------------------------------------

    private const string Css = """
:root{color-scheme:dark;--bg:#090d12;--panel:#0f151c;--panel2:#141c25;--line:#1c2631;--line2:#2a3645;--fg:#e8eef4;--dim:#a3afbd;--mute:#7e8b99;--acc:#2dd4bf;--acc2:#5eead4;--acc-bg:rgba(45,212,191,.12);--acc-line:rgba(45,212,191,.38);--bad:#f87171;--bad-bg:rgba(248,113,113,.09);--bad-line:rgba(248,113,113,.38);--warn:#fbbf24;--warn-bg:rgba(251,191,36,.08);--mono:"Cascadia Mono","Cascadia Code",Consolas,"SFMono-Regular",ui-monospace,monospace}
*{box-sizing:border-box}
[hidden]{display:none!important}
html{scroll-padding-top:110px}
body{margin:0;min-height:100vh;font:14px/1.5 "Segoe UI Variable Text","Segoe UI",system-ui,-apple-system,sans-serif;color:var(--fg);background:var(--bg);-webkit-font-smoothing:antialiased}
a{color:inherit}
main{max-width:1240px;margin:0 auto;padding:28px 24px 72px}
:focus-visible{outline:2px solid var(--acc);outline-offset:2px;border-radius:6px}
.sr{position:absolute;width:1px;height:1px;overflow:hidden;clip:rect(0 0 0 0);white-space:nowrap}
.grow{flex:1 1 auto}
.muted{color:var(--dim)}
kbd{font:11px var(--mono);border:1px solid var(--line2);border-bottom-width:2px;border-radius:5px;padding:0 5px;color:var(--dim);background:var(--panel2)}
.top{display:flex;flex-wrap:wrap;gap:14px 24px;align-items:center;justify-content:space-between;margin-bottom:22px;padding-bottom:18px;border-bottom:1px solid var(--line2)}
.brand{display:flex;align-items:center;gap:14px}
.logo{width:38px;height:38px;flex:none;filter:drop-shadow(0 0 12px rgba(45,212,191,.35))}
h1{margin:0;font-size:22px;font-weight:650;letter-spacing:-.01em}
h1 span{color:var(--dim);font-weight:500}
.sub{margin:2px 0 0;color:var(--dim)}
.pills{display:flex;flex-wrap:wrap;gap:8px}
.pill{border:1px solid var(--line2);background:var(--panel);border-radius:999px;padding:3px 12px;font-size:12px;color:var(--dim)}
.pill.warn{border-color:rgba(251,191,36,.4);color:var(--warn)}
.pill.acc{border-color:var(--acc-line);color:var(--acc2)}
.tiles{display:grid;grid-template-columns:repeat(auto-fit,minmax(176px,1fr));gap:12px;margin-bottom:14px}
.tile{display:block;text-decoration:none;background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:14px 16px 13px}
.tile>span{display:block;color:var(--dim);font-size:12.5px}
.tile b{display:block;font-size:28px;line-height:1.15;font-weight:650;letter-spacing:-.02em;margin:3px 0 2px}
.tile small{color:var(--mute);font-size:12px}
.tile.bad b{color:var(--bad)}
.tile.good b{color:var(--acc)}
a.tile:hover{border-color:var(--bad-line);background:var(--panel2)}
.panel{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:16px 18px;margin-bottom:14px}
.panel>h2{margin:0 0 12px;font-size:14px;font-weight:600;display:flex;align-items:center;gap:10px}
.badge{font-size:12px;font-weight:600;border-radius:999px;padding:0 9px;background:var(--panel2);border:1px solid var(--line2);color:var(--dim)}
.badge.bad{background:var(--bad-bg);border-color:var(--bad-line);color:var(--bad)}
.grid2{display:grid;grid-template-columns:minmax(0,1.5fr) minmax(0,1fr);gap:14px;margin-bottom:14px}
.grid2 .panel{margin:0}
.chart-wrap{overflow-x:auto}
svg.chart{display:block;width:100%;min-width:440px;height:auto}
.chart .axis{stroke:var(--line2);stroke-width:1}
.chart .lbl{fill:var(--dim);font:12px var(--mono)}
.chart .val{fill:var(--fg);font:12px var(--mono)}
.chart .hit{fill:transparent}
.chart .bar{cursor:pointer;outline:none}
.chart .b-ok{fill:var(--acc)}
.chart .b-bad{fill:var(--bad)}
.chart .bar:hover .hit{fill:rgba(255,255,255,.04)}
.chart .bar[aria-pressed=true] .hit{fill:var(--acc-bg)}
.chart .bar:focus-visible .hit{stroke:var(--acc);stroke-width:1.5}
.legend{display:flex;gap:16px;color:var(--dim);font-size:12px;margin-top:4px}
.legend i{display:inline-block;width:10px;height:10px;border-radius:3px;margin-right:6px;vertical-align:-1px}
.tv{margin-top:10px;color:var(--dim);font-size:12.5px}
.tv summary{cursor:pointer;width:max-content}
.tv table{width:100%;border-collapse:collapse;margin-top:8px}
.tv th,.tv td{padding:4px 8px;border-bottom:1px solid var(--line);text-align:right;font-variant-numeric:tabular-nums}
.tv th:first-child,.tv td:first-child{text-align:left}
.tv th{color:var(--mute);font-weight:500}
.clients{list-style:none;margin:0;padding:0;display:grid;gap:16px}
.cl-h{display:flex;flex-wrap:wrap;align-items:baseline;gap:4px 10px}
.cl-h b{font-weight:600}
.cl-n{color:var(--dim);font-size:12.5px;margin-left:auto}
.dot{width:9px;height:9px;border-radius:50%;display:inline-block;flex:none}
.seg{display:flex;gap:2px;height:8px;margin-top:7px;border-radius:999px;overflow:hidden;background:var(--panel2)}
.seg span{display:block;height:100%;border-radius:999px}
.s-ok{background:var(--acc)}
.s-bad{background:var(--bad)}
.pgs{display:grid;grid-template-columns:repeat(auto-fill,minmax(340px,1fr));gap:12px}
.pg{border:1px solid var(--bad-line);background:var(--bad-bg);border-radius:12px;padding:12px 14px}
.pg-h{display:flex;gap:12px;align-items:flex-start}
.pg-n{min-width:34px;height:34px;border-radius:10px;background:rgba(248,113,113,.16);color:var(--bad);display:grid;place-items:center;font-weight:700;padding:0 6px}
.pg h3{margin:0;font-size:14px}
.pg p{margin:1px 0 0;color:var(--dim);font-size:12.5px}
.ex{margin-top:10px;font:12px/1.45 var(--mono);color:var(--dim);overflow-wrap:anywhere}
.ex code{font:inherit;background:rgba(255,255,255,.04);border-radius:5px;padding:1px 5px}
.ex .x{color:var(--mute)}
.jumps{display:flex;flex-wrap:wrap;gap:6px;margin-top:10px}
.jump{font:12px var(--mono);padding:2px 8px;border-radius:7px;background:rgba(255,255,255,.04);border:1px solid var(--line2);text-decoration:none;color:var(--fg)}
.jump:hover{border-color:var(--bad-line)}
.jump.off{opacity:.55;border-style:dashed}
.more{flex:1 0 100%}
.more summary{cursor:pointer;font:12px var(--mono);color:var(--dim);padding:2px 8px;list-style:none;border:1px dashed var(--line2);border-radius:7px;width:max-content}
.more summary::-webkit-details-marker{display:none}
.more>.jumps{margin-top:8px}
.allgood{display:flex;align-items:center;gap:12px;color:var(--dim)}
#sessions{margin-top:6px}
.toolbar{position:sticky;top:8px;z-index:30;margin:0 0 12px;padding:10px 12px;border:1px solid var(--line2);border-radius:10px;background:rgba(15,21,28,.96);backdrop-filter:blur(10px);box-shadow:0 10px 30px rgba(0,0,0,.35)}
.tb-row{display:flex;flex-wrap:wrap;gap:8px;align-items:center}
.search{position:relative;flex:1 1 260px;max-width:420px}
.search svg{position:absolute;left:10px;top:50%;transform:translateY(-50%);width:15px;height:15px;color:var(--mute);pointer-events:none}
.search kbd{position:absolute;right:8px;top:50%;transform:translateY(-50%)}
.search input{width:100%;height:34px;padding:0 34px 0 32px;background:var(--bg);border:1px solid var(--line2);border-radius:9px;color:var(--fg);font:inherit}
.search input:focus-visible{outline:2px solid var(--acc);outline-offset:2px;border-color:var(--acc)}
select{height:34px;background:var(--bg);border:1px solid var(--line2);border-radius:9px;padding:0 10px;color:var(--fg);font:inherit;max-width:220px}
button{font:inherit;color:var(--fg)}
.btn{height:34px;padding:0 12px;background:var(--panel2);border:1px solid var(--line2);border-radius:9px;cursor:pointer}
.btn:hover{border-color:var(--acc-line)}
.btn.first{border-color:var(--bad-line);color:var(--bad)}
.btn.first:hover{background:var(--bad-bg)}
.sw{display:inline-flex;align-items:center;gap:9px;height:34px;padding:0 12px 0 8px;background:var(--panel2);border:1px solid var(--line2);border-radius:9px;cursor:pointer}
.knob{width:28px;height:16px;border-radius:999px;background:var(--line2);position:relative;transition:background .15s}
.knob::after{content:"";position:absolute;left:2px;top:2px;width:12px;height:12px;border-radius:50%;background:var(--dim);transition:transform .15s,background .15s}
.sw[aria-checked=true]{border-color:var(--bad-line)}
.sw[aria-checked=true] .knob{background:var(--bad-line)}
.sw[aria-checked=true] .knob::after{transform:translateX(12px);background:var(--bad)}
.tchips{margin-top:8px;gap:6px;max-height:68px;overflow-y:auto}
.tchip{border:1px solid var(--line2);background:var(--panel2);border-radius:999px;padding:1px 10px;font:12px var(--mono);cursor:pointer;color:var(--dim)}
.tchip small{color:var(--mute);margin-left:6px;font:inherit}
.tchip:hover{border-color:var(--acc-line)}
.tchip[aria-pressed=true]{background:var(--acc-bg);border-color:var(--acc-line);color:var(--fg)}
.tb-status{margin-top:8px;color:var(--mute);font-size:12px;display:flex;flex-wrap:wrap;gap:4px 18px;justify-content:space-between}
.sess{background:var(--panel);border:1px solid var(--line);border-radius:10px;margin-bottom:12px;overflow:hidden}
.sess.hasfail{border-color:rgba(248,113,113,.28)}
.sess summary{list-style:none;cursor:pointer;display:flex;flex-wrap:wrap;align-items:center;gap:6px 16px;padding:13px 18px}
.sess summary::-webkit-details-marker{display:none}
.sess summary:hover{background:rgba(255,255,255,.02)}
details[open]>summary{border-bottom:1px solid var(--line)}
.chev{width:8px;height:8px;border-right:2px solid var(--mute);border-bottom:2px solid var(--mute);transform:rotate(-45deg);transition:transform .15s;flex:none}
details[open]>summary .chev{transform:rotate(45deg)}
.who{display:flex;align-items:center;gap:8px;font-weight:600;font-size:15px}
.when,.dur{color:var(--dim)}
.counts{display:flex;flex-wrap:wrap;gap:4px 14px;color:var(--dim)}
.counts .bad{color:var(--bad)}
.counts .warnt{color:var(--warn)}
.vis{color:var(--acc2);font-size:12px}
.pulse{margin-left:auto;display:block;width:140px;height:14px;flex:none}
.sc-chips{display:flex;flex-wrap:wrap;gap:6px;padding:10px 18px;border-bottom:1px solid var(--line)}
.tool{display:inline-flex;align-items:center;gap:7px;height:22px;font:12px/1 var(--mono);padding:0 9px;border-radius:999px;background:var(--panel2);border:1px solid var(--line2);color:var(--fg);white-space:nowrap;max-width:100%;overflow:hidden;text-overflow:ellipsis;position:relative}
.tool::before{content:"";width:6px;height:6px;border-radius:50%;background:var(--cat,var(--mute));flex:none}
.tool small{color:var(--mute);font:inherit}
[data-cat=input]{--cat:#2dd4bf}
[data-cat=see]{--cat:#60a5fa}
[data-cat=system]{--cat:#c084fc}
[data-cat=web]{--cat:#fbbf24}
[data-cat=batch]{--cat:#f472b6}
.tl{list-style:none;margin:0;padding:6px 0 8px;position:relative}
.tl::before{content:"";position:absolute;left:30px;top:12px;bottom:12px;width:1px;background:var(--line2)}
.step,.mark{position:relative;display:grid;grid-template-columns:64px 118px minmax(0,1fr) auto;gap:2px 12px;align-items:start;padding:7px 18px 7px 46px}
.step::before,.mark::before{content:"";position:absolute;left:26px;top:13px;width:9px;height:9px;border-radius:50%;background:var(--panel);border:2px solid var(--agent,var(--acc))}
.step:hover{background:rgba(255,255,255,.025)}
.step.fail{background:var(--bad-bg)}
.step.fail:hover{background:rgba(248,113,113,.13)}
.step.fail::before{background:var(--bad);border-color:var(--bad)}
.step.ask{background:var(--warn-bg)}
.step.ask::before{border-color:var(--warn)}
.step time,.mark time{color:var(--mute);font:12px/1.9 var(--mono)}
.step.fail .tool{border-color:var(--bad-line);color:var(--bad)}
.step.fail .tool::before{background:var(--bad)}
.what{min-width:0}
.desc{overflow-wrap:anywhere}
.verb{font-weight:600}
.main{font-weight:500}
.kv{color:var(--dim)}
.kv i{font-style:normal;color:var(--mute);margin-right:5px}
.kv.flag{border:1px solid var(--line2);border-radius:5px;padding:0 6px;font-size:12px}
.kv.more{color:var(--mute)}
.chars,.redacted{font:500 12px var(--mono);background:var(--acc-bg);border-radius:5px;padding:1px 6px;color:var(--fg)}
.redacted{background:rgba(255,255,255,.06);color:var(--dim);font-weight:400}
.res{color:var(--dim);font-size:12.5px;overflow-wrap:anywhere}
.step.fail .res{color:var(--bad)}
.step.ask .res{color:var(--warn)}
.ms{color:var(--mute);font:12px/1.9 var(--mono);text-align:right;white-space:nowrap}
.ms.slow{color:var(--warn)}
.thumb{display:block;margin-top:8px;padding:0;border:1px solid var(--line2);background:var(--bg);border-radius:8px;overflow:hidden;cursor:zoom-in}
.thumb img{display:block;max-width:280px;height:72px;width:auto;object-fit:cover}
.thumb:hover{border-color:var(--agent,var(--acc))}
.mark{align-items:center;font-weight:600;color:var(--dim)}
.mark::before{border-radius:2px}
.mark .txt{grid-column:2 / -1}
.mark.halt{background:var(--bad-bg);color:var(--bad)}
.mark.halt::before{background:var(--bad);border-color:var(--bad)}
.mark.resume{color:var(--acc2)}
.mark.resume::before{background:var(--acc)}
.note{margin:0;padding:8px 18px 14px 46px;color:var(--warn);font-size:12.5px}
.orph-h{margin:0;padding:12px 18px;font-size:14px;border-bottom:1px solid var(--line)}
.empty{text-align:center;color:var(--dim);padding:40px 0;border:1px dashed var(--line2);border-radius:14px}
.flash{animation:flash 1.8s ease-out}
@keyframes flash{from{box-shadow:inset 0 0 0 2px var(--acc);background:var(--acc-bg)}to{box-shadow:inset 0 0 0 2px transparent}}
footer{margin-top:28px;color:var(--mute);font-size:12px;display:flex;flex-direction:column;gap:4px}
#tip{position:fixed;z-index:100;pointer-events:none;max-width:320px;background:#0c1218;border:1px solid var(--line2);border-radius:8px;padding:6px 10px;font-size:12.5px;box-shadow:0 8px 24px rgba(0,0,0,.5)}
#frame-viewer{border:0;background:transparent;color:var(--fg);padding:12px;max-width:min(1120px,100vw);max-height:100vh}
#frame-viewer::backdrop{background:rgba(3,6,10,.9)}
.viewer{display:grid;gap:12px;background:var(--panel);border:1px solid var(--line2);border-radius:12px;padding:14px;max-height:calc(100vh - 24px)}
.viewer-head,.viewer-stage{display:flex;align-items:center;gap:12px}
.viewer-head{color:var(--dim);font-size:12px}
.viewer-stage{min-height:0;justify-content:center}
#frame-image{display:block;min-width:0;max-width:calc(100vw - 160px);max-height:calc(100vh - 160px);object-fit:contain;border:1px solid var(--line2);background:#000}
.viewer-nav{flex:none;width:36px;height:44px;border:1px solid var(--line2);background:var(--panel2);border-radius:8px;font-size:24px;cursor:pointer}
.viewer-nav:disabled{opacity:.35;cursor:default}
#frame-caption{margin:0;color:var(--dim);font-size:12.5px;overflow-wrap:anywhere}
@media(max-width:900px){.grid2{grid-template-columns:1fr}}
@media(max-width:760px){#frame-image{max-width:calc(100vw - 120px)}.viewer{padding:8px}.viewer-stage{gap:4px}.viewer-nav{width:30px}}
@media(max-width:760px){main{padding:18px 12px 48px}.step{grid-template-columns:58px minmax(0,1fr) auto;padding-left:42px}.step .tool{grid-column:2;justify-self:start}.step .ms{grid-column:3;grid-row:1}.step .what{grid-column:1 / -1;grid-row:2}.pulse{display:none}}
@media(prefers-reduced-motion:reduce){*{animation:none!important;transition:none!important}}
@media print{:root{color-scheme:light;--bg:#fff;--panel:#fff;--panel2:#f1f4f6;--fg:#16212b;--dim:#354655;--mute:#516475;--line:#cbd4dc;--line2:#aebcc8;--acc:#007e75;--bad:#ad2737;--warn:#876000;--bad-bg:#fff0f1;--warn-bg:#fff7dc}.toolbar,#tip{display:none}body{background:#fff}.sess,.panel,.tile{break-inside:avoid}}
""";

    private const string Script = """
(() => {
'use strict';
const $ = (s, r = document) => r.querySelector(s);
const $$ = (s, r = document) => Array.from(r.querySelectorAll(s));
const reduced = matchMedia('(prefers-reduced-motion: reduce)').matches;
const fmt = n => n.toLocaleString('en-US');
const state = { q: '', client: '', tools: new Set(), problems: false };

const cards = $$('.sess[data-client]').map(el => ({
  el, details: $('details', el), rows: $$('.step', el), marks: $$('.mark', el), vis: $('.vis', el),
  client: el.dataset.client || '', clientKey: (el.dataset.client || '').toLowerCase(),
}));
const totalSteps = cards.reduce((n, c) => n + c.rows.length, 0);
const haystack = new WeakMap();
const textOf = el => { let t = haystack.get(el); if (t === undefined) { t = el.textContent.toLowerCase(); haystack.set(el, t); } return t; };

const q = $('#q'), clientSel = $('#client'), probBtn = $('#prob'), status = $('#status'), empty = $('#empty');
const chips = $$('.tchip'), bars = $$('.chart .bar');

function apply() {
  const terms = state.q.toLowerCase().split(/\s+/).filter(Boolean);
  const filtering = terms.length > 0 || state.client !== '' || state.tools.size > 0 || state.problems;
  let shown = 0, shownCards = 0;
  for (const c of cards) {
    const clientOk = !state.client || c.client === state.client;
    let vis = 0, visibleMarks = 0;
    for (const row of c.rows) {
      let ok = clientOk;
      if (ok && state.tools.size) ok = state.tools.has(row.dataset.tool);
      if (ok && state.problems) ok = row.dataset.st === 'fail';
      if (ok && terms.length) { const h = textOf(row) + ' ' + c.clientKey; ok = terms.every(t => h.includes(t)); }
      row.hidden = !ok;
      if (ok) vis++;
    }
    for (const m of c.marks) {
      const ok = clientOk && !state.tools.size && terms.every(t => (textOf(m) + ' ' + c.clientKey).includes(t));
      m.hidden = !ok;
      if (ok) visibleMarks++;
    }
    c.el.hidden = !clientOk || (vis === 0 && visibleMarks === 0);
    if (filtering && !c.el.hidden) c.details.open = true;
    if (c.vis) {
      c.vis.hidden = !filtering || c.el.hidden;
      c.vis.textContent = vis + ' of ' + c.rows.length + ' shown';
    }
    shown += vis;
    if (!c.el.hidden) shownCards++;
  }
  const orphanSection = $('.orphans');
  let orphanShown = false;
  if (orphanSection) {
    for (const m of $$('.mark', orphanSection)) {
      const ok = !state.client && !state.tools.size && terms.every(t => textOf(m).includes(t));
      m.hidden = !ok;
      orphanShown ||= ok;
    }
    orphanSection.hidden = !orphanShown;
  }
  if (status) {
    status.textContent = filtering
      ? 'Showing ' + fmt(shown) + ' of ' + fmt(totalSteps) + ' steps in ' + shownCards + ' of ' + cards.length + ' sessions'
      : fmt(totalSteps) + ' steps in ' + cards.length + ' sessions';
  }
  if (empty) empty.hidden = shownCards !== 0 || orphanShown;
}

function syncControls() {
  for (const b of chips) b.setAttribute('aria-pressed', state.tools.has(b.dataset.tool) ? 'true' : 'false');
  for (const g of bars) g.setAttribute('aria-pressed', state.tools.has(g.dataset.tool) ? 'true' : 'false');
  if (probBtn) probBtn.setAttribute('aria-checked', state.problems ? 'true' : 'false');
}

function toggleTool(tool) {
  if (state.tools.has(tool)) state.tools.delete(tool); else state.tools.add(tool);
  syncControls();
  apply();
}

function toggleProblems() { state.problems = !state.problems; syncControls(); apply(); }

function resetFilters() {
  state.q = ''; state.client = ''; state.tools.clear(); state.problems = false;
  if (q) q.value = '';
  if (clientSel) clientSel.value = '';
  syncControls();
  apply();
}

function setAll(open) { for (const c of cards) c.details.open = open; }

if (q) {
  let timer = 0;
  q.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => { state.q = q.value; apply(); }, 100); });
  q.addEventListener('keydown', e => {
    if (e.key === 'Escape' && q.value) { q.value = ''; state.q = ''; apply(); e.stopPropagation(); }
  });
}
if (clientSel) clientSel.addEventListener('change', () => { state.client = clientSel.value; apply(); });
if (probBtn) probBtn.addEventListener('click', toggleProblems);
for (const b of chips) b.addEventListener('click', () => toggleTool(b.dataset.tool));
const expandBtn = $('#expand'), collapseBtn = $('#collapse'), resetBtn = $('#reset');
if (expandBtn) expandBtn.addEventListener('click', () => setAll(true));
if (collapseBtn) collapseBtn.addEventListener('click', () => setAll(false));
if (resetBtn) resetBtn.addEventListener('click', resetFilters);
const firstFailure = $('#first-failure');
function jumpFirstFailure() {
  const rows = $$('.step.fail').sort((a, b) =>
    Date.parse($('time', a).dateTime) - Date.parse($('time', b).dateTime));
  if (rows.length) reveal(rows[0].id);
}
if (firstFailure) firstFailure.addEventListener('click', jumpFirstFailure);

function moveStep(direction) {
  const rows = $$('.step').filter(row => !row.hidden && !row.closest('.sess[hidden]'));
  if (!rows.length) return;
  const active = document.activeElement.closest && document.activeElement.closest('.step');
  const index = rows.indexOf(active);
  const next = index < 0 ? (direction > 0 ? 0 : rows.length - 1) : Math.max(0, Math.min(rows.length - 1, index + direction));
  reveal(rows[next].id);
}

// The tool chart doubles as a filter.
document.addEventListener('click', e => {
  const g = e.target.closest && e.target.closest('.chart .bar');
  if (!g) return;
  toggleTool(g.dataset.tool);
  if (state.tools.has(g.dataset.tool)) { const s = $('#sessions'); if (s) s.scrollIntoView({ behavior: reduced ? 'auto' : 'smooth', block: 'start' }); }
});
document.addEventListener('keydown', e => {
  if ((e.key === 'Enter' || e.key === ' ') && e.target.classList && e.target.classList.contains('bar')) {
    e.preventDefault();
    toggleTool(e.target.dataset.tool);
  }
});

// Jump links: open the cards on the way, clear filters that hide the target, scroll, flash.
function reveal(id) {
  let el = document.getElementById(id);
  if (!el) return false;
  if (el.hidden || el.closest('[hidden]')) { resetFilters(); el = document.getElementById(id); }
  for (let n = el.parentElement; n; n = n.parentElement) if (n.tagName === 'DETAILS') n.open = true;
  el.scrollIntoView({ block: 'center', behavior: reduced ? 'auto' : 'smooth' });
  el.classList.remove('flash');
  void el.offsetWidth;
  el.classList.add('flash');
  if (!el.hasAttribute('tabindex')) el.setAttribute('tabindex', '-1');
  el.focus({ preventScroll: true });
  return true;
}
document.addEventListener('click', e => {
  const a = e.target.closest && e.target.closest('a[href^="#"]');
  if (!a) return;
  let id = a.getAttribute('href').slice(1);
  try { id = decodeURIComponent(id); } catch (err) { return; }
  if (id && document.getElementById(id)) { e.preventDefault(); reveal(id); history.replaceState(null, '', '#' + encodeURIComponent(id)); }
});
if (location.hash.length > 1) {
  let id = location.hash.slice(1);
  try { id = decodeURIComponent(id); } catch (err) { id = ''; }
  if (id) setTimeout(() => reveal(id), 60);
}

// Tooltips for the chart (hover and keyboard focus).
const tip = $('#tip');
function placeTip(x, y) {
  const w = tip.offsetWidth, h = tip.offsetHeight;
  let left = x + 14, top = y + 16;
  if (left + w > innerWidth - 8) left = x - w - 14;
  if (top + h > innerHeight - 8) top = y - h - 12;
  tip.style.left = Math.max(8, left) + 'px';
  tip.style.top = Math.max(8, top) + 'px';
}
function showTip(t, x, y) { tip.textContent = t.dataset.tip; tip.hidden = false; placeTip(x, y); }
document.addEventListener('mouseover', e => { const t = e.target.closest && e.target.closest('[data-tip]'); if (t) showTip(t, e.clientX, e.clientY); });
document.addEventListener('mousemove', e => { if (!tip.hidden && e.target.closest && e.target.closest('[data-tip]')) placeTip(e.clientX, e.clientY); });
document.addEventListener('mouseout', e => {
  const t = e.target.closest && e.target.closest('[data-tip]');
  if (t && !t.contains(e.relatedTarget)) tip.hidden = true;
});
document.addEventListener('focusin', e => {
  const t = e.target.closest && e.target.closest('[data-tip]');
  if (!t) return;
  const r = t.getBoundingClientRect();
  showTip(t, r.left + r.width / 2, r.top);
});
document.addEventListener('focusout', () => { tip.hidden = true; });

// A frame is shown only when its sidecar IDs match the audit call. Navigate among visible frames.
const viewer = $('#frame-viewer');
if (viewer && typeof viewer.showModal === 'function') {
  const image = $('#frame-image'), caption = $('#frame-caption'), position = $('#frame-position');
  const prev = $('#frame-prev'), next = $('#frame-next');
  let frames = [], frameIndex = -1;
  const visibleFrames = () => $$('.step .thumb').filter(b => !b.closest('[hidden]') && b.closest('details')?.open);
  function showFrame(index) {
    frameIndex = Math.max(0, Math.min(frames.length - 1, index));
    const button = frames[frameIndex], step = button.closest('.step'), session = button.closest('.sess');
    image.src = $('img', button).src;
    const label = [session?.dataset.client, $('time', step).textContent, step.dataset.tool].filter(Boolean).join(' · ');
    image.alt = 'Recorded frame for ' + label;
    caption.textContent = label + (Number(button.dataset.masked) > 0 ? ' · ' + button.dataset.masked + ' protected window(s) masked' : '');
    position.textContent = (frameIndex + 1) + ' / ' + frames.length;
    prev.disabled = frameIndex === 0;
    next.disabled = frameIndex === frames.length - 1;
  }
  document.addEventListener('click', e => {
    const button = e.target.closest && e.target.closest('.thumb');
    if (!button) return;
    frames = visibleFrames();
    if (!frames.includes(button)) frames = [button];
    showFrame(frames.indexOf(button));
    viewer.showModal();
  });
  prev.addEventListener('click', () => showFrame(frameIndex - 1));
  next.addEventListener('click', () => showFrame(frameIndex + 1));
  $('#frame-close').addEventListener('click', () => viewer.close());
  viewer.addEventListener('keydown', e => {
    if (e.key === 'ArrowLeft') { e.preventDefault(); showFrame(frameIndex - 1); }
    else if (e.key === 'ArrowRight') { e.preventDefault(); showFrame(frameIndex + 1); }
  });
  viewer.addEventListener('close', () => { const button = frames[frameIndex]; if (button && document.contains(button)) button.focus(); });
}

// Keyboard shortcuts do not interrupt typing in a form control.
document.addEventListener('keydown', e => {
  if (e.defaultPrevented || e.ctrlKey || e.metaKey || e.altKey) return;
  const t = e.target;
  if (t && (t.tagName === 'INPUT' || t.tagName === 'SELECT' || t.tagName === 'TEXTAREA' || t.isContentEditable)) return;
  if (viewer && viewer.open) return;
  switch (e.key) {
    case '/': if (q) { e.preventDefault(); q.focus(); q.select(); } break;
    case 'j': e.preventDefault(); moveStep(1); break;
    case 'k': e.preventDefault(); moveStep(-1); break;
    case 'f': if (firstFailure) { e.preventDefault(); jumpFirstFailure(); } break;
    case 'e': e.preventDefault(); setAll(true); break;
    case 'c': e.preventDefault(); setAll(false); break;
    case 'p': if (probBtn) { e.preventDefault(); toggleProblems(); } break;
  }
});

syncControls();
apply();
})();
""";
}
