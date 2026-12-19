// Aggregate private benchmark traces without copying window titles or other payload contents.
import fs from 'node:fs'; import path from 'node:path';
const paths=process.argv.slice(2); if(paths.length!==3) throw Error('Usage: node tests/links-aggregate.mjs <1.5.1 metrics.json> <original metrics.json> <new metrics.json>');
const names=['1.5.1','original','new'];
const results=paths.map((p,i)=>{
  const m=JSON.parse(fs.readFileSync(p,'utf8')); const phases={};
  for(const c of m.calls) { const s=phases[c.phase]??={calls:0,tool_call_elapsed_ms:0,request_payload_bytes:0,response_payload_bytes:0}; s.calls++; s.tool_call_elapsed_ms+=c.elapsed_ms; s.request_payload_bytes+=Buffer.byteLength(c.request); s.response_payload_bytes+=Buffer.byteLength(JSON.stringify(c.response)); }
  for(const p of Object.values(phases)) { p.tool_call_elapsed_ms=Math.round(p.tool_call_elapsed_ms); p.request_tokens_estimate_bytes_div_4=Math.ceil(p.request_payload_bytes/4); p.response_tokens_estimate_bytes_div_4=Math.ceil(p.response_payload_bytes/4); }
  return {variant:names[i],phases,verified_store_writes:m.store.writes};
});
const out={description:'Single serial run per build, identical 30-row fixture. Baseline parses browser.read, uses one batch of UIA set_value/invoke/see per lookup and batch for each needed save. New uses preview/apply. Both rerun and verify independent on-disk state.',limitations:'Times are sums of tool-call durations per phase, excluding initialization, cleanup, and local processing. Approval latency is included in the enclosing call; approval messages are absent from payload estimates. Request payload is JSON {name,arguments}; response is the final JSON-RPC response captured by client. Tokens are rough UTF-8 bytes divided by four, not tokenizer counts or full protocol traffic. Setup and partial-snapshot phase are separated; elapsed timings are single samples, not distributions.',results};
const dest=path.join(path.dirname(paths[2]),'results.json'); fs.writeFileSync(dest,JSON.stringify(out,null,2)); console.log(dest);
