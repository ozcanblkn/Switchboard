import { contentView, pretty } from './hl7view.js';
import { h, fill } from './dom.js';
import { channelForm } from './form.js';
import { throughputChart, sparkline } from './charts.js';
import { mirthImportDialog } from './mirth.js';
import { traceLink } from './trace.js';
import { signInOptions, usersView, auditView, accountView } from './identity.js';
import { icon } from './icons.js';
import { compareView } from './diff.js';
import { channelMap } from './map.js';

// ---------------------------------------------------------------- helpers

async function api(path, options = {}) {
  const res = await fetch(path, {
    ...options,
    headers: { ...(options.body && typeof options.body === 'string' ? { 'Content-Type': 'application/json' } : {}), ...options.headers },
  });
  if (res.status === 401 && !path.startsWith('/api/auth/login')) { state.me = null; render(); throw new Error('Signed out'); }
  const text = await res.text();
  const data = text ? (() => { try { return JSON.parse(text); } catch { return text; } })() : null;
  if (!res.ok) {
    // rate limit rejections have no body, and the bare status text reads like an error in the app
    const detail = res.status === 429 ? 'Too many requests. Wait a minute and try again.'
      : data?.errors ? Object.values(data.errors).flat().join('\n') : data?.detail ?? data?.title ?? res.statusText;
    const err = new Error(detail || `HTTP ${res.status}`);
    err.status = res.status;
    err.data = data;
    throw err;
  }
  return data;
}

function toast(text, error = false) {
  const t = h('div', { class: 'toast' + (error ? ' error' : ''), role: 'status' }, text);
  document.body.append(t);
  setTimeout(() => t.remove(), error ? 6000 : 2800);
}

const nf = new Intl.NumberFormat();
const num = (n) => nf.format(n ?? 0);

function ago(iso) {
  if (!iso) return 'never';
  const s = Math.round((Date.now() - new Date(iso)) / 1000);
  if (s < 5) return 'just now';
  if (s < 60) return `${s} s ago`;
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  return new Date(iso).toLocaleDateString();
}

const time = (iso) => new Date(iso).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit' });
const can = (role) => state.me && (state.me.role === 'admin' || (role === 'operate' && state.me.role === 'operator'));
const statusChip = (s) => h('span', { class: `status ${s}` }, s);

/** Picks a file and imports it as a channel or a configuration bundle, asking before it replaces channels. */
function importConfig() {
  const input = h('input', { type: 'file', accept: '.json,application/json', class: 'hidden' });
  input.addEventListener('change', async () => {
    const text = await input.files[0]?.text();
    input.remove();
    if (!text) return;
    const send = (overwrite) => api(`/api/config/import${overwrite ? '?overwrite=true' : ''}`, { method: 'POST', body: text });
    try {
      let r;
      try { r = await send(false); }
      catch (e) {
        if (e.status !== 409 || !confirm(`${e.message}\n\nReplace them?`)) throw e;
        r = await send(true);
      }
      toast(`Imported ${r.channels.length} channel${r.channels.length === 1 ? '' : 's'}${r.templates ? `, ${r.templates} templates` : ''}${r.lookups ? `, ${r.lookups} lookups` : ''}${r.alerts ? ', alert rules' : ''}`);
      render();
    } catch (e) { toast(e.message, true); }
  });
  document.body.append(input);
  input.click();
}

/** Light, dark, or whatever the operating system uses. Kept in this browser only. */
function themeSwitch() {
  const current = () => document.documentElement.dataset.theme ?? 'system';
  const box = h('div', { class: 'theme-switch', role: 'group', 'aria-label': 'Theme' });
  const draw = () => box.replaceChildren(...[['light', 'Light', 'sun'], ['dark', 'Dark', 'moon'], ['system', 'System', 'system']].map(([value, label, glyph]) =>
    h('button', { type: 'button', 'aria-pressed': String(current() === value), title: value === 'system' ? 'Follow the operating system' : `${label} theme`,
      onclick: () => {
        if (value === 'system') delete document.documentElement.dataset.theme; else document.documentElement.dataset.theme = value;
        try { value === 'system' ? localStorage.removeItem('switchboard.theme') : localStorage.setItem('switchboard.theme', value); } catch { /* the choice lasts until the page reloads */ }
        draw();
      } }, icon(glyph), label)));
  draw();
  return box;
}

function debounce(fn, ms) {
  let t;
  return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); };
}

// ---------------------------------------------------------------- state and routing

const state = { me: undefined, timers: [], dashboard: null, renderId: 0 };

// what the pages in other modules need from this one
const ui = { api, toast, go, get me() { return state.me; } };

function every(ms, fn) {
  fn();
  const owner = state.renderId;
  const t = setInterval(() => {
    if (owner !== state.renderId) return clearInterval(t);
    if (!document.hidden) fn();
  }, ms);
  state.timers.push(t);
}

function route() {
  const [path, query] = location.hash.slice(1).split('?');
  return { parts: (path || '/').split('/').filter(Boolean), params: new URLSearchParams(query ?? '') };
}

function go(hash) {
  if (location.hash === hash) render(); else location.hash = hash;
}

window.addEventListener('hashchange', render);

async function render() {
  const id = ++state.renderId;
  state.timers.forEach(clearInterval);
  state.timers = [];
  const root = document.getElementById('app');
  if (state.me === undefined) {
    try { state.me = await api('/api/auth/me'); } catch { state.me = null; }
  }
  // a newer render (hash change while we awaited) owns the page now
  if (id !== state.renderId) return;
  const { parts, params } = route();
  // on the public demo everyone is signed in as a visitor, so #/login is how an administrator reaches the form
  if (!state.me || (parts[0] === 'login' && state.me.demo)) { root.replaceChildren(loginView()); return; }

  const section = parts[0] ?? 'channels';
  const main = h('main', { id: 'main', tabindex: '-1' });
  if (state.me.demo) main.append(h('p', { class: 'demo-banner', role: 'note' }, state.me.demo.banner));
  root.replaceChildren(h('div', { class: 'shell' }, rail(section), main));
  try {
    if (section === 'channels' && parts[1]) await channelView(main, decodeURIComponent(parts[1]), params);
    else if (section === 'new') await editorPage(main, null);
    else if (section === 'messages') await messagesView(main, params);
    else if (section === 'map') await mapView(main);
    else if (section === 'events') await eventsView(main);
    else if (section === 'alerts') await alertsView(main);
    else if (section === 'library') await libraryView(main);
    else if (section === 'users' && can('admin')) await usersView(main, ui);
    else if (section === 'audit' && can('admin')) await auditView(main, ui, params);
    else if (section === 'account') await accountView(main, ui);
    else await dashboardView(main);
  } catch (e) {
    if (e.message !== 'Signed out') main.append(h('div', { class: 'banner' }, h('strong', {}, 'Could not load this page. '), e.message));
  }
}

const logo = () => {
  const s = h('span', {
    html: `<svg width="26" height="26" viewBox="0 0 32 32" aria-hidden="true"><rect width="32" height="32" rx="7" fill="var(--patch)"/><circle cx="9" cy="16" r="3.2" fill="#fff"/><circle cx="23" cy="9" r="3.2" fill="#fff"/><circle cx="23" cy="23" r="3.2" fill="#fff"/><path d="M12 16c5 0 5-7 8-7M12 16c5 0 5 7 8 7" stroke="#fff" stroke-width="2" fill="none"/></svg>`,
  });
  return s.firstChild;
};

function rail(section) {
  const link = (href, label, key, extra) => h('a', { href, 'aria-current': section === key ? 'page' : null }, icon(key), label, extra);
  const errors = state.dashboard?.totals?.errored;
  return h('nav', { class: 'rail', 'aria-label': 'Main' },
    h('div', { class: 'brand' }, logo(), 'Switchboard'),
    link('#/', 'Channels', 'channels'),
    link('#/map', 'Channel map', 'map'),
    link('#/messages', 'Messages', 'messages', errors ? h('span', { class: 'count', title: `${errors} messages with errors` }, num(errors)) : null),
    link('#/alerts', 'Alerts', 'alerts'),
    link('#/events', 'Events', 'events'),
    link('#/library', 'Templates & lookups', 'library'),
    can('admin') ? h('div', { class: 'nav-group' }, 'Administration') : null,
    can('admin') ? link('#/users', 'Users', 'users') : null,
    can('admin') ? link('#/audit', 'Audit', 'audit') : null,
    h('div', { class: 'spacer' }),
    state.me.demo
      ? h('div', { class: 'who' }, h('span', { class: 'avatar', 'aria-hidden': 'true' }, 'D'), h('span', { class: 'name' }, 'Demo visitor (read-only)'),
        h('span', { class: 'links' }, h('a', { href: '#/login' }, 'Administrator sign-in')))
      : h('div', { class: 'who' }, h('span', { class: 'avatar', 'aria-hidden': 'true' }, state.me.username.slice(0, 1)),
        h('span', { class: 'name', title: `${state.me.username} (${state.me.role})` }, state.me.username, state.me.role !== state.me.username ? h('span', { class: 'role' }, ` · ${state.me.role}`) : null),
        h('span', { class: 'links' },
          h('a', { href: '#/account', 'aria-current': section === 'account' ? 'page' : null }, 'Your account'),
          // ask the server who we are now: on a demo instance signing out turns the session back into a visitor
          h('button', { type: 'button', onclick: async () => { await api('/api/auth/logout', { method: 'POST' }); state.me = undefined; render(); } }, 'Sign out'))),
    themeSwitch());
}

// ---------------------------------------------------------------- login

function loginView() {
  const error = h('div', { class: 'error', role: 'alert' });
  const form = h('form', {
    onsubmit: async (e) => {
      e.preventDefault();
      const data = Object.fromEntries(new FormData(form));
      try {
        state.me = await api('/api/auth/login', { method: 'POST', body: JSON.stringify(data) });
        // the demo's #/login page has done its job; anywhere else stay on the page that asked for a sign-in
        if (route().parts[0] === 'login') go('#/'); else render();
      } catch (err) { error.textContent = err.status === 429 ? 'Too many attempts. Wait a minute and try again.' : err.message; }
    },
  },
  h('h1', {}, logo(), 'Switchboard'),
  h('p', { class: 'lede' }, 'Sign in to manage the interfaces on this engine.'),
  h('label', { class: 'field' }, 'Username', h('input', { type: 'text', name: 'username', autocomplete: 'username', required: true, autofocus: true })),
  h('label', { class: 'field' }, 'Password', h('input', { type: 'password', name: 'password', autocomplete: 'current-password', required: true })),
  error,
  h('button', { class: 'btn primary', type: 'submit' }, 'Sign in'));
  // after the single sign-on button, if there is one
  signInOptions(form, error).finally(() => { if (state.me?.demo) form.append(h('a', { href: '#/', class: 'back' }, 'Back to the demo')); });
  return h('div', { class: 'login' }, themeSwitch(), form);
}

// ---------------------------------------------------------------- dashboard

async function dashboardView(main) {
  const totals = h('div', { class: 'totals' });
  const chart = h('div');
  let sparks = null;
  const problems = h('div');
  const summary = h('p');
  const body = h('div', { role: 'rowgroup' });
  main.append(
    h('div', { class: 'page-head' },
      h('div', {}, h('h1', {}, 'Channels'), summary),
      can('admin') ? h('div', { class: 'actions' }, configMenu(),
        h('a', { class: 'btn primary', href: '#/new' }, icon('plus'), 'New channel')) : null),
    problems, totals, chart,
    h('div', { class: 'lines', role: 'table', 'aria-label': 'Channels' },
      h('div', { class: 'lines-head', role: 'row' },
        h('span', { role: 'columnheader' }, 'Channel'), h('span', { role: 'columnheader', class: 'c-conn' }, 'Source'),
        h('span', { role: 'columnheader' }, 'Messages'), h('span', { role: 'columnheader' }, 'Last 24 hours'),
        h('span', { role: 'columnheader', class: 'c-last r' }, 'Last message'), h('span', { role: 'columnheader', class: 'r' }, h('span', { class: 'hidden' }, 'Actions'))),
      body));

  const ranges = [[1, '1 h'], [24, '24 h'], [168, '7 days']];
  const drawChart = async () => {
    let hours = state.chartHours ?? 24;
    let all = await api(`/api/throughput?hours=${hours}`);
    // a fresh engine has a few minutes of traffic: open on the last hour rather than a nearly empty day
    if (state.chartHours == null) {
      const first = Math.min(...all.buckets.map((b) => new Date(b.start).getTime()));
      state.chartHours = hours = all.buckets.length && Date.now() - first < 2 * 3600e3 ? 1 : 24;
      if (hours === 1) all = await api('/api/throughput?hours=1');
    }
    const picker = h('div', { class: 'seg chart-range', role: 'group', 'aria-label': 'Time range' }, ranges.map(([v, l]) =>
      h('button', { type: 'button', 'aria-pressed': String(v === hours), onclick: () => { state.chartHours = v; drawChart(); } }, l)));
    fill(chart, all.buckets.length ? throughputChart(all, picker) : null);
  };
  every(60000, async () => {
    sparks = await api('/api/throughput?hours=24&byChannel=true');
    await drawChart();
  });

  every(3000, async () => {
    const d = await api('/api/dashboard');
    state.dashboard = d;
    const t = d.totals;
    const cell = (cls, value, label) => h('div', { class: cls + (value ? '' : ' zero') }, h('div', { class: 'value' }, num(value)), h('div', { class: 'label' }, label));
    totals.replaceChildren(cell('received', t.received, 'Received'), cell('sent', t.sent, 'Sent'), cell('filtered', t.filtered, 'Filtered'),
      cell('queued', t.queued, 'Waiting in queues'), cell('errored', t.errored, 'Errors'));
    fill(problems, ...(d.problems.length ? [h('div', { class: 'banner', role: 'alert' },
      h('strong', {}, `${d.problems.length} configuration file${d.problems.length > 1 ? 's' : ''} could not be deployed`),
      h('ul', {}, d.problems.map((p) => h('li', {}, h('span', { class: 'mono' }, p.file), ': ', p.error))))] : []));
    const running = d.channels.filter((x) => x.channel.state === 'started').length;
    summary.textContent = d.channels.length
      ? `${running} of ${d.channels.length} channels running. Counts cover the retained message history.`
      : 'Every interface on this engine appears here.';
    if (!d.channels.length) {
      body.replaceChildren(h('div', { class: 'empty' }, 'No channels yet. Add a JSON file to the channels folder, or create one here.'));
      return;
    }
    body.replaceChildren(...d.channels.map(({ channel: c, stats: s }) => channelLine(c, s, sparks)));
  });
}

const SOURCE_LABELS = { mllp: 'MLLP', http: 'HTTP', soap: 'SOAP', file: 'File', sftp: 'SFTP', ftp: 'FTP', s3: 'S3', dicom: 'DICOM', database: 'Database', channel: 'Channel reader', script: 'JavaScript', email: 'E-mail' };
const DATA_TYPES = { hl7v2: 'HL7 v2', json: 'JSON', xml: 'XML', raw: 'Raw text', delimited: 'Delimited', x12: 'X12', dicom: 'DICOM' };

/** "MLLP 0.0.0.0:6661" reads better as a label and an address. */
function connectorCell(c) {
  const label = SOURCE_LABELS[c.sourceType] ?? c.sourceType;
  const rest = c.source.startsWith(label) ? c.source.slice(label.length).trim() : c.source === label ? '' : c.source;
  return h('div', { class: 'conn', role: 'cell' }, h('b', {}, label), h('span', { title: c.source }, rest || DATA_TYPES[c.dataType] || c.dataType));
}

function channelLine(c, s, sparks) {
  const metric = (value, label, cls, href) => h(href && value ? 'a' : 'span', { class: `m${value ? ` ${cls}` : ' zero'}`, href: href && value ? href : null }, h('b', {}, num(value)), h('span', {}, label));
  const stateNote = c.state === 'started' ? null
    : h('span', { class: `line-state ${c.state}`, title: c.lastError ?? '' }, c.state === 'failed' ? `Failed: ${c.lastError ?? 'see events'}` : c.state === 'paused' ? 'Paused' : 'Stopped');
  return h('div', { class: 'line', role: 'row', onclick: (e) => { if (!e.target.closest('button, a')) go(`#/channels/${c.id}`); } },
    h('div', { class: 'line-id', role: 'cell' },
      h('span', { class: `lamp ${c.state}`, title: c.state, role: 'img', 'aria-label': c.state }),
      h('div', { class: 'line-title' }, h('a', { class: 'line-name', href: `#/channels/${c.id}` }, c.name),
        c.tags.length ? h('span', { class: 'tags' }, c.tags.map((tag) => h('span', { class: 'tag' }, tag))) : null),
      c.description ? h('span', { class: 'line-desc', title: c.description }, c.description) : null,
      stateNote),
    connectorCell(c),
    h('div', { class: 'flow', role: 'cell' },
      metric(s.received, 'received', ''), icon('arrow'), metric(s.sent, 'sent', ''),
      h('span', { class: 'sep', 'aria-hidden': 'true' }),
      metric(s.errored, 'errors', 'err', `#/messages?channel=${c.id}&status=error`),
      s.queued ? metric(s.queued, 'queued', 'q') : null,
      s.filtered ? metric(s.filtered, 'filtered', '') : null),
    h('div', { class: 'spark-cell', role: 'cell' }, sparks ? sparkline(sparks.series[c.id], sparks.since, sparks.bucketSeconds) : null),
    h('div', { class: 'line-last', role: 'cell' }, ago(s.lastMessageAt)),
    h('div', { role: 'cell' }, can('operate') ? channelButtons(c, () => render()) : null));
}

/** Export, import and the Mirth importer behind one button. */
function configMenu() {
  const menu = h('details', { class: 'menu' });
  const pick = (fn) => () => { menu.open = false; fn(); };
  menu.append(h('summary', { class: 'btn' }, icon('transfer'), 'Import and export'),
    h('div', {},
      h('a', { href: '/api/config/export', download: '', onclick: () => { menu.open = false; } }, 'Export all', h('span', {}, 'Channels, templates, lookups and alert rules as one file')),
      h('button', { type: 'button', onclick: pick(importConfig) }, 'Import a file', h('span', {}, 'A channel or a configuration bundle exported here')),
      h('button', { type: 'button', onclick: pick(() => mirthImportDialog({ api, toast, onSaved: render })) }, 'Import from Mirth Connect', h('span', {}, 'Convert channel or server exports, with a preview'))));
  const close = (e) => { if (!menu.isConnected) document.removeEventListener('click', close); else if (!menu.contains(e.target)) menu.open = false; };
  document.addEventListener('click', close);
  return menu;
}

async function mapView(main) {
  const body = h('div');
  main.append(h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Channel map'),
    h('p', {}, 'How messages move between the channels on this engine. Cable colours show how each route is doing.'))), body);
  every(5000, async () => {
    const d = await api('/api/dashboard');
    state.dashboard = d;
    fill(body, d.channels.length ? channelMap(d.channels.map((x) => x.channel), go)
      : h('div', { class: 'lines' }, h('div', { class: 'empty' }, 'No channels yet.')));
  });
}

function channelButtons(c, after, size = 'small') {
  const act = (action) => async () => {
    try { await api(`/api/channels/${c.id}/${action}`, { method: 'POST' }); toast(`${c.name}: ${action === 'stop' ? 'stopped' : action === 'pause' ? 'paused' : 'started'}`); after(); }
    catch (e) { toast(e.message, true); }
  };
  const running = c.state === 'started';
  const compact = size === 'small';
  const cls = `btn ${size}${compact ? ' icon-btn' : ''}`;
  const button = (action, label, glyph, title) => h('button', { class: cls, type: 'button', onclick: act(action), title: compact ? `${label}: ${title}` : title, 'aria-label': compact ? `${label} ${c.name}` : null },
    icon(glyph), compact ? null : label);
  return h('div', { class: 'row-actions' },
    running ? button('pause', 'Pause', 'pause', 'Stop accepting messages; queues keep sending') : null,
    c.state !== 'started' ? button('start', c.state === 'paused' ? 'Resume' : 'Start', 'play', 'Accept and process messages') : null,
    c.state !== 'stopped' ? button('stop', 'Stop', 'stop', 'Stop receiving and sending') : null);
}

// ---------------------------------------------------------------- channel page

async function channelView(main, id, params) {
  const tab = params.get('tab') ?? 'overview';
  const data = await api(`/api/channels/${encodeURIComponent(id)}`);
  const c = data.status;
  const name = c?.name ?? data.definition?.name ?? id;
  const head = h('div', { class: 'page-head' },
    h('div', {}, h('h1', {}, name), h('p', {}, c ? h('span', { class: `state ${c.state}` }, c.state) : 'not deployed', c?.lastError ? h('span', { class: 'muted' }, `  ${c.lastError}`) : null,
      data.definition?.description ? h('span', { class: 'sub', style: 'display:block' }, data.definition.description) : null)),
    h('div', { class: 'actions' },
      data.definition ? h('a', { class: 'btn', href: `/api/channels/${encodeURIComponent(id)}/export`, download: '' }, 'Export') : null,
      data.definition && can('admin') ? h('button', { class: 'btn', type: 'button', onclick: async () => {
        const copy = prompt('Id of the copy (lower-case letters, digits and dashes). It starts disabled.', `${id}-copy`);
        if (!copy) return;
        try { await api(`/api/channels/${encodeURIComponent(id)}/clone`, { method: 'POST', body: JSON.stringify({ id: copy }) }); toast(`Cloned as ${copy}`); go(`#/channels/${copy}?tab=definition`); }
        catch (e) { toast(e.message, true); }
      } }, 'Clone') : null,
      c && can('operate') ? h('button', { class: 'btn', type: 'button', onclick: () => sendDialog(c) }, 'Send a message') : null,
      c && can('operate') ? channelButtons(c, () => render(), '') : null));
  const tabs = h('div', { class: 'tabs', role: 'tablist' },
    ['overview', 'definition', 'events'].map((t) => h('button', { role: 'tab', type: 'button', 'aria-selected': String(tab === t), onclick: () => go(`#/channels/${id}?tab=${t}`) },
      { overview: 'Overview', definition: can('admin') ? 'Definition and test' : 'Definition', events: 'Events' }[t])));
  const body = h('div');
  main.append(head, tabs, body);

  if (tab === 'definition') return editorPage(body, id, data.definition);
  if (tab === 'events') return eventsList(body, id);

  const bay = h('div', { class: 'patchbay' });
  const recent = h('div');
  body.append(bay, h('h2', { style: 'font-size:15px;margin:0 0 10px' }, 'Recent messages'), recent);
  every(3000, async () => {
    const fresh = await api(`/api/channels/${encodeURIComponent(id)}`);
    if (fresh.status) bay.replaceChildren(patchBay(fresh.status));
    const page = await api(`/api/messages?channel=${encodeURIComponent(id)}&limit=12`);
    recent.replaceChildren(messageTable(page.items, (m) => go(`#/messages?channel=${id}&id=${m.id}`), false));
  });
}

/** Source jack on the left, one cable per destination: colour and motion say how each route is doing. */
function patchBay(c) {
  const rowH = 76, W = 920, jackW = 300, srcW = 270;
  const n = Math.max(c.destinations.length, 1);
  const H = n * rowH;
  const srcY = H / 2;
  const ns = 'http://www.w3.org/2000/svg';
  const s = (tag, attrs, ...kids) => {
    const el = document.createElementNS(ns, tag);
    for (const [k, v] of Object.entries(attrs)) if (v != null) el.setAttribute(k, v);
    kids.flat().forEach((k) => el.append(typeof k === 'string' ? document.createTextNode(k) : k));
    return el;
  };
  const svg = s('svg', { viewBox: `0 -6 ${W} ${H + 12}`, role: 'img', 'aria-label': `${c.name}: source ${c.source}, ${c.destinations.length} destinations` });
  const x2 = W - jackW;
  c.destinations.forEach((d, i) => {
    const y = i * rowH + rowH / 2;
    const st = d.stats ?? { sent: 0, filtered: 0, queued: 0, errored: 0 };
    const failing = d.lastErrorAt && (!d.lastSentAt || d.lastErrorAt > d.lastSentAt);
    const cls = !d.enabled ? 'disabled' : d.queueDepth > 0 ? 'queued' : failing ? 'error' : st.sent === 0 && st.errored === 0 ? 'idle' : 'sent';
    const mid = (srcW + x2) / 2;
    svg.append(s('path', { class: `cable ${cls}`, d: `M${srcW} ${srcY} C ${mid} ${srcY}, ${mid} ${y}, ${x2} ${y}` },
      s('title', {}, `${d.name}: ${cls === 'queued' ? `${d.queueDepth} waiting` : cls === 'error' ? d.lastError : cls}`)));
    const g = s('g', { class: 'jack', transform: `translate(${x2} ${y - 30})` });
    g.append(s('rect', { width: jackW, height: 60, rx: 6 }), s('circle', { cx: 0, cy: 30, r: 5 }),
      s('text', { x: 14, y: 22 }, d.name + (d.enabled ? '' : ' (disabled)')),
      s('text', { x: 14, y: 39, class: 'meta' }, d.endpoint.length > 40 ? d.endpoint.slice(0, 39) + '…' : d.endpoint),
      s('text', { x: 14, y: 54, class: 'counts' },
        s('tspan', { class: 'ok' }, `${num(st.sent)} sent`), '  ',
        st.filtered ? s('tspan', { class: 'meta' }, `${num(st.filtered)} filtered  `) : '',
        d.queueDepth ? s('tspan', { class: 'q' }, `${num(d.queueDepth)} queued  `) : '',
        st.errored ? s('tspan', { class: 'err' }, `${num(st.errored)} errors`) : ''));
    svg.append(g);
  });
  const src = s('g', { class: 'jack source', transform: `translate(0 ${srcY - 34})` });
  src.append(s('rect', { width: srcW, height: 68, rx: 6 }), s('circle', { cx: srcW, cy: 34, r: 5 }),
    s('text', { x: 14, y: 24 }, `Source: ${SOURCE_LABELS[c.sourceType] ?? c.sourceType}`),
    s('text', { x: 14, y: 42, class: 'meta' }, c.source),
    s('text', { x: 14, y: 58, class: 'meta' }, `${c.dataType}${c.startedAt ? `, up since ${new Date(c.startedAt).toLocaleTimeString()}` : ''}`));
  svg.append(src);

  const actions = can('operate') ? c.destinations.filter((d) => d.queueDepth > 0).map((d) => h('div', { style: 'display:flex;gap:8px;align-items:center;margin-top:12px' },
    h('span', {}, h('strong', {}, d.name), ` has ${num(d.queueDepth)} message${d.queueDepth > 1 ? 's' : ''} waiting`, d.lastError ? h('span', { class: 'muted' }, `: ${d.lastError}`) : null),
    h('button', { class: 'btn small', type: 'button', onclick: () => api(`/api/channels/${c.id}/destinations/${encodeURIComponent(d.name)}/retry`, { method: 'POST' }).then(() => toast('Retrying now')) }, 'Retry now'),
    can('admin') ? h('button', { class: 'btn small danger', type: 'button', onclick: async () => {
      if (!confirm(`Mark all ${d.queueDepth} queued messages for ${d.name} as errors? They will not be sent. You can reprocess them later.`)) return;
      const r = await api(`/api/channels/${c.id}/destinations/${encodeURIComponent(d.name)}/clear-queue`, { method: 'POST' });
      toast(`${r.cleared} messages moved out of the queue`);
    } }, 'Clear queue') : null)) : [];
  return h('div', {}, svg, actions);
}

function sendDialog(c) {
  const input = h('textarea', { rows: 12, name: 'message', required: true, placeholder: 'Paste a message' }, sampleFor(c.dataType));
  const result = h('div');
  const dlg = h('dialog', {},
    h('form', { method: 'dialog', onsubmit: async (e) => {
      if (e.submitter?.value !== 'send') return;
      e.preventDefault();
      try {
        const r = await api(`/api/channels/${c.id}/messages`, { method: 'POST', body: JSON.stringify({ message: input.value.replace(/\n/g, '\r') }) });
        fill(result, h('p', {}, 'Message ', h('a', { href: `#/messages?channel=${c.id}&id=${r.messageId}`, onclick: () => dlg.close() }, `#${r.messageId}`), ': ', statusChip(r.status), r.error ? ` ${r.error}` : ''),
          r.response ? contentView(r.response) : '');
      } catch (err) { toast(err.message, true); }
    } },
    h('h2', {}, `Send a message to ${c.name}`),
    h('p', { class: 'muted', style: 'margin:0' }, 'It goes through the whole channel as if the source had received it.'),
    input, result,
    h('div', { class: 'buttons' }, h('button', { class: 'btn', value: 'close' }, 'Close'), h('button', { class: 'btn primary', value: 'send' }, 'Send'))));
  document.body.append(dlg);
  dlg.addEventListener('close', () => dlg.remove());
  dlg.showModal();
}

/**
 * Asks which destinations to reprocess to and whether to overwrite, then calls url with reprocessTo and overwrite
 * added to its query. names are the channel's destinations; an empty list offers only the overwrite choice.
 */
function reprocessDialog(title, url, names, done) {
  const boxes = names.map((n) => h('input', { type: 'checkbox', checked: true, value: n }));
  const overwrite = h('input', { type: 'checkbox' });
  const dlg = h('dialog', {},
    h('form', { method: 'dialog', onsubmit: async (e) => {
      if (e.submitter?.value !== 'go') return;
      e.preventDefault();
      const chosen = boxes.filter((b) => b.checked).map((b) => b.value);
      if (names.length && !chosen.length) { toast('Tick at least one destination.', true); return; }
      const q = new URLSearchParams();
      if (chosen.length < names.length) for (const n of chosen) q.append('reprocessTo', n);
      if (overwrite.checked) q.set('overwrite', 'true');
      try {
        const r = await api(url + (url.includes('?') ? '&' : '?') + q, { method: 'POST' });
        dlg.close();
        done(r);
      } catch (err) { toast(err.message, true); }
    } },
    h('h2', {}, title),
    names.length ? h('fieldset', { class: 'check-group' }, h('legend', { class: 'label' }, 'Send to'), names.map((n, i) => h('label', { class: 'check' }, boxes[i], n))) : null,
    h('label', { class: 'check' }, overwrite, 'Overwrite the original instead of creating a new message'),
    h('p', { class: 'muted', style: 'margin:0' }, 'Overwriting keeps the message id and replaces its results; destinations left unticked keep what they recorded. A message with queued deliveries cannot be overwritten.'),
    h('div', { class: 'buttons' }, h('button', { class: 'btn', value: 'close' }, 'Cancel'), h('button', { class: 'btn primary', value: 'go' }, 'Reprocess'))));
  document.body.append(dlg);
  dlg.addEventListener('close', () => dlg.remove());
  dlg.showModal();
}

function sampleFor(type) {
  if (type === 'json') return JSON.stringify({ patient: { mrn: 'MRN100001', name: 'Jane Doe' }, event: 'admit' }, null, 2);
  if (type === 'xml') return '<order id="ORD1"><patient mrn="MRN100001"><name>Jane Doe</name></patient></order>';
  // metadata only: the test bench has no object to send, so a DICOM sender would report that
  if (type === 'dicom') return JSON.stringify({ patientId: 'MRN100001', patientName: 'Doe^Jane', modality: 'CT', accessionNumber: 'ACC1001', studyInstanceUid: '2.25.271828182845904523536028747135266249', tags: { InstitutionName: 'NORTH' } }, null, 2);
  const ts = new Date().toISOString().replace(/\D/g, '').slice(0, 14);
  return [`MSH|^~\\&|HIS|NORTH|SWITCHBOARD|NORTH|${ts}||ADT^A01|TEST${ts.slice(8)}|P|2.5`, `EVN|A01|${ts}`,
    'PID|1||MRN100001^^^NORTH^MR||Doe^Jane^Q||19800101|F', 'PV1|1|I|ICU^04^A'].join('\n');
}

// ---------------------------------------------------------------- editor and test bench

const NEW_CHANNEL = {
  id: 'new-channel',
  name: 'New channel',
  description: 'What this interface does and who owns it.',
  enabled: false,
  dataType: 'hl7v2',
  source: { type: 'mllp', port: 6680, response: 'afterProcessing' },
  filter: { rules: [{ field: 'MSH-9.1', op: 'equals', value: 'ADT' }] },
  transformer: [{ type: 'set', field: 'MSH-5', value: 'EMR' }],
  destinations: [{ type: 'file', name: 'archive', directory: 'out/new-channel', fileName: '${MSH-10}.hl7' }],
};

async function editorPage(container, id, definition) {
  const isNew = !id;
  if (isNew) container.append(h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'New channel'),
    h('p', {}, 'Channels are JSON files in the config folder. Whatever you save here is written there, so it can be reviewed and versioned with git.'))));
  const readOnly = !can('admin');
  let model = structuredClone(definition ?? NEW_CHANNEL);
  const editor = h('textarea', { spellcheck: 'false', 'aria-label': 'Channel definition (JSON)', readonly: readOnly || null },
    JSON.stringify(model, null, 2));
  const problems = h('div', { class: 'problems', 'aria-live': 'polite' });
  const save = h('button', { class: 'btn primary', type: 'button', disabled: readOnly || null }, isNew ? 'Create channel' : 'Save and deploy');

  editor.addEventListener('keydown', (e) => {
    if (e.key === 'Tab' && !e.shiftKey && !readOnly) {
      e.preventDefault();
      editor.setRangeText('  ', editor.selectionStart, editor.selectionEnd, 'end');
    }
    if ((e.ctrlKey || e.metaKey) && e.key === 's') { e.preventDefault(); save.click(); }
  });

  const parse = () => { try { return JSON.parse(editor.value); } catch (e) { return e; } };
  const validate = debounce(async () => {
    const value = parse();
    if (value instanceof Error) { problems.className = 'problems'; problems.replaceChildren(h('ul', {}, h('li', {}, `JSON: ${value.message}`))); return; }
    const r = await api('/api/channels/validate', { method: 'POST', body: editor.value });
    problems.className = 'problems' + (r.valid ? ' ok' : '');
    problems.replaceChildren(r.valid ? 'Valid. Ready to deploy.' : h('ul', {}, r.errors.map((e) => h('li', {}, e))));
  }, 500);
  editor.addEventListener('input', validate);
  validate();

  // form and JSON edit the same object; the JSON text is the source of truth for save and test
  const [dash, lookups] = await Promise.all([state.dashboard ?? api('/api/dashboard'), api('/api/lookups')]);
  const ctx = { channels: dash.channels.map((c) => c.channel), lookups: lookups.map((l) => l.name), isNew, selfId: id };
  const formBox = h('div', { class: 'channel-form' });
  const formWrap = h('fieldset', { class: 'form-wrap', disabled: readOnly || null }, h('legend', { class: 'hidden' }, 'Channel definition'), formBox);
  const jsonWrap = h('div', { class: 'json-wrap hidden' }, editor);
  let mode = 'form';
  const drawForm = () => channelForm(formBox, model, ctx, () => { editor.value = JSON.stringify(model, null, 2); validate(); });
  drawForm();
  const modeTabs = h('div', { class: 'seg', role: 'tablist', 'aria-label': 'Editor' });
  const setMode = (next) => {
    if (next === 'form' && mode === 'json') {
      const value = parse();
      if (value instanceof Error) return toast('The JSON has an error. Fix it before switching to the form.', true);
      model = value;
      drawForm();
    }
    mode = next;
    formWrap.classList.toggle('hidden', mode !== 'form');
    jsonWrap.classList.toggle('hidden', mode !== 'json');
    fill(modeTabs, [['form', 'Form'], ['json', 'JSON']].map(([k, l]) => h('button', { type: 'button', role: 'tab', 'aria-selected': String(mode === k), onclick: () => setMode(k) }, l)));
  };
  setMode('form');

  save.addEventListener('click', async () => {
    const value = parse();
    if (value instanceof Error) return toast('Fix the JSON first', true);
    try {
      await api(`/api/channels/${encodeURIComponent(value.id)}`, { method: 'PUT', body: editor.value });
      toast(`${value.name} saved and deployed`);
      if (isNew || value.id !== id) go(`#/channels/${value.id}?tab=definition`);
    } catch (e) { toast(e.message, true); }
  });

  // test bench: runs filters and transformers on a pasted message, nothing is stored or sent
  const sample = h('textarea', { rows: 9, spellcheck: 'false', 'aria-label': 'Test message' }, sampleFor((definition ?? NEW_CHANNEL).dataType));
  const out = h('div', { 'aria-live': 'polite' });
  const run = h('button', { class: 'btn', type: 'button', onclick: async () => {
    const value = parse();
    if (value instanceof Error) return toast('Fix the JSON first', true);
    try {
      const r = await api('/api/channels/test', { method: 'POST', body: JSON.stringify({ channel: value, message: sample.value.replace(/\n/g, '\r') }) });
      out.replaceChildren(...testResult(r));
    } catch (e) { toast(e.message, true); }
  } }, 'Run test');

  container.append(h('div', { class: 'editor-grid' },
    h('div', { class: 'editor' }, modeTabs, formWrap, jsonWrap, problems,
      readOnly ? null : h('div', { style: 'display:flex;gap:8px;margin-top:10px' }, save,
        !isNew && can('admin') ? h('button', { class: 'btn danger', type: 'button', onclick: async () => {
          if (!confirm(`Delete channel ${id}? Its file is removed and the channel undeployed. Stored messages are kept until pruned.`)) return;
          await api(`/api/channels/${encodeURIComponent(id)}`, { method: 'DELETE' });
          toast('Channel deleted');
          go('#/');
        } }, 'Delete') : null)),
    h('div', { class: 'panel' }, h('h3', {}, 'Test bench'),
      h('p', { class: 'muted', style: 'margin:0 0 8px;font-size:13px' }, 'Runs the filters and transformers in the editor (saved or not) against this message. Nothing is stored or sent.'),
      sample, h('div', { style: 'margin:8px 0 12px' }, can('operate') ? run : h('span', { class: 'muted' }, 'Sign in as an operator or administrator to run tests.')), out)));
}

function testResult(r) {
  if (!r.parsed) return [h('div', { class: 'stage' }, h('div', { class: 'err' }, `The message does not parse: ${r.parseError}`))];
  const stage = (s) => h('div', { class: 'stage' },
    h('div', { class: 'stage-head' }, s.name, s.error ? statusChip('error') : s.accepted ? statusChip('sent') : statusChip('filtered')),
    s.filterReason ? h('div', { class: 'why' }, s.filterReason) : null,
    s.error ? h('div', { class: 'err' }, s.error) : null,
    s.output ? contentView(s.output) : null);
  const maps = Object.keys(r.channelMap ?? {}).length ? h('div', { class: 'stage' }, h('div', { class: 'stage-head' }, 'channelMap'), h('pre', { class: 'code' }, JSON.stringify(r.channelMap, null, 2))) : null;
  const log = r.log?.length ? h('div', { class: 'stage' }, h('div', { class: 'stage-head' }, 'Script log'), h('pre', { class: 'code' }, r.log.map((l) => `${l.level.padEnd(5)} ${l.text}`).join('\n'))) : null;
  const response = r.response ? h('div', { class: 'stage' }, h('div', { class: 'stage-head' }, 'Response to the sender'), contentView(r.response)) : null;
  return [stage(r.source), ...r.destinations.map(stage), maps, log, response];
}

// ---------------------------------------------------------------- messages

function messageTable(items, onSelect, showChannel = true, selected, compact = false) {
  if (!items.length) return h('div', { class: 'table-wrap' }, h('div', { class: 'empty' }, 'No messages match.'));
  // custom metadata columns of the messages on this page, in first-seen order, at most four
  const meta = [...new Set(items.flatMap((m) => Object.keys(m.metadata ?? {})))].slice(0, compact ? 1 : 4);
  return h('div', { class: 'table-wrap' }, h('table', {},
    h('thead', {}, h('tr', {}, h('th', {}, 'ID'), h('th', {}, 'Received'), showChannel ? h('th', {}, 'Channel') : null, h('th', {}, 'Type'),
      h('th', {}, 'Control ID'), meta.map((k) => h('th', {}, k)), h('th', {}, 'Status'), h('th', {}, 'Destinations'), compact ? null : h('th', { class: 'n' }, 'ms'))),
    h('tbody', {}, items.map((m) => h('tr', { class: 'clickable' + (selected === m.id ? ' selected' : ''), onclick: () => onSelect(m), tabindex: 0, onkeydown: (e) => { if (e.key === 'Enter') onSelect(m); } },
      h('td', { class: 'num' }, m.id), h('td', { class: 'muted nowrap' }, time(m.receivedAt)),
      showChannel ? h('td', { class: 'nowrap' }, m.channelId) : null,
      h('td', { class: 'mono' }, m.summary ?? ''), h('td', { class: 'mono' }, m.correlationId ?? ''),
      meta.map((k) => h('td', { class: 'nowrap' }, m.metadata?.[k] ?? '')),
      h('td', {}, statusChip(m.status), m.error ? h('span', { class: 'sub', title: m.error }, m.error.length > 70 ? m.error.slice(0, 69) + '…' : m.error) : null),
      h('td', {}, h('div', { class: 'dest-list' }, m.destinations.map((d) => h('span', { class: `status ${d.status}`, title: `${d.name}: ${d.status}${d.attempts > 1 ? `, ${d.attempts} attempts` : ''}` }, d.name)))),
      compact ? null : h('td', { class: 'n muted' }, m.processingMs.toFixed(1)))))));
}

async function messagesView(main, params) {
  const channels = (state.dashboard ?? await api('/api/dashboard')).channels.map((c) => c.channel);
  const protection = await api('/api/data-protection').catch(() => null);
  const contentSearch = protection?.fullTextSearch !== false;
  const searchHint = protection?.masked
    ? ['Search by control ID', 'Patient fields are masked for your role, so search matches the control ID only, not message content.']
    : ['Search by control ID or message type', 'Message content is encrypted at rest, so search finds control IDs and message types, not names or MRNs. To find a patient, filter on a metadata column.'];
  const set = (k, v) => {
    v ? params.set(k, v) : params.delete(k);
    if (k !== 'id') params.delete('id');
    if (k === 'channel') { for (const key of [...params.keys()]) if (key.startsWith('meta.')) params.delete(key); params.delete('destination'); }
    go(`#/messages?${params}`);
  };
  const search = h('input', { type: 'search', placeholder: contentSearch ? 'Search message content: name, MRN, code, control ID' : searchHint[0], value: params.get('q') ?? '', 'aria-label': 'Search messages',
    onkeydown: (e) => { if (e.key === 'Enter') set('q', search.value.trim()); } });
  const channel = h('select', { 'aria-label': 'Channel', onchange: () => set('channel', channel.value) },
    h('option', { value: '' }, 'All channels'), channels.map((c) => h('option', { value: c.id, selected: params.get('channel') === c.id || null }, c.name)));
  const status = h('select', { 'aria-label': 'Status', onchange: () => set('status', status.value) },
    h('option', { value: '' }, 'Any status'), ['sent', 'queued', 'error', 'filtered', 'received'].map((s) => h('option', { value: s, selected: params.get('status') === s || null }, s)));

  // a selected channel's metadata columns become filters (meta.name=value)
  const selected = params.get('channel');
  const selectedDefinition = selected ? (await api(`/api/channels/${encodeURIComponent(selected)}`).catch(() => null))?.definition : null;
  const destinationNames = (selectedDefinition?.destinations ?? []).map((d) => d.name);
  const metaCols = (selectedDefinition?.metadata ?? [])
    .filter((c) => !(protection?.masked && c.sensitive)); // the server refuses searches on masked columns
  const metaInputs = metaCols.map((c) => {
    const input = h('input', { type: 'search', class: 'meta-filter', placeholder: c.name, 'aria-label': `Filter by ${c.name}`, value: params.get(`meta.${c.name}`) ?? '',
      onkeydown: (e) => { if (e.key === 'Enter') set(`meta.${c.name}`, input.value.trim()); } });
    return input;
  });

  // the less common filters sit behind "More filters", open whenever one of them is set
  const advancedKeys = ['error', 'destination', 'destinationStatus', 'contentType', 'minSize', 'maxSize'];
  const advanced = {
    error: h('input', { type: 'search', placeholder: 'e.g. connection refused', value: params.get('error') ?? '' }),
    destination: h('select', {}, h('option', { value: '' }, 'Any destination'), destinationNames.map((n) => h('option', { value: n, selected: params.get('destination') === n || null }, n))),
    destinationStatus: h('select', {}, h('option', { value: '' }, 'Any delivery status'),
      ['sent', 'queued', 'error', 'filtered'].map((s) => h('option', { value: s, selected: params.get('destinationStatus') === s || null }, s))),
    contentType: h('select', {}, [['', 'Received or transformed'], ['raw', 'Received only'], ['transformed', 'Transformed only'], ['response', 'Responses (not when encrypted)']]
      .map(([v, l]) => h('option', { value: v, selected: (params.get('contentType') ?? '') === v || null }, l))),
    minSize: h('input', { type: 'number', min: 0, placeholder: 'any', value: params.get('minSize') ?? '' }),
    maxSize: h('input', { type: 'number', min: 0, placeholder: 'any', value: params.get('maxSize') ?? '' }),
  };
  const labelled = (label, control) => h('label', { class: 'field' }, h('span', { class: 'label' }, label), control);
  const moreFilters = h('details', { class: 'more-filters', open: advancedKeys.some((k) => params.get(k)) || null },
    h('summary', {}, 'More filters'),
    h('div', { class: 'form-grid' },
      labelled('Error text', advanced.error),
      selected ? labelled('Destination', advanced.destination) : null,
      labelled('Delivery status', advanced.destinationStatus),
      labelled('Search text in', advanced.contentType),
      labelled('Received size at least (characters)', advanced.minSize),
      labelled('Received size at most (characters)', advanced.maxSize)));

  const query = new URLSearchParams();
  for (const [k, v] of params) if (['channel', 'status', 'q', ...advancedKeys].includes(k) || k.startsWith('meta.')) query.set(k, v);
  const filtered = [...query.keys()].length > 0;
  const tools = h('div', { class: 'list-tools' },
    h('a', { class: 'btn small', href: `/api/messages/export?${query}`, download: '' }, 'Download HL7'),
    h('a', { class: 'btn small', href: `/api/messages/export?format=ndjson&${query}`, download: '' }, 'Download JSON lines'),
    can('operate') && filtered ? h('button', { class: 'btn small', type: 'button', onclick: () =>
      reprocessDialog('Reprocess every message this search matches (up to 1,000), oldest first', `/api/messages/reprocess?${query}`, destinationNames, (r) => {
        toast(`Reprocessed ${r.reprocessed} messages${r.skipped ? `, ${r.skipped} skipped` : ''}`);
        go(`#/messages?${params}`);
      }) }, 'Reprocess all matches') : null,
    can('admin') && filtered ? h('button', { class: 'btn small danger', type: 'button', onclick: async () => {
      if (!confirm('Remove every message this search matches? Their content, delivery records and attachments are deleted for good. Messages with queued deliveries are kept.')) return;
      try {
        const r = await api(`/api/messages/remove?${query}`, { method: 'POST' });
        toast(`Removed ${num(r.removed)} messages${r.kept ? `, kept ${num(r.kept)} still in progress` : ''}${r.more ? '. More match: run it again.' : ''}`);
        params.delete('id');
        go(`#/messages?${params}`);
      } catch (e) { toast(e.message, true); }
    } }, 'Remove all matches') : null);

  const list = h('div');
  const detail = h('div', { class: 'detail' + (params.get('id') ? '' : ' hidden') });
  const split = h('div', { class: 'split' + (params.get('id') ? '' : ' single') }, list, detail);
  main.append(h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Messages'), h('p', {}, 'Every message, every stage and every delivery attempt.'))),
    h('div', { class: 'filters' }, search, channel, status, metaInputs, h('button', { class: 'btn', type: 'button', onclick: () => {
      for (const [i, c] of metaCols.entries()) { const v = metaInputs[i].value.trim(); v ? params.set(`meta.${c.name}`, v) : params.delete(`meta.${c.name}`); }
      for (const k of advancedKeys) { const v = advanced[k].value.trim(); v ? params.set(k, v) : params.delete(k); }
      set('q', search.value.trim());
    } }, 'Search')),
    moreFilters,
    ...(contentSearch ? [] : [h('p', { class: 'note search-note' }, searchHint[1])]),
    tools, split);
  let items = [];
  let next = null;
  const selectedId = Number(params.get('id')) || null;
  const load = async (before) => {
    const q = new URLSearchParams(query);
    q.set('limit', '50');
    if (before) q.set('before', before);
    const page = await api(`/api/messages?${q}`);
    items = before ? items.concat(page.items) : page.items;
    next = page.nextBefore;
    fill(list, messageTable(items, (m) => { params.set('id', m.id); go(`#/messages?${params}`); }, !params.get('channel'), selectedId, !!selectedId),
      next ? h('div', { class: 'more' }, h('button', { class: 'btn', type: 'button', onclick: () => load(next) }, 'Load older messages')) : null);
  };
  await load();
  if (selectedId) await messageDetail(detail, selectedId, params, protection?.masked);
}

async function messageDetail(container, id, params, masked = false) {
  const [m, files] = await Promise.all([api(`/api/messages/${id}`), api(`/api/messages/${id}/attachments`).catch(() => null)]);
  // fetched once per page load; a failure only means no link
  const telemetry = m.sourceMap?.traceId ? (state.telemetry ??= await api('/api/telemetry').catch(() => ({}))) : null;
  const s = m.message;
  // every stored version of the content, for the Compare tab
  const stages = [['Received', m.raw], ['Transformed', m.transformed], ...m.destinations.filter((d) => d.encoded).map((d) => [`Sent to ${d.name}`, d.encoded])]
    .filter(([, text]) => typeof text === 'string');
  const tabs = [['raw', 'Received', m.raw], ['transformed', 'Transformed', m.transformed], ['response', 'Response', m.response],
    ...m.destinations.map((d, i) => [`d${i}`, d.name, d]),
    ['compare', 'Compare', stages.length >= 2 ? stages : null]];
  let current = params.get('view') ?? 'raw';
  if (!tabs.some((t) => t[0] === current)) current = 'raw';
  const pane = h('div');
  const tabBar = h('div', { class: 'tabs', role: 'tablist' });
  const show = (key) => {
    current = key;
    tabBar.replaceChildren(...tabs.filter((t) => t[2] != null).map(([k, label]) => h('button', { role: 'tab', type: 'button', 'aria-selected': String(k === key), onclick: () => show(k) }, label)));
    const t = tabs.find((x) => x[0] === key);
    if (!t || t[2] == null) { pane.replaceChildren(h('p', { class: 'muted' }, 'Content was not stored for this channel (metadata only).')); return; }
    if (typeof t[2] === 'string') { pane.replaceChildren(contentView(t[2])); return; }
    // start with received against transformed, or against the first sent version when the transformer changed nothing
    if (key === 'compare') { pane.replaceChildren(compareView(stages, [0, stages[1][1] === stages[0][1] && stages.length > 2 ? 2 : 1])); return; }
    const d = t[2];
    fill(pane,
      h('dl', { class: 'kv' }, h('dt', {}, 'Status'), h('dd', {}, statusChip(d.status)), h('dt', {}, 'Attempts'), h('dd', {}, d.attempts),
        d.sentAt ? [h('dt', {}, 'Sent'), h('dd', {}, time(d.sentAt))] : null,
        d.waitingForPrevious ? [h('dt', {}, 'Waiting'), h('dd', {}, 'For the destination before it to be delivered or give up')] : null,
        d.nextAttemptAt ? [h('dt', {}, 'Next attempt'), h('dd', {}, time(d.nextAttemptAt))] : null,
        d.filterReason ? [h('dt', {}, 'Filtered'), h('dd', {}, d.filterReason)] : null,
        d.error ? [h('dt', {}, 'Error'), h('dd', { style: 'color:var(--error)' }, d.error)] : null),
      d.encoded ? [h('h3', { style: 'font-size:13px;margin:0 0 6px' }, 'Sent'), contentView(d.encoded)] : null,
      d.response ? [h('h3', { style: 'font-size:13px;margin:14px 0 6px' }, 'Response'), contentView(d.response)] : null);
  };
  const mapView = (label, obj) => Object.keys(obj ?? {}).length ? [h('dt', {}, label), h('dd', { class: 'mono' }, Object.entries(obj).map(([k, v]) => h('div', {}, `${k} = ${v}`)))] : null;
  container.replaceChildren(
    h('div', { style: 'display:flex;align-items:center;gap:10px' }, h('h2', {}, `Message ${s.id}`), statusChip(s.status),
      h('span', { style: 'margin-left:auto;display:flex;gap:6px' },
        can('operate') && m.raw ? h('button', { class: 'btn small', type: 'button', onclick: () =>
          reprocessDialog(`Reprocess message ${s.id}`, `/api/messages/${s.id}/reprocess`, m.destinations.map((d) => d.name), (r) => {
            toast(r.messageId === s.id ? `Reprocessed message ${s.id} in place` : `Reprocessed as message ${r.messageId}`);
            params.set('id', r.messageId);
            go(`#/messages?${params}`);
          }) }, 'Reprocess') : null,
        can('admin') ? h('button', { class: 'btn small danger', type: 'button', onclick: async () => {
          if (!confirm(`Remove message ${s.id}? Its content, delivery records and attachments are deleted for good.`)) return;
          try { await api(`/api/messages/${s.id}`, { method: 'DELETE' }); toast(`Removed message ${s.id}`); params.delete('id'); go(`#/messages?${params}`); }
          catch (e) { toast(e.message, true); }
        } }, 'Remove') : null,
        h('button', { class: 'btn small icon-btn', type: 'button', 'aria-label': 'Close', onclick: () => { params.delete('id'); go(`#/messages?${params}`); } }, '✕'))),
    h('dl', { class: 'kv' },
      h('dt', {}, 'Channel'), h('dd', {}, h('a', { href: `#/channels/${s.channelId}` }, s.channelId)),
      h('dt', {}, 'Received'), h('dd', {}, `${time(s.receivedAt)}, processed in ${s.processingMs.toFixed(1)} ms`),
      s.summary ? [h('dt', {}, 'Type'), h('dd', { class: 'mono' }, s.summary)] : null,
      s.correlationId ? [h('dt', {}, 'Control ID'), h('dd', { class: 'mono' }, s.correlationId)] : null,
      m.sourceMap?.traceId ? [h('dt', {}, 'Trace'), h('dd', { class: 'mono' }, traceLink(m.sourceMap.traceId, telemetry?.traceUrlTemplate))] : null,
      m.filterReason ? [h('dt', {}, 'Filtered'), h('dd', {}, m.filterReason)] : null,
      s.error ? [h('dt', {}, 'Error'), h('dd', { style: 'color:var(--error)' }, s.error)] : null,
      files?.attachments?.length ? [h('dt', {}, 'Attachments'), h('dd', {}, files.attachments.map((a, i) => h('div', {},
        files.downloadable ? h('a', { href: `/api/messages/${s.id}/attachments/${a.id}`, download: '' }, `Attachment ${i + 1}`) : h('span', { title: 'Your role cannot download patient documents' }, `Attachment ${i + 1}`),
        h('span', { class: 'muted' }, ` ${a.mimeType}, ${nf.format(a.size)} bytes${a.base64 ? ' (base64)' : ''}`))))] : null,
      mapView('Metadata', s.metadata), mapView('sourceMap', m.sourceMap), mapView('channelMap', m.channelMap),
      m.log?.length ? [h('dt', {}, 'Script log'), h('dd', { class: 'mono' }, m.log.map((l) => h('div', {}, `${l.level} ${l.text}`)))] : null),
    ...(masked ? [h('p', { class: 'note masked-note' }, 'Patient fields are masked for your role and shown as ***.')] : []),
    tabBar, pane);
  show(current);
}

// ---------------------------------------------------------------- alerts

const ALERT_EXAMPLES = {
  error: { id: 'errors', name: 'Errors', condition: 'error', throttleMinutes: 15, actions: [{ type: 'email', to: 'integration-team@example.org' }] },
  queueDepth: { id: 'queue-backlog', name: 'Queue backlog', condition: 'queueDepth', threshold: 50, actions: [{ type: 'webhook', url: 'https://hooks.example.org/switchboard' }] },
  inactivity: { id: 'quiet-adt', name: 'No ADT during the day', condition: 'inactivity', minutes: 30, activeHours: '07:00-19:00', activeDays: ['mon', 'tue', 'wed', 'thu', 'fri'], channels: ['tag:adt'], actions: [{ type: 'email', to: 'on-call@example.org' }] },
};

function describeRule(r) {
  const where = r.channels?.length ? r.channels.join(', ') : 'every channel';
  const when = { error: 'a message fails', queueDepth: `${r.threshold ?? 100} or more messages wait in a destination queue`, inactivity: `no message arrives for ${r.minutes ?? 30} minutes` }[r.condition];
  const hours = r.activeHours || r.activeDays?.length ? ` (only ${[r.activeDays?.join(', '), r.activeHours].filter(Boolean).join(' ')})` : '';
  return `When ${when} in ${where}${hours}. At most one notice per ${r.throttleMinutes ?? 15} min.`;
}

const actionText = (a) => (a.type === 'email' ? `E-mail ${a.to}` : a.type === 'webhook' ? `Webhook ${(() => { try { return new URL(a.url).host; } catch { return a.url; } })()}` : `Channel ${a.channel}`);

async function alertsView(main) {
  const data = await api('/api/alerts');
  main.append(h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Alerts'),
    h('p', {}, 'Rules that notify people when messages fail, queues back up or an interface goes quiet. Stored in alerts.json next to the channels.'))));
  if (data.error) main.append(h('div', { class: 'banner', role: 'alert' }, h('strong', {}, 'alerts.json was not loaded. '), data.error, ' The previous rules keep running.'));
  if (!data.smtpConfigured) main.append(h('p', { class: 'note' }, 'E-mail actions need a mail server: set Switchboard:Smtp:Host (and From, credentials) in the server settings. Webhook and channel actions work without it.'));

  const rules = h('div', { class: 'alert-rules' }, data.rules.length ? data.rules.map((r) => h('div', { class: 'panel alert-rule' + (r.enabled === false ? ' off' : '') },
    h('div', { class: 'alert-head' }, h('h3', {}, r.name ?? r.id), h('span', { class: 'tag' }, { error: 'Errors', queueDepth: 'Queue depth', inactivity: 'Inactivity' }[r.condition] ?? r.condition), r.enabled === false ? h('span', { class: 'tag' }, 'disabled') : null,
      can('operate') ? h('button', { class: 'btn small', type: 'button', style: 'margin-left:auto', onclick: async () => {
        try {
          const e = await api(`/api/alerts/${r.id}/test`, { method: 'POST' });
          const failed = e.deliveries.filter((d) => !d.ok);
          toast(failed.length ? `${failed[0].action}: ${failed[0].error}` : 'Test notice sent', failed.length > 0);
          render();
        } catch (err) { toast(err.message, true); }
      } }, 'Send a test') : null),
    h('p', {}, describeRule(r)),
    h('div', { class: 'dest-list' }, r.actions.map((a) => h('span', { class: 'tag' }, actionText(a)))))) : h('div', { class: 'panel empty' }, 'No alert rules yet.'));

  const history = h('div', { class: 'table-wrap' }, data.history.length ? h('table', {},
    h('thead', {}, h('tr', {}, h('th', {}, 'Time'), h('th', {}, 'Rule'), h('th', {}, 'Notice'), h('th', {}, 'Delivered'))),
    h('tbody', {}, data.history.map((e) => h('tr', {},
      h('td', { class: 'muted nowrap' }, time(e.notice.at)), h('td', {}, e.notice.ruleName),
      h('td', {}, e.notice.resolved ? statusChip('sent') : statusChip('error'), ' ', e.notice.channelId !== 'test' ? h('a', { href: `#/channels/${e.notice.channelId}` }, e.notice.subject) : e.notice.subject,
        e.notice.messageId ? [' ', h('a', { href: `#/messages?id=${e.notice.messageId}` }, `#${e.notice.messageId}`)] : null),
      h('td', {}, h('div', { class: 'dest-list' }, e.deliveries.map((d) => h('span', { class: `status ${d.ok ? 'sent' : 'error'}`, title: d.error ?? 'Delivered' }, d.action)))))))) : h('div', { class: 'empty' }, 'Nothing sent since the engine started.'));

  main.append(h('h2', { class: 'section-title' }, 'Rules'), rules, h('h2', { class: 'section-title' }, 'Recent notices'), history);

  if (!can('admin')) return;
  const area = h('textarea', { rows: 18, spellcheck: 'false', 'aria-label': 'alerts.json' }, data.text);
  const add = h('select', { 'aria-label': 'Add an example rule', onchange: () => {
    if (!add.value) return;
    try {
      const file = JSON.parse(area.value || '{"alerts":[]}');
      const rule = structuredClone(ALERT_EXAMPLES[add.value]);
      while (file.alerts.some((r) => r.id === rule.id)) rule.id += '-2';
      file.alerts.push(rule);
      area.value = JSON.stringify(file, null, 2);
    } catch { toast('Fix the JSON first', true); }
    add.value = '';
  } }, h('option', { value: '' }, 'Add an example rule…'), h('option', { value: 'error' }, 'Errors'), h('option', { value: 'queueDepth' }, 'Queue backlog'), h('option', { value: 'inactivity' }, 'Interface gone quiet'));
  main.append(h('h2', { class: 'section-title' }, 'Edit rules'),
    h('div', { class: 'panel' },
      h('p', { class: 'muted', style: 'margin:0 0 8px;font-size:13px' }, 'condition is error, queueDepth or inactivity. channels takes channel ids or tag:name (empty watches all). Actions: email (to), webhook (url, headers) or channel (routes the notice into a channel with a channel source).'),
      area,
      h('div', { style: 'display:flex;gap:8px;margin-top:10px' },
        h('button', { class: 'btn primary', type: 'button', onclick: async () => {
          try { const r = await api('/api/alerts', { method: 'PUT', body: JSON.stringify({ text: area.value }) }); toast(`Saved ${r.rules} rule${r.rules === 1 ? '' : 's'}`); render(); }
          catch (e) { toast(e.message, true); }
        } }, 'Save rules'), add)));
}

// ---------------------------------------------------------------- events and library

async function eventsView(main) {
  main.append(h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Events'), h('p', {}, 'Deployments, starts and stops, configuration errors and operator actions.'))));
  const body = h('div');
  main.append(body);
  await eventsList(body, null);
}

async function eventsList(container, channel) {
  const list = h('ul', { class: 'events' });
  container.append(list);
  every(5000, async () => {
    const events = await api(`/api/events${channel ? `?channel=${encodeURIComponent(channel)}` : ''}`);
    list.replaceChildren(...(events.length ? events.map((e) => h('li', {}, h('span', { class: 'muted' }, time(e.at)), h('span', { class: `lvl-${e.level}` }, e.level),
      h('span', {}, e.channelId ? h('a', { href: `#/channels/${e.channelId}` }, e.channelId) : 'engine'), h('span', {}, e.text)))
      : [h('li', { class: 'empty', style: 'display:block' }, 'Nothing yet.')]));
  });
}

async function libraryView(main) {
  const [templates, lookups] = await Promise.all([api('/api/templates'), api('/api/lookups')]);
  main.append(h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Templates and lookups'),
    h('p', {}, 'Code templates are JavaScript functions every script can call. Lookup tables translate codes in map steps and in scripts with lookup(table, code, fallback). The configuration map and global scripts apply to every channel.'))));

  const editable = can('admin');
  const saveText = (url, area) => async () => {
    try { await api(url, { method: 'PUT', body: JSON.stringify({ text: area.value }) }); toast('Saved. Channels use it from the next message.'); }
    catch (e) { toast(e.message, true); }
  };

  main.append(h('h2', { style: 'font-size:16px' }, 'Code templates'));
  for (const t of templates) {
    const area = h('textarea', { rows: Math.min(18, t.code.split('\n').length + 1), spellcheck: 'false', readonly: !editable || null, 'aria-label': `Template ${t.name}` }, t.code);
    main.append(h('div', { class: 'panel', style: 'margin-bottom:12px' }, h('h3', { class: 'mono' }, `templates/${t.name}.js`),
      t.error ? h('div', { class: 'problems' }, h('ul', {}, h('li', {}, t.error))) : null, area,
      editable ? h('div', { style: 'margin-top:8px' }, h('button', { class: 'btn small', type: 'button', onclick: saveText(`/api/templates/${t.name}`, area) }, 'Save')) : null));
  }
  if (!templates.length) main.append(h('p', { class: 'muted' }, 'No templates. Add .js files to the templates folder.'));

  const globals = await api('/api/global-map');
  main.append(h('h2', { style: 'font-size:16px;margin-top:28px' }, 'Global map'),
    h('p', { class: 'muted', style: 'margin-top:0' }, 'Values scripts share across channels with globalMap. Cleared when the engine restarts.'),
    Object.keys(globals).length
      ? h('div', { class: 'table-wrap' }, h('table', {}, h('thead', {}, h('tr', {}, h('th', {}, 'Key'), h('th', {}, 'Value'))),
        h('tbody', {}, Object.entries(globals).map(([k, v]) => h('tr', {}, h('td', { class: 'mono' }, k), h('td', { class: 'mono' }, v ?? ''))))))
      : h('p', { class: 'muted' }, 'Empty.'));


  await configurationEditor(main, editable);
  await globalScriptsEditor(main, editable);
  main.append(h('h2', { style: 'font-size:16px;margin-top:28px' }, 'Lookup tables'));
  for (const l of lookups) {
    const csv = Object.entries(l.rows).map(([k, v]) => `${k},${v}`).join('\n');
    const area = h('textarea', { rows: Math.min(14, Object.keys(l.rows).length + 1), spellcheck: 'false', readonly: !editable || null, 'aria-label': `Lookup ${l.name}` }, csv);
    main.append(h('div', { class: 'panel', style: 'margin-bottom:12px' }, h('h3', { class: 'mono' }, `lookups/${l.name}.csv`, h('span', { class: 'muted', style: 'font-family:var(--sans);font-weight:400' }, `  ${Object.keys(l.rows).length} codes`)), area,
      editable ? h('div', { style: 'margin-top:8px' }, h('button', { class: 'btn small', type: 'button', onclick: saveText(`/api/lookups/${l.name}`, area) }, 'Save')) : null));
  }
}


/** Server-wide key/value settings in config/configuration.json, read with $cfg(key) and ${cfg:key}. */
async function configurationEditor(main, editable) {
  const { entries, error } = await api('/api/configuration');
  const rows = entries.map((e) => ({ ...e }));
  const body = h('tbody');
  const draw = () => fill(body, rows.length ? rows.map((e, i) => h('tr', {},
    h('td', {}, h('input', { type: 'text', value: e.key, readonly: !editable || null, spellcheck: 'false', 'aria-label': 'Key', oninput: (ev) => { e.key = ev.target.value; } })),
    h('td', {}, h('input', { type: e.isSecret || e.secret ? 'password' : 'text', value: e.value ?? '', readonly: !editable || null, spellcheck: 'false', autocomplete: 'new-password', 'aria-label': `Value of ${e.key}`,
      oninput: (ev) => { e.value = ev.target.value; } })),
    h('td', {}, h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: e.secret || null, disabled: !editable || null, onchange: (ev) => { e.secret = ev.target.checked; draw(); } }), 'secret')),
    h('td', {}, h('input', { type: 'text', value: e.description ?? '', readonly: !editable || null, 'aria-label': `Description of ${e.key}`, oninput: (ev) => { e.description = ev.target.value; } })),
    editable ? h('td', {}, h('button', { type: 'button', class: 'btn small icon-btn', 'aria-label': `Remove ${e.key}`, onclick: () => { rows.splice(i, 1); draw(); } }, '✕')) : null))
    : h('tr', {}, h('td', { colspan: 5, class: 'muted' }, 'No entries.')));
  draw();
  const save = async () => {
    try {
      await api('/api/configuration', { method: 'PUT', body: JSON.stringify({ entries: rows.map(({ key, value, secret, description }) => ({ key, value: value ?? '', secret: !!secret, description })) }) });
      toast('Saved. Scripts and templates read the new values from the next message.');
    } catch (e) { toast(e.message, true); }
  };
  main.append(h('h2', { style: 'font-size:16px;margin-top:28px' }, 'Configuration map'),
    h('p', { class: 'muted', style: 'margin-top:0' }, 'Server-wide settings in configuration.json. Scripts read them with $cfg(\'key\') or configurationMap.get(\'key\'), message templates with ${cfg:key}. A value can itself be ${env:NAME}. Secret values, and keys that end in password, secret, token or apiKey, are hidden from everyone but administrators.'),
    error ? h('div', { class: 'problems' }, h('ul', {}, h('li', {}, `configuration.json: ${error}`))) : null,
    h('div', { class: 'table-wrap' }, h('table', {}, h('thead', {}, h('tr', {}, h('th', {}, 'Key'), h('th', {}, 'Value'), h('th', {}, ''), h('th', {}, 'Description'), editable ? h('th', {}, '') : null)), body)),
    editable ? h('div', { style: 'margin-top:8px;display:flex;gap:8px' },
      h('button', { type: 'button', class: 'btn small', onclick: () => { rows.push({ key: '', value: '' }); draw(); } }, 'Add entry'),
      h('button', { type: 'button', class: 'btn small primary', onclick: save }, 'Save')) : null);
}

const GLOBAL_SCRIPT_NOTES = {
  deploy: 'Runs when any channel starts, before its deploy script.',
  undeploy: 'Runs when any channel stops, after its undeploy script.',
  preprocessor: 'Runs on every message\'s raw text before the channel\'s preprocessor. Return the text to use.',
  postprocessor: 'Runs after every channel\'s postprocessor. A value it returns is the reply only when the channel\'s postprocessor returned none.',
};

async function globalScriptsEditor(main, editable) {
  const scripts = await api('/api/global-scripts');
  main.append(h('h2', { style: 'font-size:16px;margin-top:28px' }, 'Global scripts'),
    h('p', { class: 'muted', style: 'margin-top:0' }, 'Scripts that run for every channel, kept in the global folder. Leave one empty to remove it.'));
  for (const s of scripts) {
    const area = h('textarea', { rows: Math.max(4, Math.min(18, s.code.split('\n').length + 1)), spellcheck: 'false', readonly: !editable || null, 'aria-label': `Global ${s.name} script` }, s.code);
    const save = async () => {
      try { await api(`/api/global-scripts/${s.name}`, { method: 'PUT', body: JSON.stringify({ text: area.value }) }); toast('Saved. Channels use it from the next message or start.'); }
      catch (e) { toast(e.message, true); }
    };
    main.append(h('div', { class: 'panel', style: 'margin-bottom:12px' }, h('h3', { class: 'mono' }, `global/${s.name}.js`),
      h('p', { class: 'muted', style: 'margin-top:0' }, GLOBAL_SCRIPT_NOTES[s.name] ?? ''),
      s.error ? h('div', { class: 'problems' }, h('ul', {}, h('li', {}, s.error))) : null, area,
      editable ? h('div', { style: 'margin-top:8px' }, h('button', { class: 'btn small', type: 'button', onclick: save }, 'Save')) : null));
  }
}
render();
