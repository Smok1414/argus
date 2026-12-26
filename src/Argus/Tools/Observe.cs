using System.Diagnostics;
using System.Text;
using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

/// <summary>Read-only senses: see (structured text), screenshot (pixels), find, wait.</summary>
internal static class Observe
{
    public static void Register(McpServer s)
    {
        s.Register(new ToolDef("see", "See window (text)",
            "PRIMARY SENSE. Returns a window's UI as a compact text tree: one line per element — ref, role, name, value, state. " +
            "Exact, and for large windows several times cheaper than a screenshot; refs (e12) are stable and work in every other tool. " +
            "Use mode=text to read content (documents, web pages, terminals), mode=ocr when the tree is empty (games, canvas, images, remote desktops). " +
            "You rarely need to call this after an action: actions already return what changed.",
            S.Obj(null,
                S.Window,
                ("mode", S.Enum("tree (default) = controls + labels; text = plain readable content; ocr = recognised on-screen text with clickable t-refs.", "tree", "text", "ocr")),
                ("scope", S.Str("Element ref to expand instead of the whole window (e.g. a list that was truncated).")),
                ("detail", S.Enum("all (default) = controls and static text; interactive = controls only (smaller).", "all", "interactive")),
                ("max_lines", S.Int("Line budget (default 160).")),
                ("offscreen", S.Bool("Include elements scrolled out of view (default false)."))),
            ReadOnly: true, Destructive: false, See));

        s.Register(new ToolDef("screenshot", "Screenshot (pixels)",
            "Capture pixels when text is not enough: visual layout, images, charts, custom-drawn UI, or to double-check. " +
            "Default: the active window, downscaled to ~1.2k tokens. marks=true overlays numbered boxes on every interactive element (number N = ref eN). " +
            "region zooms into part of the previous screenshot at full resolution. Covered windows are captured without raising them. " +
            "Coordinates default to the latest full screenshot; pass shot to use a region screenshot's pixels.",
            S.Obj(null,
                ("window", S.Str("Window ref/title, or \"screen\" (monitor of the active window), \"screen:2\" (monitor by number), \"all\" (all monitors). Default: active window.")),
                ("region", new System.Text.Json.Nodes.JsonObject { ["type"] = "array", ["items"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "number" }, ["minItems"] = 4, ["maxItems"] = 4, ["description"] = "Zoom: [x, y, width, height] in pixels of the previous screenshot; returned at native resolution." }),
                ("scope", S.Str("Element ref: capture just that element (with a small margin).")),
                ("marks", S.Bool("Overlay numbered boxes on interactive elements and list them (set-of-marks).")),
                ("max_dim", S.Int("Longest image edge in pixels (default 1280). Lower = cheaper.")),
                ("format", S.Enum("jpeg (default, small) or png (lossless, for pixel-exact work).", "jpeg", "png"))),
            ReadOnly: true, Destructive: false, Screenshot));

        s.Register(new ToolDef("find", "Find elements",
            "Locate elements by name/role without dumping a whole tree. Returns refs. Falls back to OCR when nothing accessible matches. " +
            "Query: \"Save\", \"button:Save\", \"edit:\" (all edits), \"#automationId\".",
            S.Obj(["query"],
                ("query", S.Str("[role:]text — text matches name, value or automation id, case-insensitive.")),
                ("window", S.Str("Window ref/title; \"all\" searches every window. Default: active window.")),
                ("ocr", S.Bool("Search on-screen pixels with OCR instead of the accessibility tree.")),
                ("max", S.Int("Maximum results (default 20)."))),
            ReadOnly: true, Destructive: false, Find));

        s.Register(new ToolDef("wait", "Wait for a condition",
            "Block until something is true instead of sleeping and re-checking: an element appears/disappears, a window opens/closes, text shows up, or the screen stops changing. " +
            "Returns as soon as the condition holds (with the new state), or an error with the current state on timeout.",
            S.Obj(["until"],
                ("until", S.Enum("appears / gone: element matching target; window / window_gone: window matching target (title or process fragment); text: target text visible anywhere in the window (tree, then OCR) — for browser page text use browser(action=\"wait\", until=\"text\") instead; change: anything in the window changes (a new message, a dialog, a value, the picture) — returns what changed; stable: screen stopped changing; ms: plain delay (avoid: guessing).", "appears", "gone", "window", "window_gone", "text", "change", "stable", "ms")),
                ("target", S.Str("What to wait for: element query/ref, window title fragment, or text. For until=ms: the number of milliseconds.")),
                S.Window,
                ("timeout_ms", S.Int("Give up after this long (default 10000, max 120000)."))),
            ReadOnly: true, Destructive: false, Wait));
    }

    // ---- see ---------------------------------------------------------------

    internal static DeskState StateFor(Desk desk, WinInfo win, bool offscreen)
    {
        if (win.Foreground && !offscreen)
        {
            var st = desk.Capture();
            if (st.Fg?.Hwnd == win.Hwnd) return st;
        }
        var s = new DeskState { Fg = win, Windows = desk.Wins.List() };
        try
        {
            var tree = desk.Uia.Snapshot(win, offscreen);
            desk.Uia.FillTextValues(tree);
            s.Trees.Add(tree);
            if (win.Foreground) foreach (var p in desk.Popups(win, s.Windows).Take(3)) { try { s.Trees.Add(desk.Uia.Snapshot(p, timeoutMs: 1200)); } catch { } }
        }
        catch (ToolError e) { s.TreeError = e.Message; }
        return s;
    }

    private static UiNode ScopeNode(Desk desk, DeskState st, string scopeRef)
    {
        if (!Uia.TryParseRef(scopeRef, out int r)) throw new ToolError($"scope must be an element ref like \"e12\", got \"{scopeRef}\".");
        var old = desk.Uia.NodeByRef(r) ?? throw new ToolError($"Unknown ref e{r}. Call see without scope first.");
        foreach (var t in st.Trees) if (t.ByKey.TryGetValue(old.Key, out var fresh)) return fresh;
        throw new ToolError($"e{r} {old.RoleName} {Txt.Q(old.Name, 40)} is not in this window any more. Call see without scope.");
    }

    private static ToolResult See(ToolCtx c)
    {
        var desk = c.Desk;
        string mode = c.Str("mode", "tree");
        string? scopeRef = c.Str("scope");
        WinInfo win;
        if (scopeRef != null && !c.Has("window") && Uia.TryParseRef(scopeRef, out int sr) && desk.Uia.NodeByRef(sr) is { } sn && Native.IsWindow(sn.Hwnd))
        {
            win = desk.Wins.Info(sn.Hwnd);
            desk.Cfg.CheckApp(win.Process, win.Title);
        }
        else win = Kit.CheckedWindow(c);
        var res = new ToolResult();
        res.Text.Append(desk.RenderWindowHeader(win)).Append('\n');

        if (mode == "ocr")
        {
            var surface = TextSurface(desk, win);
            if (surface != null) res.Text.Append($"hint: this window exposes its text exactly — see(mode=\"text\", window=\"{win.Ref}\") is more accurate than OCR here (no misread characters)\n");
            var (bmp, origin, note) = GrabWindow(desk, win);
            using (bmp)
            {
                var lines = Ocr.Recognize(bmp, origin);
                if (note != null) res.Text.Append(note).Append('\n');
                if (lines.Count == 0) res.Text.Append("(OCR found no text)\n");
                AppendOcr(desk, res, win, lines, c.Int("max_lines", 150));
            }
            return res;
        }

        if (win.Minimized && mode == "tree") res.Text.Append("(window is minimized: its tree may be incomplete — window(action=focus) restores it)\n");
        if (win.Admin) res.Text.Append("(this window runs as administrator: Windows hides most of its UI from a normal-privilege program and blocks input to it. Screenshots and OCR still work; acting on it needs the user.)\n");
        var st = StateFor(desk, win, c.Bool("offscreen"));
        UiNode? scope = scopeRef != null && st.TreeError == null ? ScopeNode(desk, st, scopeRef) : null;

        if (mode == "text")
        {
            if (st.TreeError != null) throw new ToolError($"Cannot read text: {st.TreeError}. Try see(mode=\"ocr\").");
            var tree = st.Trees[0];
            var node = scope ?? tree.All.Where(n => n.Role == Roles.Document && n.CanText).OrderByDescending(n => n.Bounds.Width * (long)n.Bounds.Height).FirstOrDefault()
                             ?? tree.All.FirstOrDefault(n => n.Focused && n.CanText) ?? tree.Root;
            int max = Math.Clamp(c.Int("max_chars", 8000), 200, 60000);
            var text = Txt.Visible(desk.Uia.ReadText(node, max + 1));
            desk.Uia.RefFor(node);
            res.Text.Append($"text of e{node.Ref} {node.RoleName} {Txt.Q(node.Name, 40)}:\n");
            res.Text.Append(text.Length > max ? text[..max] + $"\n… (truncated at {max} chars; pass a larger max_chars or a scope)" : text).Append('\n');
            if (string.IsNullOrWhiteSpace(text)) res.Text.Append("(no accessible text — try see(mode=\"ocr\"))\n");
            var warn = desk.Guard.ScanForInjection(text);
            if (warn != null) res.Text.Append(warn).Append('\n');
            return res;
        }

        var opts = new RenderOptions { MaxLines = Math.Clamp(c.Int("max_lines", desk.Cfg.Tree.MaxLines), 5, 2000), IncludeText = c.Str("detail", "all") != "interactive" };
        if (scope != null) opts.SiblingCap = 400;
        bool blank = scope == null && !win.Minimized && (st.Trees.Count == 0 || DrawsItself(st.Trees[0], win));
        var trees = desk.RenderTrees(st, opts, scope);
        res.Text.Append(blank ? trees.Replace(Desk.EmptyTree, "") : trees);
        if (scope == null && st.Trees.Count > 0 && FindTextSurface(st.Trees[0], win) is { } ts && ts.Value.Length == 0)
        {
            desk.Uia.RefFor(ts);
            res.Text.Append($"hint: e{ts.Ref} is a text surface (terminal / document) — see(mode=\"text\") returns its content exactly\n");
        }
        if (blank) ReadPixels(desk, res, win, opts.MaxLines);
        res.Text.Append(Kit.OtherWindows(desk, st.Windows, win.Hwnd));
        if (win.Foreground) desk.NoteActive(win);
        var w2 = desk.InjectionWarning(st);
        if (w2 != null) res.Text.Append(w2).Append('\n');
        return res;
    }

    private static void AppendOcr(Desk desk, ToolResult res, WinInfo win, List<OcrLine> lines, int max)
    {
        var all = new StringBuilder();
        foreach (var l in lines.Take(max))
        {
            res.Text.Append('t').Append(desk.AddOcrRef(l.Text, l.Box, win.Hwnd)).Append(' ').Append(Txt.Q(l.Text, 160)).Append('\n');
            all.Append(l.Text).Append('\n');
        }
        if (lines.Count > max) res.Text.Append($"… {lines.Count - max} more lines — see(mode=\"ocr\")\n");
        var warn = desk.Guard.ScanForInjection(all.ToString());
        if (warn != null) res.Text.Append(warn).Append('\n');
    }

    /// <summary>
    /// True when the tree names nothing below the title bar: a game, a canvas, a remote desktop. The frame alone
    /// (title, minimize, close) must not pass for the content of the window.
    /// </summary>
    private static bool DrawsItself(UiTree tree, WinInfo win)
    {
        int strip = TitleStrip(win);
        bool Content(UiNode n)
        {
            if (n.Role is Roles.TitleBar or Roles.MenuBar or Roles.ScrollBar) return false;
            if (n != tree.Root && n.Bounds.Bottom > strip && n.Bounds.Width > 0
                && (n.Interactive || n.CanText || (n.Role is Roles.Text or Roles.Image && !string.IsNullOrWhiteSpace(n.Name)))) return true;
            return n.Children.Any(Content);
        }
        return !tree.Partial && !Content(tree.Root);
    }

    private static int TitleStrip(WinInfo win) => win.Bounds.Top + Math.Min(48, win.Bounds.Height / 4);

    /// <summary>What the pixels say, for a window whose tree says nothing. Never fails the call it is added to.</summary>
    private static void ReadPixels(Desk desk, ToolResult res, WinInfo win, int max)
    {
        const string look = "take a screenshot to look at it";
        try
        {
            var (bmp, origin, note) = GrabWindow(desk, win);
            using (bmp)
            {
                // Partly covered: these pixels may belong to another window.
                if (note != null) { res.Text.Append($"(nothing in this window is accessible and it is partly covered; window(action=focus), then see again or {look})\n"); return; }
                // The title is already in the header, and the caption buttons read as stray letters.
                var lines = Ocr.Recognize(bmp, origin).Where(l => l.Box.Bottom > TitleStrip(win)).ToList();
                if (lines.Count == 0) { res.Text.Append($"(nothing in this window is accessible and OCR found no text; {look})\n"); return; }
                res.Text.Append($"(nothing in this window is accessible: it draws itself. Read from its pixels with OCR, so characters may be wrong and icons are missing; click by t-ref, or {look})\n");
                AppendOcr(desk, res, win, lines, max);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            res.Text.Append($"(nothing in this window is accessible and its pixels could not be read: {e.Message} — {look})\n");
        }
    }

    /// <summary>A large element that exposes its text through TextPattern: a terminal, a document, a code editor.</summary>
    private static UiNode? FindTextSurface(UiTree tree, WinInfo win)
    {
        long winArea = Math.Max(1, win.Bounds.Width * (long)win.Bounds.Height);
        return tree.All.Where(n => n.CanText && !n.Password && n.Role is Roles.Text or Roles.Document or Roles.Edit or Roles.Custom or Roles.Pane
                                   && n.Bounds.Width * (long)n.Bounds.Height * 100 / winArea >= 35)
                       .OrderByDescending(n => n.Bounds.Width * (long)n.Bounds.Height).FirstOrDefault();
    }

    private static UiNode? TextSurface(Desk desk, WinInfo win)
    {
        try { return FindTextSurface(desk.Uia.Snapshot(win, timeoutMs: 1200), win); } catch (ToolError) { return null; }
    }

    /// <summary>Pixels of a window without disturbing it: the screen when it is on top, PrintWindow when it is covered.</summary>
    internal static (Bitmap bmp, Point origin, string? note) GrabWindow(Desk desk, WinInfo win)
    {
        if (win.Minimized) throw new ToolError($"Window {win.Ref} is minimized, there are no pixels to capture. Use window(action=focus) first.");
        var rect = Rectangle.Intersect(win.Bounds, WinMgr.VirtualScreen());
        if (rect.Width <= 0 || rect.Height <= 0) throw new ToolError($"Window {win.Ref} is entirely off-screen.");
        bool onTop = win.Foreground || IsUncovered(desk, win, rect);
        if (!onTop)
        {
            var off = ScreenCap.CaptureWindowOffscreen(win.Hwnd);
            if (off != null) return (off, win.Bounds.Location, null);
            var bmp = ScreenCap.Capture(rect);
            return (bmp, rect.Location, "(note: this window is partly covered and could not be captured off-screen; the image shows what is on screen at its position — window(action=focus) for a clean view)");
        }
        return (ScreenCap.Capture(rect), rect.Location, null);
    }

    private static bool IsUncovered(Desk desk, WinInfo win, Rectangle rect)
    {
        // Probe a 3x3 grid: every probe must hit this window.
        for (int i = 1; i <= 3; i++)
            for (int j = 1; j <= 3; j++)
                if (WinMgr.TopLevelAt(rect.X + rect.Width * i / 4, rect.Y + rect.Height * j / 4) != win.Hwnd) return false;
        return true;
    }

    // ---- screenshot --------------------------------------------------------

    private static string? RedactNote(int n) => n > 0 ? $"({n} window(s) on this image are blacked out by policy)" : null;
    private static string? Join(string? a, string? b) => a == null ? b : b == null ? a : a + "\n" + b;

    /// <returns>how many windows were blacked out</returns>
    private static int Redact(Desk desk, Bitmap bmp, Rectangle screenRect, IntPtr except)
    {
        int n = 0;
        foreach (var w in desk.Wins.List())
        {
            if (w.Hwnd == except || w.Minimized || !desk.IsDenied(w)) continue;
            var r = Rectangle.Intersect(w.Bounds, screenRect);
            if (r.Width <= 0 || r.Height <= 0) continue;
            using var g = Graphics.FromImage(bmp);
            r.Offset(-screenRect.X, -screenRect.Y);
            g.FillRectangle(Brushes.Black, r);
            using var f = new Font("Segoe UI", 11f, FontStyle.Bold);
            g.DrawString("redacted by Argus policy", f, Brushes.Gray, r.X + 12, r.Y + 12);
            n++;
        }
        return n;
    }

    internal static void AttachShot(ToolCtx c, ToolResult res, WinInfo win, bool marks)
    {
        var desk = c.Desk;
        var (bmp, origin, note) = GrabWindow(desk, win);
        using (bmp)
        {
            int red = Redact(desk, bmp, new Rectangle(origin, bmp.Size), win.Hwnd);
            Emit(c, res, bmp, new Rectangle(origin, bmp.Size), $"window {win.Ref} {Txt.Q(win.Title, 40)}", marks ? win : null, Join(note, RedactNote(red)), false, win);
        }
    }

    private static void Emit(ToolCtx c, ToolResult res, Bitmap src, Rectangle screenRect, string what, WinInfo? marksFor, string? note, bool native, WinInfo? owner = null, Shot? zoomOf = null)
    {
        var desk = c.Desk;
        int maxDim = Math.Clamp(c.Int("max_dim", desk.Cfg.Screenshot.MaxDim), 200, 4096);
        double scale = native ? 1.0 : Math.Min(1.0, maxDim / (double)Math.Max(src.Width, src.Height));
        if (native && Math.Max(src.Width, src.Height) > 2000) scale = 2000.0 / Math.Max(src.Width, src.Height);
        int w = Math.Max(1, (int)Math.Round(src.Width * scale)), h = Math.Max(1, (int)Math.Round(src.Height * scale));
        using var img = scale < 0.999 ? ScreenCap.Resize(src, w, h) : (Bitmap)src.Clone();

        var legend = new StringBuilder();
        if (marksFor != null)
        {
            var st = StateFor(desk, marksFor, false);
            var marks = new List<(string, Rectangle)>();
            foreach (var n in st.Trees.SelectMany(t => t.All))
            {
                if (!n.Interactive || n.Bounds.Width <= 2 || n.Bounds.Height <= 2 || !n.Bounds.IntersectsWith(screenRect)) continue;
                if (marks.Count >= 120) break;
                desk.Uia.RefFor(n);
                var box = new Rectangle((int)((n.Bounds.X - screenRect.X) * scale), (int)((n.Bounds.Y - screenRect.Y) * scale), (int)(n.Bounds.Width * scale), (int)(n.Bounds.Height * scale));
                marks.Add((n.Ref.ToString(), box));
                legend.Append(n.Describe(40, 24)).Append('\n');
            }
            ScreenCap.DrawMarks(img, marks);
            if (st.TreeError != null) legend.Append($"(no marks: {st.TreeError})\n");
        }

        var (data, mime) = ScreenCap.Encode(img, c.Str("format", "jpeg"), desk.Cfg.Screenshot.JpegQuality);
        var shot = owner != null ? desk.Cap.Register(screenRect, scale, w, h, owner.Hwnd, WinMgr.BoundsOf(owner.Hwnd))
                 : zoomOf != null && zoomOf.Hwnd != IntPtr.Zero
                    ? desk.Cap.Register(screenRect, scale, w, h, zoomOf.Hwnd, WinMgr.BoundsOf(zoomOf.Hwnd), makeDefault: false)
                    : desk.Cap.Register(screenRect, scale, w, h, makeDefault: zoomOf == null);
        res.Text.Append($"screenshot {shot.Id}: {what}, image {w}x{h}");
        if (scale < 0.999) res.Text.Append($" (screen area {screenRect.Width}x{screenRect.Height}, scale {scale:0.###})");
        // A zoom does not silently become the basis for coordinates: a batch of x/y from the full view must not land in the zoom.
        res.Text.Append(zoomOf != null
            ? $". Plain coordinates in click/type/scroll/drag still use {zoomOf.Id}; pass shot=\"{shot.Id}\" to use this zoom's pixels.\n"
            : ". Coordinates in click/type/scroll/drag use this image; pass its shot id to select it explicitly.\n");
        if (note != null) res.Text.Append(note).Append('\n');
        if (legend.Length > 0) res.Text.Append("marks (box number N = ref eN):\n").Append(legend);
        res.Images.Add((data, mime));
    }

    private static ToolResult Screenshot(ToolCtx c)
    {
        var desk = c.Desk;
        var res = new ToolResult();
        string? window = c.Str("window");
        bool marks = c.Bool("marks");

        if (c.Has("region"))
        {
            var arr = c.Args.GetProperty("region");
            if (arr.ValueKind != System.Text.Json.JsonValueKind.Array || arr.GetArrayLength() != 4) throw new ToolError("region must be [x, y, width, height] in pixels of the previous screenshot.");
            var v = arr.EnumerateArray().Select(e => e.ValueKind == System.Text.Json.JsonValueKind.Number && e.TryGetDouble(out double n) ? n : throw new ToolError("region must be [x, y, width, height] as numbers.")).ToArray();
            var shot = desk.Cap.LastShot ?? throw new ToolError("region zooms into the previous screenshot, but none has been taken yet. Take a screenshot first.");
            if (v.Any(n => !double.IsFinite(n)) || v[0] < 0 || v[1] < 0 || v[2] <= 0 || v[3] <= 0 || v[0] + v[2] > shot.Width || v[1] + v[3] > shot.Height)
                throw new ToolError($"Region is outside {shot.Id} ({shot.Width}x{shot.Height}).");
            var a = desk.MapShot(shot, v[0], v[1]);
            var b = desk.MapShot(shot, v[0] + v[2], v[1] + v[3]);
            var rect = Rectangle.FromLTRB(a.X, a.Y, b.X, b.Y);
            using var bmp = ScreenCap.Capture(rect);
            rect.Intersect(WinMgr.VirtualScreen());
            int red = Redact(desk, bmp, rect, IntPtr.Zero);
            Emit(c, res, bmp, rect, $"zoom of {shot.Id} region", null, RedactNote(red), native: !c.Has("max_dim"), zoomOf: shot);
            return res;
        }
        if (c.Str("scope") is { } scopeRef)
        {
            if (!Uia.TryParseRef(scopeRef, out int r)) throw new ToolError("scope must be an element ref like \"e12\".");
            var node = desk.Revive(r);
            var rect = Rectangle.Inflate(node.Bounds, 8, 8);
            using var bmp = ScreenCap.Capture(rect);
            rect.Intersect(WinMgr.VirtualScreen());
            int red = Redact(desk, bmp, rect, node.Hwnd);
            Emit(c, res, bmp, rect, $"element {node.Describe(40, 20)}", null, RedactNote(red), native: !c.Has("max_dim"));
            return res;
        }
        if (window != null && (window == "all" || window == "screen" || window.StartsWith("screen:", StringComparison.OrdinalIgnoreCase)))
        {
            Rectangle rect;
            var mons = WinMgr.Monitors();
            if (window == "all") rect = WinMgr.VirtualScreen();
            else if (window.Length > 7)
            {
                if (!int.TryParse(window.AsSpan(7), out int idx) || idx < 1 || idx > mons.Count) throw new ToolError($"No monitor {window[7..]}. There are {mons.Count} monitor(s): use screen:1..{mons.Count}.");
                rect = mons[idx - 1].bounds;
            }
            else
            {
                var fg = desk.Wins.Foreground();
                rect = fg == null ? mons[0].bounds : mons.OrderByDescending(m => { var i = Rectangle.Intersect(m.bounds, fg.Bounds); return i.Width * (long)i.Height; }).First().bounds;
            }
            using var bmp = ScreenCap.Capture(rect);
            int red = Redact(desk, bmp, rect, IntPtr.Zero);
            var fgw = desk.Wins.Foreground();
            Emit(c, res, bmp, rect, window == "all" ? "all monitors" : "screen", marks ? fgw : null, RedactNote(red), false);
            return res;
        }
        var win = Kit.CheckedWindow(c);
        AttachShot(c, res, win, marks);
        return res;
    }

    // ---- find --------------------------------------------------------------

    private static ToolResult Find(ToolCtx c)
    {
        var desk = c.Desk;
        string query = c.Need("query");
        desk.Guard.Overlay?.Activity("find", query);
        int max = Math.Clamp(c.Int("max", 20), 1, 200);
        string? window = c.Str("window");
        var res = new ToolResult();
        var wins = window == "all" ? desk.Wins.List().Where(w => !desk.IsDenied(w)).ToList() : [Kit.CheckedWindow(c)];
        int total = 0;

        if (!c.Bool("ocr"))
        {
            foreach (var win in wins)
            {
                DeskState st;
                try { st = StateFor(desk, win, false); } catch (ToolError) { continue; }
                foreach (var tree in st.Trees)
                {
                    var matches = Uia.Search(tree, query);
                    foreach (var m in matches)
                    {
                        if (++total > max) continue;
                        desk.Uia.RefFor(m.Node);
                        res.Text.Append(m.Node.Describe(60, 40));
                        var ctxName = Ancestor(m.Node);
                        if (ctxName != null) res.Text.Append("  in ").Append(ctxName);
                        if (wins.Count > 1) res.Text.Append("  ").Append(win.Ref).Append(' ').Append(Txt.Q(win.Title, 24));
                        res.Text.Append('\n');
                    }
                }
            }
            if (total > max) res.Text.Append($"… +{total - max} more (raise max or make the query more specific)\n");
            if (total > 0) return res;
        }

        // Pixel search.
        foreach (var win in wins.Where(w => !w.Minimized).Take(window == "all" ? 6 : 1))
        {
            Bitmap bmp; Point origin;
            try { (bmp, origin, _) = GrabWindow(desk, win); } catch (ToolError) { continue; }
            using (bmp)
            {
                string q = query.Contains(':') && Roles.FromName(query[..query.IndexOf(':')]) > 0 ? query[(query.IndexOf(':') + 1)..] : query;
                foreach (var hit in Ocr.Find(Ocr.Recognize(bmp, origin), q))
                {
                    if (++total > max) break;
                    res.Text.Append($"t{desk.AddOcrRef(hit.text, hit.box, win.Hwnd)} text {Txt.Q(hit.text, 60)} (OCR)");
                    if (wins.Count > 1) res.Text.Append("  ").Append(win.Ref);
                    res.Text.Append('\n');
                }
            }
        }
        if (total == 0)
            res.Text.Append($"No match for \"{query}\" in {(window == "all" ? "any window" : wins[0].Ref + " " + Txt.Q(wins[0].Title, 40))} (accessibility tree and OCR). It may be scrolled out of view, in another window, or named differently — see shows what is there.\n");
        return res;
    }

    private static string? Ancestor(UiNode n)
    {
        for (var p = n.Parent; p != null; p = p.Parent)
            if (p.Name.Length > 0 && p.Role != Roles.Window && p.Name != n.Name) return $"{p.RoleName} {Txt.Q(p.Name, 30)}";
        return null;
    }

    // ---- wait --------------------------------------------------------------

    /// <summary>The window's state including its pixels, so a later delta can also read text that changed only as pixels.</summary>
    private static DeskState SnapshotWithPixels(Desk desk, WinInfo win)
    {
        var st = StateFor(desk, win, false);
        var rect = Rectangle.Intersect(win.Bounds, WinMgr.VirtualScreen());
        if (!win.Minimized && rect.Width > 0 && rect.Height > 0)
        {
            try { var bmp = ScreenCap.Capture(rect); st.Shot = bmp; st.Grid = ScreenCap.SampleGrid(bmp, 6); st.GridRect = rect; }
            catch (ToolError) { }
        }
        return st;
    }

    /// <summary>
    /// Block until anything in the window changes — then say what. The model does not have to guess how long a reply,
    /// a download or an opponent's move takes, and does not burn calls polling with screenshots.
    /// </summary>
    private static ToolResult WaitForChange(ToolCtx c, int timeout, Stopwatch sw)
    {
        var desk = c.Desk;
        var win = Kit.CheckedWindow(c);
        var pre = SnapshotWithPixels(desk, win);
        try
        {
            var rect = pre.GridRect;
            var baseline = rect.Width > 0 ? ScreenCap.SampleFast(rect) : [];
            var titles = pre.Windows.ToDictionary(w => w.Hwnd, w => w.Title);
            while (sw.ElapsedMilliseconds < timeout)
            {
                c.Ct.ThrowIfCancellationRequested();
                Thread.Sleep(120);
                bool changed = !Native.IsWindow(win.Hwnd);
                if (!changed && rect.Width > 0)
                {
                    var now = ScreenCap.SampleFast(rect);
                    changed = now.Length != baseline.Length || ScreenCap.DiffCount(baseline, now) > 2;
                }
                if (!changed)
                {
                    var list = desk.Wins.List();
                    changed = list.Count != titles.Count || list.Any(w => !titles.TryGetValue(w.Hwnd, out var t) || t != w.Title);
                }
                if (!changed) continue;

                desk.Settle(1200, c.Ct);
                var post = Native.IsWindow(win.Hwnd) ? SnapshotWithPixels(desk, desk.Wins.Info(win.Hwnd))
                                                      : new DeskState { Windows = desk.Wins.List(), Fg = desk.Wins.Foreground() };
                try
                {
                    var res = ToolResult.Of($"OK something changed after {sw.ElapsedMilliseconds} ms\n");
                    res.Text.Append(desk.Delta(pre, post));
                    return res;
                }
                finally { post.Shot?.Dispose(); }
            }
        }
        finally { pre.Shot?.Dispose(); }
        throw new ToolError($"Nothing changed in {win.Ref} {Txt.Q(win.Title, 40)} for {timeout} ms.");
    }

    private static ToolResult Wait(ToolCtx c)
    {
        var desk = c.Desk;
        string until = c.Need("until");
        string? target = c.Str("target");
        int timeout = Math.Clamp(c.Int("timeout_ms", 10_000), 50, 600_000);
        var sw = Stopwatch.StartNew();
        var res = new ToolResult();

        if (until == "ms")
        {
            int ms = Math.Clamp(int.TryParse(target, out int t) ? t : c.Int("timeout_ms", 1000), 0, 600_000);
            c.Ct.WaitHandle.WaitOne(ms);
            c.Ct.ThrowIfCancellationRequested();
            return ToolResult.Of($"OK waited {ms} ms" + (ms >= 1000 ? " (tip: until=stable / text / appears / window return the moment the UI is ready, with the new state — no guessing how long)" : ""));
        }
        if (until == "stable")
        {
            // Stricter than the post-action settle: three quiet samples in a row.
            long quietSince = -1;
            int[] prev = [];
            while (sw.ElapsedMilliseconds < timeout)
            {
                c.Ct.ThrowIfCancellationRequested();
                var fg = desk.Wins.Foreground();
                var rect = fg is { Minimized: false } ? Rectangle.Intersect(fg.Bounds, WinMgr.VirtualScreen()) : WinMgr.Monitors()[0].bounds;
                var grid = ScreenCap.SampleScreen(rect, 8);
                if (prev.Length == grid.Length && ScreenCap.DiffCount(prev, grid) <= 3) { if (quietSince < 0) quietSince = sw.ElapsedMilliseconds; }
                else quietSince = -1;
                prev = grid;
                if (quietSince >= 0 && sw.ElapsedMilliseconds - quietSince >= 350) return ToolResult.Of($"OK screen stable after {sw.ElapsedMilliseconds} ms");
                Thread.Sleep(90);
            }
            throw new ToolError($"Screen still changing after {timeout} ms (video, animation or spinner). Take a screenshot to see what is moving.");
        }
        if (until == "change") return WaitForChange(c, timeout, sw);
        if (string.IsNullOrWhiteSpace(target)) throw new ToolError($"wait(until={until}) needs a target.");

        string last = "";
        WinInfo? waitWin = null;
        long lastProg = -5000;
        while (true)
        {
            c.Ct.ThrowIfCancellationRequested();
            switch (until)
            {
                case "window":
                case "window_gone":
                {
                    var hits = desk.Wins.List().Where(w => w.Title.Contains(target, StringComparison.OrdinalIgnoreCase) || w.Process.Contains(target, StringComparison.OrdinalIgnoreCase) || w.Ref == target).ToList();
                    if (until == "window" && hits.Count > 0)
                    {
                        var w = hits[0];
                        res.Text.Append($"OK window appeared after {sw.ElapsedMilliseconds} ms\n").Append(desk.RenderWindowHeader(w)).Append('\n');
                        if (!desk.IsDenied(w))
                        {
                            desk.Settle(700, c.Ct);
                            res.Text.Append(desk.RenderTrees(StateFor(desk, desk.Wins.Info(w.Hwnd), false), new RenderOptions { MaxLines = 60 }));
                        }
                        return res;
                    }
                    if (until == "window_gone" && hits.Count == 0) return ToolResult.Of($"OK no window matches \"{target}\" (after {sw.ElapsedMilliseconds} ms)");
                    last = until == "window" ? "no such window yet" : $"still open: {hits[0].Describe()}";
                    break;
                }
                case "appears":
                case "gone":
                case "text":
                {
                    WinInfo win;
                    try { win = Kit.CheckedWindow(c); } catch (ToolError e) when (!e.Message.StartsWith("Refused")) { last = e.Message; break; }
                    waitWin = win;
                    if (until != "text" && Uia.TryParseRef(target, out int r))
                    {
                        var node = desk.Uia.NodeByRef(r) ?? throw new ToolError($"Unknown ref {target}.");
                        bool alive = desk.Uia.LiveBounds(node) is { Width: > 0 };
                        if (alive && until == "appears") return ToolResult.Of($"OK {node.Describe()} is present (after {sw.ElapsedMilliseconds} ms)");
                        if (!alive && until == "gone") return ToolResult.Of($"OK {target} is gone (after {sw.ElapsedMilliseconds} ms)");
                        last = alive ? "still present" : "not present";
                        break;
                    }
                    var st = StateFor(desk, win, false);
                    var found = new List<UiNode>();
                    foreach (var tree in st.Trees)
                    {
                        if (until == "text") found.AddRange(tree.All.Where(n => n.Name.Contains(target, StringComparison.OrdinalIgnoreCase) || (!n.Password && n.Value.Contains(target, StringComparison.OrdinalIgnoreCase))).Take(3));
                        else found.AddRange(Uia.Search(tree, target).Take(3).Select(m => m.Node));
                    }
                    bool ocrHit = false;
                    if (found.Count == 0 && until == "text" && !win.Minimized)
                    {
                        try
                        {
                            var (bmp, origin, _) = GrabWindow(desk, win);
                            using (bmp) ocrHit = Ocr.Find(Ocr.Recognize(bmp, origin), target).Count > 0;
                        }
                        catch (ToolError) { }
                    }
                    if (until == "gone")
                    {
                        if (found.Count == 0) return ToolResult.Of($"OK \"{target}\" is gone (after {sw.ElapsedMilliseconds} ms)");
                        last = "still present: " + Describe(desk, found[0]);
                    }
                    else if (found.Count > 0)
                    {
                        res.Text.Append($"OK found after {sw.ElapsedMilliseconds} ms\n");
                        foreach (var n in found) res.Text.Append(Describe(desk, n)).Append('\n');
                        return res;
                    }
                    else if (ocrHit) return ToolResult.Of($"OK text \"{target}\" is visible (OCR) after {sw.ElapsedMilliseconds} ms");
                    else last = st.TreeError ?? "not found yet";
                    break;
                }
                default: throw new ToolError($"Unknown until=\"{until}\". Use appears, gone, window, window_gone, text, stable or ms.");
            }
            if (sw.ElapsedMilliseconds >= timeout) break;
            if (sw.ElapsedMilliseconds - lastProg >= 5000) { lastProg = sw.ElapsedMilliseconds; c.Server.ReportProgress(c, sw.ElapsedMilliseconds / 1000.0, timeout / 1000.0, $"waiting for {until}…"); }
            Thread.Sleep(until == "text" ? 350 : 200);
        }
        var fgNow = desk.Wins.Foreground();
        string browserHint = "";
        var hintWin = waitWin ?? fgNow;
        if (until == "text" && hintWin != null &&
            new[] { "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "yandex", "arc" }.Contains(Path.GetFileNameWithoutExtension(hintWin.Process).ToLowerInvariant()))
            browserHint = "\nThis window is a browser: page text is usually not in the UI tree or OCR of the whole window — use browser(action=\"wait\", until=\"text\", text=…) or browser(action=\"read\") instead.";
        throw new ToolError($"Timed out after {timeout} ms waiting for {until} \"{target}\" ({last}).{browserHint}\nactive: {(fgNow == null ? "none" : fgNow.Describe())}\n{Kit.OtherWindows(desk, desk.Wins.List(), fgNow?.Hwnd ?? IntPtr.Zero)}".TrimEnd());
    }

    private static string Describe(Desk desk, UiNode n) { desk.Uia.RefFor(n); return n.Describe(60, 40); }
}
