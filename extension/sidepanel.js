// The Argus side panel: what the agents on this PC are doing, a Stop button that halts them, and the master switch.
'use strict';

const $ = (id) => document.getElementById(id);
const SVG_NS = 'http://www.w3.org/2000/svg';

// ---- text ---------------------------------------------------------------------------------------------------------

const lang0 = (navigator.language || 'en').slice(0, 2).toLowerCase();
const plural = new Intl.PluralRules(['en', 'ru', 'uk'].includes(lang0) ? lang0 : 'en');
const pl = (n, forms) => forms[plural.select(n)] || forms.other;

const T = {
  en: {
    working: 'Working', idle: 'Ready', stopped: 'Stopped', none: 'No session', setup: 'Not set up', off: 'Off', attention: 'Needs you', loading: 'Connecting',
    stop: 'Stop the agent', stopping: 'Stopping…', stopHint: 'Halts every Argus action on this PC. Esc Esc does the same.',
    stoppedTitle: 'Stopped', stoppedHint: 'Resume with Ctrl+Alt+Shift+K, or Resume on the island at the top of the screen. The agent cannot resume itself.',
    setupTitle: 'Argus is not set up on this PC', setupHint: 'Run install.cmd from the Argus release (or argus --register-browser).', retry: 'Retry',
    offTitle: 'Argus is switched off', offHint: 'Agents cannot use this browser until you switch it back on.', turnOn: 'Turn on',
    noneTitle: 'No agent connected', noneHint: 'Start an agent that uses Argus and it will show up here.',
    emptyTitle: 'No activity yet', empty: 'Nothing yet. When an agent works on this PC, every step shows up here.',
    noMatchTitle: 'No matching steps', noMatchHint: 'No step fits the current filters.', clearFilters: 'Clear filters',
    agents: 'Agents', agentOnly: (n) => `Show only ${n}`, agentGone: 'disconnected', agentHalted: 'stopped',
    sumSteps: 'Steps today', sumFailed: 'Failed', sumTime: 'Worked',
    fAll: 'All', fProblems: 'Problems', filters: 'Filter steps', search: 'Search steps', searchClear: 'Clear search',
    kinds: { browser: 'Browser', click: 'Click', type: 'Type', key: 'Keys', see: 'See', window: 'Windows', shell: 'Shell', file: 'Files', wait: 'Wait', batch: 'Batch', other: 'Other' },
    steps: (n) => `${n} ${pl(n, { one: 'step', other: 'steps' })}`, failedN: (n) => `${n} failed`, newSteps: (n) => `${n} new`,
    lblAction: 'Action', lblResult: 'Result', copy: 'Copy', copied: 'Copied', pending: 'Waiting for the result…',
    stRunning: 'Running', stOk: 'Done', stFailed: 'Failed', stStale: 'No answer', waiting: 'waiting for you',
    settings: 'Settings', close: 'Close',
    allow: 'Let agents use this browser', allowHint: 'When off, agents cannot reach any tab in this browser.',
    tabs: (n) => n ? `${n} tab${n > 1 ? 's' : ''} under control` : 'No tab under control', release: 'Release tabs', releaseHint: 'Removes the debugging bar from every tab.',
    fileTitle: 'File access', fileOff: 'File uploads need file access', fileOn: 'Turn on',
    clearTitle: 'Clear activity', clearHint: (n) => n ? `${L.steps(n)} in the list` : 'Nothing to clear', clear: 'Clear',
    nowDoing: 'Now', lastStep: 'Last step', noClient: 'Argus session', units: { ms: 'ms', s: 's', m: 'm', h: 'h' },
  },
  ru: {
    working: 'Работает', idle: 'Готов', stopped: 'Остановлен', none: 'Нет сессии', setup: 'Не настроен', off: 'Выключен', attention: 'Ждёт тебя', loading: 'Подключение',
    stop: 'Остановить агента', stopping: 'Останавливаю…', stopHint: 'Останавливает все действия Argus на этом ПК. То же самое: Esc Esc.',
    stoppedTitle: 'Остановлен', stoppedHint: 'Продолжить: Ctrl+Alt+Shift+K или «Продолжить» на острове вверху экрана. Сам агент возобновить не может.',
    setupTitle: 'Argus не настроен на этом ПК', setupHint: 'Запусти install.cmd из релиза Argus (или argus --register-browser).', retry: 'Повторить',
    offTitle: 'Argus выключен', offHint: 'Агенты не смогут использовать этот браузер, пока ты не включишь его снова.', turnOn: 'Включить',
    noneTitle: 'Агент не подключён', noneHint: 'Запусти агента с Argus, и он появится здесь.',
    emptyTitle: 'Пока тихо', empty: 'Пока пусто. Когда агент работает на этом ПК, каждый шаг появится здесь.',
    noMatchTitle: 'Ничего не найдено', noMatchHint: 'Ни один шаг не подходит под текущие фильтры.', clearFilters: 'Сбросить фильтры',
    agents: 'Агенты', agentOnly: (n) => `Показать только: ${n}`, agentGone: 'отключён', agentHalted: 'остановлен',
    sumSteps: 'Шагов сегодня', sumFailed: 'Сбоев', sumTime: 'Время работы',
    fAll: 'Все', fProblems: 'Проблемы', filters: 'Фильтр шагов', search: 'Поиск по шагам', searchClear: 'Очистить поиск',
    kinds: { browser: 'Браузер', click: 'Клики', type: 'Ввод', key: 'Клавиши', see: 'Экран', window: 'Окна', shell: 'Команды', file: 'Файлы', wait: 'Ожидание', batch: 'Пакеты', other: 'Прочее' },
    steps: (n) => `${n} ${pl(n, { one: 'шаг', few: 'шага', many: 'шагов', other: 'шага' })}`, failedN: (n) => `Ошибок: ${n}`, newSteps: (n) => `Новых: ${n}`,
    lblAction: 'Действие', lblResult: 'Результат', copy: 'Копировать', copied: 'Скопировано', pending: 'Ждём результат…',
    stRunning: 'Выполняется', stOk: 'Готово', stFailed: 'Ошибка', stStale: 'Нет ответа', waiting: 'ждёт тебя',
    settings: 'Настройки', close: 'Закрыть',
    allow: 'Разрешить агентам этот браузер', allowHint: 'Когда выключено, агенты не достают ни до одной вкладки этого браузера.',
    tabs: (n) => n ? `Под управлением вкладок: ${n}` : 'Ни одна вкладка не под управлением', release: 'Отпустить вкладки', releaseHint: 'Убирает панель отладки со всех вкладок.',
    fileTitle: 'Доступ к файлам', fileOff: 'Для загрузки файлов нужен доступ к файлам', fileOn: 'Включить',
    clearTitle: 'Очистить действия', clearHint: (n) => n ? `В списке: ${L.steps(n)}` : 'Очищать нечего', clear: 'Очистить',
    nowDoing: 'Сейчас', lastStep: 'Последний шаг', noClient: 'Сессия Argus', units: { ms: 'мс', s: 'с', m: 'м', h: 'ч' },
  },
  uk: {
    working: 'Працює', idle: 'Готовий', stopped: 'Зупинено', none: 'Немає сесії', setup: 'Не налаштовано', off: 'Вимкнено', attention: 'Чекає на тебе', loading: 'Підключення',
    stop: 'Зупинити агента', stopping: 'Зупиняю…', stopHint: 'Зупиняє всі дії Argus на цьому ПК. Те саме: Esc Esc.',
    stoppedTitle: 'Зупинено', stoppedHint: 'Продовжити: Ctrl+Alt+Shift+K або «Продовжити» на острові вгорі екрана. Сам агент відновити не може.',
    setupTitle: 'Argus не налаштований на цьому ПК', setupHint: 'Запусти install.cmd з релізу Argus (або argus --register-browser).', retry: 'Повторити',
    offTitle: 'Argus вимкнено', offHint: 'Агенти не зможуть використовувати цей браузер, поки ти не ввімкнеш його знову.', turnOn: 'Увімкнути',
    noneTitle: 'Агент не підключений', noneHint: 'Запусти агента з Argus, і він з’явиться тут.',
    emptyTitle: 'Поки тихо', empty: 'Поки порожньо. Коли агент працює на цьому ПК, кожен крок з’явиться тут.',
    noMatchTitle: 'Нічого не знайдено', noMatchHint: 'Жоден крок не відповідає поточним фільтрам.', clearFilters: 'Скинути фільтри',
    agents: 'Агенти', agentOnly: (n) => `Показати лише: ${n}`, agentGone: 'відключений', agentHalted: 'зупинений',
    sumSteps: 'Кроків сьогодні', sumFailed: 'Збоїв', sumTime: 'Час роботи',
    fAll: 'Усі', fProblems: 'Проблеми', filters: 'Фільтр кроків', search: 'Пошук за кроками', searchClear: 'Очистити пошук',
    kinds: { browser: 'Браузер', click: 'Кліки', type: 'Введення', key: 'Клавіші', see: 'Екран', window: 'Вікна', shell: 'Команди', file: 'Файли', wait: 'Очікування', batch: 'Пакети', other: 'Інше' },
    steps: (n) => `${n} ${pl(n, { one: 'крок', few: 'кроки', many: 'кроків', other: 'кроку' })}`, failedN: (n) => `Помилок: ${n}`, newSteps: (n) => `Нових: ${n}`,
    lblAction: 'Дія', lblResult: 'Результат', copy: 'Копіювати', copied: 'Скопійовано', pending: 'Чекаємо на результат…',
    stRunning: 'Виконується', stOk: 'Готово', stFailed: 'Помилка', stStale: 'Немає відповіді', waiting: 'чекає на тебе',
    settings: 'Налаштування', close: 'Закрити',
    allow: 'Дозволити агентам цей браузер', allowHint: 'Коли вимкнено, агенти не мають доступу до жодної вкладки цього браузера.',
    tabs: (n) => n ? `Під керуванням вкладок: ${n}` : 'Жодна вкладка не під керуванням', release: 'Відпустити вкладки', releaseHint: 'Прибирає панель налагодження з усіх вкладок.',
    fileTitle: 'Доступ до файлів', fileOff: 'Для завантаження файлів потрібен доступ до файлів', fileOn: 'Увімкнути',
    clearTitle: 'Очистити дії', clearHint: (n) => n ? `У списку: ${L.steps(n)}` : 'Нічого очищати', clear: 'Очистити',
    nowDoing: 'Зараз', lastStep: 'Останній крок', noClient: 'Сесія Argus', units: { ms: 'мс', s: 'с', m: 'хв', h: 'год' },
  },
};
const L = T[lang0] || T.en;
document.documentElement.lang = T[lang0] ? lang0 : 'en';

const CLIENTS = { 'claude-code': 'Claude Code', 'claude-ai': 'Claude', claude: 'Claude', opencode: 'opencode', cursor: 'Cursor', codex: 'Codex' };
const clientName = (c) => CLIENTS[(c || '').toLowerCase()] || c || L.noClient;

// ---- tools --------------------------------------------------------------------------------------------------------

// Every Argus tool has an icon of its own; the filter chips group them by what they do.
const TOOL_ICON = {
  browser: 'browser', click: 'click', scroll: 'scroll', drag: 'drag', element: 'element', type: 'type', clipboard: 'clipboard', key: 'key',
  see: 'see', screenshot: 'screenshot', find: 'find', window: 'window', app: 'app', shell: 'shell', file: 'file', wait: 'wait',
  batch: 'batch', identity: 'identity', status: 'status',
};
const TOOL_KIND = {
  browser: 'browser', click: 'click', scroll: 'click', drag: 'click', element: 'click', type: 'type', clipboard: 'type', key: 'key',
  see: 'see', screenshot: 'see', find: 'see', window: 'window', app: 'window', shell: 'shell', file: 'file', wait: 'wait', batch: 'batch',
};
const KIND_ORDER = ['browser', 'click', 'type', 'key', 'see', 'window', 'shell', 'file', 'wait', 'batch', 'other'];
const KIND_ICON = { browser: 'browser', click: 'click', type: 'type', key: 'key', see: 'see', window: 'window', shell: 'shell', file: 'file', wait: 'wait', batch: 'batch', other: 'default' };

const TEAL = '#2dd4bf';
const GAP_MS = 90 * 1000;            // steps of one agent closer than this belong to one run
const STALE_MS = 10 * 60 * 1000;     // a step still "running" after this long has lost its answer
const safeColor = (c) => (/^#[0-9a-f]{3,8}$/i.test(c || '') ? c : '');

// ---- helpers ------------------------------------------------------------------------------------------------------

function el(tag, cls, text) {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text !== undefined) e.textContent = text;
  return e;
}

function icon(id, cls = 'ico') {
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('class', cls);
  svg.setAttribute('aria-hidden', 'true');
  const use = document.createElementNS(SVG_NS, 'use');
  use.setAttribute('href', '#' + id);
  svg.append(use);
  return svg;
}

function setUse(svg, id) {
  const use = svg.firstChild;
  const href = '#' + id;
  if (use.getAttribute('href') !== href) use.setAttribute('href', href);
}

function setText(node, text) {
  if (node.textContent !== text) node.textContent = text;
}

// Keyboard shortcuts inside a sentence are drawn as keycaps.
const KEYS_RE = /(Ctrl\+Alt\+Shift\+K|Esc Esc)/;
function richInto(node, text) {
  if (node.dataset.rich === text) return;
  node.dataset.rich = text;
  node.replaceChildren();
  text.split(KEYS_RE).forEach((part, n) => {
    if (n % 2) node.append(el('kbd', '', part));
    else if (part) node.append(part);
  });
}

// Puts `wanted` (elements, in order) under `parent` touching only what has to move; nodes not wanted are removed.
function syncChildren(parent, wanted) {
  let cursor = parent.firstElementChild;
  for (const node of wanted) {
    if (node === cursor) cursor = cursor.nextElementSibling;
    else parent.insertBefore(node, cursor);
  }
  while (cursor) {
    const next = cursor.nextElementSibling;
    cursor.remove();
    cursor = next;
  }
}

function fmtDur(ms, live) {
  const u = L.units;
  if (ms < 1000) return live ? `0 ${u.s}` : `${Math.max(0, Math.round(ms))} ${u.ms}`;
  const s = Math.floor(ms / 1000);
  if (!live && ms < 10000) return `${(ms / 1000).toFixed(1)} ${u.s}`;
  if (s < 60) return `${s} ${u.s}`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}${u.m} ${String(s % 60).padStart(2, '0')}${u.s}`;
  return `${Math.floor(m / 60)}${u.h} ${String(m % 60).padStart(2, '0')}${u.m}`;
}

const clockShort = (t) => new Date(t).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
function stamp(t, seconds) {
  const d = new Date(t);
  const time = d.toLocaleTimeString([], seconds ? { hour: '2-digit', minute: '2-digit', second: '2-digit' } : { hour: '2-digit', minute: '2-digit' });
  return d.toDateString() === new Date().toDateString() ? time : `${d.toLocaleDateString([], { day: 'numeric', month: 'short' })}, ${time}`;
}

const reduceMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

function pulse(node, cls, ms) {
  node.classList.remove(cls);
  void node.offsetWidth; // restart the animation
  node.classList.add(cls);
  setTimeout(() => node.classList.remove(cls), ms);
}

// ---- state --------------------------------------------------------------------------------------------------------

let state = { feed: [], sessions: [], enabled: true, bridge: false, problem: '', attached: [] };
let loaded = false;                  // the first snapshot has arrived
const ui = { agent: '', filter: 'all', q: '' };
const expanded = new Set();          // step keys opened by the person
const collapsedRuns = new Set();     // run ids folded by the person
const fresh = new Set();             // keys that arrived since the last render (they animate in)
let stopping = false;
let stoppingUntil = 0;
let fileAccessMissing = false;
let sheetOpen = false;
let sheetReturn = null;
let newCount = 0;                    // steps that arrived while the list was scrolled away from the top
let scrollTopPending = false;
let statRuns = [];

let port = null;
function connect() {
  try { port = chrome.runtime.connect({ name: 'panel' }); } catch { port = null; return; }
  const mine = port;
  mine.onMessage.addListener(onMessage);
  mine.onDisconnect.addListener(() => {
    void chrome.runtime.lastError;
    if (port === mine) port = null;
    setTimeout(connect, 600); // the extension's worker restarted: ask again, it answers with a fresh snapshot
  });
}
function send(m) {
  try { if (!port) connect(); if (port) port.postMessage(m); } catch { /* reconnecting */ }
}

function onMessage(m) {
  if (m.type === 'snapshot') {
    state = { ...state, ...m, feed: Array.isArray(m.feed) ? m.feed : [] };
    loaded = true;
  } else if (m.type === 'status') {
    state = { ...state, ...m, feed: state.feed };
    loaded = true;
  } else if (m.type === 'item' && m.item) {
    const at = state.feed.findLastIndex((x) => x.key === m.item.key);
    if (at >= 0) state.feed[at] = m.item;
    else { state.feed.push(m.item); fresh.add(m.item.key); }
    if (state.feed.length > 200) state.feed = state.feed.slice(-200);
  } else return;
  queueRender();
}

// ---- derived data -------------------------------------------------------------------------------------------------

const views = new WeakMap();
function view(i) {
  let v = views.get(i);
  if (v) return v;
  const tool = String(i.tool || '');
  const text = String(i.text || '');
  const result = String(i.result || '').replace(/^ERROR:\s*/, '');
  const label = i.agent || clientName(i.client);
  v = {
    tool, result, label,
    what: text.startsWith(tool) ? text.slice(tool.length).replace(/^\s*·\s*/, '') : text,
    color: safeColor(i.color),
    kind: TOOL_KIND[tool] || 'other',
    icon: TOOL_ICON[tool] || 'default',
    hay: `${tool} ${text} ${result} ${label}`.toLowerCase(),
  };
  views.set(i, v);
  return v;
}

function stepState(i, now) {
  if (i.state === 'running') return now - i.at > STALE_MS ? 'stale' : 'running';
  if (i.state === 'failed' && /^waiting for your approval/.test(i.result || '')) return 'waiting';
  return i.state;
}
const isProblem = (st) => st === 'failed' || st === 'waiting' || st === 'stale';

// One entry per agent: the connected sessions first, then agents that only remain in the feed.
function collectAgents(rows, now) {
  const map = new Map();
  const get = (label) => {
    let a = map.get(label);
    if (!a) { a = { label, color: '', ownColor: false, sessions: 0, halted: false, connected: false, running: false, waiting: false }; map.set(label, a); }
    return a;
  };
  for (const s of state.sessions) {
    const a = get(s.name || clientName(s.client));
    a.sessions++;
    a.connected = true;
    if (s.halted) a.halted = true;
    const c = safeColor(s.color);
    if (c && !a.ownColor) { a.color = c; a.ownColor = true; }
  }
  const last = new Map();
  for (const r of rows) {
    const a = get(r.v.label);
    if (r.v.color && !a.ownColor) a.color = r.v.color;
    if (r.st === 'running') a.running = true;
    last.set(r.v.label, r);
  }
  for (const [label, r] of last) if (r.st === 'waiting' && now - r.i.at < STALE_MS) map.get(label).waiting = true;
  const list = [...map.values()];
  for (const a of list) if (!a.color) a.color = TEAL;
  return list;
}

const endOf = (r, now) => (r.st === 'running' ? now : r.i.at + (r.i.ms || 0));

// Consecutive steps of one agent, close in time, form a run.
function buildRuns(list, now) {
  const runs = [];
  let cur = null;
  for (const r of list) {
    const end = endOf(r, now);
    if (!cur || cur.label !== r.v.label || r.i.at - cur.end > GAP_MS) {
      cur = { id: r.i.key, label: r.v.label, start: r.i.at, end, fixedEnd: r.i.at, rows: [], failed: 0, live: false };
      runs.push(cur);
    }
    cur.rows.push(r);
    if (end > cur.end) cur.end = end;
    if (r.st === 'running') cur.live = true;
    else if (end > cur.fixedEnd) cur.fixedEnd = end;
    if (r.st === 'failed') cur.failed++;
  }
  return runs;
}

const runSpan = (run, now) => Math.max(0, (run.live ? Math.max(run.fixedEnd, now) : run.fixedEnd) - run.start);
const runMeta = (run, now) => `${L.steps(run.rows.length)} · ${fmtDur(runSpan(run, now), run.live)}`;
const workedText = (now) => fmtDur(statRuns.reduce((sum, run) => sum + runSpan(run, now), 0), statRuns.some((run) => run.live));

// ---- rendering ----------------------------------------------------------------------------------------------------

let raf = 0;
function queueRender() {
  if (!raf) raf = requestAnimationFrame(render);
}

let agentColors = new Map();
const agentColor = (label) => agentColors.get(label) || TEAL;

function render() {
  raf = 0;
  const now = Date.now();
  const rows = state.feed.map((i) => ({ i, v: view(i), st: stepState(i, now) }));
  const agents = collectAgents(rows, now);
  agentColors = new Map(agents.map((a) => [a.label, a.color]));

  if (ui.agent && !agents.some((a) => a.label === ui.agent)) ui.agent = '';
  if (ui.filter.startsWith('kind:') && !rows.some((r) => r.v.kind === ui.filter.slice(5))) ui.filter = 'all';
  const keys = new Set(state.feed.map((i) => i.key));
  for (const k of expanded) if (!keys.has(k)) expanded.delete(k);
  for (const k of collapsedRuns) if (!keys.has(k)) collapsedRuns.delete(k);

  const halted = state.sessions.some((s) => s.halted);
  const running = rows.some((r) => r.st === 'running');
  const attention = agents.some((a) => a.waiting);
  const hasSessions = state.sessions.length > 0;
  const mode = !loaded ? 'loading' : !state.bridge ? 'setup' : !state.enabled ? 'off' : halted ? 'stopped'
    : !hasSessions ? 'none' : attention ? 'attention' : running ? 'working' : 'idle';
  if (halted) stopping = false;

  // what the filters leave
  const byAgent = ui.agent ? rows.filter((r) => r.v.label === ui.agent) : rows;
  const q = ui.q.trim().toLowerCase();
  const searched = q ? byAgent.filter((r) => r.v.hay.includes(q)) : byAgent;
  const counts = { all: searched.length, problems: 0, kinds: {} };
  for (const r of searched) {
    if (isProblem(r.st)) counts.problems++;
    counts.kinds[r.v.kind] = (counts.kinds[r.v.kind] || 0) + 1;
  }
  const shown = ui.filter === 'all' ? searched
    : ui.filter === 'problems' ? searched.filter((r) => isProblem(r.st))
    : searched.filter((r) => r.v.kind === ui.filter.slice(5));

  // today's numbers follow the agent filter only
  const dayStart = new Date().setHours(0, 0, 0, 0);
  const today = byAgent.filter((r) => r.i.at >= dayStart);
  statRuns = buildRuns(today, now);
  const failedToday = today.reduce((n, r) => n + (r.st === 'failed' ? 1 : 0), 0);

  document.body.classList.toggle('loading', !loaded);
  if (ui.agent) document.body.style.setProperty('--accent', agentColor(ui.agent));
  else document.body.style.removeProperty('--accent');

  renderHeader(mode);
  renderHero(mode, rows, now);
  renderAgents(agents);
  renderStop(loaded && state.bridge && !halted && hasSessions, running && hasSessions, hasSessions);

  const hasFeed = state.feed.length > 0;
  const blocker = mode === 'setup' || mode === 'off' || mode === 'stopped' ? mode : '';
  const showNotice = !!blocker && hasFeed;
  renderCard($('notice'), showNotice ? cardSpec(blocker) : null, true);
  $('notice').hidden = !showNotice;

  const emptyKind = !loaded ? '' : !hasFeed ? (blocker || (mode === 'none' ? 'none' : 'empty')) : shown.length ? '' : 'nomatch';
  renderCard($('empty'), emptyKind ? cardSpec(emptyKind) : null, false);
  $('empty').hidden = !emptyKind;

  $('summary').hidden = !loaded || !hasFeed;
  setText($('sSteps'), today.length.toLocaleString());
  setText($('sFail'), failedToday.toLocaleString());
  setText($('sTime'), workedText(now));
  $('sFailBtn').classList.toggle('bad', failedToday > 0);
  $('sFailBtn').disabled = failedToday === 0 && ui.filter !== 'problems';
  $('sFailBtn').setAttribute('aria-pressed', String(ui.filter === 'problems'));

  $('toolbar').hidden = !loaded || !hasFeed;
  renderChips(counts);

  const created = reconcileTimeline(buildRuns(shown, now), now);
  const feed = $('feed');
  if (scrollTopPending) { feed.scrollTop = 0; scrollTopPending = false; newCount = 0; }
  else if (created && feed.scrollTop > 80) newCount += created;
  fresh.clear();
  updateJump();

  renderFooter();
}

function renderHeader(mode) {
  const pill = $('state');
  pill.dataset.mode = mode;
  setText($('stateText'), L[mode]);
}

// ---- the island: the agent in focus and what it is doing ----

function renderHero(mode, rows, now) {
  const hero = $('hero');
  hero.dataset.mode = mode;
  // The step in focus: the one running now, else one waiting for the person, else the latest.
  let focus = null;
  for (let k = rows.length - 1; k >= 0 && !focus; k--) if (rows[k].st === 'running') focus = rows[k];
  for (let k = rows.length - 1; k >= 0 && !focus; k--) if (rows[k].st === 'waiting' && now - rows[k].i.at < STALE_MS) focus = rows[k];
  if (!focus && rows.length) focus = rows[rows.length - 1];
  hero.style.setProperty('--c', focus ? agentColor(focus.v.label) : TEAL);
  hero.classList.toggle('has-agent', !!focus);
  setText($('heroTitle'), focus ? focus.v.label : '');
  hero.querySelector('.hero-main').hidden = !focus; // with nothing to show, the card below explains the state
  let line = '';
  if (focus) {
    const act = [focus.v.tool, focus.v.what].filter(Boolean).join(' · ');
    if (focus.st === 'running') line = `${L.nowDoing}: ${act}`;
    else if (focus.st === 'waiting') line = `${L.waiting} · ${act}`;
    else line = `${L.lastStep} ${clockShort(focus.i.at)} · ${act}`;
  }
  setText($('heroNow'), line);
  $('heroNow').hidden = !line;
}

// ---- agents strip ----

const agentRecs = new Map();
function renderAgents(agents) {
  const host = $('agents');
  host.hidden = !loaded || agents.length === 0;
  const seen = new Set();
  const wanted = [];
  for (const a of agents) {
    let rec = agentRecs.get(a.label);
    if (!rec) {
      const b = el('button', 'agent');
      b.type = 'button';
      b.dataset.label = a.label;
      const flag = icon('i-stop', 'ico a-flag');
      const name = el('span', 'a-name');
      const n = el('span', 'a-n');
      b.append(el('span', 'a-dot'), name, n, flag);
      rec = { el: b, name, n, flag };
      agentRecs.set(a.label, rec);
    }
    seen.add(a.label);
    const b = rec.el;
    b.style.setProperty('--c', a.color);
    b.classList.toggle('live', a.running);
    b.classList.toggle('gone', !a.connected);
    b.classList.toggle('halted', a.halted);
    b.classList.toggle('waiting', a.waiting && !a.halted);
    b.setAttribute('aria-pressed', String(ui.agent === a.label));
    setText(rec.name, a.label);
    setText(rec.n, a.sessions > 1 ? `×${a.sessions}` : '');
    rec.n.hidden = a.sessions < 2;
    rec.flag.toggleAttribute('hidden', !(a.halted || a.waiting));
    if (!rec.flag.hasAttribute('hidden')) setUse(rec.flag, a.halted ? 'i-stop' : 'i-alert');
    const status = a.halted ? L.agentHalted : a.waiting ? L.waiting : !a.connected ? L.agentGone : '';
    const text = status ? `${L.agentOnly(a.label)} — ${status}` : L.agentOnly(a.label);
    b.title = text;
    b.setAttribute('aria-label', text);
    wanted.push(b);
  }
  for (const k of [...agentRecs.keys()]) if (!seen.has(k)) agentRecs.delete(k);
  syncChildren(host, wanted);
}

// ---- stop button ----

function renderStop(show, hot, hasSessions) {
  const b = $('stop');
  b.hidden = !show;
  b.disabled = !hasSessions || stopping;
  b.classList.toggle('hot', hot);
  b.classList.toggle('busy', stopping);
  setText($('stopTitle'), stopping ? L.stopping : L.stop);
  richInto($('stopHint'), L.stopHint);
  b.title = L.stopHint;
}

// ---- notices and illustrated states ----

const NOTE_ICON = { setup: 'i-plug', off: 'i-power', stopped: 'i-stop' };

function clearFilters() {
  ui.agent = '';
  ui.filter = 'all';
  ui.q = '';
  $('q').value = '';
  $('qClear').hidden = true;
  onFilterChange();
}

function cardSpec(kind) {
  switch (kind) {
    case 'setup': return { kind, title: L.setupTitle, hint: L.setupHint, problem: state.problem || '', action: { label: L.retry, run: () => send({ type: 'retry' }) } };
    case 'off': return { kind, title: L.offTitle, hint: L.offHint, action: { label: L.turnOn, primary: true, run: () => send({ type: 'setEnabled', enabled: true }) } };
    case 'stopped': return { kind, title: L.stoppedTitle, hint: L.stoppedHint };
    case 'none': return { kind, title: L.noneTitle, hint: L.noneHint };
    case 'nomatch': return { kind, title: L.noMatchTitle, hint: L.noMatchHint, action: { label: L.clearFilters, run: clearFilters } };
    default: return { kind: 'empty', title: L.emptyTitle, hint: L.empty };
  }
}

function renderCard(host, spec, compact) {
  const sig = spec ? [spec.kind, spec.title, spec.hint, spec.problem || '', spec.action ? spec.action.label : ''].join('\u0001') : '';
  if (host.dataset.sig === sig) return;
  host.dataset.sig = sig;
  host.replaceChildren();
  if (!spec) { delete host.dataset.kind; return; }
  host.dataset.kind = spec.kind;
  const title = el('b', '', spec.title);
  const hint = el('p');
  richInto(hint, spec.hint);
  const problem = spec.problem ? el('div', 'problem', spec.problem) : null;
  let action = null;
  if (spec.action) {
    action = el('button', 'btn' + (compact ? ' small' : '') + (spec.action.primary ? ' primary' : ''), spec.action.label);
    action.type = 'button';
    action.addEventListener('click', spec.action.run);
  }
  if (compact) {
    const ico = el('span', 'n-ico');
    ico.append(icon(NOTE_ICON[spec.kind] || 'i-alert'));
    const body = el('div', 'n-body');
    body.append(title, hint);
    if (problem) body.append(problem);
    if (action) body.append(action);
    host.append(ico, body);
  } else {
    host.append(title, hint);
    if (problem) host.append(problem);
    if (action) host.append(action);
  }
}

// ---- filter chips ----

const chipRecs = new Map();
function renderChips(counts) {
  const specs = [{ id: 'all', label: L.fAll, n: counts.all, icon: '' }];
  if (counts.problems || ui.filter === 'problems') specs.push({ id: 'problems', label: L.fProblems, n: counts.problems, icon: 'i-alert', hot: counts.problems > 0 });
  for (const k of KIND_ORDER) {
    const n = counts.kinds[k] || 0;
    if (n || ui.filter === 'kind:' + k) specs.push({ id: 'kind:' + k, label: L.kinds[k], n, icon: 't-' + KIND_ICON[k] });
  }
  const seen = new Set();
  const wanted = [];
  for (const s of specs) {
    let rec = chipRecs.get(s.id);
    if (!rec) {
      const b = el('button', 'chip');
      b.type = 'button';
      b.dataset.f = s.id;
      const ic = icon('i-alert');
      const lbl = el('span');
      const n = el('span', 'n');
      b.append(ic, lbl, n);
      rec = { el: b, ic, lbl, n };
      chipRecs.set(s.id, rec);
    }
    seen.add(s.id);
    rec.ic.toggleAttribute('hidden', !s.icon);
    if (s.icon) setUse(rec.ic, s.icon);
    setText(rec.lbl, s.label);
    setText(rec.n, String(s.n));
    rec.el.classList.toggle('hot', !!s.hot);
    rec.el.setAttribute('aria-pressed', String(ui.filter === s.id));
    wanted.push(rec.el);
  }
  for (const k of [...chipRecs.keys()]) if (!seen.has(k)) chipRecs.delete(k);
  syncChildren($('chips'), wanted);
}

// ---- timeline ----

const runRecs = new Map();
const stepRecs = new Map();
let liveSteps = new Set();
let liveRuns = new Set();

function createRun(id) {
  const li = el('li', 'run');
  li.dataset.id = id;
  const head = el('button', 'run-head nav');
  head.type = 'button';
  const name = el('span', 'run-name');
  const time = el('span', 'run-time');
  const fail = el('span', 'run-fail');
  const meta = el('span', 'run-meta');
  const end = el('span', 'run-end');
  end.append(fail, meta);
  head.append(el('span', 'run-dot'), name, time, end, icon('i-chevron', 'ico chev'));
  const list = el('ol', 'steps');
  li.append(head, list);
  return { id, el: li, head, name, time, fail, meta, list, sig: '', run: null };
}

function updateRun(rec, run, color, collapsed, now) {
  rec.run = run;
  const sig = [run.label, color, run.rows.length, run.failed, run.live, collapsed, run.start].join('\u0001');
  if (sig !== rec.sig) {
    rec.sig = sig;
    rec.el.style.setProperty('--c', color);
    rec.el.classList.toggle('live', run.live);
    rec.el.classList.toggle('collapsed', collapsed);
    rec.head.setAttribute('aria-expanded', String(!collapsed));
    setText(rec.name, run.label);
    setText(rec.time, stamp(run.start));
    rec.fail.hidden = run.failed === 0;
    setText(rec.fail, run.failed ? L.failedN(run.failed) : '');
    rec.head.title = `${run.label} · ${stamp(run.start)}`;
  }
  setText(rec.meta, runMeta(run, now));
}

function createStep(key) {
  const li = el('li', 'step');
  li.dataset.key = key;
  const head = el('button', 'step-head nav');
  head.type = 'button';
  head.setAttribute('aria-expanded', 'false');
  const tile = el('span', 'tile');
  const ic = icon('t-default');
  const badge = el('i', 'badge');
  const bi = icon('i-x');
  badge.append(bi);
  tile.append(ic, badge);
  const main = el('span', 'main');
  const line = el('span', 'line1');
  const tool = el('span', 'tool');
  const what = el('span', 'what');
  line.append(tool, what);
  const res = el('span', 'res');
  main.append(line, res);
  const aside = el('span', 'aside');
  const dur = el('span', 'dur');
  aside.append(dur, icon('i-chevron', 'ico chev'));
  head.append(tile, main, aside);
  const detail = el('div', 'detail');
  detail.inert = true;
  const inner = el('div', 'detail-in');
  const body = el('div', 'detail-body');
  inner.append(body);
  detail.append(inner);
  li.append(head, detail);
  return { key, el: li, head, ic, bi, tool, what, res, dur, detail, body, sig: '', detailSig: '', row: null, color: '', open: false, live: false, at: 0, liveFact: null };
}

function resultPreview(row) {
  const { v, st } = row;
  if (st === 'running') return '';
  if (st === 'stale') return L.stStale;
  if (st === 'waiting') {
    const m = /^waiting for your approval in (.+)$/.exec(v.result);
    return m ? `${L.waiting} · ${m[1]}` : L.waiting;
  }
  return v.result;
}

function durLabel(row, now) {
  if (row.st === 'running') return fmtDur(now - row.i.at, true);
  if (row.st === 'stale') return '';
  return row.i.ms !== undefined ? fmtDur(row.i.ms) : clockShort(row.i.at);
}

function stateLabel(st) {
  return st === 'running' ? L.stRunning : st === 'ok' ? L.stOk : st === 'failed' ? L.stFailed : st === 'waiting' ? L.waiting : L.stStale;
}

function updateStep(rec, row, color, now) {
  const { i, v, st } = row;
  rec.row = row;
  rec.color = color;
  rec.at = i.at;
  rec.live = st === 'running';
  if (!rec.live) rec.liveFact = null;
  const sig = [st, color, v.label, i.text, i.result, i.ms].join('\u0001');
  if (sig !== rec.sig) {
    const before = rec.el.dataset.state;
    const known = rec.sig !== '';
    rec.sig = sig;
    rec.el.dataset.state = st;
    rec.el.style.setProperty('--c', color);
    setUse(rec.ic, 't-' + v.icon);
    setUse(rec.bi, st === 'failed' ? 'i-x' : st === 'waiting' ? 'i-bang' : 'i-dash');
    setText(rec.tool, v.tool);
    setText(rec.what, v.what);
    rec.what.title = i.text || '';
    setText(rec.res, resultPreview(row));
    if (known && before !== st && (st === 'failed' || st === 'waiting')) pulse(rec.el, 'flash', 1000);
  }
  setText(rec.dur, durLabel(row, now));
  syncOpen(rec);
}

function syncOpen(rec) {
  const want = expanded.has(rec.key);
  if (want !== rec.open || (want && rec.detailSig !== rec.sig)) {
    rec.open = want;
    applyOpen(rec, want);
  }
}

function applyOpen(rec, open) {
  rec.el.classList.toggle('open', open);
  rec.head.setAttribute('aria-expanded', String(open));
  rec.detail.inert = !open;
  if (open && rec.detailSig !== rec.sig) {
    rec.detailSig = rec.sig;
    fillDetail(rec);
  }
}

function fillDetail(rec) {
  const { i, v, st } = rec.row;
  const body = rec.body;
  body.replaceChildren();

  const action = el('div', 'blk');
  action.append(el('div', 'lbl', L.lblAction), el('div', 'txt', i.text || v.tool));

  const result = el('div', 'blk res');
  const resultBox = el('div', st === 'running' || !v.result ? 'txt soft' : 'txt', st === 'running' ? L.pending : v.result || '—');
  result.append(el('div', 'lbl', L.lblResult), resultBox);

  const facts = el('div', 'facts');
  const who = el('span', 'fact');
  const dot = el('span', 'a-dot');
  dot.style.setProperty('--c', rec.color);
  who.append(dot, document.createTextNode(v.label));
  facts.append(who, el('span', 'fact', stamp(i.at, true)));
  if (st === 'running') {
    rec.liveFact = el('span', 'fact', fmtDur(Date.now() - i.at, true));
    facts.append(rec.liveFact);
  } else if (i.ms !== undefined) {
    facts.append(el('span', 'fact', fmtDur(i.ms)));
  }
  facts.append(el('span', 'fact st', stateLabel(st)));
  const copy = el('button', 'btn small copy');
  copy.type = 'button';
  copy.append(icon('i-copy'), document.createTextNode(L.copy));
  facts.append(copy);

  body.append(action, result, facts);
}

function markEnter(node) {
  if (reduceMotion()) return;
  node.classList.add('enter');
  setTimeout(() => node.classList.remove('enter'), 400);
}

// Keeps the DOM in step with the model: nodes are matched by key, created when new, moved only when out of place and
// dropped when gone, so expanded steps, focus and the scroll position survive every update.
function reconcileTimeline(runs, now) {
  const animate = fresh.size > 0;
  const keepRuns = new Set();
  const keepSteps = new Set();
  const wantedRuns = [];
  const nextLiveSteps = new Set();
  const nextLiveRuns = new Set();
  let created = 0;

  for (let r = runs.length - 1; r >= 0; r--) { // newest run first
    const run = runs[r];
    const collapsed = collapsedRuns.has(run.id);
    const color = agentColor(run.label);
    let rec = runRecs.get(run.id);
    const newRun = !rec;
    if (newRun) {
      rec = createRun(run.id);
      runRecs.set(run.id, rec);
      if (animate && run.rows.some((x) => fresh.has(x.i.key))) markEnter(rec.el);
    }
    keepRuns.add(run.id);
    updateRun(rec, run, color, collapsed, now);
    if (run.live) nextLiveRuns.add(rec);
    wantedRuns.push(rec.el);
    rec.list.hidden = collapsed;

    const wantedSteps = [];
    if (!collapsed) {
      for (let k = run.rows.length - 1; k >= 0; k--) { // newest step first
        const row = run.rows[k];
        const key = row.i.key;
        let s = stepRecs.get(key);
        if (!s) {
          s = createStep(key);
          stepRecs.set(key, s);
          if (animate && fresh.has(key)) {
            created++;
            if (!newRun) markEnter(s.el);
          }
        }
        keepSteps.add(key);
        updateStep(s, row, color, now);
        if (s.live) nextLiveSteps.add(s);
        wantedSteps.push(s.el);
      }
    }
    syncChildren(rec.list, wantedSteps);
  }
  syncChildren($('runs'), wantedRuns);

  for (const k of [...stepRecs.keys()]) if (!keepSteps.has(k)) stepRecs.delete(k);
  for (const k of [...runRecs.keys()]) if (!keepRuns.has(k)) runRecs.delete(k);
  liveSteps = nextLiveSteps;
  liveRuns = nextLiveRuns;
  return created;
}

function updateJump() {
  $('jump').hidden = newCount === 0;
  if (newCount) setText($('jumpText'), L.newSteps(newCount));
}

// ---- footer and settings sheet ----

function renderFooter() {
  const n = state.attached.length;
  setText($('tabsText'), L.tabs(n));
  $('tabsInfo').classList.toggle('on', n > 0);
  const pip = $('pip');
  pip.hidden = state.enabled && !fileAccessMissing;
  pip.classList.toggle('red', !state.enabled);

  $('enabled').checked = state.enabled;
  setText($('tabsLabel'), L.tabs(n));
  $('release').disabled = n === 0;
  $('fileRow').hidden = !fileAccessMissing;
  setText($('clearHint'), L.clearHint(state.feed.length));
  $('clear').disabled = state.feed.length === 0;
}

function setSheet(open) {
  if (open === sheetOpen) return;
  sheetOpen = open;
  $('sheet').classList.toggle('on', open);
  $('sheet').inert = !open;
  $('scrim').classList.toggle('on', open);
  $('app').inert = open; // keeps focus and clicks inside the sheet while it is open
  $('settingsBtn').setAttribute('aria-expanded', String(open));
  if (open) {
    sheetReturn = document.activeElement;
    refreshFileAccess();
    $('sheetClose').focus();
  } else {
    const back = sheetReturn && sheetReturn.isConnected ? sheetReturn : $('settingsBtn');
    back.focus();
  }
}

function refreshFileAccess() {
  const api = chrome.extension && chrome.extension.isAllowedFileSchemeAccess;
  if (!api) return;
  chrome.extension.isAllowedFileSchemeAccess((allowed) => {
    if (fileAccessMissing === !allowed) return;
    fileAccessMissing = !allowed;
    queueRender();
  });
}

// ---- interaction --------------------------------------------------------------------------------------------------

function onFilterChange() {
  scrollTopPending = true;
  queueRender();
}

function toggleStep(rec) {
  if (expanded.has(rec.key)) expanded.delete(rec.key);
  else expanded.add(rec.key);
  syncOpen(rec);
}

async function copyText(text) {
  try { await navigator.clipboard.writeText(text); return true; } catch { /* fall back below */ }
  const area = el('textarea');
  area.value = text;
  area.setAttribute('readonly', '');
  area.style.cssText = 'position:fixed;top:0;left:0;opacity:0';
  document.body.append(area);
  area.select();
  let ok = false;
  try { ok = document.execCommand('copy'); } catch { ok = false; }
  area.remove();
  return ok;
}

async function copyStep(rec, button) {
  const { i, v } = rec.row;
  const ok = await copyText([i.text || v.tool, v.result].filter(Boolean).join('\n'));
  if (!ok) return;
  button.replaceChildren(icon('i-check'), document.createTextNode(L.copied));
  setTimeout(() => { if (button.isConnected) button.replaceChildren(icon('i-copy'), document.createTextNode(L.copy)); }, 1400);
}

$('runs').addEventListener('click', (e) => {
  const copy = e.target.closest('.copy');
  if (copy) {
    const rec = stepRecs.get(copy.closest('.step').dataset.key);
    if (rec) copyStep(rec, copy);
    return;
  }
  const stepHead = e.target.closest('.step-head');
  if (stepHead) {
    const rec = stepRecs.get(stepHead.parentElement.dataset.key);
    if (rec) toggleStep(rec);
    return;
  }
  const runHead = e.target.closest('.run-head');
  if (runHead) {
    const id = runHead.parentElement.dataset.id;
    if (collapsedRuns.has(id)) collapsedRuns.delete(id);
    else collapsedRuns.add(id);
    queueRender();
  }
});

// Arrow keys walk through the run headers and steps.
$('feed').addEventListener('keydown', (e) => {
  if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(e.key)) return;
  const cur = e.target.closest('.nav');
  if (!cur) return;
  const all = [...$('feed').querySelectorAll('.nav')];
  const at = all.indexOf(cur);
  const next = e.key === 'Home' ? 0 : e.key === 'End' ? all.length - 1 : e.key === 'ArrowDown' ? Math.min(all.length - 1, at + 1) : Math.max(0, at - 1);
  if (all[next]) { e.preventDefault(); all[next].focus(); }
});

$('feed').addEventListener('scroll', () => {
  if (newCount && $('feed').scrollTop < 40) { newCount = 0; updateJump(); }
}, { passive: true });

$('jump').addEventListener('click', () => {
  $('feed').scrollTo({ top: 0, behavior: reduceMotion() ? 'auto' : 'smooth' });
  newCount = 0;
  updateJump();
});

$('agents').addEventListener('click', (e) => {
  const b = e.target.closest('.agent');
  if (!b) return;
  ui.agent = ui.agent === b.dataset.label ? '' : b.dataset.label;
  onFilterChange();
});

$('chips').addEventListener('click', (e) => {
  const b = e.target.closest('.chip');
  if (!b) return;
  ui.filter = ui.filter === b.dataset.f ? 'all' : b.dataset.f;
  onFilterChange();
});

$('sFailBtn').addEventListener('click', () => {
  ui.filter = ui.filter === 'problems' ? 'all' : 'problems';
  onFilterChange();
});

$('q').addEventListener('input', (e) => {
  ui.q = e.target.value;
  $('qClear').hidden = !ui.q;
  onFilterChange();
});
$('q').addEventListener('keydown', (e) => {
  if (e.key !== 'Escape') return;
  if ($('q').value) { $('q').value = ''; ui.q = ''; $('qClear').hidden = true; onFilterChange(); }
  else $('q').blur();
  e.preventDefault();
});
$('qClear').addEventListener('click', () => {
  $('q').value = '';
  ui.q = '';
  $('qClear').hidden = true;
  onFilterChange();
  $('q').focus();
});

// The strips scroll sideways; a mouse wheel should be able to move them.
for (const strip of [$('agents'), $('chips')]) {
  strip.addEventListener('wheel', (e) => {
    if (e.shiftKey || !e.deltaY || strip.scrollWidth <= strip.clientWidth) return;
    strip.scrollLeft += e.deltaY;
    e.preventDefault();
  }, { passive: false });
}

document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape' && sheetOpen) { e.preventDefault(); setSheet(false); return; }
  if (e.key === '/' && !sheetOpen && !e.ctrlKey && !e.metaKey && !e.altKey && !/^(INPUT|TEXTAREA)$/.test(document.activeElement.tagName)) {
    e.preventDefault();
    $('q').focus();
  }
});

$('stop').addEventListener('click', () => {
  stopping = true;
  stoppingUntil = Date.now() + 2500;
  send({ type: 'stop' });
  queueRender();
});
$('settingsBtn').addEventListener('click', () => setSheet(!sheetOpen));
$('sheetClose').addEventListener('click', () => setSheet(false));
$('scrim').addEventListener('click', () => setSheet(false));
$('release').addEventListener('click', () => send({ type: 'release' }));
$('clear').addEventListener('click', () => send({ type: 'clear' }));
$('fileOn').addEventListener('click', () => send({ type: 'fileAccess' }));
$('enabled').addEventListener('change', (e) => send({ type: 'setEnabled', enabled: e.target.checked }));

// ---- start --------------------------------------------------------------------------------------------------------

function applyStatic() {
  $('q').placeholder = L.search;
  $('q').setAttribute('aria-label', L.search);
  $('qClear').setAttribute('aria-label', L.searchClear);
  $('qClear').title = L.searchClear;
  $('chips').setAttribute('aria-label', L.filters);
  $('agents').setAttribute('aria-label', L.agents);
  setText($('sStepsL'), L.sumSteps);
  setText($('sFailL'), L.sumFailed);
  setText($('sTimeL'), L.sumTime);
  $('settingsBtn').setAttribute('aria-label', L.settings);
  $('settingsBtn').title = L.settings;
  $('sheetClose').setAttribute('aria-label', L.close);
  $('sheetClose').title = L.close;
  setText($('sheetTitle'), L.settings);
  setText($('allowLabel'), L.allow);
  setText($('allowHint'), L.allowHint);
  setText($('releaseHint'), L.releaseHint);
  setText($('release'), L.release);
  setText($('fileTitle'), L.fileTitle);
  setText($('fileLabel'), L.fileOff);
  setText($('fileOn'), L.fileOn);
  setText($('clearLabel'), L.clearTitle);
  setText($('clear'), L.clear);
  setText($('ver'), `Argus ${chrome.runtime.getManifest().version}`);
}

function tick() {
  if (document.hidden) return;
  const now = Date.now();
  if (stopping && now > stoppingUntil) { stopping = false; queueRender(); }
  if (liveSteps.size || liveRuns.size) {
    for (const s of liveSteps) {
      const t = fmtDur(now - s.at, true);
      setText(s.dur, t);
      if (s.liveFact) setText(s.liveFact, t);
    }
    for (const r of liveRuns) if (r.run) setText(r.meta, runMeta(r.run, now));
    setText($('sTime'), workedText(now));
  }
  if (++ticks % 15 === 0) queueRender(); // ages "running" steps into "no answer" and keeps clock times honest
}
let ticks = 0;

applyStatic();
connect();
refreshFileAccess();
window.addEventListener('focus', refreshFileAccess);
document.addEventListener('visibilitychange', () => { if (!document.hidden) queueRender(); });
queueRender();
setInterval(tick, 1000);
