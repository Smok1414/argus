using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Argus.Safety;

/// <summary>Append-only JSONL journal of everything the agent asked for and what happened. One file per day.</summary>
public sealed class Audit
{
    private readonly object _gate = new();
    private readonly string _dir;
    private readonly bool _enabled;
    private readonly bool _redact;
    private long _seq;

    public string Dir => _dir;
    /// <summary>Stable for this server process; disambiguates actions from concurrent MCP clients.</summary>
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    private readonly Queue<string> _recent = new();
    private static readonly Mutex JournalGate = new(false, @"Local\Argus.Audit.Journal");

    public Audit(Config cfg)
    {
        _enabled = cfg.Audit.Enabled;
        _redact = cfg.Audit.RedactText;
        _dir = cfg.Audit.Dir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "audit");
        if (_enabled) { try { Directory.CreateDirectory(_dir); } catch { } }
        if (_enabled && cfg.Audit.RetentionDays > 0)
        {
            try
            {
                var cutoff = DateTime.Now.Date.AddDays(-cfg.Audit.RetentionDays);
                foreach (var f in Directory.EnumerateFiles(_dir, "*.jsonl"))
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var day) && day < cutoff)
                        File.Delete(f);
            }
            catch { /* best effort */ }
        }
    }

    public void Record(string client, string tool, JsonElement args, bool ok, long ms, string summary, string? actionId = null)
    {
        var seq = Interlocked.Increment(ref _seq);
        bool links = tool == "window" && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String && action.GetString() is "links_preview" or "links_apply";
        // Never derive a redacted summary from page, field, shell or exception text. A result can contain a secret
        // which was not present in the arguments (for example the previous value of a field).
        if (_redact || links) summary = SafeSummary(tool, args, ok, summary);
        var oneLine = summary.Replace('\n', ' ');
        if (oneLine.Length > 300) oneLine = oneLine[..300] + "…";
        lock (_gate)
        {
            _recent.Enqueue($"#{seq} {DateTime.Now:HH:mm:ss} {tool} {(ok ? "ok" : "FAIL")} {ms}ms");
            while (_recent.Count > 12) _recent.Dequeue();
        }
        if (!_enabled) return;
        var node = new JsonObject
        {
            ["ts"] = DateTimeOffset.Now.ToString("o"),
            ["seq"] = seq,
            ["session_id"] = SessionId,
            ["action_id"] = actionId,
            ["client"] = client,
            ["tool"] = tool,
            ["args"] = links ? new JsonObject { ["action"] = args.GetProperty("action").GetString() } : Sanitize(args),
            ["ok"] = ok,
            ["ms"] = ms,
            ["result"] = oneLine,
        };
        var line = node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        lock (_gate)
        {
            Append(Path.Combine(_dir, $"{DateTime.Now:yyyy-MM-dd}.jsonl"), line);
        }
    }

    /// <summary>Every session appends to the same daily file: serialize across processes, and retry while a reader holds it.</summary>
    private static void Append(string path, string line)
    {
        bool held = false;
        try
        {
            try { held = JournalGate.WaitOne(5000); } catch (AbandonedMutexException) { held = true; }
            for (int attempt = 0; ; attempt++)
            {
                try { File.AppendAllText(path, line + "\n", new UTF8Encoding(false)); return; }
                catch (IOException) when (attempt < 3) { Thread.Sleep(50); }
            }
        }
        catch { /* never fail an action because the journal is unwritable */ }
        finally { if (held) try { JournalGate.ReleaseMutex(); } catch { } }
    }

    /// <summary>Something that happened to the session rather than a tool call (e.g. the person pressed stop).</summary>
    public void RecordEvent(string ev)
    {
        if (!_enabled) return;
        var node = new JsonObject { ["ts"] = DateTimeOffset.Now.ToString("o"), ["event"] = ev, ["session_id"] = SessionId };
        lock (_gate)
        {
            Append(Path.Combine(_dir, $"{DateTime.Now:yyyy-MM-dd}.jsonl"), node.ToJsonString());
        }
    }

    public string[] Recent() { lock (_gate) return _recent.ToArray(); }

    // Only protocol vocabulary is retained, never arbitrary strings supplied by a page or the model.
    private static readonly HashSet<string> Vocabulary = new(StringComparer.Ordinal)
    {
        "open", "close", "launch", "list", "read", "write", "append", "mkdir", "delete", "copy", "move", "info", "exists",
        "click", "type", "select", "navigate", "back", "forward", "reload", "tabs", "elements", "screenshot", "wait", "dialog",
        "upload", "downloads", "diagnostics", "scroll", "drag", "hover", "key", "get", "set", "status", "reset",
        "invoke", "toggle", "expand", "collapse", "set_value", "focus", "scroll_into_view", "text", "ocr", "tree", "table",
        "minimize", "maximize", "restore", "resize", "start", "stop", "problems", "all", "auto", "mouse", "physical", "uia",
        "keys", "paste", "unicode", "left", "right", "middle", "none", "down", "up", "delta", "agent", "yours",
        "load", "element", "gone", "url", "change", "download", "appears", "window", "window_gone", "clipboard",
    };

    private static string? SafeToken(JsonElement args, string key)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return null;
        string s = v.GetString() ?? "";
        return Vocabulary.Contains(s) || IsRef(s) ? s : null;
    }

    private static bool IsRef(string s) => s.Length is > 1 and <= 12 && s[0] is 'e' or 'd' or 'w' or 't' or 's' && s.AsSpan(1).ContainsAnyExceptInRange('0', '9') == false;

    /// <summary>Safe descriptions shared by the journal, live panel and report. Arbitrary values are counts only.</summary>
    public static string SafeSummary(string tool, JsonElement args, bool? ok = null, string? outcome = null)
    {
        var parts = new List<string> { tool };
        foreach (string key in new[] { "action", "target", "window", "method", "until" })
            if (SafeToken(args, key) is { } token) parts.Add(token);
        if (args.ValueKind == JsonValueKind.Object)
        {
            foreach (string key in new[] { "text", "content", "value", "command" })
                if (args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                    parts.Add($"{v.GetString()!.EnumerateRunes().Count()} characters");
            if (args.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array) parts.Add($"{steps.GetArrayLength()} steps");
        }
        string prefix = ok is true ? "OK " : ok is false ? "FAILED " : "";
        string reason = outcome == null ? "" : outcome.Contains("HALTED", StringComparison.Ordinal) ? "halted"
            : outcome.Contains("BUSY", StringComparison.Ordinal) ? "busy"
            : outcome.Contains("EXPECTATION NOT MET", StringComparison.Ordinal) ? "expectation not met"
            : outcome.Contains("awaiting human confirmation", StringComparison.Ordinal) ? "awaiting approval"
            : outcome.Contains("Refused", StringComparison.OrdinalIgnoreCase) ? "refused by policy"
            : outcome.Contains("declined", StringComparison.OrdinalIgnoreCase) ? "approval declined"
            : outcome.Contains("cancelled", StringComparison.OrdinalIgnoreCase) ? "cancelled" : "";
        return prefix + string.Join(" · ", parts) + (reason.Length == 0 ? "" : " · " + reason);
    }

    /// <summary>Cut the call's sensitive argument values (typed text, values, contents) out of a line of its result.</summary>
    public static string Scrub(string line, JsonElement args)
    {
        var secrets = new List<string>();
        void Walk(JsonElement v, string? name)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Object: foreach (var p in v.EnumerateObject()) Walk(p.Value, p.Name); break;
                case JsonValueKind.Array: foreach (var item in v.EnumerateArray()) Walk(item, name); break;
                case JsonValueKind.String:
                    if (name is "text" or "content" or "value" && v.GetString() is { Length: >= 2 } s) secrets.Add(s);
                    break;
            }
        }
        Walk(args, null);
        foreach (var s in secrets.OrderByDescending(s => s.Length))
        {
            line = line.Replace(s, "<redacted>", StringComparison.Ordinal);
            // Results quote values clipped: "abcdefgh…" — cut a clipped echo as well.
            if (s.Length > 12) line = line.Replace(s[..12], "<redacted>", StringComparison.Ordinal);
        }
        return line;
    }

    private JsonNode? Sanitize(JsonElement args) => args.ValueKind == JsonValueKind.Object ? Clean(args, null) : null;

    /// <summary>Copy the arguments; sensitive strings (typed text, clipboard, values) become their length — at any depth.</summary>
    private JsonNode? Clean(JsonElement v, string? name)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new JsonObject();
                foreach (var p in v.EnumerateObject()) o[p.Name] = Clean(p.Value, p.Name);
                return o;
            case JsonValueKind.Array:
                var a = new JsonArray();
                foreach (var item in v.EnumerateArray()) a.Add(Clean(item, name));
                return a;
            case JsonValueKind.String:
                var s = v.GetString() ?? "";
                if (_redact && !(name is "action" or "method" or "mode" or "button" or "direction" or "in" or "until" or "observe" && Vocabulary.Contains(s))
                    && !(name is "target" or "window" or "from" or "to" && IsRef(s))) return $"<{s.EnumerateRunes().Count()} chars redacted>";
                return s.Length > 2000 ? s[..2000] + $"…(+{s.Length - 2000})" : s;
            default:
                return JsonNode.Parse(v.GetRawText());
        }
    }
}
