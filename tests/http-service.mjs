// argus install-service / uninstall-service: the logon task of the current user, read back from Task Scheduler, and the
// doctor check that reports it. Registers a task under a test name and removes it; never runs the task (that would
// start a daemon and close a console window on the person's desktop: the hands-off run covers it).
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';

const exe = path.resolve(process.env.ARGUS_EXE);
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-service-'));
const taskName = `Argus HTTP test ${process.pid}`;
const env = { ...process.env, ARGUS_SERVICE_TASK: taskName };
const tokenFile = path.join(work, 'service token');

const argus = (...args) => spawnSync(exe, args, { env, encoding: 'utf8', timeout: 60000 });
const query = () => spawnSync('schtasks.exe', ['/Query', '/TN', taskName, '/XML'], { encoding: 'utf8' });
const tag = (xml, name) => (xml.match(new RegExp(`<${name}>([^<]*)</${name}>`)) || [])[1];
const doctor = () => {
  const r = argus('doctor', '--json');
  return JSON.parse(r.stdout).checks.find((c) => c.id === 'http_service');
};

try {
  assert.notEqual(query().status, 0, 'the test task must not exist before the test');
  const none = doctor();
  assert.equal(none.status, 'info');
  assert.match(none.finding, /not installed/);
  console.log('PASS doctor: not installed');

  const installed = argus('install-service', '--port', '18399', '--token-file', tokenFile);
  assert.equal(installed.status, 0, installed.stderr);
  assert.match(installed.stdout, new RegExp(`"${taskName}" registered`));
  assert.ok(fs.existsSync(tokenFile), 'install-service creates the token so the person can read it right away');
  const token = fs.readFileSync(tokenFile, 'utf8').trim();
  assert.ok(!installed.stdout.includes(token) && !installed.stderr.includes(token), 'install-service never prints the token');

  const q = query();
  assert.equal(q.status, 0, q.stderr);
  const xml = q.stdout;
  assert.equal(tag(xml, 'LogonType'), 'InteractiveToken', 'runs only in the signed-in session, no stored password');
  assert.ok(!/<RunLevel>HighestAvailable/.test(xml), 'never elevated');
  assert.equal(tag(xml, 'ExecutionTimeLimit'), 'PT0S', 'no 72-hour limit');
  assert.equal(tag(xml, 'MultipleInstancesPolicy'), 'IgnoreNew');
  assert.equal(tag(xml, 'DisallowStartIfOnBatteries'), 'false');
  assert.match(xml, /<LogonTrigger>[\s\S]*<UserId>[^<]+<\/UserId>[\s\S]*<\/LogonTrigger>/, 'the trigger is this user\'s logon, not any user\'s');
  assert.equal(tag(xml, 'Command').toLowerCase(), exe.toLowerCase());
  const args = tag(xml, 'Arguments').replaceAll('&quot;', '"');
  assert.match(args, /^--http --port 18399 --background --token-file "/);
  assert.ok(args.includes(`"${fs.realpathSync.native(tokenFile)}"`), 'a token path with a space is quoted: ' + args);
  console.log('PASS install-service registers a per-user logon task, not elevated, no time limit');

  const seen = doctor();
  assert.match(seen.finding, /installed, not running/);
  assert.equal(seen.data.port, 18399);
  assert.equal(seen.data.token_private, true);
  assert.equal(seen.data.token_file, fs.realpathSync.native(tokenFile));
  assert.ok(!JSON.stringify(seen).includes(token), 'doctor never shows the token');
  console.log('PASS doctor reads the task back');

  const again = argus('install-service', '--port', '18400', '--token-file', tokenFile);
  assert.equal(again.status, 0, again.stderr);
  assert.match(tag(query().stdout, 'Arguments'), /--port 18400/, 'installing again updates the task in place');
  assert.equal(fs.readFileSync(tokenFile, 'utf8').trim(), token, 'installing again keeps the token');
  console.log('PASS install-service is idempotent');

  const bad = argus('install-service', '--port', 'abc');
  assert.equal(bad.status, 2);
  console.log('PASS a bad argument is refused');

  const removed = argus('uninstall-service');
  assert.equal(removed.status, 0, removed.stderr);
  assert.match(removed.stdout, /Removed/);
  assert.notEqual(query().status, 0, 'the task is gone');
  const twice = argus('uninstall-service');
  assert.equal(twice.status, 0, twice.stderr);
  assert.match(twice.stdout, /not registered/);
  assert.match(doctor().finding, /not installed/);
  console.log('PASS uninstall-service removes it and is idempotent');

  // What the task runs: --background lets go of the console (so its window closes) and still serves.
  const config = path.join(work, 'config.json');
  fs.writeFileSync(config, JSON.stringify({
    browser: { extension: false }, audit: { enabled: false }, recording: { enabled: false },
    overlay: { enabled: false, tray: false }, log_dir: path.join(work, 'logs'),
  }));
  const port = await new Promise((resolve, reject) => {
    const s = net.createServer();
    s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => resolve(p)); });
    s.on('error', reject);
  });
  const daemon = spawn(exe, ['--http', '--port', String(port), '--background', '--token-file', tokenFile, '--config', config],
    { env: { ...env, ARGUS_HOST_SUFFIX: 'service-test' }, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true });
  let out = '';
  daemon.stdout.on('data', (d) => { out += d; });
  daemon.stderr.on('data', (d) => { out += d; });
  const status = (headers) => new Promise((resolve) => {
    const req = http.request({ host: '127.0.0.1', port, path: '/mcp', method: 'POST', headers: { 'Content-Type': 'application/json', ...headers } },
      (res) => { res.resume(); resolve(res.statusCode); });
    req.on('error', () => resolve(0));
    req.end('{"jsonrpc":"2.0","id":1,"method":"ping"}');
  });
  try {
    let code = 0;
    for (let i = 0; i < 100 && code === 0; i++) { code = await status({}); if (code === 0) await new Promise((r) => setTimeout(r, 200)); }
    assert.equal(code, 401, 'the background daemon serves and still wants the token');
    const authed = await status({ Authorization: `Bearer ${token}` });
    assert.ok(authed >= 200 && authed < 500 && authed !== 401 && authed !== 403, 'with the token the request reaches MCP: ' + authed);
    assert.equal(daemon.exitCode, null, 'still running');
    assert.equal(out, '', 'nothing is written to the console it let go of');
    assert.match(fs.readFileSync(path.join(work, 'logs', 'argus.log'), 'utf8'), /Streamable HTTP/, 'it logs to the file instead');
    console.log('PASS --background serves with no console output');
  } finally {
    daemon.kill();
    await new Promise((r) => (daemon.exitCode !== null ? r() : daemon.once('exit', r)));
  }
} finally {
  spawnSync('schtasks.exe', ['/Delete', '/TN', taskName, '/F'], { encoding: 'utf8' });
  fs.rmSync(work, { recursive: true, force: true });
}
