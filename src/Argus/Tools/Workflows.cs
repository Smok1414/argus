using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

/// <summary>
/// A recorded sequence of tool calls, replayed with `argus run` through the batch tool (so it stops at the first
/// failure and every step goes through the same guard, policy and approvals as a live call). Format, version 1:
/// <code>
/// { "argus_workflow": 1, "name": "...", "description": "...",
///   "params": { "text_1": { "description": "...", "default": "optional" } },
///   "steps": [ { "tool": "type", "args": { "target": "edit:Text editor", "text": "{{text_1}}" } } ] }
/// </code>
/// Typed text never lands in the file: the recorder turns it into a {{param}} that `argus run --param` fills in.
/// </summary>
internal sealed class Workflow
{
    public const int FormatVersion = 1;
    public const int MaxSteps = 100; // the batch tool's limit
    private static readonly Regex Placeholder = new(@"\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}", RegexOptions.CultureInvariant);
    private static readonly Regex ParamName = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string Name = "";
    public string Description = "";
    public readonly JsonObject Params = [];
    public readonly JsonArray Steps = [];

    public static Workflow Load(string path)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException e) { throw new FormatException($"{path} is not valid JSON: {e.Message}"); }
        if (root is not JsonObject o) throw new FormatException($"{path}: a workflow is a JSON object.");
        int version = o["argus_workflow"] is JsonValue v && v.TryGetValue(out int n) ? n : 0;
        if (version == 0) throw new FormatException($"{path} is not an Argus workflow (no \"argus_workflow\": {FormatVersion}).");
        if (version > FormatVersion) throw new FormatException($"{path} is workflow format {version}; this Argus reads format {FormatVersion}. Update Argus.");
        var wf = new Workflow
        {
            Name = o["name"]?.GetValueKind() == JsonValueKind.String ? o["name"]!.GetValue<string>() : Path.GetFileNameWithoutExtension(path),
            Description = o["description"]?.GetValueKind() == JsonValueKind.String ? o["description"]!.GetValue<string>() : "",
        };
        if (o["params"] is JsonObject ps)
        {
            foreach (var (name, spec) in ps)
            {
                if (!ParamName.IsMatch(name)) throw new FormatException($"Parameter name \"{name}\" must be letters, digits and _ (not starting with a digit).");
                if (spec is not (JsonObject or null)) throw new FormatException($"params.{name} must be an object.");
                wf.Params[name] = spec?.DeepClone() ?? new JsonObject();
            }
        }
        else if (o["params"] != null) throw new FormatException("params must be an object.");
        if (o["steps"] is not JsonArray steps || steps.Count == 0) throw new FormatException("steps must be a non-empty array.");
        if (steps.Count > MaxSteps) throw new FormatException($"{steps.Count} steps; a workflow runs as one batch of at most {MaxSteps}. Split it.");
        int i = 0;
        foreach (var step in steps)
        {
            i++;
            if (step is not JsonObject s || s["tool"]?.GetValueKind() != JsonValueKind.String || string.IsNullOrWhiteSpace(s["tool"]!.GetValue<string>()))
                throw new FormatException($"step {i}: needs \"tool\".");
            if (s["tool"]!.GetValue<string>() == "batch") throw new FormatException($"step {i}: a workflow step cannot be a batch.");
            if (s["args"] is not (JsonObject or null)) throw new FormatException($"step {i}: args must be an object.");
            foreach (Match m in Placeholder.Matches(s["args"]?.ToJsonString() ?? ""))
                if (!wf.Params.ContainsKey(m.Groups[1].Value))
                    throw new FormatException($"step {i} uses {{{{{m.Groups[1].Value}}}}}, which is not declared in params.");
            wf.Steps.Add(s.DeepClone());
        }
        return wf;
    }

    /// <summary>Refuse parameters this workflow does not declare (a typo would otherwise be silently ignored).</summary>
    public void CheckKnown(IReadOnlyDictionary<string, string> given)
    {
        var unknown = given.Keys.Where(k => !Params.ContainsKey(k)).ToList();
        if (unknown.Count > 0)
            throw new FormatException($"Unknown parameter{(unknown.Count > 1 ? "s" : "")} {string.Join(", ", unknown)}. This workflow takes: {(Params.Count == 0 ? "none" : string.Join(", ", Params.Select(p => p.Key)))}.");
    }

    /// <summary>The steps with every {{param}} filled in: given values first, then defaults. Missing or unknown → error.</summary>
    public JsonArray Bind(IReadOnlyDictionary<string, string> given)
    {
        CheckKnown(given);
        var values = new Dictionary<string, string>();
        var missing = new List<string>();
        foreach (var (name, spec) in Params)
        {
            if (given.TryGetValue(name, out var v)) values[name] = v;
            else if (spec?["default"] is JsonValue d && d.GetValueKind() == JsonValueKind.String) values[name] = d.GetValue<string>();
            else missing.Add(name);
        }
        if (missing.Count > 0)
            throw new FormatException("Missing " + string.Join(", ", missing.Select(m => $"--param {m}=<value>" + (Params[m]?["description"] is JsonValue dv ? $" ({dv})" : ""))));

        var bound = new JsonArray();
        foreach (var step in Steps)
        {
            var s = (JsonObject)step!;
            var call = new JsonObject { ["tool"] = s["tool"]!.GetValue<string>(), ["args"] = Fill(s["args"]?.DeepClone() ?? new JsonObject(), values) };
            if (s["continue_on_error"] is JsonValue c && c.GetValueKind() == JsonValueKind.True) call["continue_on_error"] = true;
            bound.Add(call);
        }
        return bound;
    }

    private static JsonNode Fill(JsonNode node, Dictionary<string, string> values)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList()) if (o[key] is { } child) o[key] = Fill(child, values);
                return o;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++) if (a[i] is { } child) a[i] = Fill(child.DeepClone(), values);
                return a;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                return JsonValue.Create(Placeholder.Replace(v.GetValue<string>(), m => values[m.Groups[1].Value]));
            default:
                return node;
        }
    }

    public void Save(string path)
    {
        var root = new JsonObject
        {
            ["argus_workflow"] = FormatVersion,
            ["name"] = Name,
            ["description"] = Description,
            ["params"] = Params.DeepClone(),
            ["steps"] = Steps.DeepClone(),
        };
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string tmp = full + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(Pretty) + "\n", new UTF8Encoding(false));
        File.Move(tmp, full, overwrite: true);
    }
}

/// <summary>
/// Turns the successful actions of a session into workflow steps, as they happen. Every step is converted into
/// something a later session can replay: element refs (e12) become a query by automation id or role and name, window
/// refs (w3) become the window's process, OCR refs (t4) become their text. Typed text, set values and written file
/// contents become {{params}}; their values are never written. Reads (see, find, screenshot, status…) are skipped.
/// </summary>
internal sealed class WorkflowRecorder
{
    private static readonly string[] Secrets = ["text", "value", "content"];
    private static readonly HashSet<string> SkipTools = ["identity", "batch"];
    private static readonly HashSet<string> BrowserReads = ["tabs", "read", "elements", "screenshot", "downloads", "diagnostics"];
    private static readonly HashSet<string> ExpectTools = ["click", "type", "key", "element", "app", "window", "drag", "scroll"];
    private readonly string _path;
    private readonly Workflow _wf;
    private readonly Desk _desk;
    private HashSet<IntPtr> _windowsBefore = [];
    private Func<string, ToolDef?> _tools = _ => null;
    /// <summary>Every value typed while recording (memory only): no later expectation may contain one.</summary>
    private readonly List<string> _typed = [];

    public WorkflowRecorder(string path, Desk desk)
    {
        _path = Path.GetFullPath(path);
        _desk = desk;
        // Recording into an existing workflow appends to it (one `argus call --record` per step).
        _wf = File.Exists(_path) ? Workflow.Load(_path) : new Workflow { Name = Path.GetFileNameWithoutExtension(_path), Description = $"Recorded by Argus {McpServer.Version} on {DateTime.Now:yyyy-MM-dd}." };
    }

    public void Attach(McpServer server)
    {
        _tools = server.Tool;
        var starting = server.CallStarting;
        server.CallStarting = input =>
        {
            starting?.Invoke(input);
            try { _windowsBefore = _desk.WindowSet(); } catch { _windowsBefore = []; }
        };
        server.CallCompleted += (ctx, result) =>
        {
            if (result.IsError) return;
            try { Record(ctx); }
            catch (Exception e) { Log.Warn("workflow recording: " + e.GetType().Name + ": " + e.Message); }
        };
    }

    private void Record(ToolCtx ctx)
    {
        int before = _wf.Steps.Count;
        if (ctx.Tool == "batch" && ctx.Args.ValueKind == JsonValueKind.Object && ctx.Args.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in steps.EnumerateArray())
                if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("tool", out var t) && t.ValueKind == JsonValueKind.String)
                    Add(t.GetString()!, s.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : default, synthesize: false);
        }
        else Add(ctx.Tool, ctx.Args, synthesize: true);
        if (_wf.Steps.Count != before) _wf.Save(_path);
    }

    private void Add(string tool, JsonElement args, bool synthesize)
    {
        var def = _tools(tool);
        if (tool.StartsWith("__", StringComparison.Ordinal) || SkipTools.Contains(tool)) return;
        string? action = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("action", out var ac) && ac.ValueKind == JsonValueKind.String ? ac.GetString() : null;
        if (def is { ReadOnly: true } && tool != "wait") return;
        if (tool == "browser" && action != null && BrowserReads.Contains(action)) return;

        var converted = args.ValueKind == JsonValueKind.Object ? (JsonObject)JsonNode.Parse(args.GetRawText())! : new JsonObject();
        var warnings = new List<string>();
        var typed = new List<(string value, string placeholder)>();
        int stepNo = _wf.Steps.Count + 1;
        foreach (var key in Secrets)
        {
            if (converted[key] is not JsonValue sv || sv.GetValueKind() != JsonValueKind.String) continue;
            string value = sv.GetValue<string>();
            if (value.Length == 0) continue;
            string name = NextParam(key);
            _wf.Params[name] = new JsonObject { ["description"] = $"{key} for step {stepNo} ({tool}{(action == null ? "" : " " + action)}{TargetNote(converted)})" };
            converted[key] = $"{{{{{name}}}}}";
            typed.Add((value, $"{{{{{name}}}}}"));
            _typed.Add(value);
        }
        if (converted["target"] is JsonValue tv && tv.GetValueKind() == JsonValueKind.String)
            converted["target"] = tool == "browser" ? BrowserTarget(tv.GetValue<string>(), warnings) : DesktopTarget(tv.GetValue<string>(), warnings);
        if (converted["window"] is JsonValue wv && wv.GetValueKind() == JsonValueKind.String)
            converted["window"] = WindowSelector(wv.GetValue<string>(), warnings);
        if (converted.ContainsKey("x") || converted.ContainsKey("y") || converted["path"] is JsonArray)
        {
            converted.Remove("shot");
            warnings.Add("pixel coordinates: replays only with the same window size, place and scaling; prefer a target");
        }
        if (converted["expect"] is JsonObject expect)
        {
            foreach (var key in expect.Select(p => p.Key).ToList())
                if (expect[key] is JsonValue ev && ev.GetValueKind() == JsonValueKind.String)
                {
                    string text = ev.GetValue<string>();
                    foreach (var (value, placeholder) in typed) text = text.Replace(value, placeholder, StringComparison.Ordinal);
                    if (tool != "browser" && key is "element" or "gone" && Uia.TryParseRef(text, out _)) text = DesktopTarget(text, warnings);
                    expect[key] = text;
                }
        }
        else if (synthesize && ExpectTools.Contains(tool))
        {
            // A step that opened one window is checked by that window on replay; a title with typed text is not used.
            // A launched app is checked by its process: its first title names whatever document it restored.
            try
            {
                var opened = _desk.Wins.List().Where(w => !_windowsBefore.Contains(w.Hwnd) && w.Title.Trim().Length > 0).ToList();
                string? check = opened.Count != 1 ? null
                    : tool == "app" ? Path.GetFileNameWithoutExtension(opened[0].Process)
                    : _typed.Any(t => opened[0].Title.Contains(t, StringComparison.OrdinalIgnoreCase)) ? null
                    : opened[0].Title.Trim();
                if (!string.IsNullOrEmpty(check)) converted["expect"] = new JsonObject { ["window"] = check };
            }
            catch { /* no expectation is better than a wrong one */ }
        }
        var step = new JsonObject { ["tool"] = tool, ["args"] = converted };
        if (warnings.Count > 0) step["warning"] = string.Join("; ", warnings);
        _wf.Steps.Add(step);
    }


    private string NextParam(string key)
    {
        for (int n = 1; ; n++) if (!_wf.Params.ContainsKey($"{key}_{n}")) return $"{key}_{n}";
    }

    private string TargetNote(JsonObject args) =>
        args["target"] is JsonValue t && t.GetValueKind() == JsonValueKind.String ? " into " + Txt.Clip(Describe(t.GetValue<string>()), 60) : "";

    private string Describe(string target)
    {
        if (Uia.TryParseRef(target, out int r) && _desk.Uia.NodeByRef(r) is { } node) return node.Name.Length > 0 ? $"{node.RoleName} \"{node.Name}\"" : node.RoleName;
        return target;
    }

    /// <summary>e12 → "#automationId" or "role:Name"; t4 → its text. Names and queries stay as they are.</summary>
    private string DesktopTarget(string target, List<string> warnings)
    {
        if (Uia.TryParseRef(target, out int r))
        {
            var node = _desk.Uia.NodeByRef(r);
            if (node == null) { warnings.Add($"{target} could not be resolved; replace it with a name"); return target; }
            if (node.Password) { warnings.Add($"{target} is a password field"); }
            if (node.AutoId.Length > 0 && !node.AutoId.All(char.IsDigit)) return "#" + node.AutoId;
            if (node.Name.Length > 0) return Roles.FromName(node.RoleName) > 0 ? $"{node.RoleName}:{node.Name}" : node.Name;
            warnings.Add($"{target} has no name or automation id; replace it with something that identifies it");
            return target;
        }
        if (target.Length > 1 && target[0] is 't' or 'T' && int.TryParse(target.AsSpan(1), out int tr) && _desk.OcrRefText(tr) is { } text)
            return text;
        return target;
    }

    private static string BrowserTarget(string target, List<string> warnings)
    {
        if (target.Length > 1 && target[0] is 'd' or 'D' && target[1..].All(char.IsDigit))
            warnings.Add($"{target} is a page element id that is only valid in the recorded session; replace it with visible text, \"input:Label\" or \"css:…\"");
        return target;
    }

    private string WindowSelector(string window, List<string> warnings)
    {
        var hwnd = _desk.Wins.HwndOfRef(window);
        if (hwnd == IntPtr.Zero) return window;
        if (!Native.IsWindow(hwnd)) { warnings.Add($"{window} was closed; replace it with the window's title or process"); return window; }
        return Path.GetFileNameWithoutExtension(_desk.Wins.Info(hwnd).Process);
    }
}
