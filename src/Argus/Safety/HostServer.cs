using System.Drawing;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;

namespace Argus.Safety;

/// <summary>
/// The one Argus host per Windows session: it owns the global hooks, the overlay, the tray icon and the halt state.
/// MCP sessions connect over a named pipe; the UI starts with the first registered session and the process exits
/// shortly after the last one disconnects. Nothing is drawn or hooked while no session is working.
/// </summary>
internal sealed class HostServer
{
    private sealed record Session(string Id, string Client, string Agent, Color Color);

    private readonly Config _cfg;
    private readonly HostShared _shared;
    private readonly object _gate = new();
    private readonly object _startGate = new();
    private readonly Dictionary<string, Session> _sessions = [];
    private readonly Dictionary<string, bool> _busyOf = [];
    private readonly Queue<string> _recent = new();
    private Guard? _guard;
    private Tray? _tray;
    private EventWaitHandle? _halt;
    private System.Threading.Timer? _haltMirror;
    private long _started, _lastEnd;
    private bool _hadSession;
    /// <summary>Whose name and colour the shared island, pointer and reticle show right now.</summary>
    private string? _worn;

    /// <summary>Inherited from the session that started this host: the automated suite's halt toggle is honoured only then.</summary>
    private static readonly bool TestHooks = Environment.GetEnvironmentVariable("ARGUS_TEST_HOOKS") == "1";

    private HostServer(Config cfg)
    {
        _cfg = cfg;
        _shared = HostShared.Create();
    }

    public static int Run(Config cfg)
    {
        using var single = new Mutex(false, HostNames.SingleMutex);
        try { if (!single.WaitOne(0)) return 0; } catch (AbandonedMutexException) { }
        return new HostServer(cfg).Loop();
    }

    private int Loop()
    {
        // The host is started with redirected stdio by a session: never touch those pipes.
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
        _started = Environment.TickCount64;
        _halt = new EventWaitHandle(false, EventResetMode.AutoReset, HostClient.HaltEventName);
        while (true)
        {
            var pipe = new NamedPipeServerStream(HostNames.Pipe, PipeDirection.InOut, 16, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var cts = new CancellationTokenSource(500);
            bool connected;
            try { pipe.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult(); connected = true; }
            catch { connected = false; }
            if (connected) _ = Task.Run(() => Handle(pipe));
            else pipe.Dispose();
            bool exit;
            lock (_gate) exit = _sessions.Count == 0 && (_hadSession ? Environment.TickCount64 - _lastEnd > 10_000 : Environment.TickCount64 - _started > 60_000);
            if (exit) break;
        }
        if (_guard?.UiThreadWindow is { } ui)
            try { ui.Invoke(() => _tray?.Dispose()); } catch { }
        _haltMirror?.Dispose();
        _guard?.Dispose();
        _shared.Dispose();
        _halt?.Dispose();
        return 0;
    }

    /// <summary>The hooks, overlay and tray are created on the first registered session, not at host startup.</summary>
    private Guard EnsureStarted()
    {
        lock (_startGate)
        {
            if (_guard != null) return _guard;
            var guard = new Guard(_cfg) { Shared = _shared };
            // The quick stop is only armed while some session worked recently: Esc in a game must not stop anything.
            guard.QuickStopAllowed = () => Environment.TickCount64 - _shared.LastActivityTick < 120_000;
            guard.HaltRequested += () => { _shared.Halted = true; try { _halt?.Set(); } catch { } };
            guard.Resumed += () => { _shared.Halted = false; try { _halt?.Set(); } catch { } };
            guard.Start();
            _shared.HooksActive = guard.HooksActive;
            _shared.HotkeyActive = guard.HotkeyActive;
            _shared.Halted = guard.Halted;
            // The guard is the authority on halt; the shared map is only its mirror. Anything else that writes the map
            // (another process of this user) is overwritten within 100 ms, and sessions are told.
            _haltMirror = new System.Threading.Timer(_ =>
            {
                if (_shared.Halted == guard.Halted) return;
                Log.Warn("The shared halt state disagreed with the host; restored it");
                _shared.Halted = guard.Halted;
                try { _halt?.Set(); } catch { }
            }, null, 100, 100);
            if (_cfg.Overlay.Tray && guard.UiThreadWindow is { } ui)
                try { ui.Invoke(() => _tray = Tray.Create(_cfg, guard, new Identity(_cfg.Overlay.AgentName, _cfg.Overlay.AgentColor), ClientName, RecentActions)); }
                catch (Exception e) { Log.Warn("Tray unavailable: " + e.Message); }
            _guard = guard;
            return guard;
        }
    }

    private string ClientName()
    {
        lock (_gate)
        {
            if (_sessions.Count == 0) return "Argus";
            if (_sessions.Count == 1) return Identity.Pretty(_sessions.Values.First().Client) is { Length: > 0 } one ? one : "Argus";
            return $"{_sessions.Count} Argus sessions";
        }
    }

    private string[] RecentActions() { lock (_gate) return [.. _recent]; }

    private void AddRecent(string line)
    {
        if (line.Length == 0) return;
        lock (_gate)
        {
            _recent.Enqueue(Txt.Clip(line, 80));
            while (_recent.Count > 12) _recent.Dequeue();
        }
    }

    private void Unregister(string session)
    {
        bool wasBusy, empty;
        lock (_gate)
        {
            _sessions.Remove(session);
            if (_worn == session) _worn = null;
            wasBusy = _busyOf.Remove(session) && _busyOf.Values.All(v => !v);
            empty = _sessions.Count == 0;
            if (empty) { _hadSession = true; _lastEnd = Environment.TickCount64; }
        }
        if (wasBusy) _tray?.SetBusy(false);
        // Only the last session's departure means "nothing drives this computer any more".
        if (empty) _guard?.Overlay?.Detach();
    }

    private static string Str(JsonElement m, string k) => m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static string? Opt(JsonElement m, string k) => m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int Num(JsonElement m, string k) => m.TryGetProperty(k, out var v) && v.TryGetInt32(out int n) ? n : 0;

    private void Handle(NamedPipeServerStream pipe)
    {
        using (pipe)
        using (var reader = new StreamReader(pipe, new UTF8Encoding(false)))
        using (var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true })
        {
            var writeGate = new object();
            void Reply(JsonObject o) { lock (writeGate) { try { writer.WriteLine(o.ToJsonString()); } catch { } } }
            string? session = null;
            try
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    using var doc = JsonDocument.Parse(line);
                    var m = doc.RootElement;
                    int? id = m.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int n) ? n : null;
                    switch (Str(m, "op"))
                    {
                        case "register":
                        {
                            session = Str(m, "session");
                            var color = Identity.TryParse(Str(m, "color"), out var c) ? c : Color.Teal;
                            lock (_gate) _sessions[session] = new Session(session, Str(m, "client"), Str(m, "agent"), color);
                            var guard = EnsureStarted();
                            var reply = new JsonObject
                            {
                                ["ok"] = true,
                                ["animations"] = guard.Overlay?.Animations ?? false,
                                ["aimLead"] = guard.Overlay?.AimLeadMs ?? 70,
                                ["halted"] = _shared.Halted,
                                ["hooks"] = _shared.HooksActive,
                                ["hotkey"] = _shared.HotkeyActive,
                            };
                            if (id != null) { reply["id"] = id; Reply(reply); }
                            break;
                        }
                        case "unregister":
                            if (session != null) { Unregister(session); session = null; }
                            break;
                        case "overlay":
                            OverlayCall(m);
                            break;
                        case "stop":
                            _guard?.RequestStop(Str(m, "from"));
                            break;
                        case "toggle":
                            // Toggling also resumes. Any process of this user can reach the pipe, so outside the test suite
                            // only the person (hotkey, physical click on Resume) may resume.
                            if (TestHooks) _guard?.ToggleForTest();
                            else Log.Warn("Ignored a halt toggle over the host pipe: test hooks are off");
                            break;
                        case "test_worn":
                        {
                            // Test hooks only: whose identity the shared overlay shows now.
                            if (!TestHooks || id == null) break;
                            string agent;
                            lock (_gate) agent = _worn != null && _sessions.TryGetValue(_worn, out var w) ? w.Agent : "";
                            Reply(new JsonObject { ["id"] = id, ["ok"] = true, ["agent"] = agent });
                            break;
                        }
                        case "ask":
                        {
                            (bool ok, string why) ans = (false, "unsupported");
                            if (_guard?.Overlay is { } ov)
                            {
                                int tmo = Math.Clamp(Num(m, "timeout_ms"), 5000, 600_000);
                                try { ans = ov.Ask(Str(m, "message"), CancellationToken.None, tmo); } catch { ans = (false, "error"); }
                            }
                            var reply = new JsonObject { ["ok"] = ans.ok, ["why"] = ans.why };
                            if (id != null) { reply["id"] = id; Reply(reply); }
                            break;
                        }
                    }
                }
            }
            catch { }
            finally { if (session != null) Unregister(session); }
        }
    }

    /// <summary>
    /// The overlay is shared by every session: before it shows a session's step it takes that session's name and colour,
    /// so two agents never act under one name. Aiming and keys happen under the input lock (one session at a time), and
    /// a call that starts while another session is busy does not take the island from it.
    /// </summary>
    private void Wear(Overlay ov, string sessionId, bool always)
    {
        Session? s;
        lock (_gate)
        {
            if (sessionId.Length == 0 || _worn == sessionId || !_sessions.TryGetValue(sessionId, out s) || s.Agent.Length == 0) return;
            if (!always && _busyOf.Any(b => b.Value && b.Key != sessionId)) return;
            _worn = sessionId;
        }
        ov.SetIdentity(s.Agent, s.Color);
    }

    private void OverlayCall(JsonElement m)
    {
        var ov = _guard?.Overlay;
        if (ov == null) return;
        string sid = Str(m, "session");
        switch (Str(m, "call"))
        {
            case "begin":
                Wear(ov, sid, always: false);
                ov.Begin(Str(m, "tool")); AddRecent(Str(m, "tool")); _tray?.SetBusy(true);
                lock (_gate) _busyOf[sid] = true;
                break;
            case "end":
                ov.End(); _tray?.SetBusy(false);
                lock (_gate) _busyOf[Str(m, "session")] = false;
                break;
            case "activity":
                Wear(ov, sid, always: false);
                ov.Activity(Str(m, "tool"), Opt(m, "subject")); AddRecent($"{Str(m, "tool")} {Opt(m, "subject")}".Trim());
                break;
            case "keys": Wear(ov, sid, always: true); ov.Keys(Str(m, "keys")); break;
            case "waiting": ov.Waiting(Opt(m, "summary")); break;
            case "aim": Wear(ov, sid, always: true); ov.Aim(new Point(Num(m, "x"), Num(m, "y")), Opt(m, "label")); break;
            case "identity":
            {
                var color = Identity.TryParse(Opt(m, "color"), out var c) ? c : Color.Teal;
                bool show;
                lock (_gate)
                {
                    if (sid.Length > 0 && _sessions.TryGetValue(sid, out var s)) _sessions[sid] = s with { Agent = Str(m, "name"), Color = color };
                    // Shown now only if nobody else wears the overlay; otherwise on this session's next step.
                    show = _worn == null || _worn == sid || sid.Length == 0;
                    if (show && sid.Length > 0) _worn = sid;
                }
                if (show) ov.SetIdentity(Str(m, "name"), color);
                break;
            }
            case "detach": break; // a session leaving is handled on unregister: the overlay is shared
            case "step_aside": ov.StepAsideIfCovering(new Point(Num(m, "x"), Num(m, "y"))); break;
        }
    }
}
