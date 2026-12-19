// Real MCP comparison on isolated identical HTML/WinForms fixtures. No simulator or hooks drive UI.
// Run serially: node tests/links-benchmark.mjs <new|legacy> [absolute-argus-exe]
import assert from 'node:assert/strict';
import fs from 'node:fs'; import os from 'node:os'; import path from 'node:path'; import http from 'node:http';
import { randomUUID } from 'node:crypto'; import { fileURLToPath } from 'node:url';
const here = path.dirname(fileURLToPath(import.meta.url));
const mode = process.argv[2]; assert.ok(['new', 'legacy'].includes(mode));
if (process.argv[3]) process.env.ARGUS_EXE = path.resolve(process.argv[3]);
const { McpClient } = await import('./client.mjs');
const exe = path.join(here, 'links-fixture/Safe/bin/Release/net10.0-windows/LinksSafeFixture.exe');
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'argus-links-benchmark-'));
const store = path.join(work, 'store.json'); const config = path.join(work, 'config.json');
const source = Array.from({length:30}, (_, i) => ({key:`K${String(i+1).padStart(2,'0')}`, value:`value ${String(i+1).padStart(2,'0')}`}));
const records = source.flatMap((r,i) => i < 18 ? [{id:`r${i}`,key:r.key,revision:'1',fields:{value:r.value}}] : i < 25 ? [] : i < 28 ? [{id:`r${i}`,key:r.key,revision:'1',fields:{value:'old'}}] : [0,1].map(n=>({id:`r${i}-${n}`,key:r.key,revision:'1',fields:{value:'conflict'}})));
fs.writeFileSync(store, JSON.stringify({instance_id:randomUUID(), records, receipts:{}, writes:0, compare_attempts:0}));
fs.writeFileSync(config, JSON.stringify({links:{write_apps:[exe]}, browser:{profile:path.join(work,'profile'),extension:false},audit:{enabled:false},recording:{enabled:false},overlay:{enabled:false}}));
const html = `<!doctype html><title>Links mixed source</title><table id="records"><thead><tr><th>Key</th><th>Value</th></tr></thead><tbody>${source.map(r=>`<tr><td>${r.key}</td><td>${r.value}</td></tr>`).join('')}</tbody></table>`;
const server = http.createServer((req,res)=>{res.writeHead(200,{'content-type':'text/html; charset=utf-8'});res.end(html)});
await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
const c = new McpClient({args:['--config',config], env:{LOCALAPPDATA:path.join(work,'local'),APPDATA:path.join(work,'roaming')},elicit:()=>true});
const calls = []; let phase='setup'; let w,tab;
async function call(name,args) { const start=performance.now(); const r=await c.call(name,args); calls.push({phase,name,args,elapsed_ms:performance.now()-start,request:JSON.stringify({name,arguments:args}),response:r.raw}); if(r.isError) throw Error(`${name}: ${r.text}`); return r; }
const data=()=>JSON.parse(fs.readFileSync(store,'utf8'));
const winRef=r=>(r.text.match(/window (w\d+)/)??r.text.match(/\b(w\d+) "/))?.[1];
async function assertFinal() { const d=data(); assert.equal(d.writes,10); for (let i=0;i<28;i++) assert.equal(d.records.find(r=>r.key===source[i].key)?.fields.value,source[i].value); for(let i=28;i<30;i++) assert.equal(d.records.filter(r=>r.key===source[i].key).length,2); }
try {
  await c.init();
  w=winRef(await call('app',{action:'launch',name:exe,args:`"${store}"`,wait_ms:10000})); assert.ok(w);
  const open=await call('browser',{in:'agent',action:'open',url:`http://127.0.0.1:${server.address().port}/`}); tab=open.text.match(/\(tab (\d+),/)?.[1]; assert.ok(tab);
  phase='execution'; const started=performance.now();
  if(mode==='new') {
    const args={source:{in:'agent',tab,table:'records',key:'Key'},target:{window:w},fields:{Value:'value'}};
    const preview=JSON.parse((await call('window',{action:'links_preview',...args})).text);
    assert.deepEqual(preview.counts,{unchanged:18,create:7,update:3,unknown:0,conflict:2});
    const applied=JSON.parse((await call('window',{action:'links_apply',plan_id:preview.plan_id})).text); assert.equal(applied.verified,10); assert.equal(applied.conflict,2);
    await assertFinal(); phase='repeat';
    const second=JSON.parse((await call('window',{action:'links_preview',...args})).text); assert.equal(second.counts.unchanged,28); assert.equal(second.counts.conflict,2);
    await call('window',{action:'links_apply',plan_id:second.plan_id}); assert.equal(data().writes,10);
    phase='partial'; const partial=data(); partial.partial=true; fs.writeFileSync(store,JSON.stringify(partial));
    const incomplete=JSON.parse((await call('window',{action:'links_preview',...args})).text); assert.equal(incomplete.counts.unknown,30); assert.equal(data().writes,10);
  } else {
    // Source data must be actually read through the MCP browser, then compared against observed UI.
    const read=await call('browser',{in:'agent',action:'read',tab,max:20000});
    const parsed = read.text.split(/\r?\n/).map(line=>line.split('\t')).filter(parts=>parts.length===2 && /^K\d+$/.test(parts[0])).map(([key,value])=>({key,value}));
    assert.equal(parsed.length,30, 'browser.read must supply all 30 source rows');
    async function pass() {
      for(const row of parsed) for (;;) { try {
        const lookup=await call('batch',{observe:'none',steps:[{tool:'element',args:{action:'set_value',target:'#key',window:w,value:row.key}},{tool:'element',args:{action:'invoke',target:'#load',window:w}},{tool:'see',args:{window:w}}]});
        const count=Number(lookup.text.match(/Matches (\d+)/)?.[1]); assert.ok(Number.isInteger(count),lookup.text);
        if(count>1) break;
        const value=(lookup.text.match(/edit "Value" ="([^"]*)"/)??[])[1] ?? '';
        if(count===1 && value===row.value) break;
        await call('batch',{steps:[{tool:'element',args:{action:'set_value',target:'#value',window:w,value:row.value}},{tool:'element',args:{action:'invoke',target:'#save',window:w}}]});
        break;
      } catch (error) {
        if (!/user moved the mouse or pressed a key/.test(String(error))) throw error;
        const priorPhase=phase; phase='recovery'; await call('see',{window:w}); phase=priorPhase;
        // Re-read the key and value after takeover; a completed save must never be blindly repeated.
      }
      }
    }
    await pass(); await assertFinal(); phase='repeat'; await pass(); assert.equal(data().writes,10);
  }
  console.log(`PASS ${mode}; execution+repeat ${(performance.now()-started).toFixed(0)} ms; evidence ${work}`);
} finally {
  phase='cleanup'; if(tab) await c.call('browser',{in:'agent',action:'close',tab}).catch(()=>{}); if(w) await c.call('window',{action:'close',window:w}).catch(()=>{}); await c.close(); server.close();
  const metrics={mode,exe:process.env.ARGUS_EXE??'default',token_estimate:'JSON UTF-8 bytes / 4; approximation, not tokenizer usage',calls:calls.map(x=>({...x,request_tokens_estimate:Math.ceil(Buffer.byteLength(x.request)/4),response_tokens_estimate:Math.ceil(Buffer.byteLength(JSON.stringify(x.response))/4)})),store:data()};
  fs.writeFileSync(path.join(work,'metrics.json'),JSON.stringify(metrics,null,2)); console.log(`Evidence: ${path.join(work,'metrics.json')}`);
}
