using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;

namespace Argus.Safety;

/// <summary>
/// A session's view of the one shared Argus host. Halt state and physical input come from shared memory (cheap
/// enough to read on every keystroke), overlay text goes over the pipe. If the host cannot be reached it falls
/// back to an in-process Guard, so a session never loses the kill switch.
/// </summary>
internal sealed class GuardProxy : IGuard
{
    private readonly Config _cfg;
    private readonly string? _configPath;
    private readonly OverlayProxy _overlay;
    private Guard? _local;
    private HostClient? _client;
    private HostShared? _shared;
    private Thread? _watch;
    private readonly ManualResetEventSlim _stopWatch = new();
    private bool _registered;
    private long _actionStart = long.MaxValue, _travel0;
    private readonly Queue<long> _actionTimes = new();
    private readonly object _gate = new();

    public event Action? HaltRequested;
    public event Action? Resumed;

    public GuardProxy(Config cfg, string? configPath)
    {
        _cfg = cfg;
        _configPath = configPath;
        _overlay = new OverlayProxy();
    }

    public IOverlay? Overlay => _local != null ? ((IGuard)_local).Overlay : _overlay;
    public bool Halted => _local?.Halted ?? _shared?.Halted ?? false;
    public bool HotkeyActive => _local?.HotkeyActive ?? _shared?.HotkeyActive ?? false;
    public bool HooksActive => _local?.HooksActive ?? _shared?.HooksActive ?? false;
    public long LastUiEventTick => _local?.LastUiEventTick ?? _shared?.LastUiEventTick ?? 0;
    public long LastUserInputTick => _local?.LastUserInputTick ?? _shared?.LastUserInputTick ?? 0;
    public bool HumanTookOver => _local != null
        ? ((IGuard)_local).HumanTookOver
        : _shared != null && _cfg.Guard.YieldToUser && HooksActive && _actionStart != long.MaxValue &&
          (_shared.LastKeyDownTick > _actionStart || _shared.LastDeliberateTick > _actionStart ||
           _shared.Travel - _travel0 >= Math.Max(1, _cfg.Guard.TakeoverMovePx));

    public void Start()
    {
        if (_local != null || _client != null) return;
        if (Connect())
        {
            Log.Info("shared host: one Argus host owns the hooks, overlay and halt for every session");
            return;
        }
        Log.Warn("The shared Argus host is unavailable; falling back to a per-session guard.");
        _local = new Guard(_cfg);
        _local.HaltRequested += () => { try { HaltRequested?.Invoke(); } catch { } };
        _local.Resumed += () => { try { Resumed?.Invoke(); } catch { } };
        _local.Start();
    }

    private bool Connect()
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!HostBootstrap.Ensure(_configPath)) return false;
            var shared = HostShared.TryOpen();
            var client = HostClient.TryConnect(1000);
            if (shared != null && client != null)
            {
                _shared = shared;
                _client = client;
                _overlay.Configure(client, client.SessionId);
                try
                {
                    var hello = client.Request(new JsonObject { ["op"] = "register", ["session"] = client.SessionId, ["client"] = "", ["agent"] = _cfg.Overlay.AgentName ?? "", ["color"] = _cfg.Overlay.AgentColor ?? "" });
                    _overlay.ConfigureValues(hello);
                    _registered = true;
                    _watch = new Thread(Watch) { IsBackground = true, Name = "host-halt-watch" };
                    _watch.Start();
                    return true;
                }
                catch { _overlay.Configure(null, null); _client = null; client.Dispose(); shared.Dispose(); _shared = null; }
            }
            else { shared?.Dispose(); client?.Dispose(); }
        }
        return false;
    }

    /// <summary>Wait on the host's halt event and raise the same events the local guard would.</summary>
    private void Watch()
    {
        try
        {
            using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, HostClient.HaltEventName);
            bool last = _shared!.Halted;
            while (!_stopWatch.IsSet)
            {
                ev.WaitOne(250);
                bool now = _shared.Halted;
                if (now == last) continue;
                last = now;
                if (now) { try { HaltRequested?.Invoke(); } catch { } } else { try { Resumed?.Invoke(); } catch { } }
            }
        }
        catch { }
    }

    public void EnsureRunning()
    {
        if (_local != null) { _local.EnsureRunning(); return; }
        if (Halted) throw ToolError.Halted($"HALTED: the user pressed the emergency stop ({_cfg.Guard.KillSwitch}). All actions are blocked until the user presses it again. Stop working and tell the user; you cannot resume this yourself.");
    }

    public void NoteActivity() => _shared?.NoteActivity();

    public string? BeforeAction(CancellationToken ct, bool yieldToUser = true)
    {
        if (_local != null) return _local.BeforeAction(ct, yieldToUser);
        _actionStart = long.MaxValue;
        EnsureRunning();
        NoteActivity();
        if (_cfg.Guard.MaxActionsPerMinute > 0)
        {
            lock (_gate)
            {
                long now = Environment.TickCount64;
                while (_actionTimes.Count > 0 && now - _actionTimes.Peek() > 60_000) _actionTimes.Dequeue();
                if (_actionTimes.Count >= _cfg.Guard.MaxActionsPerMinute)
                    throw new ToolError($"Rate limit: more than {_cfg.Guard.MaxActionsPerMinute} actions in the last minute. Pause and re-check that you are making progress instead of looping.");
                _actionTimes.Enqueue(now);
            }
        }
        if (!yieldToUser || !_cfg.Guard.YieldToUser || !HooksActive) { Baseline(); return null; }
        string? waited = null;
        try { waited = WaitForUserIdle(ct); }
        finally { Baseline(); }
        return waited;
    }

    private void Baseline()
    {
        _travel0 = _shared?.Travel ?? 0;
        _actionStart = Environment.TickCount64;
    }

    private string? WaitForUserIdle(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        bool waited = false;
        while (Environment.TickCount64 - (_shared?.LastUserInputTick ?? 0) < _cfg.Guard.UserIdleMs)
        {
            if (!waited) _overlay.Activity("yield", null);
            waited = true;
            if (sw.ElapsedMilliseconds > _cfg.Guard.UserWaitMaxMs)
                throw new ToolError($"The user is actively using the mouse/keyboard (waited {_cfg.Guard.UserWaitMaxMs} ms). Action not performed to avoid fighting them. Retry shortly or ask the user.");
            ct.ThrowIfCancellationRequested();
            EnsureRunning();
            Thread.Sleep(50);
        }
        return waited ? $"(waited {sw.ElapsedMilliseconds} ms for the user to stop using mouse/keyboard)" : null;
    }

    public void NotePhysicalInput(bool key, bool button, int travel)
    {
        if (_local != null) { ((IGuard)_local).NotePhysicalInput(key, button, travel); return; }
        if (_shared is not { } shared) return;
        long now = Environment.TickCount64;
        shared.LastUserInputTick = now;
        if (key) shared.KeyDown(now);
        if (button) shared.Deliberate(now);
        if (travel > 0) shared.AddTravel(travel);
    }

    public void RequestStop(string from)
    {
        if (_local != null) { _local.RequestStop(from); return; }
        try { _client?.Send(new JsonObject { ["op"] = "stop", ["from"] = from }); } catch { }
    }

    public string? ScanForInjection(string screenText) => Guard.ScanForInjection(_cfg, screenText);

    public void ToggleForTest()
    {
        if (_local != null) { _local.ToggleForTest(); return; }
        try { _client?.Send(new JsonObject { ["op"] = "toggle" }); } catch { }
    }

    public void SimulateUserInputForTest()
    {
        if (_local != null) { _local.SimulateUserInputForTest(); return; }
        _shared?.KeyDown(Environment.TickCount64 + 1);
        _shared?.Deliberate(Environment.TickCount64 + 1);
        _shared?.LastUserInputTick = Environment.TickCount64 + 1;
    }

    public void Dispose()
    {
        _stopWatch.Set();
        if (_client != null && _registered)
            try { _client.Send(new JsonObject { ["op"] = "unregister", ["session"] = _client.SessionId }); } catch { }
        _client?.Dispose();
        _shared?.Dispose();
        _local?.Dispose();
    }
}

/// <summary>Overlay calls of one session, forwarded to the single overlay in the host.</summary>
internal sealed class OverlayProxy : IOverlay
{
    private HostClient? _client;
    private string? _session;

    public bool Animations { get; private set; }
    public int AimLeadMs { get; private set; } = 70;

    internal void Configure(HostClient? client, string? session) { _client = client; _session = session; }
    internal void ConfigureValues(JsonElement hello)
    {
        Animations = hello.TryGetProperty("animations", out var a) && a.ValueKind == JsonValueKind.True;
        AimLeadMs = hello.TryGetProperty("aimLead", out var b) && b.TryGetInt32(out int n) ? n : 70;
    }

    private void Op(string call, Action<JsonObject>? fill = null)
    {
        if (_client == null || _session == null) return;
        var m = new JsonObject { ["op"] = "overlay", ["session"] = _session, ["call"] = call };
        fill?.Invoke(m);
        try { _client.Send(m); } catch { }
    }

    public void Begin(string tool) => Op("begin", m => m["tool"] = tool);
    public void End() => Op("end");
    public void Activity(string tool, string? subject) => Op("activity", m => { m["tool"] = tool; m["subject"] = subject; });
    public void Keys(string combos) => Op("keys", m => m["keys"] = combos);
    public void Waiting(string? summary) => Op("waiting", m => m["summary"] = summary);

    public (bool ok, string why) Ask(string message, CancellationToken ct, int timeoutMs)
    {
        if (_client == null || _session == null) return (false, "unsupported");
        try
        {
            var r = _client.Request(new JsonObject { ["op"] = "ask", ["session"] = _session, ["message"] = message, ["timeout_ms"] = timeoutMs }, timeoutMs + 15_000, ct);
            bool ok = r.ValueKind == System.Text.Json.JsonValueKind.Object && r.TryGetProperty("ok", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.True;
            string why = r.ValueKind == System.Text.Json.JsonValueKind.Object && r.TryGetProperty("why", out var w) && w.ValueKind == System.Text.Json.JsonValueKind.String ? w.GetString() ?? "" : "";
            return (ok, why.Length > 0 ? why : ok ? "approved" : "declined");
        }
        catch (OperationCanceledException) { throw; }
        catch { return (false, "timeout"); } // host gone or silent: deny, never approve by default
    }
    public void Detach() => Op("detach");
    public void SetIdentity(string name, Color color) => Op("identity", m => { m["name"] = name; m["color"] = $"#{color.R:x2}{color.G:x2}{color.B:x2}"; });
    public void Aim(Point p, string? label) => Op("aim", m => { m["x"] = p.X; m["y"] = p.Y; m["label"] = label; });
    public void StepAsideIfCovering(Point p) => Op("step_aside", m => { m["x"] = p.X; m["y"] = p.Y; });
}
