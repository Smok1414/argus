// Captures what the overlay looks like (only possible with ARGUS_OVERLAY_CAPTURE=1; normally it is excluded from capture).
import { McpClient } from './client.mjs';
import fs from 'node:fs';
const c = new McpClient({ env: { ARGUS_OVERLAY_CAPTURE: process.env.ARGUS_OVERLAY_CAPTURE ?? '1' } });
await c.init();
await c.call('app', { action: 'launch', name: 'calc' });
const p = c.call('click', { target: '#num7Button', window: 'Калькулятор', observe: 'none' });
await new Promise((r) => setTimeout(r, 60));
const shot = await c.call('screenshot', { window: 'screen', max_dim: 1920 });
await p;
fs.mkdirSync('tests/out', { recursive: true });
fs.writeFileSync('tests/out/overlay-' + (process.env.ARGUS_OVERLAY_CAPTURE ?? '1') + '.png', Buffer.from(shot.images[0].data, 'base64'));
await c.call('window', { action: 'close', window: 'Калькулятор' });
await c.close();
