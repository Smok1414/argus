// Quick manual probe: node tests/smoke.mjs <tool> '<json args>' [more tool/args pairs…]
import { McpClient, tokens } from './client.mjs';
import fs from 'node:fs';

const c = new McpClient();
const init = await c.init();
const argv = process.argv.slice(2);
if (argv.length === 0) {
  console.log(JSON.stringify(init, null, 1).slice(0, 1500));
  const { msg, bytes } = await c.request('tools/list');
  console.log(`tools: ${msg.result.tools.map((t) => t.name).join(', ')}  (tools/list = ${bytes} bytes ≈ ${Math.ceil(bytes / 3.6)} tokens)`);
}
for (let i = 0; i < argv.length; i += 2) {
  const r = await c.call(argv[i], argv[i + 1] ? JSON.parse(argv[i + 1]) : {});
  console.log(`\n── ${argv[i]} ${argv[i + 1] ?? ''} → ${r.ms} ms, ~${tokens(r)} tok${r.isError ? ' [ERROR]' : ''}`);
  console.log(r.text);
  r.images.forEach((img, k) => {
    const f = `tests/out/smoke-${i / 2}-${k}.${img.mimeType === 'image/png' ? 'png' : 'jpg'}`;
    fs.mkdirSync('tests/out', { recursive: true });
    fs.writeFileSync(f, Buffer.from(img.data, 'base64'));
    console.log(`[image saved ${f}, ${Math.round(img.data.length * 0.75 / 1024)} KB]`);
  });
}
await c.close();
if (c.stderr.includes('ERR')) console.log('\nSTDERR:\n' + c.stderr);
