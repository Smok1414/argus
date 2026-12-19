<p align="center"><img src="extension/icons/128.png" width="72" alt=""></p>
<h1 align="center">Argus</h1>
<p align="center"><b>Give your AI agent eyes and hands on Windows.</b><br>
A computer-use MCP server that reads any window as text and tells the agent what every action changed.<br>
No screenshot before and after every click.</p>

<p align="center">
<a href="https://github.com/Smok1414/argus/releases/latest"><img alt="Download" src="https://img.shields.io/badge/Download-Argus%201.0-2dd4bf?style=for-the-badge&labelColor=111110"></a>
</p>
<p align="center">
<img alt="Windows 10/11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-0f9f8c?labelColor=111110">
<img alt="MCP" src="https://img.shields.io/badge/MCP-server-0f9f8c?labelColor=111110">
<img alt="Single exe" src="https://img.shields.io/badge/one%20exe-no%20admin-0f9f8c?labelColor=111110">
<a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-0f9f8c?labelColor=111110"></a>
</p>

<p align="center"><img src="docs/img/hero.png" alt="Argus: an agent clicks through a preferences form while a status island shows what it does and a side panel logs every step" width="860"></p>

<table>
<tr>
<td width="33%" valign="top"><b>6–36× fewer tokens</b><br>The UI is read as a compact text tree with refs, and every action returns a delta. Measured against a screenshot loop on the same tasks (<a href="docs/benchmarks/METHODOLOGY.md">method</a>).</td>
<td width="33%" valign="top"><b>You stay in control</b><br>A status island always shows what the agent does, Stop works from anyone, approvals need a physical click, and risky commands ask first.</td>
<td width="33%" valign="top"><b>Your real browser</b><br>A side-panel extension lets the agent work in your Chrome or Edge with your signed-in sites, and shows a live timeline of every step.</td>
</tr>
</table>

Argus gives an LLM agent eyes and hands on a Windows desktop: windows, mouse, keyboard, apps, browser,
terminal, files. It is built around one idea:

> **The agent should read the UI as text and get told what its action changed — not look at a screenshot before and after every click.**

Every action tool waits for the UI to settle and returns a *delta*: new windows (with their controls),
focus moves, changed values, elements that appeared or vanished — or an explicit `NOTHING CHANGED`.

Status of 1.0.0: the build and the non-desktop protocol tests pass (see [Tests](#tests)); the real-desktop
suite has not been run on this build yet.

```
> click {"target": "checkbox:Subscribe to updates"}
OK click e31 checkbox "Subscribe to updates" at 412,517
~ e31 checkbox "Subscribe to updates" [checked]  (now checked)
```

## Install

Requirements: Windows 10 1903+ or Windows 11 (x64). Nothing else — the release is one self-contained `argus.exe`.

1. Download `argus-1.0.0-win-x64.zip` from the [latest release](https://github.com/Smok1414/argus/releases/latest) and unpack it anywhere.
2. Double-click **`install.cmd`** (or run `powershell -ExecutionPolicy Bypass -File install.ps1`).

The installer copies `argus.exe` to `%LOCALAPPDATA%\Programs\Argus` (no admin rights needed) and
automatically registers it with **Claude Code** when `claude` is available
(`claude mcp add argus --scope user -- <exe>`). When `opencode` is available, it prints a
configuration entry for **opencode**;
add that entry manually to your opencode configuration. Then start a new session, or reconnect the server
(`/mcp` in Claude Code). Run the installer again to update; `install.ps1 -Uninstall` removes the
installed files and its Claude Code registration. Remove the opencode entry manually if you added it.

For opencode, merge this local MCP entry into your configuration, using your installed executable path:

```json
{
  "mcp": {
    "argus": {
      "type": "local",
      "command": ["C:\\Users\\<you>\\AppData\\Local\\Programs\\Argus\\argus.exe"],
      "enabled": true
    }
  }
}
```

> **"Windows protected your PC"?** The exe is not code-signed, so SmartScreen may warn about it the first time.
> Click *More info → Run anyway*, or right-click the zip → *Properties → Unblock* before unpacking.

**Other clients** (Claude Desktop, Cursor, …) — the installer prints the entry; it is the usual stdio one:

```json
{ "mcpServers": { "argus": { "command": "C:\\Users\\<you>\\AppData\\Local\\Programs\\Argus\\argus.exe" } } }
```

It also prints one-click links for **VS Code** (`vscode:mcp/install?…`) and **Cursor**
(`cursor://anysphere.cursor-deeplink/mcp/install?…`) that carry your installed path; each opens the editor, which
asks you to confirm. Registering by hand with Claude Code is one line:

```powershell
claude mcp add argus --scope user -- "$env:LOCALAPPDATA\Programs\Argus\argus.exe"
```

**MCP Bundle.** `release.ps1` also builds `argus-<version>-win-x64.mcpb` (an MCPB 0.3 bundle: the manifest,
`argus.exe`, an icon); clients that support MCP Bundles install the server from that one file. The npm launcher,
winget and MCP Registry entries exist as reviewed drafts in [packaging/](packaging/README.md) and are not
published.

No arguments are needed. `--observe` starts it read-only, `--config <file>` loads a policy file,
`--print-config` prints the effective configuration, and `--version` prints the version.
`argus --http [--port N]` serves every client from one daemon instead (see [One daemon over HTTP](#one-daemon-over-http)).
`argus doctor` checks the local setup without changing it; `argus doctor --json` emits structured checks.
`argus doctor --fix` explicitly repairs the per-user Chrome/Edge native host registration.
Recording is off by default. The CLI adds `--record` as an explicit opt-in for that session; see
[Optional recording](#optional-recording) before enabling it.

### Build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
powershell -ExecutionPolicy Bypass -File release.ps1   # → release\argus-<version>-win-x64.zip (self-contained, ~53 MB exe)
cd src/Argus; dotnet build -c Release                   # dev build (needs the .NET runtime to run)
```

> A connected client keeps `argus.exe` open, so replacing it fails while it runs. The installer stops the
> installed copy for you; for dev builds disconnect first.

## Tools

### Links: conditional table transfer

Links requires a target app implementing `argus-links/v1`. Preview reads its snapshot even if it does not support writes; apply additionally requires atomic, unique conditional writes. Configure the target's exact absolute executable path under `links.write_apps` in the local Argus config; the default list is empty. Preview also works in observe mode and joins the table with an unkeyed target snapshot locally:

```json
{"action":"links_preview","source":{"in":"agent","tab":"1","table":"records","key":"Key"},"target":{"window":"w1"},"fields":{"Value":"value"}}
```

Review the returned row statuses and counts, then call `window` with `{"action":"links_apply","plan_id":"<plan_id>"}`. Apply requires human approval of the transfer, checks that the source is unchanged, and submits the previewed record identity and revision. A concurrent change is a conflict; it is never overwritten. A successful receipt is verified by reading the target again. Plans expire after ten minutes and stay in the server session; values are not returned in Links results.

In observe mode, use an already connected browser session. The agent browser must already be available to that Argus session; observe mode cannot open or attach an agent browser. A connected `in: "yours"` extension session can also supply the table.

If a response is lost, a local, value-free pending marker blocks further writes to that target instance. A later apply checks the operation receipt and a fresh snapshot before clearing it; an unresolved result remains blocked and needs human reconciliation. This protocol depends on the target app honestly implementing its advertised guarantees.

| Tool | What it is for |
|---|---|
| `see` | **Primary sense.** A window as a compact text tree: `e12 button "Save" [disabled]`. Modes: `tree`, `text` (read content), `ocr` (pixels → text with clickable refs). |
| `table` | Read-only structured rows and headers from a visible UI Automation table, grid, or list. It pages only through rows exposed in the current snapshot; virtualized or custom-drawn rows may be missing. |
| `screenshot` | Pixels when text is not enough. Covered windows are captured without raising them. `marks` overlays numbered boxes (N = ref `eN`), `region` zooms into the previous shot. |
| `find` | Locate elements by name/role; falls back to OCR. |
| `wait` | Block until an element/window/text appears or disappears, the screen is stable, or — `until: "change"` — anything in the window changes (returns what changed: a chat reply, a finished download, the opponent's move). |
| `click` `type` `key` `scroll` `drag` | Input. Every action takes `expect` (`{"text": "Saved"}`, `{"window": "Save As"}`, …): if that is not true afterwards the call fails and shows what is there instead. Targets are refs (`e12`, OCR `t3`), names (`"Save"`, `"button:Save"`, `"#automationId"`), or `x`/`y` in pixels of the latest screenshot. `drag` takes a `path` of points to draw or trace a shape in one call; `click` and `key` take `hold_ms` for long presses. |
| `browser` | Web pages through DevTools: page text, isolated element refs (`d12`), background click/type/hover/drag/scroll/page-key input and screenshots, dialogs, approved uploads, downloads, diagnostics, `activate` (bring a tab to the front) and `evaluate` (page JavaScript, approved by the person by default). With the extension connected, `open` creates an Argus tab **in the background**; `show: true` brings it forward. `in: "agent"` uses a separate browser profile. Browser actions do not automatically move the physical Windows pointer. |
| `identity` | Set this agent session's display name and colour for the overlay, browser panel, tab group, and tray. |
| `element` | Act through the accessibility API with no mouse: invoke, toggle, expand, select, set_value, focus, read text, inspect. Works on covered and background windows. |
| `window` | List / focus / close / minimize / maximize / move / resize. Windows the agent did not open are yours: closing, minimizing, moving or resizing them asks you first. |
| `app` | Launch an app, file or URL by Start-menu name, path or URL and wait until it accepts input. |
| `clipboard` `shell` `file` | The fast paths that do not need a GUI. `file delete` goes to the Recycle Bin. |
| `batch` | Several calls in one round-trip, one delta for all of them, stops at the first failure. |
| `status` | Monitors, active window, policy, emergency-stop state, recent calls. |

## Browser extension (your own Chrome / Edge)

Without the extension, `browser` drives a separate Edge/Chrome window with its own profile. With it, the agent works in
**your** browser — background tabs with your logins, or one of your open tabs if you point it there.
Use `show: true` on `browser action=open` when you want a new tab brought to the foreground.
With `in: "auto"`, extension transport prefers Chrome by default. Set
`browser.extension_browser` to `"edge"` to prefer Edge or `"auto"` to accept any connected extension;
`"chrome"` is the default. A call stays bound to the selected browser and tab: a lost connection does not silently
redirect the action to another browser. The separate `in: "agent"` browser uses its own profile.

`browser` also accepts `action: "hover"`, `"drag"`, `"scroll"` and `"key"` for page input,
including in background tabs. Numeric click, hover and scroll points, and drag paths, require either
`shot: "bN"` from `browser action=screenshot` or explicit `basis: "viewport"` for CSS viewport pixels.
Screenshot coordinates are rejected when their tab, document, viewport size or scroll position has
changed. Desktop screenshot coordinates are a different space. Browser `key` is limited to page
shortcuts; browser, OS and clipboard shortcuts are refused.

Install (once, about a minute):

1. Open `chrome://extensions` (Chrome) or `edge://extensions` (Edge) and switch on **Developer mode**.
2. **Load unpacked** → choose `%LOCALAPPDATA%\Programs\Argus\extension` (the installer puts it there; from source it
   is the `extension` folder of this repository).
3. Pin the Argus icon if you like. Use `status` to check whether the browser extension is connected.

The installer also registers the **Argus bridge** with Chrome and Edge (per user, no admin): the browser starts
`argus.exe` itself when the extension asks for it. Built from source? Run `argus.exe --register-browser` once.
After updating Argus, press **Reload** on the extension's card so the browser picks up the new version.

**Brave, Opera, Opera GX, Vivaldi.** These Chromium browsers look up native hosts under the Chrome registration
(Chromium reads `SOFTWARE\Chromium\NativeMessagingHosts`, then `SOFTWARE\Google\Chrome\NativeMessagingHosts`:
[launch_context_win.cc](https://chromium.googlesource.com/chromium/src/+/main/chrome/browser/extensions/api/messaging/launch_context_win.cc);
Opera documents the Chrome key in its [extension docs](https://dev.opera.com/extensions/message-passing/)), so the
same registration serves them. Load the extension from their own extensions page (`brave://extensions`,
`opera://extensions`, `vivaldi://extensions`) the same way. `browser.extension_browser` takes `"brave"`, `"opera"`
(Opera and Opera GX), `"opera gx"` or `"vivaldi"`; it is matched against the brand the browser reports. Vivaldi
reports itself as Chrome or Chromium unless its *User-Agent Brand Masking* setting names Vivaldi
([Vivaldi help](https://help.vivaldi.com/developers/web/vivaldi-user-agent-and-client-hints-user-agent/)), so use
`"auto"` or `"chrome"` for it. `argus doctor` finds these browsers in their usual folders and checks the setting.
None of the three has been tried with the extension yet.

**The Argus panel.** Click the Argus icon: a side panel opens with a live timeline of retained Argus activity
on this PC (not only in the browser). It groups steps by run, with search and filters for agent and status.
Its counters describe the retained feed, not every action taken during the day. Each step shows its result: teal
when it worked, red when it failed, amber when it waits for your approval. **Stop all agents** halts every session.
Resuming is deliberately not in the panel (the agent can click web pages): use Ctrl+Alt+Shift+K or Resume on the
on-screen island. The panel also has the master switch and **Release tabs**.

What the agent can and cannot do there:

- Tabs it opens are kept together in an **Argus** tab group (cyan), so you see at a glance which tabs are the
  agent's; your own tabs are never moved into it.
- It sees your tab list and works in tabs it opened, or in one of yours you name (`tab: 3`). A tab under control shows
  the browser's own "is debugging this browser" bar; pressing **Cancel** on it takes that tab away from Argus for good.
- Closing one of **your** tabs asks you first (same rule as your windows: `guard.foreign_windows`).
- **Running JavaScript** in a page (`browser action=evaluate`) asks you every time, showing the script and the
  site: a script runs with the page's own rights, your cookies and signed-in session (`browser.evaluate`: `confirm` |
  `allow` | `deny`).
- **Uploading a file** to a page asks you every time, naming the file and the site (`browser.uploads`: `confirm` |
  `allow` | `deny`); files on the protected list (`.ssh`, `.env`, key stores …) are refused outright. In your own
  browser, uploads also need **Allow access to file URLs** on the extension (the panel has a button for it).
- **Downloads** are reported by the action that started them; `browser action=downloads` lists the ones since the agent
  started working in this browser (your earlier downloads are not shown).
- Banking, payment, password-manager and account sites (`browser.deny_sites`: globs on the host such as `*bank*`, or on
  `host/path` when the pattern has a `/`) are refused as navigation targets, including when a click lands there.
  Same-origin frame traversal checks the frame's actual document URL against policy. Screenshots are refused
  if an actual embedded frame is forbidden; a frame whose URL cannot be verified also withholds the image.
- Browser element refs are kept in an isolated-world WeakMap, so page content cannot clone or spoof an Argus ref
  by adding `data-argus-id` to an element.
- The side panel has a master switch (**Let agents use this browser**) and **Release tabs**. When Argus is
  not running, the extension holds no tab; tabs it has not used for 3 minutes are released.
- Nothing listens on the network. The browser starts the bridge only for this extension's id (native messaging), and
  Argus sessions reach the bridge through a named pipe open to your Windows account only. When Argus is not
  set up, the panel reports the connection problem.

Honest limits: browser-internal pages (`chrome://…`, the Web Store) cannot be controlled, and a program already running
on your PC under your account could talk to the bridge the same way Argus does — the same is true of any local
browser-automation tool. Switch browser access off in the panel when you do not want agents in your browser.

## What you see while it works

![Status island: thinking, asking for approval, stopped](docs/img/island-states.png)

![Click target reticle: shown, about to click, gone after the click](docs/img/reticle.png)

- **Status island**, a black pill at the top centre of the screen: the agent's name in its colour, what it is doing
  right now («Нажимаю «Семь»», keycaps for `Ctrl + C`), and a red **Stop** button. A spinning arc = working, a
  breathing dot = thinking between steps, amber = waiting for your approval: the island opens into a card with the
  command and **Allow**, **Deny** and **Stop**. Red ring = stopped, with **Resume**. Allow and Resume only accept a
  physical mouse click — the agent's own synthetic clicks are ignored. Several sessions stack downward.
- **Identity and target markers**: the agent's name and colour appear on its island, virtual pointer and click
  reticle. For browser work, the in-page virtual cursor shows where Argus acts; it is distinct from the physical
  Windows pointer. Browser input does not automatically send Windows mouse events.
- Follows the Windows *Animation effects* setting: with animations off everything is static.
- The Windows overlay is excluded from Argus desktop screenshots and OCR.
- Text follows the Windows display language (English, Russian, Ukrainian).
- Config: `overlay: { enabled, badge (island), halo (reticle), glide_mouse, animations: "auto" | "on" | "off" }`.

The notification-area icon shows this session's identity and state. Its menu can stop this agent, open local
logs, report or diagnostics, and quit this session. Resume requires the physical hotkey or a physical click
on the overlay; the tray has no agent-callable Resume action.

## Safety

Full control of a computer needs brakes that do not cost power:

- **Quick stop** — press **Esc twice** (within half a second). Only real key presses count; the agent's own Esc never
  does. It is armed only while an Argus session has acted in the last two minutes, so Esc in a game or a dialog does
  not stop an idle agent. It only stops: resuming needs the hotkey below or a mouse click on **Resume**.
- **Take over by just using the computer** — move the mouse (more than a small bump) or press a key while the agent
  acts, and it drops the action on the spot and waits until you are done. That is a pause, not a stop.
- **Emergency stop** — `Ctrl+Alt+Shift+K` halts every running and future action, releases held keys and
  shows a red banner. Only pressing it again resumes; the agent cannot press it (the combination is refused)
  and cannot resume itself. Works in every running instance at once.
- **Yields to you** — before injecting input the server waits for you to stop typing / moving the mouse;
  if you keep going it gives up with an error instead of fighting you.
- **Focus guards** — keystrokes are refused if the active window changed since the agent last looked, and a
  typing run stops mid-text if another window grabs the focus.
- **Policy** — deny/allow lists for applications and window titles, read-only and protected paths,
  blocked shell patterns, reserved key combinations, rate limit, read-only mode.
- **Your windows stay yours** — Argus tracks the windows the agent opened (apps it launched, dialogs that popped up
  during its actions, its own browser). Closing, minimizing, moving or resizing any other window — including Alt+F4,
  Ctrl+W and close buttons in it — asks you first (`guard.foreign_windows`: `confirm` | `deny` | `allow`). The same
  goes for your browser tabs.
- **One agent at a time on the mouse and keyboard** — if two clients drive Argus at once, their clicks and keystrokes
  never interleave: the second waits (and says so), and after 30 s answers BUSY naming who holds the input. Reads
  (see, screenshots, element text, window and app lists) never wait, so one agent can look while another acts.
- **Your window back** — when the agent opened a window that took the focus from yours, the focus returns to your
  window once the agent has made no call for 20 s (`guard.return_focus_idle_ms`) — unless you touched the mouse or
  keyboard since, so a window you started using stays. `guard.return_focus: "off"` turns it off; `app(focus=false)`
  launches without raising the new window where Windows allows it.
- **One host, one stop button** — every Argus session on the PC shares one host process (see
  [Several clients](#several-clients-one-host)), so one press of the kill switch stops all of them and one island
  stack shows who is working.
- **Human approval** — risky shell commands (and any app you list under `apps.confirm`) ask you through the
  client's MCP elicitation UI. Accept means yes ("Allow this action" starts ticked). Every approval belongs to exactly
  one call and is used once. If the client cannot ask, the answer is *no* — and the agent is told which of these it was.
  Clients that cannot show elicitation properly get the question on the Argus island instead, with **Allow** and
  **Deny** buttons that accept only a physical mouse click (`guard.approval`: `auto` | `elicitation` | `overlay`;
  unanswered questions are declined after `guard.approval_timeout_ms`, 3 minutes by default).
- **Prompt-injection hygiene** — all UI-derived text is quoted and escaped so it cannot forge the output
  structure, and text that looks like instructions aimed at the model is flagged as untrusted.
  Windows of denied apps are blacked out of screenshots.
- **Audit journal** — every call with arguments, outcome and duration, one JSONL file per day in
  `%LOCALAPPDATA%\Argus\audit`. Typed text, clipboard and values are stored only as their length, and only the first
  line of each result is kept (`audit.redact_text`, on by default). Server log: `%LOCALAPPDATA%\Argus\logs\argus.log`.

### Several clients, one host

Each MCP client starts its own `argus.exe` (that is how stdio servers work). On its first tool call a session starts,
or connects to, the **Argus host**: one background `argus.exe --host` per Windows session that owns the keyboard and
mouse hooks, the kill switch, the island overlay and the tray icon. Sessions talk to it through a named pipe open
only to your Windows account and read the stop state from shared memory, so the stop reaches every session at once.
The host exits 10 seconds after the last session disconnects. Its kernel objects are named after the exe path and
version, so a development build and the installed copy never share one. If the host cannot start, a session falls
back to its own in-process guard and keeps every brake.

A session also ends when the MCP client that started it exits (`server.exit_with_client`, on by default), so crashed
clients do not leave servers and hooks behind.

### One daemon over HTTP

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
need one shared daemon. [docs/http.md](docs/http.md) covers clients, the sign-in task, WSL, and why there is no TLS or
OAuth.

### Scripts and workflows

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
[docs/workflows.md](docs/workflows.md) has the format, the recording rules and the PowerShell quoting.

### Optional recording

Recording requires an explicit opt-in (`--record` for the session or `recording.enabled: true` in configuration).
It is off by default. Argus records bounded, after-action frames of an authorized window under
`%LOCALAPPDATA%\Argus\frames`; the report can attach a frame to a journal entry only when its exact
`session_id` and `action_id` match. Typing and known sensitive sources are skipped, and policy-denied windows
are masked or refused. This is best-effort privacy protection, not secret detection: content already visible
inside an allowed window can still appear in a frame. Review the recording directory before sharing it.

### Configuration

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

## What did the agent do?

```powershell
argus report                     # today's activity as an HTML page, opened in your browser
argus report --days 7 --client claude-code --out week.html --no-open
```

The report is built from the local audit journal: sessions newest first, every retained call with what it did, how long it
took and what came back, failures and emergency stops highlighted. Nothing leaves the machine.

## Troubleshooting

| Symptom | What is going on / what to do |
|---|---|
| The client says the server failed to connect | Run `argus.exe --version` from a terminal. If it starts, check the path in the client config (`claude mcp list`). Details are in `%LOCALAPPDATA%\Argus\logs\argus.log`. |
| "Windows protected your PC" | The exe is not code-signed. *More info → Run anyway*, or unblock the zip before unpacking. |
| The agent gets `HALTED` | Someone pressed Esc twice, Ctrl+Alt+Shift+K or Stop. Resume with Ctrl+Alt+Shift+K or a mouse click on **Resume**. The agent cannot resume itself. |
| "The user is actively using the mouse/keyboard" | Argus waits for you to stop typing or moving the mouse before it acts. Take your hands off for a moment. |
| "Stopped mid-action: the user moved the mouse" | You moved the mouse (more than a bump) or pressed a key while the agent acted. That is a pause, not a stop; it continues when you are idle. Raise `guard.takeover_move_px` if this happens by accident. |
| Clicks or keys do nothing in one app | If the window is marked `admin: input blocked`, it runs as administrator and Windows blocks input from normal programs. Run the MCP client as administrator to control it. |
| Text arrives garbled in some app | Some editors mangle synthetic keystrokes. Use `type` with `method: "paste"` (exact) or `"unicode"`. |
| Esc twice stops the agent when you did not mean to | Set `guard.quick_stop` to `"off"`; Ctrl+Alt+Shift+K and the Stop button remain. |
| `browser` opens a separate window without my logins | The preferred browser extension is not installed or connected (`status` says which). Install it ([Browser extension](#browser-extension-your-own-chrome--edge)) to work in your own browser, or set `browser.extension_browser` to `"edge"` or `"auto"` if appropriate. Without a selected extension, the agent uses its own profile (`%LOCALAPPDATA%\Argus\browser-profile`); your everyday browser is never exposed over a debugging port. |
| The browser tab opens behind my current tab | This is the default for an extension-backed `open`. Pass `show: true` to bring the new tab forward. |
| Browser integration or configuration looks broken | Run `argus doctor` (or `argus doctor --json`). If the native host registration is missing or stale, run `argus doctor --fix` from the installed `argus.exe`. The repair changes only that per-user browser registration. |
| A yellow "debugging this browser" bar in my browser | Argus controls that tab through the extension. Press Cancel to take the tab back, or switch browser access off in the panel. |
| The agent closed / wants to close my window | It asks first for windows it did not open. If you approved by mistake, `guard.foreign_windows: "deny"` makes it refuse outright. |
| The overlay is in the way or distracting | `overlay.badge: false` hides the island, `overlay.halo: false` the reticle, `overlay.enabled: false` both. |
| Replacing `argus.exe` fails with "file in use" | A connected client keeps it open. Disconnect (or re-run `install.ps1`, which stops it), then reconnect. |

## Limits

- Windows only. UI Automation, SendInput, DWM and Windows OCR have no portable equivalent worth pretending about.
- **Windows running as administrator** (e.g. Task Manager) and the **secure desktop** (UAC prompts, lock screen) cannot
  be driven from a normal process — Windows drops the input silently. Argus marks such windows `admin: input blocked`,
  detects the secure desktop, and refuses with the reason instead of clicking into nothing. To control elevated apps,
  start the MCP client as administrator.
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
  the token file like your other files. Over HTTP there is no TLS (loopback only) and no OAuth; see
  [docs/http.md](docs/http.md).
- WSL clients have not been tried on a real distribution; [docs/http.md](docs/http.md#wsl) lists the two routes the WSL
  documentation supports. The console window of the sign-in task (`install-service`) has not been timed yet.
- **Firefox is not supported** by the extension: Firefox does not implement Chrome's `debugger` API
  ([MDN](https://developer.mozilla.org/en-US/docs/Mozilla/Add-ons/WebExtensions/Chrome_incompatibilities)), which the
  extension drives tabs with. Brave, Opera and Vivaldi share the Chrome registration but have not been tried.
- Excel is driven through its accessibility tree like any app, not through COM;
  [docs/excel-com-design.md](docs/excel-com-design.md) is the plan for a COM route.
- Argus is not registered with Windows' own MCP registry (On-device Agent Registry, in preview): servers there run
  contained, away from the person's desktop. See [docs/windows-native-mcp.md](docs/windows-native-mcp.md).
- Workflows are straight sequences (no conditions or loops), name windows and elements in the recording machine's UI
  language, and store shell commands as they were typed. Their real-desktop acceptance (`tests/workflow-replay.mjs`)
  has not been run on this build yet. See [docs/workflows.md](docs/workflows.md#limits).
- Two sessions of the same client that never call `identity` look alike on screen (same client name, default teal).
  Ask each agent to pick a name and colour when several work at once.
- Focus return is timed, not exact: MCP does not tell a server that the agent's turn is over, so the focus goes back
  after `guard.return_focus_idle_ms` of quiet. An agent that thinks longer than that between two steps finds its
  window behind yours and is told to pass `window=`. Windows may refuse a foreground switch without a keystroke;
  then the focus stays where it is.
- Earlier versions were exercised on Windows 11 (Russian UI), one 1920×1080 monitor at 125 % scaling.
  The real-desktop suite has not been run on this build yet.

See [ARCHITECTURE.md](ARCHITECTURE.md) for the design decisions and the reasons behind them.
