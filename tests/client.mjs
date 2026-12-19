// Minimal MCP stdio client used by the end-to-end suite and the benchmarks.
// It talks real JSON-RPC to the real server binary: nothing is mocked.
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const here = path.dirname(fileURLToPath(import.meta.url));
export const EXE = process.env.ARGUS_EXE
  || path.join(here, '..', 'src', 'Argus', 'bin', 'Release', 'net10.0-windows10.0.19041.0', 'argus.exe');

export class McpClient {
  constructor({ env = {}, args = [], stateless = false, elicit = null } = {}) {
    this.stateless = stateless;
    this.elicit = elicit; // (message) => boolean : simulates the human answering an approval prompt
    this.nextId = 1;
    this.pending = new Map();
    this.buf = '';
    this.log = [];
    this.proc = spawn(EXE, args, { env: { ...process.env, ARGUS_TEST_HOOKS: '1', ...env }, stdio: ['pipe', 'pipe', 'pipe'] });
    this.proc.stdout.setEncoding('utf8');
    this.proc.stdout.on('data', (d) => this.#onData(d));
    this.stderr = '';
    this.proc.stderr.setEncoding('utf8');
    this.proc.stderr.on('data', (d) => { this.stderr += d; });
    this.exited = new Promise((r) => this.proc.on('exit', r));
  }

  #onData(chunk) {
    this.buf += chunk;
    let nl;
    while ((nl = this.buf.indexOf('\n')) >= 0) {
      const line = this.buf.slice(0, nl).trim();
      this.buf = this.buf.slice(nl + 1);
      if (!line) continue;
      const msg = JSON.parse(line);
      if (msg.method && msg.id !== undefined) { this.#onServerRequest(msg); continue; }
      const p = this.pending.get(msg.id);
      if (p) { this.pending.delete(msg.id); p({ msg, bytes: Buffer.byteLength(line) }); }
    }
  }

  async #onServerRequest(msg) {
    if (msg.method === 'elicitation/create') {
      const ans = this.elicit ? await this.elicit(msg.params.message) : false;
      this.#write({ jsonrpc: '2.0', id: msg.id, result: McpClient.answer(ans) });
    } else {
      this.#write({ jsonrpc: '2.0', id: msg.id, error: { code: -32601, message: 'not supported' } });
    }
  }

  /** What the simulated person answers: true = accept (Allow ticked), false = decline, an object = sent as is. */
  static answer(ans) {
    if (ans && typeof ans === 'object') return ans;
    return ans ? { action: 'accept', content: { approve: true } } : { action: 'decline' };
  }

  #write(obj) { this.proc.stdin.write(JSON.stringify(obj) + '\n'); }

  request(method, params = {}) {
    const id = this.nextId++;
    if (this.stateless) {
      params = { ...params, _meta: {
        'io.modelcontextprotocol/protocolVersion': '2026-07-28',
        'io.modelcontextprotocol/clientInfo': { name: 'argus-e2e', version: '1.0' },
        'io.modelcontextprotocol/clientCapabilities': this.elicit ? { elicitation: {} } : {},
        ...(params._meta ?? {}),
      } };
    }
    return new Promise((resolve) => {
      this.pending.set(id, resolve);
      this.#write({ jsonrpc: '2.0', id, method, params });
    });
  }

  notify(method, params = {}) { this.#write({ jsonrpc: '2.0', method, params }); }

  async init() {
    if (this.stateless) return (await this.request('server/discover')).msg.result;
    const { msg } = await this.request('initialize', {
      protocolVersion: '2025-11-25',
      capabilities: this.elicit ? { elicitation: {} } : {},
      clientInfo: { name: 'argus-e2e', version: '1.0' },
    });
    this.notify('notifications/initialized');
    return msg.result;
  }

  /** Call a tool. Returns { text, images, isError, ms, bytes, raw }. */
  async call(name, args = {}) {
    const t0 = performance.now();
    let { msg, bytes } = await this.request('tools/call', { name, arguments: args });
    // Stateless protocol: answer multi round-trip input requests (human approval) and retry.
    while (msg.result?.resultType === 'input_required') {
      const responses = {};
      for (const [key, req] of Object.entries(msg.result.inputRequests ?? {})) {
        const ans = this.elicit ? await this.elicit(req.params.message) : false;
        responses[key] = McpClient.answer(ans);
      }
      ({ msg, bytes } = await this.request('tools/call', { name, arguments: args, inputResponses: responses, requestState: msg.result.requestState }));
    }
    const ms = Math.round(performance.now() - t0);
    if (msg.error) return { text: `RPC ERROR ${msg.error.code}: ${msg.error.message}`, images: [], isError: true, ms, bytes, raw: msg };
    const content = msg.result.content ?? [];
    const text = content.filter((c) => c.type === 'text').map((c) => c.text).join('\n');
    const images = content.filter((c) => c.type === 'image');
    const rec = { text, images, isError: !!msg.result.isError, ms, bytes, raw: msg };
    this.log.push({ name, args, ms, bytes, chars: text.length, images: images.length, isError: rec.isError });
    return rec;
  }

  async close() {
    this.proc.stdin.end();
    await Promise.race([this.exited, new Promise((r) => setTimeout(r, 4000))]);
    if (this.proc.exitCode === null) this.proc.kill();
  }
}

/** Rough token estimate: text at 3.6 characters per token; images by Anthropic's visual-token rule (imageTokens). */
export function tokens(rec, tier = 'high') {
  let t = Math.ceil(rec.text.length / 3.6);
  for (const img of rec.images) {
    const b = Buffer.from(img.data, 'base64');
    const dim = imageSize(b, img.mimeType);
    if (dim) t += imageTokens(dim.w, dim.h, tier);
  }
  return t;
}

/**
 * Visual tokens of one image: ceil(w/28) x ceil(h/28), after the image is scaled down (aspect kept) to the largest size
 * within the model tier's long-edge and token limits — high: Claude 4.7 and later (2576 px, 4784 tokens); standard:
 * other models (1568 px, 1568 tokens). https://platform.claude.com/docs/en/build-with-claude/vision#resolution-and-token-cost
 */
export function imageTokens(w, h, tier = 'high') {
  const [maxEdge, maxTokens] = tier === 'standard' ? [1568, 1568] : [2576, 4784];
  const cost = (a, b) => Math.ceil(a / 28) * Math.ceil(b / 28);
  if (Math.max(w, h) <= maxEdge && cost(w, h) <= maxTokens) return cost(w, h);
  // Largest width (height follows the aspect ratio) that fits both limits.
  let lo = 1, hi = w;
  while (lo < hi) {
    const mid = Math.ceil((lo + hi) / 2);
    const mh = Math.round((mid * h) / w);
    if (Math.max(mid, mh) <= maxEdge && cost(mid, mh) <= maxTokens) lo = mid; else hi = mid - 1;
  }
  return cost(lo, Math.round((lo * h) / w));
}

export function imageSize(buf, mime) {
  if (mime === 'image/png') return { w: buf.readUInt32BE(16), h: buf.readUInt32BE(20) };
  // JPEG: walk segments to the SOF marker.
  let i = 2;
  while (i < buf.length) {
    if (buf[i] !== 0xff) { i++; continue; }
    const marker = buf[i + 1];
    if (marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc) {
      return { h: buf.readUInt16BE(i + 5), w: buf.readUInt16BE(i + 7) };
    }
    i += 2 + buf.readUInt16BE(i + 2);
  }
  return null;
}
