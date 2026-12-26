using System.Text.Json.Nodes;
using Argus.Core;
using Argus.Safety;
using Argus.Tools;

namespace Argus.Mcp;

/// <summary>
/// Builds one fully wired MCP session: tools, observers, feed. Several sessions of one daemon share a
/// <see cref="SessionEnv"/> but keep their own protocol state, approvals and audit id.
/// </summary>
internal static class SessionSetup
{
    public static McpServer Create(SessionEnv env, string instructions, Action<JsonObject>? send = null, bool sharedDesk = false)
    {
        var cfg = env.Cfg;
        var desk = env.Desk;
        var guard = env.Guard;
        var audit = new Audit(cfg);
        var server = new McpServer(desk, audit, instructions, send, sharedDesk);
        server.Activity += item =>
        {
            env.Touch();
            env.Busy(item["phase"]?.ToString() == "start");
            env.Hub?.Notify(item);
        };
        server.BeforeFirstCall = () => env.BeforeFirstCall(server.ClientName, audit.SessionId);
        server.CallCompleted += (ctx, _) =>
        {
            var recorder = env.Recorder;
            if (!recorder.Enabled || ctx.Tool is not ("click" or "drag" or "scroll") || ctx.ObservationHwnd == IntPtr.Zero || !Native.IsWindow(ctx.ObservationHwnd)) return;
            var window = desk.Wins.Info(ctx.ObservationHwnd);
            // A desktop window capture cannot apply URL/frame policy. Only browser-tool screenshots may expose web content.
            bool web = window.Class.StartsWith("Chrome", StringComparison.Ordinal) || window.Class.StartsWith("Mozilla", StringComparison.Ordinal)
                || new[] { "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "yandex", "arc" }.Contains(Path.GetFileNameWithoutExtension(window.Process).ToLowerInvariant());
            recorder.AfterAction(ctx.Tool, desk, window, audit.SessionId, ctx.ActionId, sensitiveSource: web || guard.Halted);
        };
        server.BeforeRun = Expectations.Validate; // expect={…} on actions: checked before, evaluated after
        server.AfterRun = Expectations.Apply;
        server.CallStarting = env.Focus.Begin;
        server.CallFinished = env.Focus.End;
        Observe.Register(server);
        Actions.Register(server);
        SystemTools.Register(server);
        BrowserTools.Register(server);
        Tables.Register(server);
        Audio.Register(server);
        RegisterTestHooks(server, guard);
        return server;
    }

    private static void RegisterTestHooks(McpServer server, IGuard guard)
    {
        if (Environment.GetEnvironmentVariable("ARGUS_TEST_HOOKS") != "1") return;
        int linksStopWatcher = 0;
        // Lets the automated suite exercise the emergency stop without a physical key press. Hidden from tools/list.
        server.Register(new ToolDef("__halt_toggle", "", "", new JsonObject { ["type"] = "object" }, true, false,
            _ => { guard.ToggleForTest(); Thread.Sleep(150); return ToolResult.Of("halted=" + guard.Halted); }));
        // Isolated acceptance test: wait for a fixture signal, then request STOP on this Guard only.
        // This hook is available solely when ARGUS_TEST_HOOKS=1 and never resumes the Guard.
        server.Register(new ToolDef("__halt_on_signal", "", "", new JsonObject { ["type"] = "object" }, true, false,
            ctx =>
            {
                if (!Guid.TryParseExact(ctx.Need("id"), "N", out var signalId)) throw new ToolError("Invalid test signal id.");
                if (Interlocked.Exchange(ref linksStopWatcher, 1) != 0) throw new ToolError("A test stop watcher is already armed.");
                string signal = Path.Combine(Path.GetTempPath(), "ArgusLinksTestSignals", signalId.ToString("N") + ".signal");
                _ = Task.Run(async () =>
                {
                    for (int i = 0; i < 200 && !guard.Halted; i++)
                    {
                        if (File.Exists(signal)) { guard.RequestStop("isolated test fixture"); break; }
                        await Task.Delay(100);
                    }
                });
                return ToolResult.Of("test stop armed");
            }));
        server.Register(new ToolDef("__sample_noise", "", "", new JsonObject { ["type"] = "object" }, true, false,
            _ =>
            {
                var fg = Native.GetForegroundWindow();
                var rect = Rectangle.Intersect(WinMgr.BoundsOf(fg), WinMgr.VirtualScreen());
                var sb = new System.Text.StringBuilder($"fg {Native.WindowText(fg)} {rect}\n");
                int w = Math.Max(1, rect.Width / 8);
                var prev = ScreenCap.SampleFast(rect);
                for (int i = 0; i < 12; i++)
                {
                    Thread.Sleep(25);
                    var cur = ScreenCap.SampleFast(rect);
                    var idx = Enumerable.Range(0, Math.Min(prev.Length, cur.Length)).Where(k => prev[k] != cur[k]).ToList();
                    sb.Append($"{idx.Count} diffs; at px: {string.Join(" ", idx.Take(6).Select(k => $"{rect.X + k % w * 8},{rect.Y + k / w * 8}"))}\n");
                    prev = cur;
                }
                return ToolResult.Of(sb.ToString());
            }));
        // Through the ordinary input path into the dry-run helper of the test suite; refused when that helper is not there.
        server.Register(new ToolDef("__admin_probe", "", "", new JsonObject { ["type"] = "object" }, true, false,
            c =>
            {
                if (!AdminBroker.StatsForTest().Contains("\"dry\":true")) throw new ToolError("no dry-run helper");
                c.Desk.Input.KeyDown(0x87); // F24
                if (!c.Bool("hold")) c.Desk.Input.KeyUp(0x87);
                return ToolResult.Of(AdminBroker.StatsForTest());
            }));
        server.Register(new ToolDef("__hold_input", "", "", new JsonObject { ["type"] = "object" }, false, false,
            c => { Thread.Sleep(c.Int("ms", 1000)); return ToolResult.Of("held the input"); })); // takes the cross-process input lock like any input tool
        server.Register(new ToolDef("__user_input_after", "", "", new JsonObject { ["type"] = "object" }, true, false,
            c => { int ms = c.Int("ms", 300); _ = Task.Delay(ms).ContinueWith(_ => guard.SimulateUserInputForTest()); return ToolResult.Of($"user input scheduled in {ms} ms"); }));
    }
}
