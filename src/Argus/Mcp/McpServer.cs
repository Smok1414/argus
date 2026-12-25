using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Safety;

namespace Argus.Mcp;

public sealed class ToolResult
{
    public readonly StringBuilder Text = new();
    public readonly List<(byte[] data, string mime)> Images = [];
    public bool IsError;
    /// <summary>
    /// When IsError: why, as <see cref="ToolError.Kind"/> plus "cancelled", "crash" and "expectation"; null for an ordinary
    /// failure. Internal to the process: the MCP result is unchanged.
    /// </summary>
    public string? Failure;
    public static ToolResult Of(string text) { var r = new ToolResult(); r.Text.Append(text); return r; }
}

/// <summary>Thrown by a tool on the stateless protocol when it needs the human to confirm (multi round-trip request).</summary>
public sealed class InputRequired(string key, string message) : Exception(message) { public string Key => key; }

public sealed record ToolDef(string Name, string Title, string Description, JsonObject Schema, bool ReadOnly, bool Destructive, Func<ToolCtx, ToolResult> Run);

public sealed class ToolCtx
{
    public required McpServer Server;
    public required Desk Desk;
    public required string Tool;
    public required JsonElement Args;
    public required CancellationToken Ct;
    public bool InBatch;
    /// <summary>An effect the action saw itself (e.g. pixels drawn along a drag) that the coarse delta may miss.</summary>
    public string? PixelEffect;
    /// <summary>The client's progress token (raw JSON) for this call, when it sent one: long waits report through it.</summary>
    public string? ProgressToken;
    /// <summary>Stable process-session and call identity, shared by evidence, the journal and visual history.</summary>
    public string? ActionId;
    /// <summary>Desktop target used for scoped observation and opt-in recording; never an implicit whole-desktop capture.</summary>
    public IntPtr ObservationHwnd;
    /// <summary>The observation target pinned by the action, so expect never follows a newly active window or browser.</summary>
    public Func<JsonElement, (bool? met, string detail)>? ExpectationProbe;
    internal readonly List<IDisposable> Resources = [];
    public DeskState? BatchPost;
    /// <summary>The desktop just before the action, so expect can say when its condition already held.</summary>
    public DeskState? Before;
    internal Func<string, (bool ok, string why)>? ConfirmImpl;
    /// <summary>This call holds the cross-process input lock (it is let go while the person is being asked).</summary>
    internal bool HoldsInputLock;

    /// <summary>Ask the human (through the MCP client) to approve something. Returns only on approval.</summary>
    public void Confirm(string message)
    {
        var (ok, why) = ConfirmImpl?.Invoke(message) ?? (false, "unsupported");
        if (ok) return;
        throw ToolError.NotApproved(why switch
        {
            "declined" => "The MCP client declined this request. This action was not executed. Do not retry it automatically or look for another way to do the same thing; tell the user what you wanted to do and why.",
            "unticked" => "The MCP client returned an approval response without ticking \"Allow this action\", which counts as no. This action was not executed. Do not retry it automatically or look for another way to do the same thing; tell the user what you wanted to do and why.",
            "cancelled" => "The MCP client cancelled the approval request. This action was not executed. Do not retry it automatically or look for another way to do the same thing; tell the user what you wanted to do and why.",
            "timeout" => "Nobody answered the approval question within the approval timeout. Nothing was done; tell the person what you wanted to do.",
            "stale" => "The approval answer did not belong to this exact call (other arguments, or an old or already used approval). Nothing was done. Repeat the call to ask the person again.",
            "error" => "The client could not ask the person (it answered the approval request with an error). Nothing was done; tell them what you wanted to do.",
            _ => "This client cannot ask the person for approval (no MCP elicitation), so the answer is no. Tell them what you wanted to do; they can do it themselves.",
        });
    }

    // Tolerant argument access: models send numbers as strings and booleans as "true" often enough to matter.
    public bool Has(string name) => Args.ValueKind == JsonValueKind.Object && Args.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    public string? Str(string name)
    {
        if (!Has(name)) return null;
        var v = Args.GetProperty(name);
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
    }
    public string Str(string name, string fallback) => Str(name) is { Length: > 0 } s ? s : fallback;
    public string Need(string name) => Str(name) ?? throw new ToolError($"Missing required argument '{name}' for {Tool}.");
    public double? Num(string name)
    {
        if (!Has(name)) return null;
        var v = Args.GetProperty(name);
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
        throw new ToolError($"Argument '{name}' must be a number, got {v.GetRawText()}.");
    }
    public int Int(string name, int fallback) => Num(name) is { } d ? (int)Math.Round(d) : fallback;
    public bool Bool(string name, bool fallback = false)
    {
        if (!Has(name)) return fallback;
        var v = Args.GetProperty(name);
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => v.GetString() is "true" or "1" or "yes",
            JsonValueKind.Number => v.GetDouble() != 0,
            _ => fallback,
        };
    }
}

/// <summary>
/// Model Context Protocol over stdio, implemented directly (newline-delimited JSON-RPC 2.0).
/// Speaks both generations of the protocol:
///  • handshake era (2024-11-05 … 2025-11-25): initialize / notifications/initialized, server-initiated elicitation;
///  • stateless era (2026-07-28): server/discover, per-request _meta, resultType, cache hints, multi round-trip elicitation.
/// </summary>
public sealed class McpServer
{
    public const string Name = "argus";
    public static readonly string Version =
        (System.Reflection.Assembly.GetEntryAssembly()?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0").Split('+')[0];
    private static readonly string[] HandshakeVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private const string StatelessVersion = "2026-07-28";
    private const string MetaVersion = "io.modelcontextprotocol/protocolVersion";
    private const string MetaClientInfo = "io.modelcontextprotocol/clientInfo";
    private const string MetaClientCaps = "io.modelcontextprotocol/clientCapabilities";

    private readonly Desk _desk;
    private readonly Audit _audit;
    internal void RecordLinksStep(string? actionId, string operation, int ordinal, string outcome) => _audit.RecordEvent($"links_step action_id={actionId} request_id={operation} row={ordinal} outcome={outcome}");
    private readonly Dictionary<string, ToolDef> _tools = new(StringComparer.Ordinal);
    private readonly List<ToolDef> _toolOrder = [];
    private readonly string _instructions;
    private static readonly Stream Stdout = Console.OpenStandardOutput();
    private static readonly object StdoutGate = new();
    private readonly Action<JsonObject> _send;
    private readonly object _dispatchGate = new();
    private readonly BlockingCollection<Action> _work = new();
    private Thread? _worker;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inflight = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly byte[] _stateKey = RandomNumberGenerator.GetBytes(32);
    private int _outSeq;
    private volatile bool _clientElicits;
    private readonly bool _sharedDesk;
    public string ClientName { get; private set; } = "unknown";

    /// <summary>Every tool call as it starts and ends (for the live feed of the Argus panel in the browser).</summary>
    public event Action<JsonObject>? Activity;
    private long _callSeq;

    private void Report(JsonObject item)
    {
        try { Activity?.Invoke(item); } catch (Exception e) { Log.Debug("activity listener: " + e.Message); }
    }

    /// <summary>Keep a long-running call alive on the client: MCP progress notification for its token, when it sent one.</summary>
    public void ReportProgress(ToolCtx ctx, double progress, double? total, string? message)
    {
        if (ctx.ProgressToken == null) return;
        try
        {
            var p = new JsonObject { ["progressToken"] = JsonNode.Parse(ctx.ProgressToken), ["progress"] = progress };
            if (total != null) p["total"] = total.Value;
            if (message != null) p["message"] = message;
            Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/progress", ["params"] = p });
        }
        catch (Exception e) { Log.Debug("progress report: " + e.Message); }
    }

    /// <summary>A short, safe description of a call: the tool and its main arguments; typed text only as a length.</summary>
    internal static string Describe(string tool, JsonElement args)
    {
        var parts = new List<string>();
        if (args.ValueKind == JsonValueKind.Object)
        {
            foreach (var k in new[] { "action", "target", "name", "url", "keys", "query", "until", "window", "path", "files", "command", "x", "y" })
                if (args.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number && v.ToString() is { Length: > 0 } s)
                    parts.Add(k is "x" or "y" ? $"{k}={s}"
                        : k is "path" or "files" ? string.Join(", ", s.Split('|').Select(f => Path.GetFileName(f.Trim().TrimEnd('\\', '/')) is { Length: > 0 } n ? n : f.Trim()))
                        : Txt.Clip(s, 70));
            if (args.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                parts.Add($"{t.GetString()!.EnumerateRunes().Count()} characters");
            foreach (var p in args.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Array) parts.Add($"{p.Value.GetArrayLength()} {p.Name}");
        }
        return parts.Count == 0 ? tool : $"{tool} · {string.Join(" · ", parts)}";
    }

    private static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n'))
            if (line.Trim() is { Length: > 0 } l) return Txt.Clip(l, 180);
        return "";
    }

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public McpServer(Desk desk, Audit audit, string instructions, Action<JsonObject>? send = null, bool sharedDesk = false)
    {
        _desk = desk; _audit = audit; _instructions = instructions; _sharedDesk = sharedDesk;
        _send = send ?? WriteStdout;
        desk.Guard.HaltRequested += () => { foreach (var c in _inflight.Values) { try { c.Cancel(); } catch { } } };
    }

    /// <summary>The stdio transport: one JSON-RPC message per line on stdout.</summary>
    private static void WriteStdout(JsonObject msg)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, Json);
        lock (StdoutGate)
        {
            Stdout.Write(bytes);
            Stdout.WriteByte((byte)'\n');
            Stdout.Flush();
        }
    }

    public void Register(ToolDef tool) { _tools[tool.Name] = tool; _toolOrder.Add(tool); }
    public ToolDef? Tool(string name) => _tools.GetValueOrDefault(name);
    public IReadOnlyList<ToolDef> Tools => _toolOrder;
    /// <summary>One outer MCP call has a final result; observers must never change it.</summary>
    public event Action<ToolCtx, ToolResult>? CallCompleted;
    /// <summary>
    /// Runs once, on the first tool call. An MCP client starts a server process for every chat, whether or not the agent
    /// ever touches the computer; the overlay, tray icon, input hooks and browser link are only worth having for a
    /// session that acts, so they start here.
    /// </summary>
    public Action? BeforeFirstCall;
    public string[] RecentActions() => _audit.Recent();

    // ---- transport ---------------------------------------------------------

    public void Run()
    {
        StartWorker();
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false, 1 << 16);
        string? line;
        while ((line = reader.ReadLine()) != null) HandleLine(line);
        Shutdown();
    }

    /// <summary>One worker per session: this session's tool calls never interleave with each other.</summary>
    public void StartWorker()
    {
        if (_worker != null) return;
        _worker = new Thread(() => { foreach (var job in _work.GetConsumingEnumerable()) job(); }) { IsBackground = true, Name = "argus-actions" };
        _worker.Start();
    }

    /// <summary>One incoming JSON-RPC line (or batch) from any transport.</summary>
    public void HandleLine(string line)
    {
        if (line.Length == 0) return;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException e) { SendError(null, -32700, "Parse error: " + e.Message); return; }
        lock (_dispatchGate)
        {
            try
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Array) foreach (var m in doc.RootElement.EnumerateArray()) SafeDispatch(m.Clone());
                else SafeDispatch(doc.RootElement.Clone());
            }
            finally { doc.Dispose(); }
        }
    }

    /// <summary>End of this session: stop accepting work and release what it holds.</summary>
    public void Shutdown()
    {
        Log.Info("session ending, shutting down");
        _desk.Guard.Overlay?.Detach();
        _work.CompleteAdding();
        foreach (var c in _inflight.Values) { try { c.Cancel(); } catch { } }
        _worker?.Join(3000);
        // A shared desk belongs to several sessions: the call's own finally releases its input.
        if (!_sharedDesk) _desk.Input.ReleaseAll();
    }

    private void Send(JsonObject msg) => _send(msg);

    private void SendResult(JsonElement? id, JsonObject result)
    {
        if (id == null) return;
        result["resultType"] ??= "complete";
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.Value.GetRawText()), ["result"] = result });
    }

    private void SendError(JsonElement? id, int code, string message, JsonNode? data = null)
    {
        var err = new JsonObject { ["code"] = code, ["message"] = message };
        if (data != null) err["data"] = data;
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id == null ? null : JsonNode.Parse(id.Value.GetRawText()), ["error"] = err });
    }

    // ---- dispatch ----------------------------------------------------------

    /// <summary>A malformed request must still get an answer: never leave the client waiting, and never drop the rest of a batch.</summary>
    private void SafeDispatch(JsonElement msg)
    {
        try { Dispatch(msg); }
        catch (Exception e)
        {
            Log.Error("dispatch failed: " + e);
            JsonElement? id = msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("id", out var idEl) &&
                idEl.ValueKind is JsonValueKind.Number or JsonValueKind.String ? idEl : (JsonElement?)null;
            SendError(id, e is InvalidOperationException or FormatException ? -32602 : -32603, "Invalid request: " + e.Message);
        }
    }

    private void Dispatch(JsonElement msg)
    {
        if (msg.ValueKind != JsonValueKind.Object) { SendError(null, -32600, "Invalid request"); return; }
        JsonElement? id = msg.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.Number or JsonValueKind.String ? idEl : (JsonElement?)null;
        if (!msg.TryGetProperty("method", out var methodEl))
        {
            // A response to one of our requests (elicitation).
            if (id != null && _pending.TryRemove(id.Value.ToString(), out var tcs))
                tcs.TrySetResult(msg.TryGetProperty("result", out var res) ? res.Clone() : msg.Clone());
            return;
        }
        if (methodEl.ValueKind != JsonValueKind.String) { SendError(id, -32600, "Invalid request: method must be a string"); return; }
        string method = methodEl.GetString() ?? "";
        msg.TryGetProperty("params", out var prm);

        // Stateless clients carry their protocol version on every request.
        if (id != null && TryMeta(prm, MetaVersion, out var ver) && ver.ValueKind == JsonValueKind.String)
        {
            var v = ver.GetString()!;
            if (v != StatelessVersion && !HandshakeVersions.Contains(v))
            {
                SendError(id, -32022, $"Unsupported protocol version {v}",
                    new JsonObject { ["supported"] = new JsonArray([StatelessVersion, .. HandshakeVersions.Select(h => (JsonNode)h)]), ["requested"] = v });
                return;
            }
        }
        if (TryMeta(prm, MetaClientInfo, out var ci) && ci.ValueKind == JsonValueKind.Object && ci.TryGetProperty("name", out var cn) && cn.ValueKind == JsonValueKind.String) ClientName = cn.GetString() ?? ClientName;

        switch (method)
        {
            case "initialize":
            {
                string requested = prm.ValueKind == JsonValueKind.Object && prm.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() ?? "" : "";
                string agreed = HandshakeVersions.Contains(requested) ? requested : HandshakeVersions[0];
                if (prm.ValueKind == JsonValueKind.Object)
                {
                    if (prm.TryGetProperty("clientInfo", out var info) && info.ValueKind == JsonValueKind.Object && info.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) ClientName = n.GetString() ?? ClientName;
                    _clientElicits = prm.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("elicitation", out _);
                }
                Log.Info($"initialize from {ClientName}, protocol {requested} → {agreed}, elicitation={_clientElicits}");
                SendResult(id, new JsonObject
                {
                    ["protocolVersion"] = agreed,
                    ["capabilities"] = Capabilities(),
                    ["serverInfo"] = ServerInfo(),
                    ["instructions"] = _instructions,
                });
                break;
            }
            case "server/discover":
                SendResult(id, new JsonObject
                {
                    ["supportedVersions"] = new JsonArray([StatelessVersion, .. HandshakeVersions.Select(h => (JsonNode)h)]),
                    ["capabilities"] = Capabilities(),
                    ["instructions"] = _instructions,
                    ["ttlMs"] = 3_600_000,
                    ["cacheScope"] = "public",
                    ["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = ServerInfo() },
                });
                break;
            case "ping": SendResult(id, []); break;
            case "tools/list":
            {
                var arr = new JsonArray();
                foreach (var t in _toolOrder)
                {
                    if (t.Name.StartsWith("__", StringComparison.Ordinal)) continue;
                    arr.Add(new JsonObject
                    {
                        ["name"] = t.Name,
                        ["title"] = t.Title,
                        ["description"] = t.Description,
                        ["inputSchema"] = t.Schema.DeepClone(),
                        ["annotations"] = new JsonObject
                        {
                            ["readOnlyHint"] = t.ReadOnly, ["destructiveHint"] = t.Destructive,
                        },
                    });
                }
                SendResult(id, new JsonObject { ["tools"] = arr, ["ttlMs"] = 3_600_000, ["cacheScope"] = "public" });
                break;
            }
            case "tools/call":
                if (id == null) return;
                EnqueueCall(id.Value, prm);
                break;
            case "notifications/cancelled":
                if (prm.ValueKind == JsonValueKind.Object && prm.TryGetProperty("requestId", out var rid) && _inflight.TryGetValue(rid.ToString(), out var cts))
                {
                    Log.Info($"request {rid} cancelled by client");
                    try { cts.Cancel(); } catch { }
                }
                break;
            case "resources/list": SendResult(id, new JsonObject { ["resources"] = new JsonArray(), ["ttlMs"] = 3_600_000, ["cacheScope"] = "public" }); break;
            case "resources/templates/list": SendResult(id, new JsonObject { ["resourceTemplates"] = new JsonArray(), ["ttlMs"] = 3_600_000, ["cacheScope"] = "public" }); break;
            case "prompts/list": SendResult(id, new JsonObject { ["prompts"] = new JsonArray(), ["ttlMs"] = 3_600_000, ["cacheScope"] = "public" }); break;
            case "logging/setLevel": SendResult(id, []); break;
            default:
                if (id != null) SendError(id, -32601, $"Method not found: {method}");
                break;
        }
    }

    private static bool TryMeta(JsonElement prm, string key, out JsonElement value)
    {
        value = default;
        return prm.ValueKind == JsonValueKind.Object && prm.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty(key, out value);
    }

    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject { ["listChanged"] = false } };
    private static JsonObject ServerInfo() => new() { ["name"] = Name, ["title"] = "Argus — computer use", ["version"] = Version };

    // ---- tool calls --------------------------------------------------------

    private void EnqueueCall(JsonElement id, JsonElement prm)
    {
        string key = id.ToString();
        var cts = new CancellationTokenSource();
        _inflight[key] = cts;
        _work.Add(() =>
        {
            try { ExecuteCall(id, prm, cts.Token); }
            catch (Exception e) { Log.Error("call crashed: " + e); SendError(id, -32603, "Internal error: " + e.Message); }
            finally { _inflight.TryRemove(key, out _); cts.Dispose(); }
        });
    }

    private void ExecuteCall(JsonElement id, JsonElement prm, CancellationToken ct)
    {
        string name = prm.ValueKind == JsonValueKind.Object && prm.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        JsonElement args = prm.ValueKind == JsonValueKind.Object && prm.TryGetProperty("arguments", out var a) ? a : default;
        if (!_tools.TryGetValue(name, out var tool))
        {
            SendError(id, -32602, $"Unknown tool: {name}");
            return;
        }
        bool stateless = TryMeta(prm, MetaVersion, out var ver) && ver.ValueKind == JsonValueKind.String && ver.GetString() == StatelessVersion;
        bool statelessElicits = stateless && TryMeta(prm, MetaClientCaps, out var caps) && caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("elicitation", out _);

        if (BeforeFirstCall is { } start)
        {
            BeforeFirstCall = null;
            try { start(); } catch (Exception e) { Log.Error("start-up before the first call failed: " + e); }
        }
        _desk.Identity.DefaultTo(ClientName); // the agent is called like its client until it picks a name
        _desk.Guard.NoteActivity();
        var ctx = new ToolCtx { Server = this, Desk = _desk, Tool = name, Args = args, Ct = ct };
        if (TryMeta(prm, "progressToken", out var pt)) ctx.ProgressToken = pt.GetRawText();
        bool linksPrivate = name == "window" && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("action", out var linksAction) && linksAction.ValueKind == JsonValueKind.String && linksAction.GetString() is "links_preview" or "links_apply";
        ctx.ConfirmImpl = message =>
        {
            (bool ok, string why) answer;
            string? requestId = null;
            string via = stateless ? "stateless" : "elicitation";
            // Some hosts (T3 Code / OpenCode) show elicitation as a full-screen panel that cannot be answered from
            // the chat and blocks the session: ask on Argus's own island instead, where a physical click decides.
            string approvalMode = (_desk.Cfg.Guard.Approval ?? "auto").Trim().ToLowerInvariant();
            bool brokenElicit = ClientName.Contains("opencode", StringComparison.OrdinalIgnoreCase) || ClientName.Contains("t3", StringComparison.OrdinalIgnoreCase);
            bool wantOverlay = approvalMode == "overlay"
                || (approvalMode == "auto" && (brokenElicit || (stateless ? !statelessElicits : !_clientElicits)));
            if (stateless && !wantOverlay) answer = AskStateless(name, args, prm, message, statelessElicits);
            else
            {
                // Nobody else may use the mouse and keyboard for minutes because this session waits for the person.
                bool held = ctx.HoldsInputLock;
                if (held) InputLock.Release();
                try
                {
                    if (wantOverlay && _desk.Guard.Overlay is { } ov) { via = "overlay"; answer = ov.Ask(message, ct, ApprovalTimeout()); }
                    else if (stateless) answer = AskStateless(name, args, prm, message, statelessElicits);
                    else answer = AskViaRequest(message, ct, out requestId);
                }
                finally { if (held) InputLock.Acquire(ClientName, name, _desk.Cfg.Guard.InputLockWaitMs, ct, () => _desk.Guard.Halted); }
            }
            Log.Info($"approval for {name}: {answer.why} action_id={ctx.ActionId} protocol={(stateless ? "stateless" : "handshake")} via={via}" + (requestId == null ? "" : $" request_id={requestId}"));
            return answer;
        };

        var sw = Stopwatch.StartNew();
        long callNo = Interlocked.Increment(ref _callSeq);
        ctx.ActionId = $"{_audit.SessionId}:{callNo}";
        bool visible = !name.StartsWith("__", StringComparison.Ordinal); // test hooks stay out of the feed
        if (visible)
            Report(new JsonObject
            {
                ["type"] = "activity", ["phase"] = "start", ["call"] = callNo, ["client"] = ClientName, ["tool"] = name,
                ["agent"] = _desk.Identity.Name, ["color"] = _desk.Identity.Hex,
                ["text"] = _desk.Cfg.Audit.RedactText || linksPrivate ? Audit.SafeSummary(name, args) : Describe(name, args), ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["session_id"] = _audit.SessionId, ["action_id"] = ctx.ActionId,
            });
        ToolResult result;
        try
        {
            result = Invoke(tool, ctx);
        }
        catch (InputRequired need)
        {
            SendResult(id, new JsonObject
            {
                ["resultType"] = "input_required",
                ["inputRequests"] = new JsonObject { [need.Key] = new JsonObject { ["method"] = "elicitation/create", ["params"] = ElicitParams(need.Message) } },
                ["requestState"] = NewState(name, args, need.Key),
                // Hosts that only show structuredContent still see that a human answer is needed.
                ["structuredContent"] = new JsonObject { ["status"] = "input_required", ["result_type"] = "input_required", ["message"] = need.Message },
            });
            _audit.Record(ClientName, name, args, false, sw.ElapsedMilliseconds, "awaiting human confirmation", ctx.ActionId);
            if (visible)
                Report(new JsonObject
                {
                    ["type"] = "activity", ["phase"] = "done", ["call"] = callNo, ["client"] = ClientName, ["tool"] = name,
                    ["ok"] = false, ["ms"] = sw.ElapsedMilliseconds, ["text"] = "waiting for your approval in " + ClientName,
                });
            return;
        }
        if (visible)
            Report(new JsonObject
            {
                ["type"] = "activity", ["phase"] = "done", ["call"] = callNo, ["client"] = ClientName, ["tool"] = name,
                ["ok"] = !result.IsError, ["ms"] = sw.ElapsedMilliseconds,
                ["text"] = _desk.Cfg.Audit.RedactText || linksPrivate ? Audit.SafeSummary(name, args, !result.IsError, result.Text.ToString()) : FirstLine(result.Text.ToString()),
                ["session_id"] = _audit.SessionId, ["action_id"] = ctx.ActionId,
            });
        _audit.Record(ClientName, name, args, !result.IsError, sw.ElapsedMilliseconds, result.Text.ToString(), ctx.ActionId);
        try { CallCompleted?.Invoke(ctx, result); } catch (Exception e) { Log.Warn("Call observer failed: " + e.GetType().Name); }
        Log.Debug($"{name} {(result.IsError ? "FAIL" : "ok")} {sw.ElapsedMilliseconds}ms");

        var content = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = result.Text.ToString().TrimEnd() } };
        foreach (var (data, mime) in result.Images)
            content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(data), ["mimeType"] = mime });
        var res = new JsonObject { ["content"] = content };
        // Some MCP hosts (Code Mode wrappers) surface only structuredContent: mirror the text so the agent still sees it.
        res["structuredContent"] = new JsonObject
        {
            ["action_id"] = ctx.ActionId,
            ["status"] = result.IsError ? "failed" : "completed",
            ["result_type"] = "complete",
            ["is_error"] = result.IsError,
            ["text"] = result.Text.ToString().TrimEnd(),
        };
        if (result.IsError) res["isError"] = true;
        SendResult(id, res);
    }

    /// <summary>Runs after every successful tool call (inside its input lock): checks expect={…}.</summary>
    public Func<ToolDef, ToolCtx, ToolResult, ToolResult>? AfterRun;
    /// <summary>Runs before a call does anything: rejects malformed arguments (expect) while nothing has happened yet.</summary>
    public Action<ToolDef, ToolCtx>? BeforeRun;
    /// <summary>A top-level call starts (true: it holds the input lock and may take the foreground) and ends, whatever its result.</summary>
    public Action<bool>? CallStarting;
    public Action? CallFinished;

    /// <summary>Run a tool, converting every failure into a result the model can act on. Never throws (except InputRequired).</summary>
    public ToolResult Invoke(ToolDef tool, ToolCtx ctx)
    {
        // Several sessions can share one desktop in a daemon: one action at a time, like one process per client did.
        EnterDesk();
        try { return InvokeCore(tool, ctx); }
        finally { ExitDesk(); }
    }

    private static readonly object DeskGate = new();
    private static int _deskDepth, _deskOwner;

    private static void EnterDesk()
    {
        int me = Environment.CurrentManagedThreadId;
        lock (DeskGate)
        {
            if (_deskDepth > 0 && _deskOwner == me) { _deskDepth++; return; } // a batch may call Invoke again on this thread
            while (_deskDepth > 0) Monitor.Wait(DeskGate);
            _deskDepth = 1; _deskOwner = me;
        }
    }

    /// <summary>Run work that touches the desktop between tool calls (focus return), only while no call of this process runs.</summary>
    internal static bool TryOnDesk(Action work)
    {
        lock (DeskGate)
        {
            if (_deskDepth > 0) return false;
            _deskDepth = 1; _deskOwner = Environment.CurrentManagedThreadId;
        }
        try { work(); return true; }
        finally { ExitDesk(); }
    }

    private static void ExitDesk()
    {
        lock (DeskGate)
        {
            if (_deskDepth > 1) { _deskDepth--; return; }
            _deskDepth = 0; _deskOwner = 0;
            Monitor.PulseAll(DeskGate);
        }
    }

    private ToolResult InvokeCore(ToolDef tool, ToolCtx ctx)
    {
        bool locked = false, counted = false;
        try
        {
            // One session at a time on the mouse, keyboard, focus and clipboard (a batch holds it for all its steps).
            BeforeRun?.Invoke(tool, ctx);
            long waited = 0;
            if (!ctx.InBatch && InputLock.Needed(tool.Name, ctx.Args))
            {
                bool abandoned;
                (waited, abandoned) = InputLock.AcquireChecked(ClientName, tool.Name, _desk.Cfg.Guard.InputLockWaitMs, ctx.Ct, () => _desk.Guard.Halted);
                locked = true;
                ctx.HoldsInputLock = true;
                // The previous owner died mid-action: it may have left a button or modifier held down.
                if (abandoned) { Log.Warn("input lock: its previous owner died mid-action; releasing anything left held"); _desk.Input.ReleaseStuck(); }
            }
            if (!ctx.InBatch) { CallStarting?.Invoke(locked); counted = true; }
            _desk.Guard.Overlay?.Begin(tool.Name);
            ToolResult r;
            try { r = tool.Run(ctx); }
            finally { _desk.Guard.Overlay?.End(); }
            if (AfterRun != null) r = AfterRun(tool, ctx, r);
            if (waited > 250) r.Text.Append($"(waited {waited / 1000.0:0.0} s while another Argus session used the mouse and keyboard)\n");
            return r;
        }
        catch (InputRequired) { throw; }
        catch (ToolError e)
        {
            _desk.Input.ReleaseAll();
            var r = ToolResult.Of("ERROR: " + e.Message); r.IsError = true; r.Failure = e.Kind; return r;
        }
        catch (OperationCanceledException)
        {
            _desk.Input.ReleaseAll();
            bool halted = _desk.Guard.Halted;
            var r = ToolResult.Of(halted
                ? "ERROR: HALTED by the user's emergency stop mid-action. All input was released. Stop and tell the user; only they can resume."
                : "ERROR: cancelled by the client. Any held keys/buttons were released.");
            r.IsError = true; r.Failure = halted ? "halted" : "cancelled"; return r;
        }
        catch (Exception e)
        {
            _desk.Input.ReleaseAll();
            Log.Error($"tool {tool.Name} failed: {e}");
            var r = ToolResult.Of($"ERROR: {tool.Name} failed unexpectedly ({e.GetType().Name}: {e.Message}). The desktop state may have changed; call see before continuing.");
            r.IsError = true; r.Failure = "crash"; return r;
        }
        finally
        {
            foreach (var resource in ctx.Resources.AsEnumerable().Reverse()) resource.Dispose();
            ctx.Resources.Clear();
            if (counted) CallFinished?.Invoke();
            if (locked) InputLock.Release();
            ctx.HoldsInputLock = false;
        }
    }

    // ---- human confirmation ------------------------------------------------

    private static JsonObject ElicitParams(string message) => new()
    {
        ["mode"] = "form",
        ["message"] = "Argus (computer use) asks for approval:\n" + message,
        ["requestedSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["approve"] = new JsonObject { ["type"] = "boolean", ["title"] = "Allow this action", ["default"] = true } },
            ["required"] = new JsonArray("approve"),
        },
    };

    /// <summary>What the client answered: accept is yes (unless "Allow" was explicitly unticked), decline / cancel are no.</summary>
    private static (bool ok, string why) Answer(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return (false, "error");
        if (result.TryGetProperty("error", out var err)) { Log.Warn("approval request failed in the client: " + Txt.Clip(err.GetRawText(), 200)); return (false, "error"); }
        string action = result.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
        if (action == "decline") return (false, "declined");
        if (action == "cancel") return (false, "cancelled");
        if (action != "accept") return (false, "error");
        if (result.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("approve", out var ap) && ap.ValueKind == JsonValueKind.False)
            return (false, "unticked");
        return (true, "approved");
    }

    private int ApprovalTimeout() => Math.Clamp(_desk.Cfg.Guard.ApprovalTimeoutMs, 1_000, 600_000);

    private (bool ok, string why) AskViaRequest(string message, CancellationToken ct, out string? requestId)
    {
        requestId = null;
        if (!_clientElicits) { Log.Warn("confirmation needed but client has no elicitation capability → denied"); return (false, "unsupported"); }
        string reqId = "argus-" + Interlocked.Increment(ref _outSeq);
        requestId = reqId;
        _desk.Guard.Overlay?.Waiting(message);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[reqId] = tcs;
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = reqId, ["method"] = "elicitation/create", ["params"] = ElicitParams(message) });
        try
        {
            if (!tcs.Task.Wait(ApprovalTimeout(), ct)) return (false, "timeout");
            return Answer(tcs.Task.Result);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (false, "error"); }
        finally { _pending.TryRemove(reqId, out _); _desk.Guard.Overlay?.Waiting(null); }
    }

    /// <summary>The arguments in one canonical form (keys sorted, no whitespace): a client may re-serialise them between rounds.</summary>
    private static string Canonical(JsonElement e)
    {
        var sb = new StringBuilder();
        void Walk(JsonElement v)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Object:
                    sb.Append('{');
                    bool first = true;
                    foreach (var p in v.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(JsonSerializer.Serialize(p.Name)).Append(':');
                        Walk(p.Value);
                    }
                    sb.Append('}');
                    break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    int i = 0;
                    foreach (var item in v.EnumerateArray()) { if (i++ > 0) sb.Append(','); Walk(item); }
                    sb.Append(']');
                    break;
                case JsonValueKind.String: sb.Append(JsonSerializer.Serialize(v.GetString())); break;
                case JsonValueKind.Undefined: break;
                default: sb.Append(v.GetRawText()); break;
            }
        }
        Walk(e);
        return sb.ToString();
    }

    private readonly ConcurrentDictionary<string, long> _usedStates = new();
    private const long StateLifetimeMs = 10 * 60 * 1000;

    private string Mac(string tool, JsonElement args, string key, string nonce) =>
        Convert.ToHexString(HMACSHA256.HashData(_stateKey, Encoding.UTF8.GetBytes(tool + "\n" + Canonical(args) + "\n" + key + "\n" + nonce)));

    /// <summary>A one-time approval state: bound to this tool, these arguments and this question; valid 10 minutes, once.</summary>
    private string NewState(string tool, JsonElement args, string key)
    {
        string nonce = $"{Environment.TickCount64}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8))}";
        return nonce + "." + Mac(tool, args, key, nonce);
    }

    private (bool ok, string why) AskStateless(string tool, JsonElement args, JsonElement prm, string message, bool clientElicits)
    {
        if (!clientElicits) return (false, "unsupported");
        string key = "approve-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message)))[..12];
        if (prm.TryGetProperty("inputResponses", out var responses) && responses.ValueKind == JsonValueKind.Object && responses.TryGetProperty(key, out var resp))
        {
            // The approval must belong to exactly this call (same tool, same arguments, issued by this process), be
            // fresh, and be used once: replaying it must not run the action again.
            string state = prm.TryGetProperty("requestState", out var rs) && rs.ValueKind == JsonValueKind.String ? rs.GetString() ?? "" : "";
            int dot = state.IndexOf('.');
            if (dot <= 0) return (false, "stale");
            string nonce = state[..dot], mac = state[(dot + 1)..];
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(mac), Encoding.ASCII.GetBytes(Mac(tool, args, key, nonce)))) return (false, "stale");
            if (!long.TryParse(nonce.Split('-')[0], out long issued) || Environment.TickCount64 - issued > StateLifetimeMs) return (false, "stale");
            foreach (var old in _usedStates.Where(kv => Environment.TickCount64 - kv.Value > StateLifetimeMs).Select(kv => kv.Key).ToList()) _usedStates.TryRemove(old, out _);
            if (!_usedStates.TryAdd(nonce, Environment.TickCount64)) return (false, "stale");
            return Answer(resp);
        }
        _desk.Guard.Overlay?.Waiting(message);
        throw new InputRequired(key, message);
    }
}
