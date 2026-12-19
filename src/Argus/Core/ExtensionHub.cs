using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Safety;

namespace Argus.Core;

/// <summary>
/// The link to the Argus browser extension in the person's own Chrome / Edge.
///
/// The browser starts the bridge (argus.exe as the extension's native-messaging host, see <see cref="NativeHost"/>);
/// the bridge opens a current-user-only named pipe, and every Argus session connects to each bridge it finds
/// (one per browser with the extension). No network port, no polling on the browser side.
/// </summary>
public sealed class ExtensionHub
{
    public static ExtensionHub? Instance { get; private set; }

    private sealed class Conn
    {
        public required NamedPipeClientStream Pipe;
        public required string Name;
        public string Browser = "browser";
        public bool Enabled = true;
        public volatile bool Hello;
        public volatile bool Open = true;
        public readonly object SendGate = new();
        public readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> Pending = new();
        public long Since = Environment.TickCount64;
    }

    private readonly List<Conn> _conns = [];
    private readonly object _scanGate = new();
    private long _lastScan;
    private int _seq;
    private string _preferredBrowser = "chrome";
    private string? _selectedPipe;

    /// <summary>DevTools events and tab detaches from the extension: (kind, tabId, method, params).</summary>
    public event Action<string, string, int, string, JsonElement>? Event;
    /// <summary>The Stop button of the Argus panel in the browser was pressed.</summary>
    public event Action? StopRequested;
    /// <summary>Sent to each browser right after it introduces itself (the session's current state).</summary>
    public Func<JsonObject>? Greeting;

    private readonly BlockingCollection<JsonObject> _outbox = new(2000);

    /// <summary>Tell every connected browser something (activity, state); never blocks the caller, drops when flooded.</summary>
    public void Notify(JsonObject message) => _outbox.TryAdd(message);

    private void SendLoop()
    {
        foreach (var msg in _outbox.GetConsumingEnumerable())
        {
            Conn[] conns;
            lock (_conns) conns = [.. _conns.Where(c => c.Open && c.Hello)];
            if (conns.Length == 0) continue;
            var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
            if (bytes.Length > Frames.MaxToBrowser - 64) continue;
            foreach (var c in conns) Send(c, bytes);
        }
    }

    private static void Send(Conn c, byte[] bytes)
    {
        try { lock (c.SendGate) Frames.Write(c.Pipe, bytes); }
        catch (Exception e) { Log.Debug("extension link send: " + e.Message); }
    }

    public static ExtensionHub? Start(Config cfg)
    {
        if (!cfg.Browser.Extension) return null;
        var hub = new ExtensionHub { _preferredBrowser = cfg.Browser.ExtensionBrowser.Trim().ToLowerInvariant() };
        Instance = hub;
        new Thread(hub.ScanLoop) { IsBackground = true, Name = "extension-scan" }.Start();
        new Thread(hub.SendLoop) { IsBackground = true, Name = "extension-send" }.Start();
        return hub;
    }

    private Conn? Current
    {
        get
        {
            lock (_conns)
            {
                var candidates = _conns.Where(c => c.Open && c.Hello && c.Enabled &&
                    (_preferredBrowser is "auto" or "" || c.Browser.Contains(_preferredBrowser, StringComparison.OrdinalIgnoreCase))).ToList();
                var selected = candidates.FirstOrDefault(c => c.Name == _selectedPipe) ?? candidates.OrderBy(c => c.Since).FirstOrDefault();
                if (selected != null) _selectedPipe = selected.Name;
                return selected;
            }
        }
    }

    public bool Connected => Current != null;
    public string? ConnectionId => Current?.Name;
    public bool IsConnected(string connectionId) { lock (_conns) return _conns.Any(c => c.Name == connectionId && c.Open && c.Hello && c.Enabled); }
    public string BrowserName => Current?.Browser ?? "no browser";
    public bool AnyConnectedButSwitchedOff { get { lock (_conns) return _conns.Any(c => c.Open && c.Hello && !c.Enabled); } }

    // ---- finding bridges --------------------------------------------------------------------------

    private void ScanLoop()
    {
        while (true)
        {
            try { Scan(); } catch (Exception e) { Log.Debug("extension scan: " + e.Message); }
            Thread.Sleep(2000);
        }
    }

    private void Scan()
    {
        lock (_scanGate)
        {
            _lastScan = Environment.TickCount64;
            // ARGUS_BRIDGE_ONLY=<pid>: talk to that one browser's bridge only (the test suite uses it so it never
            // reaches into the person's own browser while testing a throwaway one).
            string? only = Environment.GetEnvironmentVariable("ARGUS_BRIDGE_ONLY") is { Length: > 0 } o ? NativeHost.PipePrefix + o : null;
            string[] names;
            try
            {
                names = Directory.GetFiles(@"\\.\pipe\").Select(Path.GetFileName)
                    .Where(n => n != null && n.StartsWith(NativeHost.PipePrefix, StringComparison.Ordinal) && (only == null || n == only)).ToArray()!;
            }
            catch (Exception e) { Log.Debug("extension scan: cannot list pipes: " + e.Message); return; }
            foreach (var name in names)
            {
                bool known;
                lock (_conns) known = _conns.Any(c => c.Open && c.Name == name);
                if (known) continue;
                // Overlapped, so the reader thread blocked in Read does not hold up requests written from other threads.
                var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                try { pipe.Connect(300); }
                catch (Exception e) { pipe.Dispose(); Log.Debug($"extension link: {name}: {e.Message}"); continue; }
                var conn = new Conn { Pipe = pipe, Name = name };
                lock (_conns) { _conns.RemoveAll(c => !c.Open); _conns.Add(conn); }
                new Thread(() => ReadLoop(conn)) { IsBackground = true, Name = "extension-" + name }.Start();
            }
        }
    }

    /// <summary>Look for bridges now and give a new one a moment to introduce itself (before status, or choosing a browser).</summary>
    public void Refresh()
    {
        if (Environment.TickCount64 - _lastScan > 500) Scan();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 800)
        {
            lock (_conns) if (!_conns.Any(c => c.Open && !c.Hello)) return;
            Thread.Sleep(20);
        }
    }

    private void ReadLoop(Conn conn)
    {
        try
        {
            while (Frames.Read(conn.Pipe) is { } frame)
            {
                using var doc = JsonDocument.Parse(frame);
                var m = doc.RootElement;
                if (m.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int id))
                {
                    if (conn.Pending.TryRemove(id, out var tcs)) tcs.TrySetResult(m.Clone());
                    continue;
                }
                string type = m.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                switch (type)
                {
                    case "hello":
                        conn.Browser = m.TryGetProperty("browser", out var b) ? b.GetString() ?? "browser" : "browser";
                        conn.Enabled = !m.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False;
                        conn.Hello = true;
                        Log.Info($"Browser extension connected: {conn.Browser}{(conn.Enabled ? "" : " (switched off)")}");
                        if (Greeting?.Invoke() is { } greeting) Send(conn, Encoding.UTF8.GetBytes(greeting.ToJsonString()));
                        break;
                    case "stop":
                        Log.Warn($"Stop pressed in the Argus panel ({conn.Browser})");
                        try { StopRequested?.Invoke(); } catch { }
                        break;
                    case "status":
                        conn.Enabled = !m.TryGetProperty("enabled", out var en2) || en2.ValueKind != JsonValueKind.False;
                        break;
                    case "event":
                    case "detached":
                        int tabId = m.TryGetProperty("tabId", out var ti) && ti.TryGetInt32(out int v) ? v : -1;
                        string method = m.TryGetProperty("method", out var me) ? me.GetString() ?? "" : m.TryGetProperty("reason", out var re) ? re.GetString() ?? "" : "";
                        try { Event?.Invoke(conn.Name, type, tabId, method, m.TryGetProperty("params", out var p) ? p.Clone() : default); }
                        catch (Exception e) { Log.Debug("extension event handler: " + e.Message); }
                        break;
                }
            }
        }
        catch (Exception e) { Log.Debug("extension link: " + e.Message); }
        finally
        {
            conn.Open = false;
            try { conn.Pipe.Dispose(); } catch { }
            // Requests in flight on this connection will never be answered: fail them now instead of at their timeout.
            foreach (var id in conn.Pending.Keys)
                if (conn.Pending.TryRemove(id, out var tcs)) tcs.TrySetException(new ToolError("The browser extension disconnected (browser closed or extension reloaded)."));
            if (conn.Hello) Log.Info($"Browser extension disconnected: {conn.Browser}");
        }
    }

    /// <summary>Ask the extension to do something. Throws ToolError with the extension's own message on failure.</summary>
    public JsonElement Request(string op, JsonObject args, int timeoutMs = 20_000, string? connectionId = null)
    {
        Conn? selected;
        lock (_conns) selected = connectionId == null ? Current : _conns.FirstOrDefault(c => c.Name == connectionId && c.Open && c.Hello && c.Enabled);
        var conn = selected ?? throw new ToolError(AnyConnectedButSwitchedOff
            ? "The Argus extension is switched off in the browser (its popup). Ask the person to switch it on."
            : "The Argus browser extension is not connected (see README → Browser extension).");
        int id = Interlocked.Increment(ref _seq);
        args["id"] = id;
        args["op"] = op;
        var bytes = Encoding.UTF8.GetBytes(args.ToJsonString());
        if (bytes.Length > Frames.MaxToBrowser - 64)
            throw new ToolError($"That request is too large for the browser link ({bytes.Length / 1024} KB; the browser accepts up to 1 MB). Send less text per call.");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Pending[id] = tcs;
        try { lock (conn.SendGate) Frames.Write(conn.Pipe, bytes); }
        catch (Exception e) { conn.Pending.TryRemove(id, out _); throw new ToolError("The browser extension link broke: " + e.Message); }
        try
        {
            if (!tcs.Task.Wait(timeoutMs)) { conn.Pending.TryRemove(id, out _); throw new ToolError($"The browser extension did not answer '{op}' within {timeoutMs} ms."); }
        }
        catch (AggregateException ae) { throw ae.InnerException as ToolError ?? new ToolError("Browser extension error: " + ae.InnerException?.Message); }
        var res = tcs.Task.Result;
        if (res.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            return res.TryGetProperty("result", out var r) ? r : default;
        throw new ToolError(res.TryGetProperty("error", out var e2) ? e2.GetString() ?? "browser extension error" : "browser extension error");
    }
}

/// <summary>A tab of the person's browser, driven through the extension.</summary>
public sealed class ExtTab(ExtensionHub hub, int tabId, string connectionId) : CdpTarget
{
    public string ConnectionId => connectionId;
    public override string Id => tabId.ToString();
    public override bool Alive => hub.IsConnected(connectionId) && !Gone;
    /// <summary>Set when the tab closed or the person cancelled the debugging bar.</summary>
    public bool Gone { get; set; }

    /// <summary>The extension takes the screenshot itself through a screencast (see CdpTarget.CaptureJpeg): no big frame events cross the bridge.</summary>
    public override string CaptureJpeg(int quality, int timeoutMs = 4000)
    {
        if (PendingDialog is { } d) throw new PageDialogException(d.type, d.message);
        try
        {
            var r = hub.Request("screenshot", new JsonObject { ["tabId"] = tabId, ["quality"] = quality }, timeoutMs + 6000, connectionId);
            if (r.TryGetProperty("data", out var data) && data.GetString() is { Length: > 0 } b64) return b64;
            throw new ToolError("The browser returned an empty screenshot.");
        }
        catch (ToolError e) when (e.Message.Contains("unknown request", StringComparison.OrdinalIgnoreCase))
        {
            // An older extension build: the plain call, with a short timeout.
            var shot = Call("Page.captureScreenshot", new JsonObject { ["format"] = "jpeg", ["quality"] = quality, ["captureBeyondViewport"] = false }, 6000);
            return shot.GetProperty("data").GetString()!;
        }
    }

    protected override Task<JsonElement> Send(string method, JsonObject prms) => Task.Run(() =>
    {
        JsonObject wrapped;
        try
        {
            var r = hub.Request("cdp", new JsonObject { ["tabId"] = tabId, ["method"] = method, ["params"] = prms }, 60_000, connectionId);
            wrapped = new JsonObject { ["result"] = r.ValueKind == JsonValueKind.Undefined ? new JsonObject() : JsonNode.Parse(r.GetRawText()) };
        }
        catch (ToolError e) { wrapped = new JsonObject { ["error"] = new JsonObject { ["message"] = e.Message } }; }
        return JsonDocument.Parse(wrapped.ToJsonString()).RootElement.Clone();
    });
}

/// <summary>The person's browser as a source of tabs (through the extension).</summary>
public sealed class ExtBackend : IBrowserBackend
{
    private readonly ExtensionHub _hub;
    private readonly Dictionary<string, ExtTab> _tabs = [];
    private readonly Dictionary<string, int> _seqOf = [];
    private readonly HashSet<string> _opened = [];
    private int _nextSeq = 1;
    public string ConnectionId { get; }
    public bool Connected => _hub.IsConnected(ConnectionId);

    // The last tab URL this browser served, so a new session (after an interruption) reattaches to the same tab
    // instead of failing with "No tab chosen yet".
    private readonly string _lastTabFile;

    public ExtBackend(ExtensionHub hub)
    {
        _hub = hub;
        ConnectionId = hub.ConnectionId ?? throw new ToolError("The preferred browser is not connected.");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ConnectionId)))[..8];
        _lastTabFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "last-tab-" + hash + ".txt");
        hub.Event += (connection, kind, tabId, method, prms) =>
        {
            if (connection != ConnectionId) return;
            ExtTab? tab;
            lock (_tabs) _tabs.TryGetValue(tabId.ToString(), out tab);
            if (tab == null) return;
            if (kind == "detached") tab.Gone = true;
            else tab.OnEvent(method, prms);
        };
    }

    public string Kind => $"your browser ({_hub.BrowserName}, through the Argus extension)";
    public string? CurrentTabId { get; set; }

    private void RememberTabUrl(string url)
    {
        if (url.Length == 0) return;
        try { Directory.CreateDirectory(Path.GetDirectoryName(_lastTabFile)!); File.WriteAllText(_lastTabFile, url); } catch { }
    }

    private string? RememberedTabUrl()
    {
        try { return File.Exists(_lastTabFile) ? File.ReadAllText(_lastTabFile).Trim() : null; } catch { return null; }
    }

    /// <summary>The same notebook/page path up to the slug: /code/&lt;user&gt;/&lt;slug&gt; still matches after an edit/run suffix appears.</summary>
    private static bool SamePagePath(string a, string b)
    {
        try
        {
            var ua = new Uri(a); var ub = new Uri(b);
            if (!ua.Host.Equals(ub.Host, StringComparison.OrdinalIgnoreCase)) return false;
            var sa = ua.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var sb = ub.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            int n = Math.Min(3, Math.Min(sa.Length, sb.Length));
            if (n == 0) return false;
            for (int i = 0; i < n; i++) if (!string.Equals(sa[i], sb[i], StringComparison.Ordinal)) return false;
            return true;
        }
        catch { return false; }
    }

    private int SeqOf(string id) { lock (_seqOf) { if (!_seqOf.TryGetValue(id, out int n)) _seqOf[id] = n = _nextSeq++; return n; } }

    public List<DownloadInfo> Downloads()
    {
        var r = _hub.Request("downloads", new JsonObject(), 8000, ConnectionId);
        var list = new List<DownloadInfo>();
        foreach (var d in r.EnumerateArray())
        {
            string S(string k) => d.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            long L(string k) => d.TryGetProperty(k, out var v) && v.TryGetInt64(out long n) ? n : 0;
            list.Add(new DownloadInfo(d.GetProperty("id").ToString(), S("url"), S("filename"), S("state"), L("bytesReceived"), L("totalBytes"),
                DateTimeOffset.TryParse(S("startTime"), out var at) ? at : DateTimeOffset.MinValue, S("error") is { Length: > 0 } err ? err : null));
        }
        return list;
    }

    public List<BrowserHost.TabInfo> Tabs()
    {
        var r = _hub.Request("tabs", new JsonObject(), 8000, ConnectionId);
        var list = new List<BrowserHost.TabInfo>();
        foreach (var t in r.EnumerateArray())
        {
            string id = t.GetProperty("id").GetInt32().ToString();
            // The extension remembers which tabs it opened for an agent, so a tab an earlier Argus session opened is
            // still the agent's (closing it needs no approval), not the person's.
            if (t.TryGetProperty("agent", out var agent) && agent.ValueKind == JsonValueKind.True) lock (_opened) _opened.Add(id);
            list.Add(new BrowserHost.TabInfo(id, t.GetProperty("title").GetString() ?? "", t.GetProperty("url").GetString() ?? "", "", SeqOf(id)));
        }
        return list.OrderBy(t => t.Seq).ToList();
    }

    public BrowserHost.TabInfo NewTab(string url, bool show = true)
    {
        var t = _hub.Request("open", new JsonObject { ["url"] = url, ["show"] = show }, 10_000, ConnectionId);
        string id = t.GetProperty("id").GetInt32().ToString();
        lock (_opened) _opened.Add(id);
        return new BrowserHost.TabInfo(id, t.GetProperty("title").GetString() ?? "", t.GetProperty("url").GetString() ?? url, "", SeqOf(id));
    }

    public void CloseTab(string id)
    {
        _hub.Request("close", new JsonObject { ["tabId"] = int.Parse(id) }, 8000, ConnectionId);
        lock (_tabs) _tabs.Remove(id);
        if (CurrentTabId == id) CurrentTabId = null;
    }

    public void Activate(string id) => _hub.Request("activate", new JsonObject { ["tabId"] = int.Parse(id) }, 8000, ConnectionId);

    public bool OpenedByAgent(string id) { lock (_opened) return _opened.Contains(id); }

    public (BrowserHost.TabInfo info, CdpTarget cdp) Tab(string? selector)
    {
        var tabs = Tabs();
        if (tabs.Count == 0) throw new ToolError("The browser has no open tabs.");
        BrowserHost.TabInfo? t;
        if (string.IsNullOrWhiteSpace(selector))
            t = tabs.FirstOrDefault(x => x.Id == CurrentTabId)
                // A fresh session after an interruption has no current tab: reattach to the last URL served here.
                ?? (RememberedTabUrl() is { Length: > 0 } lastUrl ? tabs.FirstOrDefault(x => x.Url == lastUrl) ?? tabs.FirstOrDefault(x => SamePagePath(x.Url, lastUrl)) : null)
                ?? throw new ToolError("No tab chosen yet in your browser. browser(action=open, url=…) opens one, or pass tab= (number from browser(action=tabs)) to work in one of yours.");
        else if (int.TryParse(selector, out int n))
            t = tabs.FirstOrDefault(x => x.Seq == n)
                ?? throw new ToolError($"There is no tab {n}. Open tabs are numbered {string.Join(", ", tabs.Select(x => x.Seq))} (browser(action=tabs) shows them).");
        else
            t = tabs.FirstOrDefault(x => x.Title.Contains(selector, StringComparison.OrdinalIgnoreCase) || x.Url.Contains(selector, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolError($"No tab matches \"{selector}\". browser(action=tabs) lists them.");
        ExtTab cdp;
        lock (_tabs)
        {
            if (!_tabs.TryGetValue(t.Id, out var existing) || existing.Gone) _tabs[t.Id] = existing = new ExtTab(_hub, int.Parse(t.Id), ConnectionId);
            cdp = existing;
        }
        CurrentTabId = t.Id;
        RememberTabUrl(t.Url);
        return (t, cdp);
    }
}
