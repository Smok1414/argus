# argus call, argus run and recorded workflows

Argus can be driven without an MCP client: `argus call` runs one tool call from a terminal or a script, and
`argus run` replays a recorded workflow. Both go through the same server as an MCP session: the shared host and its
emergency stop, the input lock, policy, approvals, the audit journal and the foreign-window guard. Nothing is
skipped because the caller is a script.

## argus call

```text
argus call <tool> [<json arguments> | -] [--json] [--images <dir>] [--record <workflow.json>]
```

```bash
argus call window '{"action":"list"}'
argus call shell '{"command":"Get-Date"}' --json
argus call screenshot '{}' --images shots
```

- The arguments are one JSON object. `-` reads it from stdin; no argument means `{}`.
- The result text goes to stdout as UTF-8. `--json` prints the MCP result object instead. Images are not printed;
  `--images <dir>` saves them as files.
- The log stays in the log file: stderr only carries usage errors.
- Ctrl+C cancels the call the way an MCP client does (`notifications/cancelled`); the call is not retried.

From Windows PowerShell 5.1, pass the arguments on stdin. It removes the inner double quotes from an argument it
hands to a program ([about_Parsing](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/about/about_parsing#passing-arguments-that-contain-quote-characters)),
so `argus call shell '{"command":"Get-Date"}'` arrives as invalid JSON (exit 2). It also encodes what it pipes with
`$OutputEncoding`, which is US-ASCII by default, so non-ASCII text arrives as `?`. Both measured on 5.1.26100:

```powershell
$OutputEncoding = [Text.UTF8Encoding]::new($false)
'{"command":"Write-Output привет"}' | argus call shell -
```

Git Bash passes single-quoted JSON as is (measured). PowerShell 7 has not been tried.

### Exit codes

| Code | Meaning |
|---|---|
| 0 | Done. |
| 1 | The tool failed, or a step's `expect` was not met. |
| 2 | Usage error: unknown tool, bad JSON, a malformed workflow, a missing or unknown `--param`. Nothing ran. |
| 3 | Refused by policy, or the action needed approval and was not approved. |
| 4 | Halted by the emergency stop or the quick stop. |
| 5 | Busy: another session holds the mouse and keyboard. |

### Approvals

`argus call` and `argus run` are not MCP clients, so they cannot show an MCP elicitation. An action that needs approval
(a shell command under `shell.confirm`, closing a window the agent did not open, an app under `apps.confirm`) is asked
on the Argus island, where only a physical click can allow it (`guard.approval`). With the overlay off there is
nobody to ask: the action is refused, nothing runs, and the exit code is 3. A script cannot approve its own calls.

## argus run

```text
argus run <workflow.json> [--param name=value]... [--dry-run] [--json]
```

The workflow runs as one `batch` call: the steps run in order and the run stops at the first step that fails, is
refused, or whose `expect` is not met. Later steps do not run. The output has one line per step. There is no
whole-desktop observation around the run.

`--dry-run` prints the steps as written, placeholders and all, and says for each parameter whether it was given,
has a default, or is missing. It runs nothing and needs no `--param`.

A step that did not happen is not tried again by another route: the run stops and says why.

## Recording

```bash
argus call app '{"action":"launch","name":"notepad"}' --record note.json
```

or, for everything an agent does in an MCP session, start the server with `--record-workflow`:

```json
{ "mcpServers": { "argus": { "command": "C:\\Tools\\argus.exe", "args": ["--record-workflow", "C:\\work\\task.json"] } } }
```

Recording appends to an existing file, so `argus call --record` builds a workflow one step at a time. The file is
rewritten on every step; comments in it are lost.

What is recorded, and how:

- **Only successful actions.** Failed calls, reads (`see`, `find`, `screenshot`, `status`, `table`, browser `read`,
  `tabs`, `elements`…) and `identity` are skipped. `wait` is kept: it is how a replay waits for the screen. A `batch`
  is recorded as its steps.
- **Typed text is never written.** `text`, `value` and `content` become parameters (`{{text_1}}`, `{{value_1}}`,
  `{{content_1}}`) with a description of the step they belong to. An `expect` that contains a typed value gets the
  placeholder instead. A window title that contains a typed value is not used as a check.
- **Session refs become selectors.** An element ref (`e12`) becomes `#automationId`, or `role:Name` when the
  automation id is missing or only digits. A window ref (`w3`) becomes the window's process name. An OCR ref (`t4`)
  becomes its text. Names, queries and titles you passed are kept as they are.
- **Checks are added where they are safe.** A step that opened exactly one window gets `expect: { window: ... }`: the
  new window's title, or the process name for `app` (an app's first title names whatever document it restored).
- **Warnings instead of guesses.** A step that cannot be replayed reliably keeps a `warning`: pixel coordinates, a
  browser element id (`d12` is only valid in the session that saw it), a password field, a window or element that was
  gone before it could be named. `--dry-run` shows them.

Everything else is stored as it was sent: key combinations, URLs, file paths, and **shell commands in full**. A shell
command that contained a password contains it in the workflow too.

## The file

```json
{
  "argus_workflow": 1,
  "name": "save-note",
  "description": "Recorded by Argus 1.0.0 on 2026-12-17.",
  "params": {
    "text_1": { "description": "text for step 3 (type)" },
    "text_2": { "description": "text for step 5 (type into edit \"File name:\")", "default": "C:\\notes\\today.txt" }
  },
  "steps": [
    { "tool": "app", "args": { "action": "launch", "name": "notepad", "expect": { "window": "Notepad" } } },
    { "tool": "key", "args": { "keys": "ctrl+n", "window": "Notepad" } },
    { "tool": "type", "args": { "text": "{{text_1}}", "window": "Notepad" } },
    { "tool": "key", "args": { "keys": "ctrl+s", "window": "Notepad", "expect": { "window": "Save as" } } },
    { "tool": "type", "args": { "text": "{{text_2}}", "target": "edit:File name:", "clear": true, "submit": true } },
    { "tool": "wait", "args": { "until": "gone", "target": "edit:File name:", "timeout_ms": 5000 } },
    { "tool": "window", "args": { "action": "close", "window": "Notepad" } }
  ]
}
```

- `argus_workflow` is the format version. This Argus reads version 1 and refuses a newer one (exit 2).
- `params`: names are letters, digits and `_`. `default` is used when `--param` does not give the value.
- `steps`: at most 100 (the batch limit). Each has `tool`, `args`, and optionally `continue_on_error: true`. A step
  cannot be a `batch`. `args` takes any argument of the tool, including `expect`.
- `{{name}}` is replaced in every string of `args`, nested ones included. Every placeholder must be declared in
  `params`. The value is pasted as it is, once; a value is not searched for placeholders again.
- Comments (`//`, `/* */`) and trailing commas are accepted.

## A workflow is a script

Read a workflow before you run it, like any script from someone else. It can launch programs, run shell commands, type
into windows and close the windows it opened. `argus run` gives it no more rights than an MCP session has: policy,
approvals and the emergency stop apply to every step. A parameter that ends up inside a shell command is part of that
command: do not fill one from text you do not trust.

## Limits

- No conditions or loops: a workflow is a straight sequence. Branch in the calling script on the exit code.
- A process-name window selector picks the front-most window when several windows of one process match, and refuses
  when windows of different processes match. Close other windows of the same app before a replay, or edit the
  selector to a title.
- A workflow recorded on one machine names elements and windows in that machine's UI language.
- Pixel coordinates replay only with the same window size, position and scaling.
- Acceptance on the real desktop (`tests/workflow-replay.mjs`: Notepad, a browser form and a table cell, each
  replayed five times) has not been run on this build yet.
