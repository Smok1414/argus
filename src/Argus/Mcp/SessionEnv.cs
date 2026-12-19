using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Safety;
using Argus.Tools;

namespace Argus.Mcp;

/// <summary>
/// Process-wide environment shared by every MCP session of one daemon: one desk, one guard, one recorder,
/// one browser link. The visible/hooked part still starts only on the first tool call.
/// </summary>
internal sealed class SessionEnv : IDisposable
{
    public readonly Config Cfg;
    public readonly Desk Desk;
    public readonly IGuard Guard;
    public readonly Recorder Recorder;
    /// <summary>Gives the person their window back once the agent has been quiet (guard.return_focus).</summary>
    public readonly FocusReturn Focus;

    private readonly Audit _events;
    private readonly object _startGate = new();
    private readonly System.Threading.Timer _trimmer;
    private ExtensionHub? _hub;
    private bool _started;
    private long _lastActivity = Environment.TickCount64, _trimmedAt;
    private int _busy;

    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);

    public SessionEnv(Config cfg, Desk desk, IGuard guard, Recorder recorder)
    {
        Cfg = cfg; Desk = desk; Guard = guard; Recorder = recorder;
        Focus = new FocusReturn(desk, McpServer.TryOnDesk);
        _events = new Audit(cfg);
        Guard.HaltRequested += () => _events.RecordEvent("halt");
        Guard.Resumed += () => _events.RecordEvent("resume");
        // Many chats can keep many servers alive for hours: when nothing happened for a while, give memory back.
        _trimmer = new System.Threading.Timer(_ =>
        {
            long activity = Volatile.Read(ref _lastActivity);
            if (Environment.TickCount64 - activity < 30_000 || Volatile.Read(ref _busy) > 0) return;
            if (Interlocked.Exchange(ref _trimmedAt, activity) == activity) return; // already trimmed since the last activity
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, -1, -1);
        }, null, 15_000, 15_000);
    }

    public ExtensionHub? Hub { get { lock (_startGate) return _hub; } }
    public void Touch() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);
    public void Busy(bool start) => Interlocked.Add(ref _busy, start ? 1 : -1);

    /// <summary>Runs on the first tool call of any session: start hooks, overlay, tray host link and the browser link once.</summary>
    public void BeforeFirstCall(string clientName, string sessionId)
    {
        lock (_startGate)
        {
            if (_started) return;
            _started = true;
            Guard.Start();
            // The agent's name and colour, on its pointer and reticle.
            Guard.Overlay?.SetIdentity(Desk.Identity.Name, Desk.Identity.Color);
            Desk.Identity.Changed += () => Guard.Overlay?.SetIdentity(Desk.Identity.Name, Desk.Identity.Color);
            _hub = ExtensionHub.Start(Cfg); // finds the Argus browser extension's bridge (the person's own Chrome / Edge)
            if (_hub != null)
            {
                var hub = _hub;
                // The Argus panel in the browser: a live feed of what this session does, and a Stop button.
                JsonObject State() => new()
                {
                    ["type"] = "state", ["halted"] = Guard.Halted, ["client"] = clientName, ["pid"] = Environment.ProcessId,
                    ["name"] = Desk.Identity.Name, ["color"] = Desk.Identity.Hex,
                    ["group"] = Desk.Identity.NameChosen ? Desk.Identity.Name : "Argus", // the tab group keeps "Argus" until the agent names itself
                    ["session_id"] = sessionId, ["recording"] = Recorder.Enabled,
                };
                hub.Greeting = State;
                Guard.HaltRequested += () => hub.Notify(State());
                Guard.Resumed += () => hub.Notify(State());
                hub.StopRequested += () => Guard.RequestStop("the Argus panel in the browser");
                Desk.Identity.Changed += () => hub.Notify(State());
            }
        }
    }

    public void Dispose() { _trimmer.Dispose(); Focus.Dispose(); }
}
