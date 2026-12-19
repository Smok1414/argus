// Disposable desktop fixture: a committed CAS loses its response; recovery must never repeat it.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import { fileURLToPath } from 'node:url';
import { randomUUID } from 'node:crypto';
import { McpClient } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const fixture = path.join(here, 'links-fixture');
const exe = path.join(fixture, 'Safe', 'bin', 'Release', 'net10.0-windows', 'LinksSafeFixture.exe');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-links-recovery-'));
const store = path.join(work, 'store.json'), config = path.join(work, 'config.json');
fs.writeFileSync(store, JSON.stringify({ instance_id: randomUUID(), records: [{ id: 'record-1', key: 'K01', revision: '1', fields: { value: '100' } }], receipts: {}, writes: 0, compare_attempts: 0, drop_response: 1 }));
fs.writeFileSync(config, JSON.stringify({ links: { write_apps: [exe] }, browser: { profile: path.join(work, 'profile'), extension: false }, audit: { enabled: false }, recording: { enabled: false }, overlay: { enabled: false } }));
const server = http.createServer((req, res) => { res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' }); res.end(fs.readFileSync(path.join(fixture, 'source.html'))); });
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const options = { args: ['--config', config], env: { LOCALAPPDATA: path.join(work, 'local'), APPDATA: path.join(work, 'roaming') }, elicit: () => true };
let c = new McpClient(options);
let w, tab;
async function call(name, args) { const r = await c.call(name, args); if (r.isError) throw new Error(`${name}: ${r.text}`); return r; }
try {
  await c.init();
  const launched = await call('app', { action: 'launch', name: exe, args: `"${store}"`, wait_ms: 10000 });
  w = (launched.text.match(/window (w\d+)/) ?? launched.text.match(/\b(w\d+) "/))?.[1]; assert.ok(w);
  const opened = await call('browser', { in: 'agent', action: 'open', url: `http://127.0.0.1:${server.address().port}/` });
  tab = opened.text.match(/\(tab (\d+),/)?.[1]; assert.ok(tab);
  let args = { action: 'links_preview', source: { in: 'agent', tab, table: 'records', key: 'Key' }, target: { window: w }, fields: { Value: 'value' } };
  const first = JSON.parse((await call('window', args)).text);
  const lost = JSON.parse((await call('window', { action: 'links_apply', plan_id: first.plan_id })).text);
  assert.equal(lost.unknown, 1);
  let state = JSON.parse(fs.readFileSync(store, 'utf8'));
  assert.equal(state.compare_attempts, 1); assert.equal(state.writes, 1);
  // Kill the server with its unresolved marker, then reconnect to the same app and data.
  c.proc.kill(); await c.exited;
  c = new McpClient(options); await c.init();
  const listed = await call('window', { action: 'list' });
  w = listed.text.split('\n').find(line => line.includes('Links fixture editor'))?.match(/\b(w\d+)\b/)?.[1]; assert.ok(w, listed.text);
  const reopened = await call('browser', { in: 'agent', action: 'open', url: `http://127.0.0.1:${server.address().port}/` });
  tab = reopened.text.match(/\(tab (\d+),/)?.[1]; assert.ok(tab);
  args = { ...args, source: { ...args.source, tab }, target: { window: w } };
  const next = JSON.parse((await call('window', args)).text);
  assert.equal(next.counts.unchanged, 1);
  const recovered = JSON.parse((await call('window', { action: 'links_apply', plan_id: next.plan_id })).text);
  assert.equal(recovered.unknown, 0);
  state = JSON.parse(fs.readFileSync(store, 'utf8'));
  assert.equal(state.compare_attempts, 1); assert.equal(state.writes, 1);
  console.log(`PASS: lost response reconciled from durable receipt without another CAS. Evidence: ${work}`);
} finally {
  if (tab) await c.call('browser', { in: 'agent', action: 'close', tab }).catch(() => {});
  if (w) await c.call('window', { action: 'close', window: w }).catch(() => {});
  await c.close(); server.close();
}
