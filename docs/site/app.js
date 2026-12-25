/* Argus site: scroll drives one eye. It opens on the page, swallows the reader,
   then turns out to be one of a hundred. */
(function () {
  'use strict';
  const root = document.documentElement, $ = (s) => document.querySelector(s), $$ = (s) => Array.from(document.querySelectorAll(s));
  const mix = (a, b, t) => a + (b - a) * t, clamp = (x) => Math.min(1, Math.max(0, x));
  const ease = (t) => t * t * (3 - 2 * t);
  const store = (k, v) => { try { localStorage.setItem(k, v); } catch (e) { /* private mode */ } };

  const touch = matchMedia('(hover: none) and (pointer: coarse)').matches, prompt = touch ? 'Press Stop.' : 'Press Esc twice.';
  if (touch) { $('#brakes-h').textContent = prompt; $('#brakes').dataset.status = 'Waiting for Stop'; }

  /* ---------- Stop and resume, by the same rules as the real thing ---------- */
  const island = $('#island'), status = $('#status'), stopBtn = $('#stop'), cheat = $('#cheat'), answer = $('#answer');
  let stopped = false, said = '';
  const say = (t) => { if (t !== said) { said = t; status.textContent = t; } };
  function setStop(on) {
    stopped = on;
    root.classList.toggle('is-stopped', on);
    stopBtn.textContent = on ? 'Resume' : 'Stop';
    $('#stop2').disabled = on; cheat.disabled = !on;
    $('#brakes-h').textContent = on ? 'Everything halted.' : prompt;
    answer.textContent = on ? 'Now try to resume without your hand.' : '';
    said = ''; say(on ? 'Stopped by you' : 'Working again');
    if (on) stopAgent();
  }
  stopBtn.addEventListener('click', (e) => {
    if (!stopped) return setStop(true);
    if (e.isTrusted) return setStop(false);                       // a real click only
    island.classList.remove('is-no'); void island.offsetWidth; island.classList.add('is-no');
    answer.textContent = 'Refused. That click came from a script, so Argus ignored it. Press Resume yourself.';
  });
  $('#stop2').addEventListener('click', () => setStop(true));
  cheat.addEventListener('click', () => stopBtn.click());         // an injected click: isTrusted is false
  let esc = -1e9;
  addEventListener('keydown', (e) => {
    if (e.key !== 'Escape' || e.repeat || !e.isTrusted || stopped) return;
    const now = performance.now();
    if (now - esc < 600) { esc = -1e9; setStop(true); } else esc = now;
  });

  /* ---------- Motion follows the system until the visitor chooses ---------- */
  const wake = $('#wake');
  const still = () => root.dataset.motion === 'off';
  wake.hidden = !still();
  wake.addEventListener('click', () => { root.dataset.motion = 'on'; store('argus-motion', 'on'); wake.hidden = true; });

  /* ---------- The form and the text the agent gets ---------- */
  const log = $('#log'), mail = $('#mail'), sub = $('#sub'), saved = $('#saved'), agent = $('#agent'), form = $('#form');
  const line = (text, cls) => { const d = document.createElement('div'); if (cls) d.className = cls; d.textContent = text; log.appendChild(d); log.scrollTop = log.scrollHeight; };
  const desc = (n) => n.dataset.ref + ' ' + n.dataset.role + ' "' + n.dataset.name + '"';
  function tree() {
    line('see', 'you');
    line('window "Preferences"');
    line('  ' + desc(mail) + ' = "' + mail.value + '"');
    line('  ' + desc(sub) + (sub.checked ? ' [checked]' : ''));
    line('  ' + desc($('#save')));
  }
  function reset() { stopAgent(); form.reset(); mail.defaultValue = 'ada@example.com'; saved.hidden = true; lastMail = mail.value; log.textContent = ''; tree(); }
  let lastMail = mail.value;
  mail.addEventListener('change', () => {
    if (mail.value === lastMail) return;
    lastMail = mail.value; saved.hidden = true;
    line('type e29 "' + mail.value + '"', 'you'); line('OK type ' + desc(mail)); line('~ e29 field = "' + mail.value + '"', 'chg');
  });
  sub.addEventListener('change', () => {
    line('click e31', 'you'); line('OK click ' + desc(sub));
    line('~ e31 checkbox ' + (sub.checked ? '[checked]  (now checked)' : '(now unchecked)'), 'chg');
    if (!saved.hidden) { saved.hidden = true; line('- e33 text "Saved"', 'chg'); }
  });
  form.addEventListener('submit', (e) => {
    e.preventDefault();
    line('click e32', 'you'); line('OK click ' + desc($('#save')));
    if (saved.hidden) { saved.hidden = false; line('+ e33 text "Saved"', 'chg'); } else line('NOTHING CHANGED', 'chg');
  });
  $('.win__body').addEventListener('click', (e) => {
    if (e.target !== e.currentTarget) return;
    line('click window "Preferences"', 'you'); line('OK click'); line('NOTHING CHANGED', 'chg');
  });

  let runId = 0;
  const wait = (ms) => new Promise((r) => setTimeout(r, still() ? ms / 3 : ms));
  function stopAgent() { runId++; agent.classList.remove('is-on'); $$('.is-hit').forEach((n) => n.classList.remove('is-hit')); $('#run').disabled = false; }
  async function runAgent() {
    if (stopped) { answer.textContent = ''; say('Stopped. Press Resume first'); return; }
    reset();
    const id = ++runId, box = () => form.getBoundingClientRect();
    $('#run').disabled = true; agent.style.transform = 'translate(70%, 40%)'; agent.classList.add('is-on');
    for (const n of [sub, $('#save')]) {
      await wait(700); if (id !== runId) return;
      const r = n.getBoundingClientRect(), b = box();
      agent.style.transform = 'translate(' + (r.left - b.left + Math.min(r.width / 2, 60)) + 'px,' + (r.top - b.top + r.height / 2) + 'px)';
      n.classList.add('is-hit');
      await wait(850); if (id !== runId) return;
      n.click(); n.classList.remove('is-hit');
    }
    await wait(1300); if (id === runId) stopAgent();
  }
  $('#run').addEventListener('click', runAgent);
  $('#again').addEventListener('click', reset);
  reset();

  /* ---------- Tokens ---------- */
  const want = { a: 275, s: 10049 }, have = { a: 275, s: 10049 }, fmt = (n) => Math.round(n).toLocaleString('en-US');
  $('#tabs').addEventListener('click', (e) => {
    const b = e.target.closest('button'); if (!b) return;
    $$('#tabs button').forEach((x) => x.setAttribute('aria-pressed', x === b));
    want.a = +b.dataset.a; want.s = +b.dataset.s;
    $('#ratio').textContent = b.dataset.r; $('#na').textContent = fmt(want.a); $('#ns').textContent = fmt(want.s);
    $('#ca').textContent = b.dataset.c; $('#cs').textContent = b.dataset.d;
  });

  /* ---------- What the iris is written with: this page, read the way Argus reads a window ---------- */
  function pageAsText() {
    const role = { A: 'link', BUTTON: 'button', INPUT: 'field', H1: 'heading', H2: 'heading', SUMMARY: 'button', P: 'text', LI: 'item', DT: 'text', IMG: 'image' };
    let n = 0;
    return $$('main a, main button, main input, h1, h2, summary, .lead, li, dt, main img').map((x) => {
      const t = (x.dataset.name || x.alt || x.textContent).replace(/\s+/g, ' ').replace(/[^\x20-\x7e]/g, '').trim().slice(0, 60);
      return t ? 'e' + ++n + ' ' + (x.type === 'checkbox' ? 'checkbox' : role[x.tagName] || 'text') + ' "' + t + '"' : '';
    }).filter(Boolean);
  }

  /* ---------- Scroll to picture ---------- */
  const spots = { hero: $('[data-spot="hero"]'), fan: $('[data-spot="fan"]'), install: $('[data-spot="install"]'), a: $('[data-wall="a"]'), s: $('[data-wall="s"]') };
  const parts = { dark: $('#dark'), rise: $('#rise'), brakes: $('#brakes'), chrome: $('#chrome'), cost: $('.cost') };
  const sections = $$('[data-status]'), heroText = $('#heroText'), note = $('.cost').lastElementChild;
  const PALE = [0.863, 0.922, 0.902];
  const m = { x: innerWidth * 0.3, y: innerHeight * 0.4, tx: innerWidth * 0.3, ty: innerHeight * 0.4, seen: false, on: 0 };
  const eyeState = { open: 0, gx: 0, gy: 0, blink: 3, fan: 0 };
  const canvas = $('#eye');
  const fly = window.Fly.create($('#fly'));
  let eye = null, time = 0, last = 0, watch = 0;

  // zoom that keeps one point of the picture fixed
  function zoom(A, B, t) {
    const R = Math.exp(mix(Math.log(A.R), Math.log(B.R), t)), w = Math.abs(B.R - A.R) < 1 ? t : (R - A.R) / (B.R - A.R);
    return { R: R, x: mix(A.x, B.x, w), y: mix(A.y, B.y, w) };
  }
  function layout() {
    const W = innerWidth, H = innerHeight, rect = (n) => n.getBoundingClientRect();
    const spot = (n) => { const r = rect(n); return { x: r.left + r.width / 2, y: r.top + r.height / 2, R: r.width / 2 * 0.94 }; };
    const snap = (t) => (still() ? (t > 0.5 ? 1 : 0) : t);
    const dark = rect(parts.dark), brakes = rect(parts.brakes), chrome = rect(parts.chrome), f = rect(spots.fan);
    const fan = { x: W / 2, y: f.bottom, F: Math.max(Math.min(W / 2 * 0.95, f.height * 0.85), 250) };
    const pupil = 0.345, inside = { x: W / 2, y: H / 2, R: Math.hypot(W, H) / 2 / pupil * 1.12 };
    // 1: page -> pupil,  2: pupil -> tail,  3: tail -> the last eye
    const cost = rect(spots.s), still1 = still(), atWall = still1 && cost.top < H && cost.bottom > H * 0.2;
    const t1 = still1 ? +(atWall || cost.bottom <= H * 0.2) : clamp((H * 1.55 - dark.top) / (H * 0.75)), t2 = still1 ? +(cost.bottom <= H * 0.2) : clamp((H * 0.38 - dark.bottom) / (H * 0.8)), t3 = snap(clamp((H * 0.4 - chrome.top) / Math.max(H * 0.5, chrome.height * 0.6)));
    const slot = eye.slot, a = slot[1], seat = { x: fan.x + Math.cos(a) * slot[0] * fan.F, y: fan.y - Math.sin(a) * slot[0] * fan.F, R: slot[2] * fan.F };
    const E = t3 > 0 ? zoom(seat, spot(spots.install), ease(t3)) : t2 > 0 ? zoom(inside, seat, ease(t2)) : zoom(spot(spots.hero), inside, Math.pow(t1, 1.35));
    const tw = still1 ? t1 : snap(clamp((H * 1.12 - cost.top) / (H * 0.62)));
    let from = 0, to = 1, t = tw;
    if (t2 > 0) { from = 1; to = 2; t = t2; }
    if (t3 > 0) { from = 2; to = 0; t = t3; }
    // one cell size for both walls, so a token is a token
    const s = rect(spots.s), al = rect(spots.a), cw0 = Math.sqrt(s.width * s.height / 10400 * 0.62);
    const cols = Math.max(10, Math.floor(s.width / cw0)), cw = s.width / cols, ch = cw / 0.62;
    const wall = { x: s.left, y: s.top, cw: cw, ch: ch, cols: cols, shots: have.s, argus: have.a, ax: al.left, ay: al.top, acols: Math.max(8, Math.floor(Math.min(al.width, W > 899 ? 150 : 400) / cw)) };
    note.style.opacity = still1 ? 1 : 1 - clamp((t2 - 0.06) / 0.1);
    heroText.style.opacity = still1 ? 1 : 1 - clamp((t1 - 0.12) / 0.3);
    const box = (r) => 'M' + r.left + ' ' + (r.top - 2) + 'H' + r.right + 'V' + (r.bottom + 2) + 'H' + r.left + 'Z';
    canvas.classList.toggle('is-wall', atWall);
    canvas.style.clipPath = atWall ? 'path("' + box(al) + box(s) + '")' : '';
    return { E: E, fan: fan, wall: wall, from: from, to: to, t: t, tail: Math.max(clamp((t2 - 0.35) / 0.65) * (t3 > 0 ? clamp(1 - t3 * 1.6) : 1), 0), dive: t1 * (1 - t2) };
  }

  function frame(now) {
    requestAnimationFrame(frame);
    const dt = Math.min(0.05, Math.max(0.001, (now - last) / 1000)); last = now;
    const run = !stopped && !still(), k = (r) => (still() ? 1 : 1 - Math.exp(-dt * r));
    if (run) time += dt;
    // status of the section in the middle of the screen
    fly.frame(dt, run, stopped && !still());
    if (!stopped && fly.flying) say('Watching a butterfly');
    else if (!stopped) for (const n of sections) { const r = n.getBoundingClientRect(); if (r.top < innerHeight * 0.55 && r.bottom > innerHeight * 0.55) { say(n.dataset.status); break; } }
    if (!eye) return;
    if (!m.seen && run) { m.tx = innerWidth * (0.45 + 0.4 * Math.sin(time * 0.5)); m.ty = innerHeight * (0.5 + 0.3 * Math.sin(time * 0.83)); }
    m.x = mix(m.x, m.tx, k(10)); m.y = mix(m.y, m.ty, k(10));
    have.a = mix(have.a, want.a, k(5)); have.s = mix(have.s, want.s, k(5));
    if (Math.abs(have.a - want.a) < 1) have.a = want.a; if (Math.abs(have.s - want.s) < 1) have.s = want.s;
    const L = layout(), E = L.E;
    eyeState.blink -= run ? dt : 0;
    if (eyeState.blink < -0.14) eyeState.blink = 2.5 + Math.random() * 4;
    const shut = stopped || (eyeState.blink < 0 && L.dive < 0.15);
    eyeState.open = mix(eyeState.open, shut ? 0 : 1, k(stopped ? 9 : shut ? 30 : 11));
    // a butterfly is more interesting than a cursor
    watch = mix(watch, fly.flying ? 1 : 0, k(4));
    const px = mix(m.x, fly.x, watch), py = mix(m.y, fly.y, watch), dx = px - E.x, dy = py - E.y, len = Math.hypot(dx, dy) || 1, g = Math.min(1, len / (innerHeight * 0.45)) * (1 - L.dive);
    if (!stopped) { eyeState.gx = mix(eyeState.gx, dx / len * g, k(7)); eyeState.gy = mix(eyeState.gy, dy / len * g, k(7)); }
    eyeState.fan = mix(eyeState.fan, L.tail > 0.3 ? 1 : 0.35, k(2.5));
    const lens = m.seen && !stopped && !still() && L.to !== 2;
    m.on = mix(m.on, lens ? 1 : 0, k(6));
    // the pupil must swallow the whole screen, whatever the lids do
    const deep = L.dive > 0.5 ? 1 : eyeState.open;
    eye.resize();
    eye.draw({ time: time, x: E.x, y: E.y, R: E.R, open: deep, gx: eyeState.gx, gy: eyeState.gy, pupil: 0.345 + (run ? Math.sin(time * 0.9) * 0.008 * (1 - L.dive) : 0),
      tail: L.tail, mx: L.to === 2 ? px : m.x, my: L.to === 2 ? py : m.y, lens: Math.min(120, innerWidth * 0.2), lensOn: m.on, wall: L.wall, fan: { x: L.fan.x, y: L.fan.y, F: L.fan.F, open: eyeState.fan },
      from: L.from, to: L.to, t: L.t, light: clamp(1 - L.dive * 2.5), rays: L.to === 0 ? 1 - L.t : L.to === 2 || L.t > 0 ? 1 : 0, bg: PALE });
  }

  addEventListener('pointermove', (e) => { m.seen = e.pointerType !== 'touch' || m.seen; m.tx = e.clientX; m.ty = e.clientY; }, { passive: true });
  addEventListener('pointerdown', (e) => { m.tx = e.clientX; m.ty = e.clientY; }, { passive: true });

  (async () => {
    try { await Promise.race([document.fonts.load('700 48px Recursive', 'abc'), new Promise((r) => setTimeout(r, 2500))]); } catch (e) { /* fall back to Consolas */ }
    eye = await window.Eye.create($('#eye'), pageAsText(), new URLSearchParams(location.search).has('gl') ? 'webgl2' : '');
    if (!eye) root.classList.add('no-eye');
    else { root.dataset.eye = eye.kind; if (eye.lost) eye.lost.then(() => { eye = null; root.classList.add('no-eye'); }); }
  })();
  last = performance.now();
  requestAnimationFrame(frame);
})();
