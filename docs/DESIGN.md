# Argus 2.0 design direction

## Intent

Argus is a local Windows control surface. The site should explain where an agent acts, what the person can see, and how to stop it. It should feel like a precise desktop instrument rather than a generic product dashboard. The visual centerpiece is a labeled workspace diagram, clearly presented as an illustration rather than a screenshot of a finished interface.

## Tokens

| Role | Token | Value | Use |
| --- | --- | --- | --- |
| Background | `--graphite` | `#121b1d` | Main canvas |
| Raised surface | `--slate` | `#1d292b` | Workspace panes |
| Hairline | `--line` | `#526466` | Boundaries and ruled guides |
| Primary text | `--paper` | `#e8f0eb` | Headings and instructions |
| Muted text | `--mist` | `#a6b7b5` | Supporting copy |
| Agent | `--teal` | `#45d3bd` | Agent identity and active controls |
| Intervention | `--amber` | `#f2bd72` | Approval and caution |
| Halt | `--red` | `#ef8277` | Stop and failed state |

System UI typography keeps the offline page fast and familiar on Windows. Segoe UI is the first choice for body and display copy; Cascadia Code or Consolas is reserved for command fragments, coordinates, and tool references. Large headings use compact line height and normal sentence case. The maximum reading width is about 68 characters.

## Layout

The header holds a compact mark, page sections, and the installation action. The hero uses a split grid: the promise and primary action on the left, an Argus workspace diagram on the right. The diagram has a desktop plane, a browser plane, a visible activity rail, and distinct agent, approval, and stop cues. Below it, full-width ruled sections explain the two browser routes, safety, and setup. On small screens, each plane stacks in reading order and the navigation becomes a disclosure button.

```text
desktop:  [ mark | navigation | install ]
          [ headline / intro    | workspace illustration ]
          [ route explanation: desktop | browser ]
          [ installation steps + local commands ]
          [ safety / limits / footer ]

mobile:   [ mark | menu ]
          [ headline / intro ]
          [ workspace illustration ]
          [ routes ]
          [ installation steps ]
          [ safety / limits ]
```

All body content is left aligned. Rules, pane edges, and small coordinate marks describe structure; they do not decorate empty space. Teal belongs to the agent and confirmed active state. Amber and red remain reserved for approval and halt/failure so the person can read status quickly.

## Interaction and copy decisions

- Navigation uses real page anchors and works without JavaScript.
- The mobile menu exposes its expanded state and closes on Escape or after choosing a section.
- Copy buttons use the Clipboard API with a local-page fallback and announce success or failure in a live region.
- A route selector explains the extension route and the separate agent browser; both explanations are present in the HTML when scripting is unavailable.
- The installation guide points to release contents and source scripts already in the repository. It does not offer an invented download endpoint or imply that a built archive is present.
- The illustration uses representative labels and marks itself as a diagram, avoiding fabricated performance figures or a false screenshot claim.
- Motion is limited to control feedback and is removed under `prefers-reduced-motion: reduce`.

## Evidence and limits

Installation copy follows `install.ps1`, `install.cmd`, `release.ps1`, and `README.md`. Browser route wording follows `BrowserTools` (`auto`, `yours`, `agent`) and the extension manifest. Agent identity and pointer wording follows `Identity`, `Overlay`, and `BrowserTools`. The product plan is in `docs/V2_PLAN.md`. The site is a static local introduction under `docs/site/`; it uses no CDN, analytics, hosted fonts, remote images, or publishing step.
