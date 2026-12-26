using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Argus.Core;
using Microsoft.Win32.SafeHandles;

namespace Argus.Safety;

/// <summary>
/// Input for windows that run as administrator. Windows drops input a normal program sends them, so the person can let
/// Argus start one small helper with administrator rights: Windows asks with its own UAC prompt, which no program can
/// answer. Only input goes through the helper (keys, mouse, focus and window messages); the shell, files, the browser
/// and everything else stay in this process with normal rights. The helper belongs to this one process: it ends with
/// it, or after half an hour without use.
/// </summary>
public static class AdminBroker
{
    internal const string HelperArg = "--admin-input";
    internal const string DryArg = "--dry-run";
    private const int RetryAfterDeclineMs = 120_000;

    private static readonly object Gate = new();
    private static Link? _link;
    private static long _declinedAt = long.MinValue;

    public static bool Active => Volatile.Read(ref _link) is { Alive: true };

    /// <summary>The suite starts the helper without administrator rights; that helper only counts what it is told to send.</summary>
    private static string TestMode => Environment.GetEnvironmentVariable("ARGUS_TEST_HOOKS") == "1" ? Environment.GetEnvironmentVariable("ARGUS_TEST_ADMIN") ?? "" : "";

    /// <summary>Ask Windows to ask the person. Returns once the helper is connected; throws when the answer is no.</summary>
    public static void Start(IGuard guard, bool quickStop, CancellationToken ct)
    {
        lock (Gate)
        {
            if (Active) return;
            if (_declinedAt != long.MinValue && Environment.TickCount64 - _declinedAt < RetryAfterDeclineMs)
                throw ToolError.NotApproved("The person declined administrator rights a moment ago, so they were not asked again. Tell them what you wanted to do; do not look for another way.");
            string test = TestMode;
            if (test == "decline") { _declinedAt = Environment.TickCount64; throw Declined(); }

            string exe = Environment.ProcessPath ?? throw new ToolError("Argus does not know its own path, so it cannot start the helper.");
            string name = "argus-admin-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
            Process? helper = null;
            try
            {
                var start = new ProcessStartInfo(exe) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(exe) };
                if (test == "") start.Verb = "runas";
                start.Arguments = $"{HelperArg} {name} {Environment.ProcessId}" + (quickStop ? " --quick-stop" : "") + (test == "" ? "" : " " + DryArg);
                try { helper = Process.Start(start); }
                catch (Win32Exception e) when (e.NativeErrorCode == 1223) { _declinedAt = Environment.TickCount64; throw Declined(); }
                catch (Win32Exception e) { throw new ToolError($"Windows could not start the administrator helper: {e.Message}"); }
                if (helper == null) throw new ToolError("Windows did not start the administrator helper.");

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(15_000);
                try { pipe.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new ToolError("The administrator helper started but did not connect. This happens when the prompt was answered with another Windows account: the helper must run under the account Argus runs under.");
                }
                // The pipe name is on a command line others can read: only the process Windows just started may speak on it.
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != (uint)helper.Id)
                    throw new ToolError("Another process answered instead of the administrator helper; it was refused.");
                if (test == "" && !Elevation.AboveUs(pid))
                    throw new ToolError("The helper did not get administrator rights, so windows running as administrator still cannot be driven.");
                Volatile.Write(ref _link, new Link(pipe, guard));
                Log.Info($"administrator helper started for this session: process {pid}");
            }
            catch { pipe.Dispose(); throw; }
            finally { helper?.Dispose(); }
        }
    }

    private static ToolError Declined() =>
        ToolError.NotApproved("The person did not allow administrator rights in the Windows prompt. Nothing was done. Tell them what you wanted to do; do not look for another way.");

    /// <summary>Send through the helper. False: there is no helper, the caller sends the input itself.</summary>
    internal static bool TrySend(Native.INPUT[] inputs)
    {
        if (Volatile.Read(ref _link) is not { Alive: true } link) return false;
        var data = MemoryMarshal.AsBytes(inputs.AsSpan());
        var r = link.Request(new JsonObject { ["op"] = "input", ["data"] = Convert.ToBase64String(data) });
        if (!Ok(r)) throw new ToolError("Windows rejected the synthetic input even with administrator rights. This happens on the secure desktop (UAC prompt / lock screen); a human has to handle that window.");
        return true;
    }

    /// <summary>A window operation done by the helper: focus, close, show, place, layout. False when there is no helper or Windows refused.</summary>
    internal static bool TryWindow(string op, IntPtr hwnd, params long[] args)
    {
        if (Volatile.Read(ref _link) is not { Alive: true } link) return false;
        return Ok(link.Request(new JsonObject { ["op"] = op, ["hwnd"] = hwnd.ToInt64(), ["args"] = new JsonArray([.. args.Select(a => (JsonNode)a)]) }));
    }

    /// <summary>Test hook: what a dry-run helper was asked to do.</summary>
    internal static string StatsForTest() => Volatile.Read(ref _link) is { Alive: true } link ? link.Request(new JsonObject { ["op"] = "stats" }).GetRawText() : "no helper";

    private static bool Ok(JsonElement r) => r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    /// <summary>This process's end of the pipe: one request at a time, and what the person does in administrator windows.</summary>
    private sealed class Link
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly StreamWriter _writer;
        private readonly IGuard _guard;
        private readonly object _gate = new();
        private readonly BlockingCollection<JsonElement> _replies = new();
        private volatile bool _closed;
        private int _seq;
        private long _lastRequest = Environment.TickCount64;

        public bool Alive => !_closed;

        public Link(NamedPipeServerStream pipe, IGuard guard)
        {
            _pipe = pipe; _guard = guard;
            _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            new Thread(Read) { IsBackground = true, Name = "admin-helper-read" }.Start();
        }

        private void Read()
        {
            try
            {
                using var reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                while (reader.ReadLine() is { } line)
                {
                    using var doc = JsonDocument.Parse(line);
                    var m = doc.RootElement;
                    if (m.TryGetProperty("id", out _)) { _replies.Add(m.Clone()); continue; }
                    if (m.TryGetProperty("stop", out _))
                    {
                        // Esc Esc counts only while the agent is working, like everywhere else.
                        if (Environment.TickCount64 - Volatile.Read(ref _lastRequest) < 120_000) _guard.RequestStop("Esc Esc in an administrator window");
                        continue;
                    }
                    if (m.TryGetProperty("user", out _))
                        _guard.NotePhysicalInput(m.GetProperty("key").GetBoolean(), m.GetProperty("button").GetBoolean(), m.GetProperty("travel").GetInt32());
                }
            }
            catch (Exception e) { Log.Debug("administrator helper: " + e.Message); }
            finally { Close("it ended"); }
        }

        public JsonElement Request(JsonObject msg)
        {
            lock (_gate)
            {
                if (_closed) throw Gone();
                int id = ++_seq;
                msg["id"] = id;
                Volatile.Write(ref _lastRequest, Environment.TickCount64);
                try { _writer.WriteLine(msg.ToJsonString()); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { Close("the pipe broke"); throw Gone(); }
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 5000 && !_closed)
                    if (_replies.TryTake(out var r, 100) && r.GetProperty("id").GetInt32() == id) return r;
                Close("it did not answer");
                throw Gone();
            }
        }

        private static ToolError Gone() => new("The administrator helper ended, so this input may not have arrived. Check with see. window(action=allow_admin) asks the person for it again.");

        private void Close(string why)
        {
            if (_closed) return;
            _closed = true;
            Log.Info("administrator helper: " + why);
            try { _pipe.Dispose(); } catch { }
        }
    }
}

/// <summary>The other end: the small elevated process. It does input for the one Argus process that started it, and nothing else.</summary>
internal static class AdminHelper
{
    private const int IdleExitMs = 30 * 60_000, MaxInputs = 64;

    private static readonly HashSet<ushort> HeldKeys = [];
    private static readonly HashSet<uint> HeldButtons = []; // the "up" flag of each button that is down
    private static bool _dry, _quickStop;
    private static int _received;
    private static long _lastUse = Environment.TickCount64;

    // What the person did since the last report. Hooks must return at once, so a separate thread sends it.
    private static int _keys, _buttons, _travel, _moves;
    private static volatile bool _stop;
    private static Native.HookProc? _kb, _mouse; // keep the delegates alive

    public static int Run(string[] args)
    {
        Native.FreeConsole();
        if (args.Length < 2 || !args[0].StartsWith("argus-admin-", StringComparison.Ordinal) || !uint.TryParse(args[1], out uint parent)) return 2;
        _dry = args.Contains(AdminBroker.DryArg);
        _quickStop = args.Contains("--quick-stop");

        using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut, PipeOptions.Asynchronous);
        try { pipe.Connect(5000); } catch { return 3; }
        // Serve only the Argus process that started this one: same executable, and really the owner of this pipe.
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || server != parent) return 4;
        if (!string.Equals(Native.ProcessPath(parent), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return 4;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ReleaseHeld();

        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        var writeGate = new object();
        void Write(JsonObject o) { lock (writeGate) writer.WriteLine(o.ToJsonString()); }

        new Thread(() =>
        {
            try { using var p = Process.GetProcessById((int)parent); p.WaitForExit(); } catch { }
            Environment.Exit(0);
        }) { IsBackground = true, Name = "parent-watch" }.Start();

        if (!_dry)
        {
            var hooks = new Thread(() => { InstallHooks(); Application.Run(); }) { IsBackground = true, Name = "hooks" };
            hooks.SetApartmentState(ApartmentState.STA);
            hooks.Start();
        }
        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    Thread.Sleep(15);
                    if (_stop) { _stop = false; Write(new JsonObject { ["stop"] = true }); }
                    int keys = Interlocked.Exchange(ref _keys, 0), buttons = Interlocked.Exchange(ref _buttons, 0);
                    int travel = Interlocked.Exchange(ref _travel, 0), moves = Interlocked.Exchange(ref _moves, 0);
                    if (keys + buttons + moves > 0) Write(new JsonObject { ["user"] = true, ["key"] = keys > 0, ["button"] = buttons > 0, ["travel"] = travel });
                    if (Environment.TickCount64 - Volatile.Read(ref _lastUse) > IdleExitMs) Environment.Exit(0);
                }
            }
            catch { Environment.Exit(0); }
        }) { IsBackground = true, Name = "report" }.Start();

        try
        {
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            while (reader.ReadLine() is { } line)
            {
                Volatile.Write(ref _lastUse, Environment.TickCount64);
                using var doc = JsonDocument.Parse(line);
                var reply = new JsonObject { ["id"] = doc.RootElement.GetProperty("id").GetInt32() };
                try { reply["ok"] = Handle(doc.RootElement, reply); }
                catch (Exception e) { reply["ok"] = false; reply["error"] = e.GetType().Name; }
                Write(reply);
            }
        }
        catch { /* the session is gone */ }
        ReleaseHeld();
        return 0;
    }

    private static bool Handle(JsonElement m, JsonObject reply)
    {
        string op = m.GetProperty("op").GetString() ?? "";
        if (op == "stats")
        {
            reply["received"] = _received; reply["dry"] = _dry; reply["pid"] = Environment.ProcessId;
            lock (HeldKeys) reply["held"] = HeldKeys.Count + HeldButtons.Count;
            return true;
        }
        if (op == "input")
        {
            var bytes = Convert.FromBase64String(m.GetProperty("data").GetString() ?? "");
            int size = Marshal.SizeOf<Native.INPUT>();
            if (bytes.Length == 0 || bytes.Length % size != 0 || bytes.Length / size > MaxInputs) return false;
            var inputs = MemoryMarshal.Cast<byte, Native.INPUT>(bytes).ToArray();
            if (inputs.Any(i => i.type is not (Native.INPUT_MOUSE or Native.INPUT_KEYBOARD))) return false;
            Track(inputs);
            return Send(inputs);
        }
        var hwnd = new IntPtr(m.GetProperty("hwnd").GetInt64());
        var a = m.GetProperty("args").EnumerateArray().Select(x => x.GetInt64()).ToArray();
        if (_dry) { _received++; return true; }
        if (!Native.IsWindow(hwnd)) return false;
        switch (op)
        {
            case "focus":
                if (Native.IsIconic(hwnd)) { Native.ShowWindow(hwnd, Native.SW_RESTORE); Thread.Sleep(120); }
                if (WinMgr.FocusWithoutInput(hwnd)) return true;
                // An Alt tap makes this process the last input owner, which unlocks SetForegroundWindow.
                Send([Key(0x12, 0), Key(0x12, Native.KEYEVENTF_KEYUP)]);
                return WinMgr.FocusWithoutInput(hwnd);
            case "close": return Native.PostMessageW(hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            case "show":
                if (a[0] is not (Native.SW_MINIMIZE or Native.SW_MAXIMIZE or Native.SW_RESTORE)) return false;
                Native.ShowWindow(hwnd, (int)a[0]);
                return true;
            case "place": return Native.SetWindowPos(hwnd, IntPtr.Zero, (int)a[0], (int)a[1], (int)a[2], (int)a[3], Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            case "layout": return Native.PostMessageW(hwnd, Native.WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, new IntPtr(a[0]));
            default: return false;
        }
    }

    private static Native.INPUT Key(ushort vk, uint flags)
    {
        var i = new Native.INPUT { type = Native.INPUT_KEYBOARD };
        i.u.ki.wVk = vk; i.u.ki.dwFlags = flags;
        return i;
    }

    private static bool Send(Native.INPUT[] inputs)
    {
        _received += inputs.Length;
        return _dry || Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>()) == inputs.Length;
    }

    private static void Track(Native.INPUT[] inputs)
    {
        lock (HeldKeys)
            foreach (var i in inputs)
            {
                if (i.type == Native.INPUT_KEYBOARD)
                {
                    if (i.u.ki.wVk == 0) continue; // a Unicode packet, not a key
                    if ((i.u.ki.dwFlags & Native.KEYEVENTF_KEYUP) != 0) HeldKeys.Remove(i.u.ki.wVk); else HeldKeys.Add(i.u.ki.wVk);
                    continue;
                }
                foreach (var (down, up) in new[] { (Native.MOUSEEVENTF_LEFTDOWN, Native.MOUSEEVENTF_LEFTUP), (Native.MOUSEEVENTF_RIGHTDOWN, Native.MOUSEEVENTF_RIGHTUP), (Native.MOUSEEVENTF_MIDDLEDOWN, Native.MOUSEEVENTF_MIDDLEUP) })
                {
                    if ((i.u.mi.dwFlags & down) != 0) HeldButtons.Add(up);
                    if ((i.u.mi.dwFlags & up) != 0) HeldButtons.Remove(up);
                }
            }
    }

    /// <summary>The session can vanish mid-drag: never leave a key or button down.</summary>
    private static void ReleaseHeld()
    {
        Native.INPUT[] ups;
        lock (HeldKeys)
        {
            ups = [.. HeldKeys.Select(k => Key(k, Native.KEYEVENTF_KEYUP | (KeyMap.IsExtended(k) ? Native.KEYEVENTF_EXTENDEDKEY : 0))),
                .. HeldButtons.Select(up => { var i = new Native.INPUT { type = Native.INPUT_MOUSE }; i.u.mi.dwFlags = up; return i; })];
            HeldKeys.Clear(); HeldButtons.Clear();
        }
        if (ups.Length > 0) Send(ups);
    }

    /// <summary>
    /// Hooks of a normal process do not see input that goes to an administrator window. Without these, the person could
    /// not take over or press Esc Esc there.
    /// </summary>
    private static void InstallHooks()
    {
        long escAt = 0;
        bool escReleased = true;
        _kb = (code, w, l) =>
        {
            if (code >= 0)
            {
                uint vk = (uint)Marshal.ReadInt32(l, 0), scan = (uint)Marshal.ReadInt32(l, 4), flags = (uint)Marshal.ReadInt32(l, 8);
                bool fakeCtrl = vk == 0xA2 && scan == 0x21D; // Windows emits it around AltGr
                if ((flags & Native.LLKHF_INJECTED) == 0 && !fakeCtrl)
                {
                    bool down = w.ToInt32() is 0x100 or 0x104;
                    if (down) Interlocked.Increment(ref _keys);
                    if (vk == 0x1B && _quickStop)
                    {
                        long now = Environment.TickCount64;
                        if (!down) escReleased = true;
                        else
                        {
                            // Over a normal window the shared host sees the same keys and stops by itself.
                            if (escReleased && now - escAt < 450 && ForegroundIsAdmin()) { escAt = 0; _stop = true; }
                            else if (escReleased) escAt = now;
                            escReleased = false;
                        }
                    }
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        };
        _mouse = (code, w, l) =>
        {
            if (code >= 0 && ((uint)Marshal.ReadInt32(l, 12) & Native.LLMHF_INJECTED) == 0)
            {
                if (w.ToInt32() == 0x200)
                {
                    Interlocked.Increment(ref _moves);
                    if (ForegroundIsAdmin())
                    {
                        Native.GetCursorPos(out var cur);
                        Interlocked.Add(ref _travel, Math.Abs(Marshal.ReadInt32(l, 0) - cur.X) + Math.Abs(Marshal.ReadInt32(l, 4) - cur.Y));
                    }
                }
                else Interlocked.Increment(ref _buttons);
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        };
        var mod = Native.GetModuleHandleW(null);
        Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _kb, mod, 0);
        Native.SetWindowsHookExW(Native.WH_MOUSE_LL, _mouse, mod, 0);
    }

    private static IntPtr _fg;
    private static bool _fgAdmin;
    private static bool ForegroundIsAdmin()
    {
        var fg = Native.GetForegroundWindow();
        if (fg != _fg) { Native.GetWindowThreadProcessId(fg, out uint pid); _fgAdmin = Elevation.IsAdmin(pid); _fg = fg; }
        return _fgAdmin;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
