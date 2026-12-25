using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Argus.Core;

namespace Argus.Safety;

/// <summary>
/// What the person at the computer sees while an agent drives it.
///
/// Three surfaces, all excluded from screen capture (the agent never reads its own overlay):
///  • the island, a black pill at the top centre of the screen: the agent's identity (colour and name), what it is
///    doing right now and for how long, and a Stop button (Resume when halted — accepted only from a physical click,
///    never from the agent's own synthetic input). While it asks for approval it opens into a card with Allow, Deny
///    and Stop;
///  • the target reticle: a rounded frame that closes in on the spot about to be clicked, with the element's name, and a
///    ripple when the click lands. The real system pointer is never covered or replaced;
///  • the agent pointer: an arrow in the agent's colour with its name, which glides to where the agent acts (like a
///    collaborator's cursor), shows a typing indicator while it types, and fades when it is idle. It is drawn, not
///    the system cursor: if Argus dies, nothing of it stays behind. Arrow art: Kenney's Cursor Pack (CC0), tinted.
///
/// States: working (spinning arc in the agent colour), thinking between steps (breathing dot), waiting for the user's approval (amber),
/// halted (red), hidden. Motion follows the Windows "show animations" setting: with it off everything is static.
/// Runs on the guard thread (it needs a message loop); the public methods are thread-safe.
/// </summary>
internal sealed class Overlay : IOverlay
{
    private enum Mode { Hidden, Working, Thinking, Waiting, Halted }

    private const int ThinkingVisibleMs = 25_000;
    private const int KeysVisibleMs = 1_600;
    private const int ElapsedAfterMs = 2_000;

    // The island is near-black with white type; teal belongs to the agent, amber asks the person, red is a halt.
    private static readonly Color Accent = Color.FromArgb(0x34, 0xd3, 0xbd);
    private static readonly Color Amber = Color.FromArgb(0xf5, 0xc7, 0x7a);
    private static readonly Color Red = Color.FromArgb(0xe5, 0x48, 0x4d);
    private static readonly Color StopFill = Color.FromArgb(0xe5, 0x48, 0x4d);
    private static readonly Color StopHover = Color.FromArgb(0xd6, 0x3c, 0x41);
    private static readonly Color Ink = Color.FromArgb(0x0b, 0x0b, 0x0b);
    private static readonly Color TextMain = Color.FromArgb(0xfa, 0xfa, 0xf8);
    private static readonly Color TextDim = Color.FromArgb(0xa1, 0xa1, 0xaa);

    private readonly string _stopKey, _quickStop;
    private readonly bool _showCapsule, _showReticle;
    private readonly bool _visibleToAgent = Environment.GetEnvironmentVariable("ARGUS_OVERLAY_CAPTURE") == "1";
    private readonly Func<Rectangle, bool> _wasPhysicalClick;
    private readonly Action _toggleHalt;
    private readonly Func<bool> _hooksActive;
    private readonly LayerWindow _capsule = new(clickThrough: false);
    private readonly LayerWindow _reticle = new(clickThrough: true);
    private readonly LayerWindow _pointer = new(clickThrough: true);
    private readonly bool _showPointer;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private readonly Strings _t = Strings.ForUser();
    private readonly float _s;
    private readonly Font _fName, _fSub, _fKey, _fBtn, _fTag;
    private readonly Graphics _measure;
    private readonly StringFormat _fmt;
    private readonly Dictionary<(Font, string), float> _measured = [];

    // Shared state, guarded by _gate.
    private readonly object _gate = new();
    private int _depth;
    private string _tool = "", _subject = "";
    private string[]? _keys;
    private long _keysUntil;
    private string? _waiting;
    private TaskCompletionSource<(bool ok, string why)>? _ask; // a pending on-island approval, completed by a physical click
    private bool _halted;
    private long _idleSince = -1;
    private long _stepAt, _waitingAt, _typingUntil;
    private long _stepAsideUntil;
    private Point _aim;
    private string? _aimLabel;
    private long _aimAt = -1, _clickAt = -1;
    private Rectangle _bodyShared, _buttonShared;
    private Color _agent = Accent;
    private string _agentName = "Argus";
    private Point _ptFrom, _ptTo, _ptAt;
    private long _ptMoveAt = -1, _ptActive = -1;

    // UI-thread state.
    private float _vis;
    private long _lastTick;
    private bool _capShown, _retShown;
    private Point _capPos;
    private Rectangle _bodyScreen, _buttonScreen, _allowScreen, _denyScreen, _stopScreen;
    private bool _hover, _hoverButton, _hoverAllow, _hoverDeny, _hoverStop;
    private Mode _shownMode;
    private float _wCur, _hCur, _btnCur; // the island's animated size and the animated width of its button
    private Bitmap? _capBmp, _retBmp, _ptBmp, _arrow;
    private Color _arrowColor;
    private Point _arrowTip;
    private bool _ptShown;
    private string _ptSig = "";
    private string _lastCapSig = "";
    private SessionSlots? _slots;
    private float _stack;      // current vertical offset of this island below the top edge (stacked sessions), in pixels
    private string _retSig = "";
    private int _ptVersion;
    private (int X, int Y, byte A, int V) _ptPushed = (int.MinValue, 0, 0, 0);
    private readonly List<(Point P, long T)> _trail = [];

    public bool Animations { get; }
    /// <summary>How long an action should wait after <see cref="Aim"/> so the person sees the target before the click.</summary>
    public int AimLeadMs => Animations ? 120 : 70; // reduced motion still gets a (static) look at the target

    public Overlay(Config.OverlayConfig cfg, string stopKey, string? quickStop, Func<Rectangle, bool> wasPhysicalClick, Action toggleHalt, Func<bool> hooksActive)
    {
        _stopKey = PrettyCombo(stopKey);
        _quickStop = quickStop ?? _stopKey;
        _showCapsule = cfg.Badge;
        _showReticle = cfg.Halo;
        _showPointer = cfg.AgentPointer;
        _wasPhysicalClick = wasPhysicalClick;
        _toggleHalt = toggleHalt;
        _hooksActive = hooksActive;
        Animations = cfg.Animations.ToLowerInvariant() switch
        {
            "on" or "true" => true,
            "off" or "false" => false,
            _ => SystemAnimationsEnabled(),
        };
        uint dpi = GetDpiForWindow(_capsule.Handle);
        _s = (dpi == 0 ? 96 : dpi) / 96f;
        float px(float v) => v * _s;
        _fName = UiFont(true, px(12.5f));
        _fSub = UiFont(false, px(12.5f));
        _fKey = UiFont(true, px(11.5f));
        _fBtn = UiFont(true, px(12f));
        _fTag = UiFont(true, px(11f));
        _measure = Graphics.FromImage(new Bitmap(1, 1));
        _measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        _fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
        _fmt.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        _fmt.Trimming = StringTrimming.EllipsisCharacter;
        _capsule.LeftClick += OnCapsuleClick;
        _timer.Tick += (_, _) => Tick();
        InputDriver.Clicked += OnInputClicked;
    }

    // ---- public, thread-safe ----------------------------------------------------

    public void Begin(string tool)
    {
        long now = Environment.TickCount64;
        lock (_gate) { _depth++; _tool = tool; _subject = ""; if (_ask == null) _waiting = null; _idleSince = -1; _stepAt = now; if (tool != "key") _keys = null; }
        Wake();
    }

    public void End()
    {
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (_depth > 0) _depth--;
            if (_depth == 0)
            {
                _idleSince = now;
                // The typing indicator lingers a moment after the last keystroke.
                if (_tool is "type" or "key") _typingUntil = Math.Max(_typingUntil, now + 500);
            }
        }
        Wake();
    }

    /// <summary>Say what the agent is doing, e.g. ("app", "Калькулятор") → "Opening Калькулятор".</summary>
    public void Activity(string tool, string? subject)
    {
        string clean = Clean(subject);
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (tool != _tool || clean != _subject) _stepAt = now; // a new step: its clock starts over
            _tool = tool; _subject = clean;
            if (tool == "type") _typingUntil = Math.Max(_typingUntil, now + KeysVisibleMs);
        }
        Wake();
    }

    public void Keys(string combos)
    {
        var list = combos.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(4).ToArray();
        long now = Environment.TickCount64;
        lock (_gate) { _keys = list; _keysUntil = now + KeysVisibleMs; _typingUntil = Math.Max(_typingUntil, now + KeysVisibleMs); }
        Wake();
    }

    public void Waiting(string? summary)
    {
        lock (_gate)
        {
            if (_ask != null && summary == null) return; // an on-island approval owns the Waiting state
            string? next = summary == null ? null : Clean(summary.Replace('\n', ' '));
            if (next != null && _waiting == null) _waitingAt = Environment.TickCount64;
            _waiting = next;
        }
        Wake();
    }

    /// <summary>
    /// Ask the person on the island itself: it turns amber and offers Allow/Deny buttons that only a physical
    /// mouse click can press (the same guard as Resume). Blocks the caller until answered, timed out or cancelled.
    /// One approval at a time: the island is shared by every session.
    /// </summary>
    public (bool ok, string why) Ask(string message, CancellationToken ct, int timeoutMs)
    {
        var tcs = new TaskCompletionSource<(bool ok, string why)>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_ask != null) return (false, "error"); // another approval is already on screen
            _ask = tcs;
            _waiting = Clean(message.Replace('\n', ' '));
            _waitingAt = Environment.TickCount64;
        }
        Wake();
        try
        {
            if (!tcs.Task.Wait(timeoutMs, ct)) return (false, "timeout");
            return tcs.Task.Result;
        }
        catch (OperationCanceledException) { throw; }
        finally
        {
            lock (_gate)
            {
                if (_ask == tcs) { _ask = null; _waiting = null; _waitingAt = 0; }
            }
            Wake();
        }
    }

    private void CompleteAsk(bool ok, string why)
    {
        TaskCompletionSource<(bool ok, string why)>? tcs;
        lock (_gate) tcs = _ask;
        tcs?.TrySetResult((ok, why));
    }

    public void SetHalted(bool halted)
    {
        lock (_gate) { _halted = halted; if (halted) { _aimAt = -1; _ptActive = -1; } }
        Wake();
    }

    /// <summary>The client disconnected: nothing is driving the computer any more.</summary>
    public void Detach()
    {
        TaskCompletionSource<(bool ok, string why)>? ask;
        lock (_gate) { _depth = 0; _idleSince = -1; ask = _ask; _ask = null; _waiting = null; _waitingAt = 0; _aimAt = -1; _ptActive = -1; _typingUntil = 0; }
        ask?.TrySetResult((false, "error"));
        Wake();
    }

    /// <summary>The agent's name and colour: the island, its pointer and the target reticle use them.</summary>
    public void SetIdentity(string name, Color color)
    {
        lock (_gate) { _agentName = Clean(name); _agent = color; }
        Wake();
    }

    /// <summary>Send the agent pointer to where the agent acts.</summary>
    private void MovePointer(Point p, long now)
    {
        // Called under _gate. A move starts from wherever the pointer is shown right now.
        _ptFrom = _ptActive >= 0 ? _ptAt : p;
        _ptTo = p;
        _ptMoveAt = now;
        _ptActive = now;
    }

    /// <summary>Show where the next click will land. Call <see cref="AimLeadMs"/> before acting.</summary>
    public void Aim(Point p, string? label)
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            string clean = Clean(label);
            _aim = p; _aimLabel = clean; _aimAt = now; _clickAt = -1;
            if (!string.IsNullOrEmpty(clean))
            {
                if (_subject != clean) _stepAt = now;
                _subject = clean;
            }
            MovePointer(p, now);
        }
        Wake();
    }

    /// <summary>The agent is about to act on a point under the island: get out of the way for a moment.</summary>
    public void StepAsideIfCovering(Point p)
    {
        Rectangle body;
        Rectangle button;
        lock (_gate) { body = _bodyShared; button = _buttonShared; }
        if (body.Width == 0 || !Rectangle.Inflate(body, (int)(10 * _s), (int)(10 * _s)).Contains(p)) return;
        // Normally the agent cannot see the island, so a click there was meant for the app underneath. When it can
        // see it (capture mode) and aims at the Stop button, it means the button.
        if (_visibleToAgent && button.Contains(p)) return;
        lock (_gate) _stepAsideUntil = Environment.TickCount64 + 1500;
        try
        {
            _capsule.Invoke(new Action(() =>
            {
                if (_capShown) { Native.ShowWindow(_capsule.Handle, Native.SW_HIDE); _capShown = false; }
                _vis = 0;
            }));
        }
        catch { /* shutting down */ }
        Wake();
    }

    private void OnInputClicked(int x, int y)
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            if (_aimAt < 0 || Math.Abs(x - _aim.X) > 12 || Math.Abs(y - _aim.Y) > 12)
            {
                _aim = new Point(x, y); _aimLabel = null; _aimAt = now - AimLeadMs;
                MovePointer(_aim, now);
            }
            else _ptActive = now;
            _clickAt = now;
        }
        Wake();
    }

    private void Wake()
    {
        // Draw right away: a static island polls slowly, but a new target or state must show up this frame.
        try { _capsule.BeginInvoke(new Action(() => { _timer.Interval = 16; if (!_timer.Enabled) { _lastTick = 0; _timer.Start(); } Tick(); })); }
        catch { /* shutting down */ }
    }

    // ---- frame loop (UI thread) ---------------------------------------------------

    private void Tick()
    {
        long now = Environment.TickCount64;
        float dt = _lastTick == 0 ? 16 : Math.Clamp(now - _lastTick, 1, 100);
        _lastTick = now;

        Mode mode; string tool, subject, name; string[]? keys; string? waiting; bool stepAside;
        Point aim; string? aimLabel; long aimAt, clickAt, stepAt, idleSince, waitingAt; Color agent;
        lock (_gate)
        {
            agent = _agent; name = _agentName;
            mode = _halted ? Mode.Halted
                 : _ask != null || _waiting != null ? Mode.Waiting // an open approval owns the island until answered
                 : _depth > 0 ? Mode.Working
                 : _idleSince >= 0 && now - _idleSince < ThinkingVisibleMs ? Mode.Thinking
                 : Mode.Hidden;
            tool = _tool; subject = _subject; waiting = _waiting;
            keys = _keys != null && now < _keysUntil ? _keys : null;
            stepAside = now < _stepAsideUntil;
            aim = _aim; aimLabel = _aimLabel; aimAt = _aimAt; clickAt = _clickAt;
            stepAt = _stepAt; idleSince = _idleSince; waitingAt = _waitingAt;
        }

        float target = mode == Mode.Hidden || stepAside || !_showCapsule ? 0f : 1f;
        _vis = Animations ? Approach(_vis, target, dt / 200f) : target;
        if (mode != Mode.Hidden) _shownMode = mode;

        // How long the state on display has lasted; keyed on the shown state so it keeps counting while the island fades out.
        long since = _shownMode switch
        {
            Mode.Working => now - stepAt,
            Mode.Thinking when idleSince >= 0 => now - idleSince,
            Mode.Waiting when waitingAt > 0 => now - waitingAt,
            _ => -1,
        };

        bool capAnimating = false;
        if (_vis <= 0.001f)
        {
            if (_capShown) { Native.ShowWindow(_capsule.Handle, Native.SW_HIDE); _capShown = false; }
            _slots?.SetVisible(false);
            _hover = _hoverButton = _hoverAllow = _hoverDeny = _hoverStop = false;
            _allowScreen = _denyScreen = _stopScreen = Rectangle.Empty;
            _wCur = _hCur = _btnCur = 0; // the next appearance starts at its final width
            lock (_gate) { _bodyShared = Rectangle.Empty; _buttonShared = Rectangle.Empty; }
        }
        else capAnimating = DrawCapsule(now, dt, _shownMode, tool, subject, keys, waiting, since, name, agent);

        bool retAnimating = _showReticle && mode != Mode.Halted && DrawReticle(now, aim, aimLabel, aimAt, clickAt, agent);
        if (!_showReticle || mode == Mode.Halted) HideReticle();
        bool ptAnimating = false;
        if (_showPointer && mode != Mode.Halted) ptAnimating = DrawPointer(now);
        else HidePointer();

        bool settling = Math.Abs(_vis - target) > 0.001f;
        if (!capAnimating && !retAnimating && !ptAnimating && !settling)
        {
            if (_vis <= 0.001f && !_retShown && !_ptShown) { _timer.Stop(); return; }
            _timer.Interval = 120; // static island: only hover and the seconds counter need polling
        }
        else _timer.Interval = 16;
    }

    // ---- island -------------------------------------------------------------------------------------------

    /// <returns>true while something in it is animating.</returns>
    private bool DrawCapsule(long now, float dt, Mode mode, string tool, string subject, string[]? keys, string? waiting, long sinceMs, string name, Color agentColor)
    {
        float s = _s;
        float hair = Math.Max(1f, MathF.Round(s));
        Native.GetCursorPos(out var cur);
        bool hoverNow = _bodyScreen.Contains(cur.X, cur.Y);
        _hoverButton = _buttonScreen.Contains(cur.X, cur.Y) && _allowScreen.IsEmpty;
        bool asking;
        lock (_gate) asking = _ask != null;
        asking &= mode == Mode.Waiting;
        _hoverAllow = _allowScreen.Contains(cur.X, cur.Y);
        _hoverDeny = _denyScreen.Contains(cur.X, cur.Y);
        _hoverStop = _stopScreen.Contains(cur.X, cur.Y);
        if (hoverNow != _hover) _hover = hoverNow;
        _capsule.Cursor = _hoverButton || _hoverAllow || _hoverDeny || _hoverStop ? Cursors.Hand : Cursors.Default;

        Color agent = OnDark(agentColor);
        bool resume = mode == Mode.Halted;

        // Content.
        string main, sub = "";
        switch (mode)
        {
            case Mode.Thinking: main = _t.Thinking; break; // keycaps of the last shortcut stay visible for a moment
            case Mode.Waiting: main = _t.Waiting; sub = waiting ?? ""; keys = null; break;
            case Mode.Halted: main = _t.Halted; sub = string.Format(_t.HaltedHint, _stopKey); keys = null; sinceMs = -1; break;
            default: main = _t.Verb(tool, subject); break;
        }
        if (_hoverButton && mode != Mode.Halted && !asking) { main = string.Format(_t.HoverHint, _quickStop); sub = ""; keys = null; sinceMs = -1; }
        if (keys != null) sinceMs = -1;
        string elapsed = sinceMs >= ElapsedAfterMs ? Elapsed(sinceMs) : "";
        string elapsedSlot = elapsed.Length > 0 ? ElapsedSlot(sinceMs) : ""; // reserved width: the island does not twitch every second
        string btn = resume ? _t.Resume : _t.Stop;

        // Layout of the final (target) island, in pixels. One line while it works; while it asks, it opens into a
        // card: the agent on the first line, the question on the second, the answers on the third.
        float M = MathF.Round(18 * s), Hc = MathF.Round(40 * s), lamp = 20 * s, padL = 10 * s, btnH = 28 * s, inset = (Hc - btnH) / 2;
        float nameX = padL + lamp + 9 * s;
        string nameFit = Fit(name, _fName, 150 * s);
        float nameW = Measure(nameFit, _fName);
        float textX = nameX + nameW + 8 * s;
        float pillW(string label, bool glyph) => Measure(label, _fBtn) + (glyph ? 40 : 26) * s;
        float maxW = 600 * s, minW = 220 * s;
        float elW = elapsedSlot.Length > 0 ? 8 * s + Measure(elapsedSlot, _fSub) : 0;
        string mainFit = main, subFit = sub;
        float mainW = 0, subW = 0, textW, wTarget, hTarget, btnWt;
        float allowW = 0, denyW = 0, stopW = 0;
        if (asking)
        {
            allowW = pillW(_t.Allow, false); denyW = pillW(_t.Deny, false); stopW = pillW(_t.Stop, true);
            float rowButtons = allowW + 6 * s + denyW + 16 * s + stopW;
            float question = Measure(sub.Length > 0 ? sub : main, _fSub);
            wTarget = MathF.Round(Math.Clamp(Math.Max(nameX + rowButtons + 14 * s, Math.Max(question + nameX + 16 * s, nameX + nameW + elW + 30 * s)), 320 * s, 460 * s));
            hTarget = MathF.Round(108 * s);
            btnWt = 0;
            textW = 0;
        }
        else
        {
            btnWt = pillW(btn, true);
            float maxText = maxW - textX - 12 * s - btnWt - inset;
            if (keys != null) textW = KeycapsWidth(keys);
            else
            {
                mainFit = Fit(main, _fSub, Math.Max(60 * s, maxText - elW));
                mainW = Measure(mainFit, _fSub);
                if (sub.Length > 0)
                {
                    float room = maxText - elW - mainW - 6 * s;
                    if (room > 40 * s) { subFit = Fit(sub, _fSub, room); subW = 6 * s + Measure(subFit, _fSub); }
                    else subFit = "";
                }
                textW = mainW + subW + elW;
            }
            wTarget = MathF.Round(Math.Clamp(textX + textW + 12 * s + btnWt + inset, minW, maxW));
            hTarget = Hc;
        }

        // Size glides to the target instead of jumping; reduced motion snaps.
        bool snap = !Animations || !_capShown || _wCur <= 0;
        if (snap) { _wCur = wTarget; _hCur = hTarget; _btnCur = btnWt; }
        else
        {
            float follow = 1 - MathF.Exp(-dt / 70f);
            _wCur += (wTarget - _wCur) * follow;
            _hCur += (hTarget - _hCur) * follow;
            _btnCur += (btnWt - _btnCur) * follow;
            if (MathF.Abs(wTarget - _wCur) < 0.75f) _wCur = wTarget;
            if (MathF.Abs(hTarget - _hCur) < 0.75f) _hCur = hTarget;
            if (MathF.Abs(btnWt - _btnCur) < 0.75f) _btnCur = btnWt;
        }
        bool sizeSettling = _wCur != wTarget || _hCur != hTarget || _btnCur != btnWt;
        float W = MathF.Round(_wCur), H = MathF.Round(_hCur), btnW = MathF.Round(_btnCur);

        // Top centre of the work area, like a notch: where the eye goes first and the furthest from the taskbar.
        // The agent's own clicks there make it step aside (StepAsideIfCovering).
        var wa = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
        int bw = (int)Math.Ceiling(W + 2 * M), bh = (int)Math.Ceiling(H + 2 * M);
        float ease = EaseOut(_vis);
        // Other sessions' islands that are on screen sit above this one: stack downwards instead of overdrawing.
        _slots ??= new SessionSlots();
        float stackTarget = _slots.Rank() * (Hc + 8 * s);
        _stack = Animations ? Approach(_stack, stackTarget, Math.Max(1f, dt) / 160f * (Hc + 8 * s)) : stackTarget;
        bool stackSettling = Math.Abs(_stack - stackTarget) > 0.5f;
        int x = (int)MathF.Round(wa.Left + (wa.Width - W) / 2 - M);
        int restY = (int)(wa.Top + 10 * s - M + _stack);
        int y = restY - (int)((1 - ease) * 10 * s);
        byte alpha = (byte)Math.Clamp(255 * ease, 0, 255);

        bool pulses = Animations && (mode is Mode.Working or Mode.Waiting or Mode.Thinking);
        double breathe = pulses ? Math.Round((0.5 + 0.5 * Math.Sin(now / (mode == Mode.Waiting ? 380.0 : 520.0))) * 20) / 20 : 1.0;
        float spin = Animations && mode is Mode.Working or Mode.Thinking ? MathF.Floor((now % 1100) / 1100f * 30f) * 12f : 0f;
        string sig = $"{mode}|{main}|{sub}|{elapsed}|{string.Join(' ', keys ?? [])}|{_hoverButton}|{_hoverAllow}|{_hoverDeny}|{_hoverStop}|{(asking ? 1 : 0)}|{x},{y}|{alpha}|{(int)W}x{(int)H}x{(int)btnW}|{agent.ToArgb()}|{name}|{(pulses ? breathe : 0)}|{spin}";
        bool animating = sizeSettling || stackSettling || (Animations && (mode is Mode.Working or Mode.Waiting or Mode.Thinking || alpha < 255));
        if (sig == _lastCapSig && _capShown) return animating;
        _lastCapSig = sig;

        if (_capBmp == null || _capBmp.Width != bw || _capBmp.Height != bh) { _capBmp?.Dispose(); _capBmp = new Bitmap(bw, bh, PixelFormat.Format32bppPArgb); }
        RectangleF br = default, allowBr = default, denyBr = default, stopBr = default;
        using (var g = Graphics.FromImage(_capBmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            var body = new RectangleF(M, M, W, H);
            float radius = Math.Min(H / 2, 22 * s);

            // A soft shadow below, so the island floats over light and dark windows alike.
            for (int i = 10; i >= 1; i--)
            {
                var shape = RectangleF.Inflate(body, i * s * 0.9f, i * s * 0.9f);
                shape.Offset(0, 4 * s);
                using var shadowPath = Round(shape, radius + i * s * 0.9f);
                using var shadowBrush = new SolidBrush(Color.FromArgb((11 - i) * 3, 0, 0, 0));
                g.FillPath(shadowBrush, shadowPath);
            }
            using (var plate = Round(body, radius))
            using (var plateBrush = new SolidBrush(Color.FromArgb(252, Ink)))
                g.FillPath(plateBrush, plate);
            // Halted: a red ring around the whole island. Otherwise a faint rim keeps the edge crisp on dark windows.
            using (var rim = Round(RectangleF.Inflate(body, -0.5f, -0.5f), radius - 0.5f))
            using (var rimPen = new Pen(resume ? Red : Color.FromArgb(26, 255, 255, 255), resume ? 2 * s : hair))
                g.DrawPath(rimPen, rim);

            float cy = M + Hc / 2;
            DrawIndicator(g, mode, M + padL + lamp / 2, cy, agent, breathe, spin);
            using (var nameBrush = new SolidBrush(TextMain)) DrawText(g, nameFit, _fName, nameBrush, M + nameX, cy, nameW + 4 * s);

            if (asking)
            {
                // Card: elapsed time at the end of the first line, the question, then Allow · Deny … Stop.
                if (elapsed.Length > 0)
                    using (var elapsedBrush = new SolidBrush(TextDim))
                        DrawText(g, elapsed, _fSub, elapsedBrush, M + W - 14 * s - Measure(elapsed, _fSub), cy, Measure(elapsed, _fSub) + 2 * s);
                g.SetClip(body);
                string question = Fit(sub.Length > 0 ? sub : main, _fSub, W - nameX - 14 * s);
                using (var qBrush = new SolidBrush(Amber)) DrawText(g, question, _fSub, qBrush, M + nameX, M + 50 * s, W - nameX - 12 * s);
                float by = M + H - 12 * s - btnH;
                allowBr = new RectangleF(M + nameX, by, allowW, btnH);
                denyBr = new RectangleF(allowBr.Right + 6 * s, by, denyW, btnH);
                stopBr = new RectangleF(M + W - 12 * s - stopW, by, stopW, btnH);
                DrawPill(g, allowBr, _t.Allow, PillKind.Light, _hoverAllow, false);
                DrawPill(g, denyBr, _t.Deny, PillKind.Dark, _hoverDeny, false);
                DrawPill(g, stopBr, _t.Stop, PillKind.Stop, _hoverStop, true);
                g.ResetClip();
            }
            else
            {
                // Main text / keycaps, clipped to the room the island has right now (it unfolds while it widens).
                float btnX = M + W - inset - btnW;
                float textLeft = M + textX;
                float clipRight = btnX - 12 * s;
                float roomTarget = wTarget - inset - btnWt - 12 * s - textX;
                g.SetClip(new RectangleF(textLeft, M, Math.Max(0f, clipRight - textLeft), H));
                if (keys != null) DrawKeycaps(g, keys, textLeft, cy, roomTarget);
                else
                {
                    Color mainColor = mode switch { Mode.Waiting => Amber, Mode.Halted => TextMain, _ => TextDim };
                    float tx = textLeft;
                    using (var mainBrush = new SolidBrush(mainColor)) DrawText(g, mainFit, _fSub, mainBrush, tx, cy, mainW + 2 * s);
                    tx += mainW;
                    using var dimBrush = new SolidBrush(Color.FromArgb(170, TextDim));
                    if (subFit.Length > 0)
                    {
                        tx += 6 * s;
                        DrawText(g, subFit, _fSub, dimBrush, tx, cy, subW - 6 * s + 2 * s);
                        tx += subW - 6 * s;
                    }
                    if (elapsed.Length > 0) DrawText(g, elapsed, _fSub, dimBrush, tx + 8 * s, cy, elW);
                }
                g.ResetClip();

                br = new RectangleF(btnX, M + inset, btnW, btnH);
                DrawPill(g, br, btn, resume ? PillKind.Light : PillKind.Stop, _hoverButton, true);
            }
        }

        _capPos = new Point(x, y);
        _bodyScreen = new Rectangle(x + (int)M, restY + (int)M, (int)W, (int)H);
        Rectangle ToScreen(RectangleF r) => new(x + (int)r.X, restY + (int)r.Y, (int)r.Width, (int)r.Height);
        if (asking)
        {
            _allowScreen = ToScreen(allowBr);
            _denyScreen = ToScreen(denyBr);
            _stopScreen = ToScreen(stopBr);
            _buttonScreen = Rectangle.Union(Rectangle.Union(_allowScreen, _denyScreen), _stopScreen);
        }
        else
        {
            _allowScreen = _denyScreen = _stopScreen = Rectangle.Empty;
            _buttonScreen = ToScreen(br);
        }
        lock (_gate) { _bodyShared = _bodyScreen; _buttonShared = _buttonScreen; }
        _capsule.Push(_capBmp, x, y, alpha);
        if (!_capShown) { Native.ShowWindow(_capsule.Handle, Native.SW_SHOWNOACTIVATE); _capShown = true; }
        _slots?.SetVisible(true);
        return animating;
    }

    /// <summary>
    /// The lamp at the left of the island; shape as well as colour tells the states apart: a spinning arc (working),
    /// a breathing dot in an empty ring (thinking), "!" on amber (waiting), a red square (halted).
    /// </summary>
    private void DrawIndicator(Graphics g, Mode mode, float cx, float cy, Color agent, double breathe, float spin)
    {
        float s = _s, r = 8.5f * s;
        var ring = new RectangleF(cx - r, cy - r, r * 2, r * 2);
        switch (mode)
        {
            case Mode.Working:
            {
                using var track = new Pen(Color.FromArgb(46, 255, 255, 255), 2.4f * s);
                g.DrawEllipse(track, ring);
                using var arc = new Pen(agent, 2.4f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                if (Animations) g.DrawArc(arc, ring, spin - 90f, 110f);
                else g.DrawEllipse(arc, ring);
                break;
            }
            case Mode.Thinking:
            {
                using var track = new Pen(Color.FromArgb(70, agent), 2f * s);
                g.DrawEllipse(track, ring);
                float d = 3.4f * s;
                using var dot = new SolidBrush(Color.FromArgb(Animations ? (int)(255 * (0.35 + 0.65 * breathe)) : 255, agent));
                g.FillEllipse(dot, cx - d, cy - d, d * 2, d * 2);
                break;
            }
            case Mode.Waiting:
            {
                if (Animations)
                {
                    float o = r + 2.5f * s * (float)breathe;
                    using var halo = new SolidBrush(Color.FromArgb((int)(70 * (1 - breathe)), Amber));
                    g.FillEllipse(halo, cx - o - 2 * s, cy - o - 2 * s, (o + 2 * s) * 2, (o + 2 * s) * 2);
                }
                using (var fill = new SolidBrush(Amber)) g.FillEllipse(fill, ring);
                using var mark = new SolidBrush(Ink);
                using (var bar = Round(new RectangleF(cx - 1.1f * s, cy - 4.6f * s, 2.2f * s, 5.4f * s), 1.1f * s)) g.FillPath(mark, bar);
                g.FillEllipse(mark, cx - 1.2f * s, cy + 2.1f * s, 2.4f * s, 2.4f * s);
                break;
            }
            case Mode.Halted:
            {
                float h = 5.5f * s;
                using var sq = Round(new RectangleF(cx - h, cy - h, h * 2, h * 2), 3 * s);
                using var fill = new SolidBrush(Red);
                g.FillPath(fill, sq);
                break;
            }
        }
    }

    private enum PillKind { Light, Dark, Stop }

    /// <summary>A round button: Stop is solid red, Resume and Allow are the one light control, Deny is quiet.</summary>
    private void DrawPill(Graphics g, RectangleF br, string label, PillKind kind, bool hover, bool glyph)
    {
        float s = _s, mid = br.Y + br.Height / 2;
        using var path = Round(br, br.Height / 2);
        Color fill = kind switch
        {
            PillKind.Light => hover ? Color.White : Color.FromArgb(0xfa, 0xfa, 0xf8),
            PillKind.Dark => hover ? Color.FromArgb(0x33, 0x33, 0x33) : Color.FromArgb(0x26, 0x26, 0x26),
            _ => hover ? StopHover : StopFill,
        };
        Color fg = kind == PillKind.Light ? Ink : Color.White;
        using (var fillBrush = new SolidBrush(fill)) g.FillPath(fillBrush, path);

        g.SetClip(path, CombineMode.Intersect); // the button animates its width: nothing is painted outside it
        using var fgBrush = new SolidBrush(fg);
        float lx = br.X + 13 * s;
        if (glyph)
        {
            if (kind == PillKind.Light)
            {
                var tri = new[] { new PointF(lx + 0.5f * s, mid - 4.5f * s), new PointF(lx + 0.5f * s, mid + 4.5f * s), new PointF(lx + 8 * s, mid) };
                using var triPen = new Pen(fg, 1.4f * s) { LineJoin = LineJoin.Round };
                g.FillPolygon(fgBrush, tri);
                g.DrawPolygon(triPen, tri);
            }
            else
            {
                using var square = Round(new RectangleF(lx, mid - 3.75f * s, 7.5f * s, 7.5f * s), 1.8f * s);
                g.FillPath(fgBrush, square);
            }
            lx += 14 * s;
        }
        DrawText(g, label, _fBtn, fgBrush, lx, mid, Measure(label, _fBtn) + 4 * s);
        g.ResetClip();
    }

    private float KeycapsWidth(string[] combos)
    {
        float w = 0, s = _s;
        foreach (var combo in combos)
        {
            var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries);
            foreach (var p in parts) w += Measure(PrettyKey(p), _fKey) + 14 * s + 5 * s;
            w += (parts.Length - 1) * (Measure("+", _fKey) + 5 * s) + 9 * s;
        }
        return w;
    }

    private void DrawKeycaps(Graphics g, string[] combos, float x, float cy, float avail)
    {
        float s = _s, h = 22 * s, limit = x + avail, hair = Math.Max(1f, MathF.Round(s));
        using var face = new SolidBrush(Color.FromArgb(0x2a, 0x2a, 0x2a));
        using var text = new SolidBrush(TextMain);
        using var dim = new SolidBrush(TextDim);
        foreach (var combo in combos)
        {
            var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string label = PrettyKey(parts[i]);
                float w = Measure(label, _fKey) + 14 * s;
                if (x + w > limit) return;
                var r = new RectangleF(x, cy - h / 2, w, h);
                using (var path = Round(r, 6 * s)) g.FillPath(face, path);
                DrawText(g, label, _fKey, text, x + 7 * s, cy, w);
                x += w + 5 * s;
                if (i < parts.Length - 1) { DrawText(g, "+", _fKey, dim, x, cy, 12 * s); x += Measure("+", _fKey) + 5 * s; }
            }
            x += 9 * s;
        }
    }

    private string Elapsed(long ms)
    {
        long sec = ms / 1000;
        return sec < 60 ? $"{sec} {_t.Sec}" : $"{sec / 60}:{sec % 60:00}";
    }

    /// <summary>The widest text the counter can take for its magnitude: the width is reserved up front.</summary>
    private string ElapsedSlot(long ms)
    {
        long sec = ms / 1000;
        return sec < 60 ? $"00 {_t.Sec}" : sec < 600 ? "0:00" : "00:00";
    }

    private void OnCapsuleClick(Point client)
    {
        var p = new Point(_capPos.X + client.X, _capPos.Y + client.Y);
        TaskCompletionSource<(bool ok, string why)>? ask;
        lock (_gate) ask = _ask;
        if (ask != null && _shownMode == Mode.Waiting)
        {
            // Approving hands control to the agent: only a physical mouse may do that (same guard as Resume).
            if (_allowScreen.Contains(p))
            {
                if (_hooksActive() && _wasPhysicalClick(Rectangle.Inflate(_allowScreen, 4, 4))) ask.TrySetResult((true, "approved"));
                else Log.Warn("Approval click ignored: it did not come from a physical mouse");
                return;
            }
            if (_denyScreen.Contains(p))
            {
                if (_hooksActive() && _wasPhysicalClick(Rectangle.Inflate(_denyScreen, 4, 4))) ask.TrySetResult((false, "declined"));
                else Log.Warn("Approval click ignored: it did not come from a physical mouse");
                return;
            }
            if (_stopScreen.Contains(p)) _toggleHalt(); // stopping is always allowed, whoever clicks
            return;
        }
        if (!_buttonScreen.Contains(p)) return;
        if (_shownMode == Mode.Halted)
        {
            // Resuming hands control back to the agent: only a person may do that.
            if (_hooksActive() && _wasPhysicalClick(Rectangle.Inflate(_buttonScreen, 4, 4))) _toggleHalt();
            else Log.Warn("Resume click ignored: it did not come from a physical mouse");
            return;
        }
        _toggleHalt(); // stopping is always allowed, whoever clicks
    }

    // ---- reticle -------------------------------------------------------------------------

    /// <returns>true while it is visible.</returns>
    private bool DrawReticle(long now, Point aim, string? label, long aimAt, long clickAt, Color agent)
    {
        if (aimAt < 0) { HideReticle(); return false; }
        float s = _s;
        long sinceAim = now - aimAt;
        float appear = Animations ? Math.Clamp(sinceAim / 150f, 0f, 1f) : 1f;
        float bracketAlpha, ripple = -1, press = 0;
        if (clickAt >= 0)
        {
            float clickK = (now - clickAt) / (Animations ? 320f : 350f);
            if (clickK >= 1) { lock (_gate) { if (_aimAt == aimAt) _aimAt = -1; } HideReticle(); return false; }
            // Reduced motion: no fade, the brackets simply stay a moment after the click and disappear.
            bracketAlpha = Animations ? Math.Clamp(1 - clickK * 1.5f, 0f, 1f) * appear : 1f;
            if (Animations) { ripple = clickK; press = EaseOut(Math.Clamp(clickK * 3f, 0f, 1f)); }
        }
        else
        {
            if (sinceAim > 1600) { lock (_gate) { if (_aimAt == aimAt) _aimAt = -1; } HideReticle(); return false; }
            bracketAlpha = Animations ? appear * Math.Clamp((1600 - sinceAim) / 250f, 0f, 1f) : 1f;
        }
        float size = (Animations ? Lerp(46, 30, EaseOut(appear)) * s : 30 * s) * (1 - 0.2f * press);
        int a = (int)(255 * bracketAlpha);
        string text = string.IsNullOrEmpty(label) ? "" : Fit(label, _fTag, 240 * s);

        string sig = $"{aim.X},{aim.Y}|{text}|{agent.ToArgb()}|{a}|{(int)(size * 4)}|{(int)(ripple * 50)}";
        if (sig == _retSig && _retShown) return true; // identical frame: nothing to redraw
        _retSig = sig;

        int bw = (int)(300 * s), bh = (int)(136 * s);
        int cx = bw / 2, cy = (int)(62 * s);
        int winX = aim.X - cx, winY = aim.Y - cy;
        if (_retBmp == null || _retBmp.Width != bw || _retBmp.Height != bh) { _retBmp?.Dispose(); _retBmp = new Bitmap(bw, bh, PixelFormat.Format32bppPArgb); }
        using (var g = Graphics.FromImage(_retBmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            if (a > 0)
            {
                // A rounded frame closing in on the target with a soft halo, the island's colours in miniature; a dark
                // under-stroke keeps it readable on light and dark backgrounds alike.
                float half = size / 2, rad = Math.Min(9 * s, half);
                var frame = new RectangleF(cx - half, cy - half, size, size);
                using (var haloPath = Round(RectangleF.Inflate(frame, 3 * s, 3 * s), rad + 3 * s))
                using (var haloPen = new Pen(Color.FromArgb(a * 60 / 255, agent), 4 * s))
                    g.DrawPath(haloPen, haloPath);
                using (var framePath = Round(frame, rad))
                {
                    using var under = new Pen(Color.FromArgb(a * 90 / 255, 0, 0, 0), 4f * s);
                    using var pen = new Pen(Color.FromArgb(a, agent), 2f * s);
                    g.DrawPath(under, framePath);
                    g.DrawPath(pen, framePath);
                }
                using (var dotUnder = new SolidBrush(Color.FromArgb(a * 100 / 255, 0, 0, 0))) g.FillEllipse(dotUnder, cx - 3 * s, cy - 3 * s, 6 * s, 6 * s);
                using (var dotBrush = new SolidBrush(Color.FromArgb(a, agent))) g.FillEllipse(dotBrush, cx - 1.8f * s, cy - 1.8f * s, 3.6f * s, 3.6f * s);

                if (text.Length > 0)
                {
                    // The label stays on the monitor the target is on: it slides sideways at the left and right
                    // edges and flips above the brackets at the bottom edge.
                    var mon = System.Windows.Forms.Screen.FromPoint(aim).Bounds;
                    float th = 22 * s, tw = Measure(text, _fTag), pw = tw + 30 * s, drop = 29 * s;
                    // The agent pointer lands on the target with its name tag below and to the right, so with the
                    // pointer on the label goes above the brackets (below only at the top edge).
                    bool above = _showPointer
                        ? aim.Y - drop - th - 6 * s >= mon.Top
                        : aim.Y + drop + th + 6 * s > mon.Bottom;
                    float py = above ? cy - drop - th : cy + drop;
                    float screenLeft = Math.Clamp(aim.X - pw / 2, mon.Left + 6 * s, Math.Max(mon.Left + 6 * s, mon.Right - 6 * s - pw));
                    float px = Math.Clamp(screenLeft - winX, 2 * s, bw - pw - 2 * s);
                    var pill = new RectangleF(MathF.Round(px), MathF.Round(py), MathF.Round(pw), MathF.Round(th));
                    // A small black pill with the agent's dot: the island in miniature.
                    using (var pillPath = Round(pill, th / 2))
                    using (var pillFill = new SolidBrush(Color.FromArgb(a * 245 / 255, Ink)))
                        g.FillPath(pillFill, pillPath);
                    using (var tagDot = new SolidBrush(Color.FromArgb(a, agent))) g.FillEllipse(tagDot, pill.X + 9 * s, pill.Y + th / 2 - 3 * s, 6 * s, 6 * s);
                    using var textBrush = new SolidBrush(Color.FromArgb(a, TextMain));
                    DrawText(g, text, _fTag, textBrush, pill.X + 20 * s, pill.Y + th / 2, tw + 2 * s);
                }
            }
            if (ripple >= 0)
            {
                // A tight ripple: a thinning ring and a short flash at the point of the click.
                float spread = EaseOut(ripple), fade = 1 - ripple;
                float flash = Lerp(3, 11, spread) * s;
                using (var flashBrush = new SolidBrush(Color.FromArgb((int)(90 * fade * fade), agent))) g.FillEllipse(flashBrush, cx - flash, cy - flash, flash * 2, flash * 2);
                float rr = Lerp(4, 21, spread) * s;
                using var ringPen = new Pen(Color.FromArgb((int)(230 * fade), agent), Lerp(2.6f, 0.8f, ripple) * s);
                g.DrawEllipse(ringPen, cx - rr, cy - rr, rr * 2, rr * 2);
            }
        }
        _reticle.Push(_retBmp, winX, winY, 255);
        if (!_retShown) { Native.ShowWindow(_reticle.Handle, Native.SW_SHOWNOACTIVATE); _retShown = true; }
        return true;
    }

    private void HideReticle()
    {
        _retSig = "";
        if (_retShown) { Native.ShowWindow(_reticle.Handle, Native.SW_HIDE); _retShown = false; }
    }

    // ---- agent pointer -------------------------------------------------------------------------

    private const int PointerStayMs = 3500, PointerFadeMs = 450, TrailMs = 130;
    private static Bitmap? _arrowArt;
    private static bool _arrowArtMissing;

    /// <summary>The arrow art (white fill, dark outline) and its tip, from the embedded resource.</summary>
    private static Bitmap? ArrowArt(out Point tip)
    {
        tip = Point.Empty;
        if (_arrowArt == null && !_arrowArtMissing)
        {
            using var stream = typeof(Overlay).Assembly.GetManifestResourceStream("agent-pointer.png");
            if (stream == null) { _arrowArtMissing = true; return null; }
            using var loaded = new Bitmap(stream);
            _arrowArt = new Bitmap(loaded);
        }
        if (_arrowArt == null) return null;
        // The tip is the first opaque pixel, reading from the top: the arrow points up and to the left.
        for (int y = 0; y < _arrowArt.Height; y++)
            for (int x = 0; x < _arrowArt.Width; x++)
                if (_arrowArt.GetPixel(x, y).A > 128) { tip = new Point(x, y); return _arrowArt; }
        return _arrowArt;
    }

    /// <summary>The arrow in the agent's colour: the white fill takes the colour, the outline stays dark.</summary>
    private Bitmap? Arrow(Color color)
    {
        if (_arrow != null && _arrowColor.ToArgb() == color.ToArgb()) return _arrow;
        var art = ArrowArt(out var tip);
        if (art == null) return null;
        var bmp = new Bitmap(art.Width, art.Height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < art.Height; y++)
            for (int x = 0; x < art.Width; x++)
            {
                var p = art.GetPixel(x, y);
                if (p.A == 0) continue;
                float light = (p.R + p.G + p.B) / 765f;
                bmp.SetPixel(x, y, light > 0.5f
                    ? Color.FromArgb(p.A, (int)(color.R * (0.8f + 0.2f * light)), (int)(color.G * (0.8f + 0.2f * light)), (int)(color.B * (0.8f + 0.2f * light)))
                    : Color.FromArgb(p.A, 15, 18, 25));
            }
        _arrow?.Dispose();
        _arrow = bmp;
        _arrowColor = color;
        _arrowTip = tip;
        return bmp;
    }

    /// <returns>true while it moves, types or fades.</returns>
    private bool DrawPointer(long now)
    {
        Point from, to; long moveAt, active; string name; Color color; bool typing;
        lock (_gate)
        {
            from = _ptFrom; to = _ptTo; moveAt = _ptMoveAt; active = _ptActive; name = _agentName; color = _agent;
            typing = now < _typingUntil || (_depth > 0 && _tool is "type" or "key");
            // The pointer stays where it is, fully visible, for as long as the agent is typing.
            if (typing && _ptActive >= 0) { _ptActive = now; active = now; }
        }
        if (active < 0) { HidePointer(); return false; }
        long idle = now - active;
        if (idle > PointerStayMs + (Animations ? PointerFadeMs : 0)) { lock (_gate) { if (_ptActive == active) _ptActive = -1; } HidePointer(); return false; }
        var arrow = Arrow(color);
        if (arrow == null) return false;

        // Glide: a quick start that settles softly; longer trips take a little longer.
        float dx = to.X - from.X, dy = to.Y - from.Y;
        float glideMs = Animations ? Math.Clamp(150f + MathF.Sqrt(dx * dx + dy * dy) * 0.2f, 150f, 340f) : 0f;
        float glide = glideMs > 0 && moveAt >= 0 ? Math.Clamp((now - moveAt) / glideMs, 0f, 1f) : 1f;
        float eased = EaseOutQuart(glide);
        var pos = new Point((int)MathF.Round(Lerp(from.X, to.X, eased)), (int)MathF.Round(Lerp(from.Y, to.Y, eased)));
        lock (_gate) _ptAt = pos;
        float fade = idle <= PointerStayMs ? 1f : Animations ? EaseOut(Math.Clamp(1f - (idle - PointerStayMs) / (float)PointerFadeMs, 0f, 1f)) : 1f;

        // A short, soft trail behind the tip while it travels.
        if (Animations && glide < 1f && (_trail.Count == 0 || _trail[^1].P != pos)) _trail.Add((pos, now));
        _trail.RemoveAll(old => now - old.T > TrailMs);

        float s = _s, A = 30 * s, k = A / arrow.Width, margin = 8 * s;
        float tipX = _arrowTip.X * k, tipY = _arrowTip.Y * k;
        string label = Fit(name, _fTag, 170 * s);
        bool hasTag = label.Length > 0;
        float tw = Measure(label, _fTag), ph = 21 * s, pw = hasTag ? tw + 18 * s : 0, bubbleW = 30 * s, bubbleGap = hasTag ? 4 * s : 0;

        // Keep the tag on the screen: it flips to the left of the arrow near the right edge and above it near the bottom.
        var mon = System.Windows.Forms.Screen.FromPoint(pos).Bounds;
        float tagRightEdge = A * 0.62f + pw + (typing ? bubbleGap + bubbleW : 0);
        float tagBottomEdge = A * 0.80f + ph;
        bool flipX = (hasTag || typing) && pos.X + (tagRightEdge - tipX) > mon.Right - 4 * s;
        bool flipY = (hasTag || typing) && pos.Y + (tagBottomEdge - tipY) > mon.Bottom - 4 * s;

        // Everything below is laid out in "arrow space": the arrow's square is (0,0)-(A,A).
        float tagX = flipX ? tipX + A * 0.10f - pw : A * 0.62f;
        float tagY = flipY ? tipY - 3 * s - ph : A * 0.80f;
        var tagRect = new RectangleF(MathF.Round(tagX), MathF.Round(tagY), MathF.Round(pw), MathF.Round(ph));
        float bubbleX = hasTag ? (flipX ? tagRect.X - bubbleGap - bubbleW : tagRect.Right + bubbleGap) : (flipX ? tipX + A * 0.10f - bubbleW : A * 0.62f);
        var bubbleRect = new RectangleF(MathF.Round(bubbleX), tagRect.Y, MathF.Round(bubbleW), tagRect.Height);

        // The trail, newest point first, cut to a bounded length so the window stays small.
        var trail = new List<(PointF P, float F)> { (new PointF(tipX, tipY), 1f) };
        if (_trail.Count > 0)
        {
            float budget = 120 * s;
            var last = new PointF(tipX, tipY);
            for (int i = _trail.Count - 1; i >= 0 && budget > 0; i--)
            {
                var point = new PointF(tipX + (_trail[i].P.X - pos.X), tipY + (_trail[i].P.Y - pos.Y));
                float seg = MathF.Sqrt((point.X - last.X) * (point.X - last.X) + (point.Y - last.Y) * (point.Y - last.Y));
                if (seg < 0.5f) continue;
                if (seg > budget)
                {
                    float cut = budget / seg;
                    point = new PointF(last.X + (point.X - last.X) * cut, last.Y + (point.Y - last.Y) * cut);
                    seg = budget;
                }
                budget -= seg;
                trail.Add((point, Math.Clamp(1f - (now - _trail[i].T) / (float)TrailMs, 0f, 1f)));
                last = point;
            }
        }

        float minX = 0, minY = 0, maxX = A + 4 * s, maxY = A + 4 * s;
        if (hasTag) { minX = Math.Min(minX, tagRect.Left); minY = Math.Min(minY, tagRect.Top); maxX = Math.Max(maxX, tagRect.Right + 1); maxY = Math.Max(maxY, tagRect.Bottom + 1); }
        if (typing) { minX = Math.Min(minX, bubbleRect.Left); minY = Math.Min(minY, bubbleRect.Top); maxX = Math.Max(maxX, bubbleRect.Right + 1); maxY = Math.Max(maxY, bubbleRect.Bottom + 1); }
        var trailHash = new HashCode();
        foreach (var (tp, tf) in trail)
        {
            minX = Math.Min(minX, tp.X - 3 * s); minY = Math.Min(minY, tp.Y - 3 * s);
            maxX = Math.Max(maxX, tp.X + 3 * s); maxY = Math.Max(maxY, tp.Y + 3 * s);
            trailHash.Add((int)MathF.Round(tp.X * 2)); trailHash.Add((int)MathF.Round(tp.Y * 2)); trailHash.Add((int)(tf * 20));
        }
        int ox = (int)MathF.Ceiling(margin - minX), oy = (int)MathF.Ceiling(margin - minY);
        int needW = (int)MathF.Ceiling(maxX + ox + margin), needH = (int)MathF.Ceiling(maxY + oy + margin);
        int typingPhase = typing && Animations ? (int)(now / 90) : 0;

        string sig = $"{label}|{color.ToArgb()}|{flipX}|{flipY}|{typing}|{typingPhase}|{needW}x{needH}|{ox},{oy}|{trailHash.ToHashCode()}";
        if (sig != _ptSig || _ptBmp == null)
        {
            _ptSig = sig;
            // The bitmap is reused while it is big enough: the trail changes the size every frame while it moves.
            if (_ptBmp == null || _ptBmp.Width < needW || _ptBmp.Height < needH || _ptBmp.Width > needW * 2 + 64 || _ptBmp.Height > needH * 2 + 64)
            {
                _ptBmp?.Dispose();
                _ptBmp = new Bitmap((needW + 15) / 16 * 16, (needH + 15) / 16 * 16, PixelFormat.Format32bppPArgb);
            }
            using (var g = Graphics.FromImage(_ptBmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TranslateTransform(ox, oy);

                // The trail: thicker and stronger near the tip, gone at its far end.
                for (int i = trail.Count - 1; i > 0; i--)
                {
                    float fresh = (trail[i].F + trail[i - 1].F) / 2;
                    using var trailPen = new Pen(Color.FromArgb((int)(96 * fresh), color), (0.8f + 3.4f * fresh) * s) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawLine(trailPen, trail[i].P, trail[i - 1].P);
                }

                // A soft shadow under the arrow, then the arrow.
                using (var ia = new ImageAttributes())
                {
                    var shadow = new ColorMatrix { Matrix00 = 0, Matrix11 = 0, Matrix22 = 0, Matrix33 = 0.28f };
                    ia.SetColorMatrix(shadow);
                    g.DrawImage(arrow, new Rectangle((int)(1.5f * s), (int)(2.5f * s), (int)A, (int)A), 0, 0, arrow.Width, arrow.Height, GraphicsUnit.Pixel, ia);
                }
                g.DrawImage(arrow, new RectangleF(0, 0, A, A));

                if (hasTag) DrawNameTag(g, tagRect, label, color, flipX, flipY);
                if (typing) DrawTypingBubble(g, bubbleRect, color, typingPhase);
            }
            _ptVersion++;
        }
        int hx = ox + (int)MathF.Round(tipX), hy = oy + (int)MathF.Round(tipY);
        byte alpha = (byte)Math.Clamp(255 * fade, 0, 255);
        var pushed = (X: pos.X - hx, Y: pos.Y - hy, A: alpha, V: _ptVersion);
        if (!_ptShown || pushed != _ptPushed)
        {
            _pointer.Push(_ptBmp!, pushed.X, pushed.Y, alpha);
            _ptPushed = pushed;
        }
        if (!_ptShown) { Native.ShowWindow(_pointer.Handle, Native.SW_SHOWNOACTIVATE); _ptShown = true; }
        return glide < 1f || idle > PointerStayMs || _trail.Count > 0 || (typing && Animations);
    }

    /// <summary>The agent's name tag: a pill in its colour, like a collaborator's cursor, tucked in at the arrow.</summary>
    private void DrawNameTag(Graphics g, RectangleF r, string label, Color color, bool flipX, bool flipY)
    {
        float s = _s, big = r.Height / 2, small = 3 * s, hair = Math.Max(1f, MathF.Round(s));
        float tl = !flipX && !flipY ? small : big, tr = flipX && !flipY ? small : big;
        float br = flipX && flipY ? small : big, bl = !flipX && flipY ? small : big;
        using (var path = Round(r, tl, tr, br, bl))
        using (var fill = new SolidBrush(color))
            g.FillPath(fill, path);
        using (var edgePath = Round(RectangleF.Inflate(r, -0.5f, -0.5f), tl, tr, br, bl))
        using (var edge = new Pen(Color.FromArgb(70, 0, 0, 0), hair))
            g.DrawPath(edge, edgePath);
        bool lightFill = Luma(color) > 150; // a light tag takes dark text, a dark one white
        using var text = new SolidBrush(lightFill ? Ink : Color.White);
        DrawText(g, label, _fTag, text, r.X + 9 * s, r.Y + r.Height / 2, r.Width);
    }

    /// <summary>A small black "typing" pill beside the tag: three dots that rise and fall in turn.</summary>
    private void DrawTypingBubble(Graphics g, RectangleF r, Color color, int phase)
    {
        float s = _s;
        using (var path = Round(r, r.Height / 2))
        using (var fill = new SolidBrush(Color.FromArgb(245, Ink)))
            g.FillPath(fill, path);
        float mid = r.Y + r.Height / 2, centre = r.X + r.Width / 2;
        for (int i = 0; i < 3; i++)
        {
            float wave = Animations ? 0.5f + 0.5f * MathF.Sin(phase * 0.55f - i * 0.95f) : 1f;
            float d = (3f + 1f * wave) * s;
            float cx = centre + (i - 1) * 5.6f * s;
            using var dot = new SolidBrush(Color.FromArgb((int)(110 + 145 * wave), Mix(color, Color.White, 0.2f)));
            g.FillEllipse(dot, cx - d / 2, mid - d / 2 - (Animations ? 1.1f * s * wave : 0), d, d);
        }
    }

    private void HidePointer()
    {
        _trail.Clear();
        _ptSig = "";
        _ptPushed = (int.MinValue, 0, 0, 0);
        if (_ptShown) { Native.ShowWindow(_pointer.Handle, Native.SW_HIDE); _ptShown = false; }
    }

    // ---- helpers -------------------------------------------------------------------------

    /// <summary>
    /// The Windows 11 UI face (Segoe UI Variable Text) when present, else classic Segoe UI.
    /// Not "Segoe UI Semibold": through GDI+ that family resolves to its italic face.
    /// </summary>
    private static Font UiFont(bool semibold, float px)
    {
        static bool Has(string family) { try { using var f = new FontFamily(family); return true; } catch (ArgumentException) { return false; } }
        if (semibold)
            return Has("Segoe UI Variable Text Semibold") ? new Font("Segoe UI Variable Text Semibold", px, FontStyle.Regular, GraphicsUnit.Pixel)
                                                           : new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
        return new Font(Has("Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    /// <summary>Text width in pixels. Cached: the same few strings are measured on every frame.</summary>
    private float Measure(string text, Font font)
    {
        if (text.Length == 0) return 0;
        if (_measured.TryGetValue((font, text), out float cached)) return cached;
        if (_measured.Count > 600) _measured.Clear();
        float width = _measure.MeasureString(text, font, PointF.Empty, _fmt).Width;
        _measured[(font, text)] = width;
        return width;
    }

    /// <summary>The longest start of <paramref name="text"/> that fits <paramref name="maxW"/> pixels, with an ellipsis when cut.</summary>
    private string Fit(string text, Font font, float maxW)
    {
        if (text.Length == 0 || Measure(text, font) <= maxW) return text;
        int lo = 0, hi = text.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Measure(text[..mid].TrimEnd() + "…", font) <= maxW) lo = mid; else hi = mid - 1;
        }
        return lo == 0 ? "…" : text[..lo].TrimEnd() + "…";
    }

    private void DrawText(Graphics g, string text, Font font, Brush brush, float x, float cy, float maxW)
    {
        if (text.Length == 0) return;
        float h = font.GetHeight(g);
        g.DrawString(text, font, brush, new RectangleF(x, cy - h / 2 - 0.5f * _s, Math.Max(1, maxW), h + 2 * _s), _fmt);
    }

    private static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > 60 ? t[..59] + "…" : t;
    }

    private static string PrettyKey(string k) => k.ToLowerInvariant() switch
    {
        "ctrl" or "control" => "Ctrl", "shift" => "Shift", "alt" => "Alt", "win" or "super" or "cmd" or "meta" => "Win",
        "enter" or "return" => "Enter", "esc" or "escape" => "Esc", "tab" => "Tab", "space" => "Space", "backspace" => "⌫",
        "delete" or "del" => "Del", "up" => "↑", "down" => "↓", "left" => "←", "right" => "→", "pageup" => "PgUp", "pagedown" => "PgDn",
        "home" => "Home", "end" => "End",
        var o when o.Length == 1 => o.ToUpperInvariant(),
        var o when o.Length <= 3 && o[0] == 'f' => o.ToUpperInvariant(),
        var o => char.ToUpperInvariant(o[0]) + o[1..],
    };

    private static string PrettyCombo(string combo) => string.Join("+", combo.Split('+').Select(PrettyKey));

    private static float Approach(float v, float target, float step) => v < target ? Math.Min(target, v + step) : Math.Max(target, v - step);
    private static float EaseOut(float t) => 1 - (1 - t) * (1 - t) * (1 - t);
    private static float EaseOutQuart(float t) => 1 - (1 - t) * (1 - t) * (1 - t) * (1 - t);
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static double Luma(Color c) => c.R * 0.299 + c.G * 0.587 + c.B * 0.114;

    private static Color Mix(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)MathF.Round(a.A + (b.A - a.A) * t), (int)MathF.Round(a.R + (b.R - a.R) * t),
            (int)MathF.Round(a.G + (b.G - a.G) * t), (int)MathF.Round(a.B + (b.B - a.B) * t));
    }

    /// <summary>The agent's colour as it should look on the dark glass: very dark colours are lightened until they read.</summary>
    private static Color OnDark(Color c)
    {
        double luma = Luma(c);
        return luma >= 120 ? c : Mix(c, Color.White, (float)Math.Min(0.65, (120 - luma) / 160));
    }

    private static GraphicsPath Round(RectangleF r, float radius) => Round(r, radius, radius, radius, radius);

    /// <summary>A rounded rectangle with a radius per corner (top-left, top-right, bottom-right, bottom-left).</summary>
    private static GraphicsPath Round(RectangleF r, float tl, float tr, float br, float bl)
    {
        float max = Math.Max(0.5f, Math.Min(r.Width, r.Height) / 2);
        tl = Math.Clamp(tl, 0.5f, max); tr = Math.Clamp(tr, 0.5f, max); br = Math.Clamp(br, 0.5f, max); bl = Math.Clamp(bl, 0.5f, max);
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, tl * 2, tl * 2, 180, 90);
        p.AddArc(r.Right - tr * 2, r.Y, tr * 2, tr * 2, 270, 90);
        p.AddArc(r.Right - br * 2, r.Bottom - br * 2, br * 2, br * 2, 0, 90);
        p.AddArc(r.X, r.Bottom - bl * 2, bl * 2, bl * 2, 90, 90);
        p.CloseFigure();
        return p;
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, out int value, uint winIni);
    [DllImport("kernel32.dll")] private static extern ushort GetUserDefaultUILanguage();

    private static bool SystemAnimationsEnabled()
    {
        // SPI_GETCLIENTAREAANIMATION: Settings → Accessibility → Visual effects → Animation effects.
        try { return !SystemParametersInfoW(0x1042, 0, out int on, 0) || on != 0; } catch { return true; }
    }

    // ---- text ------------------------------------------------------------------------------

    private sealed class Strings
    {
        public string Stop = "", Resume = "", Allow = "", Deny = "", Thinking = "", Waiting = "", Halted = "", HaltedHint = "", HoverHint = "", Sec = "";
        public Dictionary<string, (string with, string without)> Verbs = [];

        public string Verb(string tool, string subject)
        {
            if (!Verbs.TryGetValue(tool, out var v)) return tool;
            return subject.Length > 0 && v.with.Length > 0 ? string.Format(v.with, subject.Length > 40 ? subject[..39] + "…" : subject) : v.without;
        }

        public static Strings ForUser() => Environment.GetEnvironmentVariable("ARGUS_LANG")?.ToLowerInvariant() switch
        {
            "ru" => Ru(), "uk" => Uk(), "en" => En(),
            _ => (GetUserDefaultUILanguage() & 0x3FF) switch { 0x19 => Ru(), 0x22 => Uk(), _ => En() },
        };

        private static Strings En() => new()
        {
            Stop = "Stop", Resume = "Resume", Allow = "Allow", Deny = "Deny", Thinking = "Agent is thinking…", Waiting = "Needs your approval",
            Halted = "Agent stopped", HaltedHint = "button or {0}", HoverHint = "Stop the agent · {0}", Sec = "s",
            Verbs = new()
            {
                ["see"] = ("", "Reading the window"), ["screenshot"] = ("", "Looking at the screen"), ["find"] = ("Looking for “{0}”", "Searching the screen"),
                ["wait"] = ("", "Waiting for the app"), ["click"] = ("Clicking “{0}”", "Clicking"), ["type"] = ("Typing into “{0}”", "Typing"),
                ["key"] = ("", "Pressing keys"), ["scroll"] = ("Scrolling “{0}”", "Scrolling"), ["drag"] = ("Dragging “{0}”", "Dragging"),
                ["element"] = ("Using “{0}”", "Using a control"), ["window"] = ("", "Arranging windows"), ["app"] = ("Opening {0}", "Opening an app"),
                ["clipboard"] = ("", "Using the clipboard"), ["audio"] = ("", "Recording audio"), ["shell"] = ("", "Running a command"), ["file"] = ("", "Working with files"),
                ["batch"] = ("", "Running several steps"), ["status"] = ("", "Checking status"), ["yield"] = ("", "Waiting until you are done"), ["browser"] = ("", "Working in the browser"),
            },
        };

        private static Strings Ru() => new()
        {
            Stop = "Стоп", Resume = "Продолжить", Allow = "Разрешить", Deny = "Отклонить", Thinking = "Агент думает…", Waiting = "Нужно ваше подтверждение",
            Halted = "Агент остановлен", HaltedHint = "кнопка или {0}", HoverHint = "Остановить агента · {0}", Sec = "с",
            Verbs = new()
            {
                ["see"] = ("", "Смотрю на окно"), ["screenshot"] = ("", "Смотрю на экран"), ["find"] = ("Ищу «{0}»", "Ищу на экране"),
                ["wait"] = ("", "Жду, пока приложение ответит"), ["click"] = ("Нажимаю «{0}»", "Нажимаю"), ["type"] = ("Печатаю в «{0}»", "Печатаю текст"),
                ["key"] = ("", "Нажимаю клавиши"), ["scroll"] = ("Прокручиваю «{0}»", "Прокручиваю"), ["drag"] = ("Перетаскиваю «{0}»", "Перетаскиваю"),
                ["element"] = ("Работаю с «{0}»", "Работаю с элементом"), ["window"] = ("", "Управляю окнами"), ["app"] = ("Открываю {0}", "Открываю приложение"),
                ["clipboard"] = ("", "Работаю с буфером обмена"), ["audio"] = ("", "Записываю звук"), ["shell"] = ("", "Выполняю команду"), ["file"] = ("", "Работаю с файлами"),
                ["batch"] = ("", "Выполняю серию действий"), ["status"] = ("", "Проверяю состояние"), ["yield"] = ("", "Жду, пока вы закончите"), ["browser"] = ("", "Работаю в браузере"),
            },
        };

        private static Strings Uk() => new()
        {
            Stop = "Стоп", Resume = "Продовжити", Allow = "Дозволити", Deny = "Відхилити", Thinking = "Агент думає…", Waiting = "Потрібне ваше підтвердження",
            Halted = "Агента зупинено", HaltedHint = "кнопка або {0}", HoverHint = "Зупинити агента · {0}", Sec = "с",
            Verbs = new()
            {
                ["see"] = ("", "Дивлюся на вікно"), ["screenshot"] = ("", "Дивлюся на екран"), ["find"] = ("Шукаю «{0}»", "Шукаю на екрані"),
                ["wait"] = ("", "Чекаю на застосунок"), ["click"] = ("Натискаю «{0}»", "Натискаю"), ["type"] = ("Друкую в «{0}»", "Друкую текст"),
                ["key"] = ("", "Натискаю клавіші"), ["scroll"] = ("Прокручую «{0}»", "Прокручую"), ["drag"] = ("Перетягую «{0}»", "Перетягую"),
                ["element"] = ("Працюю з «{0}»", "Працюю з елементом"), ["window"] = ("", "Керую вікнами"), ["app"] = ("Відкриваю {0}", "Відкриваю застосунок"),
                ["clipboard"] = ("", "Працюю з буфером обміну"), ["audio"] = ("", "Записую звук"), ["shell"] = ("", "Виконую команду"), ["file"] = ("", "Працюю з файлами"),
                ["batch"] = ("", "Виконую серію дій"), ["status"] = ("", "Перевіряю стан"), ["yield"] = ("", "Чекаю, поки ви закінчите"), ["browser"] = ("", "Працюю в браузері"),
            },
        };
    }

    // ---- window ------------------------------------------------------------------------------

    /// <summary>A per-pixel-alpha, non-activating, capture-excluded window. Click-through unless it is the island.</summary>
    private sealed class LayerWindow : Form
    {
        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)] private struct BLEND { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref Native.POINT pos, ref SIZE size, IntPtr src, ref Native.POINT srcPos, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);

        private readonly bool _clickThrough;
        public event Action<Point>? LeftClick;

        public LayerWindow(bool clickThrough)
        {
            _clickThrough = clickThrough;
            ShowInTaskbar = false; FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; TopMost = true;
            _ = Handle;
            // WDA_EXCLUDEFROMCAPTURE: invisible to screenshots and OCR — ours and everyone else's.
            // ARGUS_OVERLAY_CAPTURE=1 turns this off, only to document what the overlay looks like.
            if (Environment.GetEnvironmentVariable("ARGUS_OVERLAY_CAPTURE") != "1") SetWindowDisplayAffinity(Handle, 0x11);
        }

        protected override bool ShowWithoutActivation => true;
        protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                long ex = Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST;
                if (_clickThrough) ex |= Native.WS_EX_TRANSPARENT;
                cp.ExStyle |= (int)ex;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x21, WM_LBUTTONUP = 0x202, MA_NOACTIVATE = 3;
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = MA_NOACTIVATE; return; }
            if (m.Msg == WM_LBUTTONUP)
            {
                long lp = m.LParam.ToInt64();
                LeftClick?.Invoke(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
            }
            base.WndProc(ref m);
        }

        public void Push(Bitmap bmp, int x, int y, byte alpha)
        {
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hbmp);
            try
            {
                var dst = new Native.POINT { X = x, Y = y };
                var src = new Native.POINT();
                var size = new SIZE { cx = bmp.Width, cy = bmp.Height };
                var blend = new BLEND { Op = 0, Flags = 0, Alpha = alpha, Format = 1 /*AC_SRC_ALPHA*/ };
                UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /*ULW_ALPHA*/);
            }
            finally { SelectObject(mem, old); DeleteObject(hbmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen); }
        }
    }
}
