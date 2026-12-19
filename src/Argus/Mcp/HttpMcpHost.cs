using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Safety;

namespace Argus.Mcp;

/// <summary>
/// MCP over Streamable HTTP (2025-11-25): one endpoint, many MCP sessions, one Argus daemon.
/// POST carries client messages (a request gets an SSE stream with its responses), GET is the
/// server-to-client stream, DELETE ends a session. Loopback only; every request must name this server in Host and
/// carry the bearer token (<see cref="HttpToken"/>); a browser's Origin must be local (DNS rebinding).
/// </summary>
internal sealed class HttpMcpHost
{
    private static readonly string[] SupportedVersions = ["2026-07-28", "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private const int MaxBody = 8 << 20;

    private readonly Config _cfg;
    private readonly SessionEnv _env;
    private readonly string _instructions;
    private readonly TcpListener _listener;
    private readonly ConcurrentDictionary<string, HttpSession> _sessions = new();
    private readonly string _token, _tokenPath;
    private int _port;
    private volatile bool _running = true;

    public HttpMcpHost(Config cfg, SessionEnv env, string instructions, int port, string token, string tokenPath)
    {
        _cfg = cfg; _env = env; _instructions = instructions; _token = token; _tokenPath = tokenPath;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public int Run()
    {
        try { _listener.Start(); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            int wanted = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Log.Warn($"HTTP port {wanted} is already in use; not started.");
            Console.Error.WriteLine($"argus: 127.0.0.1:{wanted} is already in use (another argus --http?). Pick another one with --port.");
            return 1;
        }
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Log.Info($"MCP over Streamable HTTP on http://127.0.0.1:{_port}/mcp; bearer token in {_tokenPath}");
        Console.Error.WriteLine($"argus: MCP over Streamable HTTP on http://127.0.0.1:{_port}/mcp");
        Console.Error.WriteLine($"argus: clients must send \"Authorization: Bearer <token>\"; the token is in {_tokenPath} (argus http-token prints it)");
        new Thread(CleanupLoop) { IsBackground = true, Name = "http-session-cleanup" }.Start();
        while (_running)
        {
            TcpClient tcp;
            try { tcp = _listener.AcceptTcpClient(); } catch { break; }
            _ = Task.Run(() => Serve(tcp));
        }
        return 0;
    }

    // ---- sessions -----------------------------------------------------------------------------

    private sealed class HttpSession
    {
        public required string Id;
        public required McpServer Server;
        public readonly object Gate = new();
        public readonly List<PostStream> Posts = [];
        public SseWriter? GetStream;
        public List<JsonObject>? Capture;
        public long LastSeen = Environment.TickCount64;
        public bool Closed;
    }

    private sealed class PostStream
    {
        public required SseWriter Sse;
        public readonly HashSet<string> Ids = [];
        public readonly ManualResetEventSlim Done = new();
    }

    private HttpSession CreateSession()
    {
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        HttpSession? session = null;
        var server = SessionSetup.Create(_env, _instructions, msg => Send(session!, msg), sharedDesk: true);
        session = new HttpSession { Id = id, Server = server };
        server.StartWorker();
        _sessions[id] = session;
        Log.Info($"HTTP session {id[..8]} started ({_sessions.Count} open)");
        return session;
    }

    private void CloseSession(HttpSession s)
    {
        if (!_sessions.TryRemove(s.Id, out _)) return;
        lock (s.Gate)
        {
            s.Closed = true;
            foreach (var post in s.Posts) post.Done.Set();
            s.Posts.Clear();
            s.GetStream?.Close();
            s.GetStream = null;
        }
        try { s.Server.Shutdown(); } catch { }
        Log.Info($"HTTP session {s.Id[..8]} ended ({_sessions.Count} open)");
    }

    private void CleanupLoop()
    {
        while (_running)
        {
            Thread.Sleep(60_000);
            long now = Environment.TickCount64;
            foreach (var s in _sessions.Values)
                if (now - Interlocked.Read(ref s.LastSeen) > 4 * 60 * 60 * 1000) CloseSession(s);
        }
    }

    /// <summary>Outgoing messages: a response goes to the POST stream that asked for it, everything else to the GET stream.</summary>
    private static void Send(HttpSession s, JsonObject msg)
    {
        if (s.Capture is { } capture) { lock (capture) capture.Add(msg); return; }
        lock (s.Gate)
        {
            if (s.Closed) return;
            if (msg["id"] is JsonNode id && (msg.ContainsKey("result") || msg.ContainsKey("error")))
            {
                string key = id.ToJsonString();
                var post = s.Posts.LastOrDefault(p => p.Ids.Contains(key));
                if (post != null)
                {
                    post.Sse.Send(msg);
                    post.Ids.Remove(key);
                    if (post.Ids.Count == 0) post.Done.Set();
                    return;
                }
            }
            (s.GetStream ?? s.Posts.LastOrDefault()?.Sse)?.Send(msg);
        }
    }

    // ---- requests -----------------------------------------------------------------------------

    private void Serve(TcpClient tcp)
    {
        try { tcp.SendTimeout = 30_000; } catch { }
        using var conn = new Conn(tcp);
        try
        {
            while (true)
            {
                var req = conn.ReadRequest();
                if (req == null) return;
                if (!Handle(conn, req)) return;
            }
        }
        catch { /* client went away */ }
    }

    /// <returns>false when the connection is done (an SSE stream ran on it, or the client left).</returns>
    private bool Handle(Conn conn, Conn.Request req)
    {
        // A page on another site that resolves its name to 127.0.0.1 (DNS rebinding) still sends its own Host.
        if (!req.Headers.TryGetValue("Host", out var host) || !ThisHost(host))
        {
            conn.WriteJson(403, "Forbidden", Error($"The Host header must be 127.0.0.1:{_port}, localhost:{_port} or [::1]:{_port}."));
            return true;
        }
        if (req.Headers.TryGetValue("Origin", out var origin) && !LocalOrigin(origin))
        {
            conn.WriteJson(403, "Forbidden", Error("The Origin header is not a local address."));
            return true;
        }
        if (!HttpToken.Matches(req.Headers.GetValueOrDefault("Authorization"), _token))
        {
            conn.WriteJson(401, "Unauthorized", Error("Missing or wrong bearer token. Send \"Authorization: Bearer <token>\"; `argus http-token` prints it."),
                new() { ["WWW-Authenticate"] = "Bearer realm=\"argus\"" });
            return true;
        }
        if (!req.Path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            conn.WriteJson(404, "Not Found", Error("The MCP endpoint is /mcp."));
            return true;
        }
        if (req.Headers.TryGetValue("MCP-Protocol-Version", out var ver) && !SupportedVersions.Contains(ver))
        {
            conn.WriteJson(400, "Bad Request", Error($"Unsupported MCP-Protocol-Version {ver}."));
            return true;
        }
        HttpSession? session = null;
        if (req.Headers.TryGetValue("Mcp-Session-Id", out var sid) && !_sessions.TryGetValue(sid, out session))
        {
            conn.WriteJson(404, "Not Found", Error("Unknown MCP session: send a new initialize request."));
            return true;
        }
        return req.Method switch
        {
            "POST" => HandlePost(conn, req, session),
            "GET" => HandleGet(conn, session),
            "DELETE" => HandleDelete(conn, session),
            _ => MethodNotAllowed(conn),
        };
    }

    private static bool MethodNotAllowed(Conn conn)
    {
        conn.WriteJson(405, "Method Not Allowed", Error("Use POST, GET or DELETE on /mcp."));
        return true;
    }

    private bool HandlePost(Conn conn, Conn.Request req, HttpSession? session)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(req.Body); }
        catch (JsonException) { conn.WriteJson(400, "Bad Request", Error("Parse error: the body is not JSON.")); return true; }
        using (doc)
        {
            var root = doc.RootElement;
            IEnumerable<JsonElement> Messages() => root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : [root];
            var ids = new List<string>();
            bool initialize = false;
            foreach (var m in Messages())
            {
                if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("method", out var meth)) continue;
                string method = meth.ValueKind == JsonValueKind.String ? meth.GetString() ?? "" : "";
                if (method == "initialize") initialize = true;
                if (m.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String) ids.Add(id.GetRawText());
            }

            if (initialize && session == null)
            {
                // initialize gets a plain JSON answer and creates the session (its id goes in a header).
                var first = Messages().First(m => m.TryGetProperty("method", out var mm) && mm.ValueKind == JsonValueKind.String && mm.GetString() == "initialize");
                var created = CreateSession();
                var capture = new List<JsonObject>();
                created.Capture = capture;
                try { created.Server.HandleLine(first.GetRawText()); }
                finally { created.Capture = null; }
                JsonObject reply;
                lock (capture) reply = capture.FirstOrDefault(o => o["id"] != null) ?? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = Error("The server did not answer initialize.") };
                conn.WriteJson(200, "OK", reply, new() { ["Mcp-Session-Id"] = created.Id });
                return true;
            }
            if (session == null)
            {
                conn.WriteJson(400, "Bad Request", Error("Missing MCP session: send initialize first."));
                return true;
            }
            Interlocked.Exchange(ref session.LastSeen, Environment.TickCount64);

            if (ids.Count == 0)
            {
                // Notifications and responses (e.g. an approval answer): accepted, nothing to stream back.
                foreach (var raw in Messages().Select(m => m.GetRawText()).ToList()) session.Server.HandleLine(raw);
                conn.WriteJson(202, "Accepted", null);
                return true;
            }

            // Requests: keep an SSE stream open until each of them has its response.
            var sse = conn.StartSse(new() { ["Mcp-Session-Id"] = session.Id });
            if (sse == null) return false;
            var post = new PostStream { Sse = sse };
            foreach (var id in ids) post.Ids.Add(id);
            lock (session.Gate) session.Posts.Add(post);
            foreach (var raw in Messages().Select(m => m.GetRawText()).ToList()) session.Server.HandleLine(raw);
            post.Done.Wait(TimeSpan.FromMinutes(60));
            lock (session.Gate) session.Posts.Remove(post);
            sse.Close();
            return false; // one SSE response per connection
        }
    }

    private bool HandleGet(Conn conn, HttpSession? session)
    {
        if (session == null) { conn.WriteJson(400, "Bad Request", Error("Missing MCP session.")); return true; }
        Interlocked.Exchange(ref session.LastSeen, Environment.TickCount64);
        var sse = conn.StartSse(new() { ["Mcp-Session-Id"] = session.Id });
        if (sse == null) return false;
        lock (session.Gate) { session.GetStream?.Close(); session.GetStream = sse; }
        // A GET carries no body: a read returning 0 means the client closed the stream.
        try { var buf = new byte[1]; while (conn.Net.Read(buf, 0, 1) > 0) { } } catch { }
        lock (session.Gate) if (session.GetStream == sse) session.GetStream = null;
        sse.Close();
        return false;
    }

    private bool HandleDelete(Conn conn, HttpSession? session)
    {
        if (session == null) { conn.WriteJson(400, "Bad Request", Error("Missing MCP session.")); return true; }
        CloseSession(session);
        conn.WriteEmpty(204, "No Content");
        return true;
    }

    /// <summary>Host names this server (RFC 9110 §7.2: host [":" port], the port omitted for 80).</summary>
    private bool ThisHost(string host)
    {
        string name = host;
        int port = 80, colon = host.LastIndexOf(':');
        if (colon > host.LastIndexOf(']'))
        {
            if (!int.TryParse(host[(colon + 1)..], System.Globalization.NumberStyles.None, null, out port)) return false;
            name = host[..colon];
        }
        if (port != _port) return false;
        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name is "127.0.0.1" or "[::1]";
    }

    private static bool LocalOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var u)) return false;
        if (u.Scheme is not ("http" or "https")) return false;
        return u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || u.Host is "127.0.0.1" or "::1" or "[::1]";
    }

    private static JsonObject Error(string message) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = null,
        ["error"] = new JsonObject { ["code"] = -32600, ["message"] = message },
    };

    // ---- minimal HTTP/1.1 over the socket --------------------------------------------------------

    private sealed class Conn(TcpClient tcp) : IDisposable
    {
        public readonly TcpClient Tcp = tcp;
        public readonly NetworkStream Net = tcp.GetStream();
        private readonly byte[] _buf = new byte[16 << 10];
        private int _len, _at;

        public sealed record Request(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

        private bool Fill()
        {
            _len = Net.Read(_buf, 0, _buf.Length);
            _at = 0;
            return _len > 0;
        }

        private int NextByte() => _at < _len ? _buf[_at++] : (Fill() ? _buf[_at++] : -1);

        private string? ReadLine()
        {
            var sb = new StringBuilder();
            while (true)
            {
                int b = NextByte();
                if (b < 0) return sb.Length == 0 ? null : sb.ToString();
                if (b == '\n') { if (sb.Length > 0 && sb[^1] == '\r') sb.Length--; return sb.ToString(); }
                sb.Append((char)b);
            }
        }

        private byte[] ReadBody(int n)
        {
            var body = new byte[n];
            int got = 0;
            while (got < n)
            {
                if (_at < _len)
                {
                    int take = Math.Min(n - got, _len - _at);
                    Array.Copy(_buf, _at, body, got, take);
                    _at += take; got += take;
                }
                else if (!Fill()) throw new IOException("The request body ended early.");
            }
            return body;
        }

        public Request? ReadRequest()
        {
            var line = ReadLine();
            while (line is { Length: 0 }) line = ReadLine();
            if (line == null) return null;
            var parts = line.Split(' ');
            if (parts.Length < 3) return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? h;
            while ((h = ReadLine()) is { Length: > 0 })
            {
                int i = h.IndexOf(':');
                if (i > 0) headers[h[..i].Trim()] = h[(i + 1)..].Trim();
            }
            int n = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out int parsed) ? parsed : 0;
            if (n < 0 || n > MaxBody) throw new IOException("The request body is too large.");
            return new Request(parts[0].ToUpperInvariant(), parts[1].Split('?')[0], headers, n > 0 ? ReadBody(n) : []);
        }

        public void WriteJson(int code, string reason, JsonObject? body, Dictionary<string, string>? extra = null)
        {
            var bytes = body == null ? [] : Encoding.UTF8.GetBytes(body.ToJsonString());
            var sb = new StringBuilder($"HTTP/1.1 {code} {reason}\r\n");
            sb.Append("Content-Length: ").Append(bytes.Length).Append("\r\n");
            if (body != null) sb.Append("Content-Type: application/json\r\n");
            foreach (var (k, v) in extra ?? []) sb.Append(k).Append(": ").Append(v).Append("\r\n");
            sb.Append("Connection: keep-alive\r\n\r\n");
            var head = Encoding.ASCII.GetBytes(sb.ToString());
            Net.Write(head);
            Net.Write(bytes);
            Net.Flush();
        }

        public void WriteEmpty(int code, string reason)
        {
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\nConnection: keep-alive\r\n\r\n");
            Net.Write(head);
            Net.Flush();
        }

        public SseWriter? StartSse(Dictionary<string, string>? extra)
        {
            var sb = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-cache\r\nTransfer-Encoding: chunked\r\n");
            foreach (var (k, v) in extra ?? []) sb.Append(k).Append(": ").Append(v).Append("\r\n");
            sb.Append("Connection: keep-alive\r\n\r\n");
            try { Net.Write(Encoding.ASCII.GetBytes(sb.ToString())); Net.Flush(); }
            catch { return null; }
            return new SseWriter(Net);
        }

        public void Dispose() { try { Tcp.Dispose(); } catch { } }
    }

    /// <summary>SSE events on a chunked HTTP response.</summary>
    private sealed class SseWriter(NetworkStream net)
    {
        private readonly object _gate = new();
        private bool _closed;

        public void Send(JsonObject msg)
        {
            byte[] data = Encoding.UTF8.GetBytes("event: message\ndata: " + msg.ToJsonString() + "\n\n");
            lock (_gate)
            {
                if (_closed) return;
                try
                {
                    net.Write(Encoding.ASCII.GetBytes($"{data.Length:X}\r\n"));
                    net.Write(data);
                    net.Write("\r\n"u8);
                    net.Flush();
                }
                catch { _closed = true; }
            }
        }

        public void Close()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                try { net.Write("0\r\n\r\n"u8); net.Flush(); } catch { }
            }
        }
    }
}
