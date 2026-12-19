// Isolated test Guard; fixture signals after its first durable CAS. Never resumes the test Guard.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { randomUUID } from 'node:crypto';
import { McpClient } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const exe = path.join(here, 'links-fixture', 'Safe', 'bin', 'Release', 'net10.0-windows', 'LinksSafeFixture.exe');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-links-halt-'));
const store = path.join(work, 'store.json'), config = path.join(work, 'config.json');
const signalId = randomUUID().replaceAll('-', '');
const signalDir = path.join(os.tmpdir(), 'ArgusLinksTestSignals');
fs.mkdirSync(signalDir, { recursive: true });
const signal = path.join(signalDir, signalId + '.signal'), release = path.join(work, 'release');
fs.writeFileSync(store, JSON.stringify({ instance_id: randomUUID(), records: [
  { id: 'one', key: 'K01', revision: '1', fields: { value: '100' } },
  { id: 'two', key: 'K02', revision: '1', fields: { value: '200' } },
], receipts: {}, writes: 0, compare_attempts: 0, signal_path: signal, release_path: release }));
fs.writeFileSync(config, JSON.stringify({ links: { write_apps: [exe] }, browser: { profile: path.join(work, 'profile'), extension: false }, audit: { enabled: false }, recording: { enabled: false }, overlay: { enabled: false, tray: false } }));
const fixture = spawn(exe, [store]);
const server = http.createServer((req, res) => { res.writeHead(200, { 'content-type': 'text/html' }); res.end('<table id="records"><thead><tr><th>Key</th><th>Value</th></tr></thead><tbody><tr><td>K01</td><td>110</td></tr><tr><td>K02</td><td>210</td></tr></tbody></table>'); });
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const c = new McpClient({ args: ['--config', config], env: { LOCALAPPDATA: path.join(work, 'local'), APPDATA: path.join(work, 'roaming') }, elicit: () => true });
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
async function call(name, args) { const r = await c.call(name, args); if (r.isError) throw new Error(`${name}: ${r.text}`); return r; }
try {
  await c.init();
  let w;
  for (let i = 0; i < 100 && !w; i++) {
    const list = await call('window', { action: 'list' });
    w = list.text.split('\n').find(line => line.includes(`Links fixture editor ${fixture.pid}`))?.match(/\b(w\d+)\b/)?.[1];
    if (!w) await wait(100);
  }
  assert.ok(w, 'fixture window missing');
  const opened = await call('browser', { in: 'agent', action: 'open', url: `http://127.0.0.1:${server.address().port}/` });
  const tab = opened.text.match(/\(tab (\d+),/)?.[1]; assert.ok(tab);
  const plan = JSON.parse((await call('window', { action: 'links_preview', source: { in: 'agent', tab, table: 'records', key: 'Key' }, target: { window: w }, fields: { Value: 'value' } })).text);
  assert.equal(plan.counts.update, 2);
  await call('__halt_on_signal', { id: signalId });
  const applying = c.call('window', { action: 'links_apply', plan_id: plan.plan_id });
  for (let i = 0; i < 100 && !fs.existsSync(signal); i++) await wait(100);
  assert.ok(fs.existsSync(signal), 'first CAS signal missing');
  await wait(500); fs.writeFileSync(release, 'release');
  const result = await applying;
  assert.ok(result.isError && /HALTED|halted/i.test(result.text), result.text);
  const data = JSON.parse(fs.readFileSync(store, 'utf8'));
  assert.equal(data.compare_attempts, 1); assert.equal(data.writes, 1);
  console.log(`PASS: STOP during first CAS prevented a second CAS. Evidence: ${work}`);
} finally {
  fs.writeFileSync(release, 'release');
  await c.close(); fixture.kill(); server.close(); fs.rmSync(signal, { force: true });
}
