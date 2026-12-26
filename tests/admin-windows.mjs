// window(action=allow_admin) without the UAC prompt and without touching the desktop: the suite starts the helper with
// normal rights and in dry-run mode, where it only counts the input it is told to send. The real prompt needs a person.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { EXE, McpClient } from './client.mjs';

const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-admin-'));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
let n = 0, failed = 0;
async function session(test, extra, fn) {
  const cfg = path.join(work, `${++n}.json`);
  fs.writeFileSync(cfg, JSON.stringify({ browser: { extension: false }, audit: { enabled: false }, overlay: { enabled: false, tray: false }, ...extra }));
  const c = new McpClient({ args: ['--config', cfg], env: { ARGUS_HOST_SUFFIX: 'admin-test', ARGUS_TEST_ADMIN: test } });
  try { await c.init(); await fn(c); } finally { await c.close(); }
}
async function check(label, fn) {
  try { await fn(); console.log(`PASS ${label}`); }
  catch (e) { failed++; console.log(`FAIL ${label}\n  ${e.message.split('\n').join('\n  ')}`); }
}
const allow = (c) => c.call('window', { action: 'allow_admin' });
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
async function gone(pid) { for (let i = 0; i < 50 && alive(pid); i++) await sleep(100); return !alive(pid); }

try {
  await check('input goes through the helper once allowed, and the helper ends with the session', async () => {
    let pid;
    await session('dry', {}, async (c) => {
      assert.ok((await c.call('__admin_probe')).isError, 'no helper before permission');
      assert.match((await c.call('status')).text, /administrator windows: input blocked/);
      const r = await allow(c);
      assert.ok(!r.isError && /^OK the user allowed/.test(r.text), r.text);
      assert.match((await allow(c)).text, /already allowed/);
      assert.match((await c.call('status')).text, /administrator windows: allowed/);
      const s = JSON.parse((await c.call('__admin_probe')).text);
      assert.equal(s.received, 2); assert.equal(s.held, 0);
      assert.equal(JSON.parse((await c.call('__admin_probe', { hold: true })).text).held, 1);
      pid = s.pid;
      assert.ok(alive(pid));
    });
    assert.ok(await gone(pid), 'the helper outlived its session');
  });
  await check('the helper ends when the session is killed', async () => {
    await session('dry', {}, async (c) => {
      await allow(c);
      const { pid } = JSON.parse((await c.call('__admin_probe', { hold: true })).text);
      c.proc.kill('SIGKILL');
      assert.ok(await gone(pid), 'the helper outlived its session');
    });
  });
  await check('when the helper dies, the session notices and can ask again', async () => {
    await session('dry', {}, async (c) => {
      await allow(c);
      const { pid } = JSON.parse((await c.call('__admin_probe')).text);
      process.kill(pid);
      await gone(pid); await sleep(300);
      assert.match((await c.call('status')).text, /administrator windows: input blocked/);
      assert.match((await allow(c)).text, /^OK the user allowed/);
    });
  });
  await check('a No is final for a while', async () => {
    await session('decline', {}, async (c) => {
      const first = await allow(c), second = await allow(c);
      assert.ok(first.isError && /did not allow/.test(first.text), first.text);
      assert.ok(second.isError && /not asked again/.test(second.text), second.text);
    });
  });
  await check('guard.admin_windows off and observe mode refuse', async () => {
    await session('dry', { guard: { admin_windows: 'off' } }, async (c) => { const r = await allow(c); assert.ok(r.isError && /admin_windows is off/.test(r.text), r.text); });
    await session('dry', { mode: 'observe' }, async (c) => { const r = await allow(c); assert.ok(r.isError && /observe/i.test(r.text), r.text); });
  });
  await check('the helper serves nobody but the Argus that started it', async () => {
    for (const args of [[], ['some-pipe', '1'], ['argus-admin-none', String(process.pid)]])
      assert.notEqual(spawnSync(EXE, ['--admin-input', ...args, '--dry-run'], { timeout: 15000 }).status, 0);
    // A pipe that a foreign program (this one) owns, with the right pid: the executable does not match.
    const net = await import('node:net');
    const name = 'argus-admin-foreign' + process.pid;
    let got = '';
    const server = net.createServer((s) => { s.on('data', (d) => { got += d; }); s.on('error', () => {}); }).listen('\\\\.\\pipe\\' + name);
    const { spawn } = await import('node:child_process');
    const code = await new Promise((r) => spawn(EXE, ['--admin-input', name, String(process.pid), '--dry-run']).on('exit', r));
    server.close();
    assert.equal(code, 4); assert.equal(got, '');
  });
} finally { fs.rmSync(work, { recursive: true, force: true }); }
if (failed) { console.log(`${failed} failed`); process.exit(1); }
