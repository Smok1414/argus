# Benchmark methodology

`tests/bench.mjs` measures what an agent pays to get a small task done on a real Windows desktop through Argus, in two
ways:

- **argus** — read the UI as text (`see`, `browser elements`), act on refs, and learn the outcome from the delta the
  action returns. `argus-batch` does the same with one `batch` call for the known sequence.
- **shots** — the classic computer-use loop: take a screenshot, act at pixel coordinates, take a screenshot again to
  see what happened. Actions are sent with `observe: "none"`, so no delta is returned. `shots-fullscreen` uses a
  screenshot of the whole monitor instead of the window.

Both run through the same Argus server on the same machine. This compares two ways of working, not products.
No other tool is measured here; results of other tools are only published after they have been run on the same
machine with their version and command recorded.

## Tasks

| Task | What has to happen | Success (checked by the harness, outside the counted calls) |
|---|---|---|
| `notepad` | Type a line into a new Notepad tab and save it under a given path through the Save dialog. | The file exists and its content equals the line. |
| `calc` | Compute 7 × 6 in Calculator. | The display shows 42. |
| `form` | In `tests/fixtures/form.html` (agent browser profile): type a name, tick "Subscribe", press "Send form". | The page shows `Thanks, Bench! … subscribed=true`. |
| `update` | In the same page, press "Change later" and find out when the page has changed (it changes 2.5 s later). | The page shows `count: 7`. |

Launching the app or opening the page is setup and is not counted: it is the same in both ways. Each variant runs
`--runs` times (default 5); the state is reset before every run (new Notepad tab, `Esc` in Calculator, page reload).

## Coordinates for the screenshot loop

A real screenshot agent reads coordinates from the image, and sometimes misses. The harness instead asks an
uncounted oracle for the exact element centre (UI Automation bounds, or the page's `getBoundingClientRect` through
`browser evaluate`) and converts it into pixels of the screenshot that was just taken, using the scale the server
reports. That is perfect visual grounding: the best case for the screenshot loop. Real agents need more steps.

## Metrics (per run; the summary is the median over successful runs)

- **Calls** — counted tool calls, i.e. model round-trips in a loop that sends one call per turn.
- **Tool+wait ms** — sum of the counted calls' durations measured by the client (request to response), plus the
  polling pauses a screenshot loop needs (`update`: one screenshot per second until the change is visible). It does
  not include model inference time, which in a real agent is added once per call and usually dominates.
- **Result chars, images, image pixels** — exact sizes of what the counted calls returned.
- **Estimated input tokens** — what the model would read back from the counted calls:
  - text: `ceil(characters / 3.6)`, a rough estimate for English-heavy output (the harness has no tokenizer;
    Cyrillic text and symbols cost more tokens per character);
  - images: Anthropic's visual-token rule, `⌈width / 28⌉ × ⌈height / 28⌉` per image after the image is scaled down
    (aspect ratio kept) to the model tier's limits — high-resolution tier (Claude 4.7 and later): 2,576 px long edge
    and 4,784 tokens; standard tier (other models): 1,568 px and 1,568 tokens
    ([Vision: resolution and token cost](https://platform.claude.com/docs/en/build-with-claude/vision#resolution-and-token-cost),
    read 2026-12-16; `imageTokens` in `tests/client.mjs` reproduces every row of the table on that page). It is applied
    to the image as returned (Argus scales screenshots to `screenshot.max_dim`, 1280 px by default). Both tiers are
    recorded; the high-resolution tier is the headline because current models use it.
  The tool definitions (`tools/list`) are sent once per session and are the same for every variant; their size is
  recorded separately and not added to the task numbers.
- **Answer in text** — whether the outcome is stated in text (a delta) or has to be read from pixels.
- **Success** — the harness's own check above; a failed run is kept in the raw data with its error.

## Reproducing

```powershell
cd src/Argus; dotnet build -c Release; cd ../..
node tests/bench.mjs --runs 5                 # all tasks; writes docs/benchmarks/results-<version>-<date>.json/.md
node tests/bench.mjs --tasks calc --latency   # one task plus per-tool latency samples
```

Leave the machine alone while it runs: Argus yields to a person using the mouse or keyboard, which shows up as
failures or long waits. The raw JSON records the Argus version, the command, the OS build, CPU, core count, memory,
Node version and the monitor layout; it contains no user or machine names.
