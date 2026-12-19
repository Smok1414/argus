using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Argus.Core;

/// <summary>A page dialog (alert / confirm / prompt / beforeunload) is open: the page is frozen until it is answered.</summary>
public sealed class PageDialogException(string type, string message) : Exception($"The page shows a {type} dialog: \"{message}\"")
{
    public string Type => type;
    public string DialogMessage => message;
}

/// <summary>
/// One browser tab spoken to in the DevTools protocol — directly over a debugging websocket (the agent's own browser),
/// or through the Argus extension (the person's own browser). Everything built on top is the same for both.
/// </summary>
public abstract class CdpTarget : IDisposable
{
    private int _scriptContext;
    private readonly string _scriptWorld = "argus-" + Guid.NewGuid().ToString("N");

    /// <summary>An isolated world keeps element identity and cursor state out of the page's JavaScript globals.</summary>
    public int ScriptContext
    {
        get
        {
            if (_scriptContext != 0) return _scriptContext;
            var tree = Call("Page.getFrameTree");
            string frame = tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString()!;
            var world = Call("Page.createIsolatedWorld", new JsonObject { ["frameId"] = frame, ["worldName"] = _scriptWorld });
            return _scriptContext = world.GetProperty("executionContextId").GetInt32();
        }
    }
    public abstract string Id { get; }
    public abstract bool Alive { get; }

    /// <summary>Transport: send one command; the task completes with {"result": …} or {"error": {"message": …}}.</summary>
    protected abstract Task<JsonElement> Send(string method, JsonObject prms);

    /// <summary>A JavaScript dialog the page opened and nobody answered yet.</summary>
    public (string type, string message)? PendingDialog { get; set; }

    /// <summary>The page state before the action that opened the dialog, to report what answering it changed.</summary>
    public object? StateBeforeDialog { get; set; }

    /// <summary>Call a DevTools method and return its result object.</summary>
    public JsonElement Call(string method, JsonObject? prms = null, int timeoutMs = 15_000)
    {
        if (!Alive) throw new ToolError("The browser tab is gone (closed, crashed, or the browser link dropped). browser(action=tabs) lists the open ones.");
        bool answering = method == "Page.handleJavaScriptDialog";
        if (PendingDialog is { } d && !answering) throw new PageDialogException(d.type, d.message);
        var task = Send(method, prms ?? new JsonObject());
        var sw = Stopwatch.StartNew();
        var wait = ((IAsyncResult)task).AsyncWaitHandle;
        while (!wait.WaitOne(100))
        {
            // A dialog freezes the page and commands then never answer: report the dialog instead of a timeout.
            if (PendingDialog is { } open && !answering) { Abandon(task); throw new PageDialogException(open.type, open.message); }
            if (sw.ElapsedMilliseconds > timeoutMs) { Abandon(task); throw new ToolError($"The browser did not answer {method} within {timeoutMs} ms (page busy?)."); }
        }
        if (task.IsFaulted)
            throw task.Exception!.InnerException as ToolError ?? new ToolError("Browser error: " + task.Exception!.InnerException?.Message);
        var res = task.Result;
        if (res.TryGetProperty("error", out var err))
            throw new ToolError($"Browser refused {method}: {(err.TryGetProperty("message", out var m) ? m.GetString() : err.GetRawText())}");
        return res.TryGetProperty("result", out var result) ? result : res;
    }

    /// <summary>Run JavaScript in the page and return its value (expressions should return a string or a plain value).</summary>
    public JsonElement Eval(string expression, int timeoutMs = 15_000)
    {
        JsonElement r;
        try { r = Call("Runtime.evaluate", new JsonObject { ["expression"] = expression, ["contextId"] = ScriptContext, ["returnByValue"] = true, ["awaitPromise"] = true }, timeoutMs); }
        catch (ToolError) { _scriptContext = 0; throw; } // invalidate for the next observation; never replay an uncertain script
        if (r.TryGetProperty("exceptionDetails", out var ex))
        {
            string text = ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d) ? d.GetString() ?? "" : ex.GetRawText();
            throw new ToolError("Page script failed: " + Txt.Clip(text, 300));
        }
        return r.TryGetProperty("result", out var v) && v.TryGetProperty("value", out var val) ? val : default;
    }

    public string EvalString(string expression, int timeoutMs = 15_000)
    {
        var v = Eval(expression, timeoutMs);
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind == JsonValueKind.Undefined ? "" : v.GetRawText();
    }

    /// <summary>Run JavaScript in the page's main world (no isolated context) and return its value.</summary>
    public JsonElement EvalMain(string expression, int timeoutMs = 30_000)
    {
        var r = Call("Runtime.evaluate", new JsonObject { ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true }, timeoutMs);
        if (r.TryGetProperty("exceptionDetails", out var ex))
        {
            string text = ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d) ? d.GetString() ?? "" : ex.GetRawText();
            throw new ToolError("Page script failed: " + Txt.Clip(text, 300));
        }
        return r.TryGetProperty("result", out var v) && v.TryGetProperty("value", out var val) ? val : default;
    }

    /// <summary>Execution contexts of the main frame and every frame the protocol can reach (incl. cross-origin OOPIFs the browser exposes).</summary>
    public List<int> FrameContexts()
    {
        var contexts = new List<int>();
        try
        {
            var tree = Call("Page.getFrameTree");
            void Collect(JsonElement ft)
            {
                try
                {
                    if (ft.TryGetProperty("frame", out var f) && f.TryGetProperty("id", out var fid) && fid.GetString() is { Length: > 0 } frameId)
                    {
                        try { contexts.Add(Call("Page.createIsolatedWorld", new JsonObject { ["frameId"] = frameId, ["worldName"] = _scriptWorld }).GetProperty("executionContextId").GetInt32()); }
                        catch (ToolError) { }
                    }
                    if (ft.TryGetProperty("childFrames", out var ch))
                        foreach (var c in ch.EnumerateArray()) Collect(c);
                }
                catch (ToolError) { }
            }
            if (tree.TryGetProperty("frameTree", out var root)) Collect(root);
        }
        catch (ToolError) { }
        if (!contexts.Contains(_scriptContext) && _scriptContext != 0) contexts.Insert(0, _scriptContext);
        return contexts;
    }

    /// <summary>Run JavaScript in one frame context (see <see cref="FrameContexts"/>) and return its string value.</summary>
    public string EvalStringInContext(int contextId, string expression, int timeoutMs = 15_000)
    {
        var r = Call("Runtime.evaluate", new JsonObject { ["expression"] = expression, ["contextId"] = contextId, ["returnByValue"] = true, ["awaitPromise"] = true }, timeoutMs);
        if (r.TryGetProperty("exceptionDetails", out var ex))
        {
            string text = ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d) ? d.GetString() ?? "" : ex.GetRawText();
            throw new ToolError("Frame script failed: " + Txt.Clip(text, 300));
        }
        var v = r.TryGetProperty("result", out var res) && res.TryGetProperty("value", out var val) ? val : default;
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind == JsonValueKind.Undefined ? "" : v.GetRawText();
    }

    /// <summary>Give up on a request that will never answer, so the transport can drop its pending entry.</summary>
    public virtual void Abandon(Task<JsonElement> task) { }

    /// <summary>Every DevTools event of this target (downloads, file choosers …).</summary>
    public event Action<string, JsonElement>? Events;

    /// <summary>
    /// A JPEG of the page (base64). Page.captureScreenshot waits for a compositor frame, and a background, covered or
    /// minimised tab may never produce one — the call then hangs. A screencast forces the renderer to deliver frames, so
    /// the first screencast frame is the screenshot: 10 of 10 in a hidden tab, 12–60 ms, where the plain call stalled
    /// every other time. Falls back to the plain call (with a short timeout) if no frame arrives.
    /// </summary>
    public virtual string CaptureJpeg(int quality, int timeoutMs = 4000)
    {
        var frame = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFrame(string method, JsonElement p) { if (method == "Page.screencastFrame") frame.TrySetResult(p.Clone()); }
        Events += OnFrame;
        try
        {
            Call("Page.startScreencast", new JsonObject { ["format"] = "jpeg", ["quality"] = quality, ["maxWidth"] = 4096, ["maxHeight"] = 4096, ["everyNthFrame"] = 1 }, 5000);
            if (frame.Task.Wait(timeoutMs))
            {
                var p = frame.Task.Result;
                if (p.TryGetProperty("sessionId", out var sid))
                    try { Call("Page.screencastFrameAck", new JsonObject { ["sessionId"] = sid.GetInt32() }, 2000); } catch (ToolError) { }
                if (p.TryGetProperty("data", out var data) && data.GetString() is { Length: > 0 } b64) return b64;
            }
        }
        catch (PageDialogException) { throw; }
        catch (ToolError) { /* fall back below */ }
        finally
        {
            Events -= OnFrame;
            // A dialog can open mid-capture: the stop must never mask the frame that was already taken.
            try { Call("Page.stopScreencast", null, 2000); } catch (Exception) { }
        }
        var shot = Call("Page.captureScreenshot", new JsonObject { ["format"] = "jpeg", ["quality"] = quality, ["captureBeyondViewport"] = false }, 5000);
        return shot.GetProperty("data").GetString()!;
    }

    /// <summary>Where the agent's in-page cursor was last drawn (page coordinates); it starts there on the next page.</summary>
    public (double X, double Y)? CursorAt { get; set; }

    /// <summary>The page opened a file chooser while choosers were intercepted (Page.fileChooserOpened params).</summary>
    public JsonElement? FileChooser { get; set; }

    /// <summary>Track JS dialogs from DevTools events (both transports deliver the same event shapes).</summary>
    public void OnEvent(string method, JsonElement prms)
    {
        if (method == "Runtime.executionContextsCleared" || method == "Page.frameNavigated" && prms.TryGetProperty("frame", out var frame) && !frame.TryGetProperty("parentId", out _))
            _scriptContext = 0;
        if (method == "Page.fileChooserOpened") FileChooser = prms.ValueKind == JsonValueKind.Undefined ? default(JsonElement) : prms.Clone();
        try { Events?.Invoke(method, prms); } catch { }
        if (method == "Page.javascriptDialogOpening")
            PendingDialog = (prms.TryGetProperty("type", out var t) ? t.GetString() ?? "dialog" : "dialog",
                             prms.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "");
        else if (method == "Page.javascriptDialogClosed") PendingDialog = null;
    }

    public virtual void Dispose() { }
}

/// <summary>A download the browser made (State: in_progress, complete, interrupted). File is the full path on disk.</summary>
public sealed record DownloadInfo(string Id, string Url, string File, string State, long Received, long Total, DateTimeOffset Started, string? Error);

/// <summary>A source of tabs: the agent's own browser, or the person's browser through the extension.</summary>
public interface IBrowserBackend
{
    /// <summary>Recent downloads, newest first.</summary>
    List<DownloadInfo> Downloads();
    /// <summary>Human description, e.g. "your browser (Microsoft Edge 131, through the Argus extension)".</summary>
    string Kind { get; }
    string? CurrentTabId { get; set; }
    List<BrowserHost.TabInfo> Tabs();
    /// <param name="show">bring it to the front; false opens it in the background (the person's browser only)</param>
    BrowserHost.TabInfo NewTab(string url, bool show = true);
    void CloseTab(string id);
    void Activate(string id);
    (BrowserHost.TabInfo info, CdpTarget cdp) Tab(string? selector);
    /// <summary>Did the agent open this tab? Other tabs are the person's.</summary>
    bool OpenedByAgent(string id);
}

/// <summary>One DevTools connection to one tab of the agent's own browser (a debugging websocket).</summary>
public sealed class CdpTab : CdpTarget
{
    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _life = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly string _id;
    private int _seq;
    public override string Id => _id;
    public override bool Alive => _ws.State == WebSocketState.Open;

    private CdpTab(string id) { _id = id; }

    public static CdpTab Connect(string id, string wsUrl)
    {
        var tab = new CdpTab(id);
        tab._ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try
        {
            tab._ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None).Wait(5000);
            if (!tab.Alive) throw new ToolError("Could not connect to the browser tab over DevTools.");
        }
        catch { tab._ws.Dispose(); throw; }
        _ = Task.Run(tab.ReadLoop);
        try { tab.Call("Page.enable", null, 5000); } catch (ToolError) { /* dialogs then show up as timeouts only */ }
        // Background tabs keep rendering and behave as focused, so clicks, typing and screenshots work without raising them.
        try { tab.Call("Emulation.setFocusEmulationEnabled", new JsonObject { ["enabled"] = true }, 3000); } catch (ToolError) { }
        return tab;
    }

    private async Task ReadLoop()
    {
        var buf = new byte[1 << 16];
        using var ms = new MemoryStream();
        try
        {
            while (Alive && !_life.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buf, _life.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                using var doc = JsonDocument.Parse(ms.ToArray());
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int id))
                {
                    if (_pending.TryRemove(id, out var tcs)) tcs.TrySetResult(root.Clone());
                }
                else if (root.TryGetProperty("method", out var method))
                    OnEvent(method.GetString() ?? "", root.TryGetProperty("params", out var p) ? p.Clone() : default);
            }
        }
        catch { /* closed */ }
        finally
        {
            foreach (var id in _pending.Keys)
                if (_pending.TryRemove(id, out var p)) p.TrySetException(new ToolError("The browser tab closed or the connection dropped."));
        }
    }

    public override void Abandon(Task<JsonElement> task)
    {
        foreach (var (id, tcs) in _pending)
            if (tcs.Task == task) { _pending.TryRemove(id, out _); return; }
    }

    protected override Task<JsonElement> Send(string method, JsonObject prms)
    {
        int id = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var msg = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = prms };
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        try
        {
            _sendGate.Wait();
            try { _ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).Wait(5000); }
            finally { _sendGate.Release(); }
        }
        catch { _pending.TryRemove(id, out _); throw; }
        return tcs.Task;
    }

    public override void Dispose()
    {
        _life.Cancel();
        try { _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(500); } catch { }
        _ws.Dispose();
    }
}

/// <summary>
/// A browser the agent drives through DevTools: Edge or Chrome started with its own profile and a local debugging
/// port. Its own profile on purpose — the person's logged-in browser is never exposed over a debugging port.
/// </summary>
public sealed class BrowserHost : IBrowserBackend
{
    public string Kind => "the agent's own browser (a separate window and profile)";
    public bool OpenedByAgent(string id) => true;

    /// <summary>Seq is the tab's number for the agent: assigned once, in the order tabs first appear, and never reused or renumbered.</summary>
    public sealed record TabInfo(string Id, string Title, string Url, string WsUrl, int Seq = 0);

    private readonly Dictionary<string, int> _seqOf = [];
    private int _nextSeq = 1;

    private int SeqOf(string id)
    {
        lock (_seqOf)
        {
            if (!_seqOf.TryGetValue(id, out int n)) _seqOf[id] = n = _nextSeq++;
            return n;
        }
    }

    private readonly string _profileDir;
    private readonly string? _executable;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<string, CdpTab> _tabs = [];
    private int _port;
    public string? CurrentTabId { get; set; }
    public int? BrowserPid { get; private set; }

    public BrowserHost(string profileDir, string? executable)
    {
        _profileDir = profileDir;
        _executable = executable;
    }

    public bool Running => _port != 0 && Ping(_port);

    private bool Ping(int port)
    {
        try { return _http.GetAsync($"http://127.0.0.1:{port}/json/version").Result.IsSuccessStatusCode; }
        catch { return false; }
    }

    /// <summary>The browser executable: config, then Edge, then Chrome.</summary>
    public string FindExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_executable) && File.Exists(_executable)) return _executable!;
        foreach (var exe in new[] { "msedge.exe", "chrome.exe" })
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                try
                {
                    using var key = hive.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                    if (key?.GetValue(null) is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
                }
                catch { }
            }
        }
        foreach (var p in new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
        })
            if (File.Exists(p)) return p;
        throw new ToolError("Neither Microsoft Edge nor Google Chrome was found. Set browser.executable in the Argus config.");
    }

    /// <summary>Make sure the agent's browser is running; start it if needed. Returns true when it was started now.</summary>
    public bool Ensure(string? firstUrl)
    {
        if (Running) { TrackDownloads(); return false; }
        // Reuse a browser this profile already runs (e.g. after the server restarted).
        var portFile = Path.Combine(_profileDir, "DevToolsActivePort");
        if (File.Exists(portFile) && int.TryParse(File.ReadLines(portFile).FirstOrDefault(), out int existing) && Ping(existing)) { _port = existing; TrackDownloads(); return false; }

        Directory.CreateDirectory(_profileDir);
        try { File.Delete(portFile); } catch { }
        // ShellExecute, not CreateProcess: the browser must not inherit this server's stdio pipes. If it did, the MCP
        // client would never see end-of-stream on stdout while the browser window stays open, and could hang on exit.
        string Q(string s) => "\"" + s.Replace("\"", "") + "\"";
        var psi = new ProcessStartInfo(FindExecutable())
        {
            UseShellExecute = true,
            Arguments = string.Join(' ', "--remote-debugging-port=0", "--remote-allow-origins=*", "--user-data-dir=" + Q(_profileDir),
                "--no-first-run", "--no-default-browser-check",
                // A window fully covered by another one must keep rendering: otherwise screenshots and clicks wait for a frame that never comes.
                "--disable-features=Translate,CalculateNativeWinOcclusion", "--disable-backgrounding-occluded-windows", "--disable-renderer-backgrounding", "--new-window", Q(firstUrl ?? "about:blank")),
        };
        using var p = Process.Start(psi);
        BrowserPid = p?.Id;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 15_000)
        {
            Thread.Sleep(150);
            try
            {
                if (File.Exists(portFile) && int.TryParse(File.ReadLines(portFile).FirstOrDefault(), out int port) && Ping(port)) { _port = port; TrackDownloads(); return true; }
            }
            catch (IOException) { /* still being written */ }
        }
        throw new ToolError("The browser started but its DevTools endpoint did not come up within 15 s.");
    }

    // ---- downloads: the browser-wide DevTools target reports them ---------------------------------------

    private CdpTab? _browserTarget;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DownloadInfo> _downloads = new();

    /// <summary>The person's Downloads folder (where a person's own downloads go too).</summary>
    public static string DownloadsFolder()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders");
            if (key?.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") is string p && Directory.Exists(p)) return p;
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private void TrackDownloads()
    {
        if (_browserTarget is { Alive: true } || _port == 0) return;
        try
        {
            using var doc = JsonDocument.Parse(_http.GetStringAsync($"http://127.0.0.1:{_port}/json/version").Result);
            var target = CdpTab.Connect("browser", doc.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!);
            string dir = DownloadsFolder();
            target.Events += (method, p) =>
            {
                string S(string k) => p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                long L(string k) => p.TryGetProperty(k, out var v) && v.TryGetDouble(out double n) ? (long)n : 0;
                if (method == "Browser.downloadWillBegin")
                    _downloads[S("guid")] = new DownloadInfo(S("guid"), S("url"), Path.Combine(dir, S("suggestedFilename")), "in_progress", 0, 0, DateTimeOffset.Now, null);
                else if (method == "Browser.downloadProgress" && _downloads.TryGetValue(S("guid"), out var d))
                {
                    string state = S("state") switch { "completed" => "complete", "canceled" => "interrupted", _ => "in_progress" };
                    _downloads[d.Id] = d with
                    {
                        State = state, Received = L("receivedBytes"), Total = L("totalBytes"),
                        File = S("filePath") is { Length: > 0 } fp ? fp : d.File, Error = state == "interrupted" ? "canceled" : null,
                    };
                }
            };
            target.Call("Browser.setDownloadBehavior", new JsonObject { ["behavior"] = "allow", ["downloadPath"] = dir, ["eventsEnabled"] = true });
            _browserTarget?.Dispose();
            _browserTarget = target;
        }
        catch (Exception e) { Log.Debug("agent browser download tracking: " + e.Message); }
    }

    public List<DownloadInfo> Downloads()
    {
        if (!Running) throw new ToolError("The agent browser is not running. browser(action=open, url=…) starts it.");
        TrackDownloads();
        return [.. _downloads.Values.OrderByDescending(d => d.Started).Take(20)];
    }

    public List<TabInfo> Tabs()
    {
        if (!Running) throw new ToolError("The agent browser is not running: it was closed (by you, or by the browser itself). browser(action=open, url=…) starts it again.");
        var json = _http.GetStringAsync($"http://127.0.0.1:{_port}/json/list").Result;
        using var doc = JsonDocument.Parse(json);
        var list = new List<TabInfo>();
        foreach (var t in doc.RootElement.EnumerateArray())
        {
            if (t.GetProperty("type").GetString() != "page") continue;
            string url = t.GetProperty("url").GetString() ?? "";
            if (url.StartsWith("devtools://", StringComparison.Ordinal) || url.StartsWith("chrome-extension://", StringComparison.Ordinal)) continue;
            string id = t.GetProperty("id").GetString()!;
            list.Add(new TabInfo(id, t.GetProperty("title").GetString() ?? "", url,
                t.TryGetProperty("webSocketDebuggerUrl", out var ws) ? ws.GetString() ?? "" : "", SeqOf(id)));
        }
        // Tabs the person closed are gone from the list: drop their connections instead of keeping dead sockets forever.
        var open = list.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, cdp) in _tabs.ToArray())
            if (!open.Contains(id)) { _tabs.Remove(id); cdp.Dispose(); if (CurrentTabId == id) CurrentTabId = null; }
        // /json/list is not in opening order and changes when tabs close: sort by the numbers we handed out instead.
        return list.OrderBy(t => t.Seq).ToList();
    }

    public TabInfo NewTab(string url, bool show = true)
    {
        if (!show)
        {
            // The HTTP /json/new endpoint always activates its new tab. Use the browser target so background really
            // means background; never open a second tab as a fallback after a partially successful create request.
            using var version = JsonDocument.Parse(_http.GetStringAsync($"http://127.0.0.1:{_port}/json/version").GetAwaiter().GetResult());
            using var control = CdpTab.Connect("browser-create", version.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!);
            var created = control.Call("Target.createTarget", new JsonObject { ["url"] = url, ["background"] = true });
            string createdId = created.GetProperty("targetId").GetString()!;
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 5000)
            {
                if (Tabs().FirstOrDefault(t => t.Id == createdId) is { } tab) return tab;
                Thread.Sleep(50);
            }
            throw new ToolError("The background tab was created but is not ready yet. Use browser(action=tabs); do not open it again blindly.");
        }
        var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{_port}/json/new?{Uri.EscapeDataString(url)}");
        var resp = _http.SendAsync(req).Result;
        if (!resp.IsSuccessStatusCode) throw new ToolError($"The browser refused to open a tab ({(int)resp.StatusCode}).");
        using var doc = JsonDocument.Parse(resp.Content.ReadAsStringAsync().Result);
        var t = doc.RootElement;
        string id = t.GetProperty("id").GetString()!;
        return new TabInfo(id, t.GetProperty("title").GetString() ?? "", t.GetProperty("url").GetString() ?? "", t.GetProperty("webSocketDebuggerUrl").GetString() ?? "", SeqOf(id));
    }

    public void CloseTab(string id)
    {
        _http.GetAsync($"http://127.0.0.1:{_port}/json/close/{id}").Wait(3000);
        if (_tabs.Remove(id, out var c)) c.Dispose();
        if (CurrentTabId == id) CurrentTabId = null;
    }

    public void Activate(string id) { try { _http.GetAsync($"http://127.0.0.1:{_port}/json/activate/{id}").Wait(3000); } catch { } }

    /// <summary>Resolve "", "1", "2"… (position) or an id prefix to a tab, and connect to it.</summary>
    public (TabInfo info, CdpTarget cdp) Tab(string? selector)
    {
        var tabs = Tabs();
        if (tabs.Count == 0) throw new ToolError("The agent browser has no open tabs. browser(action=open, url=…) opens one.");
        TabInfo? t;
        if (string.IsNullOrWhiteSpace(selector))
            t = tabs.FirstOrDefault(x => x.Id == CurrentTabId) ?? tabs[0];
        else if (int.TryParse(selector, out int n))
            t = tabs.FirstOrDefault(x => x.Seq == n)
                ?? throw new ToolError($"There is no tab {n}. Open tabs are numbered {string.Join(", ", tabs.Select(x => x.Seq))} (browser(action=tabs) shows them).");
        else
            t = tabs.FirstOrDefault(x => x.Id.StartsWith(selector, StringComparison.OrdinalIgnoreCase))
                ?? tabs.FirstOrDefault(x => x.Title.Contains(selector, StringComparison.OrdinalIgnoreCase) || x.Url.Contains(selector, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolError($"No tab matches \"{selector}\". browser(action=tabs) lists them.");
        if (!_tabs.TryGetValue(t.Id, out var cdp) || !cdp.Alive)
        {
            cdp?.Dispose();
            if (t.WsUrl.Length == 0) throw new ToolError("That tab is already being debugged by another tool.");
            _tabs[t.Id] = cdp = CdpTab.Connect(t.Id, t.WsUrl);
        }
        CurrentTabId = t.Id;
        return (t, cdp);
    }
}
