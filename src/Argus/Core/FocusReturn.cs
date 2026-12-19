using Argus.Safety;

namespace Argus.Core;

/// <summary>
/// Gives the person their window back. When an agent action takes the foreground from one of the person's windows and
/// leaves a window the agent opened in front, the focus returns to the person's window once no tool call has run for
/// guard.return_focus_idle_ms — only if nobody touched the mouse or keyboard since the agent's last call, the agent's
/// window is still the one in front, and the person's window is still there and not minimised. It holds the input lock
/// while it switches (another session may be about to type) and sends no input: if Windows refuses, nothing changes.
/// </summary>
public sealed class FocusReturn : IDisposable
{
    private readonly Desk _desk;
    private readonly Func<Action, bool> _onDesk; // runs work only while no tool call of this process is running
    private readonly object _gate = new();
    private readonly System.Threading.Timer _timer;
    private IntPtr _person, _left;
    private long _lastEnd;
    private int _busy;

    public FocusReturn(Desk desk, Func<Action, bool> onDesk)
    {
        _desk = desk;
        _onDesk = onDesk;
        _timer = new System.Threading.Timer(_ => Tick(), null, 1000, 1000);
    }

    private bool Enabled => !string.Equals(_desk.Cfg.Guard.ReturnFocus?.Trim(), "off", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(_desk.Cfg.Guard.ReturnFocus?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>A top-level call starts. A call that may take the foreground remembers the person's window first.</summary>
    public void Begin(bool input)
    {
        lock (_gate)
        {
            _busy++;
            if (!input || _person != IntPtr.Zero || !Enabled) return;
            var fg = Native.GetForegroundWindow();
            if (IsPersons(fg)) _person = fg;
        }
    }

    /// <summary>A top-level call ended (whatever its result).</summary>
    public void End()
    {
        lock (_gate)
        {
            if (_busy > 0) _busy--;
            _lastEnd = Environment.TickCount64;
            if (_person == IntPtr.Zero) return;
            var fg = Native.GetForegroundWindow();
            if (fg == _person) { _person = _left = IntPtr.Zero; return; } // the person's window is in front again: nothing to give back
            _left = fg;
        }
    }

    private bool IsPersons(IntPtr h)
    {
        if (h == IntPtr.Zero || !Native.IsWindow(h)) return false;
        var w = _desk.Wins.Info(h);
        if (w.Title.Length == 0 || w.Class is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        return !_desk.IsOwned(w);
    }

    private void Tick()
    {
        long lastEnd;
        lock (_gate)
        {
            if (_person == IntPtr.Zero || _busy > 0) return;
            if (Environment.TickCount64 - _lastEnd < Math.Max(1000, _desk.Cfg.Guard.ReturnFocusIdleMs)) return;
            lastEnd = _lastEnd;
        }
        try { _onDesk(() => GiveBack(lastEnd)); }
        catch (Exception e) { Log.Warn("focus return failed: " + e.Message); }
    }

    private void GiveBack(long lastEnd)
    {
        IntPtr person, left;
        lock (_gate)
        {
            // A call started and ended since the tick looked: its own End decides again.
            if (_busy > 0 || _lastEnd != lastEnd || _person == IntPtr.Zero) return;
            person = _person; left = _left;
            _person = _left = IntPtr.Zero; // one attempt per loan, whatever happens below
        }
        var guard = _desk.Guard;
        var fg = Native.GetForegroundWindow();
        string? skip =
            guard.Halted ? "the emergency stop is on" :
            !guard.HooksActive ? "without input hooks Argus cannot tell whether the person is using the window in front" :
            guard.LastUserInputTick > lastEnd ? "the person used the mouse or keyboard since the agent's last call" :
            fg != left ? "the window in front changed since the agent's last call" :
            fg == IntPtr.Zero || !_desk.IsOwned(_desk.Wins.Info(fg)) ? "the window in front is not one the agent opened" :
            !Native.IsWindow(person) || !Native.IsWindowVisible(person) || Native.IsIconic(person) ? "the person's window is closed, hidden or minimised" :
            null;
        if (skip != null) { Log.Info("focus return skipped: " + skip); return; }

        try { InputLock.Acquire("argus", "return_focus", 0, CancellationToken.None, () => guard.Halted); }
        catch (Exception e) when (e is ToolError or OperationCanceledException) { Log.Info("focus return skipped: another session is using the input"); return; }
        try
        {
            if (Native.GetForegroundWindow() != left) { Log.Info("focus return skipped: the window in front changed"); return; }
            bool ok = WinMgr.FocusWithoutInput(person);
            if (ok) { _desk.FocusReturnedTo = person; _desk.FocusReturnedAt = Environment.TickCount64; }
            Log.Info(ok ? $"focus returned to the person's window {Txt.Q(Native.WindowText(person), 60)}" : "focus return: Windows refused the switch; the focus stays where it is");
        }
        finally { InputLock.Release(); }
    }

    public void Dispose() => _timer.Dispose();
}
