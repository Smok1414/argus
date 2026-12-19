using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Argus.Mcp;

/// <summary>
/// An MCP session driven from inside this process (argus call / argus run): the same McpServer, guard, policy, audit
/// and approval path a stdio client gets, reached through JSON-RPC lines. The local client declares no elicitation,
/// so an action that needs approval is asked on the Argus island (a physical click) or, when that is unavailable,
/// refused.
/// </summary>
internal sealed class LocalSession : IDisposable
{
    public const string ClientName = "argus-cli";
    private readonly McpServer _server;
    private readonly BlockingCollection<JsonObject> _out = new();
    private ToolResult? _last;
    private int _nextId;

    public LocalSession(SessionEnv env, string instructions)
    {
        _server = SessionSetup.Create(env, instructions, _out.Add);
        _server.CallCompleted += (_, r) => Volatile.Write(ref _last, r);
        _server.StartWorker();
        Request("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-11-25",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = ClientName, ["version"] = McpServer.Version },
        }, CancellationToken.None);
        _server.HandleLine(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }.ToJsonString());
    }

    public McpServer Server => _server;

    /// <summary>One tools/call. The JSON-RPC answer, and the tool's own result when the tool ran.</summary>
    public (JsonObject reply, ToolResult? result) Call(string tool, JsonObject args, CancellationToken ct)
    {
        Volatile.Write(ref _last, null);
        var reply = Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args }, ct);
        return (reply, Volatile.Read(ref _last));
    }

    private JsonObject Request(string method, JsonObject prm, CancellationToken ct)
    {
        int id = _nextId++;
        _server.HandleLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = prm }.ToJsonString());
        bool cancelSent = false;
        while (true)
        {
            JsonObject? msg;
            try { msg = _out.Take(cancelSent ? CancellationToken.None : ct); }
            catch (OperationCanceledException)
            {
                // Ctrl+C: ask the call to stop (input is released by the tool) and still wait for its answer.
                _server.HandleLine(new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled",
                    ["params"] = new JsonObject { ["requestId"] = id, ["reason"] = "Ctrl+C" },
                }.ToJsonString());
                cancelSent = true;
                continue;
            }
            if (msg["id"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.GetValue<int>() == id) return msg;
            // Anything else (progress notifications) is not ours to show.
        }
    }

    public void Dispose() => _server.Shutdown();
}
