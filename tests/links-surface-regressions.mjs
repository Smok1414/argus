// Opt-in interactive desktop test. Run only in a disposable, isolated Windows session.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { McpClient } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const exe = path.join(here, 'links-fixture', 'Safe', 'bin', 'Release', 'net10.0-windows', 'LinksSafeFixture.exe');
assert.ok(fs.existsSync(exe), 'Build the Safe fixture first');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-links-surface-'));
const store = path.join(work, 'store.json'), config = path.join(work, 'config.json');
fs.writeFileSync(store, JSON.stringify({ instance_id: randomUUID(), records: [{ id: 'record-1', key: 'K01', revision: '1', fields: { value: '100' } }], receipts: {}, writes: 0, compare_attempts: 0 }));
fs.writeFileSync(config, JSON.stringify({ links: { write_apps: [exe] }, browser: { profile: path.join(work, 'profile'), extension: false }, audit: { enabled: false }, recording: { enabled: false }, overlay: { enabled: false } }));
let html = '<table id="records"><tr><th>Key</th><th>Value</th></tr><tr><td>K01</td><td>110</td></tr></table>';
const server = http.createServer((req, res) => { res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' }); res.end(html); });
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const c = new McpClient({ args: ['--config', config], env: { LOCALAPPDATA: path.join(work, 'local'), APPDATA: path.join(work, 'roaming') }, elicit: () => true });
let window, tab;
async function ok(name, args) { const r = await c.call(name, args); assert.ok(!r.isError, r.text); return r; }
try {
  await c.init();
  const launched = await ok('app', { action: 'launch', name: exe, args: `"${store}"`, wait_ms: 10000 });
  window = (launched.text.match(/window (w\d+)/) ?? launched.text.match(/\b(w\d+) "/))?.[1]; assert.ok(window);
  const opened = await ok('browser', { in: 'agent', action: 'open', url: `http://127.0.0.1:${server.address().port}/` });
  tab = opened.text.match(/\(tab (\d+),/)?.[1]; assert.ok(tab);
  const args = { action: 'links_preview', source: { in: 'agent', tab, table: 'records', key: 'Key' }, target: { window }, fields: { Value: 'value' } };
  const preview = JSON.parse((await ok('window', args)).text); assert.equal(preview.counts.update, 1);
  await ok('browser', { in: 'agent', action: 'reload', tab });
  const stale = await c.call('window', { action: 'links_apply', plan_id: preview.plan_id });
  assert.ok(stale.isError && /source changed/i.test(stale.text), stale.text);
  assert.equal(JSON.parse(fs.readFileSync(store, 'utf8')).compare_attempts, 0);
  html = '<table id="records"><tr><th>Key</th><th>Value</th></tr><tr><td>K01</td><td>110</td></tr><tr><td>K01</td><td>120</td></tr></table>';
  await ok('browser', { in: 'agent', action: 'reload', tab });
  const duplicate = JSON.parse((await ok('window', args)).text); assert.equal(duplicate.counts.conflict, 2);
  html = '<table id="records"><tr><th>Key</th><th>Value</th></tr><tr><td>K01</td><td><span hidden>secret</span>110</td></tr></table>';
  await ok('browser', { in: 'agent', action: 'reload', tab });
  const hidden = await c.call('window', args); assert.ok(hidden.isError && !hidden.text.includes('secret'), hidden.text);
  assert.equal(JSON.parse(fs.readFileSync(store, 'utf8')).compare_attempts, 0);
  console.log('PASS: document replacement, duplicate keys, and hidden source content');
} finally {
  if (tab) await c.call('browser', { in: 'agent', action: 'close', tab }).catch(() => {});
  if (window) await c.call('window', { action: 'close', window }).catch(() => {});
  await c.close(); server.close();
  console.log(`Fixture evidence retained at ${work}`);
}
