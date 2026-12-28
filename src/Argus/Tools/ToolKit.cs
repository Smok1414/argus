using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

/// <summary>Tiny JSON-Schema builder so tool definitions stay readable.</summary>
internal static class S
{
    public static JsonObject Obj(string[]? required, params (string name, JsonObject schema)[] props)
    {
        var p = new JsonObject();
        foreach (var (name, schema) in props) p[name] = schema;
        var o = new JsonObject { ["type"] = "object", ["properties"] = p, ["additionalProperties"] = false };
        if (required is { Length: > 0 }) o["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
        return o;
    }
    public static JsonObject Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
    public static JsonObject Enum(string desc, params string[] values) => new() { ["type"] = "string", ["description"] = desc, ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };
    public static JsonObject Num(string desc) => new() { ["type"] = "number", ["description"] = desc };
    public static JsonObject Int(string desc) => new() { ["type"] = "integer", ["description"] = desc };
    public static JsonObject Bool(string desc) => new() { ["type"] = "boolean", ["description"] = desc };

    // Shared parameter docs: identical wording everywhere, so the model learns it once.
    public static (string, JsonObject) Target(string what = "Element") =>
        ("target", Str(what + ": ref (e12, OCR t3) or name query (Save, button:Save, #automationId)."));
    public static (string, JsonObject) X => ("x", Num("Instead of target: X in pixels of the latest screenshot."));
    public static (string, JsonObject) Y => ("y", Num("Y in pixels of the latest screenshot."));
    public static (string, JsonObject) Shot => ("shot", Str("Screenshot id (for example s2) used as the coordinate basis; default: the latest full screenshot."));
    public static (string, JsonObject) Window => ("window", Str("Window ref (w3) or title/process fragment. Default: active window."));
    public static (string, JsonObject) Expect => ("expect", new JsonObject
    {
        ["type"] = "object",
        ["description"] = "Optional: what should be true after the action (checked right away, default 5 s). If it is not, the call fails and says what is there " +
            "instead — so a validation error is not taken for success. The action is never repeated for you. E.g. {\"text\":\"Saved\"}, {\"window\":\"Save As\"}.",
        ["properties"] = new JsonObject
        {
            ["text"] = Str("Text that should appear (in the window; for browser: on the page)."),
            ["element"] = Str("Element that should appear (query or ref; for browser: a target)."),
            ["gone"] = Str("Element that should disappear."),
            ["window"] = Str("Desktop: a window that should open (title or process fragment)."),
            ["window_gone"] = Str("Desktop: a window that should close."),
            ["url"] = Str("Browser: the address should then contain this."),
            ["timeout_ms"] = Int("How long to wait for it (default 5000)."),
        },
    });
    public static (string, JsonObject) Observe => ("observe", Enum("Returned after acting: delta (default), tree, screenshot, none.", "delta", "tree", "screenshot", "none"));
}

/// <summary>Shared machinery for tools: the act → settle → verify pipeline and output helpers.</summary>
internal static class Kit
{
    private static readonly bool Timing = Environment.GetEnvironmentVariable("ARGUS_TIMING") == "1";
    [ThreadStatic] private static Action<IntPtr>? _prepareObservation;

    public static void ObserveTarget(ToolCtx c, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        c.ObservationHwnd = hwnd;
        _prepareObservation?.Invoke(hwnd);
    }

    /// <summary>
    /// Run one desktop-changing action and report its observable effect.
    /// <paramref name="perform"/> does the work and returns a one-line description of what was done.
    /// </summary>
    public static ToolResult Act(ToolCtx c, Func<string> perform)
    {
        var desk = c.Desk;
        desk.Cfg.RequireWritable(c.Tool);
        var waited = desk.Guard.BeforeAction(c.Ct);
        var winsBefore = desk.WindowSet(); // windows that appear during this action will count as the agent's
        string observe = c.Str("observe", "delta");
        bool wantDelta = !c.InBatch && observe != "none";

        var clock = System.Diagnostics.Stopwatch.StartNew();
        DeskState? pre = null;
        bool noisy = false;
        if (wantDelta)
        {
            // A video or animation in the foreground makes "wait until pixels stop changing" pointless. Detect it for
            // free: one tiny sample before the observation and one after (the observation itself takes ~40 ms).
            var (_, area) = Desk.ForegroundArea();
            var a = ScreenCap.SampleFast(area);
            pre = desk.Capture(keepShot: true);
            var b = ScreenCap.SampleFast(area);
            noisy = a.Length > 0 && a.Length == b.Length && ScreenCap.DiffCount(a, b) > 3;
        }
        long tPre = clock.ElapsedMilliseconds;
        string head;
        var previousPrepare = _prepareObservation;
        _prepareObservation = hwnd =>
        {
            if (!wantDelta || pre?.Fg?.Hwnd == hwnd) return;
            pre?.Shot?.Dispose();
            pre = desk.Capture(keepShot: true, observationHwnd: hwnd);
            noisy = Native.GetForegroundWindow() == hwnd && desk.ScreenIsNoisy(pre);
        };
        try { head = perform(); }
        catch { pre?.Shot?.Dispose(); throw; }
        finally { _prepareObservation = previousPrepare; }
        long tAct = clock.ElapsedMilliseconds;
        var res = new ToolResult();
        res.Text.Append("OK ").Append(head);
        if (waited != null) res.Text.Append(' ').Append(waited);
        res.Text.Append('\n');

        int settleMax = c.Int("settle_ms", desk.Cfg.Settle.MaxMs);
        if (c.InBatch) { desk.Settle(Math.Min(settleMax, 500), c.Ct, 30); desk.NoteActive(); desk.OwnNewSince(winsBefore); return res; }
        // observe=none means "I do not need to know": do not spend up to the full settle budget watching an animated window.
        (long ms, bool stable) settled;
        try { settled = desk.Settle(!wantDelta ? Math.Min(settleMax, 220) : noisy ? Math.Min(settleMax, 350) : settleMax, c.Ct); }
        catch { pre?.Shot?.Dispose(); throw; }
        var (ms, stable) = settled;
        if (!wantDelta) { desk.NoteActive(); desk.OwnNewSince(winsBefore); return res; }

        long tSettle = clock.ElapsedMilliseconds;
        var target = pre!;
        c.Before = target;
        var (delta, post) = desk.Observe(target,
            () => desk.Capture(keepShot: true, observationHwnd: c.ObservationHwnd, previousWindows: winsBefore, previousTarget: target.Fg),
            noisy, AwaitsResult(c), settleMax, c.Ct, c.ObservationHwnd, lateMs: LateMs(c));
        long tPost = clock.ElapsedMilliseconds;
        // The delta compares coarse samples: a thin stroke on a canvas can vanish in them. The action's own close look wins.
        if (c.PixelEffect != null && (delta.Contains("NOTHING CHANGED", StringComparison.Ordinal) || delta.Contains("pixels unavailable for comparison", StringComparison.Ordinal)))
            delta = $"Δ {c.PixelEffect} (the UI tree is unchanged: custom-drawn content)\n";
        desk.NoteActive();
        desk.OwnNewSince(winsBefore);
        res.Text.Append(delta);
        if (Timing) res.Text.Append($"[timing: observe-before {tPre} ms, act {tAct - tPre} ms, settle {tSettle - tAct} ms, observe-after {tPost - tSettle} ms]\n");
        if (!stable && !noisy) res.Text.Append($"(screen was still changing after {ms} ms — loading or animation; use wait before trusting this state)\n");
        AppendObservation(c, res, post, observe);
        return res;
    }

    /// <summary>A press has a result to wait for. Scrolling, dragging and plain typing are their own result.</summary>
    public static bool AwaitsResult(ToolCtx c) => c.Tool switch
    {
        "click" or "element" => true,
        "type" => c.Bool("submit"),
        "key" => c.Str("keys") is { } keys && (keys.Contains("enter", StringComparison.OrdinalIgnoreCase) || keys.Contains("return", StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    /// <summary>
    /// How long to watch for a change when nothing has shown yet. Anything that may open or load something (a press, a
    /// shortcut, a hover) keeps the full time: "nothing changed" too early makes the agent do it twice.
    /// </summary>
    public static int LateMs(ToolCtx c) =>
        c.Tool is "scroll" or "drag" || (c.Tool == "type" && !c.Bool("submit")) ? Desk.LateDirectMs : Desk.LateMs;

    public static void AppendObservation(ToolCtx c, ToolResult res, DeskState post, string observe)
    {
        if (observe == "tree" && post.Fg != null)
        {
            res.Text.Append(c.Desk.RenderWindowHeader(post.Fg)).Append('\n');
            res.Text.Append(c.Desk.RenderTrees(post, new RenderOptions { MaxLines = c.Desk.Cfg.Tree.MaxLines }));
        }
        else if (observe == "screenshot" && post.Fg != null)
        {
            Observe.AttachShot(c, res, post.Fg, marks: false);
        }
    }

    /// <summary>
    /// The person's windows are not the agent's to close or rearrange: ask them first (or refuse, per policy).
    /// Windows the agent opened itself — and their dialogs — are exempt.
    /// </summary>
    public static void GuardForeign(ToolCtx c, WinInfo w, string what)
    {
        var desk = c.Desk;
        if (desk.IsOwned(w)) return;
        switch (desk.Cfg.Guard.ForeignWindows.Trim().ToLowerInvariant())
        {
            case "allow": return;
            case "deny":
                throw ToolError.Refused($"Refused by policy: {what} {w.Ref} {Txt.Q(w.Title, 40)} — the agent did not open that window, it is the person's. Ask them to do it.");
            default:
                c.Confirm($"{what} the window \"{Txt.Clip(w.Title, 60)}\" ({w.Process}). The agent did not open it — it is yours.");
                return;
        }
    }

    public static WinInfo CheckedWindow(ToolCtx c, string? selector = null)
    {
        var w = c.Desk.Wins.Resolve(selector ?? c.Str("window"));
        c.Desk.Cfg.CheckApp(w.Process, w.Title);
        return w;
    }

    /// <summary>Per-app human confirmation, when the policy asks for it.</summary>
    public static void ConfirmApp(ToolCtx c, IntPtr hwnd, string what)
    {
        if (hwnd == IntPtr.Zero || c.Desk.Cfg.Apps.Confirm.Count == 0) return;
        var info = c.Desk.Wins.Info(hwnd);
        if (c.Desk.Cfg.AppNeedsConfirm(info.Process)) c.Confirm($"{what} in {info.Process} — window {Txt.Q(info.Title, 60)}");
    }

    public static string OtherWindows(Desk desk, List<WinInfo> all, IntPtr except, int max = 8)
    {
        var others = all.Where(w => w.Hwnd != except).ToList();
        if (others.Count == 0) return "";
        var s = "other windows: " + string.Join(" | ", others.Take(max).Select(w => $"{w.Ref} {Txt.Q(w.Title, 32)} {Path.GetFileNameWithoutExtension(w.Process)}{(w.Minimized ? " (min)" : "")}"));
        if (others.Count > max) s += $" | +{others.Count - max} more";
        return s + "\n";
    }
}
