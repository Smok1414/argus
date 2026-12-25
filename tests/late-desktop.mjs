// The answer to a click must contain a list that fills in half a second later. Opens two small windows of its own and
// clicks in them with the REAL mouse for about 20 seconds: keep your hands off meanwhile.
//   node tests/late-desktop.mjs
import { spawn } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { McpClient } from './client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
let failed = 0;
const check = (ok, what, detail) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) { failed++; console.log('      ' + String(detail).split('\n').join('\n      ')); } };
const c = new McpClient();
await c.init();
for (const busy of [false, true]) {
  const label = busy ? 'window with a moving bar' : 'still window';
  const app = spawn('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(here, 'fixtures', 'late.ps1'), ...(busy ? ['-Busy'] : [])], { stdio: 'ignore' });
  try {
    const up = await c.call('wait', { until: 'window', target: 'Argus Late Fixture', timeout_ms: 15000 });
    if (up.isError) { check(false, `${label}: fixture opened`, up.text); continue; }
    await c.call('window', { action: 'focus', window: 'Argus Late Fixture' });
    let r = await c.call('click', { target: 'button:Load list' });
    check(/Late row 4/.test(r.text), `${label}: the button answers first, the list 0.5 s later (${r.ms} ms)`, r.text);
    r = await c.call('click', { target: 'button:Check' });
    check(/Checked row 4/.test(r.text), `${label}: the button only turns grey first (${r.ms} ms)`, r.text);
    if (busy) continue;
    r = await c.call('click', { target: 'checkbox:Subscribe' });
    check(/now checked/.test(r.text) && r.ms < 900, `a checkbox is not held back (${r.ms} ms)`, r.text);
    r = await c.call('batch', { steps: [{ tool: 'click', args: { target: 'checkbox:Subscribe' } }, { tool: 'click', args: { target: 'button:Load list' } }] });
    check(/Late row 4/.test(r.text), `the last click of a batch gets the same wait (${r.ms} ms)`, r.text);
    r = await c.call('click', { target: 'checkbox:Subscribe', expect: { text: 'Late row 1' } });
    check(/already true before the action/.test(r.text), 'expect says when its condition already held', r.text);
  } finally { app.kill(); await new Promise((d) => setTimeout(d, 500)); }
}
await c.close();
process.exit(failed ? 1 : 0);
