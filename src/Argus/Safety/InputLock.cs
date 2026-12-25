using System.Diagnostics;
using System.Text.Json;
using Argus.Core;

namespace Argus.Safety;

/// <summary>
/// One Argus session at a time drives the mouse, keyboard, window focus and clipboard — across processes, so two
/// clients (Claude Code and opencode, two agents) cannot interleave their input. Held for one call, or a whole batch.
/// Reads (see, find, screenshot, element text/info, window list, app list), browser page work over DevTools or the
/// extension and files do not need it. The shell does: a command can start programs that take the foreground.
/// </summary>
public static class InputLock
{
    private static readonly Mutex Gate = new(false, @"Local\Argus.Input");
    private static readonly string OwnerFile =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Argus", "input-owner.txt");

    private static readonly HashSet<string> Tools = ["click", "type", "key", "scroll", "drag", "element", "window", "app", "clipboard", "batch", "browser", "shell", "__hold_input"];

    /// <summary>
    /// Does this call use the shared input (mouse, keyboard, focus, clipboard writes) or change the foreground?
    /// Pure reads never wait for another session. Everything that may send input or raise a window holds the lock for
    /// the whole call, so a check made before acting (focus, what covers the target) is still true when it acts.
    /// </summary>
    public static bool Needed(string tool, JsonElement args)
    {
        if (!Tools.Contains(tool)) return false;
        string? action = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        return tool switch
        {
            "clipboard" => action is "set" or "set_image",
            "window" => action != "list",
            "browser" => action is "open" or "close" or "activate" or "handoff", // bringing a tab to the front changes the foreground window; page input is separately locked by tab
            "element" => action is not ("text" or "info" or "selection"),         // reading properties uses no input; patterns can raise or focus windows
            "app" => action is null or "launch",                    // list and running only read
            "shell" => true,                                        // a command can start programs that take the foreground or send keys
            "batch" => BatchNeeds(args),
            _ => true,
        };
    }

    /// <summary>A batch holds the input for all its steps if any step needs it; a batch of reads does not wait.</summary>
    private static bool BatchNeeds(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array) return true;
        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("tool", out var t) || t.ValueKind != JsonValueKind.String) return true;
            string name = t.GetString() ?? "";
            if (name == "batch") return true; // refused by batch itself; do not reason about it here
            var stepArgs = step.TryGetProperty("args", out var sa) && sa.ValueKind == JsonValueKind.Object ? sa : default;
            if (Needed(name, stepArgs)) return true;
        }
        return false;
    }

    /// <summary>Wait for the input; returns how long that took. Throws ToolError (BUSY) after maxWaitMs.</summary>
    public static long Acquire(string client, string tool, int maxWaitMs, CancellationToken ct, Func<bool> halted) =>
        AcquireChecked(client, tool, maxWaitMs, ct, halted).waited;

    /// <summary>Like Acquire; also says whether the previous owner died while holding it (it may have left input held down).</summary>
    public static (long waited, bool abandoned) AcquireChecked(string client, string tool, int maxWaitMs, CancellationToken ct, Func<bool> halted)
    {
        ct.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();
        bool abandoned = false;
        while (true)
        {
            try { if (Gate.WaitOne(100)) break; }
            catch (AbandonedMutexException) { abandoned = true; break; } // its owner died mid-action: the input is ours now
            ct.ThrowIfCancellationRequested();
            if (halted()) throw new OperationCanceledException();
            if (sw.ElapsedMilliseconds > maxWaitMs)
                throw ToolError.Busy($"BUSY: another Argus session is using the mouse and keyboard ({Owner()}). Nothing was done. " +
                    "Wait a little and try again, or ask the person which agent should go first.");
        }
        if (ct.IsCancellationRequested) { Release(); ct.ThrowIfCancellationRequested(); }
        try { File.WriteAllText(OwnerFile, $"{client}\t{Environment.ProcessId}\t{tool}\t{DateTimeOffset.Now.ToUnixTimeMilliseconds()}"); } catch { }
        return (sw.ElapsedMilliseconds, abandoned);
    }

    public static void Release()
    {
        try { Gate.ReleaseMutex(); } catch (ApplicationException) { /* not held by this thread */ }
    }

    private static string Owner()
    {
        try
        {
            var p = File.ReadAllText(OwnerFile).Split('\t');
            if (p.Length >= 4 && long.TryParse(p[3], out long since))
                return $"{p[0]}, process {p[1]}, {p[2]} for {(DateTimeOffset.Now.ToUnixTimeMilliseconds() - since) / 1000.0:0.0} s";
        }
        catch { }
        return "owner unknown";
    }
}
