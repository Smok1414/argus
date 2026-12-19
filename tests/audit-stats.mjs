// Summarise the audit journal for one client: node tests/audit-stats.mjs [client] [yyyy-mm-dd]
// Shows what a real agent actually did with the server: tool mix, failure reasons, timings.
import fs from 'node:fs';
import path from 'node:path';

const client = process.argv[2] ?? 'opencode';
const day = process.argv[3] ?? new Date().toLocaleDateString('sv');
const file = path.join(process.env.LOCALAPPDATA, 'Argus', 'audit', `${day}.jsonl`);
const rows = fs.readFileSync(file, 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter((r) => r.client === client);
if (rows.length === 0) { console.log(`no calls from ${client} on ${day}`); process.exit(0); }

const byTool = {};
for (const r of rows) {
  const t = (byTool[r.tool] ??= { n: 0, fail: 0, ms: [] });
  t.n++; if (!r.ok) t.fail++; t.ms.push(r.ms);
}
const med = (a) => [...a].sort((x, y) => x - y)[Math.floor(a.length / 2)];
console.log(`${rows.length} calls from ${client}, ${rows[0].ts.slice(11, 19)} … ${rows.at(-1).ts.slice(11, 19)}, ${rows.filter((r) => !r.ok).length} failed`);
for (const [tool, t] of Object.entries(byTool).sort((a, b) => b[1].n - a[1].n))
  console.log(`  ${tool.padEnd(11)} ${String(t.n).padStart(4)} calls  ${String(t.fail).padStart(3)} failed  median ${med(t.ms)} ms`);

const reasons = {};
for (const r of rows.filter((x) => !x.ok)) {
  const key = r.result.replace(/^ERROR: /, '').replace(/"[^"]*"/g, '"…"').replace(/\b[ewt]\d+\b/g, 'eN').replace(/\d+/g, 'N').slice(0, 90);
  (reasons[key] ??= []).push(r);
}
console.log('\nfailure reasons:');
for (const [k, list] of Object.entries(reasons).sort((a, b) => b[1].length - a[1].length).slice(0, 25))
  console.log(`  ${String(list.length).padStart(3)}×  [${list[0].tool}] ${k}\n        e.g. args ${JSON.stringify(list[0].args).slice(0, 170)}`);
