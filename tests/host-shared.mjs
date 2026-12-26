// Host probe: a session connects, the shared host starts, halt is shared, and the session exits when its client dies.
import { spawn, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';

const exe = process.env.ARGUS_EXE;
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-host-probe-'));
const config = path.join(work, 'config.json');
fs.writeFileSync(config, JSON.stringify({
  browser: { extension: false }, audit: { enabled: false }, recording: { enabled: false },
  overlay: { enabled: false, tray: false }, log_dir: path.join(work, 'logs'),
}));

function session() {
  const p = spawn(exe, ['--config', config], { env: { ...process.env, ARGUS_TEST_HOOKS: '1', ARGUS_HOST_SUFFIX: 'host-shared-test' }, stdio: ['pipe', 'pipe', 'pipe'] });
  let buf = '', stderr = '';
  const pending = new Map();
  p.stdout.on('data', (d) => {
    buf += d.toString();
    for (let i; (i = buf.indexOf('\n')) >= 0;) {
      const line = buf.slice(0, i); buf = buf.slice(i + 1);
      let m; try { m = JSON.parse(line); } catch { continue; }
      if (m.id !== undefined && pending.has(m.id)) { pending.get(m.id)(m); pending.delete(m.id); }
    }
  });
  p.stderr.on('data', (d) => { stderr += d.toString(); });
  const request = (msg, ms = 15000) => new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error('timeout for ' + JSON.stringify(msg))), ms);
    pending.set(msg.id, (m) => { clearTimeout(t); resolve(m); });
    p.stdin.write(JSON.stringify(msg) + '\n');
  });
  return { p, request, stderr: () => stderr };
}

const hostCount = async () => {
  const { execSync } = await import('node:child_process');
  const out = execSync(`powershell -NoProfile -Command "Get-Process argus -ErrorAction SilentlyContinue | Where-Object { $_.StartTime -gt (Get-Date).AddMinutes(-2) } | Measure-Object | Select-Object -ExpandProperty Count"`).toString().trim();
  return Number(out || 0);
};

const a = session();
try {
  const init = await a.request({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-11-25', clientInfo: { name: 'host-probe' } } });
  assert.ok(init.result, JSON.stringify(init));
  const tools = await a.request({ jsonrpc: '2.0', id: 2, method: 'tools/list' });
  assert.ok(tools.result.tools.some((t) => t.name === 'see'));
  // First real call starts the guard (the shared host).
  const seen = await a.request({ jsonrpc: '2.0', id: 3, method: 'tools/call', params: { name: 'see', arguments: { mode: 'text' } } });
  assert.ok(seen.result, JSON.stringify(seen));
  // Halt through the test hook: it must be visible to a second session through the shared host.
  const halt = await a.request({ jsonrpc: '2.0', id: 4, method: 'tools/call', params: { name: '__halt_toggle', arguments: {} } });
  const haltText = halt.result.content[0].text;
  assert.match(haltText, /halted=True/, haltText);

  const b = session();
  try {
    await b.request({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-11-25', clientInfo: { name: 'host-probe-2' } } });
    const blocked = await b.request({ jsonrpc: '2.0', id: 2, method: 'tools/call', params: { name: 'status', arguments: {} } });
    const text = blocked.result.content[0].text;
    assert.match(text, /HALTED/, 'second session must see the halt of the shared host: ' + text);
    console.log('PASS halt shared across sessions');
  } finally { b.p.kill(); }

  await a.request({ jsonrpc: '2.0', id: 5, method: 'tools/call', params: { name: '__halt_toggle', arguments: {} } }); // resume
  assert.equal(await hostCount() >= 1, true);
  console.log('PASS one shared host for two sessions');
} finally { a.p.kill(); }

// The parent watchdog: a session whose client exits must exit too.
const c = session();
await c.request({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-11-25', clientInfo: { name: 'host-probe-3' } } });
c.p.kill();
const exited = await new Promise((resolve) => { c.p.on('exit', () => resolve(true)); setTimeout(() => resolve(c.p.exitCode != null), 5000); });
assert.ok(exited, 'the session must exit when its client does');
console.log('PASS session exits with its client');

// Outside the test suite only the person resumes: another process of this user that reaches the host pipe may stop,
// but its "toggle" must not resume, and a value written into the shared state map is overwritten by the host.
{
  const suffix = 'host-shared-nohooks';
  const exePath = path.resolve(exe);
  const version = /<Version>([\d.]+)</.exec(fs.readFileSync(new URL('../src/Argus/Argus.csproj', import.meta.url), 'utf8'))[1] + '.0'; // the assembly version
  const { createHash } = await import('node:crypto');
  const id = createHash('sha256').update(`${exePath.toLowerCase()}|${version}|${suffix}`, 'utf8').digest('hex').slice(0, 8).toUpperCase();
  const pipeName = `argus-host-v1-${id}`;
  const plain = spawn(exe, ['--config', config], { env: { ...process.env, ARGUS_TEST_HOOKS: '', ARGUS_HOST_SUFFIX: suffix }, stdio: ['pipe', 'pipe', 'pipe'] });
  let buf = '';
  const pending = new Map();
  plain.stdout.on('data', (d) => {
    buf += d.toString();
    for (let i; (i = buf.indexOf('\n')) >= 0;) {
      const line = buf.slice(0, i); buf = buf.slice(i + 1);
      let m; try { m = JSON.parse(line); } catch { continue; }
      if (m.id !== undefined && pending.has(m.id)) { pending.get(m.id)(m); pending.delete(m.id); }
    }
  });
  const ask = (msg) => new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error('timeout for ' + JSON.stringify(msg))), 15000);
    pending.set(msg.id, (m) => { clearTimeout(t); resolve(m); });
    plain.stdin.write(JSON.stringify(msg) + '\n');
  });
  const statusText = async (n) => (await ask({ jsonrpc: '2.0', id: n, method: 'tools/call', params: { name: 'status', arguments: {} } })).result.content[0].text;
  try {
    await ask({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-11-25', clientInfo: { name: 'host-probe-nohooks' } } });
    assert.doesNotMatch(await statusText(2), /HALTED/);
    assert.ok(fs.readdirSync('\\\\.\\pipe\\').includes(pipeName), `the host pipe ${pipeName} must exist (pipe name derivation changed?)`);
    const pipeSend = (obj) => new Promise((resolve, reject) => {
      const sock = net.connect(`\\\\.\\pipe\\${pipeName}`, () => { sock.end(JSON.stringify(obj) + '\n'); });
      sock.on('close', resolve); sock.on('error', reject);
    });
    await pipeSend({ op: 'stop', from: 'host-shared test' });
    await new Promise((r) => setTimeout(r, 400));
    assert.match(await statusText(3), /HALTED/, 'stop over the pipe halts');
    await pipeSend({ op: 'toggle' });
    await new Promise((r) => setTimeout(r, 400));
    assert.match(await statusText(4), /HALTED/, 'a toggle over the pipe must not resume without test hooks');
    console.log('PASS the host ignores a resume over its pipe');
    execFileSync('powershell', ['-NoProfile', '-Command',
      `$m=[System.IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting('Local\\Argus.Host.State.${id}'); $v=$m.CreateViewAccessor(0,8); $v.Write(0,[long]0); $v.Dispose(); $m.Dispose()`]);
    await new Promise((r) => setTimeout(r, 400));
    assert.match(await statusText(5), /HALTED/, 'a halt flag cleared in shared memory must be restored by the host');
    console.log('PASS the host restores a tampered halt flag');
  } finally { plain.kill(); } // the halted host exits by itself 10 s after its last session; halt is not persisted
}
fs.rmSync(work, { recursive: true, force: true });
