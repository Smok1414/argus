using System.Diagnostics;
using System.Text;
using Argus.Safety;

namespace Argus.Core;

/// <summary>Everything observable about the desktop at one instant, cheap enough to take before and after every action.</summary>
public sealed class DeskState
{
    public WinInfo? Fg;
    public List<WinInfo> Windows = [];
    public List<UiTree> Trees = [];       // foreground window first, then its transient popups (menus, dropdowns)
    public string? TreeError;
    public int[] Grid = [];
    public Rectangle GridRect;
    public long TookMs;
    /// <summary>Pixels of the foreground window, kept only around an action so a pixel-only change can be read with OCR.</summary>
    public Bitmap? Shot;

    public UiNode? Focused => Trees.SelectMany(t => t.All).FirstOrDefault(n => n.Focused && n.Role != Roles.Window && n.Role != Roles.Pane)
                              ?? Trees.SelectMany(t => t.All).LastOrDefault(n => n.Focused);
}

/// <summary>A resolved action target: an element, an OCR hit or a raw point — always with a concrete screen point.</summary>
public sealed class Target
{
    public UiNode? Node;
    public Point Point;
    public IntPtr Hwnd;
    public string Desc = "";
    public string? Note;
    /// <summary>Short human name of what is under the point (shown next to the on-screen reticle).</summary>
    public string? Label;
}

/// <summary>How much an observed change says about whether the action did its job.</summary>
public enum Effect
{
    /// <summary>Nothing changed.</summary>
    None,
    /// <summary>Only the pressed control answered: a highlight, focus, a spinner. The result may still be coming.</summary>
    Reaction,
    /// <summary>Something the agent can act on.</summary>
    Result,
}

/// <summary>
/// The desktop as the agent experiences it: observe (state), act, settle, and report what changed.
/// This is where "every action verifies itself" lives.
/// </summary>
public sealed class Desk
{
    public readonly Config Cfg;
    /// <summary>The agent's name and colour, as the person sees them (pointer, reticle, panel, tab group).</summary>
    public readonly Identity Identity;
    public readonly WinMgr Wins = new();
    // Created on first use, so a client can connect and list the tools before UI Automation is touched.
    // Built on a pool thread: the COM object must live in the MTA whichever thread asks first.
    private readonly Lazy<Uia> _uia;
    public Uia Uia => _uia.Value;
    public readonly ScreenCap Cap = new();
    public readonly InputDriver Input = new();
    public readonly IGuard Guard;

    private readonly Dictionary<int, (string text, Rectangle box, IntPtr hwnd, Rectangle win)> _ocrRefs = [];

    /// <summary>The window the agent was last told is active. Blind keyboard input is refused when reality has drifted from it.</summary>
    public IntPtr ExpectedFg;

    /// <summary>The person's window that Argus last gave the focus back to between calls (guard.return_focus), and when.</summary>
    public IntPtr FocusReturnedTo;
    public long FocusReturnedAt;

    public void NoteActive(WinInfo? fg) => ExpectedFg = fg?.Hwnd ?? IntPtr.Zero;
    public void NoteActive() => ExpectedFg = Native.GetForegroundWindow();

    // ---- windows the agent opened ------------------------------------------

    private readonly HashSet<IntPtr> _owned = [];

    /// <summary>The agent's own browser process (set by the browser tool): its windows count as the agent's.</summary>
    public Func<uint?>? AgentBrowserPid;

    public void Own(IntPtr hwnd) { if (hwnd != IntPtr.Zero) lock (_owned) _owned.Add(hwnd); }

    public HashSet<IntPtr> WindowSet() => Wins.List().Select(w => w.Hwnd).ToHashSet();

    /// <summary>Windows that appeared during an agent action are the agent's doing, so they are the agent's.</summary>
    public void OwnNewSince(HashSet<IntPtr> before)
    {
        foreach (var w in Wins.List()) if (!before.Contains(w.Hwnd)) Own(w.Hwnd);
    }

    /// <summary>Opened by the agent, a dialog of such a window, or the agent's own browser? Everything else is the person's.</summary>
    public bool IsOwned(WinInfo w)
    {
        lock (_owned)
        {
            _owned.RemoveWhere(h => !Native.IsWindow(h));
            IntPtr h = w.Hwnd;
            for (int i = 0; i < 8 && h != IntPtr.Zero; i++, h = Native.GetWindow(h, Native.GW_OWNER))
                if (_owned.Contains(h)) return true;
        }
        return AgentBrowserPid?.Invoke() is uint pid && pid == w.Pid;
    }

    /// <summary>
    /// Keyboard input goes wherever the focus is. If the active window changed behind the agent's back
    /// (the user alt-tabbed, a popup stole focus), typing would land in the wrong place — refuse instead.
    /// </summary>
    public WinInfo RequireExpectedForeground(string what)
    {
        var fg = Wins.Foreground() ?? throw new ToolError(WinMgr.SecureDesktopActive()
            ? "No accessible foreground window: the secure desktop (UAC prompt or lock screen) is active. A human must handle it."
            : $"No foreground window to {what}. Focus a window first or pass window=….");
        if (ExpectedFg != IntPtr.Zero && fg.Hwnd != ExpectedFg)
        {
            bool alive = Native.IsWindow(ExpectedFg);
            string was = alive ? Wins.Info(ExpectedFg).Describe() : "a window that has since closed";
            string oldRef = alive ? Wins.RefOf(ExpectedFg) : "…";
            NoteActive(fg);
            if (fg.Hwnd == FocusReturnedTo)
                throw new ToolError($"Nothing was sent: Argus gave the focus back to the person's window {(Environment.TickCount64 - FocusReturnedAt) / 1000} s ago, after {Math.Max(1000, Cfg.Guard.ReturnFocusIdleMs) / 1000} s without calls (guard.return_focus).\n  yours: {was}\n  now: {fg.Describe()}\nTo continue in your window, repeat with window=\"{oldRef}\". Do not type into the person's window unless they asked for it.");
            throw new ToolError($"Nothing was sent: the active window changed since you last looked (the user or a popup took focus).\n  was: {was}\n  now: {fg.Describe()}\nIf you meant the old window, repeat with window=\"{oldRef}\"; if the new one, just repeat the call.");
        }
        return fg;
    }
    private int _nextOcrRef = 1;

    public Desk(Config cfg, IGuard guard)
    {
        Cfg = cfg;
        Identity = new Identity(cfg.Overlay.AgentName, cfg.Overlay.AgentColor);
        Guard = guard;
        _uia = new Lazy<Uia>(() => Task.Run(() => new Uia(cfg.Tree.TimeoutMs)).GetAwaiter().GetResult());
        guard.HaltRequested += Input.ReleaseAll;
        InputDriver.HumanTookOver = () => guard.HumanTookOver;
    }

    // ---- state -------------------------------------------------------------

    public DeskState Capture(bool withTree = true, bool keepShot = false, IntPtr observationHwnd = default, HashSet<IntPtr>? previousWindows = null, WinInfo? previousTarget = null)
    {
        var sw = Stopwatch.StartNew();
        var st = new DeskState { Windows = Wins.List(), Fg = observationHwnd == IntPtr.Zero ? Wins.Foreground() : Native.IsWindow(observationHwnd) ? Wins.Info(observationHwnd) : null };
        if (st.Fg == null && previousTarget != null && previousWindows != null)
            st.Fg = st.Windows.FirstOrDefault(w => !previousWindows.Contains(w.Hwnd) && w.Pid == previousTarget.Pid && w.Class == "#32770" && w.Hwnd == Native.GetForegroundWindow());
        if (st.Fg == null) { st.TreeError = WinMgr.SecureDesktopActive() ? "secure desktop (UAC / lock screen) is active" : "no foreground window"; return st; }
        st.GridRect = st.Fg.Minimized ? WinMgr.Monitors()[0].bounds : Rectangle.Intersect(st.Fg.Bounds, WinMgr.VirtualScreen());
        if (st.GridRect.Width <= 0) st.GridRect = WinMgr.Monitors()[0].bounds;
        try
        {
            // Screen pixels of a covered window belong to whoever covers it. Never attribute those to the target.
            var bmp = observationHwnd != IntPtr.Zero && Native.GetForegroundWindow() != st.Fg.Hwnd
                ? ScreenCap.CaptureWindowOffscreen(st.Fg.Hwnd) : ScreenCap.Capture(st.GridRect);
            if (bmp != null)
            {
                if (bmp.Size != st.GridRect.Size) st.GridRect = st.Fg.Bounds;
                st.Grid = ScreenCap.SampleGrid(bmp, 6);
                if (keepShot) st.Shot = bmp; else bmp.Dispose();
            }
        }
        catch (ToolError) { }
        if (withTree)
        {
            if (IsDenied(st.Fg)) st.TreeError = "window is off limits by policy";
            else
            {
                try
                {
                    var tree = Uia.Snapshot(st.Fg);
                    Uia.FillTextValues(tree);
                    st.Trees.Add(tree);
                    foreach (var popup in Popups(st.Fg, st.Windows).Take(3))
                    {
                        try { st.Trees.Add(Uia.Snapshot(popup, timeoutMs: 1200)); } catch { }
                    }
                    if (previousWindows != null && observationHwnd != IntPtr.Zero)
                    {
                        foreach (var dialog in st.Windows.Where(w => !previousWindows.Contains(w.Hwnd) && w.Hwnd != st.Fg.Hwnd &&
                            (OwnedBy(w.Hwnd, observationHwnd) || (w.Pid == st.Fg.Pid && w.Class == "#32770" && w.Hwnd == Native.GetForegroundWindow()))).Take(3))
                        {
                            if (IsDenied(dialog)) continue;
                            try { st.Trees.Add(Uia.Snapshot(dialog, timeoutMs: 1200)); } catch { }
                        }
                    }
                }
                catch (ToolError e) { st.TreeError = e.Message; }
                catch (Exception e) { st.TreeError = e.Message; }
            }
        }
        st.TookMs = sw.ElapsedMilliseconds;
        return st;
    }

    private static bool OwnedBy(IntPtr hwnd, IntPtr owner)
    {
        for (int i = 0; i < 8 && hwnd != IntPtr.Zero; i++, hwnd = Native.GetWindow(hwnd, Native.GW_OWNER))
            if (hwnd == owner) return true;
        return false;
    }

    public bool IsDenied(WinInfo w)
    {
        try { Cfg.CheckApp(w.Process, w.Title); return false; } catch (ToolError) { return true; }
    }

    /// <summary>Transient top-level surfaces that belong to the foreground app but are not "windows": menus, dropdowns, flyouts.</summary>
    public List<WinInfo> Popups(WinInfo fg, List<WinInfo> known)
    {
        var knownSet = known.Select(w => w.Hwnd).ToHashSet();
        var found = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (h == fg.Hwnd || knownSet.Contains(h) || !Native.IsWindowVisible(h)) return true;
            Native.GetWindowThreadProcessId(h, out uint pid);
            var cls = Native.ClassName(h);
            if (!OwnedBy(h, fg.Hwnd) && !(pid == fg.Pid && Native.GetForegroundWindow() == h)) return true;
            if (cls is "tooltips_class32" or "IME" or "MSCTFIME UI" or "Default IME" or "GDI+ Hook Window Class" or ".NET-BroadcastEventWindow"
                or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "TopLevelWindowForOverflowXamlIsland" or "XamlExplorerHostIslandWindow") return true;
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out int cloaked, 4) == 0 && cloaked != 0) return true;
            Native.GetWindowRect(h, out var rc);
            if (rc.Right - rc.Left < 16 || rc.Bottom - rc.Top < 16) return true;
            found.Add(h);
            return true;
        }, IntPtr.Zero);
        return found.Select(Wins.Info).ToList();
    }

    // ---- settle ------------------------------------------------------------

    /// <summary>True when the foreground window is in continuous motion (video, animation): pixel stability is then meaningless.</summary>
    public bool ScreenIsNoisy(DeskState baseline)
    {
        if (baseline.GridRect.Width <= 0) return false;
        // Two tiny samples 40 ms apart: a video or animation differs, a still window does not.
        var a = ScreenCap.SampleFast(baseline.GridRect);
        Thread.Sleep(40);
        var b = ScreenCap.SampleFast(baseline.GridRect);
        return a.Length > 0 && a.Length == b.Length && ScreenCap.DiffCount(a, b) > 3;
    }

    public static (IntPtr fg, Rectangle rect) ForegroundArea()
    {
        var fg = Native.GetForegroundWindow();
        var rect = fg != IntPtr.Zero && !Native.IsIconic(fg) ? Rectangle.Intersect(WinMgr.BoundsOf(fg), WinMgr.VirtualScreen()) : WinMgr.Monitors()[0].bounds;
        if (rect.Width <= 0 || rect.Height <= 0) rect = WinMgr.Monitors()[0].bounds;
        return (fg, rect);
    }

    /// <summary>
    /// Wait until the UI is quiet: no pixel change in the foreground window and no UI event from any application for
    /// <c>quiet</c> ms. Sampling is cheap (tiny GPU-shrunk copies every 25 ms), so a fast app costs ~100 ms instead of a
    /// fixed quarter second. UI events only extend the wait during the first half second — a window that keeps
    /// firing events forever (a clock, a progress bar) must not hold every action to the maximum.
    /// </summary>
    public (long ms, bool stable) Settle(int maxMs, CancellationToken ct, int minMs = 40)
    {
        const int quiet = 70, poll = 25;
        var sw = Stopwatch.StartNew();
        Thread.Sleep(Math.Min(minMs, maxMs));
        var (fg, rect) = ForegroundArea();
        var prev = ScreenCap.SampleFast(rect);
        long lastChange = sw.ElapsedMilliseconds;
        while (sw.ElapsedMilliseconds < maxMs)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(poll);
            var (fgNow, rectNow) = ForegroundArea();
            var cur = fgNow == fg && rectNow == rect ? ScreenCap.SampleFast(rect) : [];
            // A blinking caret flips a handful of sample points; that is not "the UI is still changing".
            bool changed = fgNow != fg || rectNow != rect || cur.Length != prev.Length || ScreenCap.DiffCount(prev, cur) > 2;
            if (changed) { lastChange = sw.ElapsedMilliseconds; fg = fgNow; rect = rectNow; cur = ScreenCap.SampleFast(rect); }
            prev = cur;
            long sinceEvent = Environment.TickCount64 - Guard.LastUiEventTick;
            bool eventsQuiet = sinceEvent >= quiet || sw.ElapsedMilliseconds > 500;
            if (sw.ElapsedMilliseconds - lastChange >= quiet && eventsQuiet) return (sw.ElapsedMilliseconds, true);
        }
        return (sw.ElapsedMilliseconds, false);
    }

    /// <summary>
    /// After a fast settle found nothing: give a slow app (a dialog being built, a page loading) a fair chance to react
    /// before the agent is told "nothing changed" — otherwise it would repeat the action. True when something moved.
    /// </summary>
    /// <param name="baseline">Pixels taken before <paramref name="post"/> was captured: a change that lands while the tree is being read counts too.</param>
    public bool WaitForLateChange(DeskState post, int maxMs, CancellationToken ct, IntPtr observationHwnd = default, (IntPtr fg, Rectangle rect, int[] pixels) baseline = default)
    {
        if (observationHwnd != IntPtr.Zero && Native.GetForegroundWindow() != observationHwnd)
        {
            // A covered window's screen rectangle shows another app, so do not poll those pixels.
            Thread.Sleep(Math.Min(maxMs, 700));
            ct.ThrowIfCancellationRequested();
            return true;
        }
        var (fg, rect, pixels) = baseline.pixels != null ? baseline : Baseline();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxMs)
        {
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(40);
            var (fgNow, rectNow) = ForegroundArea();
            if (fgNow != fg || rectNow != rect || fgNow != (post.Fg?.Hwnd ?? IntPtr.Zero)) return true;
            var cur = ScreenCap.SampleFast(rect);
            if (cur.Length != pixels.Length || ScreenCap.DiffCount(pixels, cur) > 2) return true;
        }
        return false;
    }

    public static (IntPtr fg, Rectangle rect, int[] pixels) Baseline()
    {
        var (fg, rect) = ForegroundArea();
        return (fg, rect, ScreenCap.SampleFast(rect));
    }

    /// <summary>How long after the first look an action may still produce its result.</summary>
    public const int LateMs = 700;

    /// <summary>The same for scrolling, dragging and plain typing: they show at once or not at all.</summary>
    public const int LateDirectMs = 250;

    /// <summary>
    /// Look at the desktop after an action and say what changed. A press that so far only made the control itself react (a
    /// highlight, a spinner), or nothing at all, is watched for up to <paramref name="lateMs"/> more: a list that fills in half
    /// a second later belongs in this answer. Everything else is reported at once. Disposes the screenshots.
    /// </summary>
    /// <param name="awaitResult">Whether a bare reaction is worth waiting on: true for a press, false for a scroll or a stroke.</param>
    public (string delta, DeskState post) Observe(DeskState pre, Func<DeskState> capture, bool noisy, bool awaitResult, int settleMs, CancellationToken ct, IntPtr observationHwnd = default, bool severalSteps = false, int lateMs = LateMs)
    {
        DeskState? post = null;
        try
        {
            var baseline = Baseline();
            post = capture();
            string delta = Delta(pre, post, noisy, out var effect, severalSteps);
            var watch = Stopwatch.StartNew();
            bool lastLook = false;
            while (!lastLook && (effect == Effect.None || (effect == Effect.Reaction && awaitResult)))
            {
                int left = lateMs - (int)watch.ElapsedMilliseconds;
                if (left <= 0) lastLook = true;
                // In a moving window pixels say nothing: read the tree again instead of watching them.
                else if (noisy) ct.WaitHandle.WaitOne(Math.Min(left, 250));
                // Still nothing to see: one last look, for a change too small for the coarse samples.
                else if (!WaitForLateChange(post, left, ct, observationHwnd, baseline)) lastLook = true;
                else Settle(Math.Max(settleMs, 200), ct);
                ct.ThrowIfCancellationRequested();
                baseline = Baseline();
                var next = capture();
                post.Shot?.Dispose();
                post = next;
                delta = Delta(pre, post, noisy, out effect, severalSteps);
            }
            return (delta, post);
        }
        finally
        {
            pre.Shot?.Dispose(); pre.Shot = null;
            if (post != null) { post.Shot?.Dispose(); post.Shot = null; }
        }
    }

    // ---- rendering ---------------------------------------------------------

    public string RenderWindowHeader(WinInfo w) => "window " + w.Describe();

    public const string EmptyTree = "(the accessibility tree is empty — this surface is probably custom-drawn; use screenshot or see(mode=\"ocr\"))\n";

    public string RenderTrees(DeskState st, RenderOptions o, UiNode? scope = null)
    {
        var sb = new StringBuilder(4096);
        if (st.TreeError != null) { sb.Append("(no UI tree: ").Append(st.TreeError).Append(")\n"); return sb.ToString(); }
        int budget = o.MaxLines;
        bool first = true;
        foreach (var tree in st.Trees)
        {
            if (!first) sb.Append("popup ").Append(tree.Win.Ref).Append(' ').Append(tree.Win.Class == "#32768" ? "menu" : Txt.Q(tree.Win.Title, 40)).Append('\n');
            var opts = new RenderOptions { MaxLines = Math.Max(10, budget), IncludeText = o.IncludeText, SiblingCap = o.SiblingCap };
            var root = first && scope != null ? scope : tree.Root;
            string text; int hidden;
            long winArea = tree.Win.Bounds.Width * (long)tree.Win.Bounds.Height;
            var page = first && scope == null ? tree.All.Where(n => n.Role == Roles.Document && n.Bounds.Width * (long)n.Bounds.Height > winArea / 4 && SubtreeAtLeast(n, 12))
                                                  .OrderByDescending(n => n.Bounds.Width * (long)n.Bounds.Height).FirstOrDefault() : null;
            if (page != null && opts.MaxLines > 24)
            {
                // Web page in a browser: a few lines for the browser itself, the rest of the budget for the page.
                var chrome = BrowserChrome(root, page);
                int used = chrome.AsSpan().Count('\n');
                var pageOpts = new RenderOptions { MaxLines = Math.Max(30, opts.MaxLines - used), IncludeText = o.IncludeText, SiblingCap = 60 };
                var body = Uia.Render(page, pageOpts, out hidden);
                text = chrome + "page content:\n" + body;
                sb.Append(text);
            }
            else
            {
                text = Uia.Render(root, opts, out hidden);
                sb.Append(text);
            }
            if (text.Length == 0 && first) sb.Append(EmptyTree);
            if (hidden > 0) sb.Append($"… {hidden} more lines not shown — narrow with see(scope=\"eN\"), find(query), or raise max_lines\n");
            if (tree.Partial) sb.Append("… tree truncated (very large UI)\n");
            budget -= text.AsSpan().Count('\n');
            first = false;
            if (scope != null) break;
        }
        return sb.ToString();
    }

    private static bool SubtreeAtLeast(UiNode n, int count)
    {
        int seen = 0;
        bool Walk(UiNode x) { if (++seen >= count) return true; foreach (var c in x.Children) if (Walk(c)) return true; return false; }
        return Walk(n);
    }

    /// <summary>
    /// The browser around a web page, in a handful of lines: the window, the address bar, the tabs. Bookmarks,
    /// extension buttons and window chrome are counted, not listed — they are reachable with find or keys.
    /// </summary>
    private string BrowserChrome(UiNode root, UiNode page)
    {
        var outside = new List<UiNode>();
        void Walk(UiNode n) { if (ReferenceEquals(n, page)) return; outside.Add(n); foreach (var c in n.Children) Walk(c); }
        Walk(root);
        var sb = new StringBuilder();
        Uia.RefFor(root);
        sb.Append(root.Describe()).Append('\n');
        var address = outside.FirstOrDefault(n => n.Role == Roles.Edit && n.Focusable);
        if (address != null) { Uia.RefFor(address); sb.Append(' ').Append(address.Describe(60, 90)).Append('\n'); }
        var tabs = outside.Where(n => n.Role == Roles.TabItem).ToList();
        foreach (var t in tabs.Take(12)) { Uia.RefFor(t); sb.Append("  ").Append(t.Describe(70, 0)).Append('\n'); }
        if (tabs.Count > 12) sb.Append($"  … +{tabs.Count - 12} more tabs\n");
        int other = outside.Count(n => n.Interactive && n.Role != Roles.TabItem && !ReferenceEquals(n, address) && n.Parent?.Role != Roles.TabItem);
        sb.Append($" ({other} more browser controls: bookmarks, extensions, window buttons. Keys: alt+left back, alt+right forward, f5 reload, ctrl+t new tab, ctrl+w close tab; anything else: find(\"button:<name>\"))\n");
        return sb.ToString();
    }

    private string? InjectionWarning(IEnumerable<UiNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (n.Name.Length > 24) { var w = Guard.ScanForInjection(n.Name); if (w != null) return w; }
            if (n.Value.Length > 24) { var w = Guard.ScanForInjection(n.Value); if (w != null) return w; }
        }
        return null;
    }

    public string? InjectionWarning(DeskState st) => InjectionWarning(st.Trees.SelectMany(t => t.All));

    // ---- delta -------------------------------------------------------------

    /// <summary>What changed between two states, in the fewest words that let the agent verify its action.</summary>
    public string Delta(DeskState pre, DeskState post, bool noisy = false) => Delta(pre, post, noisy, out _);

    /// <summary>The same, plus how much the change says: see <see cref="Effect"/>.</summary>
    public string Delta(DeskState pre, DeskState post, bool noisy, out Effect effect, bool severalSteps = false)
    {
        effect = Effect.Result;
        var sb = new StringBuilder(1024);
        int max = Cfg.Tree.DeltaMaxLines;

        var preW = pre.Windows.ToDictionary(w => w.Hwnd);
        var postW = post.Windows.ToDictionary(w => w.Hwnd);
        foreach (var w in post.Windows.Where(w => !preW.ContainsKey(w.Hwnd))) sb.Append("Δ window opened: ").Append(w.Describe()).Append('\n');
        foreach (var w in pre.Windows.Where(w => !postW.ContainsKey(w.Hwnd))) sb.Append("Δ window closed: ").Append(w.Ref).Append(' ').Append(Txt.Q(w.Title, 60)).Append('\n');
        foreach (var w in post.Windows)
            if (preW.TryGetValue(w.Hwnd, out var old) && old.Title != w.Title) sb.Append($"Δ title {w.Ref}: {Txt.Q(old.Title, 50)} → {Txt.Q(w.Title, 50)}\n");

        bool fgChanged = pre.Fg?.Hwnd != post.Fg?.Hwnd;
        if (fgChanged)
        {
            if (post.Fg == null) sb.Append("Δ no foreground window now").Append(post.TreeError != null ? $" ({post.TreeError})" : "").Append('\n');
            else
            {
                sb.Append("Δ active window is now: ").Append(post.Fg.Describe()).Append('\n');
                var nowFocused = post.Focused;
                if (nowFocused != null && nowFocused.Role != Roles.Window) { Uia.RefFor(nowFocused); sb.Append("Δ focus → ").Append(nowFocused.Describe()).Append('\n'); }
                // Long lists (file pickers, navigation trees) are capped so the controls after them stay visible.
                sb.Append(RenderTrees(post, new RenderOptions { MaxLines = Math.Max(36, max + 12), IncludeText = true, SiblingCap = 10 }));
            }
            AppendWarning(sb, post);
            return sb.ToString();
        }

        if (post.TreeError != null || pre.TreeError != null)
        {
            if (pre.Grid.Length == 0 || post.Grid.Length == 0 || pre.Grid.Length != post.Grid.Length)
            {
                if (sb.Length == 0) effect = Effect.None;
                sb.Append("Δ unable to compare UI tree or pixels\n");
                return sb.ToString();
            }
            double frac = ScreenCap.DiffFraction(pre.Grid, post.Grid);
            if (sb.Length == 0) effect = frac > 0.0005 ? Effect.Reaction : Effect.None;
            sb.Append(frac > 0.0005 ? $"Δ pixels changed: {frac:P1} of the window (no UI tree available: {post.TreeError ?? pre.TreeError})\n" + PixelTextDelta(pre, post)
                                    : sb.Length == 0 ? $"Δ nothing changed on screen (no UI tree available: {post.TreeError ?? pre.TreeError})\n" : "");
            return sb.ToString();
        }

        var preK = new Dictionary<string, UiNode>();
        foreach (var t in pre.Trees) foreach (var kv in t.ByKey) preK.TryAdd(kv.Key, kv.Value);
        var postK = new Dictionary<string, UiNode>();
        foreach (var t in post.Trees) foreach (var kv in t.ByKey) postK.TryAdd(kv.Key, kv.Value);

        var added = new List<UiNode>();
        var changed = new List<(UiNode node, string what)>();
        bool answered = sb.Length > 0; // a window or a title changed
        foreach (var t in post.Trees)
            foreach (var n in t.All)
            {
                if (!Uia.IsSignificant(n)) continue;
                if (!preK.TryGetValue(n.Key, out var old)) { added.Add(n); continue; }
                var what = Diff(old, n);
                if (what != null) { changed.Add((n, what)); answered |= !IsReaction(old, n); }
            }
        var removed = new List<UiNode>();
        foreach (var t in pre.Trees)
            foreach (var n in t.All)
                if (Uia.IsSignificant(n) && !postK.ContainsKey(n.Key)) removed.Add(n);

        // Providers that rebuild elements (web pages, virtualised lists) give new ids to unchanged content.
        // Pair those up by role+name so the delta shows real changes only.
        if (added.Count > 0 && removed.Count > 0)
        {
            var pool = removed.GroupBy(Sig).ToDictionary(g => g.Key, g => new Queue<UiNode>(g));
            var stillAdded = new List<UiNode>();
            var matchedOld = new HashSet<UiNode>();
            foreach (var n in added)
            {
                if (pool.TryGetValue(Sig(n), out var q) && q.Count > 0)
                {
                    var old = q.Dequeue(); matchedOld.Add(old);
                    var what = Diff(old, n);
                    if (what != null) { changed.Add((n, what)); answered |= !IsReaction(old, n); }
                }
                else stillAdded.Add(n);
            }
            added = stillAdded;
            removed.RemoveAll(matchedOld.Contains);
        }

        // After several steps an earlier one explains the changed values: only something new can answer the last press.
        if (severalSteps) answered = sb.Length > 0;
        // A progress bar that just appeared announces the result, and a list that was only emptied is about to be filled again.
        answered |= added.Any(n => n.Role != Roles.ProgressBar);

        var focus = post.Focused;
        var preFocus = pre.Focused;
        if (focus != null && (preFocus == null || preFocus.Key != focus.Key) && Sig(focus) != (preFocus == null ? "" : Sig(preFocus)))
        {
            Uia.RefFor(focus);
            sb.Append("Δ focus → ").Append(focus.Describe()).Append('\n');
            answered |= focus.Role is Roles.Edit or Roles.Document; // the caret is where the agent wanted it
        }
        effect = answered ? Effect.Result : Effect.Reaction;

        int lines = 0, more = 0;
        foreach (var (n, what) in changed)
        {
            if (what == "focus") continue; // already reported above
            if (lines >= max) { more++; continue; }
            Uia.RefFor(n);
            sb.Append("~ ").Append(n.Describe()).Append("  (").Append(what).Append(")\n");
            lines++;
        }
        var addedSet = added.ToHashSet();
        foreach (var n in added)
        {
            if (n.Parent != null && AncestorIn(n, addedSet)) continue; // rendered as part of its added ancestor
            if (lines >= max) { more++; continue; }
            // A whole new dialog/pane: show its controls (not its prose), and cap long lists so the buttons at the end survive.
            bool big = n.Role is Roles.Window or Roles.Pane or Roles.Group or Roles.Custom or Roles.Menu or Roles.List && n.Children.Count > 0;
            var ro = big
                ? new RenderOptions { MaxLines = Math.Max(1, Math.Min(36, max + 16 - lines)), IncludeText = false, SiblingCap = 8 }
                : new RenderOptions { MaxLines = Math.Max(1, Math.Min(12, max - lines)), IncludeText = true, SiblingCap = 12 };
            var text = Uia.Render(n, ro, out int hidden);
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                sb.Append("+ ").Append(line).Append('\n');
                lines++;
            }
            more += hidden;
        }
        if (removed.Count > 0)
        {
            var removedSet = removed.ToHashSet();
            var tops = removed.Where(n => !AncestorIn(n, removedSet)).ToList();
            sb.Append("- gone: ").Append(string.Join(", ", tops.Take(6).Select(n => n.RoleName + (n.Name.Length > 0 ? " " + Txt.Q(n.Name, 30) : ""))));
            if (tops.Count > 6) sb.Append($" … +{tops.Count - 6}");
            if (removed.Count > tops.Count) sb.Append($" ({removed.Count} elements)");
            sb.Append('\n');
        }
        if (more > 0) sb.Append($"… +{more} more changes — call see for the full picture\n");

        if (sb.Length == 0)
        {
            double frac = ScreenCap.DiffFraction(pre.Grid, post.Grid);
            if (!noisy && frac <= 0.0008) effect = Effect.None;
            sb.Append(pre.Grid.Length == 0 || post.Grid.Length == 0 || pre.Grid.Length != post.Grid.Length
                ? "Δ no UI-tree change (pixels unavailable for comparison)\n"
                : noisy ? "Δ no UI-tree change (the window has continuous motion — video/animation — so a pixel count proves nothing; text that appeared is listed below, screenshot for the rest)\n" + PixelTextDelta(pre, post)
                : frac > 0.0008
                ? $"Δ UI tree unchanged, but {frac:P1} of the window's pixels changed (custom-drawn content)\n" + PixelTextDelta(pre, post)
                : "Δ NOTHING CHANGED (UI tree and pixels identical) — the action probably had no effect; re-check the target instead of repeating it\n");
        }
        AppendWarning(sb, post, added.Concat(changed.Select(c => c.node)));
        return sb.ToString();
    }

    /// <summary>
    /// When only pixels changed (games, canvases, terminals), "N% changed" tells a model nothing — least of all a model
    /// that cannot see images. Find where the change is and read the text there before and after.
    /// </summary>
    private string PixelTextDelta(DeskState pre, DeskState post)
    {
        const string fallback = "  (take a screenshot, or see(mode=\"ocr\"), to look at it)\n";
        try
        {
            if (pre.Shot == null || post.Shot == null || pre.GridRect != post.GridRect || pre.Grid.Length != post.Grid.Length || pre.Grid.Length == 0) return fallback;
            const int step = 6;
            int cols = (pre.GridRect.Width + step - 1) / step;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (int i = 0; i < pre.Grid.Length; i++)
            {
                if (pre.Grid[i] == post.Grid[i]) continue;
                int x = i % cols * step, y = i / cols * step;
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
            }
            if (maxX < 0) return fallback;
            var area = Rectangle.FromLTRB(minX - 170, minY - 40, maxX + 170, maxY + 40); // wide enough to read whole lines, not fragments
            area.Intersect(new Rectangle(0, 0, post.Shot.Width, post.Shot.Height));
            if (area.Width < 30 || area.Height < 14) return fallback;
            var origin = new Point(pre.GridRect.X + area.X, pre.GridRect.Y + area.Y);
            List<OcrLine> before, after;
            using (var a = pre.Shot.Clone(area, pre.Shot.PixelFormat)) before = Ocr.Recognize(a, origin);
            using (var b = post.Shot.Clone(area, post.Shot.PixelFormat)) after = Ocr.Recognize(b, origin);
            static string Key(string s) => new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            var beforeKeys = before.Select(l => Key(l.Text)).ToHashSet();
            var afterKeys = after.Select(l => Key(l.Text)).ToHashSet();
            var appeared = after.Where(l => Key(l.Text).Length > 0 && !beforeKeys.Contains(Key(l.Text))).ToList();
            var gone = before.Where(l => Key(l.Text).Length > 0 && !afterKeys.Contains(Key(l.Text))).ToList();
            var sb = new StringBuilder();
            sb.Append($"  changed area: {area.Width}x{area.Height} at screen {origin.X},{origin.Y}\n");
            if (appeared.Count == 0 && gone.Count == 0)
            {
                sb.Append(after.Count == 0 ? "  no readable text there (graphics only) — screenshot to look\n"
                                           : "  the text there reads the same as before (a visual change: highlight, animation, cursor)\n");
                return sb.ToString();
            }
            var hwnd = post.Fg?.Hwnd ?? IntPtr.Zero;
            foreach (var l in appeared.Take(10)) sb.Append($"  + t{AddOcrRef(l.Text, l.Box, hwnd)} {Txt.Q(l.Text, 110)}\n");
            if (appeared.Count > 10) sb.Append($"  + … {appeared.Count - 10} more lines — see(mode=\"ocr\")\n");
            if (gone.Count > 0) sb.Append("  - gone: ").Append(string.Join(" | ", gone.Take(5).Select(l => Txt.Q(l.Text, 40)))).Append(gone.Count > 5 ? $" … +{gone.Count - 5}" : "").Append('\n');
            var warn = Guard.ScanForInjection(string.Join("\n", appeared.Select(l => l.Text)));
            if (warn != null) sb.Append(warn).Append('\n');
            return sb.ToString();
        }
        catch (Exception e) when (e is ToolError or ArgumentException or OutOfMemoryException)
        {
            return fallback;
        }
    }

    private void AppendWarning(StringBuilder sb, DeskState post, IEnumerable<UiNode>? nodes = null)
    {
        var warn = nodes != null ? InjectionWarning(nodes) : InjectionWarning(post);
        if (warn != null) sb.Append(warn).Append('\n');
    }

    private static bool AncestorIn(UiNode n, HashSet<UiNode> set)
    {
        for (var p = n.Parent; p != null; p = p.Parent) if (set.Contains(p)) return true;
        return false;
    }

    private static string Sig(UiNode n) => $"{n.Role}|{n.Name}|{n.AutoId}";

    /// <summary>
    /// A control answering the press itself: a button that turns grey or says "Loading…", a tab or a tree item that is now
    /// selected or open. What the press was for (the list, the page behind the tab) usually comes later. A checkbox that is
    /// now checked or a field with a new value IS the result.
    /// </summary>
    private static bool IsReaction(UiNode a, UiNode b) =>
        b.Role == Roles.ProgressBar || (a.Toggle == b.Toggle && a.Value == b.Value && b.Interactive);

    private static string? Diff(UiNode a, UiNode b)
    {
        var d = new List<string>(2);
        if (a.Name != b.Name) d.Add($"was {Txt.Q(a.Name, 40)}");
        if (a.Value != b.Value) d.Add(a.Value.Length == 0 ? "value set" : $"value was {Txt.Q(Txt.Mid(a.Value, 40), 44)}");
        if (a.Toggle != b.Toggle) d.Add(b.Toggle == 1 ? "now checked" : "now unchecked");
        if (a.Expand != b.Expand) d.Add(b.Expand == 1 ? "now expanded" : "now collapsed");
        if (a.Selected != b.Selected) d.Add(b.Selected ? "now selected" : "deselected");
        if (a.Enabled != b.Enabled) d.Add(b.Enabled ? "now enabled" : "now disabled");
        if (d.Count == 0 && a.Focused != b.Focused && b.Focused) return "focus";
        return d.Count == 0 ? null : string.Join(", ", d);
    }

    // ---- target resolution -------------------------------------------------

    public int AddOcrRef(string text, Rectangle box, IntPtr hwnd)
    {
        lock (_ocrRefs)
        {
            if (_ocrRefs.Count > 2000) _ocrRefs.Clear();
            _ocrRefs[_nextOcrRef] = (text, box, hwnd, hwnd != IntPtr.Zero && Native.IsWindow(hwnd) ? WinMgr.BoundsOf(hwnd) : Rectangle.Empty);
            return _nextOcrRef++;
        }
    }

    /// <summary>The text an OCR ref (t4) stands for, or null when it is unknown.</summary>
    public string? OcrRefText(int r)
    {
        lock (_ocrRefs) return _ocrRefs.TryGetValue(r, out var hit) ? hit.text : null;
    }

    /// <summary>Re-bind a ref to a live element, re-resolving through a fresh snapshot when the UI was rebuilt.</summary>
    public UiNode Revive(int r)
    {
        var node = Uia.NodeByRef(r) ?? throw new ToolError($"Unknown ref e{r}. Refs come from see / find / action deltas; call see to get current ones.");
        var live = Uia.LiveBounds(node);
        if (live != null) { node.Bounds = live.Value; return node; }
        if (!Native.IsWindow(node.Hwnd))
            throw new ToolError($"e{r} {node.RoleName} {Txt.Q(node.Name, 40)} is gone: its window was closed. Call see.");
        var tree = Uia.Snapshot(Wins.Info(node.Hwnd));
        if (tree.ByKey.TryGetValue(node.Key, out var same)) { Uia.RefFor(same); return same; }
        var candidates = tree.All.Where(n => n.Role == node.Role && n.Name == node.Name && n.AutoId == node.AutoId).ToList();
        if (candidates.Count == 1)
        {
            // Same control, re-created by the app: keep the agent's ref valid.
            candidates[0].Key = node.Key;
            Uia.RefFor(candidates[0]);
            return candidates[0];
        }
        throw new ToolError($"e{r} {node.RoleName} {Txt.Q(node.Name, 40)} no longer exists (the UI changed). Call see to get fresh refs.");
    }

    public Point ShotToScreen(double x, double y, string? shotId)
    {
        Shot? shot = shotId != null ? Cap.GetShot(shotId) ?? throw new ToolError($"Unknown screenshot id '{shotId}' (only the last 32 are kept). Take a new screenshot.") : Cap.LastShot;
        if (shot == null)
        {
            var bounds = WinMgr.VirtualScreen();
            if (!double.IsFinite(x) || !double.IsFinite(y) || x < bounds.Left || y < bounds.Top || x >= bounds.Right || y >= bounds.Bottom)
                throw new ToolError($"Point ({x},{y}) is outside the desktop.");
            return new Point((int)Math.Floor(x), (int)Math.Floor(y));
        }
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x >= shot.Width || y >= shot.Height)
            throw new ToolError($"Point ({x},{y}) is outside {shot.Id} ({shot.Width}x{shot.Height}).");
        return MapShot(shot, x, y);
    }

    /// <summary>
    /// Image pixel → screen pixel, following the window the screenshot shows: if it moved, the point moves with it;
    /// if it was resized, the layout changed and the coordinates are worthless — say so instead of misclicking.
    /// </summary>
    public Point MapShot(Shot shot, double x, double y)
    {
        var p = shot.ToScreen(x, y);
        if (shot.Hwnd == IntPtr.Zero) return p;
        var d = WindowDrift(shot.Hwnd, shot.WinBounds, $"screenshot {shot.Id}", "Take a new screenshot");
        p.Offset(d.X, d.Y);
        return p;
    }

    private static Point WindowDrift(IntPtr hwnd, Rectangle then, string what, string remedy)
    {
        if (then.IsEmpty) return Point.Empty;
        if (!Native.IsWindow(hwnd)) throw new ToolError($"The window shown by {what} has been closed. {remedy} of what is there now.");
        if (Native.IsIconic(hwnd)) throw new ToolError($"The window shown by {what} is minimized now. Use window(action=focus) and {remedy.ToLowerInvariant()}.");
        var now = WinMgr.BoundsOf(hwnd);
        if (Math.Abs(now.Width - then.Width) > 2 || Math.Abs(now.Height - then.Height) > 2)
            throw new ToolError($"The window was resized since {what} ({then.Width}x{then.Height} → {now.Width}x{now.Height}), so those coordinates no longer point at the same things. {remedy} (element refs like e12 survive resizing; pixel positions do not).");
        return new Point(now.X - then.X, now.Y - then.Y);
    }

    /// <summary>
    /// Turn whatever the model gave us into a concrete target.
    /// target: "e12" (element ref) | "t3" (OCR text ref) | "[role:]name" query — or x,y in screenshot pixels.
    /// </summary>
    public Target Resolve(string? target, double? x, double? y, string? shotId, string? window, bool needPoint = true)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            if (x == null || y == null) throw new ToolError("No target. Give target (\"e12\", or a name like \"Save\" / \"button:Save\") or x and y (pixels of the latest screenshot).");
            var p = ShotToScreen(x.Value, y.Value, shotId);
            Guard.Overlay?.StepAsideIfCovering(p);
            var hw = WinMgr.TopLevelAt(p.X, p.Y);
            var under = Uia.ElementAt(p.X, p.Y);
            string desc = $"point ({p.X},{p.Y})";
            if (under != null && (under.Name.Length > 0 || under.Role != 0)) desc += $" on {under.RoleName}{(under.Name.Length > 0 ? " " + Txt.Q(under.Name, 40) : "")}";
            return new Target { Point = p, Hwnd = hw, Desc = desc, Label = under is { Password: false } && under.Name.Length > 0 ? under.Name : null };
        }
        target = target.Trim();
        if (Uia.TryParseRef(target, out int r))
        {
            var node = Revive(r);
            return FromNode(node, needPoint);
        }
        if (target.Length > 1 && target[0] is 't' or 'T' && int.TryParse(target.AsSpan(1), out int tr))
        {
            (string text, Rectangle box, IntPtr hwnd, Rectangle win) hit;
            lock (_ocrRefs) if (!_ocrRefs.TryGetValue(tr, out hit)) throw new ToolError($"Unknown OCR ref t{tr}. Run find or see(mode=\"ocr\") again.");
            var drift = hit.hwnd != IntPtr.Zero ? WindowDrift(hit.hwnd, hit.win, $"OCR ref t{tr}", "Run find / see(mode=\"ocr\") again") : Point.Empty;
            return new Target { Point = new Point(hit.box.X + hit.box.Width / 2 + drift.X, hit.box.Y + hit.box.Height / 2 + drift.Y), Hwnd = hit.hwnd, Desc = $"t{tr} text {Txt.Q(hit.text, 40)}", Label = hit.text };
        }

        var win = Wins.Resolve(window);
        Cfg.CheckApp(win.Process, win.Title);
        var trees = new List<UiTree>();
        string? treeError = null;
        try
        {
            trees.Add(Uia.Snapshot(win));
            foreach (var popup in Popups(win, Wins.List()).Take(3)) { try { trees.Add(Uia.Snapshot(popup, timeoutMs: 1200)); } catch { } }
        }
        catch (ToolError e) { treeError = e.Message; }

        // Popups first: an open menu or dropdown is what the agent means.
        var matches = new List<Uia.Match>();
        for (int i = trees.Count - 1; i >= 0 && matches.Count == 0; i--) matches = Uia.Search(trees[i], target);
        if (matches.Count == 0 && treeError == null)
        {
            // Not on screen: it may simply be scrolled out of view. Look at the full tree; the caller scrolls it in.
            try { matches = Uia.Search(Uia.Snapshot(win, includeOffscreen: true), target); } catch (ToolError) { }
        }
        if (matches.Count > 0)
        {
            int best = matches[0].Score;
            var top = matches.Where(m => m.Score == best).ToList();
            if (top.Count > 1)
            {
                // Identical twins on screen: only an explicit ref is safe.
                var sb = new StringBuilder($"\"{target}\" matches {top.Count} elements equally. Pick one by ref:\n");
                foreach (var m in top.Take(8))
                {
                    Uia.RefFor(m.Node);
                    sb.Append("  ").Append(m.Node.Describe(50, 30)).Append(Context(m.Node)).Append('\n');
                }
                if (top.Count > 8) sb.Append($"  … +{top.Count - 8} more\n");
                throw new ToolError(sb.ToString().TrimEnd());
            }
            Uia.RefFor(top[0].Node);
            var t = FromNode(top[0].Node, needPoint);
            if (best < 100) t.Note = $"(matched \"{target}\" → {top[0].Node.Describe(50, 30)})";
            return t;
        }

        // No accessible element: read the pixels. A covered window is captured off screen, or OCR would read whatever covers it.
        if (needPoint && !win.Minimized)
        {
            Bitmap bmp;
            Point origin;
            if (Native.GetForegroundWindow() == win.Hwnd)
            {
                var rect = Rectangle.Intersect(win.Bounds, WinMgr.VirtualScreen());
                bmp = ScreenCap.Capture(rect);
                origin = rect.Location;
            }
            else
            {
                bmp = ScreenCap.CaptureWindowOffscreen(win.Hwnd) ?? throw new ToolError($"{win.Ref} {Txt.Q(win.Title, 40)} is covered and its pixels cannot be read. Bring it to the front, or use element(action=invoke).");
                origin = win.Bounds.Location;
            }
            List<(string text, Rectangle box)> hits;
            using (bmp)
            {
                string q = target.Contains(':') && Roles.FromName(target[..target.IndexOf(':')]) > 0 ? target[(target.IndexOf(':') + 1)..] : target;
                hits = Ocr.Find(Ocr.Recognize(bmp, origin), q);
            }
            if (hits.Count == 1)
            {
                var box = hits[0].box;
                return new Target { Point = new Point(box.X + box.Width / 2, box.Y + box.Height / 2), Hwnd = win.Hwnd, Desc = $"text {Txt.Q(hits[0].text, 40)} (located by OCR)", Label = hits[0].text };
            }
            if (hits.Count > 1)
            {
                var sb = new StringBuilder($"\"{target}\" is not an accessible element; OCR sees it {hits.Count} times. Pick one by ref:\n");
                foreach (var h in hits.Take(8)) sb.Append($"  t{AddOcrRef(h.text, h.box, win.Hwnd)} {Txt.Q(h.text, 40)} at {h.box.X + h.box.Width / 2},{h.box.Y + h.box.Height / 2}\n");
                throw new ToolError(sb.ToString().TrimEnd());
            }
        }
        var hint = new StringBuilder($"Nothing matches \"{target}\" in {win.Ref} {Txt.Q(win.Title, 40)}");
        if (treeError != null) hint.Append($" (UI tree unavailable: {treeError})");
        hint.Append(". ");
        var words = target.Split([' ', ':'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToArray();
        var near = trees.SelectMany(t => t.All).Where(n => n.Interactive && n.Name.Length > 0 && words.Any(w => n.Name.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(6).ToList();
        if (near.Count > 0)
        {
            hint.Append("Closest:\n");
            foreach (var n in near) { Uia.RefFor(n); hint.Append("  ").Append(n.Describe(50, 30)).Append('\n'); }
        }
        else hint.Append("Call see to list what is actually there (it may be in another window, or need scrolling).");
        throw new ToolError(hint.ToString().TrimEnd());
    }

    private static string Context(UiNode n)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
            if (p.Name.Length > 0 && p.Role != Roles.Window) return $"  in {p.RoleName} {Txt.Q(p.Name, 30)} @{n.Center.X},{n.Center.Y}";
        return $"  @{n.Center.X},{n.Center.Y}";
    }

    private Target FromNode(UiNode node, bool needPoint)
    {
        var t = new Target { Node = node, Hwnd = node.Hwnd, Desc = node.Describe(50, 30), Label = node.Password ? null : node.Name.Length > 0 ? node.Name : node.RoleName };
        if (!needPoint) return t;
        var b = node.Bounds;
        if (b.Width <= 0 || b.Height <= 0 || node.Offscreen)
        {
            if (Uia.TryScrollIntoView(node))
            {
                Thread.Sleep(120);
                b = Uia.LiveBounds(node) ?? b;
                node.Bounds = b;
                t.Note = "(scrolled into view)";
            }
        }
        if (b.Width <= 0 || b.Height <= 0)
            throw new ToolError($"{node.Describe(50, 30)} has no on-screen area (hidden, collapsed or scrolled away). Expand/scroll its container first, or use element(action=invoke) which needs no coordinates.");
        // Aim at the part of the element that is actually inside its window and on a monitor.
        var visible = b;
        if (Native.IsWindow(node.Hwnd) && !Native.IsIconic(node.Hwnd))
        {
            var wb = WinMgr.BoundsOf(node.Hwnd);
            var inter = Rectangle.Intersect(b, wb);
            if (inter.Width > 0 && inter.Height > 0) visible = inter;
            else throw new ToolError($"{node.Describe(50, 30)} is outside its window (scrolled away or stale bounds). Scroll it into view, or use element(action=invoke) which needs no coordinates.");
        }
        var onScreen = Rectangle.Intersect(visible, WinMgr.VirtualScreen());
        if (onScreen.Width <= 0 || onScreen.Height <= 0)
            throw new ToolError($"{node.Describe(50, 30)} is off screen. Move the window onto a monitor, or use element(action=invoke) which needs no coordinates.");
        t.Point = new Point(onScreen.X + onScreen.Width / 2, onScreen.Y + onScreen.Height / 2);
        return t;
    }

    /// <summary>
    /// Refuse input to a window that runs as administrator, which Windows would drop silently — unless the person allowed
    /// the administrator helper. Accessibility actions never go through the helper.
    /// </summary>
    public void RequireInputAllowed(WinInfo w, bool accessibility = false)
    {
        if (!w.Admin) return;
        string who = $"{w.Ref} {Txt.Q(w.Title, 40)} ({w.Process}) runs as administrator.";
        if (AdminBroker.Active)
        {
            if (accessibility) throw new ToolError($"{who} Accessibility actions do not reach such windows. Use click, type and key instead.");
            return;
        }
        throw new ToolError(Cfg.Guard.AdminWindows.Equals("off", StringComparison.OrdinalIgnoreCase)
            ? $"{who} Windows silently drops clicks and keys sent to it by a normal-privilege program, so nothing was sent. Ask the user to do this step (guard.admin_windows is off)."
            : $"{who} Windows silently drops clicks and keys sent to it by a normal-privilege program, so nothing was sent. If the task needs this window, call window(action=allow_admin): Windows asks the user for permission, once per session. Then repeat the step.");
    }

    /// <summary>Make sure a click at the target's point will land on the target's window; raise it if covered.</summary>
    public void EnsureReachable(Target t)
    {
        if (t.Hwnd == IntPtr.Zero) return;
        var info = Wins.Info(t.Hwnd);
        Cfg.CheckApp(info.Process, info.Title);
        RequireInputAllowed(info);
        Guard.Overlay?.StepAsideIfCovering(t.Point);
        var at = WinMgr.TopLevelAt(t.Point.X, t.Point.Y);
        if (at == t.Hwnd) return;
        // Popups (menus, dropdowns) must not be "focused": that would dismiss them.
        bool popup = info.Class == "#32768" || (Native.GetWindowLongPtr(t.Hwnd, Native.GWL_EXSTYLE).ToInt64() & (Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE)) != 0;
        if (!popup)
        {
            Wins.Focus(t.Hwnd, Input);
            Thread.Sleep(80);
            if (t.Node != null)
            {
                var b = Uia.LiveBounds(t.Node);
                if (b is { Width: > 0, Height: > 0 }) { t.Node.Bounds = b.Value; t.Point = new Point(b.Value.X + b.Value.Width / 2, b.Value.Y + b.Value.Height / 2); }
            }
            at = WinMgr.TopLevelAt(t.Point.X, t.Point.Y);
        }
        if (at == t.Hwnd) return;
        if (at == IntPtr.Zero) throw new ToolError($"Cannot reach {t.Desc}: nothing is at ({t.Point.X},{t.Point.Y}) after raising the window. Use element(action=invoke) which works without the mouse.");
        Native.GetWindowThreadProcessId(at, out uint coverPid);
        if (coverPid == info.Pid) return; // the app's own overlay (dropdown, flyout, child popup): clicking through it is intended
        var cover = Wins.Info(at);
        throw new ToolError($"Cannot reach {t.Desc}: the point ({t.Point.X},{t.Point.Y}) is covered by another window: {cover.Describe()}. Close or move it, or use element(action=invoke) which works without the mouse.");
    }
}
