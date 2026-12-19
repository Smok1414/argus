// Photographs the overlay for the README: the island working, with keycaps, halted and asking, and the reticle.
// The photographer runs on its own host (ARGUS_HOST_SUFFIX) with its overlay off, so its own screenshot calls do not
// show up on the island being photographed. Usage: node tests/overlay-docs.mjs → tests/out/overlay/docs-*.png
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { McpClient } from './client.mjs';

const out = path.join('tests', 'out', 'overlay');
fs.mkdirSync(out, { recursive: true });
const cfgA = path.join(os.tmpdir(), 'argus-overlay-docs-a.json');
const cfgB = path.join(os.tmpdir(), 'argus-overlay-docs-b.json');
fs.writeFileSync(cfgA, JSON.stringify({ overlay: { animations: 'on' }, guard: { approval: 'overlay' } }));
fs.writeFileSync(cfgB, JSON.stringify({ overlay: { enabled: false } }));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const B = new McpClient({ env: { ARGUS_HOST_SUFFIX: '-photographer', ARGUS_CONFIG: cfgB } });
await B.init();
async function shot(name) {
  const r = await B.call('screenshot', { window: 'screen', format: 'png', max_dim: 1920 });
  fs.writeFileSync(path.join(out, `docs-${name}.png`), Buffer.from(r.images[0].data, 'base64'));
  console.log('shot', name);
}
const A = new McpClient({ env: { ARGUS_OVERLAY_CAPTURE: '1', ARGUS_CONFIG: cfgA, ARGUS_LANG: process.env.ARGUS_LANG ?? 'en' } });
await A.init();

const launch = await A.call('app', { action: 'launch', name: 'calc' });
const w = launch.text.match(/window (w\d+)/)[1];
await A.call('key', { keys: 'esc', window: w, observe: 'none' });
await sleep(600);

const click = A.call('click', { target: '#num7Button', window: w });
for (const [i, ms] of [[1, 60], [2, 110], [3, 110]]) { await sleep(ms); await shot(`aim-${i}`); }
await click;
await sleep(250);
await shot('aim-4');

// A long step: the island shows it with the time it has taken so far.
const waiting = A.call('wait', { until: 'appears', target: 'button:No such button', window: w, timeout_ms: 4000 }).catch(() => {});
await sleep(2700);
await shot('working');
await waiting;

await A.call('key', { keys: 'ctrl+c', window: w, observe: 'none' });
await sleep(250);
await shot('keys');

await A.call('__halt_toggle');
await sleep(700);
await shot('halted');
await A.call('__halt_toggle');

await A.call('window', { action: 'close', window: w });
await sleep(300);

const victim = path.join(os.tmpdir(), 'argus-overlay-victim');
fs.mkdirSync(victim, { recursive: true });
const pending = A.call('shell', { command: `Remove-Item -Recurse -Force "${victim}"` }).catch(() => {});
await sleep(1500);
await shot('ask');

// Only a physical click may answer the approval: end the asking session outright.
A.proc.kill();
await B.close();
await Promise.race([pending, sleep(500)]);
