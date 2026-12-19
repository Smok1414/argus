using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;

namespace Argus.Safety;

/// <summary>One MCP session's line-delimited JSON connection to the shared Argus host.</summary>
internal sealed class HostClient : IDisposable
{
    public static string Pipe => HostNames.Pipe;
    public static string HaltEventName => HostNames.HaltEvent;

    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly object _writeGate = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private int _seq;
    private volatile bool _closed;

    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public bool Alive => !_closed && _pipe.IsConnected;

    private HostClient(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        _reader = new StreamReader(pipe, new UTF8Encoding(false), false);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        new Thread(ReadLoop) { IsBackground = true, Name = "host-client-read" }.Start();
    }

    public static HostClient? TryConnect(int timeoutMs = 500)
    {
        var pipe = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { pipe.Connect(timeoutMs); }
        catch { pipe.Dispose(); return null; }
        return new HostClient(pipe);
    }

    private void ReadLoop()
    {
        try
        {
            string? line;
            while ((line = _reader.ReadLine()) != null)
            {
                using var doc = JsonDocument.Parse(line);
                var m = doc.RootElement;
                if (m.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int id) && _pending.TryRemove(id, out var tcs))
                    tcs.TrySetResult(m.Clone());
            }
        }
        catch { }
        finally
        {
            _closed = true;
            foreach (var id in _pending.Keys)
                if (_pending.TryRemove(id, out var t)) t.TrySetException(new ToolError("The Argus host disconnected."));
        }
    }

    public void Send(JsonObject msg)
    {
        if (_closed) return;
        lock (_writeGate)
        {
            _writer.WriteLine(msg.ToJsonString());
            _writer.Flush();
        }
    }

    public JsonElement Request(JsonObject msg, int timeoutMs = 5000, CancellationToken ct = default)
    {
        int id = Interlocked.Increment(ref _seq);
        msg["id"] = id;
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try { Send(msg); }
        catch { _pending.TryRemove(id, out _); throw; }
        if (!tcs.Task.Wait(timeoutMs, ct)) { _pending.TryRemove(id, out _); throw new ToolError($"The Argus host did not answer within {timeoutMs} ms."); }
        return tcs.Task.Result;
    }

    public void Dispose()
    {
        _closed = true;
        try { _pipe.Dispose(); } catch { }
    }
}
