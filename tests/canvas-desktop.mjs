// A window that draws itself must be read from its pixels in the same see. Opens one window of its own for a few
// seconds and only reads it: no mouse, no keyboard.   node tests/canvas-desktop.mjs [--cover]
import { spawn } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { McpClient } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) failed++; };
const c = new McpClient({ args: process.env.ARGUS_CONFIG ? ['--config', process.env.ARGUS_CONFIG] : [] });
await c.init();
async function look(...flags) {
  if (process.argv.includes('--cover')) flags.push('-Cover');
  const app = spawn('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'fixtures', 'canvas.ps1'), ...flags], { stdio: 'ignore' });
  try {
    await c.call('wait', { until: 'window', target: 'Argus Canvas Fixture', timeout_ms: 15000 });
    await new Promise((r) => setTimeout(r, 700));
    const r = await c.call('see', { window: 'Argus Canvas Fixture' });
    console.log(r.text);
    return r.text;
  } finally { app.kill(); await c.call('wait', { until: 'window_gone', target: 'Argus Canvas Fixture', timeout_ms: 5000 }); }
}
try {
  const drawn = await look();
  check(/it draws itself/.test(drawn), 'says that nothing in the window is accessible');
  check(/^t\d+ .*Start new game/m.test(drawn) && /^t\d+ .*Leave the table/m.test(drawn), 'reads the painted text into t-refs');
  check(/OCR found no text/.test(await look('-Empty')), 'says so when the pixels hold no text either');
} finally { await c.close(); }
process.exit(failed ? 1 : 0);
