// argus doctor: browsers beyond Chrome and Edge, and the browser.extension_browser setting. Reads only; nothing is
// registered or started. Set ARGUS_EXE to the build under test.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const exe = path.resolve(process.env.ARGUS_EXE);
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-doctor-'));
let failed = 0;
function browsers(extensionBrowser) {
  const config = path.join(work, `config-${extensionBrowser.replace(/\W/g, '_')}.json`);
  fs.writeFileSync(config, JSON.stringify({ browser: { extension: true, extension_browser: extensionBrowser }, log_dir: path.join(work, 'logs') }));
  const r = spawnSync(exe, ['--config', config, 'doctor', '--json'], { encoding: 'utf8', timeout: 60000 });
  return JSON.parse(r.stdout).checks.find((c) => c.id === 'browsers');
}
function check(label, fn) {
  try { fn(); console.log(`PASS ${label}`); }
  catch (e) { failed++; console.log(`FAIL ${label}\n  ${String(e.message).split('\n').join('\n  ')}`); }
}

try {
  const auto = browsers('auto');
  check('auto: no warning about the setting; every browser is looked for', () => {
    assert.doesNotMatch(auto.finding, /extension_browser/, auto.finding);
    for (const key of ['chrome_exe', 'edge_exe', 'brave_exe', 'vivaldi_exe', 'opera_exe', 'opera_gx_exe']) assert.ok(key in auto.data, key);
    assert.equal(auto.data.extension_browser, 'auto');
  });
  check('an unknown browser is a warning that names the choices and Firefox', () => {
    const c = browsers('firefox');
    assert.equal(c.status, 'warn');
    assert.match(c.finding, /"firefox" matches no supported browser/);
    assert.match(c.hint, /auto, chrome, edge, brave, opera, opera gx, vivaldi/);
    assert.match(c.hint, /Firefox is not supported/);
  });
  check('vivaldi: warned that Vivaldi reports itself as Chrome', () => {
    const c = browsers('Vivaldi');
    assert.equal(c.status, 'warn');
    assert.match(c.finding, /Vivaldi reports itself as Chrome or Chromium/);
    assert.match(c.hint, /Brand Masking/);
  });
  check('brave: a warning only when Brave is not installed', () => {
    const c = browsers('brave');
    if (c.data.brave_exe) assert.doesNotMatch(c.finding, /extension_browser/, c.finding);
    else assert.match(c.finding, /"brave", which was not found/);
  });
  check('chrome: a warning only when Chrome is not installed', () => {
    const c = browsers('chrome');
    if (c.data.chrome_exe) assert.doesNotMatch(c.finding, /extension_browser/, c.finding);
    else assert.match(c.finding, /"chrome", which was not found/);
  });
} finally {
  fs.rmSync(work, { recursive: true, force: true });
}
if (failed) { console.log(`${failed} FAILED`); process.exit(1); }
