// A scrolling list must say how much of it is in view. Opens one window of its own for a few seconds and only reads it:
// no mouse, no keyboard.   node tests/list-desktop.mjs
import { spawn } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { McpClient } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
let failed = 0;
const check = (ok, what) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) failed++; };
const c = new McpClient();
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
    check(line('Short list') !== '' && !/view shows/.test(line('Short list')), 'a list that fits says nothing');
  }
} finally { app.kill(); await c.close(); }
process.exit(failed ? 1 : 0);
