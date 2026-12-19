// The shared overlay shows the identity of the session that acts: two sessions never act under one name.
// Talks to a real host over its pipe; the capsule, pointer and reticle are switched off, so nothing is drawn.
// Set ARGUS_EXE to the build under test.
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { McpClient, EXE } from './client.mjs';

const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-host-identity-'));
const config = path.join(work, 'config.json');
fs.writeFileSync(config, JSON.stringify({
  browser: { extension: false }, audit: { enabled: false }, recording: { enabled: false }, log_dir: path.join(work, 'logs'),
  overlay: { enabled: true, tray: false, badge: false, halo: false, agent_pointer: false },
}));
const suffix = 'host-identity-test';
const version = '1.0.0.0'; // the assembly version of Argus.csproj <Version>1.0.0</Version>
const hostId = createHash('sha256').update(`${path.resolve(EXE).toLowerCase()}|${version}|${suffix}`, 'utf8').digest('hex').slice(0, 8).toUpperCase();
const pipePath = `\\\\.\\pipe\\argus-host-v1-${hostId}`;

/** One pipe connection = one host session, like a real Argus session. */
function connect() {
  return new Promise((resolve, reject) => {
    const sock = net.connect(pipePath);
    let buf = '', next = 100;
    const pending = new Map();
    sock.setEncoding('utf8');
    sock.on('data', (d) => {
      buf += d;
      for (let i; (i = buf.indexOf('\n')) >= 0;) {
        const m = JSON.parse(buf.slice(0, i)); buf = buf.slice(i + 1);
        if (pending.has(m.id)) { pending.get(m.id)(m); pending.delete(m.id); }
      }
    });
    const send = (o) => sock.write(JSON.stringify(o) + '\n');
    const request = (o) => new Promise((res, rej) => {
      const id = next++;
      const t = setTimeout(() => rej(new Error('no answer to ' + JSON.stringify(o))), 5000);
      pending.set(id, (m) => { clearTimeout(t); res(m); });
      send({ ...o, id });
    });
    sock.on('connect', () => resolve({ send, request, close: () => sock.end() }));
    sock.on('error', reject);
  });
}

const starter = new McpClient({ args: ['--config', config], env: { ARGUS_HOST_SUFFIX: suffix } });
const conns = [];
let failed = 0;
const pause = () => new Promise((r) => setTimeout(r, 150));
try {
  await starter.init();
  await starter.call('status', {}); // the first call starts (or joins) the host
  assert.ok(fs.readdirSync('\\\\.\\pipe\\').includes(`argus-host-v1-${hostId}`), 'the host pipe must exist (pipe name derivation changed?)');

  const a = await connect(); conns.push(a);
  const b = await connect(); conns.push(b);
  await a.request({ op: 'register', session: 'idtest-a', client: '', agent: 'Alpha', color: '#cc3333' });
  await b.request({ op: 'register', session: 'idtest-b', client: '', agent: 'Beta', color: '#3366cc' });
  const worn = async () => (await a.request({ op: 'test_worn' })).agent;
  const overlay = (c, session, call, extra = {}) => c.send({ op: 'overlay', session, call, ...extra });
  const check = async (label, expected) => {
    await pause();
    const got = await worn();
    if (got === expected) console.log(`PASS ${label}`);
    else { failed++; console.log(`FAIL ${label}: the overlay shows "${got}", expected "${expected}"`); }
  };

  overlay(a, 'idtest-a', 'aim', { x: 5, y: 5, label: 'one' });
  await check('a session that aims is shown under its own name', 'Alpha');
  overlay(b, 'idtest-b', 'aim', { x: 6, y: 6, label: 'two' });
  await check('the next session that aims takes the pointer', 'Beta');
  overlay(b, 'idtest-b', 'begin', { tool: 'click' });
  await pause(); // two pipes are two connections: keep their order
  overlay(a, 'idtest-a', 'begin', { tool: 'see' });
  await check('a read that starts while another session acts does not take the capsule', 'Beta');
  overlay(a, 'idtest-a', 'keys', { keys: 'ctrl+s' });
  await check('keys are shown under the name of the session that sends them', 'Alpha');
  overlay(a, 'idtest-a', 'end'); overlay(b, 'idtest-b', 'end');
  await pause();
  overlay(b, 'idtest-b', 'identity', { name: 'Beta Two', color: '#22aa66' });
  await check('renaming a session that is not shown does not take the overlay', 'Alpha');
  overlay(b, 'idtest-b', 'aim', { x: 7, y: 7, label: 'three' });
  await check('its next step shows the new name', 'Beta Two');
  b.close();
  await pause();
  overlay(a, 'idtest-a', 'aim', { x: 8, y: 8, label: 'four' });
  await check('after a session leaves, the other one is shown again', 'Alpha');
} finally {
  for (const c of conns) c.close();
  await starter.close();
  fs.rmSync(work, { recursive: true, force: true });
}
if (failed) { console.log(`${failed} failed`); process.exit(1); }
