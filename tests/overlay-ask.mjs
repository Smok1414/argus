// Captures the island while it asks for approval on screen (guard.approval = "overlay"), then ends the session
// without answering: only a physical click may answer, so the shot is all this needs.
// Usage: node tests/overlay-ask.mjs [animations=auto|on|off]
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { McpClient } from './client.mjs';

const anim = process.argv[2] ?? 'on';
const out = path.join('tests', 'out', 'overlay');
fs.mkdirSync(out, { recursive: true });
const cfg = path.join(os.tmpdir(), `argus-overlay-ask-${anim}.json`);
fs.writeFileSync(cfg, JSON.stringify({ overlay: { animations: anim }, guard: { approval: 'overlay' } }));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const B = new McpClient(); // photographer
await B.init();
const A = new McpClient({ env: { ARGUS_OVERLAY_CAPTURE: '1', ARGUS_CONFIG: cfg } });
await A.init();

const victim = path.join(os.tmpdir(), 'argus-overlay-victim');
fs.mkdirSync(victim, { recursive: true });
const pending = A.call('shell', { command: `Remove-Item -Recurse -Force "${victim}"` }).catch(() => {});
await sleep(1500);
const r = await B.call('screenshot', { window: 'screen', format: 'png', max_dim: 1920 });
fs.writeFileSync(path.join(out, `${anim}-6-ask.png`), Buffer.from(r.images[0].data, 'base64'));
console.log('shot 6-ask');

// The session is blocked in the approval and would keep the island on screen: end its process outright.
A.proc.kill();
await B.close();
await Promise.race([pending, sleep(500)]);
