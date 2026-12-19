// Opt-in desktop acceptance gate. Runs only against disposable fixture data and profile.
// Usage: node tests/links-gate.mjs (ARGUS_EXE may select the built server).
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
const unsafe = process.argv.includes('--unsafe');
const stateless = process.argv.includes('--stateless');
const variant = unsafe ? 'Unsafe' : 'Safe';
const exe = path.join(fixture, variant, 'bin', 'Release', 'net10.0-windows', `Links${variant}Fixture.exe`);
assert.ok(fs.existsSync(exe), 'Build tests/links-fixture/Safe/Safe.csproj -c Release first');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-links-gate-'));
const store = path.join(work, 'store.json');
const config = path.join(work, 'config.json');
fs.writeFileSync(store, JSON.stringify({ instance_id: randomUUID(), records: [{ id: 'record-1', key: 'K01', revision: '1', fields: { value: '100' } }], receipts: {}, writes: 0, compare_attempts: 0 }));
fs.writeFileSync(config, JSON.stringify({ links: { write_apps: [exe] }, browser: { profile: path.join(work, 'profile'), extension: false }, audit: { enabled: false }, recording: { enabled: false }, overlay: { enabled: false } }));
const server = http.createServer((req, res) => { res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' }); res.end(fs.readFileSync(path.join(fixture, 'source.html'))); });
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const url = `http://127.0.0.1:${server.address().port}/`;
const c = new McpClient({ args: ['--config', config], env: { LOCALAPPDATA: path.join(work, 'local'), APPDATA: path.join(work, 'roaming') }, elicit: () => true, stateless });
const windows = [];
let tab;
async function call(name, args) {
  const r = await c.call(name, args);
  console.log(JSON.stringify({ name, args, ms: r.ms, text: r.text, isError: r.isError }));
  if (r.isError) throw new Error(`${name}: ${r.text}`);
  return r;
}
try {
  await c.init();
  for (let i = 0; i < 2; i++) {
    const launched = await call('app', { action: 'launch', name: exe, args: `"${store}"`, wait_ms: 10000 });
    const w = (launched.text.match(/window (w\d+)/) ?? launched.text.match(/\b(w\d+) "/))?.[1];
    assert.ok(w, `Cannot find launched window: ${launched.text}`); windows.push(w);
  }
  // Both editors load revision 1. The second is a real independent application view.
  await call('click', { target: '#load', window: windows[0] });
  await call('click', { target: '#load', window: windows[1] });
  const opened = await call('browser', { in: 'agent', action: 'open', url });
  tab = opened.text.match(/\(tab (\d+),/)?.[1]; assert.ok(tab, opened.text);
  const preview = JSON.parse((await call('window', { action: 'links_preview', source: { in: 'agent', tab, table: 'records', key: 'Key' }, target: { window: windows[0] }, fields: { Value: 'value' } })).text);
  assert.equal(preview.counts.update, 1); assert.ok(preview.plan_id);
  await call('element', { action: 'set_value', target: '#value', window: windows[1], value: '120' });
  await call('click', { target: '#save', window: windows[1] });
  const before = JSON.parse(fs.readFileSync(store, 'utf8'));
  assert.equal(before.records[0].fields.value, '120'); assert.equal(before.records[0].revision, '2');
  if (unsafe) {
    // The stale first editor overwrites the newer value, proving this app lacks CAS.
    await call('element', { action: 'set_value', target: '#value', window: windows[0], value: '130' });
    await call('click', { target: '#save', window: windows[0] });
    const overwritten = JSON.parse(fs.readFileSync(store, 'utf8'));
    assert.equal(overwritten.records[0].fields.value, '130');
    const refused = await c.call('window', { action: 'links_apply', plan_id: preview.plan_id });
    console.log(JSON.stringify({ name: 'window', action: 'links_apply', text: refused.text, isError: refused.isError }));
    assert.ok(refused.isError && /atomic unique conditional/i.test(refused.text), refused.text);
    const after = JSON.parse(fs.readFileSync(store, 'utf8'));
    assert.equal(after.records[0].fields.value, '130');
    assert.equal(after.writes, overwritten.writes); assert.equal(after.compare_attempts, overwritten.compare_attempts);
    console.log(`PASS: unsafe editor overwrote newer data; allowlisted Argus target refused before write. Evidence: ${work}`);
  } else {
  const applied = JSON.parse((await call('window', { action: 'links_apply', plan_id: preview.plan_id })).text);
  assert.equal(applied.conflict, 1, JSON.stringify(applied));
  const after = JSON.parse(fs.readFileSync(store, 'utf8'));
  assert.equal(after.records[0].fields.value, '120'); assert.equal(after.records[0].revision, '2');
  assert.equal(after.writes, before.writes); assert.equal(after.compare_attempts, before.compare_attempts + 1);
  assert.equal(after.last_expected_revision, '1');
  console.log(`PASS: stale revision reached backend; conflict preserved external edit. Evidence: ${work}`);
  }
} finally {
  if (tab) await c.call('browser', { in: 'agent', action: 'close', tab }).catch(() => {});
  for (const w of windows.reverse()) await c.call('window', { action: 'close', window: w }).catch(() => {});
  await c.close(); server.close();
  console.log(`Fixture evidence retained at ${work}`);
}
