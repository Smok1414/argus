using System.Drawing;

namespace Argus.Safety;

/// <summary>The part of the overlay the tools use; the real overlay in the shared host, or a proxy to it.</summary>
public interface IOverlay
{
    bool Animations { get; }
    int AimLeadMs { get; }
    void Begin(string tool);
    void End();
    void Activity(string tool, string? subject);
    void Keys(string combos);
    void Waiting(string? summary);
    /// <summary>Ask the person on the island itself (physical-click Allow/Deny buttons); blocks until answered, timed out or cancelled.</summary>
    (bool ok, string why) Ask(string message, CancellationToken ct, int timeoutMs);
    void Detach();
    void SetIdentity(string name, Color color);
    void Aim(Point p, string? label);
    void StepAsideIfCovering(Point p);
}

/// <summary>
/// Runtime safety as the tools see it: the real guard (inside the shared host process) or a proxy that talks to it.
/// One host owns the global hooks, the overlay and the halt state; every MCP session shares them.
/// </summary>
public interface IGuard : IDisposable
{
    bool Halted { get; }
    bool HotkeyActive { get; }
    bool HooksActive { get; }
    long LastUiEventTick { get; }
    /// <summary>When the person last pressed a key or used the mouse (physical input only); 0 when unknown.</summary>
    long LastUserInputTick { get; }
    bool HumanTookOver { get; }
    IOverlay? Overlay { get; }
    event Action? HaltRequested;
    event Action? Resumed;
    void Start();
    void EnsureRunning();
    /// <summary>Tell the host that this session is doing something now (arms the Esc Esc quick stop).</summary>
    void NoteActivity();
    string? BeforeAction(CancellationToken ct, bool yieldToUser = true);
    /// <summary>The person used the mouse or keyboard where the hooks of a normal process cannot see it (an administrator window).</summary>
    void NotePhysicalInput(bool key, bool button, int travel);
    void RequestStop(string from);
    string? ScanForInjection(string screenText);
    void ToggleForTest();
    void SimulateUserInputForTest();
}
