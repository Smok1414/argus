// The capsule's Stop / Resume buttons, driven with real synthetic clicks on the real screen.
//  A: an agent session that can see its capsule (ARGUS_OVERLAY_CAPTURE=1) clicks Stop → must halt.
//  B: a second process clicks A's Resume with synthetic input → must be ignored (only a physical click resumes).
import { McpClient } from './client.mjs';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const A = new McpClient({ env: { ARGUS_OVERLAY_CAPTURE: '1' } });
const B = new McpClient();
await A.init(); await B.init();

// Where the button sits: bottom-right corner of the primary work area (see Overlay.DrawCapsule).
const st = await A.call('status');
const shot = await A.call('screenshot', { window: 'screen', max_dim: 1920 });
const scale = 1.25; // this machine: 120 DPI
const work = { right: 1920, bottom: 1080 };
const pt = { x: Math.round(work.right - (16 + 6) * scale - 40), y: Math.round(work.bottom - 16 * scale - 21 * scale) };
console.log('aiming at', pt, '| shot', shot.text.split('\n')[0]);

const stop = await A.call('click', { x: pt.x, y: pt.y });
console.log('A click Stop →', stop.text.split('\n')[0]);
const halted = await A.call('status');
console.log('A status →', halted.text.match(/emergency stop: [^\n;]*/)[0]);
const blocked = await A.call('key', { keys: 'f15' });
console.log('A key while halted →', blocked.text.slice(0, 90));

await sleep(300);
const fake = await B.call('click', { x: pt.x, y: pt.y });
console.log('B synthetic click on Resume →', fake.text.split('\n')[0]);
await sleep(300);
const still = await A.call('status');
console.log('A status after fake Resume →', still.text.match(/emergency stop: [^\n;]*/)[0]);

await A.call('__halt_toggle');
const back = await A.call('status');
console.log('A after test-hook resume →', back.text.match(/emergency stop: [^\n;]*/)[0]);
await A.close(); await B.close();
