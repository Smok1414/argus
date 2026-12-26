using System.Diagnostics;
using System.Text;
using Interop.UIAutomationClient;

namespace Argus.Core;

/// <summary>One element of a UI snapshot. Plain data plus the live COM element for acting on it later.</summary>
public sealed class UiNode
{
    public int Role;
    public string Name = "", Value = "", AutoId = "", Class = "", Accel = "", Key = "";
    public Rectangle Bounds;
    public bool Enabled = true, Focused, Offscreen, Password, Focusable, Selected, ReadOnly;
    public int Toggle = -1, Expand = -1;
    /// <summary>For a vertically scrollable container: percent of its content in view, and how far down (-1 = unknown).</summary>
    public double ViewShows = 100, ScrolledTo = -1;
    public bool PartView => ViewShows is > 0 and < 99.5;
    /// <summary>Rows the control says it has, rendered or not (-1 = it does not say).</summary>
    public int RowTotal = -1;
    public bool HasUnseenRows => RowTotal > Children.Count(c => c.Role is Roles.DataItem or Roles.ListItem or Roles.TreeItem);
    public bool CanInvoke, CanValue, CanToggle, CanExpand, CanSelect, CanText, CanScroll, CanRange;
    public List<UiNode> Children = [];
    public UiNode? Parent;
    public IUIAutomationElement? El;
    public IntPtr Hwnd;       // owning top-level window
    public int Ref;           // assigned lazily, the first time the node is shown to the model
    public int Lines;         // number of rendered lines in this subtree (computed by the renderer)

    public string RoleName => Roles.Name(Role);
    public bool HasAction => CanInvoke || CanToggle || CanExpand || CanSelect || (CanValue && !ReadOnly) || CanRange;
    public bool Interactive => Roles.IsInteractive(Role) || ((Role is Roles.Custom or Roles.Pane or Roles.Group or Roles.Image or Roles.Text) && (CanInvoke || CanToggle || CanSelect || CanExpand));
    public Point Center => new(Bounds.X + Bounds.Width / 2, Bounds.Y + Bounds.Height / 2);

    public string States()
    {
        var s = new List<string>(4);
        if (Focused) s.Add("focused");
        if (!Enabled) s.Add("disabled");
        if (Toggle == 1) s.Add("checked"); else if (Toggle == 0 && Role is Roles.CheckBox or Roles.RadioButton) s.Add("unchecked"); else if (Toggle == 2) s.Add("mixed");
        if (Toggle == 1 && Role is Roles.Button) { /* toggle button already reported as checked */ }
        if (Expand == 1) s.Add("expanded"); else if (Expand == 0) s.Add("collapsed");
        if (Selected) s.Add("selected");
        if (Password) s.Add("password");
        if (ReadOnly && Role is Roles.Edit) s.Add("readonly");
        if (Offscreen) s.Add("offscreen");
        return s.Count == 0 ? "" : " [" + string.Join(" ", s) + "]";
    }

    /// <summary>The single-line form used everywhere (trees, deltas, find results, errors).</summary>
    public string Describe(int nameMax = 80, int valueMax = 60)
    {
        var sb = new StringBuilder(64);
        sb.Append('e').Append(Ref).Append(' ').Append(RoleName);
        if (Name.Length > 0) sb.Append(' ').Append(Txt.Q(Name, nameMax));
        if (Value.Length > 0 && !Password && Value != Name && (Role != Roles.Hyperlink || valueMax > 100))
        {
            sb.Append(" =").Append(Txt.Q(Txt.Mid(Value, valueMax), valueMax + 2));
            if (Value.Length > valueMax) sb.Append($"({Value.Length} chars)");
        }
        sb.Append(States());
        // A virtualized list has no rows to count below the view: say how much of it this is.
        if (PartView)
        {
            sb.Append(FormattableString.Invariant($" (view shows {Math.Max(1, ViewShows):0}% of its content"));
            if (ScrolledTo >= 0) sb.Append(FormattableString.Invariant($", scrolled {ScrolledTo:0}% down"));
            if (HasUnseenRows) sb.Append($", {RowTotal} rows in total");
            sb.Append(')');
        }
        else if (HasUnseenRows && Role is Roles.List or Roles.DataGrid or Roles.Table) sb.Append($" ({RowTotal} rows in total)");
        if (Accel.Length > 0) sb.Append(" {").Append(Txt.Clip(Accel, 16)).Append('}');
        return sb.ToString();
    }
}

public static class Roles
{
    public const int Button = 50000, Calendar = 50001, CheckBox = 50002, ComboBox = 50003, Edit = 50004, Hyperlink = 50005, Image = 50006,
        ListItem = 50007, List = 50008, Menu = 50009, MenuBar = 50010, MenuItem = 50011, ProgressBar = 50012, RadioButton = 50013, ScrollBar = 50014,
        Slider = 50015, Spinner = 50016, StatusBar = 50017, Tab = 50018, TabItem = 50019, Text = 50020, ToolBar = 50021, ToolTip = 50022, Tree = 50023,
        TreeItem = 50024, Custom = 50025, Group = 50026, Thumb = 50027, DataGrid = 50028, DataItem = 50029, Document = 50030, SplitButton = 50031,
        Window = 50032, Pane = 50033, Header = 50034, HeaderItem = 50035, Table = 50036, TitleBar = 50037, Separator = 50038, SemanticZoom = 50039, AppBar = 50040;

    private static readonly string[] Names =
    [
        "button", "calendar", "checkbox", "combobox", "edit", "link", "image", "listitem", "list", "menu", "menubar", "menuitem", "progressbar",
        "radio", "scrollbar", "slider", "spinner", "statusbar", "tab", "tabitem", "text", "toolbar", "tooltip", "tree", "treeitem", "custom", "group",
        "thumb", "datagrid", "dataitem", "document", "splitbutton", "window", "pane", "header", "headeritem", "table", "titlebar", "separator", "semanticzoom", "appbar",
    ];

    public static string Name(int role) => role is >= 50000 and <= 50040 ? Names[role - 50000] : "element";

    public static int FromName(string name)
    {
        name = name.ToLowerInvariant();
        if (name is "hyperlink") return Hyperlink;
        if (name is "radiobutton") return RadioButton;
        if (name is "textbox" or "input" or "field") return Edit;
        if (name is "dropdown" or "select") return ComboBox;
        int i = Array.IndexOf(Names, name);
        return i < 0 ? -1 : 50000 + i;
    }

    public static bool IsInteractive(int r) => r is Button or CheckBox or ComboBox or Edit or Hyperlink or ListItem or MenuItem or RadioButton
        or Slider or Spinner or TabItem or TreeItem or SplitButton or DataItem or HeaderItem;

    public static bool IsStructural(int r) => r is List or Tree or Menu or MenuBar or ToolBar or Tab or Table or DataGrid or StatusBar or Document or Group or Window or Header or AppBar or Calendar;
}

public sealed class UiTree
{
    public required WinInfo Win;
    public required UiNode Root;
    public List<UiNode> All = [];
    public long TookMs;
    public bool Partial;
    public Dictionary<string, UiNode> ByKey = [];
}

public sealed class RenderOptions
{
    public int MaxLines = 160;
    /// <summary>"all" = controls + static text; "interactive" = controls only.</summary>
    public bool IncludeText = true;
    public string? Filter;
    public int SiblingCap = 40;
    /// <summary>A subtree to leave out (rendered separately with its own budget).</summary>
    public UiNode? Skip;
}

/// <summary>
/// UI Automation access. The whole point of this class: fetch an entire window's tree in ONE cross-process
/// call (cache request), turn it into a compact text form with stable refs, and act on elements semantically.
/// </summary>
public sealed class Uia
{
    private readonly IUIAutomation _auto;
    private readonly IUIAutomationCacheRequest _treeReq, _treeReqAll, _oneReq, _childReq;
    private readonly Dictionary<string, int> _refByKey = [];
    private readonly Dictionary<int, UiNode> _nodeByRef = [];
    private int _nextRef = 1;
    private readonly object _gate = new();
    private readonly int _timeoutMs;

    private static readonly int[] Props =
    [
        30000, 30001, 30003, 30005, 30006, 30008, 30009, 30010, 30011, 30012, 30019, 30022,
        30031, 30043, 30041, 30028, 30036, 30040, 30034, 30033,
        30045, 30046, 30086, 30070, 30079, 30055, 30056, 30058, 30030, 30062,
    ];

    public Uia(int timeoutMs)
    {
        _timeoutMs = timeoutMs;
        _auto = new CUIAutomation8();
        try
        {
            // A hung provider must fail fast instead of freezing the server.
            if (_auto is IUIAutomation2 a2) { a2.ConnectionTimeout = 2000; a2.TransactionTimeout = (uint)Math.Max(2000, timeoutMs); }
        }
        catch { }
        IUIAutomationCacheRequest Make(TreeScope scope, IUIAutomationCondition filter)
        {
            var r = _auto.CreateCacheRequest();
            foreach (var p in Props) r.AddProperty(p);
            r.TreeScope = scope;
            r.TreeFilter = filter;
            r.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;
            return r;
        }
        var onscreen = _auto.CreateAndCondition(_auto.ControlViewCondition, _auto.CreatePropertyCondition(30022, false));
        _treeReq = Make(TreeScope.TreeScope_Subtree, onscreen);
        _treeReqAll = Make(TreeScope.TreeScope_Subtree, _auto.ControlViewCondition);
        _oneReq = Make(TreeScope.TreeScope_Element, _auto.ControlViewCondition);
        _childReq = Make(TreeScope.TreeScope_Element | TreeScope.TreeScope_Children, onscreen);
    }

    // ---- snapshot ----------------------------------------------------------

    /// <summary>Snapshot one window. Bounded by a timeout: a frozen app yields a clear error, never a hang.</summary>
    public UiTree Snapshot(WinInfo win, bool includeOffscreen = false, int? timeoutMs = null)
    {
        if (win.Hung) throw new ToolError($"Window {win.Ref} {Txt.Q(win.Title, 50)} is not responding (hung). Wait, or use screenshot to look at it, or close it with window(action=close).");
        var sw = Stopwatch.StartNew();
        int budget = timeoutMs ?? _timeoutMs;
        var task = Task.Run(() => Build(win, includeOffscreen, budget));
        if (!task.Wait(budget + 1500))
            throw new ToolError($"The UI tree of {win.Ref} {Txt.Q(win.Title, 50)} did not respond within {budget} ms (app busy or tree enormous). Use screenshot / see(mode=ocr), or wait and retry.");
        var tree = task.GetAwaiter().GetResult();
        tree.TookMs = sw.ElapsedMilliseconds;
        return tree;
    }

    private UiTree Build(WinInfo win, bool includeOffscreen, int budgetMs)
    {
        UiNode? root = null;
        var sw = Stopwatch.StartNew();
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var all = new List<UiNode>(256);
            bool partial = false;
            try
            {
                var el = _auto.ElementFromHandleBuildCache(win.Hwnd, includeOffscreen ? _treeReqAll : _treeReq);
                if (el == null) throw new ToolError($"Window {win.Ref} exposes no accessibility tree. Use screenshot / see(mode=ocr) and coordinates.");
                root = Convert(el, null, win.Hwnd, all, 0);
            }
            catch (ToolError) { throw; }
            catch (Exception ex)
            {
                // Some providers fail whole-subtree caching (very large or misbehaving trees): walk level by level instead.
                Log.Debug($"subtree cache failed for {win.Process}: {ex.Message}; falling back to level walk");
                all.Clear();
                root = WalkLevels(win, all, sw, budgetMs, out partial);
            }
            // Chromium/Electron build their web accessibility tree lazily, on the first UIA query. Give it a moment.
            bool chromium = win.Class.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) || win.Class.StartsWith("Mozilla", StringComparison.Ordinal);
            if (chromium && attempt < 3 && sw.ElapsedMilliseconds < budgetMs - 600 && !all.Any(n => n.Role == Roles.Document && n.Children.Count > 0))
            {
                WakeChromium(win.Hwnd);
                Thread.Sleep(350);
                continue;
            }
            var tree = new UiTree { Win = win, Root = root, All = all, Partial = partial };
            foreach (var n in all) if (n.Key.Length > 0) tree.ByKey.TryAdd(n.Key, n);
            return tree;
        }
        throw new InvalidOperationException("unreachable");
    }

    private void WakeChromium(IntPtr top)
    {
        Native.EnumChildWindows(top, (h, _) =>
        {
            if (Native.ClassName(h) == "Chrome_RenderWidgetHostHWND")
            {
                try { _auto.ElementFromHandleBuildCache(h, _oneReq); } catch { }
                Native.SendMessageTimeoutW(h, Native.WM_GETOBJECT, IntPtr.Zero, new IntPtr(1), Native.SMTO_ABORTIFHUNG, 200, out _);
            }
            return true;
        }, IntPtr.Zero);
    }

    private UiNode WalkLevels(WinInfo win, List<UiNode> all, Stopwatch sw, int budgetMs, out bool partial)
    {
        partial = false;
        var rootEl = _auto.ElementFromHandleBuildCache(win.Hwnd, _childReq)
            ?? throw new ToolError($"Window {win.Ref} exposes no accessibility tree. Use screenshot / see(mode=ocr) and coordinates.");
        var root = ConvertShallow(rootEl, null, win.Hwnd);
        all.Add(root);
        var queue = new Queue<(UiNode node, IUIAutomationElement el, int depth)>();
        queue.Enqueue((root, rootEl, 0));
        while (queue.Count > 0)
        {
            if (all.Count > 4000 || sw.ElapsedMilliseconds > budgetMs) { partial = true; break; }
            var (node, el, depth) = queue.Dequeue();
            IUIAutomationElementArray? kids = null;
            try { kids = el.GetCachedChildren(); } catch { }
            if (kids == null) continue;
            int n = kids.Length;
            for (int i = 0; i < n; i++)
            {
                IUIAutomationElement? kidEl = null;
                try { kidEl = kids.GetElement(i).BuildUpdatedCache(_childReq); } catch { }
                if (kidEl == null) continue;
                var kid = ConvertShallow(kidEl, node, win.Hwnd);
                node.Children.Add(kid);
                all.Add(kid);
                if (depth < 40) queue.Enqueue((kid, kidEl, depth + 1));
            }
        }
        // BFS order is fine for lookups, but the renderer and delta want document order.
        all.Clear();
        void Dfs(UiNode n) { all.Add(n); foreach (var c in n.Children) Dfs(c); }
        Dfs(root);
        return root;
    }

    private UiNode Convert(IUIAutomationElement el, UiNode? parent, IntPtr hwnd, List<UiNode> all, int depth)
    {
        var node = ConvertShallow(el, parent, hwnd);
        all.Add(node);
        if (depth > 60) return node;
        IUIAutomationElementArray? kids = null;
        try { kids = el.GetCachedChildren(); } catch { }
        if (kids != null)
        {
            int n = kids.Length;
            node.Children.Capacity = n;
            for (int i = 0; i < n; i++)
            {
                IUIAutomationElement? k = null;
                try { k = kids.GetElement(i); } catch { }
                if (k != null) node.Children.Add(Convert(k, node, hwnd, all, depth + 1));
            }
        }
        return node;
    }

    private static T Get<T>(IUIAutomationElement el, int prop, T fallback)
    {
        try { return el.GetCachedPropertyValue(prop) is T v ? v : fallback; }
        catch { return fallback; }
    }

    private static UiNode ConvertShallow(IUIAutomationElement el, UiNode? parent, IntPtr hwnd)
    {
        var n = new UiNode { El = el, Parent = parent, Hwnd = hwnd };
        try { n.Role = el.CachedControlType; } catch { }
        try { n.Name = el.CachedName ?? ""; } catch { }
        try { var r = el.CachedBoundingRectangle; n.Bounds = Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom); } catch { }
        try { n.Enabled = el.CachedIsEnabled != 0; } catch { }
        try { n.Focused = el.CachedHasKeyboardFocus != 0; } catch { }
        try { n.Focusable = el.CachedIsKeyboardFocusable != 0; } catch { }
        try { n.Offscreen = el.CachedIsOffscreen != 0; } catch { }
        try { n.Password = el.CachedIsPassword != 0; } catch { }
        try { n.AutoId = el.CachedAutomationId ?? ""; } catch { }
        try { n.Class = el.CachedClassName ?? ""; } catch { }
        try { n.Accel = el.CachedAcceleratorKey ?? ""; } catch { }
        n.CanInvoke = Get(el, 30031, false);
        n.CanValue = Get(el, 30043, false);
        n.CanToggle = Get(el, 30041, false);
        n.CanExpand = Get(el, 30028, false);
        n.CanSelect = Get(el, 30036, false);
        n.CanText = Get(el, 30040, false);
        n.CanScroll = Get(el, 30034, false);
        n.CanRange = Get(el, 30033, false);
        if (n.CanScroll && Get(el, 30058, false)) { n.ViewShows = Get(el, 30056, 100.0); n.ScrolledTo = Get(el, 30055, -1.0); }
        if (Get(el, 30030, false)) n.RowTotal = Get(el, 30062, -1);
        if (n.CanValue) { n.Value = Get(el, 30045, ""); n.ReadOnly = Get(el, 30046, false); }
        if (n.CanToggle) n.Toggle = Get(el, 30086, 0);
        if (n.CanExpand) { int e = Get(el, 30070, 3); n.Expand = e is 0 or 1 ? e : -1; }
        if (n.CanSelect) n.Selected = Get(el, 30079, false);
        if (n.Password) n.Value = "";
        try
        {
            if (el.GetCachedPropertyValue(30000) is int[] rid && rid.Length > 0) n.Key = string.Join('.', rid);
        }
        catch { }
        if (n.Key.Length == 0)
        {
            // No runtime id: derive a positional identity so refs and deltas still work.
            n.Key = $"{parent?.Key}/{n.Role}:{n.AutoId}:{n.Name.GetHashCode():x}:{parent?.Children.Count ?? 0}";
        }
        else n.Key = hwnd.ToInt64().ToString("x") + ":" + n.Key;
        return n;
    }

    /// <summary>Text of editable/document controls that expose TextPattern but no ValuePattern (modern Notepad, Word, terminals).</summary>
    public void FillTextValues(UiTree tree, int maxNodes = 4, int maxChars = 400)
    {
        int done = 0;
        foreach (var n in tree.All)
        {
            if (done >= maxNodes) break;
            if (n.Value.Length > 0 || !n.CanText || n.Password || n.El == null) continue;
            if (n.Role is not (Roles.Edit or Roles.Document)) continue;
            if (n.Role == Roles.Document && n.Children.Count > 3) continue; // a web page: its content is in the tree already
            done++;
            try
            {
                if (n.El.GetCurrentPattern(10014) is IUIAutomationTextPattern tp)
                    n.Value = (tp.DocumentRange.GetText(maxChars + 1) ?? "").TrimEnd('\r', '\n');
            }
            catch { }
        }
    }

    // ---- refs --------------------------------------------------------------

    public int RefFor(UiNode node)
    {
        lock (_gate)
        {
            if (!_refByKey.TryGetValue(node.Key, out int r))
            {
                r = _nextRef++;
                _refByKey[node.Key] = r;
                if (_refByKey.Count > 8000) Prune();
            }
            node.Ref = r;
            _nodeByRef[r] = node;
            return r;
        }
    }

    private void Prune()
    {
        var dead = _nodeByRef.Where(kv => !Native.IsWindow(kv.Value.Hwnd)).Select(kv => kv.Key).ToHashSet();
        if (dead.Count < 2000) foreach (var r in _nodeByRef.Keys.OrderBy(k => k).Take(3000)) dead.Add(r);
        foreach (var r in dead) { if (_nodeByRef.Remove(r, out var n)) _refByKey.Remove(n.Key); }
    }

    public UiNode? NodeByRef(int r) { lock (_gate) return _nodeByRef.GetValueOrDefault(r); }

    public static bool TryParseRef(string s, out int r)
    {
        r = 0;
        s = s.Trim();
        if (s.Length > 1 && (s[0] is 'e' or 'E')) return int.TryParse(s.AsSpan(1), out r) && r > 0;
        return false;
    }

    /// <summary>Re-read live geometry and liveness of a previously seen element. Null when the element is gone.</summary>
    public Rectangle? LiveBounds(UiNode n)
    {
        if (n.El == null) return null;
        try
        {
            var r = n.El.CurrentBoundingRectangle;
            return Rectangle.FromLTRB(r.left, r.top, r.right, r.bottom);
        }
        catch { return null; }
    }

    // ---- rendering ---------------------------------------------------------

    private enum Show { Skip, Elide, Line }

    private static Show Classify(UiNode n, RenderOptions o)
    {
        if (o.Skip != null && ReferenceEquals(n, o.Skip)) return Show.Skip;
        int r = n.Role;
        if (r is Roles.ScrollBar or Roles.Thumb or Roles.Separator or Roles.TitleBar) return Show.Skip;
        if (r == Roles.MenuBar && n.AutoId == "SystemMenuBar") return Show.Skip;
        if (n.Interactive || n.Focused)
        {
            if (n.Bounds.Width <= 0 && !n.Focused && n.Children.Count == 0) return Show.Skip;
            // link "X" > button "X": one target, one line.
            var ip = n.Parent;
            if (!n.Focused && ip != null && ip.Interactive && n.Name.Length > 0 && ip.Name == n.Name) return Show.Elide;
            return Show.Line;
        }
        if (r is Roles.Text or Roles.ToolTip)
        {
            if (!o.IncludeText || string.IsNullOrWhiteSpace(n.Name)) return Show.Elide;
            // A label that merely repeats its control's name is noise.
            var p = n.Parent;
            if (p != null && p.Name.Length > 0 && (p.Interactive || p.Role is Roles.Text) && p.Name.Contains(n.Name, StringComparison.Ordinal)) return Show.Skip;
            return Show.Line;
        }
        if (r == Roles.Image)
        {
            if (!o.IncludeText || n.Name.Length == 0 || n.Children.Count > 0) return Show.Elide;
            for (var a = n.Parent; a != null; a = a.Parent) if (a.Interactive && a.Name.Length > 0) return Show.Skip; // decoration inside a named control
            return Show.Line;
        }
        if (r == Roles.ProgressBar) return Show.Line;
        if (r == Roles.Document) return Show.Line;
        if (Roles.IsStructural(r)) return n.Name.Length > 0 || r is Roles.List or Roles.Tree or Roles.Table or Roles.DataGrid or Roles.Menu or Roles.Tab ? Show.Line : Show.Elide;
        return Show.Elide;
    }

    private static int Count(UiNode n, RenderOptions o, Dictionary<UiNode, Show> memo)
    {
        var s = Classify(n, o);
        if (s == Show.Skip) { memo[n] = s; n.Lines = 0; return 0; }
        int kids = 0;
        foreach (var c in n.Children) kids += Count(c, o, memo);
        // A structural container with nothing inside is not worth a line.
        if (s == Show.Line && kids == 0 && !n.Interactive && !n.Focused && Roles.IsStructural(n.Role) && n.Role != Roles.Document) s = Show.Elide;
        // An unnamed wrapper around a single thing: show the thing.
        if (s == Show.Line && kids <= 1 && n.Name.Length == 0 && Roles.IsStructural(n.Role) && !n.Focused && !n.PartView && n.Role != Roles.Document) s = Show.Elide;
        // An unnamed scrolling container still gets its line when only part of it is in view.
        if (s == Show.Elide && kids > 0 && n.PartView && (Roles.IsStructural(n.Role) || n.Role is Roles.Pane or Roles.Custom)) s = Show.Line;
        // A text node that wraps real controls is a layout artefact (common on the web): show the controls.
        if (s == Show.Line && kids > 0 && n.Role == Roles.Text && !n.Interactive && !n.Focused) s = Show.Elide;
        memo[n] = s;
        n.Lines = kids + (s == Show.Line ? 1 : 0);
        return n.Lines;
    }

    /// <summary>Render a subtree as indented lines. Returns the number of lines that did not fit.</summary>
    public string Render(UiNode root, RenderOptions o, out int hidden)
    {
        var memo = new Dictionary<UiNode, Show>();
        Count(root, o, memo);
        var sb = new StringBuilder(4096);
        int lines = 0, hid = 0;

        void Emit(UiNode n, int depth)
        {
            var s = memo.GetValueOrDefault(n, Show.Skip);
            if (s == Show.Skip) return;
            int childDepth = depth;
            if (s == Show.Line)
            {
                if (lines >= o.MaxLines) { hid += n.Lines; return; }
                RefFor(n);
                sb.Append(' ', Math.Min(depth, 10)).Append(n.Describe()).Append('\n');
                lines++;
                childDepth = depth + 1;
            }
            int shown = 0;
            for (int i = 0; i < n.Children.Count; i++)
            {
                var c = n.Children[i];
                if (c.Lines == 0) continue;
                if (s == Show.Line && shown >= o.SiblingCap)
                {
                    int rest = 0, restLines = 0;
                    for (int j = i; j < n.Children.Count; j++) if (n.Children[j].Lines > 0) { rest++; restLines += n.Children[j].Lines; }
                    sb.Append(' ', Math.Min(childDepth, 10)).Append($"… +{rest} more children of e{n.Ref} — see(scope=\"e{n.Ref}\") or find(query)\n");
                    lines++; hid += restLines;
                    break;
                }
                if (lines >= o.MaxLines) { hid += c.Lines; continue; }
                Emit(c, childDepth);
                shown++;
            }
        }
        Emit(root, 0);
        hidden = hid;
        return sb.ToString();
    }

    public static bool IsSignificant(UiNode n) =>
        n.Role is not (Roles.ScrollBar or Roles.Thumb or Roles.Separator or Roles.TitleBar)
        && (n.Interactive || n.Role == Roles.Document || ((n.Role is Roles.Text or Roles.Image or Roles.ProgressBar || Roles.IsStructural(n.Role)) && n.Name.Length > 0));

    // ---- search ------------------------------------------------------------

    public sealed record Match(UiNode Node, int Score);

    /// <summary>
    /// Rank elements against a query. Grammar: [role:]text — e.g. "Save", "button:Save", "edit:", "#automationId".
    /// </summary>
    public static List<Match> Search(UiTree tree, string query, UiNode? scope = null)
    {
        query = query.Trim();
        int role = -1;
        int colon = query.IndexOf(':');
        if (colon > 0 && colon < 14)
        {
            int r = Roles.FromName(query[..colon].Trim());
            if (r > 0) { role = r; query = query[(colon + 1)..].Trim(); }
        }
        bool byId = query.StartsWith('#');
        if (byId) query = query[1..];
        var results = new List<Match>();
        IEnumerable<UiNode> pool = scope == null ? tree.All : Descendants(scope);
        foreach (var n in pool)
        {
            if (role > 0 && n.Role != role) continue;
            if (n.Role is Roles.ScrollBar or Roles.Thumb or Roles.TitleBar) continue;
            int score = 0;
            if (query.Length == 0) score = role > 0 ? 50 : 0;
            else if (byId) score = n.AutoId.Equals(query, StringComparison.OrdinalIgnoreCase) ? 100 : 0;
            else
            {
                var name = n.Name;
                if (name.Equals(query, StringComparison.OrdinalIgnoreCase)) score = 100;
                else if (n.AutoId.Equals(query, StringComparison.OrdinalIgnoreCase)) score = 90;
                else if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) score = 70;
                else
                {
                    int idx = name.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (idx > 0) score = !char.IsLetterOrDigit(name[idx - 1]) ? 60 : 50;
                    else if (n.Value.Length > 0 && !n.Password && n.Value.Contains(query, StringComparison.OrdinalIgnoreCase)) score = 30;
                    else if (n.Accel.Length > 0 && n.Accel.Equals(query, StringComparison.OrdinalIgnoreCase)) score = 30;
                }
            }
            if (score == 0) continue;
            if (n.Interactive) score += 6;
            else if (n.Role == Roles.Text) score -= 2;
            if (!n.Enabled) score -= 3;
            if (n.Offscreen || n.Bounds.Width <= 0) score -= 4;
            results.Add(new Match(n, score));
        }
        // A static label inside a matching control is the same target; keep the control.
        var set = results.Select(m => m.Node).ToHashSet();
        results.RemoveAll(m => !m.Node.Interactive && m.Node.Parent != null && set.Contains(m.Node.Parent) && m.Node.Parent.Interactive);
        // …and a wrapper whose only match is its own interactive child is the same target too.
        results.RemoveAll(m => !m.Node.Interactive && m.Node.Children.Any(c => c.Interactive && set.Contains(c) && c.Name == m.Node.Name));
        results.Sort((a, b) => b.Score.CompareTo(a.Score));
        return results;
    }

    private static IEnumerable<UiNode> Descendants(UiNode n)
    {
        yield return n;
        foreach (var c in n.Children) foreach (var d in Descendants(c)) yield return d;
    }

    // ---- element at point --------------------------------------------------

    /// <summary>What is under this screen point? Best effort, bounded to ~600 ms.</summary>
    public UiNode? ElementAt(int x, int y)
    {
        try
        {
            var task = Task.Run(() =>
            {
                var el = _auto.ElementFromPointBuildCache(new tagPOINT { x = x, y = y }, _oneReq);
                if (el == null) return null;
                var top = WinMgr.TopLevelAt(x, y);
                var n = ConvertShallow(el, null, top);
                // ConvertShallow derives the key from the runtime id; without a parent the fallback key would be useless.
                return n;
            });
            return task.Wait(600) ? task.Result : null;
        }
        catch { return null; }
    }

    /// <summary>The element that has keyboard focus right now, with its text if readable. Bounded to ~700 ms.</summary>
    public UiNode? FocusedElement(int maxChars = 4000)
    {
        try
        {
            var task = Task.Run(() =>
            {
                var el = _auto.GetFocusedElementBuildCache(_oneReq);
                if (el == null) return null;
                var n = ConvertShallow(el, null, Native.GetForegroundWindow());
                if (n.Value.Length == 0 && n.CanText && !n.Password)
                {
                    try { if (el.GetCurrentPattern(10014) is IUIAutomationTextPattern tp) n.Value = tp.DocumentRange.GetText(maxChars) ?? ""; } catch { }
                }
                return n;
            });
            return task.Wait(700) ? task.Result : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// The last <paramref name="n"/> characters before the caret in the focused field, or null when that cannot be read
    /// (no text support, a password field, a hung app). Used to check that typed text really arrived.
    /// </summary>
    public string? TextBeforeCaret(int n)
    {
        try
        {
            var task = Task.Run(() =>
            {
                var el = _auto.GetFocusedElement();
                if (el == null || el.CurrentIsPassword != 0) return null;
                if (el.GetCurrentPattern(10014) is IUIAutomationTextPattern tp)
                {
                    var sel = tp.GetSelection();
                    if (sel != null && sel.Length > 0)
                    {
                        var r = sel.GetElement(0).Clone();
                        r.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start, TextUnit.TextUnit_Character, -n);
                        return r.GetText(n + 1) ?? "";
                    }
                }
                if (el.GetCurrentPattern(10002) is IUIAutomationValuePattern vp)
                {
                    var v = vp.CurrentValue ?? "";
                    return v.Length > n ? v[^n..] : v; // no caret information: assume it is at the end
                }
                return (string?)null;
            });
            return task.Wait(700) ? task.Result : null;
        }
        catch { return null; }
    }

    /// <summary>The text currently selected inside an element.</summary>
    public string Selection(UiNode n, int maxChars)
    {
        if (n.Password) return "(password field: content is not readable)";
        var tp = Pattern<IUIAutomationTextPattern>(n, 10014, "text selection");
        try
        {
            var ranges = tp.GetSelection();
            var sb = new StringBuilder();
            for (int i = 0; ranges != null && i < ranges.Length && sb.Length < maxChars; i++) sb.Append(ranges.GetElement(i).GetText(maxChars - sb.Length));
            return sb.ToString();
        }
        catch (Exception ex) { throw Gone(n, ex); }
    }

    /// <summary>Select the first occurrence of a substring through accessibility, without the mouse.</summary>
    public void SelectText(UiNode n, string text)
    {
        if (n.Password) throw new ToolError("A password field's text cannot be selected.");
        var tp = Pattern<IUIAutomationTextPattern>(n, 10014, "text selection");
        try
        {
            var range = tp.DocumentRange.FindText(text, 0, 0) ?? throw new ToolError($"The text {Txt.Q(text, 60)} is not in this element (exact, case-sensitive).");
            range.Select();
        }
        catch (ToolError) { throw; }
        catch (Exception ex) { throw Gone(n, ex); }
    }

    // ---- patterns ----------------------------------------------------------

    private static T Pattern<T>(UiNode n, int patternId, string what) where T : class
    {
        if (n.El == null) throw new ToolError($"e{n.Ref} is no longer attached to a live element. Call see again.");
        try
        {
            if (n.El.GetCurrentPattern(patternId) is T p) return p;
        }
        catch (Exception ex) { throw Gone(n, ex); }
        throw new ToolError($"e{n.Ref} {n.RoleName} {Txt.Q(n.Name, 40)} does not support '{what}'. Use click/type on it instead, or element(action=info) to list what it supports.");
    }

    private static ToolError Gone(UiNode n, Exception ex) =>
        new($"e{n.Ref} {n.RoleName} {Txt.Q(n.Name, 40)} is gone or its app stopped answering ({ex.GetType().Name}). The UI changed — call see to get fresh refs.");

    /// <summary>Runs a UIA action that may block on a modal dialog; a timeout is treated as "done, UI is now busy/modal".</summary>
    private static bool RunBounded(UiNode n, Action act, int ms = 2500)
    {
        var t = Task.Run(act);
        try { return t.Wait(ms); }
        catch (AggregateException ae) { throw Gone(n, ae.InnerException ?? ae); }
    }

    public bool Invoke(UiNode n)
    {
        if (n.CanInvoke) { var p = Pattern<IUIAutomationInvokePattern>(n, 10000, "invoke"); return RunBounded(n, p.Invoke); }
        if (n.CanToggle) { var p = Pattern<IUIAutomationTogglePattern>(n, 10015, "toggle"); return RunBounded(n, p.Toggle); }
        if (n.CanSelect) { var p = Pattern<IUIAutomationSelectionItemPattern>(n, 10010, "select"); return RunBounded(n, p.Select); }
        if (n.CanExpand)
        {
            var p = Pattern<IUIAutomationExpandCollapsePattern>(n, 10005, "expand");
            return RunBounded(n, () => { if (p.CurrentExpandCollapseState == ExpandCollapseState.ExpandCollapseState_Collapsed) p.Expand(); else p.Collapse(); });
        }
        var legacy = Pattern<IUIAutomationLegacyIAccessiblePattern>(n, 10018, "invoke");
        return RunBounded(n, legacy.DoDefaultAction);
    }

    public void Toggle(UiNode n) { var p = Pattern<IUIAutomationTogglePattern>(n, 10015, "toggle"); RunBounded(n, p.Toggle); }
    public void Select(UiNode n) { var p = Pattern<IUIAutomationSelectionItemPattern>(n, 10010, "select"); RunBounded(n, p.Select); }
    public void Expand(UiNode n, bool expand)
    {
        var p = Pattern<IUIAutomationExpandCollapsePattern>(n, 10005, expand ? "expand" : "collapse");
        RunBounded(n, () => { if (expand) p.Expand(); else p.Collapse(); });
    }
    /// <summary>
    /// Set a value and prove it took. Providers differ: some accept SetValue and silently ignore it (web select boxes),
    /// so the result is read back, and list-like controls fall back to selecting the item with that name.
    /// Returns how it was done.
    /// </summary>
    public string SetValue(UiNode n, string value)
    {
        // Some controls (RichEdit) focus themselves inside SetValue and activate their window. Preserve the
        // foreground window around the call so a background write stays background.
        var fgBefore = Native.GetForegroundWindow();
        try { return SetValueCore(n, value); }
        finally
        {
            try
            {
                var fgNow = Native.GetForegroundWindow();
                static uint PidOf(IntPtr h) => h == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(h, out uint pid) != 0 ? pid : 0;
                uint targetPid = PidOf(n.Hwnd), beforePid = PidOf(fgBefore), nowPid = PidOf(fgNow);
                // The control may activate a child/top-owned window of its own process, not the snapshot's HWND.
                bool stoleToTarget = fgNow == n.Hwnd || (targetPid != 0 && nowPid == targetPid && beforePid != targetPid);
                if (fgBefore != IntPtr.Zero && fgBefore != fgNow && stoleToTarget && Native.IsWindow(fgBefore))
                {
                    Native.SetForegroundWindow(fgBefore);
                    Thread.Sleep(60);
                    if (Native.GetForegroundWindow() != fgBefore)
                    {
                        uint fgThread = Native.GetWindowThreadProcessId(fgNow, out _);
                        uint me = Native.GetCurrentThreadId();
                        bool attached = fgThread != 0 && fgThread != me && Native.AttachThreadInput(me, fgThread, true);
                        try { Native.BringWindowToTop(fgBefore); Native.SetForegroundWindow(fgBefore); }
                        finally { if (attached) Native.AttachThreadInput(me, fgThread, false); }
                    }
                }
            }
            catch { }
        }
    }

    private string SetValueCore(UiNode n, string value)
    {
        if (n.El == null) throw new ToolError($"e{n.Ref} is no longer attached to a live element. Call see again.");
        if (n.CanRange && !n.CanValue && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
        {
            var rp = Pattern<IUIAutomationRangeValuePattern>(n, 10003, "set_value");
            RunBounded(n, () => rp.SetValue(d));
            return "range value";
        }
        string? Read()
        {
            try { return n.El.GetCurrentPattern(10002) is IUIAutomationValuePattern vp ? vp.CurrentValue : null; } catch { return null; }
        }
        // Compare what a person would see: some controls report the value with a trailing NUL, CR or a format character.
        static string Visible(string? s) => new string((s ?? "").Where(ch => !char.IsControl(ch) && char.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.Format).ToArray()).TrimEnd();
        bool Took(string? now) => now != null && Visible(now) == Visible(value);
        string? firstError = null;
        if (n.CanValue && !n.ReadOnly)
        {
            try
            {
                var p = Pattern<IUIAutomationValuePattern>(n, 10002, "set_value");
                RunBounded(n, () => p.SetValue(value));
                // Some controls apply the value a little later: read back for a moment instead of once.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                do
                {
                    Thread.Sleep(40);
                    if (Took(Read())) return "value";
                } while (sw.ElapsedMilliseconds < 600);
            }
            catch (ToolError e) { firstError = e.Message; }
        }
        // Choose the item named like the value.
        try
        {
            IUIAutomationExpandCollapsePattern? ec = null;
            try { ec = n.El.GetCurrentPattern(10005) as IUIAutomationExpandCollapsePattern; } catch { }
            IUIAutomationElement? Item() => n.El.FindFirst(TreeScope.TreeScope_Descendants, _auto.CreatePropertyCondition(30005, value));
            var item = Item();
            bool expanded = false;
            if (item == null && ec != null) { RunBounded(n, ec.Expand, 1500); expanded = true; Thread.Sleep(200); item = Item(); }
            if (item != null && item.GetCurrentPattern(10010) is IUIAutomationSelectionItemPattern sel)
            {
                RunBounded(n, sel.Select, 1500);
                Thread.Sleep(80);
                if (expanded && ec != null) { try { RunBounded(n, ec.Collapse, 1000); } catch { } }
                var now = Read();
                if (now == null || Took(now)) return "selected item";
            }
            else if (expanded && ec != null) { try { RunBounded(n, ec.Collapse, 1000); } catch { } }
        }
        catch (ToolError) { throw; }
        catch (Exception) { /* fall through to the honest error below */ }
        var current = Read();
        if (Took(current)) return "value";
        throw new ToolError($"Could not set e{n.Ref} {n.RoleName} {Txt.Q(n.Name, 30)} to {Txt.Q(value, 40)}: it still reads {Txt.Q(current ?? "(unreadable)", 40)}. " +
            (firstError ?? "The control ignored the accessibility request.") + " Use click + type (or click the control and pick the option) instead.");
    }
    public void ScrollIntoView(UiNode n)
    {
        var p = Pattern<IUIAutomationScrollItemPattern>(n, 10017, "scroll_into_view");
        RunBounded(n, p.ScrollIntoView, 1500);
    }
    public bool TryScrollIntoView(UiNode n)
    {
        try { if (n.El?.GetCurrentPattern(10017) is IUIAutomationScrollItemPattern p) { RunBounded(n, p.ScrollIntoView, 1500); return true; } } catch { }
        return false;
    }
    public void SetFocus(UiNode n)
    {
        if (n.El == null) throw new ToolError($"e{n.Ref} is no longer attached to a live element. Call see again.");
        try { RunBounded(n, n.El.SetFocus, 1500); } catch (ToolError) { throw; } catch (Exception ex) { throw Gone(n, ex); }
    }

    /// <summary>Full text of an element: TextPattern → ValuePattern → concatenated descendant names.</summary>
    public string ReadText(UiNode n, int maxChars)
    {
        if (n.Password) return "(password field: content is not readable)";
        try
        {
            if (n.El?.GetCurrentPattern(10014) is IUIAutomationTextPattern tp)
            {
                var t = tp.DocumentRange.GetText(maxChars);
                if (!string.IsNullOrEmpty(t)) return t;
            }
        }
        catch { }
        try { if (n.El?.GetCurrentPattern(10002) is IUIAutomationValuePattern vp) { var v = vp.CurrentValue; if (!string.IsNullOrEmpty(v)) return v; } } catch { }
        var sb = new StringBuilder();
        string last = "";
        foreach (var d in Descendants(n))
        {
            if (sb.Length >= maxChars) break;
            if (d.Role is Roles.ScrollBar or Roles.Thumb or Roles.TitleBar) continue;
            var s = d.Name.Length > 0 ? d.Name : d.Value;
            if (s.Length == 0 || s == last || d.Children.Any(c => c.Name == s)) continue;
            if (d.Parent != null && d.Parent.Name.Contains(s, StringComparison.Ordinal) && d.Parent != n && d.Parent.Children.Count == 1) continue;
            sb.Append(s).Append('\n');
            last = s;
        }
        return sb.ToString();
    }

    public string SupportedActions(UiNode n)
    {
        var a = new List<string>();
        if (n.CanInvoke) a.Add("invoke");
        if (n.CanToggle) a.Add("toggle");
        if (n.CanExpand) a.Add("expand/collapse");
        if (n.CanSelect) a.Add("select");
        if (n.CanValue && !n.ReadOnly) a.Add("set_value");
        if (n.CanRange) a.Add("set_value(number)");
        if (n.CanText) a.Add("text");
        if (n.CanScroll) a.Add("scroll");
        if (n.Focusable) a.Add("focus");
        return a.Count == 0 ? "click only" : string.Join(", ", a);
    }
}
