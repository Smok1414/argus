// Reproducible benchmark harness on the real desktop (drives real windows: leave the machine alone while it runs).
//
//   node tests/bench.mjs [--runs 5] [--tasks notepad,calc,form,update] [--latency] [--out docs/benchmarks] [--no-write]
//
// Every task is done in two (calculator: four) ways through this same server:
//   argus  — read the UI as text, act on refs, learn the result from the action's delta (the Argus fast path);
//   shots  — the classic computer-use loop: screenshot, act at pixel coordinates, screenshot again, no deltas.
// It compares approaches on equal footing; it is not a measurement of any other product.
// The shots variant gets its coordinates from an uncounted "oracle" (element bounds read through UI Automation or the
// page) — a perfect visual grounding, the best case for that approach. See docs/benchmarks/METHODOLOGY.md.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { McpClient, tokens, imageSize, EXE } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const argv = process.argv.slice(2);
const opt = (name, def) => { const i = argv.indexOf(name); return i >= 0 && i + 1 < argv.length ? argv[i + 1] : def; };
const RUNS = Math.max(1, Number(opt('--runs', '5')));
const TASKS = opt('--tasks', 'notepad,calc,form,update').split(',').map((s) => s.trim()).filter(Boolean);
const OUT = path.resolve(opt('--out', path.join(here, '..', 'docs', 'benchmarks')));
const WRITE = !argv.includes('--no-write');
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const median = (a) => { if (!a.length) return null; const s = [...a].sort((x, y) => x - y); const m = s.length >> 1; return s.length % 2 ? s[m] : Math.round((s[m - 1] + s[m]) / 2); };

// A private config: no audit entries in the person's journal, no extension (the agent's own browser profile is used),
// page scripts allowed for the oracle (the oracle reads element rectangles; it never changes a page).
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-bench-'));
const config = path.join(work, 'config.json');
fs.writeFileSync(config, JSON.stringify({ audit: { enabled: false }, recording: { enabled: false }, browser: { extension: false, evaluate: 'allow' } }));
const c = new McpClient({ args: ['--config', config], elicit: () => true });
await c.init();

class BenchError extends Error {}

/** Counted calls: what a model would send and read back. Oracle calls go to `c.call` directly and are not counted. */
function tracker() {
  const t = { calls: 0, toolMs: 0, chars: 0, images: 0, imagePx: 0, tokens: 0, tokensStd: 0, sleptMs: 0, steps: [] };
  t.call = async (tool, args) => {
    const r = await c.call(tool, args);
    t.calls++; t.toolMs += r.ms; t.chars += r.text.length; t.tokens += tokens(r, 'high'); t.tokensStd += tokens(r, 'standard');
    for (const img of r.images) {
      const d = imageSize(Buffer.from(img.data, 'base64'), img.mimeType);
      t.images++; if (d) t.imagePx += d.w * d.h;
    }
    t.steps.push({ tool, action: args.action, ms: r.ms, chars: r.text.length, images: r.images.length, isError: r.isError });
    if (r.isError) throw new BenchError(`${tool} ${JSON.stringify(args).slice(0, 120)} failed: ${r.text.slice(0, 400)}`);
    return r;
  };
  t.sleep = async (ms) => { t.sleptMs += ms; await sleep(ms); };
  return t;
}

const results = {};
async function measure(task, variant, fn, { reset } = {}) {
  (results[task] ??= {})[variant] ??= [];
  for (let i = 0; i < RUNS; i++) {
    if (reset) await reset(i);
    const t = tracker();
    const t0 = performance.now();
    let ok = false, answerInText = false, error = null;
    try { ({ ok, answerInText } = await fn(t, i)); } catch (e) { error = e.message; }
    const run = {
      run: i + 1, success: ok && !error, answerInText, calls: t.calls, toolMs: t.toolMs,
      // Wall time of the counted part: tool calls plus the polling delays a screenshot loop needs; oracle calls excluded.
      wallMs: t.toolMs + t.sleptMs, resultChars: t.chars, images: t.images, imagePx: t.imagePx, estTokens: t.tokens, estTokensStandard: t.tokensStd,
      error, steps: t.steps, oracleMs: Math.round(performance.now() - t0) - t.toolMs - t.sleptMs,
    };
    results[task][variant].push(run);
    console.log(`${task.padEnd(8)} ${variant.padEnd(14)} run ${i + 1}: ${run.success ? 'ok  ' : 'FAIL'} ${String(run.calls).padStart(2)} calls ${String(run.wallMs).padStart(6)} ms ~${String(run.estTokens).padStart(6)} tok${error ? '  ' + error.split('\n')[0] : ''}`);
  }
}

// ---- oracle helpers (uncounted) -------------------------------------------------------------------------------

async function windowRect(w) {
  const list = await c.call('window', { action: 'list' });
  const line = list.text.split('\n').find((l) => l.startsWith(w + ' '));
  const m = line?.match(/ (\d+)x(\d+)@(-?\d+),(-?\d+)/);
  if (!m) throw new BenchError(`oracle: no geometry for ${w}: ${line}`);
  return { w: +m[1], h: +m[2], x: +m[3], y: +m[4] };
}

async function elementCenter(target, w) {
  const info = await c.call('element', { action: 'info', target, window: w });
  const m = info.text.match(/bounds: (-?\d+),(-?\d+) (\d+)x(\d+)/);
  if (!m) throw new BenchError(`oracle: no bounds for ${target}: ${info.text.slice(0, 200)}`);
  return { x: +m[1] + +m[3] / 2, y: +m[2] + +m[4] / 2 };
}

/** Screen point → pixel of a screenshot whose response says "image WxH (… scale s)" and whose area starts at origin. */
function toShot(p, origin, shotText) {
  const s = Number(shotText.match(/scale ([\d.]+)/)?.[1] ?? 1);
  return { x: Math.round((p.x - origin.x) * s), y: Math.round((p.y - origin.y) * s) };
}

async function monitorOf(rect) {
  const st = await c.call('status', {});
  const mons = [...st.text.matchAll(/monitor (\d+): (\d+)x(\d+) @(-?\d+),(-?\d+)/g)].map((m) => ({ n: +m[1], w: +m[2], h: +m[3], x: +m[4], y: +m[5] }));
  const cx = rect.x + rect.w / 2, cy = rect.y + rect.h / 2;
  return mons.find((m) => cx >= m.x && cx < m.x + m.w && cy >= m.y && cy < m.y + m.h) ?? mons[0];
}

// ---- machine description (no user or machine names) ----------------------------------------------------------

const status = await c.call('status', {});
const machine = {
  os: `${os.type()} ${os.release()}`, arch: os.arch(), cpu: os.cpus()[0]?.model?.trim(), cores: os.cpus().length,
  ramGB: Math.round(os.totalmem() / 2 ** 30), node: process.version,
  monitors: [...status.text.matchAll(/monitor \d+: [^\n]+/g)].map((m) => m[0]),
};
const version = (status.text.match(/argus (\d[\w.+-]*)/) ?? [])[1] ?? 'unknown';
const toolList = (await c.request('tools/list')).msg.result;
const toolListChars = JSON.stringify(toolList.tools).length;
console.log(`argus ${version} · ${EXE}\n${machine.os} · ${machine.cpu} · ${machine.monitors.join('; ')}\nruns per variant: ${RUNS}\n`);

// ---- latency micro-benchmarks (optional) ----------------------------------------------------------------------

let latency = null;
if (argv.includes('--latency')) {
  latency = {};
  const launch = await c.call('app', { action: 'launch', name: 'calc' });
  const w = launch.text.match(/window (w\d+)/)[1];
  async function sample(name, tool, args, n = 9, reset = false) {
    const ms = [], tok = [];
    for (let i = 0; i < n; i++) {
      if (reset) await c.call('key', { keys: 'esc', window: w, observe: 'none' });
      const r = await c.call(tool, args); if (r.isError) throw new Error(name + ': ' + r.text); ms.push(r.ms); tok.push(tokens(r));
    }
    latency[name] = { medianMs: median(ms), medianTokens: median(tok), n };
    console.log(`${name.padEnd(46)} median ${String(median(ms)).padStart(5)} ms   ~${String(median(tok)).padStart(5)} tokens`);
  }
  await sample('see (text tree)', 'see', { window: w });
  await sample('find #num7Button', 'find', { query: '#num7Button', window: w });
  await sample('screenshot (window)', 'screenshot', { window: w });
  await sample('screenshot screen (full monitor)', 'screenshot', { window: 'screen' });
  await sample('click by ref + delta', 'click', { target: '#num1Button', window: w }, 9, true);
  await sample('element invoke (no mouse) + delta', 'element', { action: 'invoke', target: '#num1Button', window: w }, 9, true);
  await sample('key + delta', 'key', { keys: '2', window: w }, 9, true);
  await c.call('window', { action: 'close', window: w });
  console.log('');
}

// ---- task: Notepad — type a text and save it to a file --------------------------------------------------------

if (TASKS.includes('notepad')) {
  const dir = path.join(work, 'notepad');
  fs.mkdirSync(dir, { recursive: true });
  const TEXT = 'Argus benchmark: quarterly totals 1240 / 980 / 1515, owner Kyiv office.';
  const launch = await c.call('app', { action: 'launch', name: 'notepad' });
  const w = launch.text.match(/window (w\d+)/)?.[1];
  if (!w) throw new Error('notepad did not start: ' + launch.text);
  const fresh = async () => { await c.call('key', { keys: 'ctrl+n', window: w, observe: 'none' }); };
  const onDisk = (file) => fs.existsSync(file) && fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n').trimEnd() === TEXT;

  await measure('notepad', 'argus', async (t, i) => {
    const file = path.join(dir, `argus-${i}.txt`);
    await t.call('type', { text: TEXT, window: w });
    const save = await t.call('key', { keys: 'ctrl+s', window: w });
    const field = save.text.match(/Δ focus → (e\d+) edit/)?.[1];
    if (!field) throw new BenchError('the Save dialog did not show its file-name field in the delta');
    const saved = await t.call('type', { text: file, target: field, clear: true, submit: true });
    return { ok: onDisk(file), answerInText: /gone|title/.test(saved.text) };
  }, { reset: fresh });

  await measure('notepad', 'shots', async (t, i) => {
    const file = path.join(dir, `shots-${i}.txt`);
    const s1 = await t.call('screenshot', {});
    const size = s1.text.match(/image (\d+)x(\d+)/);
    await t.call('click', { x: Math.round(+size[1] / 2), y: Math.round(+size[2] / 2), observe: 'none' }); // into the page
    await t.call('screenshot', {});
    await t.call('type', { text: TEXT, observe: 'none' });
    await t.call('screenshot', {});
    await t.call('key', { keys: 'ctrl+s', observe: 'none' });
    await t.call('screenshot', {}); // the Save dialog, its file-name field focused
    await t.call('key', { keys: 'ctrl+a', observe: 'none' });
    await t.call('type', { text: file, submit: true, observe: 'none' });
    await t.call('screenshot', {}); // the dialog is gone and the title shows the file name
    return { ok: onDisk(file), answerInText: false };
  }, { reset: fresh });

  // Close the benchmark tabs without saving anything else.
  for (let k = 0; k < 2 * RUNS + 2; k++) {
    const r = await c.call('key', { keys: 'ctrl+w', window: w });
    const dont = r.text.match(/(e\d+) button "(?:Не сохранять|Don.t save|Не зберігати)"/i)?.[1];
    if (dont) await c.call('click', { target: dont });
    if (r.isError || /window closed|gone/.test(r.text)) break;
  }
}

// ---- task: Calculator — compute 7 × 6 and know the result -----------------------------------------------------

if (TASKS.includes('calc')) {
  const launch = await c.call('app', { action: 'launch', name: 'calc' });
  const w = launch.text.match(/window (w\d+)/)?.[1];
  if (!w) throw new Error('calculator did not start: ' + launch.text);
  const keys = ['#num7Button', '#multiplyButton', '#num6Button', '#equalButton'];
  const reset = async () => { await c.call('key', { keys: 'esc', window: w, observe: 'none' }); };
  const shows42 = async () => /\b42\b/.test((await c.call('element', { action: 'info', target: '#CalculatorResults', window: w })).text);

  await measure('calc', 'argus-batch', async (t) => {
    await t.call('see', { window: w, detail: 'interactive' });
    const r = await t.call('batch', { steps: keys.map((k) => ({ tool: 'click', args: { target: k, window: w } })) });
    return { ok: await shows42(), answerInText: /\b42\b/.test(r.text) };
  }, { reset });

  await measure('calc', 'argus', async (t) => {
    await t.call('see', { window: w, detail: 'interactive' });
    let last;
    for (const k of keys) last = await t.call('click', { target: k, window: w });
    return { ok: await shows42(), answerInText: /\b42\b/.test(last.text) };
  }, { reset });

  for (const [variant, full] of [['shots', false], ['shots-fullscreen', true]]) {
    await measure('calc', variant, async (t) => {
      const rect = await windowRect(w);
      const mon = full ? await monitorOf(rect) : null;
      const shot = () => t.call('screenshot', full ? { window: `screen:${mon.n}` } : { window: w });
      let s = await shot();
      for (const k of keys) {
        const p = toShot(await elementCenter(k, w), full ? mon : rect, s.text);
        await t.call('click', { x: p.x, y: p.y, observe: 'none' });
        s = await shot();
      }
      return { ok: await shows42(), answerInText: false }; // the answer is in the last image
    }, { reset });
  }
  await c.call('window', { action: 'close', window: w });
}

// ---- tasks in the agent's own browser: a form, and a page that updates later -----------------------------------

if (TASKS.includes('form') || TASKS.includes('update')) {
  const url = pathToFileURL(path.join(here, 'fixtures', 'form.html')).href;
  const open = await c.call('browser', { in: 'agent', action: 'open', url });
  if (open.isError) throw new Error('browser open failed: ' + open.text);
  const reload = async () => { await c.call('browser', { in: 'agent', action: 'reload' }); };
  const page = async (expr) => (await c.call('browser', { in: 'agent', action: 'evaluate', expression: expr })).text;
  const centers = async (ids) => JSON.parse(await page(`JSON.stringify({ vw: innerWidth, at: ${JSON.stringify(ids)}.map(id => { const r = document.getElementById(id).getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; }) })`));
  /** CSS viewport point → pixel of the browser screenshot whose response says "(WxH, captured through DevTools". */
  const inShot = (pt, vw, shotText) => { const iw = Number(shotText.match(/\((\d+)x(\d+), captured/)[1]); return { x: Math.round(pt[0] * iw / vw), y: Math.round(pt[1] * iw / vw) }; };
  const ids = (text) => ({
    name: text.match(/(d\d+) input\[text\] "Your name"/)?.[1],
    sub: text.match(/(d\d+) input\[checkbox\] "Subscribe/)?.[1],
    send: text.match(/(d\d+) button "Send form"/)?.[1],
    later: text.match(/(d\d+) button "Change later"/)?.[1],
  });

  if (TASKS.includes('form')) {
    const done = async () => /Thanks, Bench! city=Kyiv subscribed=true/.test(await page(`document.getElementById('result').textContent`));
    await measure('form', 'argus-batch', async (t) => {
      const el = ids((await t.call('browser', { in: 'agent', action: 'elements' })).text);
      const r = await t.call('batch', { steps: [
        { tool: 'browser', args: { in: 'agent', action: 'type', target: el.name, text: 'Bench' } },
        { tool: 'browser', args: { in: 'agent', action: 'click', target: el.sub } },
        { tool: 'browser', args: { in: 'agent', action: 'click', target: el.send } },
      ] });
      return { ok: await done(), answerInText: /Thanks, Bench!/.test(r.text) };
    }, { reset: reload });

    await measure('form', 'argus', async (t) => {
      const el = ids((await t.call('browser', { in: 'agent', action: 'elements' })).text);
      await t.call('browser', { in: 'agent', action: 'type', target: el.name, text: 'Bench' });
      await t.call('browser', { in: 'agent', action: 'click', target: el.sub });
      const r = await t.call('browser', { in: 'agent', action: 'click', target: el.send });
      return { ok: await done(), answerInText: /Thanks, Bench!/.test(r.text) };
    }, { reset: reload });

    await measure('form', 'shots', async (t) => {
      const { vw, at } = await centers(['name', 'sub', 'send']);
      let s = await t.call('browser', { in: 'agent', action: 'screenshot' });
      let shotId = s.text.match(/^(b\d+)/m)[1];
      let p = inShot(at[0], vw, s.text);
      await t.call('browser', { in: 'agent', action: 'click', x: p.x, y: p.y, shot: shotId });
      await t.call('browser', { in: 'agent', action: 'type', text: 'Bench' });
      for (const target of [at[1], at[2]]) {
        s = await t.call('browser', { in: 'agent', action: 'screenshot' });
        shotId = s.text.match(/^(b\d+)/m)[1];
        p = inShot(target, vw, s.text);
        await t.call('browser', { in: 'agent', action: 'click', x: p.x, y: p.y, shot: shotId });
      }
      await t.call('browser', { in: 'agent', action: 'screenshot' }); // "Thanks, …" is in the image
      return { ok: await done(), answerInText: false };
    }, { reset: reload });
  }

  if (TASKS.includes('update')) {
    // "Change later" updates the page 2.5 s after the click: learning about a change that comes later.
    const done = async () => /count: 7/.test(await page(`document.getElementById('count').textContent`));
    await measure('update', 'argus', async (t) => {
      const el = ids((await t.call('browser', { in: 'agent', action: 'elements' })).text);
      const r = await t.call('browser', { in: 'agent', action: 'click', target: el.later, expect: { text: 'count: 7', timeout_ms: 8000 } });
      return { ok: await done(), answerInText: /count: 7/.test(r.text) };
    }, { reset: reload });

    await measure('update', 'shots', async (t) => {
      const { vw, at } = await centers(['later']);
      const s = await t.call('browser', { in: 'agent', action: 'screenshot' });
      const p = inShot(at[0], vw, s.text);
      await t.call('browser', { in: 'agent', action: 'click', x: p.x, y: p.y, shot: s.text.match(/^(b\d+)/m)[1] });
      // Look again every second until the change is visible (the oracle decides what the model would see).
      for (let k = 0; k < 10; k++) {
        await t.call('browser', { in: 'agent', action: 'screenshot' });
        if (await done()) return { ok: true, answerInText: false };
        await t.sleep(1000);
      }
      return { ok: false, answerInText: false };
    }, { reset: reload });
  }
  await c.call('browser', { in: 'agent', action: 'close' });
}

await c.close();
fs.rmSync(work, { recursive: true, force: true });

// ---- summary and raw data ---------------------------------------------------------------------------------------

const summary = {};
const lines = ['| Task | Variant | Success | Calls | Tool+wait ms | Result chars | Images | Est. input tokens (high / standard tier) | Answer in text |', '|---|---|---|---|---|---|---|---|---|'];
for (const [task, variants] of Object.entries(results)) {
  for (const [variant, runs] of Object.entries(variants)) {
    const okRuns = runs.filter((r) => r.success);
    const s = {
      runs: runs.length, successes: okRuns.length,
      medianCalls: median(okRuns.map((r) => r.calls)), medianWallMs: median(okRuns.map((r) => r.wallMs)),
      medianChars: median(okRuns.map((r) => r.resultChars)), medianImages: median(okRuns.map((r) => r.images)),
      medianEstTokens: median(okRuns.map((r) => r.estTokens)), medianEstTokensStandard: median(okRuns.map((r) => r.estTokensStandard)), answerInText: okRuns.length > 0 && okRuns.every((r) => r.answerInText),
    };
    (summary[task] ??= {})[variant] = s;
    lines.push(`| ${task} | ${variant} | ${s.successes}/${s.runs} | ${s.medianCalls ?? '–'} | ${s.medianWallMs ?? '–'} | ${s.medianChars ?? '–'} | ${s.medianImages ?? '–'} | ${s.medianEstTokens ?? '–'} / ${s.medianEstTokensStandard ?? '–'} | ${s.answerInText ? 'yes' : 'no'} |`);
  }
}
console.log('\n' + lines.join('\n'));
console.log(`\ntools/list: ${toolListChars} chars (~${Math.ceil(toolListChars / 3.6)} tokens), sent once per session, the same for every variant.`);

if (WRITE) {
  fs.mkdirSync(OUT, { recursive: true });
  const stamp = new Date().toISOString().slice(0, 10);
  const base = path.join(OUT, `results-${version}-${stamp}`);
  const raw = {
    schema: 'argus-bench/1', date: new Date().toISOString(), argus: version, runsPerVariant: RUNS, machine,
    methodology: 'docs/benchmarks/METHODOLOGY.md', command: `node tests/bench.mjs ${argv.join(' ')}`.trim(),
    toolList: { chars: toolListChars, estTokens: Math.ceil(toolListChars / 3.6) }, latency, summary, results,
  };
  fs.writeFileSync(base + '.json', JSON.stringify(raw, null, 2) + '\n');
  fs.writeFileSync(base + '.md', `# Argus ${version} benchmark, ${stamp}\n\n${machine.os} (${machine.arch}), ${machine.cpu}, ${machine.cores} logical cores, ${machine.ramGB} GB RAM, Node ${machine.node}.\n` +
    `Monitors: ${machine.monitors.join('; ')}.\nRuns per variant: ${RUNS}; medians over successful runs. Method: [METHODOLOGY.md](METHODOLOGY.md). Raw data: [${path.basename(base)}.json](${path.basename(base)}.json).\n\n${lines.join('\n')}\n`);
  console.log(`wrote ${base}.json and .md`);
}
const failed = Object.values(summary).flatMap((v) => Object.values(v)).some((s) => s.successes < s.runs);
process.exitCode = failed ? 1 : 0;
