using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

/// <summary>
/// expect={…} on an action: what should be true afterwards, checked right away. A delta says what changed; an
/// expectation says whether the task step worked — a validation error instead of "Saved" fails the call, with what is
/// there instead. The action itself is never repeated: the agent decides, knowing the input was sent.
/// </summary>
internal static class Expectations
{
    /// <summary>Check expect={…} before the action runs: a typo must not be found out after the click was sent.</summary>
    public static void Validate(ToolDef tool, ToolCtx c)
    {
        if (!c.Has("expect")) return;
        var e = c.Args.GetProperty("expect");
        if (e.ValueKind != JsonValueKind.Object)
            throw new ToolError("expect must be an object, e.g. {\"text\": \"Saved\"} or {\"window\": \"Save As\"}. Nothing was done.");
        string[] allowed = tool.Name == "browser" ? ["text", "element", "gone", "url"] : ["text", "element", "gone", "window", "window_gone"];
        int conditions = 0;
        foreach (var p in e.EnumerateObject())
        {
            if (p.Name == "timeout_ms")
            {
                int timeout;
                bool number = p.Value.ValueKind == JsonValueKind.Number ? p.Value.TryGetInt32(out timeout)
                    : int.TryParse(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null, out timeout);
                if (!number || timeout is < 100 or > 120_000) throw new ToolError("expect.timeout_ms must be an integer from 100 to 120000 milliseconds. Nothing was done.");
                continue;
            }
            if (!allowed.Contains(p.Name))
                throw new ToolError($"expect.{p.Name} is not an expectation for {tool.Name}; use {string.Join(", ", allowed)} (and timeout_ms). Nothing was done.");
            if (p.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.Value.GetString()))
                throw new ToolError($"expect.{p.Name} must be a non-empty string. Nothing was done.");
            conditions++;
        }
        if (conditions == 0) throw new ToolError($"expect names no condition; use {string.Join(", ", allowed)}. Nothing was done.");
    }

    public static ToolResult Apply(ToolDef tool, ToolCtx c, ToolResult r)
    {
        if (r.IsError || !c.Has("expect")) return r;
        var e = c.Args.GetProperty("expect");
        if (e.ValueKind != JsonValueKind.Object)
            return Fail(r, "expect must be an object, e.g. {\"text\": \"Saved\"} or {\"window\": \"Save As\"}.", "");
        int timeout = e.TryGetProperty("timeout_ms", out var tm) && (tm.ValueKind == JsonValueKind.Number ? tm.TryGetInt32(out int t) : int.TryParse(tm.GetString(), out t)) ? Math.Clamp(t, 100, 120_000) : 5000;
        var conditions = e.EnumerateObject().Where(p => p.Name != "timeout_ms")
            .Select(p => (key: p.Name, value: p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText())).ToList();
        if (conditions.Count == 0) return Fail(r, "expect names no condition (text, element, gone, window, window_gone or url).", "");

        // Pin once. A second client or the person changing focus must never change what we verify.
        Func<JsonElement, (bool? met, string detail)> probe = c.ExpectationProbe ??
            (tool.Name == "browser" ? _ => (null, "The browser target is unavailable; it was not reselected.") : DesktopProbe(c));
        var sw = Stopwatch.StartNew();
        (bool? met, string detail) last = (null, "No observation was available.");
        while (true)
        {
            c.Ct.ThrowIfCancellationRequested();
            c.Desk.Guard.EnsureRunning();
            try { last = probe(e); }
            catch (ToolError error) when (!error.Message.StartsWith("Refused", StringComparison.OrdinalIgnoreCase)) { last = (null, Txt.Clip(error.Message, 240)); }
            if (last.met == true)
            {
                r.Text.Append($"✓ expected {string.Join(" and ", conditions.Select(p => p.key + " " + Txt.Q(p.value, 60)))} — met together after {sw.ElapsedMilliseconds} ms\n");
                if (HeldBefore(c, e)) r.Text.Append("  ! this was already true before the action, so it does not prove the action worked; expect something that only appears afterwards\n");
                return r;
            }
            if (sw.ElapsedMilliseconds >= timeout) break;
            c.Ct.WaitHandle.WaitOne((int)Math.Min(100, timeout - sw.ElapsedMilliseconds));
        }
        string wanted = string.Join(" and ", conditions.Select(p => p.key + " " + Txt.Q(p.value, 60)));
        return Fail(r, $"{wanted} — {(last.met == null ? "could not be checked" : "not true")} within {timeout} ms", last.detail);
    }

    /// <summary>Whether text / element / gone already held in the tree read just before the action (desktop only; unknown counts as no).</summary>
    private static bool HeldBefore(ToolCtx c, JsonElement e)
    {
        if (c.Before is not { TreeError: null, Trees.Count: > 0 } before) return false;
        bool any = false;
        foreach (var p in e.EnumerateObject())
        {
            if (p.Name == "timeout_ms") continue;
            if (p.Name is not ("text" or "element" or "gone")) return false; // a window that opened is its own proof
            string value = p.Value.GetString()!;
            if (Uia.TryParseRef(value, out _)) return false;
            bool present = p.Name == "text"
                ? before.Trees.Any(t => t.All.Any(n => !n.Password && (n.Name.Contains(value, StringComparison.OrdinalIgnoreCase) || n.Value.Contains(value, StringComparison.OrdinalIgnoreCase))))
                : before.Trees.Any(t => Uia.Search(t, value).Count > 0);
            if (present == (p.Name == "gone")) return false;
            any = true;
        }
        return any;
    }

    private static ToolResult Fail(ToolResult r, string what, string detail)
    {
        r.IsError = true;
        r.Failure = "expectation";
        r.Text.Append($"✗ EXPECTATION NOT MET: {what}. The action itself WAS carried out — do not repeat it blindly; look at what happened first (the delta above, or see).\n");
        var lines = detail.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(8).ToList();
        if (lines.Count > 0) r.Text.Append("  what is there instead: ").Append(string.Join("\n  ", lines)).Append('\n');
        return r;
    }

    private static Func<JsonElement, (bool? met, string detail)> DesktopProbe(ToolCtx c)
    {
        var desk = c.Desk;
        IntPtr target = c.ObservationHwnd;
        if (target == IntPtr.Zero && c.Args.GetProperty("expect").EnumerateObject().Any(p => p.Name is "text" or "element" or "gone"))
        {
            try { target = Kit.CheckedWindow(c).Hwnd; } catch (ToolError) { }
        }
        return expectation =>
        {
            var windows = desk.Wins.List();
            UiTree? tree = null;
            bool needTree = expectation.EnumerateObject().Any(p => p.Name is "text" or "element" or "gone");
            if (needTree && target != IntPtr.Zero && Native.IsWindow(target))
            {
                var win = desk.Wins.Info(target);
                desk.Cfg.CheckApp(win.Process, win.Title);
                tree = desk.Uia.Snapshot(win, timeoutMs: 1000);
                desk.Uia.FillTextValues(tree);
            }
            foreach (var p in expectation.EnumerateObject())
            {
                if (p.Name == "timeout_ms") continue;
                string value = p.Value.GetString()!;
                bool present;
                if (p.Name is "window" or "window_gone")
                    present = windows.Any(w => w.Ref == value || w.Title.Contains(value, StringComparison.OrdinalIgnoreCase) || w.Process.Contains(value, StringComparison.OrdinalIgnoreCase));
                else
                {
                    if (tree == null) return (null, "The pinned target window is unavailable; another window was not selected.");
                    if (p.Name == "text") present = tree.All.Any(n => !n.Password && (n.Name.Contains(value, StringComparison.OrdinalIgnoreCase) || n.Value.Contains(value, StringComparison.OrdinalIgnoreCase)));
                    else if (Uia.TryParseRef(value, out int reference)) present = tree.All.Any(n => desk.Uia.RefFor(n) == reference);
                    else present = Uia.Search(tree, value).Count > 0;
                    if (!present && tree.Partial) return (null, "The accessibility snapshot was incomplete; absence cannot be verified.");
                }
                bool met = p.Name is "gone" or "window_gone" ? !present : present;
                if (!met) return (false, $"{p.Name} {Txt.Q(value, 100)} was not satisfied in the pinned observation.");
            }
            return (true, "All conditions held in one observation.");
        };
    }
}
