// Documents what the person at the computer sees: every overlay state, captured from the real screen.
// The overlay is normally excluded from screen capture; instance A runs with ARGUS_OVERLAY_CAPTURE=1 so that
// instance B can photograph it. Usage: node tests/overlay-shots.mjs [animations=auto|on|off]
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { McpClient } from './client.mjs';

const anim = process.argv[2] ?? 'auto';
const out = path.join('tests', 'out', 'overlay');
fs.mkdirSync(out, { recursive: true });
const cfg = path.join(os.tmpdir(), `argus-overlay-${anim}.json`);
fs.writeFileSync(cfg, JSON.stringify({ overlay: { animations: anim } }));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const B = new McpClient(); // photographer
await B.init();
async function shot(name) {
  const r = await B.call('screenshot', { window: 'screen', format: 'png', max_dim: 1920 });
  fs.writeFileSync(path.join(out, `${anim}-${name}.png`), Buffer.from(r.images[0].data, 'base64'));
  console.log('shot', name);
}
const A = new McpClient({ env: { ARGUS_OVERLAY_CAPTURE: '1', ARGUS_CONFIG: cfg }, elicit: async () => { await sleep(900); await shot('3-waiting'); return false; } });
await A.init();

const launch = await A.call('app', { action: 'launch', name: 'calc' });
const w = launch.text.match(/window (w\d+)/)[1];
await A.call('key', { keys: 'esc', window: w, observe: 'none' });
await sleep(400);

const click = A.call('click', { target: '#num7Button', window: w });
for (const ms of [160, 300, 450]) { await sleep(ms === 160 ? 160 : 90); await shot(`1-aim-${ms}`); }
await click;
await sleep(500);
await shot('2-thinking');

await A.call('key', { keys: 'ctrl+c', window: w, observe: 'none' });
await shot('4-keys');

const victim = path.join(os.tmpdir(), 'argus-overlay-victim');
fs.mkdirSync(victim, { recursive: true });
await A.call('shell', { command: `Remove-Item -Recurse -Force "${victim}"` });

await A.call('__halt_toggle');
await sleep(500);
await shot('5-halted');
await A.call('__halt_toggle');

await A.call('window', { action: 'close', window: w });
await A.close();
await B.close();
