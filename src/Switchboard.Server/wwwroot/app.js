import { contentView, pretty } from './hl7view.js';

// ---------------------------------------------------------------- helpers

function h(tag, attrs, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs ?? {})) {
    if (v == null || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'class') el.className = v;
    else if (k === 'html') el.innerHTML = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat(Infinity)) if (c != null && c !== false) el.append(c instanceof Node ? c : String(c));
  return el;
}

/** replaceChildren that accepts the same nested arrays and nulls as h(). */
function fill(el, ...children) {
  el.replaceChildren(...children.flat(Infinity).filter((c) => c != null && c !== false && c !== ''));
}

async function api(path, options = {}) {
  const res = await fetch(path, {
    ...options,
    headers: { ...(options.body && typeof options.body === 'string' ? { 'Content-Type': 'application/json' } : {}), ...options.headers },
  });
  if (res.status === 401 && !path.startsWith('/api/auth/login')) { state.me = null; render(); throw new Error('Signed out'); }
  const text = await res.text();
  const data = text ? (() => { try { return JSON.parse(text); } catch { return text; } })() : null;
  if (!res.ok) {
    const detail = data?.errors ? Object.values(data.errors).flat().join('\n') : data?.detail ?? data?.title ?? res.statusText;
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

function debounce(fn, ms) {
  let t;
  return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); };
}

// ---------------------------------------------------------------- state and routing

const state = { me: undefined, timers: [], dashboard: null, renderId: 0 };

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
  if (!state.me) { root.replaceChildren(loginView()); return; }

  const { parts, params } = route();
  const section = parts[0] ?? 'channels';
  const main = h('main', { id: 'main', tabindex: '-1' });
  root.replaceChildren(h('div', { class: 'shell' }, rail(section), main));
  try {
    if (section === 'channels' && parts[1]) await channelView(main, decodeURIComponent(parts[1]), params);
    else if (section === 'new') await editorPage(main, null);
    else if (section === 'messages') await messagesView(main, params);
    else if (section === 'events') await eventsView(main);
    else if (section === 'library') await libraryView(main);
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
  const link = (href, label, key, extra) => h('a', { href, 'aria-current': section === key ? 'page' : null }, label, extra);
  const errors = state.dashboard?.totals?.errored;
  return h('nav', { class: 'rail', 'aria-label': 'Main' },
    h('div', { class: 'brand' }, logo(), 'Switchboard'),
    link('#/', 'Channels', 'channels'),
    link('#/messages', 'Messages', 'messages', errors ? h('span', { class: 'count', title: `${errors} messages with errors` }, num(errors)) : null),
    link('#/events', 'Events', 'events'),
    link('#/library', 'Templates & lookups', 'library'),
    h('div', { class: 'spacer' }),
    h('div', { class: 'who' }, `${state.me.username} (${state.me.role})`, h('br'),
      h('button', { type: 'button', onclick: async () => { await api('/api/auth/logout', { method: 'POST' }); state.me = null; render(); } }, 'Sign out')));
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
        render();
      } catch (err) { error.textContent = err.status === 429 ? 'Too many attempts. Wait a minute and try again.' : err.message; }
    },
  },
  h('h1', {}, logo(), 'Switchboard'),
  h('label', { class: 'field' }, 'Username', h('input', { type: 'text', name: 'username', autocomplete: 'username', required: true, autofocus: true })),
  h('label', { class: 'field' }, 'Password', h('input', { type: 'password', name: 'password', autocomplete: 'current-password', required: true })),
  error,
  h('button', { class: 'btn primary', type: 'submit' }, 'Sign in'));
  return h('div', { class: 'login' }, form);
}

// ---------------------------------------------------------------- dashboard

async function dashboardView(main) {
  const totals = h('div', { class: 'totals' });
  const problems = h('div');
  const body = h('tbody');
  main.append(
    h('div', { class: 'page-head' },
      h('div', {}, h('h1', {}, 'Channels'), h('p', {}, 'Every interface on this engine. Counts cover the retained message history.')),
      can('admin') ? h('div', { class: 'actions' }, h('a', { class: 'btn primary', href: '#/new' }, 'New channel')) : null),
    problems, totals,
    h('div', { class: 'table-wrap' }, h('table', {},
      h('thead', {}, h('tr', {}, h('th', {}, 'Channel'), h('th', {}, 'State'), h('th', {}, 'Source'),
        h('th', { class: 'n' }, 'Received'), h('th', { class: 'n' }, 'Filtered'), h('th', { class: 'n' }, 'Queued'),
        h('th', { class: 'n' }, 'Sent'), h('th', { class: 'n' }, 'Errors'), h('th', {}, 'Last message'), h('th', {}, h('span', { class: 'hidden' }, 'Actions')))),
      body)));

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
    if (!d.channels.length) {
      body.replaceChildren(h('tr', {}, h('td', { colspan: 10, class: 'empty' }, 'No channels yet. Add a JSON file to the channels folder, or create one here.')));
      return;
    }
    body.replaceChildren(...d.channels.map(({ channel: c, stats: s }) => h('tr', { class: 'clickable', onclick: (e) => { if (!e.target.closest('button, a')) go(`#/channels/${c.id}`); } },
      h('td', {}, h('a', { class: 'name', href: `#/channels/${c.id}` }, c.name), c.tags.length ? h('span', { class: 'tags' }, c.tags.map((tag) => h('span', { class: 'tag' }, tag))) : null,
        c.description ? h('span', { class: 'sub' }, c.description) : null),
      h('td', {}, h('span', { class: `state ${c.state}`, title: c.lastError ?? '' }, c.state)),
      h('td', { class: 'mono' }, c.source),
      h('td', { class: 'n' }, num(s.received)), h('td', { class: 'n' }, num(s.filtered)),
      h('td', { class: 'n' + (s.queued ? ' q-nonzero' : '') }, num(s.queued)), h('td', { class: 'n' }, num(s.sent)),
      h('td', { class: 'n' + (s.errored ? ' e-nonzero' : '') }, s.errored ? h('a', { href: `#/messages?channel=${c.id}&status=error` }, num(s.errored)) : '0'),
      h('td', { class: 'muted' }, ago(s.lastMessageAt)),
      h('td', {}, can('operate') ? channelButtons(c, () => render()) : null))));
  });
}

function channelButtons(c, after) {
  const act = (action) => async () => {
    try { await api(`/api/channels/${c.id}/${action}`, { method: 'POST' }); toast(`${c.name}: ${action === 'stop' ? 'stopped' : action === 'pause' ? 'paused' : 'started'}`); after(); }
    catch (e) { toast(e.message, true); }
  };
  const running = c.state === 'started';
  return h('div', { class: 'row-actions' },
    running ? h('button', { class: 'btn small', type: 'button', onclick: act('pause'), title: 'Stop accepting messages; queues keep sending' }, 'Pause') : null,
    c.state !== 'started' ? h('button', { class: 'btn small', type: 'button', onclick: act('start') }, c.state === 'paused' ? 'Resume' : 'Start') : null,
    c.state !== 'stopped' ? h('button', { class: 'btn small', type: 'button', onclick: act('stop') }, 'Stop') : null);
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
      c && can('operate') ? h('button', { class: 'btn', type: 'button', onclick: () => sendDialog(c) }, 'Send a message') : null,
      c && can('operate') ? channelButtons(c, () => render()) : null));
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
    s('text', { x: 14, y: 24 }, `Source: ${c.sourceType}`),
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

function sampleFor(type) {
  if (type === 'json') return JSON.stringify({ patient: { mrn: 'MRN100001', name: 'Jane Doe' }, event: 'admit' }, null, 2);
  if (type === 'xml') return '<order id="ORD1"><patient mrn="MRN100001"><name>Jane Doe</name></patient></order>';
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
  const editor = h('textarea', { spellcheck: 'false', 'aria-label': 'Channel definition (JSON)', readonly: readOnly || null },
    JSON.stringify(definition ?? NEW_CHANNEL, null, 2));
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
  const run = h('button', { class: 'btn', type: 'button', disabled: !can('operate') || null, onclick: async () => {
    const value = parse();
    if (value instanceof Error) return toast('Fix the JSON first', true);
    try {
      const r = await api('/api/channels/test', { method: 'POST', body: JSON.stringify({ channel: value, message: sample.value.replace(/\n/g, '\r') }) });
      out.replaceChildren(...testResult(r));
    } catch (e) { toast(e.message, true); }
  } }, 'Run test');

  container.append(h('div', { class: 'editor-grid' },
    h('div', { class: 'editor' }, editor, problems,
      h('div', { style: 'display:flex;gap:8px;margin-top:10px' }, save,
        !isNew && can('admin') ? h('button', { class: 'btn danger', type: 'button', onclick: async () => {
          if (!confirm(`Delete channel ${id}? Its file is removed and the channel undeployed. Stored messages are kept until pruned.`)) return;
          await api(`/api/channels/${encodeURIComponent(id)}`, { method: 'DELETE' });
          toast('Channel deleted');
          go('#/');
        } }, 'Delete') : null)),
    h('div', { class: 'panel' }, h('h3', {}, 'Test bench'),
      h('p', { class: 'muted', style: 'margin:0 0 8px;font-size:13px' }, 'Runs the filters and transformers in the editor (saved or not) against this message. Nothing is stored or sent.'),
      sample, h('div', { style: 'margin:8px 0 12px' }, run), out)));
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
  return h('div', { class: 'table-wrap' }, h('table', {},
    h('thead', {}, h('tr', {}, h('th', {}, 'ID'), h('th', {}, 'Received'), showChannel ? h('th', {}, 'Channel') : null, h('th', {}, 'Type'),
      h('th', {}, 'Control ID'), h('th', {}, 'Status'), h('th', {}, 'Destinations'), compact ? null : h('th', { class: 'n' }, 'ms'))),
    h('tbody', {}, items.map((m) => h('tr', { class: 'clickable' + (selected === m.id ? ' selected' : ''), onclick: () => onSelect(m), tabindex: 0, onkeydown: (e) => { if (e.key === 'Enter') onSelect(m); } },
      h('td', { class: 'num' }, m.id), h('td', { class: 'muted nowrap' }, time(m.receivedAt)),
      showChannel ? h('td', { class: 'nowrap' }, m.channelId) : null,
      h('td', { class: 'mono' }, m.summary ?? ''), h('td', { class: 'mono' }, m.correlationId ?? ''),
      h('td', {}, statusChip(m.status), m.error ? h('span', { class: 'sub', title: m.error }, m.error.length > 70 ? m.error.slice(0, 69) + '…' : m.error) : null),
      h('td', {}, h('div', { class: 'dest-list' }, m.destinations.map((d) => h('span', { class: `status ${d.status}`, title: `${d.name}: ${d.status}${d.attempts > 1 ? `, ${d.attempts} attempts` : ''}` }, d.name)))),
      compact ? null : h('td', { class: 'n muted' }, m.processingMs.toFixed(1)))))));
}

async function messagesView(main, params) {
  const channels = (state.dashboard ?? await api('/api/dashboard')).channels.map((c) => c.channel);
  const set = (k, v) => { v ? params.set(k, v) : params.delete(k); if (k !== 'id') params.delete('id'); go(`#/messages?${params}`); };
  const search = h('input', { type: 'search', placeholder: 'Search message content: name, MRN, code, control ID', value: params.get('q') ?? '', 'aria-label': 'Search messages',
    onkeydown: (e) => { if (e.key === 'Enter') set('q', search.value.trim()); } });
  const channel = h('select', { 'aria-label': 'Channel', onchange: () => set('channel', channel.value) },
    h('option', { value: '' }, 'All channels'), channels.map((c) => h('option', { value: c.id, selected: params.get('channel') === c.id || null }, c.name)));
  const status = h('select', { 'aria-label': 'Status', onchange: () => set('status', status.value) },
    h('option', { value: '' }, 'Any status'), ['sent', 'queued', 'error', 'filtered', 'received'].map((s) => h('option', { value: s, selected: params.get('status') === s || null }, s)));

  const list = h('div');
  const detail = h('div', { class: 'detail' + (params.get('id') ? '' : ' hidden') });
  const split = h('div', { class: 'split' + (params.get('id') ? '' : ' single') }, list, detail);
  main.append(h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Messages'), h('p', {}, 'Every message, every stage and every delivery attempt.'))),
    h('div', { class: 'filters' }, search, channel, status, h('button', { class: 'btn', type: 'button', onclick: () => set('q', search.value.trim()) }, 'Search')),
    split);

  const query = new URLSearchParams();
  for (const k of ['channel', 'status', 'q']) if (params.get(k)) query.set(k, params.get(k));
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
  if (selectedId) await messageDetail(detail, selectedId, params);
}

async function messageDetail(container, id, params) {
  const m = await api(`/api/messages/${id}`);
  const s = m.message;
  const tabs = [['raw', 'Received', m.raw], ['transformed', 'Transformed', m.transformed], ['response', 'Response', m.response],
    ...m.destinations.map((d, i) => [`d${i}`, d.name, d])];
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
    const d = t[2];
    fill(pane,
      h('dl', { class: 'kv' }, h('dt', {}, 'Status'), h('dd', {}, statusChip(d.status)), h('dt', {}, 'Attempts'), h('dd', {}, d.attempts),
        d.sentAt ? [h('dt', {}, 'Sent'), h('dd', {}, time(d.sentAt))] : null,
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
        can('operate') && m.raw ? h('button', { class: 'btn small', type: 'button', onclick: async () => {
          try { const r = await api(`/api/messages/${s.id}/reprocess`, { method: 'POST' }); toast(`Reprocessed as message ${r.messageId}`); params.set('id', r.messageId); go(`#/messages?${params}`); }
          catch (e) { toast(e.message, true); }
        } }, 'Reprocess') : null,
        h('button', { class: 'btn small icon-btn', type: 'button', 'aria-label': 'Close', onclick: () => { params.delete('id'); go(`#/messages?${params}`); } }, '✕'))),
    h('dl', { class: 'kv' },
      h('dt', {}, 'Channel'), h('dd', {}, h('a', { href: `#/channels/${s.channelId}` }, s.channelId)),
      h('dt', {}, 'Received'), h('dd', {}, `${time(s.receivedAt)}, processed in ${s.processingMs.toFixed(1)} ms`),
      s.summary ? [h('dt', {}, 'Type'), h('dd', { class: 'mono' }, s.summary)] : null,
      s.correlationId ? [h('dt', {}, 'Control ID'), h('dd', { class: 'mono' }, s.correlationId)] : null,
      m.filterReason ? [h('dt', {}, 'Filtered'), h('dd', {}, m.filterReason)] : null,
      s.error ? [h('dt', {}, 'Error'), h('dd', { style: 'color:var(--error)' }, s.error)] : null,
      mapView('sourceMap', m.sourceMap), mapView('channelMap', m.channelMap),
      m.log?.length ? [h('dt', {}, 'Script log'), h('dd', { class: 'mono' }, m.log.map((l) => h('div', {}, `${l.level} ${l.text}`)))] : null),
    tabBar, pane);
  show(current);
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
    h('p', {}, 'Code templates are JavaScript functions every script can call. Lookup tables translate codes in map steps and in scripts with lookup(table, code, fallback).'))));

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

  main.append(h('h2', { style: 'font-size:16px;margin-top:28px' }, 'Lookup tables'));
  for (const l of lookups) {
    const csv = Object.entries(l.rows).map(([k, v]) => `${k},${v}`).join('\n');
    const area = h('textarea', { rows: Math.min(14, Object.keys(l.rows).length + 1), spellcheck: 'false', readonly: !editable || null, 'aria-label': `Lookup ${l.name}` }, csv);
    main.append(h('div', { class: 'panel', style: 'margin-bottom:12px' }, h('h3', { class: 'mono' }, `lookups/${l.name}.csv`, h('span', { class: 'muted', style: 'font-family:var(--sans);font-weight:400' }, `  ${Object.keys(l.rows).length} codes`)), area,
      editable ? h('div', { style: 'margin-top:8px' }, h('button', { class: 'btn small', type: 'button', onclick: saveText(`/api/lookups/${l.name}`, area) }, 'Save')) : null));
  }
}

render();
