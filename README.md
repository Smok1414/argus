<p align="center"><img src="docs/img/banner.png" alt="Argus: eyes and hands for your AI agent, on Windows" width="100%"></p>

<p align="center">
<a href="https://github.com/Smok1414/argus/releases/latest"><img alt="Download" src="https://img.shields.io/badge/Download-Argus%201.1.1-2dd4bf?style=for-the-badge&labelColor=111110"></a>
</p>
<p align="center">
<img alt="Windows 10/11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-0f9f8c?labelColor=111110">
<img alt="MCP" src="https://img.shields.io/badge/MCP-server-0f9f8c?labelColor=111110">
<img alt="Single exe" src="https://img.shields.io/badge/one%20exe-no%20admin-0f9f8c?labelColor=111110">
<a href="https://smok1414.github.io/argus/"><img alt="Site" src="https://img.shields.io/badge/site-live-0f9f8c?labelColor=111110"></a>
<a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-0f9f8c?labelColor=111110"></a>
<a href="https://glama.ai/mcp/servers/Smok1414/argus"><img alt="Argus on Glama" src="https://glama.ai/mcp/servers/Smok1414/argus/badges/score.svg"></a>
</p>

<p align="center"><a href="https://smok1414.github.io/argus/video/argus.mp4"><img src="docs/img/argus-demo.webp" alt="Argus in 47 seconds: the agent reads the screen as text, is told what changed, waits for you on risky steps, and stops on Esc Esc" width="100%"></a></p>
<p align="center"><sub><a href="https://smok1414.github.io/argus/video/argus.mp4">Watch it with sound</a> (47 s)</sub></p>

<p align="center"><img src="docs/img/cards.png" alt="6 to 36 times fewer tokens, one click to stop everything, your own Chrome" width="100%"></p>

<p align="center">
<img src="docs/img/panel-working.png" alt="The side panel while an agent works" width="49%">
<img src="docs/img/panel-approval.png" alt="A step waiting for approval" width="49%">
</p>
<p align="center"><sub>Token figures: <a href="docs/benchmarks/METHODOLOGY.md">how they are measured</a>.</sub></p>

Argus gives an LLM agent eyes and hands on a Windows desktop: windows, mouse, keyboard, apps, browser,
terminal, files. It is built around one idea:

> **The agent should read the UI as text and get told what its action changed — not look at a screenshot before and after every click.**

Every action waits for the UI to settle and returns a *delta*: new windows, moved focus, changed values,
elements that appeared or vanished — or an explicit `NOTHING CHANGED`.

```
> click {"target": "checkbox:Subscribe to updates"}
OK click e31 checkbox "Subscribe to updates" at 412,517
~ e31 checkbox "Subscribe to updates" [checked]  (now checked)
```

## Install

Requirements: Windows 10 1903+ or Windows 11 (x64). One self-contained `argus.exe` — no Python, Node, or admin rights.

1. Download `argus-1.1.1-win-x64.zip` from the [latest release](https://github.com/Smok1414/argus/releases/latest) and unpack it anywhere.
2. Double-click **`install.cmd`** (or run `powershell -ExecutionPolicy Bypass -File install.ps1`).

The installer puts `argus.exe` in `%LOCALAPPDATA%\Programs\Argus`, prepends it to your user `PATH` (`-NoPath` skips it),
and registers Argus with **Claude Code** when `claude` is available. Open a new terminal and run `argus doctor`.
Run `install.ps1 -Uninstall` to remove it.

> **"Windows protected your PC"?** The exe is not code-signed yet. Click *More info → Run anyway*, or unblock the zip first.

<details><summary><b>Other clients</b> — opencode, Claude Desktop, Cursor, VS Code</summary>

**Claude Desktop / Cursor / generic stdio:**
```json
{ "mcpServers": { "argus": { "command": "C:\\Users\\<you>\\AppData\\Local\\Programs\\Argus\\argus.exe" } } }
```

**opencode:**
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

**Claude Code by hand:**
```powershell
claude mcp add argus --scope user -- "$env:LOCALAPPDATA\Programs\Argus\argus.exe"
```

The installer also prints one-click links for **VS Code** and **Cursor**. See also `argus-<version>-win-x64.mcpb` in Releases.

</details>

### Build from source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download):

```powershell
powershell -ExecutionPolicy Bypass -File release.ps1   # → release\argus-<version>-win-x64.zip
cd src/Argus; dotnet build -c Release                   # dev build
```

## New in 1.1

Details in [CHANGELOG.md](CHANGELOG.md).

- 1.1.1: less waiting around clicks in a `batch`, and after a scroll that changes nothing.
- Administrator windows (Task Manager, installers): `window allow_admin` makes Windows ask you first. The prompt says
  "Unknown publisher" because the exe is not code-signed. Everything else keeps working if you answer No.
- Windows that draw themselves (games, canvases, remote desktops) are read with OCR in the same `see`.
- Long lists say how much is in view and, when the app knows it, how many rows there are.
- Hold keys and mouse buttons between calls (`key action=down/up`, `click state=down/up`).
- Relative mouse movement (`click button=none dx dy`).
- Read and select text (`element selection` / `select_text`).
- Pictures in the clipboard (`clipboard get_image` / `set_image`).
- Record what the computer plays (`audio`).
- Hand a browser tab to you for sign-in or CAPTCHA (`browser handoff`).

## Tools

| Tool | What it is for |
|---|---|
| `see` | **Primary sense.** Compact text tree (`e12 button "Save"`). Modes: `tree`, `text`, `ocr`. |
| `table` | Structured rows and headers from visible UI Automation tables, grids, or lists. |
| `screenshot` | Pixels when text is not enough (`marks` overlays refs, `region` zooms in). |
| `find` | Locate elements by name/role; falls back to OCR. |
| `wait` | Wait for element/window/text, stability, or `until: "change"`. |
| `click` `type` `key` `scroll` `drag` | Input with `expect` assertions. Accepts refs (`e12`, `t3`), names, or screenshot pixels. |
| `browser` | DevTools control for Chrome/Edge: page text, isolated refs (`d12`), background input, screenshots, uploads, downloads, diagnostics, `evaluate`, `handoff` to the person. |
| `element` | Direct accessibility API actions (invoke, toggle, select, set_value, select_text, selection) on background windows. |
| `audio` | Record what the computer is playing to a WAV file (asks first). |
| `window` | List, focus, close, minimize, maximize, move, resize (foreign windows ask first). |
| `app` | Launch an app, file, or URL and wait until it accepts input. |
| `identity` | Set this agent session's display name and colour on the island, panel, and tray. |
| `clipboard` `shell` `file` | Fast paths that do not need a GUI (`file delete` uses the Recycle Bin). |
| `batch` | Several calls in one round-trip, one delta, stops on first failure. |
| `status` | Monitors, active window, policy, emergency-stop state, recent calls. |

## Browser extension (your own Chrome / Edge)

With the extension connected, the agent works in **your** browser — background tabs with your logins, inside a cyan **Argus** tab group.

1. Open `chrome://extensions` or `edge://extensions` and enable **Developer mode**.
2. **Load unpacked** → `%LOCALAPPDATA%\Programs\Argus\extension`.
3. Pin the Argus icon to open the live side panel (**Stop all agents**, master switch, **Release tabs**).

- Nothing listens on the network (native messaging + per-user named pipe).
- Risky actions (`evaluate` JS, file uploads, closing your tabs) always ask you first.
- Bank, payment, and password sites (`browser.deny_sites`) are refused.
- Brave, Opera, Opera GX, and Vivaldi share the Chrome registration (untested).

## What you see while it works

![Status island: thinking, asking for approval, stopped](docs/img/island-states.png)

![Click target reticle: shown, about to click, gone after the click](docs/img/reticle.png)

- **Status island** at the top centre of your screen: agent name, current action, and a red **Stop** button.
- **Approval cards** for risky commands: only a physical mouse click can press **Allow** or **Resume**.
- **Excluded from screenshots and OCR**, follows Windows *Animation effects*, localized in EN / RU / UK.
- **Tray icon** for logs, report, diagnostics, and stopping a session.

## Safety

- **Quick stop**: press **Esc twice** (only real key presses count; armed while an agent acts).
- **Emergency stop**: **`Ctrl+Alt+Shift+K`** halts every session at once and releases held keys.
- **Yields to you**: move the mouse or type and Argus pauses instead of fighting you.
- **Your windows stay yours**: closing/moving/resizing windows the agent didn't open asks you first.
- **Local audit journal & HTML report**: run `argus report` to inspect every retained call in `%LOCALAPPDATA%\Argus\audit`.

## Listed on

- [Glama](https://glama.ai/mcp/servers/Smok1414/argus): score and repository checks. Argus needs a Windows desktop, so it runs on your PC, not in their online inspector.
- [Official MCP Registry](https://registry.modelcontextprotocol.io/v0/servers?search=io.github.Smok1414/argus): `io.github.Smok1414/argus`

## Documentation

| Doc | Contents |
|---|---|
| [docs/reference.md](docs/reference.md) | Links, shared host, HTTP daemon, CLI workflows, recording, config, tests, troubleshooting, and limits |
| [ARCHITECTURE.md](ARCHITECTURE.md) | Design decisions and architecture |
| [docs/http.md](docs/http.md) | Streamable HTTP daemon, sign-in task, and WSL notes |
| [docs/workflows.md](docs/workflows.md) | Recorded CLI workflow format and replay rules |
| [docs/benchmarks/METHODOLOGY.md](docs/benchmarks/METHODOLOGY.md) | How token and latency benchmarks are measured |
| [PRIVACY.md](PRIVACY.md) | What stays local and what is sent to your AI client |
| [CHANGELOG.md](CHANGELOG.md) | Release notes |
