#!/usr/bin/env node
// Starts Argus, a computer-use MCP server for Windows. The server is one self-contained argus.exe from the project's
// release: it is downloaded on first use into %LOCALAPPDATA%\argus-windows-mcp\<version>\, checked against the SHA-256
// pinned in this package's package.json, and then run with this process's stdin/stdout (the MCP stdio transport).
// Nothing runs at install time. Messages go to stderr only: stdout belongs to the MCP protocol.
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const pkg = JSON.parse(fs.readFileSync(new URL('../package.json', import.meta.url), 'utf8'));
const { url, sha256 } = pkg.argus ?? {};

function fail(message) {
  process.stderr.write(`argus-windows-mcp: ${message}\n`);
  process.exit(1);
}

if (process.platform !== 'win32') fail('Argus runs on Windows only.');
if (!/^[0-9a-f]{64}$/.test(sha256 ?? '')) fail('this package has no pinned SHA-256 for argus.exe (an unstamped build); refusing to download anything.');
let source;
try { source = new URL(url); } catch { fail(`invalid download URL in package.json: ${url}`); }
const loopback = ['127.0.0.1', 'localhost', '[::1]'].includes(source.hostname);
if (source.protocol !== 'https:' && !(source.protocol === 'http:' && loopback)) fail(`refusing a non-HTTPS download URL: ${url}`);

const base = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');
const dir = path.join(base, 'argus-windows-mcp', pkg.version);
const exe = path.join(dir, 'argus.exe');

function hashOf(file) {
  return new Promise((resolve, reject) => {
    const h = createHash('sha256');
    fs.createReadStream(file).on('data', (d) => h.update(d)).on('error', reject).on('end', () => resolve(h.digest('hex')));
  });
}

async function ensureServer() {
  if (fs.existsSync(exe)) {
    if ((await hashOf(exe)) === sha256) return;
    process.stderr.write('argus-windows-mcp: the cached argus.exe does not match the pinned SHA-256; downloading it again\n');
  }
  fs.mkdirSync(dir, { recursive: true });
  const part = path.join(dir, `argus.exe.${process.pid}.part`);
  try {
    process.stderr.write(`argus-windows-mcp: downloading ${url}\n`);
    const res = await fetch(source, { redirect: 'follow' });
    if (!res.ok || !res.body) throw new Error(`HTTP ${res.status} ${res.statusText}`);
    const h = createHash('sha256');
    const out = fs.createWriteStream(part, { flags: 'wx' });
    for await (const chunk of res.body) {
      h.update(chunk);
      if (!out.write(chunk)) await new Promise((r) => out.once('drain', r));
    }
    await new Promise((resolve, reject) => out.end((e) => (e ? reject(e) : resolve())));
    const got = h.digest('hex');
    if (got !== sha256) throw new Error(`SHA-256 mismatch: expected ${sha256}, got ${got}. The file was not kept.`);
    try { fs.renameSync(part, exe); }
    catch (e) {
      // Another launcher may have put the same file there first (and may be running it).
      if (!fs.existsSync(exe) || (await hashOf(exe)) !== sha256) throw e;
      fs.rmSync(part, { force: true });
    }
  } catch (e) {
    fs.rmSync(part, { force: true });
    fail(`could not get argus.exe: ${e.message}`);
  }
}

await ensureServer();
const child = spawn(exe, process.argv.slice(2), { stdio: 'inherit', windowsHide: true });
for (const signal of ['SIGINT', 'SIGTERM', 'SIGBREAK']) process.on(signal, () => child.kill(signal));
child.on('error', (e) => fail(`could not start ${exe}: ${e.message}`));
child.on('exit', (code, signal) => process.exit(code ?? (signal ? 1 : 0)));
