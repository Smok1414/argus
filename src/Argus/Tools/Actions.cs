using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

/// <summary>Input tools. Each one resolves its target, checks policy and reachability, acts, then reports the delta.</summary>
internal static class Actions
{
    public static void Register(McpServer s)
    {
        s.Register(new ToolDef("click", "Click",
            "Click an element (by ref or name) or a point. A plain left click on a control (button, menu item, tab, checkbox, radio button, list or tree item, link) is pressed through accessibility by default (method=auto): " +
            "no mouse movement and no focus change, so the person's foreground window is left alone and the target window can stay in the background. " +
            "Points, OCR hits, web pages in browsers, text fields and every other kind of click (double, right, middle, modifiers, hold_ms) use the real mouse: the window is raised if needed, the element is scrolled into view, and the click is refused if another window covers the spot. " +
            "The result says which route was used. Returns what changed (new windows, focus, values) — read it instead of taking a screenshot. button=none just hovers, or with dx/dy moves the pointer relative to where it is. " +
            "state=down presses the button and keeps it down (look, move with button=none, then state=up); it is released by itself after timeout_ms or on any error.",
            S.Obj(null,
                S.Target(), S.X, S.Y, S.Shot, S.Window,
                ("button", S.Enum("Mouse button (default left); none = hover only.", "left", "right", "middle", "none")),
                ("count", S.Int("1 = click (default), 2 = double-click, 3 = triple-click.")),
                ("hold_ms", S.Int("Keep the button pressed this long before releasing (long-press menus, charging a jump in a game). Default 0.")),
                ("state", S.Enum("down = press and keep the button down; up = release it (with a target: move there first). Omit for a normal click.", "down", "up")),
                ("dx", S.Int("With button=none: move this many pixels right (negative = left) from the current position.")),
                ("dy", S.Int("With button=none: move this many pixels down (negative = up).")),
                ("timeout_ms", S.Int("state=down: release by itself after this long (default 10000, max 60000).")),
                ("modifiers", S.Str("Keys held during the click, e.g. \"ctrl\" or \"ctrl+shift\".")),
                ("method", S.Enum("auto (default): a plain single left click on a button, menu item, link, tab, checkbox, radio button or list/tree item is pressed through accessibility (no mouse, no focus change, works in a background window); anything else, including web content in browsers, text fields, points and OCR hits, uses the real mouse. mouse: always the real mouse (raises the window, needs the spot to be visible). uia: force the accessibility route; fails when the element has nothing to press or the click is not a plain single left click.", "auto", "mouse", "uia")),
                S.Observe, S.Expect),
            ReadOnly: false, Destructive: true, Click));

        s.Register(new ToolDef("type", "Type text",
            "Type text into the focused control, or into target (clicked first to focus it). Unicode-exact and independent of keyboard layout. " +
            "clear=true replaces existing content; submit=true presses Enter afterwards. A newline in text presses Enter, a tab presses Tab. " +
            "With a target, the field is clicked first, so its window comes to the front; method=set types without focus instead: it writes the value through accessibility (no keystrokes, no mouse, works in a background window). " +
            "The delta shows the field's new value so you can verify it.",
            S.Obj(["text"],
                ("text", S.Str("Text to enter.")),
                S.Target("Field to type into (optional; default: whatever has keyboard focus)"), S.X, S.Y, S.Shot, S.Window,
                ("clear", S.Bool("Select all and delete before typing.")),
                ("submit", S.Bool("Press Enter after typing.")),
                ("method", S.Enum("auto (default): real keystrokes, clipboard paste for very long text; keys: always keystrokes; paste: always clipboard (instant, exact); unicode: layout-independent Unicode events (for games / remote sessions that ignore layout switching); set: write the value directly via accessibility (no key events, no focus change, needs an element target).", "auto", "keys", "paste", "unicode", "set")),
                S.Observe, S.Expect),
            ReadOnly: false, Destructive: true, Type));

        s.Register(new ToolDef("key", "Press keys",
            "Press a key or shortcut: \"enter\", \"ctrl+s\", \"alt+f4\", \"win+r\", \"shift+tab\". Several in a row: \"ctrl+a delete\" (space-separated). " +
            "Shortcuts are usually faster and more reliable than clicking through menus.",
            S.Obj(null,
                ("action", S.Enum("press (default); down = hold the keys until up, an error or timeout_ms; up = release (no keys: everything held).", "press", "down", "up")),
                ("timeout_ms", S.Int("action=down: release by itself after this long (default 10000, max 60000).")),
                ("keys", S.Str("Key or chord, or a space-separated sequence of them. Names: ctrl shift alt win enter esc tab space backspace delete home end pageup pagedown up down left right f1-f24 a-z 0-9.")),
                ("repeat", S.Int("Press the whole sequence this many times (default 1).")),
                ("interval_ms", S.Int("Pause between presses (default 40 within a sequence, 120 between repeats) — apps drop presses that come too fast.")),
                ("hold_ms", S.Int("Hold each chord down this long (default 0).")),
                S.Window, S.Observe, S.Expect),
            ReadOnly: false, Destructive: true, Key));

        s.Register(new ToolDef("scroll", "Scroll",
            "Scroll the mouse wheel over an element, a point, or the middle of the active window. The delta lists what scrolled into view.",
            S.Obj(null,
                S.Target("Element to scroll over (optional)"), S.X, S.Y, S.Shot, S.Window,
                ("direction", S.Enum("Direction (default down).", "down", "up", "left", "right")),
                ("amount", S.Int("Wheel notches (default 5; one notch ≈ 3 lines).")),
                S.Observe, S.Expect),
            ReadOnly: false, Destructive: false, Scroll));

        s.Register(new ToolDef("drag", "Drag and drop",
            "Press at one place, move smoothly, release at another: drag-and-drop, sliders, resizing, selecting text or a region.",
            S.Obj(null,
                ("from", S.Str("Start: element ref or name query.")), ("from_x", S.Num("Start X (latest screenshot pixels).")), ("from_y", S.Num("Start Y.")),
                ("to", S.Str("End: element ref or name query.")), ("to_x", S.Num("End X (latest screenshot pixels).")), ("to_y", S.Num("End Y.")),
                S.Shot, S.Window,
                ("button", S.Enum("Button to hold (default left).", "left", "right", "middle")),
                ("duration_ms", S.Int("Duration of the movement (default 450).")),
                ("path", new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 500,
                    ["items"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "array", ["items"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "number" }, ["minItems"] = 2, ["maxItems"] = 2 },
                    ["description"] = "Instead of from/to: points [[x,y], …] in pixels of the latest screenshot. The button goes down at the first point, the pointer passes through every point, and the button is released at the last — draw a shape, trace a route, select along a curve in ONE call.",
                }),
                S.Observe, S.Expect),
            ReadOnly: false, Destructive: true, Drag));

        s.Register(new ToolDef("element", "Element action (no mouse)",
            "Act on an element through the accessibility API — no mouse, no focus stealing, works on covered or background windows and is immune to layout shifts. " +
            "invoke = press; toggle; expand / collapse; select; set_value (text fields, sliders, combo boxes); focus; scroll_into_view. " +
            "select_text = select the substring given in value. Read-only: selection = the selected text; text = full text content; info = every property, bounds and supported actions.",
            S.Obj(["action", "target"],
                ("action", S.Enum("What to do.", "invoke", "toggle", "expand", "collapse", "select", "set_value", "focus", "scroll_into_view", "select_text", "selection", "text", "info")),
                S.Target(), S.Window,
                ("value", S.Str("New value for set_value; the substring for select_text.")),
                ("max_chars", S.Int("For text: maximum characters (default 8000).")),
                S.Observe, S.Expect),
            ReadOnly: false, Destructive: true, Element));
    }

    /// <summary>A button that closes a window or a tab: "Close", "Закрыть вкладку", the title-bar ✕.</summary>
    private static bool LooksLikeClose(UiNode n)
    {
        if (n.Role is not (Roles.Button or Roles.SplitButton)) return false;
        if (n.AutoId is "Close" or "CloseButton" or "TitleBarCloseButton" or "PART_Close") return true;
        var name = n.Name.Trim().ToLowerInvariant();
        return name.StartsWith("close", StringComparison.Ordinal) || name.StartsWith("закрыть", StringComparison.Ordinal) || name.StartsWith("закрити", StringComparison.Ordinal);
    }

    private static Target ResolveTarget(ToolCtx c, bool optional = false)
    {
        string? target = c.Str("target");
        if (optional && target == null && !c.Has("x")) return new Target();
        var resolved = c.Desk.Resolve(target, c.Num("x"), c.Num("y"), c.Str("shot"), c.Str("window"));
        Kit.ObserveTarget(c, resolved.Hwnd);
        return resolved;
    }

    private static string WithNote(Target t, string s) => t.Note == null ? s : s + " " + t.Note;

    // ---- click -------------------------------------------------------------

    /// <summary>How a click is carried out through accessibility.</summary>
    private enum UiaPress { Invoke, Toggle, Select }

    /// <summary>The accessibility route chosen for a click: what to do and the window it is done in.</summary>
    private sealed record UiaPlan(UiaPress Press, WinInfo Owner);

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "iexplore", "chromium", "arc", "yandex", "browser",
        "waterfox", "librewolf", "zen", "thorium", "msedgewebview2",
    };

    /// <summary>
    /// Web content (a browser page, an Electron or WebView2 app): its accessibility tree is generated from the DOM and
    /// Invoke / Select on it is unreliable, so a real click is the safer route.
    /// </summary>
    private static bool IsWebContent(UiNode n, WinInfo owner)
    {
        if (BrowserProcesses.Contains(Path.GetFileNameWithoutExtension(owner.Process))) return true;
        if (owner.Class.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) || owner.Class.StartsWith("Mozilla", StringComparison.Ordinal)) return true;
        int depth = 0;
        for (var p = n.Parent; p != null && depth < 100; p = p.Parent, depth++)
            if (p.Role == Roles.Document) return true;
        return false;
    }

    /// <summary>The pattern that does what a plain click does on this kind of control, or null when there is none.</summary>
    private static UiaPress? ChoosePress(UiNode n, bool forced)
    {
        switch (n.Role)
        {
            case Roles.Button or Roles.SplitButton or Roles.MenuItem or Roles.Hyperlink:
                if (n.CanInvoke) return UiaPress.Invoke;
                if (n.CanToggle && (n.Role is Roles.Button or Roles.SplitButton)) return UiaPress.Toggle;
                break;
            case Roles.CheckBox:
                if (n.CanToggle) return UiaPress.Toggle;
                break;
            case Roles.RadioButton or Roles.TabItem or Roles.ListItem or Roles.TreeItem:
                if (n.CanSelect) return UiaPress.Select;
                if (n.CanInvoke) return UiaPress.Invoke;
                break;
        }
        if (!forced) return null;
        // The person asked for the accessibility route explicitly: any control that can be pressed will do.
        if (n.CanInvoke) return UiaPress.Invoke;
        if (n.CanToggle) return UiaPress.Toggle;
        if (n.CanSelect) return UiaPress.Select;
        return null;
    }

    /// <summary>
    /// Decide the route of a click before anything is done, so that exactly one route runs. Null means the mouse.
    /// With forced (method=uia) a click that cannot go through accessibility is an error instead.
    /// </summary>
    private static UiaPlan? PlanUia(ToolCtx c, Target t, bool plain, bool forced)
    {
        var n = t.Node;
        if (n == null)
        {
            if (forced) throw new ToolError("method=uia needs an accessibility element (ref or name) as the target — a point or an OCR hit has nothing to press. Use method=mouse for those.");
            return null;
        }
        if (!plain)
        {
            if (forced) throw new ToolError("method=uia performs a plain single left click only (no count above 1, hold_ms, modifiers, other buttons or x/y). Use method=mouse for those.");
            return null;
        }
        if (!Native.IsWindow(n.Hwnd))
        {
            if (forced) throw new ToolError($"The window of {t.Desc} no longer exists. Call see to get fresh refs.");
            return null;
        }
        var desk = c.Desk;
        var owner = desk.Wins.Info(n.Hwnd);
        desk.Cfg.CheckApp(owner.Process, owner.Title);
        if (owner.Admin)
        {
            if (forced) desk.RequireInputAllowed(owner, accessibility: true);
            return null;
        }
        if (!n.Enabled)
        {
            // A disabled control: the mouse route behaves as it always did (the click lands, the app decides).
            if (!forced) return null;
            throw new ToolError($"{t.Desc} is disabled, so pressing it would do nothing. Something else must happen first (fill a required field, select an item…).");
        }
        if (!forced && IsWebContent(n, owner)) return null;
        var press = ChoosePress(n, forced);
        if (press == null)
        {
            if (forced) throw new ToolError($"{t.Desc} has nothing a click can press through accessibility (it supports: {desk.Uia.SupportedActions(n)}). Use method=mouse, or element(action=…) for expand, set_value and the like.");
            return null;
        }
        return new UiaPlan(press.Value, owner);
    }

    /// <summary>
    /// Let the person see the target before the click. Inside a batch the clicks come as one known sequence, so a glimpse is enough.
    /// </summary>
    private static void AimLead(ToolCtx c)
    {
        if (c.Desk.Guard.Overlay is { AimLeadMs: > 0 and var ms }) Thread.Sleep(c.InBatch ? Math.Min(ms, 15) : ms);
    }

    /// <summary>Carry out a click through accessibility: no mouse movement, no focus change, the window may stay in the background.</summary>
    private static string ClickThroughUia(ToolCtx c, Target t, UiaPlan plan)
    {
        var desk = c.Desk;
        var n = t.Node!;
        desk.RequireInputAllowed(plan.Owner);
        // The person still sees where the agent acts.
        var ov = desk.Guard.Overlay;
        ov?.Aim(t.Point, t.Label);
        AimLead(c);
        string done;
        bool answered = true;
        try
        {
            switch (plan.Press)
            {
                case UiaPress.Invoke: answered = desk.Uia.Invoke(n); done = "pressed"; break;
                case UiaPress.Toggle: desk.Uia.Toggle(n); done = "toggled"; break;
                default: desk.Uia.Select(n); done = "selected"; break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The call may have reached the app before it failed. Repeating it with the mouse could do the same thing twice.
            string why = ex is ToolError ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
            throw new ToolError($"Pressing {t.Desc} through accessibility failed: {Txt.Clip(why, 240)} It may or may not have been carried out, and the mouse was not used as a fallback so that it is not done twice. Check with see; repeat the click with method=mouse only if nothing happened.");
        }
        string busy = answered ? "" : " — the app did not answer within 2.5 s, probably because it is showing a modal dialog";
        return WithNote(t, $"click {t.Desc} ({done} through accessibility — no mouse, no focus change{busy})");
    }

    private static ToolResult Click(ToolCtx c) => Kit.Act(c, () =>
    {
        var desk = c.Desk;
        string button = c.Str("button", "left");
        string method = c.Str("method", "auto").Trim().ToLowerInvariant();
        if (method is not ("auto" or "mouse" or "uia")) throw new ToolError($"Unknown method \"{method}\". Use auto, mouse or uia.");
        int count = Math.Clamp(c.Int("count", 1), 1, 3);
        int hold = Math.Clamp(c.Int("hold_ms", 0), 0, 30_000);
        string state = c.Str("state", "");
        if (state is not ("" or "down" or "up")) throw new ToolError($"Unknown state \"{state}\". Use down or up.");
        bool relative = c.Has("dx") || c.Has("dy");
        if (relative && button != "none") throw new ToolError("dx/dy move the pointer and need button=none.");
        if (state != "" && button == "none") throw new ToolError("state needs a real button: left, right or middle.");
        if (relative || (state == "up" && !c.Has("target") && !c.Has("x")))
        {
            // No target: act where the pointer is, in the window the agent last looked at.
            var fg = c.InBatch ? desk.Wins.Foreground() : desk.RequireExpectedForeground("move or release the mouse in");
            if (fg != null) { Kit.ObserveTarget(c, fg.Hwnd); desk.Cfg.CheckApp(fg.Process, fg.Title); desk.RequireInputAllowed(fg); Kit.ConfirmApp(c, fg.Hwnd, "use the mouse"); }
            if (relative)
            {
                int dx = Math.Clamp(c.Int("dx", 0), -32768, 32767), dy = Math.Clamp(c.Int("dy", 0), -32768, 32767);
                desk.Input.MoveBy(dx, dy);
                return $"moved the pointer by {dx},{dy}";
            }
            desk.Input.Unlatch(null, button);
            return $"released {button} button";
        }
        var t = ResolveTarget(c);
        // The route is decided here, before anything is done, and only one of the two ever runs: if the accessibility call
        // fails the click may already have happened, so it is never repeated with the mouse behind the caller's back.
        bool plain = count == 1 && button == "left" && hold == 0 && state == "" && string.IsNullOrEmpty(c.Str("modifiers")) && !c.Has("x") && !c.Has("y");
        var plan = method == "mouse" ? null : PlanUia(c, t, plain, forced: method == "uia");
        Kit.ConfirmApp(c, t.Hwnd, $"click {t.Desc}");
        if (t.Node != null && LooksLikeClose(t.Node) && Native.IsWindow(t.Node.Hwnd)) Kit.GuardForeign(c, desk.Wins.Info(t.Node.Hwnd), "click the close button of");
        if (plan != null) return ClickThroughUia(c, t, plan);
        desk.EnsureReachable(t);
        var ov = desk.Guard.Overlay;
        ov?.Aim(t.Point, t.Label);
        if (button == "none")
        {
            // Dragging apps only follow a pointer that actually travels.
            if (desk.Input.LatchedButtons.Length > 0) desk.Input.GlideTo(t.Point.X, t.Point.Y, 250, c.Ct);
            else desk.Input.MoveTo(t.Point.X, t.Point.Y);
            return WithNote(t, $"hover {t.Desc} at {t.Point.X},{t.Point.Y}");
        }
        if (state == "up")
        {
            desk.Input.GlideTo(t.Point.X, t.Point.Y, 250, c.Ct);
            desk.Input.Unlatch(null, button);
            return WithNote(t, $"released {button} button on {t.Desc} at {t.Point.X},{t.Point.Y}");
        }
        ushort[] mods = c.Str("modifiers") is { Length: > 0 } m ? KeyMap.ParseCombo(m) : [];
        if (state == "down")
        {
            if (mods.Length > 0) throw new ToolError("Hold modifiers with key(action=down) before pressing the button.");
            desk.Input.MoveTo(t.Point.X, t.Point.Y);
            Thread.Sleep(25);
            desk.Input.Latch([], button, Math.Clamp(c.Int("timeout_ms", 10_000), 500, 60_000));
            return WithNote(t, $"holding {button} button down on {t.Desc} at {t.Point.X},{t.Point.Y}");
        }
        try
        {
            foreach (var k in mods) { desk.Input.KeyDown(k); Thread.Sleep(8); }
            bool glided = false;
            if (!c.InBatch && desk.Cfg.Overlay.GlideMouse && ov is { Animations: true })
            {
                // A visible, human-paced approach: the person watching sees where the agent is going.
                var from = InputDriver.CursorPos();
                double dist = Math.Sqrt(Math.Pow(from.X - t.Point.X, 2) + Math.Pow(from.Y - t.Point.Y, 2));
                if (dist > 40) { desk.Input.GlideTo(t.Point.X, t.Point.Y, (int)Math.Clamp(dist / 8, 60, 120), c.Ct); glided = true; }
            }
            if (!glided) AimLead(c);
            if (hold > 0) desk.Input.Press(t.Point.X, t.Point.Y, button, hold, c.Ct);
            else desk.Input.Click(t.Point.X, t.Point.Y, button, count);
        }
        finally
        {
            for (int i = mods.Length - 1; i >= 0; i--) { try { desk.Input.KeyUp(mods[i]); } catch { } }
        }
        string verb = hold > 0 ? $"held {button} button {hold} ms on" : (count == 2 ? "double-" : count == 3 ? "triple-" : "") + (button == "left" ? "click" : button + "-click");
        return WithNote(t, $"{verb} {t.Desc} at {t.Point.X},{t.Point.Y}");
    });

    // ---- type --------------------------------------------------------------

    private static ToolResult Type(ToolCtx c) => Kit.Act(c, () =>
    {
        var desk = c.Desk;
        string text = c.Need("text");
        // Held modifiers would turn the text into shortcuts.
        desk.Input.Unlatch(null, null);
        string method = c.Str("method", "auto");
        var t = ResolveTarget(c, optional: true);
        bool hasTarget = t.Hwnd != IntPtr.Zero || t.Node != null;
        string where;

        if (method == "set")
        {
            if (t.Node == null) throw new ToolError("method=set needs an element target (ref or name), because it writes the value through the accessibility API.");
            Kit.ConfirmApp(c, t.Hwnd, $"set value of {t.Desc}");
            var info = desk.Wins.Info(t.Node.Hwnd);
            desk.Cfg.CheckApp(info.Process, info.Title);
            desk.RequireInputAllowed(info, accessibility: true);
            desk.Uia.SetValue(t.Node, text);
            if (c.Bool("submit")) { desk.Uia.SetFocus(t.Node); Thread.Sleep(40); desk.Input.Chord([0x0D]); }
            return $"set value of {t.Desc} ({text.Length} chars)";
        }

        if (hasTarget)
        {
            Kit.ConfirmApp(c, t.Hwnd, $"type into {t.Desc}");
            desk.EnsureReachable(t);
            desk.Guard.Overlay?.Aim(t.Point, t.Label);
            desk.Guard.Overlay?.Activity("type", t.Label);
            desk.Input.Click(t.Point.X, t.Point.Y, "left", 1);
            Thread.Sleep(90);
            where = $"into {t.Desc}";
        }
        else
        {
            if (c.Has("window")) { var w = Kit.CheckedWindow(c); Kit.ObserveTarget(c, w.Hwnd); bool had = Native.GetForegroundWindow() == w.Hwnd; if (!desk.Wins.Focus(w.Hwnd, desk.Input)) throw new ToolError($"Could not bring {w.Ref} to the foreground (Windows refused). Active now: {desk.Wins.Foreground()?.Describe() ?? "none"}. A menu or a modal dialog may be open there; element(action=…) works without the focus."); if (!had) Thread.Sleep(60); }
            var fg = c.Has("window") || c.InBatch ? desk.Wins.Foreground() ?? throw new ToolError("No foreground window to type into. Focus a window or pass target.")
                                                   : desk.RequireExpectedForeground("type into");
            desk.Cfg.CheckApp(fg.Process, fg.Title);
            Kit.ObserveTarget(c, fg.Hwnd);
            desk.RequireInputAllowed(fg);
            Kit.ConfirmApp(c, fg.Hwnd, "type text");
            where = $"into focused control of {fg.Ref} {Txt.Q(fg.Title, 30)}";
        }

        if (c.Bool("clear"))
        {
            desk.Input.Chord([0x11, (ushort)'A']);
            Thread.Sleep(30);
            desk.Input.Chord([0x2E]);
            Thread.Sleep(30);
        }
        bool paste = method == "paste" || (method == "auto" && text.Length > 300);
        // If the field is empty before we start (or we were told to clear it), its whole content is ours:
        // a garbled result can then be repaired safely by replacing it.
        bool owned = c.Bool("clear");
        if (!owned && method == "auto" && !paste)
        {
            var before = desk.Uia.FocusedElement(64);
            owned = before is { Password: false } && (before.CanValue || before.CanText) && before.Value.Trim('\r', '\n').Length == 0;
        }
        // Clipboard pasting borrows the user's clipboard: save it once, restore it when we are done.
        bool clipBorrowed = false; string? clipSaved = null;
        void PasteText(string chunk)
        {
            if (!clipBorrowed) { clipSaved = Clip.Get(); clipBorrowed = true; }
            Clip.SetTransient(chunk);
            Thread.Sleep(35);
            desk.Input.Chord([0x11, (ushort)'V']);
            Thread.Sleep(170); // let the app read the clipboard before it changes again
        }
        void Paste() => PasteText(text);
        void ReturnClipboard()
        {
            if (!clipBorrowed) return;
            clipBorrowed = false;
            try { if (clipSaved != null) Clip.Set(clipSaved); else Clip.Clear(); } catch (ToolError) { }
        }
        // Before the keyboard layout changes (mid-text or when it is restored), the keys already sent must have been
        // processed — otherwise the app reads the last of them with the new layout ("line" → "liту").
        static string Nl(string v) => v.Replace("\r\n", "\n").Replace('\r', '\n');
        // True when the keys sent so far have reached the field (or it cannot be checked); false after 3 s without them.
        // A busy machine can need seconds: a laggy app is better than letters turned into the other script.
        bool WaitLanded(string typedSoFar)
        {
            string tail = Nl(typedSoFar);
            if (tail.Length == 0) return true;
            if (tail.Length > 8) tail = tail[^8..];
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000)
            {
                var atCaret = desk.Uia.TextBeforeCaret(tail.Length + 4);
                if (atCaret == null) { Thread.Sleep(120); return true; } // unreadable field: fall back to a fixed pause
                if (Nl(atCaret).EndsWith(tail, StringComparison.Ordinal)) return true;
                Thread.Sleep(30);
            }
            return false;
        }
        string how = "";
        string verdict = "";
        string expect = text.Replace("\r\n", "\n");
        try
        {
            if (paste) { Paste(); how = " (pasted)"; }
            else
            {
                Core.InputDriver.TypeStats stats;
                try { stats = desk.Input.TypeText(text, Math.Clamp(c.Int("delay_ms", 12), 0, 500), method == "unicode", c.Ct, method == "auto" ? PasteText : null, method == "unicode" ? null : WaitLanded); }
                catch { ReturnClipboard(); throw; }
                if (stats.LayoutLeftSwitched) how = $" (keyboard layout switched {stats.LayoutSwitches}x and LEFT switched: the app had not processed the text after 3 s, and switching back would have garbled it)";
                else if (stats.LayoutSwitches > 0) how = $" (keyboard layout switched {stats.LayoutSwitches}x and restored)";
            }

            // Verify before anything else happens: did the text actually land? (Skipped when the field is unreadable.)
            if (!expect.Contains('\t') && expect.Length is > 0 and <= 4000)
            {
                static string Norm(string v) => v.Replace("\r\n", "\n").Replace('\r', '\n');
                WaitLanded(expect); // a busy app can need a moment before the text is there to check
                var focused = desk.Uia.FocusedElement(expect.Length + 6000);
                bool readable = focused is { Password: false } && (focused.CanValue || focused.CanText) && focused.Value.Length > 0;
                // Prefer the text right before the caret: it also works in long documents and for multi-line text.
                string? atCaret = desk.Uia.TextBeforeCaret(Math.Min(expect.Length + 2, 4000));
                bool landed = atCaret != null ? Norm(atCaret).EndsWith(expect, StringComparison.Ordinal)
                                              : readable && Norm(focused!.Value).Contains(expect, StringComparison.Ordinal);
                if (landed) verdict = " ✓verified in field";
                else if (readable || atCaret != null)
                {
                    if (!paste && owned && method == "auto")
                    {
                        // We own the whole field, so a garbled result can be repaired safely: replace it via the clipboard.
                        desk.Input.Chord([0x11, (ushort)'A']); Thread.Sleep(30);
                        Paste();
                        Thread.Sleep(70);
                        var again = desk.Uia.FocusedElement(expect.Length + 6000);
                        if (again != null && Norm(again.Value).Contains(expect, StringComparison.Ordinal)) { verdict = " ✓verified in field (keystrokes were altered by the app; repaired by pasting)"; focused = again; }
                        else focused = again ?? focused;
                    }
                    if (verdict.Length == 0)
                        verdict = $"\n⚠ VERIFY FAILED: the focused {focused?.RoleName ?? "field"} {Txt.Q(focused?.Name, 30)} reads {Txt.Q(Txt.Mid(atCaret ?? focused?.Value ?? "", 120), 124)} before the caret — not the typed text (autocomplete, input mask, keys mixed up by the app, or the focus was elsewhere). Fix it before continuing (clear=true retypes the whole field; method=paste is exact).";
                }
            }
        }
        finally { ReturnClipboard(); }
        // Never claim silence means success: if nothing could be read back, say so.
        if (verdict.Length == 0 && !expect.Contains('\t') && expect.Length is > 0 and <= 4000)
        {
            var nowFocused = desk.Uia.FocusedElement(64);
            verdict = $" (NOT verified: the focus is now on {(nowFocused == null ? "nothing readable" : $"{nowFocused.RoleName} {Txt.Q(nowFocused.Name, 30)}")}, whose text cannot be read — look before relying on it)";
        }
        if (c.Bool("submit")) { Thread.Sleep(40); desk.Input.Chord([0x0D]); }
        return WithNote(t, $"typed {text.EnumerateRunes().Count()} characters {where}{how}{(c.Bool("submit") ? " + Enter" : "")}") + verdict;
    });

    // ---- key ---------------------------------------------------------------

    private static ToolResult Key(ToolCtx c) => Kit.Act(c, () =>
    {
        var desk = c.Desk;
        string action = c.Str("action", "press");
        if (action is not ("press" or "down" or "up")) throw new ToolError($"Unknown action \"{action}\". Use press, down or up.");
        if (action == "up")
        {
            if (string.IsNullOrWhiteSpace(c.Str("keys"))) { desk.Input.Unlatch(null, null); return "released everything that was held"; }
            desk.Input.Unlatch(c.Need("keys").Split([' ', ',', '+'], StringSplitOptions.RemoveEmptyEntries).SelectMany(KeyMap.ParseCombo).ToArray(), null);
            return $"released {c.Str("keys")}";
        }
        string keys = c.Need("keys");
        int repeat = Math.Clamp(c.Int("repeat", 1), 1, 100);
        int hold = Math.Clamp(c.Int("hold_ms", 0), 0, 10_000);
        int? interval = c.Has("interval_ms") ? Math.Clamp(c.Int("interval_ms", 40), 0, 5_000) : null;
        var combos = keys.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (combos.Length == 0) throw new ToolError("keys is empty. Example: \"ctrl+s\".");
        var parsed = new List<ushort[]>();
        // Keys already held count as part of every chord, so a refused or closing shortcut cannot be built in pieces.
        var latched = desk.Input.LatchedKeys;
        string Effective(ushort[] vks) => Canon(action == "down" ? [.. latched, .. parsed.SelectMany(p => p), .. vks] : [.. latched, .. vks]);
        var denied = desk.Cfg.Keys.Deny.Append(desk.Cfg.Guard.KillSwitch).Select(k => { try { return KeyMap.Canonical(k); } catch { return ""; } }).ToHashSet();
        foreach (var combo in combos)
        {
            var vks = KeyMap.ParseCombo(combo);
            if (denied.Contains(KeyMap.Canonical(combo)) || denied.Contains(Effective(vks)))
                throw ToolError.Refused($"Refused by policy: the key combination \"{combo}\" is reserved for the human. Do not look for another way to trigger it.");
            parsed.Add(vks);
        }
        // Keys that close a window or a tab need the person's approval when the window is theirs — asked before anything
        // else happens to it (focusing included), so the answer never depends on whether the window could be raised.
        var closers = new HashSet<string> { KeyMap.Canonical("alt+f4"), KeyMap.Canonical("ctrl+w"), KeyMap.Canonical("ctrl+shift+w"), KeyMap.Canonical("ctrl+f4") };
        string? closer = combos.FirstOrDefault(k => { try { return closers.Contains(Canon([.. latched, .. KeyMap.ParseCombo(k)])); } catch (ToolError) { return false; } });
        string closing = $"press {closer} (it closes a window or a tab) in";
        WinInfo? target = c.Has("window") ? Kit.CheckedWindow(c) : null;
        if (target != null) Kit.ObserveTarget(c, target.Hwnd);
        if (closer != null && target != null) Kit.GuardForeign(c, target, closing);
        if (target != null) { bool had = Native.GetForegroundWindow() == target.Hwnd; if (!desk.Wins.Focus(target.Hwnd, desk.Input)) throw new ToolError($"Could not bring {target.Ref} to the foreground (Windows refused). Active now: {desk.Wins.Foreground()?.Describe() ?? "none"}. A menu or a modal dialog may be open there."); if (!had) Thread.Sleep(60); }
        var fg = target != null || c.InBatch ? desk.Wins.Foreground() : desk.RequireExpectedForeground("send keys to");
        if (fg != null) Kit.ObserveTarget(c, fg.Hwnd);
        if (fg != null) { desk.Cfg.CheckApp(fg.Process, fg.Title); desk.RequireInputAllowed(fg); Kit.ConfirmApp(c, fg.Hwnd, $"press {keys}"); }
        if (closer != null && fg != null && fg.Hwnd != target?.Hwnd) Kit.GuardForeign(c, fg, closing);
        desk.Guard.Overlay?.Keys(string.Join(' ', combos));
        if (action == "down")
        {
            desk.Input.Latch(parsed.SelectMany(p => p).Distinct().ToArray(), null, Math.Clamp(c.Int("timeout_ms", 10_000), 500, 60_000));
            return $"holding {string.Join(' ', combos)} down (release with key action=up)";
        }
        for (int i = 0; i < repeat; i++)
            for (int j = 0; j < parsed.Count; j++)
            {
                c.Ct.ThrowIfCancellationRequested();
                desk.Input.Chord(parsed[j], hold);
                if (j + 1 < parsed.Count || i + 1 < repeat)
                    Thread.Sleep(interval ?? (j + 1 < parsed.Count ? 40 : 120));
            }
        return $"pressed {string.Join(' ', combos)}{(repeat > 1 ? $" x{repeat}" : "")}{(fg != null ? $" in {fg.Ref} {Txt.Q(fg.Title, 30)}" : "")}";
    });

    private static string Canon(ushort[] vks) => KeyMap.CanonicalVks(vks);

    // ---- scroll ------------------------------------------------------------

    private static ToolResult Scroll(ToolCtx c) => Kit.Act(c, () =>
    {
        var desk = c.Desk;
        string dir = c.Str("direction", "down");
        int amount = Math.Clamp(c.Int("amount", 5), 1, 200);
        var t = ResolveTarget(c, optional: true);
        if (t.Hwnd == IntPtr.Zero && t.Node == null)
        {
            var w = Kit.CheckedWindow(c);
            if (w.Minimized) throw new ToolError($"Window {w.Ref} is minimized. Focus it first.");
            t = new Target { Hwnd = w.Hwnd, Point = new Point(w.Bounds.X + w.Bounds.Width / 2, w.Bounds.Y + w.Bounds.Height / 2), Desc = $"{w.Ref} {Txt.Q(w.Title, 30)}" };
            Kit.ObserveTarget(c, t.Hwnd);
        }
        desk.EnsureReachable(t);
        desk.Guard.Overlay?.Aim(t.Point, t.Label);
        desk.Input.MoveTo(t.Point.X, t.Point.Y);
        Thread.Sleep(30);
        switch (dir)
        {
            case "down": desk.Input.Wheel(-amount, 0); break;
            case "up": desk.Input.Wheel(amount, 0); break;
            case "left": desk.Input.Wheel(0, -amount); break;
            case "right": desk.Input.Wheel(0, amount); break;
            default: throw new ToolError($"Unknown direction \"{dir}\". Use down, up, left or right.");
        }
        return WithNote(t, $"scrolled {dir} {amount} over {t.Desc}");
    });

    // ---- drag --------------------------------------------------------------

    private static ToolResult Drag(ToolCtx c) => Kit.Act(c, () =>
    {
        var desk = c.Desk;
        string button = c.Str("button", "left");
        int duration = Math.Clamp(c.Int("duration_ms", 450), 50, 10_000);
        List<Point>? path = null;
        Target from, to;
        if (c.Has("path"))
        {
            var arr = c.Args.GetProperty("path");
            if (arr.ValueKind != System.Text.Json.JsonValueKind.Array || arr.GetArrayLength() < 2)
                throw new ToolError("path must be an array of at least two [x, y] points (pixels of the latest screenshot).");
            var raw = arr.EnumerateArray().Select(p => p.ValueKind == System.Text.Json.JsonValueKind.Array && p.GetArrayLength() == 2 &&
                    p[0].ValueKind == System.Text.Json.JsonValueKind.Number && p[0].TryGetDouble(out double x) &&
                    p[1].ValueKind == System.Text.Json.JsonValueKind.Number && p[1].TryGetDouble(out double y)
                    ? (x, y)
                    : throw new ToolError("Every path point must be [x, y] as numbers.")).ToList();
            from = desk.Resolve(null, raw[0].Item1, raw[0].Item2, c.Str("shot"), c.Str("window"));
            to = desk.Resolve(null, raw[^1].Item1, raw[^1].Item2, c.Str("shot"), c.Str("window"));
            path = raw.Select(p => desk.ShotToScreen(p.Item1, p.Item2, c.Str("shot"))).ToList();
        }
        else
        {
            from = desk.Resolve(c.Str("from"), c.Num("from_x"), c.Num("from_y"), c.Str("shot"), c.Str("window"));
            to = desk.Resolve(c.Str("to"), c.Num("to_x"), c.Num("to_y"), c.Str("shot"), c.Str("window"));
        }
        Kit.ObserveTarget(c, from.Hwnd);
        Kit.ConfirmApp(c, from.Hwnd, $"drag {from.Desc} to {to.Desc}");
        desk.EnsureReachable(from);
        desk.Guard.Overlay?.Aim(from.Point, from.Label);
        if (to.Hwnd != IntPtr.Zero) { var info = desk.Wins.Info(to.Hwnd); desk.Cfg.CheckApp(info.Process, info.Title); }
        // What the stroke covers, at full resolution: thin lines on a canvas vanish in the delta's coarse samples.
        var strokeArea = Rectangle.Inflate(path != null
            ? Rectangle.FromLTRB(path.Min(p => p.X), path.Min(p => p.Y), path.Max(p => p.X) + 1, path.Max(p => p.Y) + 1)
            : Rectangle.FromLTRB(Math.Min(from.Point.X, to.Point.X), Math.Min(from.Point.Y, to.Point.Y), Math.Max(from.Point.X, to.Point.X) + 1, Math.Max(from.Point.Y, to.Point.Y) + 1), 8, 8);
        strokeArea.Intersect(WinMgr.VirtualScreen());
        Bitmap? before = null;
        if (strokeArea.Width * (long)strokeArea.Height is > 0 and <= 4_000_000) { try { before = ScreenCap.Capture(strokeArea); } catch (ToolError) { } }
        desk.Input.MoveTo(from.Point.X, from.Point.Y);
        Thread.Sleep(60);
        desk.Input.ButtonDown(button);
        try
        {
            Thread.Sleep(90);
            if (path != null)
            {
                // Spread the duration over the segments by length, so the speed along the shape is even.
                double total = 0;
                for (int i = 1; i < path.Count; i++) total += Math.Sqrt(Math.Pow(path[i].X - path[i - 1].X, 2) + Math.Pow(path[i].Y - path[i - 1].Y, 2));
                for (int i = 1; i < path.Count; i++)
                {
                    double len = Math.Sqrt(Math.Pow(path[i].X - path[i - 1].X, 2) + Math.Pow(path[i].Y - path[i - 1].Y, 2));
                    int segMs = total > 0 ? (int)Math.Max(8, duration * len / total) : 8;
                    desk.Input.GlideTo(path[i].X, path[i].Y, segMs, c.Ct);
                }
            }
            else
            {
                // A small initial nudge passes the system drag threshold so the source starts a real drag.
                int dx = to.Point.X - from.Point.X, dy = to.Point.Y - from.Point.Y;
                desk.Input.MoveTo(from.Point.X + Math.Sign(dx) * Math.Min(6, Math.Abs(dx)), from.Point.Y + Math.Sign(dy) * Math.Min(6, Math.Abs(dy)));
                Thread.Sleep(40);
                desk.Input.GlideTo(to.Point.X, to.Point.Y, duration, c.Ct);
            }
            Thread.Sleep(120);
        }
        finally { desk.Input.ButtonUp(button); }
        if (before != null)
        {
            try
            {
                // Some canvases paint their first stroke only after initializing a rendering surface.
                foreach (int delay in new[] { 80, 120, 180 })
                {
                    Thread.Sleep(delay);
                    c.Ct.ThrowIfCancellationRequested();
                    using var after = ScreenCap.Capture(strokeArea);
                    long changed = ScreenCap.CountChanged(before, after);
                    if (changed > 0) { c.PixelEffect = $"{changed} pixels changed along the drag"; break; }
                }
            }
            catch (ToolError) { }
            finally { before.Dispose(); }
        }
        return path != null
            ? $"dragged along {path.Count} points from ({path[0].X},{path[0].Y}) to ({path[^1].X},{path[^1].Y})"
            : $"dragged {from.Desc} ({from.Point.X},{from.Point.Y}) → {to.Desc} ({to.Point.X},{to.Point.Y})";
    });

    // ---- element -----------------------------------------------------------

    private static ToolResult Element(ToolCtx c)
    {
        var desk = c.Desk;
        string action = c.Need("action");
        if (action is "text" or "info" or "selection")
        {
            var t = desk.Resolve(c.Need("target"), null, null, null, c.Str("window"), needPoint: false);
            var n = t.Node ?? throw new ToolError($"element(action={action}) needs an accessibility element (ref or name), not an OCR hit or a point.");
            var owner = desk.Wins.Info(n.Hwnd);
            desk.Cfg.CheckApp(owner.Process, owner.Title);
            if (action == "selection")
            {
                var selected = Txt.Visible(desk.Uia.Selection(n, Math.Clamp(c.Int("max_chars", 8000), 100, 100_000)));
                var rs = ToolResult.Of(selected.Length == 0 ? "nothing is selected\n" : $"selected text of {n.Describe(40, 0)}:\n{selected}\n");
                var warning = desk.Guard.ScanForInjection(selected);
                if (warning != null) rs.Text.Append(warning).Append('\n');
                return rs;
            }
            if (action == "text")
            {
                int max = Math.Clamp(c.Int("max_chars", 8000), 100, 100_000);
                var text = Txt.Visible(desk.Uia.ReadText(n, max + 1));
                var r = ToolResult.Of($"text of {n.Describe(40, 0)}:\n{(text.Length > max ? text[..max] + $"\n… (truncated at {max} chars)" : text)}\n");
                var warn = desk.Guard.ScanForInjection(text);
                if (warn != null) r.Text.Append(warn).Append('\n');
                return r;
            }
            var sb = new System.Text.StringBuilder();
            sb.Append(n.Describe(200, 200)).Append('\n');
            sb.Append($"bounds: {n.Bounds.X},{n.Bounds.Y} {n.Bounds.Width}x{n.Bounds.Height} (screen px)\n");
            sb.Append($"actions: {desk.Uia.SupportedActions(n)}\n");
            if (n.AutoId.Length > 0) sb.Append($"automation id: #{n.AutoId}\n");
            if (n.Class.Length > 0) sb.Append($"class: {n.Class}\n");
            sb.Append($"window: {owner.Describe()}\n");
            var path = new List<string>();
            for (var p = n.Parent; p != null && path.Count < 6; p = p.Parent) path.Add(p.RoleName + (p.Name.Length > 0 ? " " + Txt.Q(p.Name, 24) : ""));
            if (path.Count > 0) sb.Append("inside: ").Append(string.Join(" < ", path)).Append('\n');
            if (n.Children.Count > 0) sb.Append($"children: {n.Children.Count}\n");
            return ToolResult.Of(sb.ToString());
        }

        return Kit.Act(c, () =>
        {
            var t = desk.Resolve(c.Need("target"), null, null, null, c.Str("window"), needPoint: false);
            Kit.ObserveTarget(c, t.Hwnd);
            var n = t.Node ?? throw new ToolError($"element(action={action}) needs an accessibility element (ref or name). For OCR hits and points use click.");
            var owner = desk.Wins.Info(n.Hwnd);
            desk.Cfg.CheckApp(owner.Process, owner.Title);
            desk.RequireInputAllowed(owner, accessibility: true);
            Kit.ConfirmApp(c, n.Hwnd, $"{action} {t.Desc}");
            if (action == "invoke" && LooksLikeClose(n)) Kit.GuardForeign(c, owner, "close (through its close button)");
            desk.Guard.Overlay?.Activity("element", t.Label);
            if (!n.Enabled && action is not ("focus" or "scroll_into_view")) throw new ToolError($"{t.Desc} is disabled, so {action} would do nothing. Something else must happen first (fill a required field, select an item…).");
            switch (action)
            {
                case "invoke":
                    bool returned = desk.Uia.Invoke(n);
                    return WithNote(t, $"invoked {t.Desc}{(returned ? "" : " (the app is now busy — probably showing a modal dialog)")}");
                case "toggle": desk.Uia.Toggle(n); return WithNote(t, $"toggled {t.Desc}");
                case "expand": desk.Uia.Expand(n, true); return WithNote(t, $"expanded {t.Desc}");
                case "collapse": desk.Uia.Expand(n, false); return WithNote(t, $"collapsed {t.Desc}");
                case "select": desk.Uia.Select(n); return WithNote(t, $"selected {t.Desc}");
                case "set_value": { string via = desk.Uia.SetValue(n, c.Need("value")); return WithNote(t, $"set {t.Desc} to {Txt.Q(c.Need("value"), 40)} ✓verified ({via})"); }
                case "focus": desk.Uia.SetFocus(n); return WithNote(t, $"focused {t.Desc}");
                case "select_text": desk.Uia.SelectText(n, c.Need("value")); return WithNote(t, $"selected {c.Need("value").Length} characters in {t.Desc}");
                case "scroll_into_view": desk.Uia.ScrollIntoView(n); return WithNote(t, $"scrolled {t.Desc} into view");
                default: throw new ToolError($"Unknown action \"{action}\". Use invoke, toggle, expand, collapse, select, set_value, focus, scroll_into_view, select_text, selection, text or info.");
            }
        });
    }
}
