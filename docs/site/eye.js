/* The eye of Argus. One set of 12,000 letters takes three shapes: the iris of a
   single eye, a wall of tokens drawn to scale, and the hundred-eyed tail of a peacock.
   Everything is a function of the uniforms, so WebGPU and WebGL2 draw the same picture. */
(function () {
  'use strict';
  const N = 12000, EYES = 101, SLOT = 89;            // SLOT: the tail eye that the big eye becomes
  const ROWS = [9, 13, 16, 18, 21, 23];

  let seed = 7;
  const rnd = () => { seed = (seed * 16807) % 2147483647; return seed / 2147483647; };

  /* ---------- Geometry ---------- */
  function tail() {
    const eyes = [];
    ROWS.forEach((n, k) => {
      const rad = 0.36 + k * 0.128;
      for (let i = 0; i < n; i++) eyes.push([rad, 0.16 + (Math.PI - 0.32) * (i + 0.5) / n, 0.026 + k * 0.0036, rnd()]);
    });
    return eyes;                                      // exactly 100
  }

  // per letter: iris (r, angle, char, line) | tail (radius, angle, turn, size) | (random, tail colour, flipped, 0)
  function letters(lines) {
    const f = new Float32Array(N * 12), eyes = tail();
    const text = lines.length ? lines : ['e1 window "Argus"'];
    let i = 0, ln = 0;
    const W = 0.0108, H = 0.0195;
    const fibre = (r0, r1, a, v) => {
      const count = Math.floor((r1 - r0) / W), flip = Math.cos(a) < 0;
      let s = '';
      while (s.length < count) s += text[ln++ % text.length] + '  ';
      for (let c = 0; c < count && i < N; c++, i++) {
        const ch = s.charCodeAt(flip ? count - 1 - c : c);
        f.set([r0 + (c + 0.5) * W, a, ch > 31 && ch < 127 ? ch : 63, v], i * 12);
        f[i * 12 + 10] = flip ? 1 : 0;
      }
    };
    const inner = Math.floor(2 * Math.PI * 0.37 / H);
    for (let k = 0; k < inner; k++) fibre(0.365 + rnd() * 0.02, 0.975, 2 * Math.PI * k / inner, rnd());
    for (let k = 0; k < inner; k++) fibre(0.68 + rnd() * 0.05, 0.975, 2 * Math.PI * (k + 0.5) / inner, rnd());
    while (i < N) fibre(0.37, 0.42 + rnd() * 0.12, rnd() * 2 * Math.PI, rnd());

    // tail: a shaft of text for every eye, and a ring of barbs around it
    const order = Array.from({ length: N }, (_, k) => k);
    for (let k = N - 1; k > 0; k--) { const j = Math.floor(rnd() * (k + 1)); [order[k], order[j]] = [order[j], order[k]]; }
    order.forEach((g, k) => {
      const e = eyes[k % 100], o = g * 12, q = Math.floor(k / 100), per = N / 100;
      if (q < per * 0.42) {                           // shaft
        const u = q / (per * 0.42);
        f.set([0.05 + (e[0] - e[2] - 0.05) * u, e[1] + (rnd() - 0.5) * 0.004, 0, 0.0125], o + 4); f[o + 9] = 0;
      } else {                                        // barbs
        const c = q - Math.ceil(per * 0.42), ring = c < 31 ? 0 : 1, m = ring ? per - Math.ceil(per * 0.42) - 31 : 31;
        const b = -2 * Math.PI * (ring ? c - 31 : c) / m, d = e[2] * (ring ? 1.5 : 1.2);      // two rings of text around the eye
        const x = e[0] + Math.cos(b) * d, y = Math.sin(b) * d;
        f.set([Math.hypot(x, y), e[1] + Math.atan2(y, x), b, 0.0085 + e[2] * 0.03], o + 4); f[o + 9] = ring ? 3 : 2;
      }
      f[o + 8] = rnd();
    });
    const d = new Float32Array(EYES * 4);
    d.set([0, 0, 0, 0.5]);
    eyes.forEach((e, k) => d.set(e, (k + 1) * 4));
    return { glyphs: f, discs: d };
  }

  // 16 x 6 characters, code 32..127; 127 is a solid square, a "pixel"
  function atlas(scale) {
    const c = document.createElement('canvas'), cw = 64 * scale, ch = 96 * scale;
    c.width = 16 * cw; c.height = 6 * ch;
    const x = c.getContext('2d', { willReadFrequently: true });
    x.fillStyle = '#fff'; x.textAlign = 'center'; x.textBaseline = 'middle';
    x.font = '700 ' + 84 * scale + 'px Recursive, Consolas, monospace';
    for (let k = 32; k < 127; k++) x.fillText(String.fromCharCode(k), ((k - 32) % 16 + 0.5) * cw, (Math.floor((k - 32) / 16) + 0.52) * ch, cw * 0.94);
    x.fillRect(15 * cw + cw * 0.1, 5 * ch + ch * 0.1, cw * 0.8, ch * 0.8);
    return c;
  }

  /* ---------- WGSL ---------- */
  const WGSL = `
struct U { v: array<vec4f, 12> }
@group(0) @binding(0) var<uniform> u: U;
@group(0) @binding(1) var<storage, read> G: array<vec4f>;
@group(0) @binding(2) var<storage, read> D: array<vec4f>;
@group(0) @binding(3) var T: texture_2d<f32>;
@group(0) @binding(4) var S: sampler;
struct P { p: vec2f, a: f32, s: f32, c: vec4f, g: f32 }
struct V { @builtin(position) pos: vec4f, @location(0) uv: vec2f, @location(1) col: vec4f, @location(2) @interpolate(flat) m: vec4f }
fn lid(x: f32, open: f32) -> vec2f { return vec2f(max(0.0, open * 1.2 * (1.0 - x * x * 0.26)), 0.24 * (1.0 - x * x) * (1.0 - open)); }
fn iris(i: u32) -> P {
  let a = G[i*3u]; let c = G[i*3u+2u]; let R = u.v[1].z; let gz = u.v[2].xy; let pu = u.v[2].z; let t = u.v[0].w;
  let r = pu + 0.004 + (a.x - 0.36) * (0.965 - pu) / 0.62;
  let th = a.y + sin(t * 0.7 + a.x * 8.0 + a.w * 20.0) * 0.005;
  var q = vec2f(cos(th), sin(th)) * r + gz * 0.075 * (1.0 - r);
  let l = lid(q.x, u.v[1].w); q.y = clamp(q.y, -l.x, l.x) + l.y;
  let k = a.x + (a.w - 0.5) * 0.15;
  var col = mix(vec3f(1.0, 0.70, 0.26), vec3f(0.10, 0.90, 0.76), smoothstep(0.42, 0.55, k));
  col = mix(col, vec3f(0.24, 0.52, 1.0), smoothstep(0.68, 0.86, k));
  col = mix(col, vec3f(0.42, 0.30, 0.95), smoothstep(0.90, 1.0, k));
  let w = fract(a.w * 7.3 + t * 0.05);
  col = col * (0.50 + 0.62 * a.w) + vec3f(0.35) * (1.0 - smoothstep(0.0, 0.03, abs(w - a.x)));
  return P(u.v[1].xy + gz * R * 0.09 + q * R, th + c.z * 3.14159, R * 0.0205 * (0.85 + 0.3 * r), vec4f(col, 1.0), a.z);
}
fn wall(i: u32) -> P {
  let n = f32(i); let e = ${N}.0 - 1.0 - n; let cell = u.v[4].zw; let rn = G[i*3u+2u].x;
  if (e < u.v[5].z) {
    let co = u.v[6].z; let p = u.v[6].xy + (vec2f((ceil(u.v[5].z) - 1.0 - e) % co, floor((ceil(u.v[5].z) - 1.0 - e) / co)) + 0.5) * cell;
    return P(p, 0.0, cell.y * 1.12, vec4f(mix(vec3f(0.10, 0.95, 0.80), vec3f(1.0, 0.76, 0.32), rn * rn), smoothstep(0.0, 30.0, u.v[5].z - e)), G[i*3u].z);
  }
  let co = u.v[5].x; let on = smoothstep(0.0, 60.0, u.v[5].y - n);
  let p = u.v[4].xy + (vec2f(n % co, floor(n / co)) + 0.5) * cell;
  let sh = 0.5 + 0.5 * sin(p.x * 0.011 + p.y * 0.017 - u.v[0].w * 0.9);
  return P(p, 0.0, cell.y * 1.02, vec4f(mix(vec3f(0.25, 0.29, 0.50), vec3f(0.47, 0.52, 0.80), rn * 0.6 + sh * 0.4), on), 127.0);
}
fn tail(i: u32) -> P {
  let b = G[i*3u+1u]; let c = G[i*3u+2u]; let F = u.v[7].z; let t = u.v[0].w;
  let a = 1.5708 + (b.y - 1.5708) * u.v[7].w + sin(t * 0.8 + b.y * 3.0) * 0.012 * b.x;
  var col = vec3f(0.03, 0.42, 0.38);
  if (c.y > 2.5) { col = vec3f(0.12, 0.28, 0.88); } else if (c.y > 1.5) { col = vec3f(0.76, 0.42, 0.06); } else if (c.y > 0.5) { col = vec3f(0.0, 0.58, 0.50); }
  var tu = -a + select(0.0, 3.14159, cos(a) < 0.0); if (c.y > 0.5) { tu = 1.5708 - a - b.z; }
  return P(u.v[7].xy + vec2f(cos(a), -sin(a)) * b.x * F, tu, b.w * F * 1.35, vec4f(col, 1.0), G[i*3u].z);
}
fn shape(id: f32, i: u32) -> P { if (id < 0.5) { return iris(i); } if (id < 1.5) { return wall(i); } return tail(i); }
@vertex fn vs(@builtin(vertex_index) vi: u32, @builtin(instance_index) i: u32) -> V {
  let rn = G[i*3u+2u].x; let q = vec2f(f32(vi & 1u) - 0.5, f32(vi >> 1u) - 0.5);
  let e = smoothstep(0.0, 1.0, clamp(u.v[8].z * 1.5 - rn * 0.5, 0.0, 1.0));
  var o = shape(u.v[8].x, i);
  if (e > 0.0 && u.v[8].x != u.v[8].y) {
    let b = shape(u.v[8].y, i); let d = b.p - o.p; let far = min(1.0, 900.0 / max(1.0, length(d)));
    let arc = vec2f(-d.y, d.x) * far * sin(3.14159 * e) * (rn - 0.5) * 0.7;
    o = P(mix(o.p, b.p, e) + arc, mix(o.a, b.a, e), mix(o.s, b.s, e), mix(o.c, b.c, e), select(o.g, b.g, e > 0.5));
  }
  let md = o.p - u.v[3].xy; let L = (1.0 - smoothstep(0.0, u.v[3].z, length(md))) * u.v[3].w;
  o.p += md * 0.5 * L; o.s *= 1.0 + 1.15 * L; o.c = vec4f(mix(o.c.rgb, o.c.rgb * 1.25 + 0.12, L), o.c.a);
  let k = vec2f(q.x * o.s * 0.62, q.y * o.s) * step(0.01, o.c.a); let cs = cos(o.a); let sn = sin(o.a);
  let p = o.p + vec2f(k.x * cs - k.y * sn, k.x * sn + k.y * cs);
  let g = o.g - 32.0; var r: V;
  r.pos = vec4f(p.x / u.v[0].x * 2.0 - 1.0, 1.0 - p.y / u.v[0].y * 2.0, 0.0, 1.0);
  r.uv = (vec2f(g % 16.0, floor(g / 16.0)) + q * 0.96 + 0.5) / vec2f(16.0, 6.0); r.col = o.c; r.m = vec4f(0.0);
  return r;
}
@fragment fn fs(v: V) -> @location(0) vec4f { let a = textureSample(T, S, v.uv).a * v.col.a; return vec4f(v.col.rgb * a, a); }

@vertex fn vsDisc(@builtin(vertex_index) vi: u32, @builtin(instance_index) i: u32) -> V {
  let q = vec2f(f32(vi & 1u) * 2.0 - 1.0, f32(vi >> 1u) * 2.0 - 1.0) * 1.12; let d = D[i]; var c: vec2f; var R: f32; var tu = 0.0; var on = 1.0;
  if (i == 0u) { c = u.v[1].xy + u.v[2].xy * u.v[1].z * 0.09; R = u.v[1].z; }
  else {
    let a = 1.5708 + (d.y - 1.5708) * u.v[7].w + sin(u.v[0].w * 0.8 + d.y * 3.0) * 0.012 * d.x;
    c = u.v[7].xy + vec2f(cos(a), -sin(a)) * d.x * u.v[7].z; on = smoothstep(d.w * 0.6, d.w * 0.6 + 0.4, u.v[2].w); R = d.z * u.v[7].z * on;
    if (i == ${SLOT}u) { R = 0.0; }
  }
  let p = c + q * R; var r: V;
  r.pos = vec4f(p.x / u.v[0].x * 2.0 - 1.0, 1.0 - p.y / u.v[0].y * 2.0, 0.0, 1.0);
  let to = u.v[3].xy - c; let gz = to / max(length(to), 1.0) * min(1.0, length(to) / 240.0);
  r.uv = q; r.col = vec4f(gz, d.w, R); r.m = vec4f(f32(i), 0.0, 0.0, 0.0); return r;
}
@fragment fn fsDisc(v: V) -> @location(0) vec4f {
  let R = max(v.col.w, 1.0); let aa = 1.2 / R; let main = v.m.x < 0.5;
  let ph = fract(u.v[0].w * 0.13 + v.col.z * 7.0);
  let open = select(u.v[1].w * (1.0 - smoothstep(0.0, 0.012, ph) * (1.0 - smoothstep(0.02, 0.035, ph))), u.v[1].w, main);
  let l = lid(v.uv.x, open); let y = v.uv.y - l.y; let r = length(vec2f(v.uv.x, y));
  var al = (1.0 - smoothstep(1.0 - aa, 1.0 + aa, r)) * (1.0 - smoothstep(l.x, l.x + 2.0 * aa, abs(y)));
  let small = select(1.0, 1.0 - smoothstep(40.0, 110.0, R), main);
  let ink = vec3f(0.035, 0.045, 0.15);
  let gz = select(v.col.xy, u.v[2].xy, main);
  let q = vec2f(v.uv.x, y) - gz * 0.075; let rp = length(q);
  var col = mix(vec3f(0.05, 0.15, 0.30), vec3f(0.03, 0.06, 0.20), smoothstep(0.35, 1.0, r));
  let sp = length(vec2f(v.uv.x, y) - gz * 0.16);
  var fe = mix(vec3f(0.89, 0.58, 0.18), vec3f(0.05, 0.78, 0.68), 1.0 - smoothstep(0.76 - aa, 0.76 + aa, r));
  fe = mix(fe, vec3f(0.14, 0.27, 0.95), 1.0 - smoothstep(0.55 - aa, 0.55 + aa, sp));
  fe = mix(fe, ink, 1.0 - smoothstep(0.34 - aa, 0.34 + aa, sp));
  // fibres under the letters, seen when the letters have flown
  let an = atan2(q.y, q.x) * 28.6479; let h1 = fract(sin(floor(an) * 12.9898) * 43758.547); let h2 = fract(sin((floor(an * 2.0) + 7.0) * 78.233) * 43758.547);
  let line = smoothstep(0.0, 0.25, fract(an)) * (1.0 - smoothstep(0.6, 1.0, fract(an)));
  var ray = mix(vec3f(0.90, 0.58, 0.18), vec3f(0.06, 0.70, 0.62), smoothstep(0.42, 0.56, rp + h1 * 0.1)); ray = mix(ray, vec3f(0.16, 0.30, 0.90), smoothstep(0.66, 0.9, rp + h2 * 0.1));
  col = mix(col, ray, line * (0.25 + 0.65 * h1) * (1.0 - smoothstep(0.86 + 0.1 * h2, 0.98, r)) * u.v[9].y);
  let edge = u.v[2].z;
  col = mix(col, ink, 1.0 - smoothstep(edge - aa, edge + aa, rp));
  col = mix(col, fe, small);
  // the light in the eye is a window
  let w = (vec2f(v.uv.x, y) - vec2f(-0.125, -0.13) - gz * 0.06) / vec2f(0.088, 0.066); let bx = max(abs(w.x), abs(w.y));
  let bar = smoothstep(0.03, 0.06, abs(w.y + 0.52));
  col = mix(col, vec3f(1.0), (1.0 - smoothstep(1.0 - aa * 9.0, 1.0 + aa * 9.0, bx)) * bar * 0.96 * (1.0 - small) * u.v[9].x);
  let gl = length(vec2f(v.uv.x, y) - gz * 0.16 - vec2f(-0.11, -0.12)); col = mix(col, vec3f(1.0), (1.0 - smoothstep(0.085 - aa, 0.085 + aa, gl)) * small);
  return vec4f(col * al, al);
}`;

  async function gpu(canvas, geo, scale) {
    if (!navigator.gpu) return null;
    const ad = await navigator.gpu.requestAdapter();
    if (!ad) return null;
    const dev = await ad.requestDevice(), format = navigator.gpu.getPreferredCanvasFormat();
    const mod = dev.createShaderModule({ code: WGSL });
    const blend = { color: { srcFactor: 'one', dstFactor: 'one-minus-src-alpha' }, alpha: { srcFactor: 'one', dstFactor: 'one-minus-src-alpha' } };
    const layout = dev.createBindGroupLayout({ entries: [
      { binding: 0, visibility: 3, buffer: {} }, { binding: 1, visibility: 1, buffer: { type: 'read-only-storage' } }, { binding: 2, visibility: 1, buffer: { type: 'read-only-storage' } },
      { binding: 3, visibility: 2, texture: {} }, { binding: 4, visibility: 2, sampler: {} }] });
    const pipe = (v, f) => dev.createRenderPipelineAsync({ layout: dev.createPipelineLayout({ bindGroupLayouts: [layout] }), vertex: { module: mod, entryPoint: v },
      fragment: { module: mod, entryPoint: f, targets: [{ format, blend }] }, primitive: { topology: 'triangle-strip' } });
    const [pg, pd] = await Promise.all([pipe('vs', 'fs'), pipe('vsDisc', 'fsDisc')]);
    const store = (a) => { const b = dev.createBuffer({ size: a.byteLength, usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST }); dev.queue.writeBuffer(b, 0, a); return b; };
    const ub = dev.createBuffer({ size: 192, usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST });
    const levels = 5, tex = dev.createTexture({ size: [1024, 576], mipLevelCount: levels, format: 'rgba8unorm', usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST | GPUTextureUsage.RENDER_ATTACHMENT });
    for (let m = 0; m < levels; m++) { const c = atlas(1 / (1 << m)); dev.queue.copyExternalImageToTexture({ source: c }, { texture: tex, mipLevel: m, premultipliedAlpha: true }, [c.width, c.height]); }
    const bind = dev.createBindGroup({ layout, entries: [ub, store(geo.glyphs), store(geo.discs)].map((buffer, binding) => ({ binding, resource: { buffer } }))
      .concat([{ binding: 3, resource: tex.createView() }, { binding: 4, resource: dev.createSampler({ magFilter: 'linear', minFilter: 'linear', mipmapFilter: 'linear' }) }]) });
    const ctx = canvas.getContext('webgpu');
    ctx.configure({ device: dev, format, alphaMode: 'opaque' });
    return { kind: 'webgpu', lost: dev.lost, draw(un, bg, discs) {
      dev.queue.writeBuffer(ub, 0, un);
      const enc = dev.createCommandEncoder(), r = enc.beginRenderPass({ colorAttachments: [{ view: ctx.getCurrentTexture().createView(), clearValue: [bg[0], bg[1], bg[2], 1], loadOp: 'clear', storeOp: 'store' }] });
      r.setBindGroup(0, bind); r.setPipeline(pd); r.draw(4, 1); r.setPipeline(pg); r.draw(4, N);
      if (discs > 1) { r.setPipeline(pd); r.draw(4, discs - 1, 0, 1); }
      r.end();
      dev.queue.submit([enc.finish()]);
    } };
  }

  /* ---------- WebGL2: the same shaders in GLSL ---------- */
  const HEAD = `#version 300 es
precision highp float; precision highp int; uniform vec4 U[12];
vec2 lid(float x,float open){ return vec2(max(0.,open*1.2*(1.-x*x*.26)),.24*(1.-x*x)*(1.-open)); }
`;
  const GL_VS = HEAD + `
layout(location=0) in vec4 G0; layout(location=1) in vec4 G1; layout(location=2) in vec4 G2; out vec2 uv; out vec4 col;
struct P { vec2 p; float a; float s; vec4 c; float g; };
P iris(){ float R=U[1].z,pu=U[2].z,t=U[0].w; vec2 gz=U[2].xy; float r=pu+.004+(G0.x-.36)*(.965-pu)/.62, th=G0.y+sin(t*.7+G0.x*8.+G0.w*20.)*.005;
  vec2 q=vec2(cos(th),sin(th))*r+gz*.075*(1.-r); vec2 l=lid(q.x,U[1].w); q.y=clamp(q.y,-l.x,l.x)+l.y; float k=G0.x+(G0.w-.5)*.15;
  vec3 c=mix(vec3(1.,.70,.26),vec3(.10,.90,.76),smoothstep(.42,.55,k)); c=mix(c,vec3(.24,.52,1.),smoothstep(.68,.86,k)); c=mix(c,vec3(.42,.30,.95),smoothstep(.90,1.,k));
  float w=fract(G0.w*7.3+t*.05); c=c*(.50+.62*G0.w)+vec3(.35)*(1.-smoothstep(0.,.03,abs(w-G0.x)));
  return P(U[1].xy+gz*R*.09+q*R,th+G2.z*3.14159,R*.0205*(.85+.3*r),vec4(c,1.),G0.z); }
P wall(){ float n=float(gl_InstanceID),e=${N}.-1.-n; vec2 cell=U[4].zw; float rn=G2.x;
  if(e<U[5].z){ float co=U[6].z; vec2 p=U[6].xy+(vec2(mod(ceil(U[5].z)-1.-e,co),floor((ceil(U[5].z)-1.-e)/co))+.5)*cell; return P(p,0.,cell.y*1.12,vec4(mix(vec3(.10,.95,.80),vec3(1.,.76,.32),rn*rn),smoothstep(0.,30.,U[5].z-e)),G0.z); }
  float co=U[5].x,on=smoothstep(0.,60.,U[5].y-n); vec2 p=U[4].xy+(vec2(mod(n,co),floor(n/co))+.5)*cell; float sh=.5+.5*sin(p.x*.011+p.y*.017-U[0].w*.9);
  return P(p,0.,cell.y*1.02,vec4(mix(vec3(.25,.29,.50),vec3(.47,.52,.80),rn*.6+sh*.4),on),127.); }
P tail(){ float F=U[7].z,a=1.5708+(G1.y-1.5708)*U[7].w+sin(U[0].w*.8+G1.y*3.)*.012*G1.x;
  vec3 c=G2.y>2.5?vec3(.12,.28,.88):G2.y>1.5?vec3(.76,.42,.06):G2.y>.5?vec3(0.,.58,.50):vec3(.03,.42,.38);
  return P(U[7].xy+vec2(cos(a),-sin(a))*G1.x*F,G2.y>.5?1.5708-a-G1.z:-a+(cos(a)<0.?3.14159:0.),G1.w*F*1.35,vec4(c,1.),G0.z); }
P shape(float id){ if(id<.5) return iris(); if(id<1.5) return wall(); return tail(); }
void main(){ float rn=G2.x; vec2 q=vec2(float(gl_VertexID&1)-.5,float(gl_VertexID>>1)-.5); float e=smoothstep(0.,1.,clamp(U[8].z*1.5-rn*.5,0.,1.)); P o=shape(U[8].x);
  if(e>0.&&U[8].x!=U[8].y){ P b=shape(U[8].y); vec2 d=b.p-o.p; float far=min(1.,900./max(1.,length(d))); vec2 arc=vec2(-d.y,d.x)*far*sin(3.14159*e)*(rn-.5)*.7;
    o=P(mix(o.p,b.p,e)+arc,mix(o.a,b.a,e),mix(o.s,b.s,e),mix(o.c,b.c,e),e>.5?b.g:o.g); }
  vec2 md=o.p-U[3].xy; float L=(1.-smoothstep(0.,U[3].z,length(md)))*U[3].w; o.p+=md*.5*L; o.s*=1.+1.15*L; o.c.rgb=mix(o.c.rgb,o.c.rgb*1.25+.12,L);
  vec2 k=vec2(q.x*o.s*.62,q.y*o.s)*step(.01,o.c.a); float cs=cos(o.a),sn=sin(o.a); vec2 p=o.p+vec2(k.x*cs-k.y*sn,k.x*sn+k.y*cs); float g=o.g-32.;
  gl_Position=vec4(p.x/U[0].x*2.-1.,1.-p.y/U[0].y*2.,0.,1.); uv=(vec2(mod(g,16.),floor(g/16.))+q*.96+.5)/vec2(16.,6.); col=o.c; }`;
  const GL_FS = HEAD + `in vec2 uv; in vec4 col; uniform sampler2D T; out vec4 o; void main(){ float a=texture(T,uv).a*col.a; o=vec4(col.rgb*a,a); }`;
  const GL_VD = HEAD + `layout(location=0) in vec4 d; uniform int pass; out vec2 uv; flat out vec4 col; flat out float id;
void main(){ int i=gl_InstanceID; vec2 q=vec2(float(gl_VertexID&1)*2.-1.,float(gl_VertexID>>1)*2.-1.)*1.12; vec2 c; float R;
  if(i==0){ c=U[1].xy+U[2].xy*U[1].z*.09; R=U[1].z; } else { float a=1.5708+(d.y-1.5708)*U[7].w+sin(U[0].w*.8+d.y*3.)*.012*d.x; c=U[7].xy+vec2(cos(a),-sin(a))*d.x*U[7].z;
    R=d.z*U[7].z*smoothstep(d.w*.6,d.w*.6+.4,U[2].w); if(i==${SLOT}) R=0.; }
  if((i==0)==(pass==1)) R=0.; vec2 p=c+q*R; gl_Position=vec4(p.x/U[0].x*2.-1.,1.-p.y/U[0].y*2.,0.,1.); vec2 to=U[3].xy-c; col=vec4(to/max(length(to),1.)*min(1.,length(to)/240.),d.w,R); uv=q; id=float(i); }`;
  const GL_FD = HEAD + `in vec2 uv; flat in vec4 col; flat in float id; out vec4 o;
void main(){ float R=max(col.w,1.),aa=1.2/R; bool mn=id<.5; float ph=fract(U[0].w*.13+col.z*7.);
  float open=mn?U[1].w:U[1].w*(1.-smoothstep(0.,.012,ph)*(1.-smoothstep(.02,.035,ph))); vec2 l=lid(uv.x,open); float y=uv.y-l.y,r=length(vec2(uv.x,y));
  float al=(1.-smoothstep(1.-aa,1.+aa,r))*(1.-smoothstep(l.x,l.x+2.*aa,abs(y))),sm=mn?1.-smoothstep(40.,110.,R):1.; vec3 ink=vec3(.035,.045,.15); vec2 gz=mn?U[2].xy:col.xy,q=vec2(uv.x,y)-gz*.075;
  vec3 c=mix(vec3(.05,.15,.30),vec3(.03,.06,.20),smoothstep(.35,1.,r)); float sp=length(vec2(uv.x,y)-gz*.16);
  vec3 fe=mix(vec3(.89,.58,.18),vec3(.05,.78,.68),1.-smoothstep(.76-aa,.76+aa,r)); fe=mix(fe,vec3(.14,.27,.95),1.-smoothstep(.55-aa,.55+aa,sp)); fe=mix(fe,ink,1.-smoothstep(.34-aa,.34+aa,sp));
  float rp=length(q),an=atan(q.y,q.x)*28.6479,h1=fract(sin(floor(an)*12.9898)*43758.547),h2=fract(sin((floor(an*2.)+7.)*78.233)*43758.547),line=smoothstep(0.,.25,fract(an))*(1.-smoothstep(.6,1.,fract(an)));
  vec3 ray=mix(vec3(.90,.58,.18),vec3(.06,.70,.62),smoothstep(.42,.56,rp+h1*.1)); ray=mix(ray,vec3(.16,.30,.90),smoothstep(.66,.9,rp+h2*.1));
  c=mix(c,ray,line*(.25+.65*h1)*(1.-smoothstep(.86+.1*h2,.98,r))*U[9].y); float edge=U[2].z; c=mix(c,ink,1.-smoothstep(edge-aa,edge+aa,length(q))); c=mix(c,fe,sm);
  vec2 w=(vec2(uv.x,y)-vec2(-.125,-.13)-gz*.06)/vec2(.088,.066); float bx=max(abs(w.x),abs(w.y)),bar=smoothstep(.03,.06,abs(w.y+.52));
  c=mix(c,vec3(1.),(1.-smoothstep(1.-aa*9.,1.+aa*9.,bx))*bar*.96*(1.-sm)*U[9].x); float dt=length(vec2(uv.x,y)-gz*.16-vec2(-.11,-.12)); c=mix(c,vec3(1.),(1.-smoothstep(.085-aa,.085+aa,dt))*sm); o=vec4(c*al,al); }`;

  function gl2(canvas, geo) {
    const gl = canvas.getContext('webgl2', { alpha: false, antialias: false });
    if (!gl) return null;
    const make = (v, f) => {
      const p = gl.createProgram();
      for (const [t, src] of [[gl.VERTEX_SHADER, v], [gl.FRAGMENT_SHADER, f]]) {
        const s = gl.createShader(t); gl.shaderSource(s, src); gl.compileShader(s);
        if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) { console.warn(gl.getShaderInfoLog(s)); return null; }
        gl.attachShader(p, s);
      }
      gl.linkProgram(p); return { p, u: gl.getUniformLocation(p, 'U') };
    };
    const pg = make(GL_VS, GL_FS), pd = make(GL_VD, GL_FD);
    if (!pg || !pd) return null;
    const vao = (data, n) => {
      const a = gl.createVertexArray(); gl.bindVertexArray(a); gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer()); gl.bufferData(gl.ARRAY_BUFFER, data, gl.STATIC_DRAW);
      for (let i = 0; i < n; i++) { gl.enableVertexAttribArray(i); gl.vertexAttribPointer(i, 4, gl.FLOAT, false, n * 16, i * 16); gl.vertexAttribDivisor(i, 1); }
      return a;
    };
    const ag = vao(geo.glyphs, 3), adc = vao(geo.discs, 1);
    gl.bindTexture(gl.TEXTURE_2D, gl.createTexture()); gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, true);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, atlas(1)); gl.generateMipmap(gl.TEXTURE_2D);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR); gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAX_LEVEL, 4);
    gl.enable(gl.BLEND); gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
    return { kind: 'webgl2', draw(un, bg, discs) {
      gl.viewport(0, 0, canvas.width, canvas.height); gl.clearColor(bg[0], bg[1], bg[2], 1); gl.clear(gl.COLOR_BUFFER_BIT);
      const small = gl.getUniformLocation(pd.p, 'pass');
      gl.useProgram(pd.p); gl.uniform4fv(pd.u, un); gl.uniform1i(small, 0); gl.bindVertexArray(adc); gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, 1);
      gl.useProgram(pg.p); gl.uniform4fv(pg.u, un); gl.bindVertexArray(ag); gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, N);
      if (discs > 1) { gl.useProgram(pd.p); gl.uniform1i(small, 1); gl.bindVertexArray(adc); gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, discs); }
    } };
  }

  async function create(canvas, lines, force) {
    const geo = letters(lines);
    let be = null;
    if (force !== 'webgl2') { try { be = await gpu(canvas, geo); } catch (e) { console.warn('WebGPU unavailable:', e.message); } }
    be = be || gl2(canvas, geo);
    if (!be) return null;
    const un = new Float32Array(48);
    return {
      kind: be.kind, lost: be.lost, slot: Array.from(geo.discs.slice(SLOT * 4, SLOT * 4 + 4)),
      resize() {
        const d = Math.min(2, devicePixelRatio || 1), w = Math.round(canvas.clientWidth * d), h = Math.round(canvas.clientHeight * d);
        if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
      },
      // all sizes in CSS pixels; the shaders only need ratios
      draw(s) {
        un.set([canvas.clientWidth, canvas.clientHeight, 1, s.time, s.x, s.y, s.R, s.open, s.gx, s.gy, s.pupil, s.tail, s.mx, s.my, s.lens, s.lensOn,
          s.wall.x, s.wall.y, s.wall.cw, s.wall.ch, s.wall.cols, s.wall.shots, s.wall.argus, 0, s.wall.ax, s.wall.ay, s.wall.acols, 0,
          s.fan.x, s.fan.y, s.fan.F, s.fan.open, s.from, s.to, s.t, 0, s.light, s.rays, 0, 0]);
        be.draw(un, s.bg, s.tail > 0.001 ? EYES : 1);
      }
    };
  }
  window.Eye = { create, N };
})();
