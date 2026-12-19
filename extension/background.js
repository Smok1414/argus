// Argus extension — lets the Argus computer-use server on this PC work in this browser's tabs.
//
// How: the browser starts the Argus bridge (argus.exe, registered as this extension's native-messaging host by the
// Argus installer) and keeps one connection to it. Every Argus session on this PC reaches the extension through that
// bridge. Requests are carried out with the browser's own tab debugger (chrome.debugger) — the same mechanism the
// browser uses for DevTools. While a tab is under control the browser shows its "debugging this browser" bar; pressing
// Cancel there stops Argus in that tab for good (until the tab closes).
//
// The side panel (click the Argus icon) shows a live feed of everything the Argus sessions do on this PC, a Stop
// button that halts them all, and the master switch.

const HOST = 'com.qinob.argus';
const sessions = new Set();      // Argus sessions on this PC, numbered by the bridge
const sessionInfo = new Map();   // session -> { client, halted, pid, name, color, group }
const attached = new Set();      // tab ids under debugger control
const blocked = new Set();       // tabs where the person pressed Cancel on the debugging bar
const agentTabs = new Set();     // tabs the agent opened
const lastUse = new Map();       // tab id -> time of the last command (idle tabs are released)
const panels = new Set();        // open side panels
const IDLE_RELEASE_MS = 3 * 60 * 1000;
const FEED_MAX = 200;
const GROUP = { title: 'Argus', color: 'cyan' }; // the browser offers nine group colours; cyan is the Argus teal
let enabled = true;
let port = null;                 // the connection to the bridge
let bridgeProblem = '';          // why there is no bridge (shown in the panel)
let feed = [];                   // what the agents did, oldest first
let agentSince = 0;              // when an agent first acted in this browser session (older downloads stay private)

// Kept for the browser session (they survive the service worker going to sleep): which tabs are the agent's, the feed.
const ready = Promise.all([
  chrome.storage.local.get({ enabled: true }).then((v) => { enabled = v.enabled; }),
  chrome.storage.session.get({ agentTabs: [], feed: [], agentSince: 0, blocked: [] }).then((v) => {
    for (const id of v.agentTabs) agentTabs.add(id);
    for (const id of v.blocked) blocked.add(id);
    feed = v.feed;
    agentSince = v.agentSince;
  }),
]);

function saveAgentTabs() {
  chrome.storage.session.set({ agentTabs: [...agentTabs] }).catch(() => { /* storage unavailable: memory still works */ });
}

function saveBlocked() {
  chrome.storage.session.set({ blocked: [...blocked] }).catch(() => { /* storage unavailable: memory still works */ });
}

let feedTimer = 0;
function saveFeed() {
  if (feedTimer) return;
  feedTimer = setTimeout(() => { feedTimer = 0; chrome.storage.session.set({ feed }).catch(() => {}); }, 1000);
}

function markAgentActive() {
  if (agentSince) return;
  agentSince = Date.now();
  chrome.storage.session.set({ agentSince }).catch(() => {});
}

function browserName() {
  const brands = (navigator.userAgentData && navigator.userAgentData.brands) || [];
  const named = brands.find((b) => /Edge|Chrome|Opera|Brave|Vivaldi|Yandex/i.test(b.brand) && !/Not.?A.?Brand|Chromium/i.test(b.brand));
  return named ? `${named.brand} ${named.version}` : 'Chromium';
}

function post(s, m) {
  if (port && sessions.has(s)) port.postMessage({ s, m });
}

function broadcast(m) {
  for (const s of sessions) post(s, m);
}

function hello(s) {
  post(s, { type: 'hello', browser: browserName(), version: chrome.runtime.getManifest().version, enabled });
}

// ---- the side panel -----------------------------------------------------------------------------------------------

function status() {
  return {
    type: 'status', enabled, bridge: !!port, problem: bridgeProblem, attached: [...attached],
    sessions: [...sessions].map((s) => {
      const i = sessionInfo.get(s) || {};
      return { s, client: i.client || '', halted: !!i.halted, name: i.name || '', color: i.color || '' };
    }),
  };
}

function toPanels(m) {
  for (const p of panels) { try { p.postMessage(m); } catch { /* that panel just closed */ } }
}

function onActivity(s, m) {
  const key = `${s}:${m.call}`;
  let item;
  if (m.phase === 'start') {
    item = { key, client: m.client || '', agent: m.agent || '', color: m.color || '', tool: m.tool, text: m.text, at: m.at || Date.now(), state: 'running' };
    feed.push(item);
    if (feed.length > FEED_MAX) feed = feed.slice(-FEED_MAX);
  } else {
    item = feed.findLast((i) => i.key === key);
    if (!item) return;
    item.state = m.ok ? 'ok' : 'failed';
    item.result = m.text;
    item.ms = m.ms;
  }
  const info = sessionInfo.get(s);
  if (info && m.client && info.client !== m.client) { info.client = m.client; toPanels(status()); }
  toPanels({ type: 'item', item });
  saveFeed();
}

chrome.runtime.onConnect.addListener((p) => {
  if (p.name !== 'panel') return;
  panels.add(p);
  ready.then(() => { try { p.postMessage({ ...status(), type: 'snapshot', feed }); } catch { /* closed */ } });
  p.onMessage.addListener((m) => {
    switch (m.type) {
      case 'stop': broadcast({ type: 'stop' }); stopAll(); break; // halts every Argus session on this PC
      case 'release': stopAll(); break;
      case 'setEnabled': setEnabled(!!m.enabled); break;
      case 'retry': connectBridge(); break;
      case 'clear': feed = feed.filter((i) => i.state === 'running'); saveFeed(); toPanels({ ...status(), type: 'snapshot', feed }); break;
      case 'fileAccess': chrome.tabs.create({ url: `chrome://extensions/?id=${chrome.runtime.id}` }); break;
    }
  });
  p.onDisconnect.addListener(() => panels.delete(p));
});

// ---- the bridge ---------------------------------------------------------------------------------------------------

// One connection to the bridge for the browser's lifetime (it also keeps this service worker alive).
// When the bridge is missing, the failure is read from lastError, so nothing is logged as an error.
function connectBridge() {
  if (port) return;
  let p;
  try { p = chrome.runtime.connectNative(HOST); } catch (e) { bridgeProblem = String((e && e.message) || e); updateBadge(); return; }
  port = p;
  p.onMessage.addListener((msg) => {
    bridgeProblem = '';
    if (msg.t === 'open') { sessions.add(msg.s); sessionInfo.set(msg.s, { client: '', halted: false }); hello(msg.s); updateBadge(); return; }
    if (msg.t === 'close') {
      sessions.delete(msg.s);
      sessionInfo.delete(msg.s);
      for (const i of feed) if (i.state === 'running' && i.key.startsWith(`${msg.s}:`)) { i.state = 'failed'; i.result = 'the session ended'; toPanels({ type: 'item', item: i }); }
      if (!sessions.size) stopAll();
      updateBadge();
      return;
    }
    const m = msg.m;
    if (m === undefined) return;
    if (m.type === 'activity') { onActivity(msg.s, m); return; }
    if (m.type === 'state') {
      sessionInfo.set(msg.s, {
        client: m.client && m.client !== 'unknown' ? m.client : (sessionInfo.get(msg.s)?.client || ''), halted: !!m.halted, pid: m.pid,
        name: m.name || '', color: m.color || '', group: m.group || GROUP.title,
      });
      toPanels(status());
      return;
    }
    handle(msg.s, m);
  });
  p.onDisconnect.addListener(() => {
    const err = chrome.runtime.lastError;
    bridgeProblem = (err && err.message) || 'The Argus bridge stopped.';
    if (port === p) port = null;
    sessions.clear();
    sessionInfo.clear();
    stopAll(); // no Argus can reach this browser now: release every tab (the debugging bar goes away)
    updateBadge();
  });
  updateBadge();
}

// The browser's nine tab-group colours, roughly as it draws them: an agent's colour maps to the nearest.
const GROUP_COLORS = {
  grey: [95, 99, 104], blue: [26, 115, 232], red: [217, 48, 37], yellow: [249, 171, 0], green: [30, 142, 62],
  pink: [208, 24, 132], purple: [161, 66, 244], cyan: [0, 123, 131], orange: [250, 144, 62],
};
const NAMED = { teal: 'cyan', blue: 'blue', purple: 'purple', pink: 'pink', red: 'red', orange: 'orange', yellow: 'yellow', green: 'green', grey: 'grey' };
const NAMED_HEX = { '#2dd4bf': 'teal', '#3b82f6': 'blue', '#a855f7': 'purple', '#ec4899': 'pink', '#ef4444': 'red', '#f97316': 'orange', '#eab308': 'yellow', '#22c55e': 'green', '#94a3b8': 'grey' };
function groupColor(hex) {
  if (!hex) return GROUP.color;
  if (NAMED_HEX[hex.toLowerCase()]) return NAMED[NAMED_HEX[hex.toLowerCase()]];
  const v = parseInt(hex.replace('#', ''), 16);
  const rgb = [(v >> 16) & 255, (v >> 8) & 255, v & 255];
  let best = GROUP.color, dist = Infinity;
  for (const [name, c] of Object.entries(GROUP_COLORS)) {
    const d = (c[0] - rgb[0]) ** 2 + (c[1] - rgb[1]) ** 2 + (c[2] - rgb[2]) ** 2;
    if (d < dist) { dist = d; best = name; }
  }
  return best;
}

// Tabs an agent opens live together in one tab group per window — "Argus", or the name the agent gave itself, in
// its colour — so the person sees at a glance which tabs are the agent's. The person's own tabs are never moved.
async function addToArgusGroup(tab, s) {
  if (!chrome.tabGroups || tab.id === undefined) return;
  const info = sessionInfo.get(s) || {};
  const title = info.group || GROUP.title;
  const color = groupColor(info.color);
  try {
    const [existing] = await chrome.tabGroups.query({ windowId: tab.windowId, title });
    if (existing) {
      await chrome.tabs.group({ tabIds: [tab.id], groupId: existing.id });
      if (existing.collapsed) await chrome.tabGroups.update(existing.id, { collapsed: false });
      return;
    }
    const groupId = await chrome.tabs.group({ tabIds: [tab.id], createProperties: { windowId: tab.windowId } });
    await chrome.tabGroups.update(groupId, { title, color, collapsed: false });
  } catch { /* not a normal window (popup / app): the tab just stays ungrouped */ }
}

async function releaseIdle() {
  const now = Date.now();
  for (const id of [...attached]) {
    if (now - (lastUse.get(id) || 0) < IDLE_RELEASE_MS) continue;
    try { await chrome.debugger.detach({ tabId: id }); } catch { /* gone */ }
    attached.delete(id);
  }
  updateBadge();
}

async function ensureAttached(tabId) {
  if (blocked.has(tabId)) throw new Error('The person stopped Argus in this tab (Cancel on the debugging bar). Do not retry in this tab; ask them.');
  if (attached.has(tabId)) return;
  const tab = await chrome.tabs.get(tabId);
  const url = tab.url || tab.pendingUrl || '';
  if (url !== 'about:blank' && /^(chrome|edge|about|chrome-extension|extension|devtools|view-source):/i.test(url))
    throw new Error('Browser-internal pages cannot be controlled: ' + url);
  try {
    await chrome.debugger.attach({ tabId }, '1.3');
  } catch (e) {
    if (!/already attached/i.test(String(e && e.message))) throw e; // ours from before a service-worker restart: fine
  }
  attached.add(tabId);
  try { await chrome.debugger.sendCommand({ tabId }, 'Page.enable'); } catch { /* not fatal */ }
  // A background tab keeps rendering and behaves as focused: clicks, typing and screenshots work without raising it.
  try { await chrome.debugger.sendCommand({ tabId }, 'Emulation.setFocusEmulationEnabled', { enabled: true }); } catch { /* older browsers */ }
  updateBadge();
}

// Downloads since an agent started acting in this browser session; the person's earlier downloads are not shown.
async function listDownloads() {
  if (!agentSince) return [];
  const items = await chrome.downloads.search({ startedAfter: new Date(agentSince - 5000).toISOString(), orderBy: ['-startTime'], limit: 20 });
  return items.map((d) => ({
    id: d.id, url: d.finalUrl || d.url, filename: d.filename, state: d.state, bytesReceived: d.bytesReceived,
    totalBytes: d.totalBytes, startTime: d.startTime, error: d.error || '',
  }));
}

// A screenshot of a tab that may be in the background, covered or minimised. Page.captureScreenshot waits for a
// compositor frame such a tab may never produce (it hangs every other time); a screencast makes the renderer deliver
// frames, so its first frame is the screenshot. One at a time per tab.
const shotQueue = new Map();
function screenshotTab(tabId, quality) {
  const run = () => new Promise((resolve, reject) => {
    let done = false;
    const finish = (fn) => {
      if (done) return;
      done = true;
      clearTimeout(timer);
      chrome.debugger.onEvent.removeListener(onEvent);
      fn();
    };
    const onEvent = (src, method, params) => {
      if (src.tabId !== tabId || method !== 'Page.screencastFrame') return;
      chrome.debugger.sendCommand({ tabId }, 'Page.screencastFrameAck', { sessionId: params.sessionId }).catch(() => {});
      finish(() => resolve({ data: params.data }));
    };
    const timer = setTimeout(() => finish(() => reject(new Error('The browser produced no frame for this tab within 4 s (is the window frozen?).'))), 4000);
    chrome.debugger.onEvent.addListener(onEvent);
    chrome.debugger.sendCommand({ tabId }, 'Page.startScreencast', { format: 'jpeg', quality, maxWidth: 4096, maxHeight: 4096, everyNthFrame: 1 })
      .catch((e) => finish(() => reject(e)));
  });
  const prev = shotQueue.get(tabId) || Promise.resolve();
  const next = prev.catch(() => {}).then(run);
  // The caller gets the frame as soon as it is captured; the queue waits for the screencast stop, so the next
  // capture of this tab cannot start while the previous stop is still in flight (a late stop would kill it).
  const settled = next.then(
    (r) => chrome.debugger.sendCommand({ tabId }, 'Page.stopScreencast').catch(() => {}).then(() => r),
    (e) => chrome.debugger.sendCommand({ tabId }, 'Page.stopScreencast').catch(() => {}).then(() => { throw e; })
  );
  shotQueue.set(tabId, settled);
  settled.finally(() => { if (shotQueue.get(tabId) === settled) shotQueue.delete(tabId); }).catch(() => {});
  return next;
}

async function handle(s, m) {
  if (m.id === undefined) return;
  await ready;
  const reply = (ok, payload) => post(s, ok ? { id: m.id, ok: true, result: payload === undefined ? null : payload }
                                            : { id: m.id, ok: false, error: String(payload) });
  try {
    if (!enabled) throw new Error('Argus is switched off in this browser (Argus panel). Ask the person to switch it on.');
    switch (m.op) {
      case 'tabs': {
        const tabs = await chrome.tabs.query({});
        reply(true, tabs.filter((t) => t.id !== undefined).map((t) => ({
          id: t.id, title: t.title || '', url: t.url || t.pendingUrl || '', active: t.active,
          attached: attached.has(t.id), agent: agentTabs.has(t.id),
        })));
        break;
      }
      case 'open': {
        markAgentActive();
        // In the background unless asked: the person keeps their own tab and keeps working.
        const t = await chrome.tabs.create({ url: m.url || 'about:blank', active: m.show === true });
        agentTabs.add(t.id);
        saveAgentTabs();
        await addToArgusGroup(t, s);
        reply(true, { id: t.id, title: t.title || '', url: t.pendingUrl || t.url || m.url || '' });
        break;
      }
      case 'close': {
        await chrome.tabs.remove(m.tabId);
        reply(true);
        break;
      }
      case 'activate': {
        const t = await chrome.tabs.update(m.tabId, { active: true });
        await chrome.windows.update(t.windowId, { focused: true });
        reply(true);
        break;
      }
      case 'cdp': {
        markAgentActive();
        lastUse.set(m.tabId, Date.now());
        await ensureAttached(m.tabId);
        if (/^(Runtime|Log|Network)\.enable$/.test(m.method)) diagTabs.add(m.tabId);
        if (m.method === 'Network.disable') diagTabs.delete(m.tabId);
        const r = await chrome.debugger.sendCommand({ tabId: m.tabId }, m.method, m.params || {});
        reply(true, r === undefined ? {} : r);
        break;
      }
      case 'screenshot': {
        markAgentActive();
        lastUse.set(m.tabId, Date.now());
        await ensureAttached(m.tabId);
        reply(true, await screenshotTab(m.tabId, Math.min(100, Math.max(1, m.quality || 72))));
        break;
      }
      case 'downloads': {
        reply(true, await listDownloads());
        break;
      }
      case 'detach': {
        if (attached.has(m.tabId)) { try { await chrome.debugger.detach({ tabId: m.tabId }); } catch { /* gone */ } }
        attached.delete(m.tabId);
        updateBadge();
        reply(true);
        break;
      }
      default:
        throw new Error('unknown request ' + m.op);
    }
  } catch (e) {
    reply(false, e && e.message ? e.message : e);
  }
}

const FORWARDED = new Set(['Page.javascriptDialogOpening', 'Page.javascriptDialogClosed', 'Page.fileChooserOpened']);

// Diagnostics (console and network problems) for tabs where Argus switched them on. Only what Argus needs is sent:
// no headers, cookies or bodies; successful requests are only remembered locally to name the failed ones.
const diagTabs = new Set();
const requests = new Map(); // `${tabId}:${requestId}` -> { method, url }
const cut = (s, n) => (typeof s === 'string' ? s.slice(0, n) : s);
function diagEvent(tabId, method, p) {
  const key = `${tabId}:${p.requestId}`;
  switch (method) {
    case 'Network.requestWillBeSent':
      if (requests.size > 3000) requests.clear();
      requests.set(key, { method: p.request.method, url: p.request.url });
      return null;
    case 'Network.loadingFinished':
      requests.delete(key);
      return null;
    case 'Network.responseReceived': {
      const r = requests.get(key);
      requests.delete(key);
      if (p.response.status < 400) return null;
      return { requestId: p.requestId, request: { method: r ? r.method : 'GET' }, response: { status: p.response.status, url: p.response.url } };
    }
    case 'Network.loadingFailed': {
      const r = requests.get(key);
      requests.delete(key);
      return { requestId: p.requestId, errorText: p.errorText, canceled: p.canceled, request: r || { method: 'GET', url: '' } };
    }
    case 'Runtime.consoleAPICalled':
      return { type: p.type, args: (p.args || []).slice(0, 5).map((a) => ({ type: a.type, value: cut(a.value, 500), description: cut(a.description, 500) })) };
    case 'Runtime.exceptionThrown': {
      const d = p.exceptionDetails || {};
      return { exceptionDetails: { text: cut(d.text, 300), url: d.url, lineNumber: d.lineNumber, exception: d.exception ? { description: cut(d.exception.description, 800) } : undefined } };
    }
    case 'Log.entryAdded':
      return { entry: { level: p.entry.level, source: p.entry.source, text: cut(p.entry.text, 500), url: p.entry.url } };
    default:
      return null;
  }
}

chrome.debugger.onEvent.addListener((source, method, params) => {
  if (FORWARDED.has(method)) { broadcast({ type: 'event', tabId: source.tabId, method, params }); return; }
  if (!diagTabs.has(source.tabId)) return;
  const trimmed = diagEvent(source.tabId, method, params || {});
  if (trimmed) broadcast({ type: 'event', tabId: source.tabId, method, params: trimmed });
});

chrome.debugger.onDetach.addListener((source, reason) => {
  attached.delete(source.tabId);
  if (reason === 'canceled_by_user') { blocked.add(source.tabId); saveBlocked(); }
  broadcast({ type: 'detached', tabId: source.tabId, reason });
  updateBadge();
});

chrome.tabs.onRemoved.addListener((tabId) => {
  attached.delete(tabId); if (blocked.delete(tabId)) saveBlocked(); lastUse.delete(tabId); diagTabs.delete(tabId);
  if (agentTabs.delete(tabId)) saveAgentTabs();
  updateBadge();
});

function updateBadge() {
  const n = attached.size;
  chrome.action.setBadgeBackgroundColor({ color: !enabled ? '#d92d20' : n ? '#0f9d8a' : '#5b6474' });
  chrome.action.setBadgeText({ text: !enabled ? 'OFF' : n ? String(n) : '' });
  chrome.action.setTitle({ title: !enabled ? 'Argus: switched off'
    : !port ? 'Argus: not set up on this PC'
    : `Argus: ${sessions.size} session(s) connected, ${n} tab(s) under control` });
  toPanels(status());
}

async function stopAll() {
  for (const id of [...attached]) {
    try { await chrome.debugger.detach({ tabId: id }); } catch { /* already gone */ }
    attached.delete(id);
  }
  updateBadge();
}

async function setEnabled(v) {
  enabled = v;
  await chrome.storage.local.set({ enabled: v });
  broadcast({ type: 'status', enabled: v });
  if (!v) await stopAll();
  updateBadge();
}

// Clicking the Argus icon opens the side panel.
chrome.sidePanel.setPanelBehavior({ openPanelOnActionClick: true }).catch(() => {});

// If the bridge is missing or was stopped (Argus updated), try again now and then: an alarm wakes the worker for it.
chrome.alarms.create('argus-bridge', { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener(() => { ready.then(() => { connectBridge(); releaseIdle(); }); });
chrome.runtime.onStartup.addListener(() => { ready.then(connectBridge); });
ready.then(() => { connectBridge(); updateBadge(); });
