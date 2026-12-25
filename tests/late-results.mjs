// The answer to a click must contain its result, not just the first thing that moved. Runs in a headless browser with a
// throwaway profile: no window, no mouse, no keyboard on the person's desktop.
//   node tests/late-results.mjs        (ARGUS_EXE=<path> to test another build)
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { McpClient } from './client.mjs';
import { findBrowser } from './extension-browser.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-late-'));
const profile = path.join(dir, 'profile');
fs.mkdirSync(profile);
const config = path.join(dir, 'config.json');
fs.writeFileSync(config, JSON.stringify({ browser: { profile, extension: false } }));
const browser = spawn(findBrowser(), ['--headless=new', '--remote-debugging-port=0', '--remote-allow-origins=*', `--user-data-dir=${profile}`, '--no-first-run', 'about:blank'], { stdio: 'ignore' });
let failed = 0;
const check = (ok, what, detail) => { console.log(`${ok ? 'PASS' : 'FAIL'}  ${what}`); if (!ok) { failed++; console.log('      ' + String(detail).split('\n').join('\n      ')); } };

const c = new McpClient({ args: ['--config', config] });
try {
  const portFile = path.join(profile, 'DevToolsActivePort');
  for (let i = 0; i < 100 && !fs.existsSync(portFile); i++) await new Promise((r) => setTimeout(r, 100));
  if (!fs.existsSync(portFile)) throw new Error('the headless browser did not start');
  await c.init();
  const url = pathToFileURL(path.join(here, 'fixtures', 'late.html')).href;
  const go = (args) => c.call('browser', { in: 'agent', ...args });
  const open = await go({ action: 'open', url });
  check(!open.isError, 'fixture opened', open.text);

  let r = await go({ action: 'click', target: 'button:Load list' });
  check(/\+ Late row 4/.test(r.text), `"Loading…" first, list after 1.2 s: the list is in the answer (${r.ms} ms)`, r.text);
  await go({ action: 'reload' });
  r = await go({ action: 'click', target: 'button:Check status' });
  check(/\+ Status row 4/.test(r.text), `a status line first, rows after 0.6 s: the rows are in the answer (${r.ms} ms)`, r.text);
  await go({ action: 'reload' });
  r = await go({ action: 'click', target: 'button:Add apple' });
  check(/\+ Apple/.test(r.text) && !/NOTHING CHANGED/.test(r.text), 'a second identical row counts as a change', r.text);
  await go({ action: 'reload' });
  r = await go({ action: 'click', target: 'button:Load now' });
  check(/\+ Fast row 4/.test(r.text) && r.ms < 900, `an immediate result is not held back (${r.ms} ms)`, r.text);
  r = await go({ action: 'type', target: 'input:Note', text: 'hello' });
  check(!r.isError && r.ms < 900, `plain typing is not held back (${r.ms} ms)`, r.text);
  r = await go({ action: 'read' });
  check((r.text.match(/^Apple$/gm) ?? []).length <= 1, 'read still lists a repeated line once', r.text);
} catch (e) { check(false, 'run', e.stack); }
finally {
  await c.close();
  const gone = new Promise((r) => browser.once('exit', r));
  browser.kill();
  await Promise.race([gone, new Promise((r) => setTimeout(r, 3000))]);
  try { fs.rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 }); } catch { /* the temp folder can wait */ }
}
process.exit(failed ? 1 : 0);
