# Spike: letting the agent work on its own desktop

Question: can Argus run an agent's apps somewhere the person does not see them (a second Win32 desktop, a child
session, Windows' Agent Workspace), so the agent never takes the person's mouse, keyboard or focus — without admin
rights and without weakening the safety model? This is a spike, not a feature: no product code changed.

## What was measured

[`docs/spikes/isolated-desktop.ps1`](spikes/isolated-desktop.ps1) creates a desktop with `CreateDesktop` on the
interactive window station, starts two Win32 windows there (Character Map, and a WinForms form with a text box), and
from a thread on the person's desktop and from a thread attached to the new desktop tries window enumeration, UI
Automation (tree and `ValuePattern.SetValue`) and `PrintWindow`. It never calls `SendInput`: synthetic input goes to the
input desktop, which is the person's screen.

Run on Windows 10.0.26300 (Windows 11), from a process that is not elevated, on 2026-12-16:

| Check | Result |
|---|---|
| `CreateDesktop` without admin rights | succeeded |
| The person's screen stays the input desktop | yes (`OpenInputDesktop` still opens it) |
| A process started with `STARTUPINFO.lpDesktop = "WinSta0\<name>"` opens its window there | yes, for both apps; nothing appeared on the person's screen |
| `EnumDesktopWindows` finds those windows | yes |
| UI Automation tree, from either thread | Character Map: 170 elements; the form: 7 elements — the same from both threads |
| `ValuePattern.SetValue` on the text box, from either thread | worked; the captured image shows the new text |
| `PrintWindow(PW_RENDERFULLCONTENT)`, from either thread | real window content (checked by eye; the form came out at the wrong scale because the script is not DPI-aware) |
| `CloseDesktop` after the apps were ended | succeeded |

So, for classic Win32 apps, the parts Argus uses to *see* (UI Automation, window capture) and the accessibility
actions it already prefers for clicks and values work on a desktop the person never sees, without admin rights.

## What was not measured, and why it matters

- **Keyboard and mouse.** Argus types and clicks with `SendInput`. Microsoft documents that only the input desktop
  receives user input ([Desktops](https://learn.microsoft.com/en-us/windows/win32/winstation/desktops)), so typing
  and pointer actions would have to become UI Automation actions (`Invoke`, `SetValue`, `Toggle`…) or window messages
  (not tested; many apps ignore posted keyboard messages). Apps without UI Automation patterns could not be driven.
- **Packaged apps** (the new Notepad, Calculator, Settings) are started through activation, not `CreateProcess`.
  Whether they honour `lpDesktop`: not tested, not known.
- **Browsers.** Argus drives its browser through DevTools, which does not use the input desktop, so a browser started
  on a hidden desktop may work fully. Not tested (GPU rendering on a desktop that is never shown is the open question).
- **Windows.Graphics.Capture** on a desktop that is not shown: not known; Argus would have to rely on `PrintWindow`.
- **The clipboard** belongs to the window station, not the desktop
  ([Window stations](https://learn.microsoft.com/en-us/windows/win32/winstation/window-stations)): an agent on a second
  desktop of the same station still shares the person's clipboard.
- **Cleanup.** Desktops cannot be closed while threads or windows use them, and Sysinternals notes that its own tool
  cannot delete desktops ([Desktops tool](https://learn.microsoft.com/en-us/sysinternals/downloads/desktops)): apps
  left running there would be invisible to the person.

## Safety

Argus's rule is that the person always sees that an agent is in control (ARCHITECTURE 7b). A hidden desktop breaks
that by design. A version of it would need, at least: a live picture of the agent's desktop on the person's screen
(a `PrintWindow` feed in the overlay), the kill switch and approvals staying on the person's desktop (they would —
the host lives there), and an end-of-session sweep that ends every process Argus started on that desktop. The
input lock, deny lists, approvals and audit would apply unchanged because they live in the server, not on a desktop.

## Child sessions and Agent Workspace

- **Child sessions** are a full second logon session inside the user's session
  ([Child sessions](https://learn.microsoft.com/en-us/windows/win32/termserv/child-sessions)): one per system, enabled
  with `WTSEnableChildSessions` and reached only through the Remote Desktop ActiveX control (`ConnectToChildSession`).
  Real input works there. Whether enabling them needs admin rights, and on which Windows editions they exist, is not
  documented on that page; not tested here because enabling them changes the system.
- **Windows Agent Workspace** is in private preview, and contained MCP servers run in a separate agent session with no
  access to the apps and windows the person is using
  ([MCP containment](https://learn.microsoft.com/en-us/windows/ai/mcp/servers/mcp-containment)). Argus's job is the
  person's own apps, so it cannot run contained; see [windows-native-mcp.md](windows-native-mcp.md).

## Recommendation

Do not build a hidden-desktop mode now. It would work only for apps that expose UI Automation patterns, it removes
the person's view of what the agent does, and the browser case (the most valuable one) is unmeasured. The cheaper
win shipped instead: focus return and `app(focus=false)` (ARCHITECTURE 7g4) keep the agent out of the person's way on
the shared desktop.

If it is picked up later, as an opt-in `app(desktop="agent")`, the next measurements are: a DevTools-driven Chrome on
the hidden desktop (renders? screenshots?), packaged-app activation with `lpDesktop`, and a `PrintWindow` feed into
the overlay at a usable frame rate. Estimate (a guess, not a measurement): about a week for those measurements and a
prototype limited to UI Automation actions, then two to three weeks to make it a feature with the picture-in-picture
view, cleanup and tests. Child sessions would need the admin and edition questions answered first.
