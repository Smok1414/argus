// A scrolling list must say how much of it is in view. Opens one window of its own for a few seconds and only reads it:
// no mouse, no keyboard.   node tests/list-desktop.mjs
import { spawn } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { McpClient } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) failed++; };
const c = new McpClient({ args: process.env.ARGUS_CONFIG ? ['--config', process.env.ARGUS_CONFIG] : [] });
await c.init();
const app = spawn('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'fixtures', 'list.ps1')], { stdio: 'ignore' });
try {
  const up = await c.call('wait', { until: 'window', target: 'Argus List Fixture', timeout_ms: 15000 });
  if (up.isError) check(false, 'fixture opened');
  else {
    const r = await c.call('see', { window: 'Argus List Fixture' });
    console.log(r.text);
    const line = (name) => r.text.split('\n').find((l) => l.includes(`"${name}"`)) ?? '';
    check(/view shows \d+% of its content, scrolled \d+% down/.test(line('Long list')), 'long list says how much is in view');
    check(/view shows \d+% of its content/.test(line('Virtual list')), 'virtual list says how much is in view');
    check(/1000 rows in total/.test(line('Virtual list')), 'virtual list says how many rows it has');
    check(!/draws itself/.test(r.text), 'a normal window is not read with OCR');
    const t = await c.call('table', { window: 'Argus List Fixture', target: 'Virtual list' });
    console.log(t.text.slice(-520));
    const data = JSON.parse(t.text);
    check(data.total_rows === 1000 && data.observed_rows < 1000 && data.view_shows_percent < 10 && /scroll the control/.test(data.note), 'table reports the total and the part in view');
    check(line('Short list') !== '' && !/view shows/.test(line('Short list')), 'a list that fits says nothing');
  }
} finally { app.kill(); await c.close(); }
process.exit(failed ? 1 : 0);
