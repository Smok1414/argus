// Stub of the chrome.* surface the side panel uses, fed with fixed sample data per scenario. Preview only.
'use strict';
(() => {
  const scenario = window.__scenario || 'working';
  const now = Date.now();
  const min = 60 * 1000;
  const A = { name: 'claude-code', color: '#2dd4bf' };
  const B = { name: 'research', color: '#a78bfa' };
  let n = 0;
  const step = (who, minutesAgo, tool, text, result, state = 'ok', ms = 240) => ({
    key: `k${++n}`, at: now - minutesAgo * min, tool, text, result, state, ms: state === 'running' ? undefined : ms,
    agent: who.name, color: who.color, client: 'claude-code',
  });

  const feed = [
    step(B, 52, 'browser', 'browser · open https://arxiv.org/list/cs.HC/new', 'OK opened tab 4 "Human-Computer Interaction — new submissions"', 'ok', 1830),
    step(B, 51.5, 'browser', 'browser · read tab 4', 'OK 214 lines of page text', 'ok', 410),
    step(B, 50.8, 'browser', 'browser · click d31 link "Agents that watch"', 'OK navigated to arxiv.org/abs/2612.01844', 'ok', 960),
    step(A, 14, 'app', 'app · launch Notepad', 'OK Notepad window w3 accepts input', 'ok', 1240),
    step(A, 13.8, 'type', 'type · 46 characters into e4', 'OK typed 46 characters, field verified', 'ok', 2100),
    step(A, 13.6, 'key', 'key · ctrl+s', 'OK window opened "Save As" (w5)', 'ok', 380),
    step(A, 13.4, 'type', 'type · 12 characters into e18 "File name"', 'OK typed 12 characters', 'ok', 520),
    step(A, 13.2, 'click', 'click · e22 button "Save"', 'ERROR: expected window "Notepad" — the dialog "Confirm Save As" is in front', 'failed', 700),
    step(A, 12.9, 'element', 'element · invoke e41 button "Yes"', 'OK dialog closed; focus back in w3', 'ok', 310),
    step(A, 2.2, 'see', 'see · w3 tree', 'OK 38 elements', 'ok', 140),
    step(A, 1.6, 'shell', 'shell · git status --short', 'waiting for your approval in Claude Code', 'failed', 0),
    step(A, 0.2, 'wait', 'wait · until change in w3', '', 'running'),
  ];

  const base = { type: 'snapshot', bridge: true, enabled: true, problem: '', attached: [11, 14],
    sessions: [{ name: A.name, color: A.color, client: 'claude-code', halted: false }, { name: B.name, color: B.color, client: 'claude-code', halted: false }],
    feed };
  const S = {
    working: { ...base, feed: feed.filter((x) => !/approval/.test(x.result)) },
    attention: base,
    stopped: { ...base, sessions: base.sessions.map((s) => ({ ...s, halted: true })), feed: feed.map((x) => x.state === 'running' ? { ...x, state: 'failed', result: 'HALTED by the person', ms: 4200 } : x) },
    empty: { ...base, feed: [] },
    none: { ...base, sessions: [], feed: [] },
    setup: { ...base, bridge: false, sessions: [], feed: [], problem: 'Specified native messaging host not found.' },
    off: { ...base, enabled: false, sessions: [], feed: [] },
  };
  const snap = S[scenario] || S.working;

  const listeners = [];
  const port = {
    onMessage: { addListener: (f) => listeners.push(f) },
    onDisconnect: { addListener: () => {} },
    postMessage: (m) => console.log('[panel → extension]', m),
  };
  window.chrome = {
    runtime: { connect: () => { setTimeout(() => listeners.forEach((f) => f(JSON.parse(JSON.stringify(snap)))), 250); return port; },
      getManifest: () => ({ version: '1.0.0' }), lastError: undefined },
    extension: { isAllowedFileSchemeAccess: (cb) => cb(true) },
  };
})();
