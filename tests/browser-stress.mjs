// Stress test for the agent's background tab in the person's browser (through the Argus extension).
//
// Setup: a throwaway Chrome with the extension; the agent opens a tab in the BACKGROUND (never shown); a second,
// maximised browser window then completely covers the first. 30 rounds of click -> type -> screenshot follow.
// The test fails on ANY tool call that errors or takes longer than 5 s, and on ANY activation of the agent's tab
// (the person's view must never be switched by the agent).
//
// Usage: node tests/browser-stress.mjs [rounds]      (the throwaway browser opens windows: leave the PC alone)
import { McpClient, EXE } from './client.mjs';
import { launchWithExtension, serveFixtures, ensureBridge } from './extension-browser.mjs';

const rounds = Number(process.argv[2] ?? 30);
const SLOW_MS = Number(process.env.STRESS_SLOW_MS ?? 1500);
const problems = [];
const site = await serveFixtures();
const undoBridge = ensureBridge(EXE);
const b = await launchWithExtension();
const x = new McpClient({ elicit: () => true, env: { ARGUS_BRIDGE_ONLY: String(await b.bridgePid()) } });
await x.init();

async function timed(label, args) {
  const t0 = performance.now();
  const r = await x.call('browser', args);
  const ms = Math.round(performance.now() - t0);
  if (r.isError) problems.push(`${label}: ERROR after ${ms} ms: ${r.text.split('\n')[0].slice(0, 160)}`);
  else if (ms > SLOW_MS) problems.push(`${label}: took ${ms} ms`);
  return { r, ms };
}

try {
  for (let i = 0; i < 60; i++) {
    if (/connected —/.test((await x.call('status', {})).text)) break;
    await new Promise((r) => setTimeout(r, 300));
  }
  const open = await x.call('browser', { action: 'open', url: site.url('form.html') });
  const tabId = Number((await b.inExtension('chrome.tabs.query({}).then((ts) => String(ts.find((t) => /form\\.html/.test(t.url || t.pendingUrl)).id))')));
  const name = open.text.match(/(d\d+) input\[text\] "Your name"/)?.[1];
  if (!tabId || !name) throw new Error('setup failed: ' + open.text.slice(0, 200));

  // Cover the first window completely with a second maximised one, then watch for activations of the agent's tab.
  await b.inExtension(`(async () => {
    self.__stress = { activated: [], t0: Date.now() };
    chrome.tabs.onActivated.addListener((i) => self.__stress.activated.push({ tab: i.tabId, at: Date.now() - self.__stress.t0 }));
    await chrome.windows.create({ url: 'about:blank', state: 'maximized', focused: true });
    return 'ok';
  })()`);
  await new Promise((r) => setTimeout(r, 1200));
  await b.inExtension('self.__stress.activated.length = 0; "reset"');

  const slowest = { shot: 0, click: 0, type: 0 };
  const shots = [];
  // Phase 2 (second half): the agent's own window is minimised outright, so it has no frames to show at all.
  const firstWindow = Number(await b.inExtension('chrome.tabs.get(' + tabId + ').then((t) => String(t.windowId))'));
  for (let i = 1; i <= rounds; i++) {
    if (i === Math.floor(rounds / 2) + 1) await b.inExtension('chrome.windows.update(' + firstWindow + ', { state: "minimized" }).then(() => "minimised")');
    const c = await timed(`round ${i} click`, { action: 'click', target: 'button:Counter' });
    const t = await timed(`round ${i} type`, { action: 'type', target: name, text: `round ${i}`, clear: true });
    const s = await timed(`round ${i} screenshot`, { action: 'screenshot' });
    shots.push(s.ms);
    slowest.click = Math.max(slowest.click, c.ms); slowest.type = Math.max(slowest.type, t.ms); slowest.shot = Math.max(slowest.shot, s.ms);
    if (!c.r.isError && !/count: \d+/.test(c.r.text)) problems.push(`round ${i}: the click did not change the counter: ${c.r.text.split('\n').slice(0, 2).join(' | ')}`);
  }
  const act = JSON.parse(await b.inExtension('JSON.stringify(self.__stress.activated)'));
  const mine = act.filter((a) => a.tab === tabId);
  if (mine.length) problems.push(`the agent's tab was activated ${mine.length} time(s): ${JSON.stringify(mine.slice(0, 5))}`);
  const sorted = [...shots].sort((p, q) => p - q);
  console.log(`screenshot ms: min ${sorted[0]}, median ${sorted[Math.floor(sorted.length / 2)]}, p90 ${sorted[Math.floor(sorted.length * 0.9)]}, max ${sorted.at(-1)}`);
  console.log(`rounds ${rounds}; slowest click ${slowest.click} ms, type ${slowest.type} ms, screenshot ${slowest.shot} ms; activations of the agent tab: ${mine.length}`);
} catch (e) {
  problems.push('setup/run error: ' + (e.stack ?? e));
} finally {
  await x.close();
  b.stop();
  undoBridge();
  await site.close();
}

if (problems.length) {
  console.log(`FAIL (${problems.length} problem${problems.length === 1 ? '' : 's'}):`);
  for (const p of problems.slice(0, 25)) console.log('  - ' + p);
  process.exit(1);
}
console.log('PASS');
