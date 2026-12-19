// Installer test from a release zip, entirely inside a temporary folder: node tests/install.mjs <release zip>
// LOCALAPPDATA points into the temp folder, `claude` is a shim that only records its arguments, and the browser
// bridge is not registered (-NoBrowser), so the person's real installation, Claude Code config and browser
// registration are never touched. Checks: fresh install, idempotent re-install, a broken exe changes nothing,
// a failed swap restores the previous installation, uninstall removes everything it added.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const zip = path.resolve(process.argv[2] ?? '');
if (!process.argv[2] || !fs.existsSync(zip)) { console.error('usage: node tests/install.mjs <argus-<version>-win-x64.zip>'); process.exit(2); }
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-install-'));
const release = path.join(work, 'release');
const local = path.join(work, 'local');
const shimDir = path.join(work, 'shim');
const claudeLog = path.join(work, 'claude-calls.txt');
fs.mkdirSync(local, { recursive: true });
fs.mkdirSync(shimDir);
fs.writeFileSync(path.join(shimDir, 'claude.cmd'), `@echo off\r\necho %*>>"${claudeLog}"\r\nexit /b 0\r\n`);
const ps = (args, env = {}) => spawnSync('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', ...args], {
  encoding: 'utf8', env: { ...process.env, LOCALAPPDATA: local, PATH: shimDir + path.delimiter + process.env.PATH, ...env },
});
const installDir = path.join(local, 'Programs', 'Argus');
const exe = path.join(installDir, 'argus.exe');
const calls = () => (fs.existsSync(claudeLog) ? fs.readFileSync(claudeLog, 'utf8') : '');
const leftovers = () => ['Argus.new', 'Argus.previous'].filter((d) => fs.existsSync(path.join(local, 'Programs', d)));

try {
  const x = ps(['-Command', `Expand-Archive -LiteralPath '${zip.replaceAll("'", "''")}' -DestinationPath '${release.replaceAll("'", "''")}'`]);
  assert.equal(x.status, 0, x.stderr);
  const installer = path.join(release, 'install.ps1');
  const install = (env) => ps(['-File', installer, '-NoBrowser', '-NoOpencode', '-NoPath'], env);

  let r = install();
  assert.equal(r.status, 0, r.stdout + r.stderr);
  assert.ok(fs.existsSync(exe), 'argus.exe is installed');
  const version = spawnSync(exe, ['--version'], { encoding: 'utf8' }).stdout.trim();
  assert.match(version, /^argus \d+\.\d+\.\d+/);
  assert.ok(fs.existsSync(path.join(installDir, 'extension', 'manifest.json')), 'the extension is installed');
  assert.ok(fs.existsSync(path.join(installDir, 'docs', 'site', 'index.html')), 'the product guide is installed');
  // The temp folder may be given in 8.3 form (KOLMIS~1): compare the long, real path case-insensitively.
  assert.ok(calls().toLowerCase().includes(`mcp add argus --scope user -- ${fs.realpathSync.native(exe)}`.toLowerCase()), 'Claude Code registration: ' + calls());
  assert.deepEqual(leftovers(), []);
  console.log(`PASS fresh install (${version})`);
  // The printed one-click links carry this machine's exe path, correctly encoded.
  const installedExe = fs.realpathSync.native(exe).toLowerCase();
  const vscode = r.stdout.match(/Start-Process '(vscode:mcp\/install\?[^']+)'/)?.[1];
  assert.ok(vscode, 'a VS Code install link is printed: ' + r.stdout);
  const vs = JSON.parse(decodeURIComponent(vscode.slice('vscode:mcp/install?'.length)));
  assert.equal(vs.name, 'argus'); assert.equal(vs.type, 'stdio');
  assert.equal(fs.realpathSync.native(vs.command).toLowerCase(), installedExe);
  const cursor = r.stdout.match(/Start-Process '(cursor:\/\/anysphere\.cursor-deeplink\/mcp\/install\?[^']+)'/)?.[1];
  assert.ok(cursor, 'a Cursor install link is printed');
  const q = new URL(cursor).searchParams;
  assert.equal(q.get('name'), 'argus');
  const cfg = JSON.parse(Buffer.from(q.get('config'), 'base64').toString('utf8'));
  assert.equal(fs.realpathSync.native(cfg.command).toLowerCase(), installedExe);
  console.log('PASS the VS Code and Cursor links point at the installed exe');

  r = install();
  assert.equal(r.status, 0, r.stdout + r.stderr);
  assert.ok(fs.existsSync(exe));
  assert.deepEqual(leftovers(), []);
  assert.equal(calls().split('mcp add argus').length - 1, 2, 'each run registers once (remove + add)');
  console.log('PASS re-install is idempotent');

  // A marker in the installed folder survives every failed attempt below.
  const marker = path.join(installDir, 'previous-install.marker');
  fs.writeFileSync(marker, 'previous');

  r = install({ ARGUS_INSTALL_TEST_FAIL_SWAP: '1' });
  assert.notEqual(r.status, 0, 'a failed swap fails the installer');
  assert.match(r.stdout + r.stderr, /previous installation was restored/);
  assert.ok(fs.existsSync(marker) && fs.existsSync(exe), 'the previous installation is back');
  assert.deepEqual(leftovers(), []);
  console.log('PASS a failed swap restores the previous installation');

  const broken = path.join(work, 'broken');
  fs.mkdirSync(broken);
  fs.copyFileSync(installer, path.join(broken, 'install.ps1'));
  fs.writeFileSync(path.join(broken, 'argus.exe'), 'not an executable');
  r = ps(['-File', path.join(broken, 'install.ps1'), '-NoBrowser', '-NoOpencode', '-NoPath']);
  assert.notEqual(r.status, 0, 'a broken exe fails the installer');
  assert.match(r.stdout + r.stderr, /does not start/);
  assert.ok(fs.existsSync(marker) && fs.existsSync(exe), 'a broken release changes nothing');
  assert.deepEqual(leftovers(), []);
  console.log('PASS a broken release changes nothing');

  r = ps(['-File', installer, '-Uninstall', '-NoBrowser', '-NoOpencode', '-NoPath']);
  assert.equal(r.status, 0, r.stdout + r.stderr);
  assert.ok(!fs.existsSync(installDir), 'uninstall removes the installation');
  assert.ok(calls().includes('mcp remove argus --scope user'), 'uninstall removes the Claude Code registration');
  assert.deepEqual(leftovers(), []);
  console.log('PASS uninstall');
} finally {
  fs.rmSync(work, { recursive: true, force: true });
}
