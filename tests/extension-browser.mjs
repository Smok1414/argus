// Starts a throwaway Chrome (or Edge) with the Argus extension loaded from this repo, in its own temporary profile,
// and a tiny HTTP server for the test fixtures (the browser debugger cannot attach to file:// pages by default).
// Nothing touches the person's own browser profile.
//
// Branded Chrome ignores --load-extension since version 137, so the extension is loaded the supported way:
// over a DevTools pipe (--remote-debugging-pipe + --enable-unsafe-extension-debugging, Extensions.loadUnpacked).
import { spawn, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
export const EXTENSION_DIR = path.join(here, '..', 'extension');
export const EXTENSION_ID = 'dfoocgbldkhfdloamimmdkingidpanpp';

/** The exe Chrome/Edge start as the Argus browser bridge, or null when none is registered. */
export function registeredBridge() {
  for (const key of ['HKCU\\Software\\Google\\Chrome\\NativeMessagingHosts\\com.qinob.argus', 'HKCU\\Software\\Microsoft\\Edge\\NativeMessagingHosts\\com.qinob.argus']) {
    try {
      const out = execFileSync('reg', ['query', key, '/ve'], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
      const manifest = out.match(/REG_SZ\s+(.+)/)?.[1]?.trim();
      if (!manifest || !fs.existsSync(manifest)) continue;
      const exe = JSON.parse(fs.readFileSync(manifest, 'utf8')).path;
      if (exe && fs.existsSync(exe)) return exe;
    } catch { /* not registered there */ }
  }
  return null;
}

/** Make sure a bridge is registered; registers `exe` if none is, and returns a function that undoes exactly that. */
export function ensureBridge(exe) {
  if (registeredBridge()) return () => {};
  execFileSync(exe, ['--register-browser'], { stdio: 'ignore' });
  return () => { try { execFileSync(exe, ['--unregister-browser'], { stdio: 'ignore' }); } catch { /* best effort */ } };
}

/** Google Chrome first (ARGUS_TEST_BROWSER=edge picks Edge). */
export function findBrowser() {
  const pf = process.env['ProgramFiles'] ?? 'C:\\Program Files';
  const pf86 = process.env['ProgramFiles(x86)'] ?? 'C:\\Program Files (x86)';
  const local = process.env.LOCALAPPDATA ?? '';
  const chrome = [
    path.join(pf, 'Google', 'Chrome', 'Application', 'chrome.exe'),
    path.join(pf86, 'Google', 'Chrome', 'Application', 'chrome.exe'),
    path.join(local, 'Google', 'Chrome', 'Application', 'chrome.exe'),
  ];
  const edge = [
    path.join(pf86, 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
    path.join(pf, 'Microsoft', 'Edge', 'Application', 'msedge.exe'),
  ];
  const order = (process.env.ARGUS_TEST_BROWSER ?? '').toLowerCase() === 'edge' ? [...edge, ...chrome] : [...chrome, ...edge];
  return order.find((p) => fs.existsSync(p));
}

/** Serve tests/fixtures on 127.0.0.1 (random port). */
export function serveFixtures() {
  const root = path.join(here, 'fixtures');
  const server = http.createServer((req, res) => {
    const name = decodeURIComponent(new URL(req.url, 'http://x').pathname).replace(/^\/+/, '');
    const file = path.join(root, name);
    if (!file.startsWith(root) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) { res.writeHead(404); res.end(); return; }
    const type = file.endsWith('.html') ? 'text/html; charset=utf-8' : file.endsWith('.txt') ? 'text/plain; charset=utf-8' : 'application/octet-stream';
    res.writeHead(200, { 'content-type': type });
    fs.createReadStream(file).pipe(res);
  });
  return new Promise((resolve) => server.listen(0, '127.0.0.1', () => resolve({
    url: (name) => `http://127.0.0.1:${server.address().port}/${name}`,
    // The browser keeps idle keep-alive connections open; drop them, or close() would wait for them.
    close: () => new Promise((r) => { server.close(r); server.closeAllConnections(); }),
  })));
}

/**
 * Launch the test browser with the extension. Resolves to { exe, profile, extensionId, errors(), stop() }.
 * errors() lists what the browser's extension error console collected for the Argus extension.
 */
export async function launchWithExtension(startUrl = 'about:blank', extensionDir = EXTENSION_DIR) {
  const exe = findBrowser();
  if (!exe) throw new Error('No Chrome or Edge installed');
  const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-ext-profile-'));
  // Developer mode on: the browser then collects the extension's errors, as it does for a person who loaded it unpacked.
  fs.mkdirSync(path.join(profile, 'Default'), { recursive: true });
  fs.writeFileSync(path.join(profile, 'Default', 'Preferences'), JSON.stringify({ extensions: { ui: { developer_mode: true } } }));
  const proc = spawn(exe, [
    `--user-data-dir=${profile}`,
    '--remote-debugging-pipe', '--enable-unsafe-extension-debugging',
    // Keep rendering while other windows cover this one (the suite runs on a busy desktop).
    '--disable-features=CalculateNativeWinOcclusion', '--disable-backgrounding-occluded-windows', '--disable-renderer-backgrounding',
    '--no-first-run', '--no-default-browser-check', '--disable-sync', '--new-window',
    startUrl,
  ], { stdio: ['ignore', 'ignore', 'ignore', 'pipe', 'pipe'] });
  const toBrowser = proc.stdio[3];
  const fromBrowser = proc.stdio[4];
  toBrowser.on('error', () => {});
  fromBrowser.on('error', () => {});
  let buf = '';
  let seq = 0;
  const waiting = new Map();
  fromBrowser.setEncoding('utf8');
  fromBrowser.on('data', (d) => {
    buf += d;
    let i;
    while ((i = buf.indexOf('\0')) >= 0) {
      const msg = JSON.parse(buf.slice(0, i));
      buf = buf.slice(i + 1);
      const w = msg.id !== undefined && waiting.get(msg.id);
      if (w) { waiting.delete(msg.id); w(msg); }
    }
  });
  const cdp = (method, params = {}, sessionId) => new Promise((resolve, reject) => {
    const id = ++seq;
    waiting.set(id, (msg) => (msg.error ? reject(new Error(`${method}: ${msg.error.message}`)) : resolve(msg.result)));
    toBrowser.write(JSON.stringify({ id, method, params, ...(sessionId ? { sessionId } : {}) }) + '\0');
    setTimeout(() => { if (waiting.delete(id)) reject(new Error(`${method}: no answer`)); }, 20000);
  });

  function stop() {
    try { toBrowser.destroy(); fromBrowser.destroy(); } catch { /* closed */ }
    // Every process of this throwaway browser has the profile path on its command line: end exactly those.
    const marker = profile.replace(/'/g, "''");
    try {
      execFileSync('powershell', ['-NoProfile', '-Command',
        `Get-CimInstance Win32_Process -Filter "Name='${path.basename(exe)}'" | Where-Object { $_.CommandLine -like '*${marker}*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }`],
      { stdio: 'ignore' });
    } catch { /* already gone */ }
    for (let i = 0; i < 20; i++) {
      try { fs.rmSync(profile, { recursive: true, force: true }); break; } catch { execFileSync('powershell', ['-NoProfile', '-Command', 'Start-Sleep -Milliseconds 250']); }
    }
  }

  // The browser's own extensions page: developer mode on BEFORE the extension loads (the browser only collects
  // extension errors in developer mode, as it does for a person who loaded Argus unpacked), and the error list later.
  let extensionId, page;
  const downloads = path.join(profile, 'downloads');
  const inPage = async (expression) => {
    const r = await cdp('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, page);
    if (r.exceptionDetails) throw new Error('chrome://extensions: ' + (r.exceptionDetails.exception?.description ?? r.exceptionDetails.text));
    return r.result.value;
  };
  try {
    const { targetId } = await cdp('Target.createTarget', { url: 'chrome://extensions/', background: true });
    page = (await cdp('Target.attachToTarget', { targetId, flatten: true })).sessionId;
    for (let i = 0; i < 50; i++) {
      if (await inPage('!!(window.chrome && chrome.developerPrivate)').catch(() => false)) break;
      await new Promise((r) => setTimeout(r, 100));
    }
    await inPage('chrome.developerPrivate.updateProfileConfiguration({ inDeveloperMode: true }).then(() => true)');
    extensionId = (await cdp('Extensions.loadUnpacked', { path: extensionDir })).id;
    // "Allow access to file URLs", which a person switches on for uploads; downloads go to a temporary folder.
    await inPage(`chrome.developerPrivate.updateExtensionConfiguration({ extensionId: ${JSON.stringify(extensionId)}, fileAccess: true }).then(() => true)`);
    fs.mkdirSync(downloads, { recursive: true });
    await cdp('Browser.setDownloadBehavior', { behavior: 'allow', downloadPath: downloads });
  } catch (e) { stop(); throw e; }

  /** What the browser's error console collected for the extension (runtime and manifest errors); empty when none. */
  async function errors() {
    return JSON.parse(await inPage(`chrome.developerPrivate.getExtensionInfo(${JSON.stringify(extensionId)}).then((i) => JSON.stringify([
      ...(i.manifestErrors || []).map((e) => 'manifest: ' + e.message),
      ...(i.runtimeErrors || []).map((e) => e.message + (e.source ? ' @ ' + e.source.split('/').pop() : '')),
    ]))`));
  }

  /** Run an expression inside the extension's service worker (it can use chrome.tabs, chrome.tabGroups, …). */
  async function inExtension(expression) {
    const { targetInfos } = await cdp('Target.getTargets');
    const sw = targetInfos.find((t) => t.type === 'service_worker' && t.url.startsWith(`chrome-extension://${extensionId}/`));
    if (!sw) throw new Error('the extension service worker is not running');
    const { sessionId } = await cdp('Target.attachToTarget', { targetId: sw.targetId, flatten: true });
    try {
      const r = await cdp('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, sessionId);
      if (r.exceptionDetails) throw new Error('extension: ' + (r.exceptionDetails.exception?.description ?? r.exceptionDetails.text));
      return r.result.value;
    } finally {
      await cdp('Target.detachFromTarget', { sessionId }).catch(() => {});
    }
  }

  /**
   * The process id of the Argus bridge THIS browser started (its pipe is argus-bridge-<pid>), so a test server can be
   * told to talk to this throwaway browser only — never to the person's own browser, which may run a bridge too.
   */
  async function bridgePid(timeoutMs = 15000) {
    const marker = profile.replace(/'/g, "''");
    const ps = `$all = @{}; Get-CimInstance Win32_Process | ForEach-Object { $all[[int]$_.ProcessId] = $_ };
      foreach ($p in $all.Values) {
        if ($p.Name -ne 'argus.exe' -or $p.CommandLine -notlike '*chrome-extension://*') { continue }
        $q = $p
        for ($i = 0; $i -lt 4 -and $q; $i++) {
          $q = $all[[int]$q.ParentProcessId]
          if ($q -and $q.CommandLine -like '*${marker}*') { $p.ProcessId; break }
        }
      }`;
    const until = Date.now() + timeoutMs;
    while (Date.now() < until) {
      const out = execFileSync('powershell', ['-NoProfile', '-Command', ps], { encoding: 'utf8' }).trim();
      if (/^\d+/.test(out)) return Number(out.split(/\s+/)[0]);
      await new Promise((r) => setTimeout(r, 300));
    }
    throw new Error('the test browser did not start the Argus bridge (is it registered? argus --register-browser)');
  }

  /** Open one of the extension's own pages as a tab, sized like the side panel, and screenshot it (PNG bytes). */
  async function shootPage(page, width = 380, height = 760) {
    const { targetId } = await cdp('Target.createTarget', { url: `chrome-extension://${extensionId}/${page}` });
    const { sessionId } = await cdp('Target.attachToTarget', { targetId, flatten: true });
    try {
      await cdp('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 2, mobile: false }, sessionId);
      await new Promise((r) => setTimeout(r, 900));
      const shot = await cdp('Page.captureScreenshot', { format: 'png' }, sessionId);
      return Buffer.from(shot.data, 'base64');
    } finally {
      await cdp('Target.closeTarget', { targetId }).catch(() => {});
    }
  }

  return { exe, profile, extensionId, downloads, errors, inExtension, bridgePid, shootPage, stop, cdp };
}
