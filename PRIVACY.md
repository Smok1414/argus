# Argus privacy policy

_Last updated: 19 December 2026_

This policy covers the Argus browser extension ("the extension") and the Argus app for Windows it works with.

## What the extension does

The extension lets the Argus app, running on the same computer, read and operate browser tabs on behalf of an AI agent
that you connected to Argus yourself. It talks only to that local app, through the browser's native messaging, which
the browser restricts to the Argus app registered on your computer.

## Data the extension handles

While an agent works in a tab, the extension reads from that tab what the agent needs to act: the page's text and
structure, the address and title, screenshots of the page, and the list of your open tabs and their titles. It also
reads the list of downloads started while the agent works, so the agent can tell you where a file was saved.

All of it is passed to the Argus app on your computer and nowhere else. The extension does not send data to the
developer or to any other server, contains no analytics, no advertising and no remote code.

What the agent then does with that data is decided by you and by the AI service you connected to Argus: the agent
(for example Claude, Codex or Cursor) receives what Argus reads so that it can do the task you gave it, under that
service's own privacy terms.

## What is stored

- In the browser, for the current browser session only: which tabs the agent opened, which tabs you took back from
  it, and the recent activity list shown in the side panel. They are cleared when the browser closes.
- In the browser, until you change it: whether agents may use this browser (the switch in the side panel).
- On your computer, by the Argus app: an audit journal of the actions agents took, kept locally so you can review
  them. Typed text is not written to it.

## Your control

- The browser shows its "is debugging this browser" bar on every tab Argus controls. Pressing **Cancel** on it takes
  that tab away from Argus.
- The side panel switch **Let agents use this browser** turns access off; **Release tabs** gives every tab back.
- Running JavaScript in a page and uploading files always ask you first. Banking, payment, password-manager and
  account sites are refused by default.
- Removing the extension or the Argus app removes its access. Deleting the Argus folder removes the local journal.

## Data sale and use

Data is not sold, not transferred to third parties by the developer, not used for advertising, and not used to
determine creditworthiness or for lending.

## Contact

Questions about this policy: open an issue in the Argus repository or write to the address shown on the extension's
Chrome Web Store page.
