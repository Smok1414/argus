# Changelog

## Unreleased

- Less waiting: the pause that shows the target before a click is halved, and nearly gone inside a `batch`; a scroll,
  drag or plain typing that changes nothing is reported after 0.25 s instead of 0.7 s. Presses and shortcuts still get
  the full 0.7 s, so late results are not missed.

## 1.1.0

- Windows running as administrator can be driven after the user allows it: `window(action=allow_admin)` makes Windows
  show its UAC prompt, and a helper that only does input works for that session. `guard.admin_windows: "off"` forbids it.
- A scrolling container says how much of its content is in view ("view shows 12% of its content, scrolled 0% down"),
  so rows a virtualized list has not rendered are not mistaken for absent. When the control knows its row count, `see`
  and `table` report it too ("1000 rows in total", `total_rows`).
- `see` on a window that draws itself (a game, a canvas, a remote desktop) now reads its pixels with OCR in the same
  call, instead of only advising a second one. A menu bar or caption buttons alone no longer pass for its content.
- `key action=down|up` and `click state=down|up` keep keys and mouse buttons held between calls. They are released after
  `timeout_ms` (default 10 s, at most 60 s), on any error and on stop. Held keys count in the reserved-shortcut checks.
- `click button=none dx= dy=` moves the pointer relatively.
- `element action=selection` reads the selected text; `select_text` selects a substring without the mouse.
- `clipboard get_image` / `set_image` read and write pictures.
- New tool `audio`: records what the computer plays (never the microphone) to a WAV file, after the person approves.
- `browser action=handoff` gives a tab to the person (sign-in, CAPTCHA, 2FA) and waits until they confirm.

## 1.0.1

- **Fix:** an action whose result arrives late (a list that fills in after the click, a page showing "Loading…") is
  now waited for and reported, instead of only the pressed control's own reaction. `expect` warns when what it was
  asked to see was already true before the action.
- UI Automation is created on first use, so a client can connect and list the tools without it.

## 1.0.0 — first public release

- **New look: a black status island and a warm paper panel.** The status capsule in the bottom-right corner is now a
  black island at the top centre of the screen: the agent's name in its colour, what it is doing, a red Stop. An
  approval opens it into a card with the command and Allow, Deny and Stop; halted shows a red ring and Resume.
  Several sessions stack downward. The browser side panel is redesigned around a dark hero card with the current
  step, big counters and a Stop that only shows while agents are connected.
- **Fix:** an approval asked on the island could lose its Allow/Deny buttons when another step began meanwhile.

- **One Argus host per Windows session.** The hooks, kill switch, quick stop, capsule overlay and tray icon now live
  in one background `argus --host` process shared by every session, started on the first tool call and gone 10 s
  after the last session. One press of the kill switch stops every session; the host's pipe never resumes. A session
  that cannot reach the host keeps its own in-process guard. A session also exits when its MCP client does.
- **One daemon over HTTP:** `argus --http [--port N]` serves any number of MCP clients over Streamable HTTP on
  127.0.0.1. Every request needs `Authorization: Bearer <token>` (401 otherwise); the token is generated in an
  owner-only file (`%LOCALAPPDATA%\Argus\http-token` or `--token-file`), compared in constant time, never logged, and
  printed by `argus http-token`. `Host` must name the listener and `Origin` must be local (403: DNS rebinding).
  `argus install-service` starts the daemon at every sign-in as a per-user Scheduled Task (no elevation, no stored
  password); `argus uninstall-service` removes it; `argus doctor` reports it. Guide: docs/http.md.
- **Scripts and workflows:** `argus call <tool> '<json>'` runs one tool call and `argus run <workflow>
  [--param k=v]` replays a recorded workflow, through the same host, stop controls, input lock, policy, approvals and
  audit as an MCP session. Exit codes: 0 done, 1 failed or expectation not met, 2 usage, 3 refused or not approved,
  4 halted, 5 busy. `--record <file>` (one call) and `--record-workflow <file>` (an MCP session) write versioned JSON
  workflows; typed text becomes `{{params}}` and is never written. Guide: docs/workflows.md.
- **Brave, Opera, Opera GX, Vivaldi:** `browser.extension_browser` accepts `brave`, `opera`, `opera gx` and
  `vivaldi`. These browsers read the bridge from the Chrome registration (per Chromium's source), so nothing new is
  registered. `argus doctor` finds them, warns on an unknown `extension_browser` value and on `vivaldi` (Vivaldi
  reports itself as Chrome by default), and no longer compares Opera's or Vivaldi's own version numbers with the
  extension's minimum Chrome version. Firefox is not supported (no `debugger` API for extensions).
- Argus no longer changes the input code page of the console it was started from (it used to leave it at UTF-8, and
  Windows PowerShell then sent a byte order mark to the next program it piped to).
- **Approvals on the capsule.** Clients that cannot show MCP elicitation properly get the question on the Argus
  capsule, with Allow/Deny buttons that only a physical click can press (`guard.approval`, `guard.approval_timeout_ms`).
- `browser action=activate` brings a tab to the front; `browser action=evaluate` runs page JavaScript and asks the
  person first, showing the script (`browser.evaluate`: confirm | allow | deny). Background, covered or minimised tabs
  are screenshotted from a screencast frame; replaced page nodes are found again; long pages read with `offset`.
- `batch` steps can set `continue_on_error`; long `wait` and browser waits report MCP progress.
- **Distribution:** `release.ps1` writes `SHA256SUMS`, a standalone `argus.exe` and an MCP Bundle (`.mcpb`), and
  signs with signtool when given a certificate. `install.ps1` stages and verifies before it replaces anything, rolls
  back a failed update, and prints VS Code and Cursor install links. Drafts for an npm launcher
  (`argus-windows-mcp`: downloads the release exe and checks its pinned SHA-256), winget and the MCP Registry live in
  `packaging/`; nothing is published.
- **The person gets their window back:** when an agent's call leaves a window it opened in front of the person's, the
  focus returns to the person's window after `guard.return_focus_idle_ms` (20 s) without calls, if nobody touched the
  input since (`guard.return_focus`: `agent_windows` | `off`). It sends no input. `app` takes an optional `focus`
  (default true): `false` launches without raising the new window where Windows allows it.
- **Several agents, one overlay:** the shared capsule, pointer and reticle show the name and colour of the session
  that is acting, instead of whichever session last set its identity (`tests/host-identity.mjs`).
- **Reads no longer wait for another session's input:** `element text/info`, `app list/running` and a `batch` made
  only of reads skip the cross-process input lock (`tests/input-lock.mjs` checks both sides with two sessions).
- Hardening: an explicitly requested config file must exist and `mode` must be `full` or `observe`; malformed
  requests always get an answer; shell keeps the last output lines; the journal serialises appends across processes;
  the clipboard is restored even when typing verification fails.

- **Several chats, several processes — now cheap.** An MCP client starts one Argus process per chat (that is how
  stdio servers work), whether or not the agent ever uses the computer. The overlay, tray icon, input hooks and
  browser link now start on a session's first tool call: a chat that only connects costs about 34 MB and 12 threads,
  no icon, no capsule, no hooks (measured: 34 MB vs 78 MB and 26 threads once acting). Sessions that are acting at the
  same time stack their status capsules above each other, each with its own name and colour, instead of drawing over one
  another in the same corner. A server that has been idle for 30 s compacts its heap and returns memory; background
  garbage collection is off.
- The browser side panel groups retained activity by run and adds search plus agent/status filters.
  Counters describe the retained feed rather than a complete day of activity.
- Session identity (name and colour) appears in the Windows overlay, browser surfaces and tray.
  The in-page browser cursor is virtual and distinct from the physical Windows pointer.
- The Windows tray shows session state and offers Stop, logs, report, diagnostics and Quit this session.
  Resume remains a physical hotkey or overlay action.
- `table` provides read-only rows and headers from the visible UI Automation snapshot. Virtualized,
  offscreen and custom-drawn rows may be absent; incomplete or changed snapshots invalidate pagination.
- `argus doctor` adds read-only setup checks and `--json` output. `--fix` explicitly
  updates the per-user Chrome/Edge native host registration.
- Optional recording is off by default; `--record` is the explicit session flag and
  `recording.enabled` is the configuration opt-in. Captures skip typing and known sensitive sources,
  but cannot detect every secret already visible in an allowed window. Frames and audit entries are
  correlated by exact `session_id` and `action_id`, not by time proximity.
- Extension-backed browser `open` defaults to a background tab; `show: true` requests foreground
  activation. `browser.extension_browser` prefers Chrome by default and also accepts `edge` or `auto`.
  A call stays bound to its selected browser/tab rather than silently switching after a link failure.
- Browser hover, drag, scroll and page-key input work through DevTools in background tabs without
  automatically moving the Windows pointer. Numeric points and drag paths require `shot=bN` or
  explicit `basis=viewport`; stale screenshot bases are rejected after tab/document/resize/scroll changes.
- Browser element refs use an isolated-world WeakMap, immune to page `data-argus-id` clone/spoof
  attempts. Same-origin frame traversal checks actual document URLs against policy, and screenshots
  are withheld when a forbidden or unverifiable actual frame is present.
- The installer automatically registers Claude Code when available. It prints a local MCP JSON entry
  for manual opencode configuration instead of running an unsupported opencode registration command.

Validation: the build and the non-desktop tests pass; the real-desktop suite has not been run on this build.
No release package has been published and no 2.0 performance result is claimed.

