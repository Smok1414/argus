// Measures typing fidelity: node tests/typing-probe.mjs <window> <method[:delay],...> [repeats] [text]
import { McpClient } from './client.mjs';

const [win = 'notepad', variants = 'auto', repeats = '2', custom] = process.argv.slice(2);
const text = custom ?? 'Привет, Argus! Hello 123 ёЇ @# The quick brown fox jumps over the lazy dog 0123456789 C:\\Users\\x\\file_name-v2.txt (ok) [x] {y} <z> a=b&c=d 100% ~ 😀 end';
const c = new McpClient();
await c.init();
for (const v of variants.split(',')) {
  const [method, delay] = v.split(':');
  for (let i = 0; i < Number(repeats); i++) {
    const args = { text, window: win, clear: true, observe: 'none', method };
    if (delay) args.delay_ms = Number(delay);
    const r = await c.call('type', args);
    const ok = r.text.includes('✓verified');
    console.log(`${v} → ${r.ms} ms ${ok ? 'OK' : 'FAIL'}\n   ${r.text.replace(/\n/g, '\n   ').slice(0, 420)}`);
  }
}
await c.close();
