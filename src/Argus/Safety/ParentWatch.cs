using System.Diagnostics;
using Argus.Core;

namespace Argus.Safety;

/// <summary>
/// The MCP client starts this process and is supposed to stop it. Clients crash, restarts leave orphans behind,
/// and an orphan keeps global hooks alive: when the parent goes away, so does this session.
/// </summary>
internal static class ParentWatch
{
    public static void Start(bool enabled = true)
    {
        if (!enabled) return;
        try
        {
            int parent = Native.ParentProcessId();
            if (parent <= 0) return;
            var p = Process.GetProcessById(parent);
            string name = p.ProcessName.ToLowerInvariant();
            // A shell in between is a launcher, not the client that owns this session: it exits while the client lives.
            if (name is "cmd" or "powershell" or "pwsh" or "conhost" or "wsl" or "wt") return;
            _ = p.StartTime; // fails early when the process is already gone
            new Thread(() =>
            {
                try { p.WaitForExit(); } catch { }
                Log.Info("MCP client exited: stopping this session");
                Environment.Exit(0);
            }) { IsBackground = true, Name = "parent-watch" }.Start();
        }
        catch { /* no parent to watch: stdin still ends the session */ }
    }
}
