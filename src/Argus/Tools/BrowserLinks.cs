using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Argus.Core;
using Argus.Mcp;
using Argus.Safety;

namespace Argus.Tools;

internal static partial class BrowserTools
{
    internal static LinkSourceSnapshot ReadLinkTable(ToolCtx c, JsonElement source, IEnumerable<string> requestedHeaders)
    {
        static string Get(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()! : throw new ToolError("Invalid Links source.");
        var where = Get(source, "in"); if (where is not ("agent" or "yours")) throw new ToolError("Links requires an explicit browser.");
        var selector = Get(source, "tab"); var table = Get(source, "table"); var key = Get(source, "key");
        if (table.Length > 256 || key.Length > 256) throw new ToolError("Invalid Links source scope.");
        c.Desk.Guard.EnsureRunning(); c.Ct.ThrowIfCancellationRequested();
        var args = JsonSerializer.SerializeToElement(new { @in = where, action = "read", tab = selector });
        var proxy = new ToolCtx { Server = c.Server, Desk = c.Desk, Tool = c.Tool, Args = args, Ct = c.Ct };
        var backend = Backend(proxy, Host(c.Desk)); var (info, tab) = backend.Tab(selector); CheckSite(c.Desk, info.Url);
        using var gate = BrowserCallLock.Acquire(tab, c.Ct);
        var selected = requestedHeaders.Append(key).Distinct(StringComparer.Ordinal).ToArray();
        if (selected.Length > 129 || selected.Any(x => string.IsNullOrEmpty(x) || x.Length > 256)) throw new ToolError("Invalid Links source headers.");
        var argument = JsonSerializer.Serialize(new { id = table, key, rules = c.Desk.Cfg.Browser.DenySites, selected });
        var script = """
            ((args) => {
              const {id,key,rules,selected}=args;
              const wild=(p,v)=>new RegExp('^'+p.split('*').map(x=>x.split('?').map(y=>y.replace(/[.*+?^${}()|[\]\\]/g,'\\$&')).join('.')).join('.*')+'$','i').test(v);
              const u=new URL(location.href), bare=u.hostname+u.pathname+u.search;
              if(rules.some(p=>wild(p,p.includes('/')?bare:u.hostname)))return JSON.stringify({error:'policy'});
              const all=document.querySelectorAll('#'+CSS.escape(id));
              if(all.length!==1||all[0].tagName!=='TABLE')return JSON.stringify({error:'table'});
              const t = all[0];
              const unhidden = e => {
                let depth = 0;
                for (let a = e; a; a = a.parentElement) {
                  if (++depth > 128) return false;
                  const s = getComputedStyle(a);
                  if (a.hidden || a.getAttribute('aria-hidden') === 'true' || s.display === 'none' ||
                      s.visibility !== 'visible' || +s.opacity === 0 || s.contentVisibility === 'hidden') return false;
                }
                return true;
              };
              const visible = e => {
                const r = e.getBoundingClientRect();
                return r.width > 0 && r.height > 0 && unhidden(e);
              };
              const descendants=t.querySelectorAll('*');
              if (descendants.length > 10000 || !visible(t) ||
                  t.querySelector('table,iframe,frame,input,textarea,select,[contenteditable]') ||
                  [...descendants].some(e => !unhidden(e))) return JSON.stringify({error:'unsupported'});
              const trs = [...t.rows];
              if (trs.length < 1 || trs.length > 501 || trs.some(r => !visible(r))) return JSON.stringify({error:'rows'});
              const head = [...trs[0].cells];
              if (!head.length || head.length > 128 ||
                  head.some(x => x.tagName !== 'TH' || x.colSpan !== 1 || x.rowSpan !== 1 || !visible(x))) return JSON.stringify({error:'headers'});
              const text=e=>e.innerText.trim(), headers=head.map(text);
              if(headers.some(x=>!x||x.length>256)||new Set(headers).size!==headers.length||selected.some(x=>!headers.includes(x)))return JSON.stringify({error:'headers'});
              const rows=[];let size=0;
              for (const tr of trs.slice(1)) {
                const cells = [...tr.cells];
                if (cells.length !== headers.length || cells.some(x => x.colSpan !== 1 || x.rowSpan !== 1 || !visible(x)))
                  return JSON.stringify({error:'cells'});
                const row = Object.create(null);
                for (let i = 0; i < cells.length; i++) {
                  if (!selected.includes(headers[i])) continue;
                  const value = text(cells[i]);
                  size += value.length;
                  if (value.length > 65536 || size > 500000) return JSON.stringify({error:'size'});
                  row[headers[i]] = value;
                }
                rows.push(row);
              }
              const count=t.getAttribute('aria-rowcount');if(count!==null&&(!/^\d+$/.test(count)||+count!==trs.length))return JSON.stringify({error:'partial'});
              const documentToken=globalThis.__argusLinksDocumentToken ||= Array.from(crypto.getRandomValues(new Uint8Array(16)),x=>x.toString(16).padStart(2,'0')).join('');
              return JSON.stringify({url:location.href,documentToken,rows});
            })(
            """ + argument + ")";
        using var doc = JsonDocument.Parse(tab.EvalString(script, 5000)); var root = doc.RootElement;
        if(root.TryGetProperty("error",out _))throw new ToolError("Links source table is unavailable, incomplete, unsupported, or denied by policy.");
        var url=root.GetProperty("url").GetString() ?? ""; CheckLanded(c.Desk,url);
        var rows=JsonSerializer.Deserialize<List<Dictionary<string,string>>>(root.GetProperty("rows").GetRawText()) ?? throw new ToolError("Invalid Links source response.");
        foreach(var row in rows)if(!row.TryGetValue(key,out var value)||string.IsNullOrWhiteSpace(value))throw new ToolError("Links source contains an empty key.");
        string identity=where+"\n"+info.Id+"\n"+url+"\n"+table+"\n"+root.GetProperty("documentToken").GetString();
        string hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity+"\n"+root.GetProperty("rows").GetRawText())));
        return new(identity,hash,rows);
    }
}
