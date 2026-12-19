using System.Diagnostics;
using Argus.Core;

namespace Argus.Safety;

/// <summary>Start (once) and connect to the shared host; every session uses the same one.</summary>
internal static class HostBootstrap
{
    public static bool Ensure(string? configPath)
    {
        if (HostClient.TryConnect(300) is { } probe) { probe.Dispose(); return true; }
        using var gate = new Mutex(false, HostNames.StartMutex);
        bool held;
        try { held = gate.WaitOne(15_000); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) return false;
        try
        {
            if (HostClient.TryConnect(300) is { } again) { again.Dispose(); return true; }
            var psi = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--host");
            if (!string.IsNullOrWhiteSpace(configPath)) { psi.ArgumentList.Add("--config"); psi.ArgumentList.Add(configPath); }
            try { using var p = Process.Start(psi); } catch (Exception e) { Log.Debug("host start: " + e.Message); return false; }
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 15_000)
            {
                if (HostClient.TryConnect(300) is { } c) { c.Dispose(); return true; }
                Thread.Sleep(150);
            }
            return false;
        }
        finally { gate.ReleaseMutex(); }
    }
}

/// <summary>How a session gets its runtime safety: the shared host, or an in-process guard if the host cannot start.</summary>
internal static class GuardRuntime
{
    public static IGuard Create(Config cfg, string? configPath) => new GuardProxy(cfg, configPath);
}
