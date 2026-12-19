// Distribution checks without publishing anything: the MCP Bundle manifest and archive, the npm launcher (against a
// local HTTP server), `npm pack --dry-run`, and the stamped winget / MCP Registry drafts (`winget validate` when winget
// is installed). Needs a release built by release.ps1. Set ARGUS_EXE to the build under test.
import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { McpClient } from './client.mjs';

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), '..');
const version = fs.readFileSync(path.join(root, 'src', 'Argus', 'Argus.csproj'), 'utf8').match(/<Version>([^<]+)<\/Version>/)[1];
const base = `argus-${version}-win-x64`;
const release = path.join(root, 'release');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-packaging-'));
const sha = (file) => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
let failed = 0;
async function check(label, fn) {
  try { await fn(); console.log(`PASS ${label}`); }
  catch (e) { failed++; console.log(`FAIL ${label}\n  ${String(e.message).split('\n').join('\n  ')}`); }
}

try {
  const manifest = JSON.parse(fs.readFileSync(path.join(root, 'packaging', 'mcpb', 'manifest.json'), 'utf8'));
  await check('the MCP Bundle manifest has the fields MCPB 0.3 requires and no others', () => {
    // https://github.com/modelcontextprotocol/mcpb/blob/main/schemas/mcpb-manifest-v0.3.schema.json
    const allowed = ['$schema', 'dxt_version', 'manifest_version', 'name', 'display_name', 'version', 'description', 'long_description',
      'author', 'repository', 'homepage', 'documentation', 'support', 'icon', 'icons', 'screenshots', 'localization', 'server', 'tools',
      'tools_generated', 'prompts', 'prompts_generated', 'keywords', 'license', 'privacy_policies', 'compatibility', 'user_config', '_meta'];
    for (const k of Object.keys(manifest)) assert.ok(allowed.includes(k), `unknown top-level key ${k}`);
    for (const k of ['manifest_version', 'name', 'version', 'description', 'author', 'server']) assert.ok(manifest[k], `missing ${k}`);
    assert.equal(manifest.manifest_version, '0.3');
    assert.ok(manifest.author.name);
    assert.equal(manifest.server.type, 'binary');
    assert.equal(manifest.server.entry_point, 'server/argus.exe');
    assert.equal(manifest.server.mcp_config.command, '${__dirname}/server/argus.exe');
    assert.deepEqual(manifest.compatibility.platforms, ['win32']);
    assert.equal(manifest.version, version);
  });
  await check('the bundle lists exactly the tools the server offers', async () => {
    const c = new McpClient({});
    try {
      await c.init();
      const { msg } = await c.request('tools/list');
      assert.deepEqual(manifest.tools.map((t) => t.name), msg.result.tools.map((t) => t.name));
    } finally { await c.close(); }
  });

  const sums = Object.fromEntries(fs.readFileSync(path.join(release, 'SHA256SUMS'), 'utf8').trim().split('\n').map((l) => l.split(/ {2}/).reverse()));
  const bundle = path.join(release, `${base}.mcpb`);
  await check('release.ps1 built the .mcpb: manifest at the root, server/argus.exe, icon.png; checksum listed', () => {
    const listing = execFileSync('powershell', ['-NoProfile', '-Command',
      `Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [IO.Compression.ZipFile]::OpenRead('${bundle.replaceAll("'", "''")}'); ` +
      `$z.Entries | ForEach-Object { $_.FullName.Replace('\\', '/') }; $z.Dispose()`]).toString().trim().split(/\r?\n/).sort();
    assert.deepEqual(listing, ['icon.png', 'manifest.json', 'server/argus.exe']);
    assert.equal(sums[`${base}.mcpb`], sha(bundle));
    assert.equal(sums[`${base}.exe`], sha(path.join(release, `${base}.exe`)));
  });

  // The npm launcher, against a local server that counts downloads.
  const exeFile = path.join(release, `${base}.exe`);
  let hits = 0;
  const server = http.createServer((req, res) => {
    if (req.url !== '/argus.exe') { res.writeHead(404).end(); return; }
    hits++;
    res.writeHead(200, { 'content-type': 'application/octet-stream' });
    fs.createReadStream(exeFile).pipe(res);
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const port = server.address().port;
  const pkgDir = path.join(work, 'npm');
  fs.cpSync(path.join(root, 'packaging', 'npm'), pkgDir, { recursive: true });
  const local = path.join(work, 'local');
  const stampPkg = (sha256, url = `http://127.0.0.1:${port}/argus.exe`) => {
    const p = JSON.parse(fs.readFileSync(path.join(root, 'packaging', 'npm', 'package.json'), 'utf8'));
    p.argus = { url, sha256 };
    fs.writeFileSync(path.join(pkgDir, 'package.json'), JSON.stringify(p, null, 2));
  };
  // Asynchronous on purpose: the download server runs in this process.
  const launch = (...a) => new Promise((resolve) => {
    const p = spawn(process.execPath, [path.join(pkgDir, 'bin', 'argus.mjs'), ...a], { env: { ...process.env, LOCALAPPDATA: local } });
    let stdout = '', stderr = '';
    p.stdout.setEncoding('utf8').on('data', (d) => { stdout += d; });
    p.stderr.setEncoding('utf8').on('data', (d) => { stderr += d; });
    const t = setTimeout(() => p.kill(), 120_000);
    p.on('close', (status) => { clearTimeout(t); resolve({ status, stdout, stderr }); });
  });
  const cached = path.join(local, 'argus-windows-mcp', version, 'argus.exe');
  try {
    await check('an unstamped launcher refuses to download anything', async () => {
      const r = await launch('--version');
      assert.equal(r.status, 1); assert.match(r.stderr, /no pinned SHA-256/); assert.equal(hits, 0);
    });
    stampPkg(sha(exeFile));
    await check('first run downloads, checks the hash and runs argus.exe; stdout is only the server\'s', async () => {
      const r = await launch('--version');
      assert.equal(r.status, 0, r.stderr); assert.equal(r.stdout.trim(), `argus ${version}`); assert.equal(hits, 1);
      assert.equal(sha(cached), sha(exeFile));
    });
    await check('the next run uses the cached file', async () => {
      const r = await launch('--version');
      assert.equal(r.status, 0, r.stderr); assert.equal(hits, 1);
    });
    await check('a tampered cached file is replaced by a verified download', async () => {
      fs.appendFileSync(cached, 'x');
      const r = await launch('--version');
      assert.equal(r.status, 0, r.stderr); assert.equal(hits, 2); assert.equal(sha(cached), sha(exeFile));
    });
    await check('a download that does not match the pinned hash is refused and not kept', async () => {
      fs.rmSync(path.join(local, 'argus-windows-mcp'), { recursive: true, force: true });
      stampPkg('0'.repeat(64));
      const r = await launch('--version');
      assert.equal(r.status, 1); assert.match(r.stderr, /SHA-256 mismatch/); assert.equal(r.stdout, '');
      assert.deepEqual(fs.readdirSync(path.join(local, 'argus-windows-mcp', version)), []);
    });
    await check('a plain-HTTP URL to another host is refused', async () => {
      stampPkg(sha(exeFile), 'http://example.com/argus.exe');
      const r = await launch('--version');
      assert.equal(r.status, 1); assert.match(r.stderr, /non-HTTPS/);
    });
  } finally { server.close(); }

  await check('npm pack --dry-run ships only the launcher, its README and package.json', () => {
    const r = spawnSync('cmd.exe', ['/d', '/s', '/c', 'npm pack --dry-run --json'], { cwd: path.join(root, 'packaging', 'npm'), encoding: 'utf8' });
    assert.equal(r.status, 0, r.stderr);
    const files = JSON.parse(r.stdout)[0].files.map((f) => f.path).sort();
    assert.deepEqual(files, ['README.md', 'bin/argus.mjs', 'package.json']);
  });

  const stampOut = path.join(work, 'release');
  fs.mkdirSync(stampOut);
  fs.copyFileSync(path.join(release, 'SHA256SUMS'), path.join(stampOut, 'SHA256SUMS'));
  await check('stamping fills every placeholder with the release values', () => {
    execFileSync(process.execPath, [path.join(root, 'packaging', 'stamp.mjs'), '--owner', 'example-owner', '--repo', 'argus',
      '--publisher', 'Example Publisher', '--publisher-id', 'ExamplePublisher', '--license', 'MIT', '--release', stampOut]);
    const out = path.join(stampOut, 'packaging');
    const all = fs.readdirSync(out, { recursive: true }).filter((f) => fs.statSync(path.join(out, f)).isFile());
    for (const f of all) assert.doesNotMatch(fs.readFileSync(path.join(out, f), 'utf8'), /@[A-Z0-9_]+@/, f);
    const srv = JSON.parse(fs.readFileSync(path.join(out, 'server.json'), 'utf8'));
    assert.equal(srv.packages[0].fileSha256, sums[`${base}.mcpb`]);
    assert.match(srv.packages[0].identifier, /^https:\/\/github\.com\/example-owner\/argus\/releases\/download\/v[^/]+\/argus-.*\.mcpb$/);
    assert.ok(srv.description.length <= 100);
    const npmPkg = JSON.parse(fs.readFileSync(path.join(out, 'npm', 'package.json'), 'utf8'));
    assert.equal(npmPkg.argus.sha256, sums[`${base}.exe`]);
  });
  const wingetDir = path.join(stampOut, 'packaging', 'winget', 'manifests', 'e', 'ExamplePublisher', 'Argus', version);
  const winget = spawnSync('winget', ['--version'], { encoding: 'utf8' });
  if (winget.status === 0) {
    await check(`winget ${winget.stdout.trim()} validates the stamped manifests`, () => {
      const r = spawnSync('winget', ['validate', '--manifest', wingetDir, '--disable-interactivity'], { encoding: 'utf8' });
      assert.equal(r.status, 0, (r.stdout + r.stderr).trim());
    });
  } else console.log('SKIP winget validate: winget is not installed');
} finally {
  fs.rmSync(work, { recursive: true, force: true });
}
if (failed) { console.log(`${failed} failed`); process.exit(1); }
