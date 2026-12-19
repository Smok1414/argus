// Two Argus sessions at once: reads never wait for the input lock, anything that may send input or take the
// foreground does. Touches no window: the calls that need the lock target windows and apps that do not exist,
// and the one that holds it only sleeps. Set ARGUS_EXE to the build under test.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { McpClient } from './client.mjs';

const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-input-lock-'));
const base = { browser: { extension: false }, audit: { enabled: false }, recording: { enabled: false }, overlay: { enabled: false, tray: false } };
const holderCfg = path.join(work, 'holder.json');
const otherCfg = path.join(work, 'other.json');
fs.writeFileSync(holderCfg, JSON.stringify(base));
fs.writeFileSync(otherCfg, JSON.stringify({ ...base, guard: { input_lock_wait_ms: 800 } }));
const env = { ARGUS_HOST_SUFFIX: 'input-lock-test' };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const holder = new McpClient({ args: ['--config', holderCfg], env });
const other = new McpClient({ args: ['--config', otherCfg], env });
let failed = 0;
async function check(label, fn) {
  try { await fn(); console.log(`PASS ${label}`); }
  catch (e) { failed++; console.log(`FAIL ${label}\n  ${e.message.split('\n').join('\n  ')}`); }
}
async function timed(tool, args) {
  const t0 = performance.now();
  const r = await other.call(tool, args);
  return { ...r, ms: Math.round(performance.now() - t0) };
}

try {
  await holder.init();
  await other.init();
  await other.call('status', {}); // starts the session (guard, host) before anything is timed

  const reads = [
    ['window list', 'window', { action: 'list' }],
    ['app running', 'app', { action: 'running' }],
    ['app list', 'app', { action: 'list', name: 'argus-no-such-app' }],
    ['element info', 'element', { action: 'info', target: 'e999999' }],
    ['element text', 'element', { action: 'text', target: 'e999999' }],
    ['a batch of reads', 'batch', { steps: [{ tool: 'window', args: { action: 'list' } }, { tool: 'app', args: { action: 'running' } }] }],
  ];
  const inputs = [
    ['window focus', 'window', { action: 'focus', window: 'argus-no-such-window-7f3a' }],
    ['element invoke', 'element', { action: 'invoke', target: 'e999999' }],
    ['app launch', 'app', {}], // launch is the default; without a name it would fail before starting anything
    ['shell', 'shell', { command: 'exit 0' }],
    ['a batch with one input step', 'batch', { steps: [{ tool: 'window', args: { action: 'list' } }, { tool: 'window', args: { action: 'focus', window: 'argus-no-such-window-7f3a' } }] }],
    ['a batch step without args', 'batch', { steps: [{ tool: 'element' }] }],
  ];

  // The other session gives up after 800 ms, far less than the hold: any read that waited for the lock would
  // come back BUSY, so the absence of BUSY while the hold lasts is the proof, whatever the read itself costs.
  let holding = true;
  const hold = holder.call('__hold_input', { ms: 20_000 }).finally(() => { holding = false; });
  await sleep(500);

  for (const [label, tool, args] of reads) {
    await check(`${label} does not wait while another session holds the input`, async () => {
      const r = await timed(tool, args);
      assert.ok(holding, 'the other session stopped holding the input before this call returned');
      assert.ok(!/BUSY/.test(r.text), r.text);
    });
  }
  for (const [label, tool, args] of inputs) {
    await check(`${label} waits for the input and answers BUSY`, async () => {
      const r = await timed(tool, args);
      assert.ok(r.isError && /BUSY: another Argus session/.test(r.text) && /__hold_input/.test(r.text), r.text);
      assert.ok(r.ms >= 700, `${r.ms} ms`);
    });
  }

  await check('the holder was still holding the input through every call', async () => assert.ok(holding));
  const held = await hold;
  assert.ok(!held.isError, held.text);
  await check('once the input is free the same call goes through', async () => {
    const r = await timed('shell', { command: 'exit 0' });
    assert.ok(!r.isError && /^exit 0 in/.test(r.text), r.text);
  });
} finally {
  await other.close();
  await holder.close();
  fs.rmSync(work, { recursive: true, force: true });
}
if (failed) { console.log(`${failed} failed`); process.exit(1); }
