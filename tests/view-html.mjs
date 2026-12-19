// Opens a local HTML file in Edge, waits for some text, saves a screenshot: node tests/view-html.mjs <file> <text> <out.jpg> [scrollPages]
import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { McpClient } from './client.mjs';

const [file, text, out, scroll = '0'] = process.argv.slice(2);
const c = new McpClient();
await c.init();
const url = pathToFileURL(path.resolve(file)).href;
const l = await c.call('app', { action: 'launch', name: 'msedge', args: `--new-window --start-maximized "${url}"`, wait_ms: 15000 });
const w = l.text.match(/window (w\d+)/)[1];
await c.call('wait', { until: 'text', target: text, window: w, timeout_ms: 10000 });
for (let i = 0; i < Number(scroll); i++) await c.call('key', { keys: 'pagedown', window: w, observe: 'none' });
const s = await c.call('screenshot', { window: w, max_dim: 1600 });
fs.writeFileSync(out, Buffer.from(s.images[0].data, 'base64'));
await c.call('window', { action: 'close', window: w });
await c.close();
console.log('saved', out);
