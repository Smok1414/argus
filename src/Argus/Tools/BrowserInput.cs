using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Mcp;

namespace Argus.Tools;

internal static partial class BrowserTools
{
    private sealed record BrowserShot(string Target, int Context, int Width, int Height, double CssWidth, double CssHeight, double ScrollX, double ScrollY);
    private static readonly Dictionary<string, BrowserShot> BrowserShots = [];
    private static int _shotSeq;

    private static (double Width, double Height, double X, double Y) Viewport(CdpTarget tab)
    {
        using var doc = JsonDocument.Parse(tab.EvalString("JSON.stringify({w:innerWidth,h:innerHeight,x:scrollX,y:scrollY})"));
        var r = doc.RootElement;
        return (r.GetProperty("w").GetDouble(), r.GetProperty("h").GetDouble(), r.GetProperty("x").GetDouble(), r.GetProperty("y").GetDouble());
    }

    private static string RememberShot(CdpTarget tab, int width, int height)
    {
        var viewport = Viewport(tab);
        string id = "b" + (++_shotSeq);
        BrowserShots[id] = new(tab is ExtTab ext ? ext.ConnectionId + ":" + tab.Id : tab.Id, tab.ScriptContext,
            width, height, viewport.Width, viewport.Height, viewport.X, viewport.Y);
        while (BrowserShots.Count > 20) BrowserShots.Remove(BrowserShots.Keys.First());
        return id;
    }

    private static (double x, double y) PagePoint(ToolCtx c, CdpTarget tab, double x, double y, (double Width, double Height, double X, double Y)? viewportBasis = null)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) throw new ToolError("Page coordinates must be finite. No pointer input was sent.");
        var viewport = viewportBasis ?? Viewport(tab);
        if (c.Str("shot") is { } id)
        {
            if (!BrowserShots.TryGetValue(id, out var shot)) throw new ToolError($"Unknown browser screenshot {id}; take browser(action=screenshot). No pointer input was sent.");
            string target = tab is ExtTab ext ? ext.ConnectionId + ":" + tab.Id : tab.Id;
            if (shot.Target != target || shot.Context != tab.ScriptContext || Math.Abs(shot.CssWidth - viewport.Width) > 1 ||
                Math.Abs(shot.CssHeight - viewport.Height) > 1 || Math.Abs(shot.ScrollX - viewport.X) > 1 || Math.Abs(shot.ScrollY - viewport.Y) > 1)
                throw new ToolError($"Screenshot {id} is stale: tab, document, viewport or scroll position changed. Take a new browser screenshot. No pointer input was sent.");
            if (x < 0 || y < 0 || x >= shot.Width || y >= shot.Height)
                throw new ToolError($"Point ({F(x)},{F(y)}) is outside {id} ({shot.Width}x{shot.Height}). No pointer input was sent.");
            x *= shot.CssWidth / shot.Width; y *= shot.CssHeight / shot.Height;
        }
        else if (c.Str("basis") != "viewport")
            throw new ToolError("Coordinates require shot=<bN> from browser(action=screenshot), or explicit basis=viewport for CSS viewport pixels. Desktop screenshots are a different coordinate space. No pointer input was sent.");
        if (x < 0 || y < 0 || x >= viewport.Width || y >= viewport.Height)
            throw new ToolError($"Page point ({F(x)},{F(y)}) is outside the CSS viewport ({F(viewport.Width)}x{F(viewport.Height)}). No pointer input was sent.");
        return (x, y);
    }

    private static (double x, double y, string desc) PageTarget(ToolCtx c, CdpTarget tab)
    {
        if (c.Str("target") is { Length: > 0 } target)
        {
            if (c.Has("x") || c.Has("y")) throw new ToolError("Use target or x/y, not both. Nothing was clicked.");
            return Locate(tab, ResolveTarget(tab, target));
        }
        if (c.Num("x") is not { } x || c.Num("y") is not { } y) throw new ToolError("This browser action needs target or both x and y.");
        var point = PagePoint(c, tab, x, y);
        return (point.x, point.y, $"page point ({F(point.x)},{F(point.y)})");
    }

    private static string DragPage(ToolCtx c, CdpTarget tab)
    {
        if (!c.Has("path") || c.Args.GetProperty("path").ValueKind != JsonValueKind.Array) throw new ToolError("browser drag needs path=[[x,y],…] and shot=<bN> (or basis=viewport).");
        var path = c.Args.GetProperty("path");
        if (path.GetArrayLength() is < 2 or > 500) throw new ToolError("Browser drag path must contain 2 to 500 points. No pointer input was sent.");
        var points = new List<(double x, double y)>();
        var viewport = Viewport(tab);
        // Validate the entire path, including its coordinate basis, before the first button press.
        foreach (var p in path.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() != 2 || p[0].ValueKind != JsonValueKind.Number || p[1].ValueKind != JsonValueKind.Number || !p[0].TryGetDouble(out double x) || !p[1].TryGetDouble(out double y))
                throw new ToolError("Every drag point must be a numeric pair [x,y]. No pointer input was sent.");
            points.Add(PagePoint(c, tab, x, y, viewport));
        }
        int duration = Math.Clamp(c.Int("duration_ms", 600), 50, 10000);
        string button = c.Str("button", "left");
        if (button is not ("left" or "right" or "middle")) throw new ToolError("Browser drag button must be left, right or middle.");
        var current = points[0];
        ShowCursor(tab, c.Desk, current.x, current.y, false);
        Mouse(tab, "mouseMoved", current.x, current.y);
        bool pressed = false;
        var clock = Stopwatch.StartNew();
        try
        {
            Mouse(tab, "mousePressed", current.x, current.y, button); pressed = true;
            for (int i = 1; i < points.Count; i++)
            {
                c.Ct.ThrowIfCancellationRequested(); c.Desk.Guard.EnsureRunning();
                int delay = (int)(duration * i / (double)(points.Count - 1) - clock.ElapsedMilliseconds);
                if (delay > 0 && c.Ct.WaitHandle.WaitOne(delay)) c.Ct.ThrowIfCancellationRequested();
                current = points[i];
                Mouse(tab, "mouseMoved", current.x, current.y, button, held: true);
                if (i == points.Count - 1 || i % 8 == 0) ShowCursor(tab, c.Desk, current.x, current.y, false);
            }
        }
        finally { if (pressed) try { Mouse(tab, "mouseReleased", current.x, current.y, button); } catch (ToolError) { } }
        return $"dragged {points.Count} page points using DevTools; the Windows pointer was not moved";
    }

    private static string ScrollPage(ToolCtx c, CdpTarget tab)
    {
        var viewport = Viewport(tab);
        var point = c.Has("target") || c.Has("x") || c.Has("y") ? PageTarget(c, tab) : (viewport.Width / 2, viewport.Height / 2, "viewport centre");
        string direction = c.Str("direction", "down");
        if (direction is not ("down" or "up" or "left" or "right")) throw new ToolError("Scroll direction must be down, up, left or right.");
        int amount = Math.Clamp(c.Int("amount", 5), 1, 100);
        double delta = amount * 100 * (direction is "up" or "left" ? -1 : 1);
        ShowCursor(tab, c.Desk, point.Item1, point.Item2, false);
        var wheel = new JsonObject { ["type"] = "mouseWheel", ["x"] = point.Item1, ["y"] = point.Item2,
            ["deltaX"] = direction is "left" or "right" ? delta : 0, ["deltaY"] = direction is "down" or "up" ? delta : 0 };
        try { tab.Call("Input.dispatchMouseEvent", wheel, 30_000); }
        catch (ToolError e)
        {
            // A busy page (long task) can answer late: one retry usually lands the wheel event.
            c.Ct.ThrowIfCancellationRequested();
            Thread.Sleep(500);
            try { tab.Call("Input.dispatchMouseEvent", wheel, 30_000); }
            catch (ToolError) { throw new ToolError(e.Message + " The page looks busy; retry the scroll or read after a short wait."); }
        }
        return $"scrolled the page {direction} ({F(Math.Abs(delta))} CSS pixels requested)";
    }

    private static (string key, string code) BrowserKey(ushort vk, bool shift) => vk switch
    {
        >= 0x41 and <= 0x5A => (shift ? ((char)vk).ToString() : char.ToLowerInvariant((char)vk).ToString(), "Key" + (char)vk),
        >= 0x30 and <= 0x39 => (shift ? ")!@#$%^&*("[vk - 0x30].ToString() : ((char)vk).ToString(), "Digit" + (char)vk),
        0x10 or 0xA0 or 0xA1 => ("Shift", "ShiftLeft"), 0x11 or 0xA2 or 0xA3 => ("Control", "ControlLeft"),
        0x12 or 0xA4 or 0xA5 => ("Alt", "AltLeft"), 0x0D => ("Enter", "Enter"), 0x1B => ("Escape", "Escape"),
        0x09 => ("Tab", "Tab"), 0x20 => (" ", "Space"), 0x08 => ("Backspace", "Backspace"), 0x2E => ("Delete", "Delete"),
        0x24 => ("Home", "Home"), 0x23 => ("End", "End"), 0x21 => ("PageUp", "PageUp"), 0x22 => ("PageDown", "PageDown"),
        0x25 => ("ArrowLeft", "ArrowLeft"), 0x26 => ("ArrowUp", "ArrowUp"), 0x27 => ("ArrowRight", "ArrowRight"), 0x28 => ("ArrowDown", "ArrowDown"),
        _ => throw new ToolError("This key is not supported by the page-only keyboard. Use letters, digits, modifiers, Enter, Escape, Tab, Space, editing or arrow keys."),
    };

    private static int Modifier(ushort vk) => vk switch { 0x10 or 0xA0 or 0xA1 => 8, 0x11 or 0xA2 or 0xA3 => 2, 0x12 or 0xA4 or 0xA5 => 1, _ => 0 };

    private static string KeysPage(ToolCtx c, CdpTarget tab)
    {
        string[] names = c.Need("keys").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length is 0 or > 40) throw new ToolError("Browser key takes 1 to 40 chords per sequence.");
        var sequences = names.Select(KeyMap.ParseCombo).ToList();
        int repeat = Math.Clamp(c.Int("repeat", 1), 1, 100), interval = Math.Clamp(c.Int("interval_ms", 120), 30, 2000);
        foreach (var (name, sequence) in names.Zip(sequences))
        {
            if (c.Desk.Cfg.Keys.Deny.Any(d => KeyMap.Canonical(d) == KeyMap.Canonical(name))) throw ToolError.Refused("Refused by policy: this key chord is denied.");
            if (sequence.Length > 5 || sequence.Count(v => !KeyMap.IsModifier(v)) != 1) throw new ToolError("Each browser chord needs one page key and optional modifiers.");
            if (sequence.Any(v => v is 0x5B or 0x5C) || sequence.Any(v => v is 0x12 or 0xA4 or 0xA5) ||
                sequence.Any(v => v is 0x11 or 0xA2 or 0xA3) && sequence.Any(v => v is 0x57 or 0x54 or 0x4E or 0x4C or 0x09 or 0x43 or 0x58 or 0x56))
                throw new ToolError("Page-only keys do not send window, tab, address-bar or clipboard shortcuts. Use browser close/open/navigate/read/type for those operations.");
            foreach (var vk in sequence) _ = BrowserKey(vk, false);
        }
        for (int i = 0; i < repeat; i++)
            foreach (var sequence in sequences)
            {
                c.Ct.ThrowIfCancellationRequested(); c.Desk.Guard.EnsureRunning();
                var held = new List<ushort>();
                int mods = 0;
                try
                {
                    foreach (var vk in sequence.OrderByDescending(KeyMap.IsModifier))
                    {
                        mods |= Modifier(vk); var key = BrowserKey(vk, (mods & 8) != 0);
                        tab.Call("Input.dispatchKeyEvent", new JsonObject { ["type"] = "rawKeyDown", ["key"] = key.key, ["code"] = key.code, ["windowsVirtualKeyCode"] = vk, ["modifiers"] = mods });
                        held.Add(vk);
                        if (!KeyMap.IsModifier(vk) && (mods & 3) == 0 && (vk is >= 0x30 and <= 0x5A or 0x20 or 0x0D))
                            tab.Call("Input.dispatchKeyEvent", new JsonObject { ["type"] = "char", ["key"] = key.key, ["text"] = vk == 0x0D ? "\r" : key.key, ["modifiers"] = mods });
                    }
                }
                finally
                {
                    foreach (var vk in held.AsEnumerable().Reverse())
                    {
                        mods &= ~Modifier(vk); var key = BrowserKey(vk, (mods & 8) != 0);
                        try { tab.Call("Input.dispatchKeyEvent", new JsonObject { ["type"] = "keyUp", ["key"] = key.key, ["code"] = key.code, ["windowsVirtualKeyCode"] = vk, ["modifiers"] = mods }); } catch (ToolError) { }
                    }
                }
                if (c.Ct.WaitHandle.WaitOne(interval)) c.Ct.ThrowIfCancellationRequested();
            }
        return $"sent {repeat * names.Length} page key chord(s) through DevTools";
    }
}
