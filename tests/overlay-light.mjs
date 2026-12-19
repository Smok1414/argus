// The capsule over a white page, in English: contrast and text width check.
// Usage: node tests/overlay-light.mjs [lang=en|ru|uk]
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { McpClient } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const lang = process.argv[2] ?? 'en';
const out = path.join(here, 'out', 'overlay');
fs.mkdirSync(out, { recursive: true });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const B = new McpClient();
await B.init();
const shot = async (name) => {
  const r = await B.call('screenshot', { window: 'screen', format: 'png', max_dim: 1920 });
  fs.writeFileSync(path.join(out, `light-${lang}-${name}.png`), Buffer.from(r.images[0].data, 'base64'));
};
const A = new McpClient({ env: { ARGUS_OVERLAY_CAPTURE: '1', ARGUS_LANG: lang } });
await A.init();

const url = pathToFileURL(path.join(here, 'fixtures', 'form.html')).href;
const launch = await A.call('app', { action: 'launch', name: 'msedge', args: `--new-window --start-maximized "${url}"`, wait_ms: 15000 });
const w = launch.text.match(/window (w\d+)/)[1];
await A.call('wait', { until: 'appears', target: 'button:Send form', window: w, timeout_ms: 15000 });
await sleep(600);
await shot('thinking');
await A.call('key', { keys: 'ctrl+c', window: w, observe: 'none' });
await shot('keys');
await A.call('__halt_toggle');
await sleep(400);
await shot('halted');
await A.call('__halt_toggle');
await A.call('window', { action: 'close', window: w });
await A.close(); await B.close();
console.log('done');
