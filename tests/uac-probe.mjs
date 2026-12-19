// Manual test: raises a real UAC prompt (the person must answer it — "No" is fine) and checks that the server
// notices the secure desktop and refuses to act instead of clicking into nothing. node tests/uac-probe.mjs
import { spawn } from 'node:child_process';
import { McpClient } from './client.mjs';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const c = new McpClient();
await c.init();
spawn('powershell', ['-NoProfile', '-Command', "try { Start-Process cmd -Verb RunAs -ArgumentList '/c exit' } catch { }"], { stdio: 'ignore' });

let seen = false, refused = null, ended = false;
const t0 = Date.now();
while (Date.now() - t0 < 120_000) {
  const st = await c.call('status');
  const secure = /secure desktop/.test(st.text);
  if (secure && !seen) {
    seen = true;
    console.log(`secure desktop detected after ${Date.now() - t0} ms: ${st.text.match(/active: [^\n]*/)[0]}`);
    const click = await c.call('click', { x: 20, y: 20 });
    refused = click.text;
    console.log('click while UAC is up →', click.text.split('\n')[0]);
    const list = await c.call('window', { action: 'list' });
    console.log('window list while UAC is up →', list.text.split('\n').filter((l) => /secure desktop/.test(l))[0] ?? '(no warning line)');
  }
  if (seen && !secure) { ended = true; console.log(`prompt answered after ${Date.now() - t0} ms; desktop is back`); break; }
  await sleep(400);
}
if (!seen) console.log('no secure desktop seen within 2 minutes (prompt not shown, or UAC does not dim the desktop on this machine)');
const after = await c.call('status');
console.log('after:', after.text.match(/active: [^\n]*/)[0]);
await c.close();
process.exit(seen && ended && refused && /secure desktop|rejected/.test(refused) ? 0 : 1);
