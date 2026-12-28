# Architecture and decisions

## Design goals

Argus addresses common failure modes in desktop automation:

| Failure | Cause |
|---|---|
| Expensive | A screenshot per step, before *and* after each action, at 1–3k tokens each. |
| Slow | One primitive per round-trip; fixed sleeps instead of waiting for the UI. |
| Blind after acting | The action returns "ok"; the model must look again to learn what happened. |
| Wrong clicks | Coordinates guessed from a downscaled image; manual scale factors; DPI. |
| Hangs | A single frozen app stalls the accessibility walk. |
| Garbled typing | Unicode "packet" keystrokes, which several modern editors mangle. |
| Unsafe by default | No stop button, no policy, screen text treated like any other text. |

Argus is designed against that list.

## Decisions

### 1. Text first, pixels second
`see` returns the accessibility tree of a window as one line per element. The whole tree is fetched in
**one cross-process call** (a UI Automation cache request with subtree scope), rather than one call per property per
element. If a provider refuses subtree caching, the server falls back to a level-by-level walk
with a node and time budget.

The renderer removes what a model does not need: scroll bars, title-bar chrome, unnamed wrapper containers,
labels that repeat their control's name, `link > button` chains with the same name, decorative images.
Long sibling lists are capped with a pointer to `scope`/`find`.

Pixels remain available (`screenshot`, set-of-marks, zoom) and OCR covers surfaces with no tree.

### 2. Every action reports its effect
An action tool does: snapshot → act → wait for the UI to settle → snapshot → diff. The result is the delta.
Elements are keyed by UIA runtime id; when a provider rebuilds elements (web pages) added/removed pairs with
the same role and name are matched up so only real changes are shown. A new active window is reported with
its controls. No change at all is reported as `NOTHING CHANGED`, so the model can investigate before
repeating the action.

Settling is measured, not guessed: sparse pixel samples of the foreground window until two consecutive
samples match (caret blinking tolerated). If the window was already in motion before the action (video),
the pixel wait is cut short and not trusted.

### 3. Stable refs, strict resolution
`e12` stays `e12` across snapshots for the lifetime of the element; a ref whose element was re-created is
re-bound by role + name + automation id. Names are accepted too, but an ambiguous name is an **error with the
candidates listed**, never a guess. Coordinates are always pixels of the latest screenshot image and are
mapped by the server; the process is per-monitor-DPI aware, so there is no scale factor for the model to apply.
A coordinate click reports which element was under the point.

Before clicking, the server checks that the point is not covered by another application's window and raises
the target window if needed.

### 4. Typing like a person
Found while testing on a real machine: with a Russian layout active, Unicode-packet typing into Windows 11
Notepad lost or duplicated Latin characters on every run, even at 12 ms per character, and mapped `✓` to `?`.
So `type` presses **real keys in the layout that has each character**, switches the target's keyboard layout
when the script changes and restores it, holds Shift with a margin (editors read modifier state when they
process a key, not when it was sent), and pastes only the characters no installed layout can produce.
Each candidate key is verified with a `ToUnicodeEx` round trip, because `VkKeyScanEx` happily maps Latin
letters onto Cyrillic layouts.

After typing, the focused field is read back. A mismatch is reported; when the call owned the whole field
(`clear=true`) it is repaired by pasting.

### 5. Fewer round-trips
`batch` runs a known sequence in one call. `wait` replaces poll loops. `app launch` returns the new window's
tree once the app actually accepts input. `window focus` returns the tree. `element` acts through UIA
patterns with no mouse and no focus change. `shell`/`file` skip the GUI where a GUI is the slow way.

### 6. Never hang
All UIA work runs with a timeout on a worker; a hung window (`IsHungAppWindow`) is reported as such;
UIA connection/transaction timeouts are set; pattern calls that block on modal dialogs are bounded and
reported as "the app is now busy — probably a modal dialog". One action worker serialises all desktop
actions; cancellation and the emergency stop interrupt it and release any held key or button.

### 7. Safety that does not cost capability
See the README for the list. The points that shaped the design:

- The stop button is a human-only control: a hotkey plus a keyboard-hook fallback so every instance obeys it,
  and the agent's own `key` tool refuses that combination.
- Keystrokes go where the focus is, so "the active window changed since you last looked" is checked before
  blind keyboard input and during typing. This came directly from a test run in which the user alt-tabbed
  and text landed in the wrong window.
- Confirmation uses MCP elicitation, bound to the exact call: on the stateless protocol the approval token
  is an HMAC over tool + arguments, so an approval cannot be replayed for a different command.
- Screen text is data. It is escaped so it cannot imitate the server's own output lines, and scanned for
  instruction-like content.

### 7b. The person must always see that an agent is in control
A status island, a black pill, sits at the top centre of the work area (states: working, thinking, waiting for
approval, halted) with a Stop button; while it asks for approval it opens into a card with Allow, Deny and Stop.
Several sessions' islands stack downward. A reticle marks each click target, with the element's name, ~110–150 ms before the click.
Design rules: never cover the real pointer or the target; one accent colour per state; static when Windows
animations are off; excluded from capture (`WDA_EXCLUDEFROMCAPTURE`) so the agent never reads its own overlay.
The island is the only overlay that takes clicks: Stop works from anyone, Allow and Resume only from a physical click
(the low-level mouse hook tells injected input apart). When the agent targets a point under the island it
steps aside for a moment instead of blocking the click.

### 7c. Settling fast without lying about "nothing changed"
After an action the server waits until the UI is quiet, then reports what changed. Waiting is the biggest share of an
action's time, so it is measured cheaply: every 25 ms the GPU shrinks the foreground window into a tiny bitmap
(StretchBlt, 2–3 ms) and the server also listens to out-of-process UI events (WinEvent hook: create, show, focus,
name/value changes). 70 ms of quiet ends the wait. Events only extend it during the first half second, so an app that
fires events forever (a clock) cannot hold every action to the maximum.

Fast settling risks declaring "nothing changed" before a slow app reacts — and an agent told its click did nothing
will click again (twice "Save"). So a "nothing changed" result first waits up to 0.7 s for a late reaction and only
then is reported (0.25 s for scrolling, dragging and plain typing, which show at once or not at all). Fast when things happen, patient when they seem not to.

### 7d. The web through DevTools
UI Automation sees a web page through the browser's accessibility layer: element names are good, page text is not
(Chromium glues inline elements: "spaying" + link "and" → "spayingand"). The `browser` tool talks to Edge/Chrome over
the DevTools protocol instead: page text is `innerText`, elements get page refs, and clicks and typing
are input events dispatched into the page (so they work while the window is covered), and screenshots come
from the renderer. Browser click, type, hover, drag, scroll and page-key actions use DevTools input.
Numeric page coordinates require a `shot=bN` browser screenshot basis or explicit `basis=viewport` CSS
coordinates. A screenshot basis is rejected after a tab/document change, viewport resize or scroll. Browser
actions use an in-page virtual cursor for visibility, separate from the physical Windows pointer; they do
not automatically use Windows mouse input. The agent's browser runs with its own profile and a
debugging port on localhost; the person's everyday, logged-in browser is never started with a debugging port.
The browser is launched through ShellExecute so
it does not inherit the server's stdio pipes — otherwise the MCP client would not see end-of-stream while the window
stays open.

### 7e. The person's own browser through an extension
People want the agent in *their* browser, with their logins — not in a second, empty one. Chrome 136+ refuses a
debugging port on the default profile, and opening one would expose every logged-in site to any local process anyway.
So the person's browser is reached the way browser assistants do it: an MV3 extension that uses `chrome.debugger`
(the same DevTools protocol, tab by tab) and talks to Argus through a native-messaging bridge. Everything above the transport —
page state, element ids, deltas, dialogs — is shared: a `CdpTarget` is either a debugging websocket to the agent's
browser or a tab behind the extension.

- The bridge is `argus.exe` itself, registered (HKCU, Chrome and Edge) as the extension's native-messaging host and
  started by the browser when the extension calls `connectNative` — one bridge per browser, alive as long as the
  browser. It opens a current-user-only named pipe `argus-bridge-<pid>`; every Argus session scans for those pipes
  (every 2 s, and right before a `browser` call or `status`) and connects. The bridge relays length-prefixed JSON
  between the sessions and the extension, tagged with a session number.
- Why not a localhost WebSocket (1.3.0): the extension had to probe ports in a loop, and the browser logs every
  refused connection as an extension error — the error page filled up whenever Argus was not running. A TCP port is
  also reachable by any local user. With native messaging nothing is probed and nothing listens on the network; a
  missing bridge is one `lastError` the extension reads and shows in its side panel.
- Pipes are opened overlapped on both ends: with a synchronous handle Windows serializes I/O on it, so a thread
  blocked in `Read` would hold up every `Write` on the same pipe.
- The extension's manifest carries a fixed public key, so its id is the same on every machine and the bridge's
  `allowed_origins` is a constant (`browser.extension_ids`).
- `browser.extension_browser` selects the extension transport: `chrome` by default, `edge`, or `auto`.
  A selected browser/tab remains bound for the call; a failed link does not redirect an action to another browser.
- An extension-backed `browser action=open` creates an Argus tab in the background by default. `show: true` explicitly
  activates the new tab. This avoids an unexpected focus change while preserving the option to show the page.
- The person keeps control without asking Argus: the browser's own debugging bar on every controlled tab (Cancel
  blocks that tab for good), a master switch in the side panel, and tabs are released when Argus exits or after 3 idle
  minutes.
- Tabs the agent did not open are the person's: closing them follows the same approval rule as their windows. Sites
  on `browser.deny_sites` (banking, payment, password managers, account pages by default) are refused before navigation and again after
  every action, so a click cannot carry the agent onto one.
- Element refs live in an isolated-world WeakMap rather than page-controlled `data-argus-id` attributes.
  Cloning or spoofing such an attribute in page script does not give it a valid Argus ref. Same-origin
  frame traversal checks the actual document URL against the deny policy. A screenshot checks actual frame
  URLs before and after capture and withholds the image if a forbidden or unverifiable frame is present.
- The panel is fed by the server: every tool call is reported as it starts and ends (tool, a description built from
  the arguments — typed text only as its length — and the first line of the result), sent fire-and-forget through
  the bridge to every connected browser. The panel groups retained steps into runs and offers search, agent and
  status filters; its counters cover only the retained feed. Its Stop button sends `stop` to every session,
  which halts like the kill switch. There is no resume over this path because the agent itself can click a web page.
- Uploads go through `DOM.setFileInputFiles`: on the field itself, or — for a custom "Attach" button — on the input
  behind the file chooser the click opens (`Page.setInterceptFileChooserDialog` + `Page.fileChooserOpened`). The
  browser only lets an extension do this with file access granted, which the panel offers to switch on. Every upload
  is a human approval, because handing a local file to a web page is exactly what a prompt injection would ask for.
- A JavaScript dialog freezes the page and DevTools calls then never return. `Page.javascriptDialogOpening` marks the
  tab; every call waits in short slices and turns into "the page shows a confirm dialog …" instead of a timeout, the
  action that opened it reports it in its delta, and `browser action=dialog` answers it.

### 7f. Results that say whether a step worked
A delta says what changed, which is not the same as success: "Saved" may never come, and a request may succeed with
no visible change. `expect` puts the check into the action itself, reusing the waits (`wait`, `browser wait`) after
the action, inside the same input lock. An unmet expectation fails the call, keeps the delta, says the input was sent
and shows what is there instead; nothing is retried automatically, because repeating "Send" is how duplicates happen.

### 7g. Several clients, one desktop
Each MCP client starts its own Argus process. Calls that may send input or change the foreground (click, type, key,
scroll, drag, element actions other than `text`/`info`, window actions other than `list`, `app launch`, clipboard
writes, `shell`, browser open/close/activate) take a named mutex (`Local\Argus.Input`) for their whole duration, so
one session's "focus → type → save" cannot be interleaved with another's, and a check made before acting (focus,
what covers the target) still holds when it acts. A `batch` takes it once for all its steps if any step needs it.
Reads (see, find, screenshot, wait, `element text/info`, `window list`, `app list/running`, clipboard reads, a batch
of reads), files and page work over DevTools or the extension do not take it, so an agent can look while another
acts. The shell takes it because a command can start programs that take the foreground. A dead owner releases it
(abandoned mutex). The waiting side names the owner from a small status file, and gives up with BUSY after
`guard.input_lock_wait_ms`. It is let go while a person is being asked for an approval. Inside one process (the HTTP
daemon serves many clients from one) tool calls are also serialised, because they share one desktop model.

### 7g2. One host per Windows session
Before the shared host every session installed its own low-level hooks, overlay, tray icon and kill-switch hotkey; with several
chats open that meant several hooks on every keystroke and status overlays drawn over each other. Now the first tool call of
a session starts (under a start mutex) or joins one `argus --host` process per Windows session:

- The host owns the Guard: hotkey, keyboard/mouse hooks, quick stop, overlay, tray, and the halt state.
- Sessions connect over a `CurrentUserOnly` named pipe (`argus-host-v1-<id>`) for slow things: registration, overlay
  text, approvals on the island, stop. Fast things are in a small memory-mapped section: halt, hook state, the
  timestamps of physical input and of the last UI event, mouse travel. That section is read on every keystroke, so a
  takeover check costs a memory read, not a pipe round-trip.
- `<id>` is a hash of the exe path and assembly version (plus `ARGUS_HOST_SUFFIX` for tests): two builds never share
  a host or its halt state.
- The guard is the authority on halt. The shared flag is its mirror; the host rewrites it every 100 ms, so a value
  written by another process does not stick. The pipe accepts `stop` from anyone and the halt `toggle` only from the
  test suite (`ARGUS_TEST_HOOKS=1`); resume stays a physical hotkey or click.
- The host exits 10 s after its last session (60 s if none ever registered). If it cannot be reached, `GuardProxy`
  falls back to an in-process Guard, so a session never runs without a kill switch.
- `ParentWatch` ends a stdio session when the MCP client process exits (launcher shells in between are skipped), so
  crashed clients do not leave hooked servers behind.
- One overlay, several agents: each session registers its name and colour, and the host puts on the identity of the
  session whose step it shows — always for aiming and keys (those run under the input lock, one session at a time),
  and for a call start or activity only when no other session is busy, so a read never takes the island from an agent
  that is acting. A session renaming itself while another is shown changes the overlay on its own next step.

### 7g4. Giving the focus back
Launching an app or focusing a window takes the foreground from whatever the person was using. `FocusReturn` remembers
the person's window when an input call (one that holds the input lock) starts with a window in front that the agent
did not open. If the call leaves one of the agent's windows in front, the focus goes back once no tool call has run
for `guard.return_focus_idle_ms` (20 s by default; MCP has no "turn ended" signal, so quiet time stands in for it),
but only when nobody touched the mouse or keyboard since the agent's last call, the agent's window is still the one in
front, the person's window is still there and not minimised, and no emergency stop is on. It takes the input lock with
no wait (another session may be about to type) and switches with `SetForegroundWindow` after attaching to the
foreground thread's input queue; it never sends a keystroke, so when Windows refuses, the focus stays. The agent's
expected window is unchanged, so its next blind keystroke is refused with a message that names its own window instead
of landing in the person's. `guard.return_focus: "off"` disables it. `app(focus=false)` goes further at launch: it does
not raise the new window, and if the app raised itself it hands the foreground straight back, without input.

### 7g3. Streamable HTTP
`argus --http` is one daemon for many clients. The transport is a small HTTP/1.1 implementation on a loopback
`TcpListener` (no Kestrel, no extra runtime): `POST /mcp` returns JSON for `initialize` and an SSE stream that stays
open until every request in the body has its response; server-initiated requests (elicitation) go to the session's
`GET` stream or the open POST stream; `DELETE` ends the session; idle sessions are dropped after 4 hours. Before any of
that, three checks: `Host` must name this listener (127.0.0.1, localhost or [::1] with its port; a rebinding page sends
its own name), `Origin` must be a local address when present, and `Authorization: Bearer` must carry the token
(`HttpToken`: 32 random bytes in a file created with a protected, owner-only ACL, compared with `FixedTimeEquals`, never
logged). An unsupported `MCP-Protocol-Version` is refused. There is no TLS or OAuth: the listener is loopback-only, and
an OAuth authorization server would add a moving part to guard a resource that serves one Windows account
(docs/http.md). `argus install-service` (`HttpService`) registers a per-user Task Scheduler task, logon trigger,
`InteractiveToken`, least privilege, through the `Schedule.Service` scripting objects; it is not a Windows service
because session 0 has no desktop. The task runs `--http --background`, which calls `FreeConsole` so the console window
Task Scheduler opens goes away; the task's process is the daemon, so stopping the task stops it. `McpServer` itself is
transport-independent (`HandleLine` in, an `Action<JsonObject>` out), so the stdio and HTTP paths share all dispatch,
approval and audit code. All HTTP sessions share one `SessionEnv` (desk, guard, recorder, browser link); a
process-wide gate in `McpServer.Invoke` runs one tool call at a time, so two sessions' desktop actions never interleave.

### 7g5. Scripts and workflows
`argus call` and `argus run` are MCP clients inside the same process: `LocalSession` wires a normal session
(`SessionSetup`) to an in-memory queue, sends `initialize` and `tools/call` as JSON-RPC lines, and reads the
`ToolResult` the server publishes in `CallCompleted`. There is no second dispatch path, so the host, the emergency stop,
the input lock, policy, the foreign-window guard and the audit journal apply unchanged. The session declares no
elicitation capability; an approval therefore goes to the island (only a physical click allows it) or, with the
overlay off, is refused. Exit codes come from `ToolResult.Failure`, a kind set where the refusal is raised
(`ToolError.Refused`, `NotApproved`, `Halted`, `Busy`, an unmet expectation), not from parsing result text.

A workflow (`Workflow`) is versioned JSON whose steps run as one `batch`: the batch already stops at the first failure
and each step's `expect` is checked by the same code as a live call. The recorder (`WorkflowRecorder`) listens to
`CallCompleted` and converts each successful action while its refs are still resolvable: `eN` to an automation id or
`role:Name`, `wN` to a process name, `tN` to OCR text. Typed values (`text`, `value`, `content`) become `{{params}}`
and are kept in memory only to keep them out of later expectations. Anything the recorder cannot make replayable
gets a `warning` in the file rather than a guess.

### 7h. Read-only tables and local diagnostics

`table` extracts columns and rows exposed by a bounded UI Automation snapshot. Its cursor identifies the observed
source and row order, and is rejected when that snapshot changes or is incomplete. It does not scroll a virtualized
grid or claim to have read rows the provider did not expose. After a UIA timeout, the table reader is unavailable
until the process restarts, preventing repeated calls from piling up against a stuck provider.

`argus doctor` inspects local configuration, runtime, OCR languages, browser executables in standard locations,
native host registration, extension files, log/audit directories, and configured stop controls. Checks are
observational: they do not exercise UIA or hotkeys, prove the extension is enabled, or test write access.
`--json` provides a structured result. `--fix` is an explicit request to register the current
Argus executable and configured extension IDs as the per-user Chrome/Edge native host.

### 7i. Identity, tray, recording, and evidence

A session identity (name and colour) is shared by the overlay, browser panel, tab group, and Windows tray.
The tray exposes this session's state, Stop, local logs, activity report, diagnostics, and Quit this session.
Resume remains a physical hotkey or overlay action.

Recording is off by default and requires explicit configuration or the `--record` session flag. When
enabled, the recorder captures only an authorized window after eligible actions, with a bounded queue, image
size, retention and daily byte cap. It skips typing and sensitive sources and masks policy-denied windows before
writing frames. This cannot identify every secret displayed inside an allowed window. The journal assigns
`session_id` and `action_id`; frame sidecars carry the same identifiers, and the report associates a frame
only with an exact journal match. Older journal records without IDs retain a legacy session grouping for display,
but cannot establish that exact frame correlation.

### 8. Protocol
JSON-RPC over stdio (and over Streamable HTTP, 7g3), implemented directly (no SDK): the server needs control over both
protocol generations.

- Handshake era (2024-11-05 … 2025-11-25): `initialize`, server-initiated `elicitation/create`.
- Stateless era (2026-07-28): `server/discover`, per-request `_meta` version/capabilities, `resultType`,
  `ttlMs`/`cacheScope`, multi round-trip `input_required` for approvals, `-32022` for unsupported versions.

### 9. Stack
C# on .NET 10. UI Automation is COM, OCR is WinRT, input and capture are Win32: C# reaches all three
natively with no glue layer, and the heavy calls are cross-process waits, not CPU. A single process, no
runtime dependencies beyond .NET.

Windows only, on purpose: doing one platform properly beats three platforms at screenshot-and-click depth.

## Validation status

`--record`, `doctor`, `table` and the tray are wired into the CLI and the shared host. The 1.0.0 build compiles
without warnings, and the non-desktop tests (`approval-feedback`, `shell-output`, `http-transport`, `host-shared`)
pass against it. The real-desktop suite has not been run on this build. The historical benchmark figures were
measured on earlier releases and do not establish 1.0 performance; no comparative performance claim is made here.

The installer registers Claude Code automatically when its CLI is present. For opencode it prints a
local MCP JSON entry that the person adds manually; the installer does not run an opencode registration command.

## Layout

```
src/Argus/
  Program.cs            entry point and CLI parsing
  Mcp/McpServer.cs      dispatch, approvals, action/session context (transport-independent)
  Mcp/SessionEnv.cs     process-wide desk, guard, recorder and browser link
  Mcp/SessionSetup.cs   one wired MCP session (tools, observers, test hooks)
  Mcp/HttpMcpHost.cs    Streamable HTTP transport (argus --http)
  Mcp/HttpToken.cs      the HTTP bearer token: owner-only file, constant-time check
  Mcp/HttpService.cs    argus install-service / uninstall-service (per-user logon task)
  Mcp/LocalSession.cs   an in-process MCP session for argus call / argus run
  Mcp/Cli.cs            argus call, argus run, exit codes
  Tools/Workflows.cs    workflow format, binding of {{params}}, the recorder
  Safety/Host*.cs       the shared host: server, client, shared memory, object names
  Safety/GuardProxy.cs  a session's view of the host, with in-process fallback
  Core/                 UI Automation, desktop state, input, capture, OCR, windows, identity
  Safety/               policy, stop controls, overlay, audit, optional recorder, tray
  Tools/                observation, actions, browser, table, doctor, report
extension/             browser bridge, side panel and in-page identity display
tests/                 protocol, desktop and browser probes
```
