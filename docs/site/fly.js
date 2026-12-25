/* The author's signature: the butterfly from alexanderaurelian.tech.
   It rests on the headline, crosses the page writing a name in wing dust, and lands on the credit in the footer.
   window.Fly.create(canvas) -> { flying, x, y, frame(dt, motion) } */
(function () {
  'use strict';
  const TEXT = 'Made by Alexander Aurelian';
  const INK = '#0d0b2b', BLUE = '#2445f2', PALE = '#f2f8f6', ORANGE = '#ff7d1f', TAU = Math.PI * 2;
  const mix = (a, b, t) => a + (b - a) * t, clamp = (x, a, b) => Math.min(b, Math.max(a, x)), ease = (t) => t * t * (3 - 2 * t);

  // the same outlines and eyes as the big one in the portfolio
  const FORE = [[0.03, 0.10], [0.30, 0.45], [0.66, 0.79], [0.98, 0.985], [1.13, 0.985], [1.195, 0.80], [1.15, 0.52], [1.04, 0.24], [0.88, 0.03], [0.80, -0.03], [0.50, 0], [0.22, 0.02]];
  const HIND = [[0.03, 0.06], [0.32, 0.13], [0.62, 0.09], [0.80, -0.02], [0.92, -0.20], [0.94, -0.42], [0.84, -0.66], [0.64, -0.85], [0.42, -0.92], [0.27, -0.86], [0.17, -0.62], [0.09, -0.32]];
  const EYES = [[[0.80, 0.55, 0.165], [0.985, 0.36, 0.06], [0.875, 0.165, 0.055]], [[0.60, -0.43, 0.175], [0.805, -0.215, 0.055], [0.60, -0.735, 0.055]]];
  const U = 150;                                   // sprite pixels per wing unit

  function outline(pts) {
    const p = new Path2D(), n = pts.length, at = (i) => pts[(i + n) % n];
    p.moveTo(pts[0][0], pts[0][1]);
    for (let i = 0; i < n; i++) {
      const a = at(i - 1), b = at(i), c = at(i + 1), d = at(i + 2);
      p.bezierCurveTo(b[0] + (c[0] - a[0]) / 6, b[1] + (c[1] - a[1]) / 6, c[0] - (d[0] - b[0]) / 6, c[1] - (d[1] - b[1]) / 6, c[0], c[1]);
    }
    p.closePath();
    return p;
  }
  function wingSprite() {
    const c = document.createElement('canvas'), g = c.getContext('2d');
    c.width = 1.3 * U; c.height = 2.1 * U;
    g.setTransform(U, 0, 0, -U, 0, 1.08 * U);      // y up, the root on the left edge
    [HIND, FORE].forEach((pts, k) => {
      const path = outline(pts), dot = (x, y, r, col) => { g.fillStyle = col; g.beginPath(); g.arc(x, y, r, 0, TAU); g.fill(); };
      g.save(); g.clip(path);
      const f = g.createRadialGradient(0, 0.05, 0.05, 0, 0.05, 1.4);
      f.addColorStop(0, '#2a22c8'); f.addColorStop(0.45, '#3a48f0'); f.addColorStop(1, '#7088ff');
      g.fillStyle = f; g.fillRect(0, -1.1, 1.3, 2.2);
      g.lineWidth = 0.012; g.strokeStyle = 'rgba(13,11,43,.6)';
      for (let i = 3; i < 10; i++) { g.beginPath(); g.moveTo(0.03, 0.08); g.lineTo(pts[i][0], pts[i][1]); g.stroke(); }
      g.lineWidth = 0.30; g.strokeStyle = INK; g.stroke(path);
      g.lineWidth = 0.19; g.strokeStyle = ORANGE; g.stroke(path);
      g.lineWidth = 0.13; g.strokeStyle = INK; g.stroke(path);
      g.lineWidth = 0.07; g.strokeStyle = PALE; g.stroke(path);
      for (const e of EYES[1 - k]) { dot(e[0], e[1], e[2], PALE); dot(e[0], e[1], e[2] * 0.84, INK); dot(e[0], e[1], e[2] * 0.6, '#ff8a1f'); dot(e[0], e[1], e[2] * 0.33, INK); dot(e[0] - e[2] * 0.14, e[1] + e[2] * 0.16, e[2] * 0.13, '#fff'); }
      g.restore();
    });
    return c;
  }

  function create(canvas) {
    const g = canvas.getContext('2d'), wing = wingSprite();
    const h1 = document.querySelector('h1'), perch = document.querySelector('#perch'), footer = document.querySelector('footer');
    const F = { flying: false, x: 0, y: 0 };
    let W = 0, H = 0, unit = 40, state = 'hero', wait = 2.6, T = 0, flap = 0, path = null, letters = [], dirty = false;

    function size() {
      const d = Math.min(devicePixelRatio || 1, 2), w = document.documentElement.clientWidth, h = innerHeight;
      if (w === W && h === H && canvas.width === Math.round(w * d)) return;
      W = w; H = h; canvas.width = Math.round(w * d); canvas.height = Math.round(h * d);
      canvas.style.width = w + 'px'; canvas.style.height = h + 'px';
      g.setTransform(d, 0, 0, d, 0, 0); unit = clamp(W * 0.026, 26, 44);
    }
    // where it sits: right after the last word of the headline, or on the credit
    function seat(name) {
      if (name === 'foot') { const r = perch.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2, a: 0.35 }; }
      const range = document.createRange(); range.selectNodeContents(h1);
      const rs = Array.from(range.getClientRects()), r = rs.reduce((a, b) => (b.bottom > a.bottom + 2 || (Math.abs(b.bottom - a.bottom) <= 2 && b.right > a.right) ? b : a));
      return { x: Math.min(r.right + unit * 1.35, W - unit * 1.2), y: r.top + r.height * 0.5, a: 0.45 };
    }
    function butterfly(x, y, a, s, open) {
      g.save(); g.translate(x, y); g.rotate(a); g.scale(s, s);
      g.lineCap = 'round'; g.lineWidth = 0.028; g.strokeStyle = INK;
      for (const k of [1, -1]) {
        g.save(); g.scale(k * Math.max(0.1, open), 1); g.drawImage(wing, 0, -1.08, 1.3, 2.1);
        g.restore();
        g.beginPath(); g.moveTo(k * 0.02, -0.32); g.quadraticCurveTo(k * 0.12, -0.62, k * 0.36, -0.78); g.stroke();
        g.fillStyle = ORANGE; g.beginPath(); g.arc(k * 0.37, -0.79, 0.035, 0, TAU); g.fill();
      }
      g.fillStyle = INK; g.beginPath(); g.ellipse(0, 0.12, 0.055, 0.46, 0, 0, TAU); g.fill();
      g.fillStyle = '#6f8dff'; g.beginPath(); g.ellipse(0, -0.09, 0.075, 0.16, 0, 0, TAU); g.fill();
      g.restore();
    }

    function takeoff(from) {
      const fs = clamp(W * 0.032, 22, 52);
      g.font = '700 ' + fs + 'px Recursive, sans-serif';
      const adv = Array.from(TEXT, (c) => g.measureText(c).width), total = adv.reduce((a, b) => a + b, 0);
      const x0 = from ? from.x : -unit * 2, y0 = from ? from.y : H * 0.5;
      // leave the headline to the right or below it, wherever the words fit
      const right = from && W - x0 > total + unit * 4, start = right ? x0 + unit * 2 : (W - total) / 2;
      path = { t: 0, x0: x0, y0: y0, back: from && !right ? Math.max(0, x0 - start + unit * 2) : 0, base: H * (from ? (W < 900 ? 0.33 : 0.84) : 0.3 + Math.random() * 0.4), fs: fs, adv: adv, start: start, i: scrollY < H * 0.3 ? 0 : TEXT.length, sy: scrollY, at: start, v: clamp(W * 0.13, 95, 230) };
      state = 'cross'; F.flying = true;
    }
    function place(x) {                           // the smooth line the letters stand on
      const k = clamp((x - path.start) / (W * 0.9), 0, 1);
      return path.base + Math.sin(k * TAU * 1.1) * H * 0.045;
    }
    function dust(x, y, c, a, fs) { letters.push({ x: x, y: y + scrollY, c: c, a: a, fs: fs, t: 0, r: Math.random() }); }

    F.frame = function (dt, motion, halted) {
      size();
      const foot = footer.getBoundingClientRect().top < H - 50;
      if (dirty) { g.clearRect(0, 0, W, H); dirty = false; }
      if (!motion && !halted) {                    // motion off: it simply sits there
        letters = []; path = null; F.flying = false; state = 'hero'; wait = 0.5;
        for (const n of ['hero', 'foot']) { const s = seat(n); if (s.y > -99 && s.y < H + 99) { butterfly(s.x, s.y, s.a, unit, 0.86); dirty = true; } }
        return;
      }
      if (halted) dt = 0;
      T += dt;
      let a = 0.45, s = unit, open = 0.62 + 0.36 * Math.sin(T * 1.7), show = true;
      if (state === 'hero' || state === 'foot') {
        const p = seat(state); F.x = p.x; F.y = p.y; a = p.a;
        show = p.y > -99 && p.y < H + 99;
        if (state === 'hero') { wait -= dt; if (!show) { state = 'away'; wait = 6; } else if (wait < 0) takeoff(p); }
        else if (!foot) { state = 'away'; wait = 20; }
      } else if (state === 'away') {
        show = false; wait -= dt;
        if (foot) { path = { t: 0, x0: W + unit * 2, y0: H * 0.25 }; state = 'land'; F.flying = true; }
        else if (wait < 0 && scrollY + H < document.documentElement.scrollHeight - H) takeoff(null);
      } else if (state === 'land') {
        path.t += dt / 2.6;
        const p = seat('foot'), t = ease(clamp(path.t, 0, 1)), bob = Math.sin(path.t * 13) * 16 * (1 - t);
        F.x = mix(path.x0, p.x, t); F.y = mix(path.y0, p.y, t * t) - Math.sin(t * Math.PI) * 50 + bob;
        a = mix(-1.1, p.a, t); s = unit * mix(1.4, 1, t);
        if (path.t >= 1) { state = 'foot'; F.flying = false; }
        else if (!foot) { state = 'away'; F.flying = false; wait = 12; }
      } else {                                     // crossing the page
        path.t += dt;
        const lead = path.back ? 1.9 : 1.1, from = path.start - unit * 2;
        if (path.t < lead) {                       // from the seat down to the start of the line
          const t = ease(path.t / lead), b = Math.sin(t * Math.PI);
          F.x = mix(path.x0, from, t); F.y = mix(path.y0, place(from), t) - b * 40;
          a = path.back ? mix(0.45, 1.1, t) - b * 1.7 : mix(0.45, 1.1, t);
        } else {
          F.x = from + (path.t - lead) * path.v; F.y = place(F.x);
          a = 1.1 + Math.sin(path.t * 2.1) * 0.16;
          if (Math.abs(scrollY - path.sy) > 60) path.i = TEXT.length;   // the page moved on: stop writing
          const tail = F.x - unit * 1.2;
          while (path.i < TEXT.length && tail > path.at + path.adv[path.i]) {
            const x = path.at + path.adv[path.i] / 2, d = (place(x + 4) - place(x - 4)) / 8;
            dust(x, place(x), TEXT[path.i], Math.atan(d), path.fs); path.at += path.adv[path.i++];
          }
        }
        F.y += Math.sin(path.t * 8) * 7; s = unit * 1.4;
        if (F.x > W + unit * 2.5) { state = 'away'; F.flying = false; wait = 45; }
      }
      if (F.flying) { flap += dt * (13 + 9 * Math.sin(T * 1.3)); open = 0.57 + 0.43 * Math.cos(flap); }

      // the words hold for a while, then come apart like dust
      g.textAlign = 'center'; g.textBaseline = 'middle'; g.lineJoin = 'round';
      letters = letters.filter((l) => l.t < 7);
      for (const l of letters) l.t += dt;
      for (const halo of [true, false]) for (const l of letters) {
        const born = clamp(l.t / 0.35, 0, 1), end = clamp((l.t - 4.4 - l.r * 0.9) / 1.7, 0, 1);
        g.save(); g.globalAlpha = born * (1 - end);
        g.translate(l.x + (l.r - 0.5) * 70 * end, l.y - scrollY + end * end * 90 + (1 - ease(born)) * 10);
        g.rotate(l.a + (l.r - 0.5) * 4 * end); g.font = '700 ' + l.fs * (1 - end * 0.4) + 'px Recursive, sans-serif';
        if (halo) { g.lineWidth = l.fs * 0.26; g.strokeStyle = PALE; g.strokeText(l.c, 0, 0); } else { g.fillStyle = BLUE; g.fillText(l.c, 0, 0); }
        g.restore(); dirty = true;
      }
      if (show) { butterfly(F.x, F.y, a, s, open); dirty = true; }
    };
    return F;
  }
  window.Fly = { create: create };
})();
