// Workflow acceptance on the REAL desktop. Three scenarios are recorded once through an MCP session started with
// --record-workflow (Notepad save-as, a browser form, a table cell), then each is replayed five times with
// `argus run` and fresh params, and the result is checked outside Argus: the file on disk, the page answer the
// workflow's own expectation waits for, the CSV the grid writes. Hands off the keyboard and mouse while it runs.
// Notepad must be closed before the start: a running Notepad makes "the Notepad window" ambiguous.
// Usage: node tests/workflow-replay.mjs [filter]      ARGUS_EXE selects the build under test.
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { McpClient, EXE } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const filter = (process.argv[2] ?? '').toLowerCase();
const exe = path.resolve(EXE);
const REPLAYS = 5;
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-wf-'));
const config = path.join(work, 'config.json');
// The overlay is off, so nothing can be approved: a step that needs approval is refused (exit 3) and fails the test.
fs.writeFileSync(config, JSON.stringify({
  browser: { extension: false }, audit: { enabled: false }, recording: { enabled: false },
  overlay: { enabled: false, tray: false }, log_dir: path.join(work, 'logs'),
}));
const hostEnv = { ARGUS_HOST_SUFFIX: 'wf-replay' };
const env = { ...process.env, ...hostEnv };
const argus = (...args) => spawnSync(exe, ['--config', config, ...args], { env, encoding: 'utf8', timeout: 180000 });
const file = (name) => path.join(work, name);
const winRef = (r) => (r.text.match(/window (w\d+)/) ?? r.text.match(/\b(w\d+) "/))?.[1];
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const show = (r) => `exit ${r.status}\n${r.stdout}${r.stderr}`;

let failed = 0;
let skipped = 0;
async function scenario(name, fn) {
  if (filter && !name.toLowerCase().includes(filter)) return;
  try { await fn(); console.log(`PASS ${name}`); }
  catch (e) {
    if (e.skip) { skipped++; console.log(`SKIP ${name}: ${e.message}`); return; }
    failed++;
    console.log(`FAIL ${name}\n  ${String(e.stack ?? e.message).split('\n').join('\n  ')}`);
  }
}
const skip = (message) => Object.assign(new Error(message), { skip: true });

async function record(wf, fn) {
  const c = new McpClient({ args: ['--config', config, '--record-workflow', wf], env: hostEnv });
  try { await c.init(); await fn(c); } finally { await c.close(); }
  return { text: fs.readFileSync(wf, 'utf8'), wf: JSON.parse(fs.readFileSync(wf, 'utf8')) };
}
const ok = (r) => { assert.ok(!r.isError, r.text); return r; };
const notepadWindows = () => {
  const r = argus('call', 'window', JSON.stringify({ action: 'list' }));
  assert.equal(r.status, 0, show(r));
  return r.stdout.split('\n').filter((l) => /^w\d+ /.test(l) && /notepad\.exe/i.test(l));
};

try {
  await scenario('notepad: type, save as, close — replayed with new text and path', async () => {
    if (notepadWindows().length) throw skip('Notepad is open; close it and run again');
    const wfPath = file('notepad.json');
    const typed = 'recorded words, not stored';
    const target = file('recorded.txt');
    const { text, wf } = await record(wfPath, async (c) => {
      const launch = ok(await c.call('app', { action: 'launch', name: 'notepad' }));
      const w = winRef(launch);
      assert.ok(w, launch.text);
      ok(await c.call('key', { keys: 'ctrl+n', window: w }));
      ok(await c.call('type', { text: typed, window: w }));
      const save = ok(await c.call('key', { keys: 'ctrl+s', window: w }));
      const field = save.text.match(/Δ focus → (e\d+) edit/)?.[1];
      assert.ok(field, `ctrl+s moved the focus into the file-name field\n${save.text}`);
      ok(await c.call('type', { text: target, target: field, clear: true, submit: true }));
      ok(await c.call('wait', { until: 'gone', target: field, timeout_ms: 5000 }));
      ok(await c.call('window', { action: 'close', window: w }));
    });
    assert.equal(fs.readFileSync(target, 'utf8'), typed, 'the recording session itself saved the file');
    assert.ok(!text.includes(typed) && !text.includes(target), 'neither the text nor the path is stored');
    assert.deepEqual(wf.steps.map((s) => s.tool), ['app', 'key', 'type', 'key', 'type', 'wait', 'window']);
    assert.ok(wf.params.text_1 && wf.params.text_2, JSON.stringify(wf.params));
    assert.match(wf.steps[0].args.expect?.window ?? '', /notepad/i, 'a launch is checked by its process');
    assert.ok(wf.steps[3].args.expect?.window, 'ctrl+s is checked by the dialog it opened');
    for (const s of wf.steps) {
      assert.equal(s.warning, undefined, `${s.tool}: ${s.warning}`);
      for (const v of [s.args.target, s.args.window]) assert.doesNotMatch(String(v ?? ''), /^[ewt]\d+$/, 'no session ref is left');
    }
    for (let i = 1; i <= REPLAYS; i++) {
      const words = `replay ${i}: «тест» ✓ ${Date.now()}`;
      const out = file(`replay-${i}.txt`);
      const r = argus('run', wfPath, '--param', `text_1=${words}`, '--param', `text_2=${out}`);
      assert.equal(r.status, 0, `replay ${i}: ${show(r)}`);
      assert.equal(fs.existsSync(out) ? fs.readFileSync(out, 'utf8') : null, words, `replay ${i}: file content`);
      assert.deepEqual(notepadWindows(), [], `replay ${i}: the workflow closed its window`);
    }
  });

  await scenario('browser form: type a name, submit, expect the answer — replayed with new names', async () => {
    const wfPath = file('form.json');
    const url = pathToFileURL(path.join(here, 'fixtures', 'form.html')).href;
    const { text, wf } = await record(wfPath, async (c) => {
      ok(await c.call('browser', { in: 'agent', action: 'open', url }));
      ok(await c.call('browser', { in: 'agent', action: 'type', target: 'input:Your name', text: 'Ada Recorded' }));
      ok(await c.call('browser', { in: 'agent', action: 'click', target: 'button:Send form', expect: { text: 'Thanks, Ada Recorded' } }));
      ok(await c.call('browser', { in: 'agent', action: 'close' }));
    });
    assert.ok(!text.includes('Ada Recorded'), 'the typed name is not stored');
    assert.deepEqual(wf.steps.map((s) => s.args.action), ['open', 'type', 'click', 'close']);
    assert.equal(wf.steps[2].args.expect.text, 'Thanks, {{text_1}}', 'the expectation follows the param');
    for (let i = 1; i <= REPLAYS; i++) {
      const name = `Тестер ${i} ✓`;
      // Exit 0 means the click's expectation held: an unmet one stops the run with exit 1 (tests/cli-workflow.mjs).
      const r = argus('run', wfPath, '--param', `text_1=${name}`);
      assert.equal(r.status, 0, `replay ${i}: ${show(r)}`);
    }
  });

  await scenario('table: set a cell, expect its value — replayed into a fresh grid each time', async () => {
    const wfPath = file('grid.json');
    const startGrid = async (csv) => {
      const p = spawn('powershell.exe', ['-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'fixtures', 'grid.ps1'), '-Out', csv], { stdio: 'ignore' });
      for (let t = 0; t < 100 && !fs.existsSync(csv); t++) await sleep(100);
      assert.ok(fs.existsSync(csv), 'the grid fixture started');
      return p;
    };
    const stopGrid = async (p) => {
      if (p.exitCode === null) { p.kill(); await new Promise((r) => p.once('exit', r)); }
    };
    const csv0 = file('grid-recorded.csv');
    let grid = await startGrid(csv0);
    let recorded;
    try {
      recorded = await record(wfPath, async (c) => {
        ok(await c.call('wait', { until: 'window', target: 'Argus Grid Fixture', timeout_ms: 10000 }));
        const found = ok(await c.call('find', { query: 'Qty', window: 'Argus Grid Fixture' }));
        const cell = found.text.match(/(e\d+) \S+ "[^"]*Qty[^"]*" ="1"/)?.[1];
        assert.ok(cell, `the Qty cell of the first row\n${found.text}`);
        ok(await c.call('element', { action: 'set_value', target: cell, value: '4242', window: 'Argus Grid Fixture', expect: { text: '4242' } }));
      });
    } finally { await stopGrid(grid); }
    assert.match(fs.readFileSync(csv0, 'utf8'), /^Apples,4242$/m, 'the recording session set the cell');
    const { text, wf } = recorded;
    assert.ok(!text.includes('4242'), 'the value is not stored');
    assert.deepEqual(wf.steps.map((s) => s.tool), ['wait', 'element']);
    assert.doesNotMatch(wf.steps[1].args.target, /^e\d+$/, 'the cell is stored by name, not by session ref');
    assert.equal(wf.steps[1].args.expect.text, '{{value_1}}');
    for (let i = 1; i <= REPLAYS; i++) {
      const value = String(31000 + i);
      const csv = file(`grid-${i}.csv`);
      grid = await startGrid(csv);
      try {
        const r = argus('run', wfPath, '--param', `value_1=${value}`);
        assert.equal(r.status, 0, `replay ${i}: ${show(r)}`);
        assert.match(fs.readFileSync(csv, 'utf8'), new RegExp(`^Apples,${value}$`, 'm'), `replay ${i}: the grid has the value`);
      } finally { await stopGrid(grid); }
    }
  });
} finally {
  fs.rmSync(work, { recursive: true, force: true });
}
console.log(`${failed} failed, ${skipped} skipped`);
if (failed || skipped) process.exit(1);
