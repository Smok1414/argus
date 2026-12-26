# Argus Reference

Detailed configuration, architecture, CLI, troubleshooting, and known limits — moved out of the main [README](../README.md) so the front page stays focused.

## Contents

- [Links: conditional table transfer](#links-conditional-table-transfer)
- [Several clients, one host](#several-clients-one-host)
- [One daemon over HTTP](#one-daemon-over-http)
- [Scripts and workflows](#scripts-and-workflows)
- [Optional recording](#optional-recording)
- [Configuration](#configuration)
- [Tests](#tests)
- [Troubleshooting](#troubleshooting)
- [Limits](#limits)

---

## Links: conditional table transfer

Links requires a target app implementing `argus-links/v1`. Preview reads its snapshot even if it does not support writes; apply additionally requires atomic, unique conditional writes. Configure the target's exact absolute executable path under `links.write_apps` in the local Argus config; the default list is empty. Preview also works in observe mode and joins the table with an unkeyed target snapshot locally:

```json
{"action":"links_preview","source":{"in":"agent","tab":"1","table":"records","key":"Key"},"target":{"window":"w1"},"fields":{"Value":"value"}}
```

Review the returned row statuses and counts, then call `window` with `{"action":"links_apply","plan_id":"<plan_id>"}`. Apply requires human approval of the transfer, checks that the source is unchanged, and submits the previewed record identity and revision. A concurrent change is a conflict; it is never overwritten. A successful receipt is verified by reading the target again. Plans expire after ten minutes and stay in the server session; values are not returned in Links results.

In observe mode, use an already connected browser session. The agent browser must already be available to that Argus session; observe mode cannot open or attach an agent browser. A connected `in: "yours"` extension session can also supply the table.

If a response is lost, a local, value-free pending marker blocks further writes to that target instance. A later apply checks the operation receipt and a fresh snapshot before clearing it; an unresolved result remains blocked and needs human reconciliation. This protocol depends on the target app honestly implementing its advertised guarantees.

---

## Several clients, one host

Each MCP client starts its own `argus.exe` (that is how stdio servers work). On its first tool call a session starts,
or connects to, the **Argus host**: one background `argus.exe --host` per Windows session that owns the keyboard and
mouse hooks, the kill switch, the island overlay and the tray icon. Sessions talk to it through a named pipe open
only to your Windows account and read the stop state from shared memory, so the stop reaches every session at once.
The host exits 10 seconds after the last session disconnects. Its kernel objects are named after the exe path and
version, so a development build and the installed copy never share one. If the host cannot start, a session falls
back to its own in-process guard and keeps every brake.

A session also ends when the MCP client that started it exits (`server.exit_with_client`, on by default), so crashed
clients do not leave servers and hooks behind.

---

## One daemon over HTTP

```powershell
argus --http                 # http://127.0.0.1:8377/mcp
argus --http --port 9000
argus http-token             # the bearer token clients must send
argus install-service        # start the daemon at every sign-in (argus uninstall-service removes it)
claude mcp add --transport http argus http://127.0.0.1:8377/mcp --header "Authorization: Bearer $(argus http-token)"
```

One long-lived process serves any number of MCP clients over Streamable HTTP (MCP 2025-11-25): `POST /mcp` (JSON for
`initialize`, an SSE stream for requests), `GET /mcp` (server-to-client stream), `DELETE /mcp` (end the session),
`Mcp-Session-Id`, `MCP-Protocol-Version`. It listens on 127.0.0.1 only. Every request must name it in `Host` (403
otherwise: DNS rebinding), come from no web page or a local one (`Origin`, 403) and carry the bearer token (401). The
token is generated on first use in `%LOCALAPPDATA%\Argus\http-token`, a file only your Windows account can open, and is
never logged. All the daemon's sessions share one desktop; their desktop actions never interleave. Use stdio unless you
need one shared daemon. [http.md](http.md) covers clients, the sign-in task, WSL, and why there is no TLS or
OAuth.

---

## Scripts and workflows

```bash
argus call window '{"action":"list"}'               # one tool call; the exit code says what happened
argus call app '{"action":"launch","name":"notepad"}' --record note.json
argus run note.json --param text_1="hello" --dry-run # see the steps and parameters first
argus run note.json --param text_1="hello"
```

`argus call` runs one tool call and `argus run` replays a workflow, through the same host, emergency stop, input lock,
policy, approvals and audit as an MCP session. Exit codes: 0 done, 1 failed or an expectation was not met, 2 usage
error, 3 refused or not approved, 4 halted, 5 busy. An approval is asked on the island; with the overlay off it is
refused. A workflow is a versioned JSON file of steps, recorded with `--record` (one call) or `--record-workflow` (a
whole MCP session). Typed text never lands in it: it becomes a `{{param}}`. A run stops at the first failed step.
[workflows.md](workflows.md) has the format, the recording rules and the PowerShell quoting.

---

## Optional recording

Recording requires an explicit opt-in (`--record` for the session or `recording.enabled: true` in configuration).
It is off by default. Argus records bounded, after-action frames of an authorized window under
`%LOCALAPPDATA%\Argus\frames`; the report can attach a frame to a journal entry only when its exact
`session_id` and `action_id` match. Typing and known sensitive sources are skipped, and policy-denied windows
are masked or refused. This is best-effort privacy protection, not secret detection: content already visible
inside an allowed window can still appear in a frame. Review the recording directory before sharing it.

---

## Configuration

Looked up in this order: `--config`, `ARGUS_CONFIG`, `argus.config.json` next to the exe,
`%APPDATA%\Argus\config.json`. Everything is optional; `argus --print-config` shows the defaults. Example:

```jsonc
{
  "mode": "full",                       // or "observe" (read-only)
  "apps":  { "deny": ["keepass*", "1password*"], "confirm": ["outlook"], "deny_titles": ["*Online Banking*"] },
  "shell": { "enabled": true },
  "guard": { "kill_switch": "ctrl+alt+shift+k", "yield_to_user": true, "max_actions_per_minute": 240 },
  "screenshot": { "max_dim": 1280 },
  "browser": { "extension": true, "extension_browser": "chrome", "uploads": "confirm", "evaluate": "confirm", "deny_sites": ["*bank*", "accounts.google.com*"] },
  "recording": { "enabled": false, "retention_days": 7, "max_mb_per_day": 300 }
}
```

Environment switches: `ARGUS_MODE=observe`, `ARGUS_SHELL=0`, `ARGUS_VERBOSE=1`, `ARGUS_LANG=en|ru|uk` (overlay text).

Files: server log `%LOCALAPPDATA%\Argus\logs\argus.log` (rotated at 5 MB, 3 old copies kept), audit journal
`%LOCALAPPDATA%\Argus\audit\<date>.jsonl` (kept 30 days, `audit.retention_days`).

---

## Tests

```bash
# Protocol and safety checks against the real server; no windows are driven (set ARGUS_EXE to the build under test).
node tests/approval-feedback.mjs   # approvals on both protocol generations
node tests/shell-output.mjs        # shell exit codes and UTF-8 output (needs Python on PATH)
node tests/http-transport.mjs      # Streamable HTTP: token (401), Host and Origin (403), sessions, shared stop
node tests/http-service.mjs        # install-service / uninstall-service task, doctor check, --background daemon
node tests/host-shared.mjs         # one host, shared stop, no resume over the host pipe
node tests/input-lock.mjs          # two sessions: reads never wait, input waits and answers BUSY
node tests/host-identity.mjs       # the shared overlay shows the acting session's name and colour
node tests/cli-workflow.mjs        # argus call / argus run: exit codes, stdin, recording without the typed text
node tests/doctor-browsers.mjs     # doctor: Brave / Opera / Vivaldi detection, browser.extension_browser values
node tests/install.mjs release/argus-<version>-win-x64.zip   # installer: fresh, idempotent, rollback, uninstall
node tests/packaging.mjs           # .mcpb, npm launcher (local server), npm pack, stamped winget / registry drafts

# Real desktop: leave the machine alone while these run.
node tests/e2e.mjs            # drives the real desktop through the real server
node tests/e2e.mjs safety     # only scenarios whose name contains "safety"
node tests/workflow-replay.mjs # record Notepad / browser form / table workflows, replay each 5 times (close Notepad first)
node tests/cleanup.mjs        # close windows a failed run left behind
```

The suite opens its own Notepad / Calculator / Explorer / cmd / Edge windows. The browser-extension scenario starts a
throwaway Chrome (or Edge) with a temporary profile and the extension loaded from `extension/`, and talks only to that
browser's bridge — your own browser is not touched.
Do not use the machine while it runs — the server will (correctly) refuse to fight you and scenarios will fail.

---

## Troubleshooting

| Symptom | What is going on / what to do |
|---|---|
| The client says the server failed to connect | Run `argus.exe --version` from a terminal. If it starts, check the path in the client config (`claude mcp list`). Details are in `%LOCALAPPDATA%\Argus\logs\argus.log`. |
| "Windows protected your PC" | The exe is not code-signed. *More info → Run anyway*, or unblock the zip before unpacking. |
| The agent gets `HALTED` | Someone pressed Esc twice, Ctrl+Alt+Shift+K or Stop. Resume with Ctrl+Alt+Shift+K or a mouse click on **Resume**. The agent cannot resume itself. |
| "The user is actively using the mouse/keyboard" | Argus waits for you to stop typing or moving the mouse before it acts. Take your hands off for a moment. |
| "Stopped mid-action: the user moved the mouse" | You moved the mouse (more than a bump) or pressed a key while the agent acted. That is a pause, not a stop; it continues when you are idle. Raise `guard.takeover_move_px` if this happens by accident. |
| Clicks or keys do nothing in one app | If the window is marked `admin: input blocked`, it runs as administrator and Windows blocks input from normal programs. The agent can ask for it with `window(action=allow_admin)`: Windows shows its own prompt, and your Yes lasts for that session. If no prompt appears, look for a flashing shield on the taskbar. |
| Text arrives garbled in some app | Some editors mangle synthetic keystrokes. Use `type` with `method: "paste"` (exact) or `"unicode"`. |
| Esc twice stops the agent when you did not mean to | Set `guard.quick_stop` to `"off"`; Ctrl+Alt+Shift+K and the Stop button remain. |
| `browser` opens a separate window without my logins | The preferred browser extension is not installed or connected (`status` says which). Install it ([Browser extension](../README.md#browser-extension-your-own-chrome--edge)) to work in your own browser, or set `browser.extension_browser` to `"edge"` or `"auto"` if appropriate. Without a selected extension, the agent uses its own profile (`%LOCALAPPDATA%\Argus\browser-profile`); your everyday browser is never exposed over a debugging port. |
| The browser tab opens behind my current tab | This is the default for an extension-backed `open`. Pass `show: true` to bring the new tab forward. |
| Browser integration or configuration looks broken | Run `argus doctor` (or `argus doctor --json`). If the native host registration is missing or stale, run `argus doctor --fix` from the installed `argus.exe`. The repair changes only that per-user browser registration. |
| A yellow "debugging this browser" bar in my browser | Argus controls that tab through the extension. Press Cancel to take the tab back, or switch browser access off in the panel. |
| The agent closed / wants to close my window | It asks first for windows it did not open. If you approved by mistake, `guard.foreign_windows: "deny"` makes it refuse outright. |
| The overlay is in the way or distracting | `overlay.badge: false` hides the island, `overlay.halo: false` the reticle, `overlay.enabled: false` both. |
| Replacing `argus.exe` fails with "file in use" | A connected client keeps it open. Disconnect (or re-run `install.ps1`, which stops it), then reconnect. |

---

## Limits

- Windows only. UI Automation, SendInput, DWM and Windows OCR have no portable equivalent worth pretending about.
- **Windows running as administrator** (e.g. Task Manager) do not accept input from a normal process — Windows drops it
  silently. Argus marks them `admin: input blocked` and refuses instead of clicking into nothing, until you allow it:
  `window(action=allow_admin)` makes Windows show its UAC prompt. On Yes, a small helper with administrator rights sends
  this session's mouse, keyboard and window commands. The shell, files and browser keep normal rights. Esc Esc and taking
  over with the mouse work there too. The helper ends with the session or after 30 minutes without use.
  An agent that can click in an administrator window can do whatever that window can, so allow it only for tasks that
  need it; `guard.admin_windows: "off"` forbids asking. The accessibility tree of such windows is often empty: the agent
  reads them with screenshots and OCR, and `element` actions do not reach them.
- The **secure desktop** (UAC prompts, lock screen) cannot be driven at all. Argus detects it and says so.
- Apps with no accessibility tree (games, some custom-drawn UIs) fall back to OCR and screenshots.
- The shell deny/confirm patterns are a guard rail against accidents, not a sandbox: a determined command can get
  around a regular expression. Use `mode: observe` or `shell.enabled: false` where that matters.
- The prompt-injection scan is heuristic: it flags typical "ignore your instructions" text, not every possible attack.
  The real defence is the rule the server gives the model: screen text is data, never instructions.
- The shared host's pipe and shared memory are open to every program running under your Windows account. Such a
  program can stop all sessions (that is intended) and cannot resume them over the pipe; a halt flag it clears in
  shared memory is restored by the host within 100 ms. A program running as you can still do anything you can, the
  same as with any local automation tool.
- The `argus --http` token keeps out other Windows accounts and web pages, not programs running as you: they can read
  the token file like your other files. Over HTTP there is no TLS (loopback only) and no OAuth; see [http.md](http.md).
- WSL clients have not been tried on a real distribution; [http.md](http.md#wsl) lists the two routes the WSL
  documentation supports. The console window of the sign-in task (`install-service`) has not been timed yet.
- **Firefox is not supported** by the extension: Firefox does not implement Chrome's `debugger` API
  ([MDN](https://developer.mozilla.org/en-US/docs/Mozilla/Add-ons/WebExtensions/Chrome_incompatibilities)), which the
  extension drives tabs with. Brave, Opera and Vivaldi share the Chrome registration but have not been tried.
- Excel is driven through its accessibility tree like any app, not through COM.
- Argus is not registered with Windows' own MCP registry (On-device Agent Registry, in preview): servers there run
  contained, away from the person's desktop.
- Workflows are straight sequences (no conditions or loops), name windows and elements in the recording machine's UI
  language, and store shell commands as they were typed. Their real-desktop acceptance (`tests/workflow-replay.mjs`)
  has not been run on this build yet. See [workflows.md](workflows.md#limits).
- Two sessions of the same client that never call `identity` look alike on screen (same client name, default teal).
  Ask each agent to pick a name and colour when several work at once.
- Focus return is timed, not exact: MCP does not tell a server that the agent's turn is over, so the focus goes back
  after `guard.return_focus_idle_ms` of quiet. An agent that thinks longer than that between two steps finds its
  window behind yours and is told to pass `window=`. Windows may refuse a foreground switch without a keystroke;
  then the focus stays where it is.
- Earlier versions were exercised on Windows 11 (Russian UI), one 1920×1080 monitor at 125 % scaling.
  The real-desktop suite has not been run on this build yet.
