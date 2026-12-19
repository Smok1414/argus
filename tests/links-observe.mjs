// Set up a disposable browser in a full session, then preview from an independent observe session.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import http from 'node:http';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { randomUUID } from 'node:crypto';
import { McpClient } from './client.mjs';
import { registeredBridge, launchWithExtension } from './extension-browser.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const exe = path.join(here, 'links-fixture', 'Safe', 'bin', 'Release', 'net10.0-windows', 'LinksSafeFixture.exe');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-links-observe-'));
const store = path.join(work, 'store.json'), config = path.join(work, 'config.json');
fs.writeFileSync(store, JSON.stringify({ instance_id: randomUUID(), records: [{ id: 'one', key: 'K01', revision: '1', fields: { value: '100' } }], receipts: {}, writes: 0, compare_attempts: 0 }));
fs.writeFileSync(config, JSON.stringify({ links: { write_apps: [exe] }, browser: { extension: true }, audit: { enabled: false }, recording: { enabled: false }, overlay: { enabled: false, tray: false } }));
const fixture = spawn(exe, [store]);
const server = http.createServer((req, res) => { res.writeHead(200, { 'content-type': 'text/html' }); res.end('<table id="records"><thead><tr><th>Key</th><th>Value</th></tr></thead><tbody><tr><td>K01</td><td>110</td></tr></tbody></table>'); });
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
assert.ok(registeredBridge(), 'A pre-registered Argus bridge is required; this test will not change registration.');
const browser = await launchWithExtension(`http://127.0.0.1:${server.address().port}/`);
const env = { LOCALAPPDATA: path.join(work, 'local'), APPDATA: path.join(work, 'roaming'), ARGUS_BRIDGE_ONLY: String(await browser.bridgePid()) };
const observe = new McpClient({ args: ['--config', config, '--observe'], env, elicit: () => true });
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
async function call(client, name, args) { const r = await client.call(name, args); if (r.isError) throw new Error(`${name}: ${r.text}`); return r; }
try {
  await observe.init();
  let w;
  for (let i = 0; i < 100 && !w; i++) {
    const list = await call(observe, 'window', { action: 'list' });
    w = list.text.split('\n').find(line => line.includes(`Links fixture editor ${fixture.pid}`))?.match(/\b(w\d+)\b/)?.[1];
    if (!w) await wait(100);
  }
  assert.ok(w, 'fixture window missing');
  const tabs = await call(observe, 'browser', { in: 'yours', action: 'tabs' });
  const tab = tabs.text.split('\n').find(line => line.includes(`127.0.0.1:${server.address().port}`))?.match(/\b(\d+)\b/)?.[1]; assert.ok(tab, tabs.text);
  const result = JSON.parse((await call(observe, 'window', { action: 'links_preview', source: { in: 'yours', tab, table: 'records', key: 'Key' }, target: { window: w }, fields: { Value: 'value' } })).text);
  assert.equal(result.counts.update, 1);
  const denied = await observe.call('window', { action: 'links_apply', plan_id: result.plan_id });
  assert.ok(denied.isError && /observe|read.only/i.test(denied.text), denied.text);
  assert.equal(JSON.parse(fs.readFileSync(store, 'utf8')).compare_attempts, 0);
  console.log(`PASS: observe preview succeeds and apply is denied. Evidence: ${work}`);
} finally { await observe.close(); browser.stop(); fixture.kill(); server.close(); }
