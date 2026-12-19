// argus call / argus run / workflow recording, without driving the screen: shell and file steps only, the overlay
// off (so an approval cannot be asked and must be refused), a private host. Set ARGUS_EXE to the build under test.
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { McpClient, EXE } from './client.mjs';

const exe = path.resolve(EXE);
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-cli-'));
const config = path.join(work, 'config.json');
fs.writeFileSync(config, JSON.stringify({
  browser: { extension: false }, audit: { enabled: false }, recording: { enabled: false },
  overlay: { enabled: false, tray: false }, log_dir: path.join(work, 'logs'),
  guard: { input_lock_wait_ms: 600 },
  shell: { confirm: ['needs-approval'], deny: ['forbidden-thing'] },
}));
const env = { ...process.env, ARGUS_HOST_SUFFIX: 'cli-test', ARGUS_TEST_HOOKS: '1' };
const argus = (...args) => spawnSync(exe, ['--config', config, ...args], { env, encoding: 'utf8', timeout: 120000 });
const json = (o) => JSON.stringify(o);
const file = (name) => path.join(work, name);
let failed = 0;
async function check(label, fn) {
  try { await fn(); console.log(`PASS ${label}`); }
  catch (e) { failed++; console.log(`FAIL ${label}\n  ${String(e.message).split('\n').join('\n  ')}`); }
}

try {
  await check('call: success is exit 0 and the result text on stdout', () => {
    const r = argus('call', 'shell', json({ command: 'Write-Output "привет argus"' }));
    assert.equal(r.status, 0, r.stderr);
    assert.match(r.stdout, /привет argus/, 'UTF-8 output');
    assert.equal(r.stderr, '', 'the log stays in the log file');
  });
  await check('call: a failed tool is exit 1', () => {
    const r = argus('call', 'shell', json({ command: 'exit 3' }));
    assert.equal(r.status, 1, r.stdout + r.stderr);
  });
  await check('call: an approval that cannot be asked is refused, exit 3, nothing run', () => {
    const marker = file('approved.txt');
    const r = argus('call', 'shell', json({ command: `echo needs-approval > "${marker}"` }));
    assert.equal(r.status, 3, r.stdout + r.stderr);
    assert.match(r.stdout, /cannot ask the person/);
    assert.ok(!fs.existsSync(marker), 'the command must not have run');
  });
  await check('call: a policy refusal is exit 3', () => {
    const r = argus('call', 'shell', json({ command: 'echo forbidden-thing' }));
    assert.equal(r.status, 3, r.stdout + r.stderr);
    assert.match(r.stdout, /Refused by policy/);
  });
  await check('call: unknown tool, bad JSON, non-object arguments are exit 2', () => {
    assert.equal(argus('call', 'no_such_tool').status, 2);
    assert.equal(argus('call', 'shell', '{not json').status, 2);
    assert.equal(argus('call', 'shell', '[1,2]').status, 2);
    assert.equal(argus('call').status, 2);
  });
  await check('call: arguments from stdin with -', () => {
    const r = spawnSync(exe, ['--config', config, 'call', 'shell', '-'], { env, encoding: 'utf8', input: json({ command: 'Write-Output from-stdin' }) });
    assert.equal(r.status, 0, r.stderr);
    assert.match(r.stdout, /from-stdin/);
  });
  await check('call: the terminal keeps its input code page; Windows PowerShell can pipe arguments in', () => {
    // Argus used to set the console input code page to UTF-8 and leave it so; Windows PowerShell then put a byte
    // order mark in front of piped text, which the next `argus call -` rejected.
    const q = (s) => `'${s.replace(/'/g, "''")}'`;
    // chcp asks the console itself: Windows PowerShell caches [Console]::InputEncoding once it has been read.
    const script = [
      `$before = (chcp.com) -replace '\\D', ''`,
      `& ${q(exe)} --config ${q(config)} call status | Out-Null`,
      `$after = (chcp.com) -replace '\\D', ''`,
      // What Windows PowerShell uses when the console is UTF-8 (chosen by the person this time): it then writes a
      // byte order mark before what it pipes to a program.
      `[Console]::InputEncoding = [Text.Encoding]::UTF8`,
      `'{"command":"Write-Output piped-in"}' | & ${q(exe)} --config ${q(config)} call shell - | Out-Host`,
      `"exit=$LASTEXITCODE before=$before after=$after"`,
    ].join('\n');
    const r = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-EncodedCommand', Buffer.from(script, 'utf16le').toString('base64')],
      { env, encoding: 'utf8', windowsHide: true, timeout: 120000 });
    const m = r.stdout.match(/exit=(\d+) before=(\d+) after=(\d+)/);
    assert.ok(m, r.stdout + r.stderr);
    assert.equal(m[3], m[2], 'the input code page is the one the terminal had');
    assert.equal(m[1], '0', r.stdout + r.stderr);
    assert.match(r.stdout, /piped-in/, 'a UTF-8 console makes PowerShell send a byte order mark; it is skipped');
  });
  await check('call: --json prints the MCP result object', () => {
    const r = argus('call', 'shell', json({ command: 'Write-Output j' }), '--json');
    assert.equal(r.status, 0, r.stderr);
    const o = JSON.parse(r.stdout);
    assert.equal(o.structuredContent.status, 'completed');
  });
  await check('call: the emergency stop is exit 4', async () => {
    // A session that stays registered keeps the shared host (and its halt) alive between the short CLI processes.
    const keeper = new McpClient({ args: ['--config', config], env: { ARGUS_HOST_SUFFIX: 'cli-test' } });
    await keeper.init();
    await keeper.call('status', {});
    assert.match(argus('call', '__halt_toggle', '{}').stdout, /halted=True/);
    try {
      const r = argus('call', 'shell', json({ command: 'Write-Output should-not-run' }));
      assert.equal(r.status, 4, r.stdout + r.stderr);
      assert.match(r.stdout, /HALTED/);
      assert.doesNotMatch(r.stdout, /should-not-run\r?\n/);
    } finally {
      const resumed = await keeper.call('__halt_toggle', {});
      await keeper.close();
      assert.match(resumed.text, /halted=False/);
    }
  });
  await check('call: another session holding the input is exit 5', async () => {
    const holder = spawn(exe, ['--config', config, 'call', '__hold_input', json({ ms: 8000 })], { env, stdio: 'ignore' });
    try {
      await new Promise((r) => setTimeout(r, 2500));
      const r = argus('call', 'shell', json({ command: 'Write-Output busy?' }));
      assert.equal(r.status, 5, r.stdout + r.stderr);
      assert.match(r.stdout, /BUSY/);
    } finally {
      holder.kill();
      await new Promise((r) => (holder.exitCode !== null ? r() : holder.once('exit', r)));
    }
  });

  const wf = file('note.json');
  const out = file('note.txt');
  await check('record: typed content becomes a param; reads are skipped; the value is not stored', () => {
    let r = argus('call', 'file', json({ action: 'write', path: out, content: 'very secret recorded words' }), '--record', wf);
    assert.equal(r.status, 0, r.stdout + r.stderr);
    r = argus('call', 'see', '{}', '--record', wf);
    r = argus('call', 'shell', json({ command: `Get-Content -Raw -Encoding UTF8 "${out}"` }), '--record', wf);
    assert.equal(r.status, 0, r.stdout + r.stderr);
    const text = fs.readFileSync(wf, 'utf8');
    assert.doesNotMatch(text, /very secret/);
    const w = JSON.parse(text);
    assert.equal(w.argus_workflow, 1);
    assert.deepEqual(w.steps.map((s) => s.tool), ['file', 'shell'], 'see is not a step');
    assert.equal(w.steps[0].args.content, '{{content_1}}');
    assert.ok(w.params.content_1, 'content_1 is declared');
    assert.equal(w.steps[0].warning, undefined, 'a file path is not a pixel path');
  });
  await check('run: --dry-run lists steps and missing params without running', () => {
    fs.rmSync(out, { force: true });
    const r = argus('run', wf, '--dry-run');
    assert.equal(r.status, 0, r.stderr);
    assert.match(r.stdout, /param content_1: MISSING/);
    assert.match(r.stdout, /1\. file /);
    assert.ok(!fs.existsSync(out));
  });
  await check('run: a missing or unknown param is exit 2 and runs nothing', () => {
    assert.equal(argus('run', wf).status, 2);
    assert.equal(argus('run', wf, '--param', 'content_1=x', '--param', 'typo=1').status, 2);
    assert.ok(!fs.existsSync(out));
  });
  await check('run: replays with the param filled in', () => {
    const r = argus('run', wf, '--param', 'content_1=replayed «текст»');
    assert.equal(r.status, 0, r.stdout + r.stderr);
    assert.equal(fs.readFileSync(out, 'utf8'), 'replayed «текст»');
    assert.match(r.stdout, /^2\. exit 0[^\n]*\nreplayed «текст»/m, "the shell step shows what it read back");
  });
  await check('run: stops at the first failure; later steps do not run (exit 1)', () => {
    const marker = file('after-failure.txt');
    const w = file('fails.json');
    fs.writeFileSync(w, json({ argus_workflow: 1, name: 'fails', steps: [
      { tool: 'shell', args: { command: 'exit 7' } },
      { tool: 'file', args: { action: 'write', path: marker, content: 'x' } },
    ] }));
    const r = argus('run', w);
    assert.equal(r.status, 1, r.stdout + r.stderr);
    assert.match(r.stdout, /BATCH STOPPED at step 1/);
    assert.ok(!fs.existsSync(marker));
  });
  await check('run: an expectation that is not met fails the run (exit 1)', () => {
    const w = file('expect.json');
    fs.writeFileSync(w, json({ argus_workflow: 1, name: 'expect', steps: [
      { tool: 'shell', args: { command: 'Write-Output ok', expect: { window: 'argus-no-such-window-zz', timeout_ms: 300 } } },
    ] }));
    const r = argus('run', w);
    assert.equal(r.status, 1, r.stdout + r.stderr);
    assert.match(r.stdout, /EXPECTATION NOT MET/);
  });
  await check('run: a step that needs approval is refused inside the run (exit 3)', () => {
    const marker = file('run-approval.txt');
    const w = file('approval.json');
    fs.writeFileSync(w, json({ argus_workflow: 1, name: 'approval', steps: [
      { tool: 'shell', args: { command: `echo needs-approval > "${marker}"` } },
    ] }));
    const r = argus('run', w);
    assert.equal(r.status, 3, r.stdout + r.stderr);
    assert.ok(!fs.existsSync(marker));
  });
  await check('run: malformed workflows are exit 2', () => {
    const cases = {
      newer: { argus_workflow: 2, steps: [{ tool: 'status' }] },
      none: { steps: [{ tool: 'status' }] },
      undeclared: { argus_workflow: 1, steps: [{ tool: 'shell', args: { command: 'echo {{who}}' } }] },
      nested: { argus_workflow: 1, steps: [{ tool: 'batch', args: { steps: [] } }] },
      empty: { argus_workflow: 1, steps: [] },
    };
    for (const [name, body] of Object.entries(cases)) {
      const w = file(`bad-${name}.json`);
      fs.writeFileSync(w, json(body));
      assert.equal(argus('run', w).status, 2, name);
    }
  });
  await check('record: --record-workflow records an MCP session', async () => {
    const w = file('session.json');
    const target = file('session.txt');
    const client = new McpClient({ args: ['--config', config, '--record-workflow', w], env: { ARGUS_HOST_SUFFIX: 'cli-test' } });
    try {
      await client.init();
      const r = await client.call('file', { action: 'write', path: target, content: 'typed in a session' });
      assert.ok(!r.isError, JSON.stringify(r));
      await client.call('status', {});
    } finally { await client.close(); }
    const text = fs.readFileSync(w, 'utf8');
    assert.doesNotMatch(text, /typed in a session/);
    assert.deepEqual(JSON.parse(text).steps.map((s) => s.tool), ['file']);
  });
} finally {
  fs.rmSync(work, { recursive: true, force: true });
}
if (failed) { console.log(`${failed} FAILED`); process.exit(1); }
