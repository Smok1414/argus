using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Safety;
using Argus.Tools;

namespace Argus.Mcp;

/// <summary>
/// `argus call` and `argus run`: tool calls from a terminal or a script, through the same server, guard, policy,
/// approvals and audit as an MCP client. Exit codes say what happened, so a script can branch on them.
/// </summary>
internal static class Cli
{
    public const int Ok = 0, Failed = 1, Usage = 2, Refused = 3, Halted = 4, Busy = 5;

    private const string CallUsage =
        "argus call <tool> [<json arguments> | -] [--json] [--images <dir>] [--record <workflow.json>]\n" +
        "  Runs one tool call like an MCP client would. '-' reads the arguments from stdin.\n" +
        "  An action that needs approval is asked on the Argus island at the top of the screen; if it cannot be asked, it is refused.\n" +
        "  --json     print the MCP result object instead of its text\n" +
        "  --images   save returned images into this folder\n" +
        "  --record   append the call to a workflow file (typed text becomes a {{param}})\n" +
        ExitCodes;

    private const string RunUsage =
        "argus run <workflow.json> [--param name=value]... [--dry-run] [--json]\n" +
        "  Replays a workflow as one batch: it stops at the first step that fails or whose expect is not met.\n" +
        "  --dry-run  list the steps and parameters without running anything\n" +
        ExitCodes;

    private const string ExitCodes =
        "  Exit codes: 0 done, 1 failed (or an expectation was not met), 2 usage error, 3 refused by policy or not approved,\n" +
        "  4 halted by the emergency stop, 5 busy (another session holds the mouse and keyboard).";

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Call(Config cfg, string? configPath, string instructions, string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h") { Console.Out.WriteLine(CallUsage); return args.Length == 0 ? Usage : Ok; }
        string tool = args[0];
        string? argsText = null, imagesDir = null, recordPath = null;
        bool json = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json": json = true; break;
                case "--images" when i + 1 < args.Length: imagesDir = args[++i]; break;
                case "--record" when i + 1 < args.Length: recordPath = args[++i]; break;
                default:
                    if (argsText == null && !args[i].StartsWith("--", StringComparison.Ordinal)) { argsText = args[i]; break; }
                    return UsageError($"unexpected argument {args[i]}", CallUsage);
            }
        }
        // UTF-8 whatever the console code page is; a byte order mark (Windows PowerShell sends one when the console
        // input code page is UTF-8) is skipped.
        if (argsText == "-")
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
            argsText = stdin.ReadToEnd();
        }
        JsonObject callArgs;
        try { callArgs = JsonNode.Parse(string.IsNullOrWhiteSpace(argsText) ? "{}" : argsText) as JsonObject ?? throw new FormatException("the arguments must be a JSON object, e.g. '{\"action\":\"list\"}'"); }
        catch (Exception e) when (e is JsonException or FormatException) { return UsageError("bad arguments: " + e.Message, CallUsage); }

        return WithSession(cfg, configPath, instructions, (session, desk, ct) =>
        {
            if (session.Server.Tool(tool) == null)
                return UsageError($"unknown tool \"{tool}\". Tools: {string.Join(", ", session.Server.Tools.Where(t => !t.Name.StartsWith("__", StringComparison.Ordinal)).Select(t => t.Name))}", null);
            if (recordPath != null)
            {
                try { new WorkflowRecorder(recordPath, desk).Attach(session.Server); }
                catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return UsageError("--record: " + e.Message, null); }
            }
            var (reply, result) = session.Call(tool, callArgs, ct);
            Print(reply, json, imagesDir, tool);
            return Code(reply, result);
        });
    }

    public static int Run(Config cfg, string? configPath, string instructions, string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h") { Console.Out.WriteLine(RunUsage); return args.Length == 0 ? Usage : Ok; }
        string path = args[0];
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        bool dry = false, json = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--param" when i + 1 < args.Length:
                    string kv = args[++i];
                    int eq = kv.IndexOf('=');
                    if (eq <= 0) return UsageError($"--param needs name=value, got \"{kv}\"", RunUsage);
                    given[kv[..eq]] = kv[(eq + 1)..];
                    break;
                case "--dry-run": dry = true; break;
                case "--json": json = true; break;
                default: return UsageError($"unexpected argument {args[i]}", RunUsage);
            }
        }
        Workflow wf;
        JsonArray steps = [];
        try
        {
            wf = Workflow.Load(path);
            wf.CheckKnown(given);
            if (!dry) steps = wf.Bind(given);
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { return UsageError(e.Message, null); }

        if (dry)
        {
            Write(w =>
            {
                w.WriteLine($"Workflow \"{wf.Name}\"{(wf.Description.Length > 0 ? " — " + wf.Description : "")}");
                foreach (var (name, spec) in wf.Params)
                    w.WriteLine($"  param {name}: {(given.ContainsKey(name) ? "given" : spec?["default"] is JsonValue ? "default" : "MISSING")}{(spec?["description"] is JsonValue d ? " — " + d : "")}");
                int n = 0;
                // The steps as written, placeholders and all: parameter values are not echoed.
                foreach (var step in wf.Steps)
                    w.WriteLine($"{++n}. {step!["tool"]} {step["args"]?.ToJsonString(Pretty).Replace("\n", " ").Replace("  ", "") ?? "{}"}{(step["warning"] is JsonValue warn ? "   ⚠ " + warn : "")}");
            });
            return Ok;
        }
        return WithSession(cfg, configPath, instructions, (session, _, ct) =>
        {
            // Each step reports its own line; no whole-desktop delta (and no capture of the screen) around the batch.
            var (reply, result) = session.Call("batch", new JsonObject { ["steps"] = steps, ["observe"] = "none" }, ct);
            Print(reply, json, null, "batch");
            return Code(reply, result);
        });
    }

    private static int WithSession(Config cfg, string? configPath, string instructions, Func<LocalSession, Desk, CancellationToken, int> work)
    {
        using var guard = GuardRuntime.Create(cfg, configPath);
        var desk = new Desk(cfg, guard);
        using var recorder = new Recorder(cfg.Recording, Recorder.BlackoutFor(desk));
        using var env = new SessionEnv(cfg, desk, guard, recorder);
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; try { cts.Cancel(); } catch { } };
        Console.CancelKeyPress += onCancel;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => desk.Input.ReleaseAll();
        try
        {
            using var session = new LocalSession(env, instructions);
            return work(session, desk, cts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            desk.Input.ReleaseAll();
        }
    }

    /// <summary>The exit code for a reply: the tool's own failure kind when it ran, JSON-RPC errors otherwise.</summary>
    private static int Code(JsonObject reply, ToolResult? result)
    {
        if (reply["error"] is JsonObject err)
            return err["code"] is JsonValue c && c.TryGetValue(out int code) && code is -32602 or -32601 ? Usage : Failed;
        if (result == null) return reply["result"]?["isError"] is JsonValue ie && ie.GetValueKind() == JsonValueKind.True ? Failed : Ok;
        if (!result.IsError) return Ok;
        return result.Failure switch
        {
            "refused" or "not_approved" => Refused,
            "halted" => Halted,
            "busy" => Busy,
            _ => Failed,
        };
    }

    private static void Print(JsonObject reply, bool json, string? imagesDir, string tool)
    {
        var saved = new List<string>();
        int skipped = 0;
        if (reply["result"]?["content"] is JsonArray content)
        {
            int n = 0;
            foreach (var item in content)
            {
                if (item?["type"]?.GetValue<string>() != "image") continue;
                n++;
                if (imagesDir == null) { skipped++; continue; }
                string mime = item["mimeType"]?.GetValue<string>() ?? "image/png";
                string file = Path.Combine(Path.GetFullPath(imagesDir), $"{tool}-{DateTime.Now:yyyyMMdd-HHmmss}-{n}.{(mime.EndsWith("jpeg", StringComparison.Ordinal) ? "jpg" : mime.Split('/')[^1])}");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, Convert.FromBase64String(item["data"]!.GetValue<string>()));
                saved.Add(file);
            }
        }
        Write(w =>
        {
            if (json) { w.WriteLine((reply["result"] ?? reply["error"])!.ToJsonString(Pretty)); return; }
            if (reply["error"] is JsonObject err) { w.WriteLine("ERROR: " + err["message"]); return; }
            foreach (var item in (reply["result"]?["content"] as JsonArray) ?? [])
                if (item?["type"]?.GetValue<string>() == "text") w.WriteLine(item["text"]!.GetValue<string>());
            foreach (var f in saved) w.WriteLine("image saved: " + f);
            if (skipped > 0) w.WriteLine($"({skipped} image{(skipped > 1 ? "s" : "")} not shown; --images <dir> saves {(skipped > 1 ? "them" : "it")})");
        });
    }

    /// <summary>UTF-8 on stdout whether it is a console or a pipe; the console code page is put back afterwards.</summary>
    private static void Write(Action<TextWriter> body)
    {
        if (Console.IsOutputRedirected)
        {
            using var w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            body(w);
            return;
        }
        Encoding? previous = null;
        try { previous = Console.OutputEncoding; Console.OutputEncoding = new UTF8Encoding(false); } catch { previous = null; }
        try { body(Console.Out); Console.Out.Flush(); }
        finally { if (previous != null) { try { Console.OutputEncoding = previous; } catch { } } }
    }

    private static int UsageError(string message, string? usage)
    {
        Console.Error.WriteLine("argus: " + message + (usage == null ? "" : "\n" + usage));
        return Usage;
    }
}
