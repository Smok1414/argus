// Draws a house in a fresh Paint window with two path-drags and saves a screenshot: node tests/draw-house.mjs
import fs from 'node:fs';
import { McpClient } from './client.mjs';

const c = new McpClient();
await c.init();
const launch = await c.call('app', { action: 'launch', name: 'mspaint' });
const w = launch.text.match(/window (w\d+)/)[1];
await c.call('window', { action: 'maximize', window: w });
const shot = await c.call('screenshot', { window: w });
const [iw, ih] = shot.text.match(/image (\d+)x(\d+)/).slice(1).map(Number);
// Canvas sits roughly in the middle of the window: draw relative to the image size.
const cx = iw * 0.42, cy = ih * 0.62, s = Math.min(iw, ih) * 0.18;
const body = [[cx - s, cy - s], [cx + s, cy - s], [cx + s, cy + s], [cx - s, cy + s], [cx - s, cy - s]];
const roof = [[cx - s * 1.2, cy - s], [cx, cy - s * 2], [cx + s * 1.2, cy - s]];
const t0 = performance.now();
const a = await c.call('drag', { path: body, duration_ms: 900 });
const b = await c.call('drag', { path: roof, duration_ms: 600 });
console.log(`body: ${a.text.split('\n')[0]}\nroof: ${b.text.split('\n')[0]}\n2 calls, ${Math.round(performance.now() - t0)} ms`);
const after = await c.call('screenshot', { window: w });
fs.mkdirSync('tests/out', { recursive: true });
fs.writeFileSync('tests/out/house.jpg', Buffer.from(after.images[0].data, 'base64'));
const close = await c.call('window', { action: 'close', window: w });
const dont = close.text.match(/(e\d+) button "(?:Не сохранять|Don.t save)"/i)?.[1];
if (dont) await c.call('click', { target: dont });
await c.close();
