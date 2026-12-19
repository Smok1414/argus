// Closes windows the test-suite may have left behind (only ones whose titles are unmistakably ours).
// Notepad restores unsaved tabs on next launch, so tabs are closed one by one and their changes discarded.
import { McpClient } from './client.mjs';

// An untitled Notepad is NOT matched: it may be the person's unsaved note. Scenarios close their own Notepad windows.
const OURS = /Привет, ?(Argus|uuuu)|Argus E2E Form|ARGUS-CMD|explorer-test/;
// Approves the "this window is not the agent's" question: cleanup closes windows the test-suite left behind.
const c = new McpClient({ elicit: () => true });
await c.init();
for (let round = 0; round < 12; round++) {
  const list = (await c.call('window', { action: 'list' })).text.split('\n').filter((l) => /^w\d+ /.test(l));
  const mine = list.find((l) => OURS.test(l.replace(/^w\d+ "/, '')));
  if (!mine) break;
  const w = mine.match(/^(w\d+)/)[1];
  console.log('closing', mine);
  if (/Notepad\.exe/i.test(mine)) {
    for (let tab = 0; tab < 8; tab++) {
      const r = await c.call('key', { keys: 'ctrl+w', window: w });
      if (r.isError) break;
      const dont = r.text.match(/(e\d+) button "(?:Не сохранять|Don.t save)"/i)?.[1];
      if (dont) await c.call('click', { target: dont });
      const still = (await c.call('window', { action: 'list' })).text;
      if (!new RegExp(`^${w} `, 'm').test(still)) break;
    }
  } else {
    await c.call('window', { action: 'close', window: w });
  }
}
await c.close();
console.log('cleanup done');
