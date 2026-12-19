# Argus 2.0 completion plan

## Product direction

A local Windows control surface with visible agent identity, reliable background actions, readable activity, and clear recovery. Graphite surfaces, readable system typography, teal as the default agent colour, and reserved amber/red for approvals and failures. All resources ship locally; no analytics or external fonts.

## Implementation ownership

1. Chrome side panel: keyed activity timeline, agent filters, search, grouped runs, live duration, accessible settings and complete en/ru/uk states.
2. Windows overlay: identity capsule, elapsed action time, restrained motion, monitor-aware labels, accessible Stop and physically protected Resume.
3. Table reader and doctor: bounded structured UIA reading; honest setup checks and an explicitly requested bridge repair.
4. HTML report: searchable session cards, failure navigation, tool/client summaries, optional recorded frames and safe escaping.
5. Windows tray: identity/status, Stop, reports and local diagnostics; no synthetic Resume route.
6. Product site: offline responsive introduction and installation guide under docs/site, with working local interactions and accurate capability descriptions.
7. Recorder: opt-in frame capture, capture-time privacy masks, bounded work/disk use, reliable association with report entries.
8. Integration: registration, configuration, version 1.0.0, CLI help, packaging, background browser reliability and documentation.

## Safety and compatibility

- Preserve both MCP protocol generations and all existing tools.
- Keep policy refusals, human approvals, emergency stop and physical takeover authoritative.
- Never retry an uncertain action through another route.
- Do not close or discard unrelated user windows during cleanup.
- Keep recording disabled by default; report captured scope and limitations accurately.
- Preserve the existing extension message protocol, adding only optional fields when required.
- Summaries must describe the retained activity window rather than claim full-day totals without full-day data.

## Final validation phase

No builds, tests, or desktop validation while parallel implementation is in progress. After integration: compile, validate extension/HTML scripts, run protocol and deterministic regressions, inspect rendered interfaces, then run the real desktop suite serially. Fix failures and rerun only affected checks. Record limitations and produce the release package only after these checks.

## Completion criteria

Every listed surface is implemented and wired into the product; no placeholder controls, invented metrics or unfinished setup paths. Version numbers agree across the server, extension and documentation. The final response identifies deliverables, validation results and any environment-dependent limitations.
