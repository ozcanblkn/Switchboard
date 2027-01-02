// Shared state and the building blocks every page uses: the API client, toasts, formatting, page heads, menus and drawers.
// app.js owns routing and sets hooks.render; the page modules import from here only, so there are no import cycles.
import { h, fill } from './dom.js';
import { icon } from './icons.js';

export const state = { me: undefined, timers: [], dashboard: null, renderId: 0, dirty: false, telemetry: null, chartHours: null };
export const hooks = { render: () => {} };

export async function api(path, options = {}) {
  const res = await fetch(path, {
    ...options,
    headers: { ...(options.body && typeof options.body === 'string' ? { 'Content-Type': 'application/json' } : {}), ...options.headers },
  });
  if (res.status === 401 && !path.startsWith('/api/auth/login')) { state.me = null; state.dirty = false; hooks.render(); throw new Error('Signed out'); }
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

export function toast(text, error = false) {
  document.querySelectorAll('.toast').forEach((t) => t.remove());
  const t = h('div', { class: 'toast' + (error ? ' error' : ''), role: error ? 'alert' : 'status' }, icon(error ? 'warn' : 'check'), h('span', {}, text));
  document.body.append(t);
  setTimeout(() => t.remove(), error ? 7000 : 3000);
}

const nf = new Intl.NumberFormat();
export const num = (n) => nf.format(n ?? 0);

export function ago(iso) {
  if (!iso) return 'Never';
  const s = Math.round((Date.now() - new Date(iso)) / 1000);
  if (s < 5) return 'Just now';
  if (s < 60) return `${s} s ago`;
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  return new Date(iso).toLocaleDateString();
}

export const time = (iso) => new Date(iso).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit' });
export const can = (role) => state.me && (state.me.role === 'admin' || (role === 'operate' && state.me.role === 'operator'));

const STATUS_TEXT = { sent: 'Sent', queued: 'Queued', error: 'Error', filtered: 'Filtered', received: 'Received', transformed: 'Transformed', pending: 'Pending' };
/** A message or delivery status as a small coloured label. */
export const statusChip = (s, text) => h('span', { class: `status ${s}` }, text ?? STATUS_TEXT[s] ?? s);

const STATE_TEXT = { started: 'Running', paused: 'Paused', stopped: 'Stopped', failed: 'Failed', deploying: 'Deploying' };
/** A channel's state with its lamp. */
export const stateBadge = (s) => h('span', { class: `state ${s}` }, STATE_TEXT[s] ?? s);

/** A connector's live state ("Listening", "Connected (2 connections)", "Sending"); the tooltip says since when. */
export function connectionStatus(conn) {
  if (!conn) return null;
  const title = [`${conn.text} since ${new Date(conn.since).toLocaleTimeString()}`, conn.error].filter(Boolean).join('. ');
  return h('span', { class: `conn conn-${conn.state}`, title }, conn.text);
}

export function go(hash) {
  if (location.hash === hash) hooks.render(); else location.hash = hash;
}

export function every(ms, fn) {
  fn();
  const owner = state.renderId;
  const t = setInterval(() => {
    if (owner !== state.renderId) return clearInterval(t);
    if (!document.hidden) fn();
  }, ms);
  state.timers.push(t);
}

export function debounce(fn, ms) {
  let t;
  return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); };
}

/** The same structure on every page: title, one line of description, the actions on the right. */
export function pageHead(title, description, actions = [], before = null) {
  return h('header', { class: 'page-head' },
    before,
    h('div', { class: 'page-title' }, typeof title === 'string' ? h('h1', {}, title) : title, description instanceof Node ? description : description ? h('p', {}, description) : null),
    actions?.filter?.(Boolean).length ? h('div', { class: 'actions' }, actions) : null);
}

/** A section heading inside a page, with optional actions on the right. */
export function sectionHead(title, description, actions = []) {
  return h('div', { class: 'section-head' },
    h('div', {}, h('h2', {}, title), description ? h('p', {}, description) : null),
    actions.filter(Boolean).length ? h('div', { class: 'actions' }, actions) : null);
}

export function button(label, onclick, { kind = '', glyph = null, title = null, type = 'button', disabled = false, ...rest } = {}) {
  return h('button', { class: `btn ${kind}`.trim(), type, onclick, title, disabled: disabled || null, ...rest }, glyph ? icon(glyph) : null, label);
}

export function iconButton(glyph, label, onclick, kind = 'ghost') {
  return h('button', { class: `btn icon-btn ${kind}`, type: 'button', 'aria-label': label, title: label, onclick }, icon(glyph));
}

let openMenu = null;
function closeMenus() { openMenu?.close(); }
document.addEventListener('click', (e) => { if (openMenu && !openMenu.root.contains(e.target)) closeMenus(); });
document.addEventListener('keydown', (e) => { if (e.key === 'Escape' && openMenu) { const b = openMenu.trigger; closeMenus(); b.focus(); } });
window.addEventListener('resize', closeMenus);
window.addEventListener('scroll', closeMenus, true);
window.addEventListener('hashchange', closeMenus);

/**
 * A button that opens a short list of actions. items: [{ label, hint, glyph, onclick, href, download, danger }] or null
 * (skipped) or 'sep'. The list is fixed-positioned, so tables that scroll do not clip it.
 */
export function menu(trigger, items, { label = 'More actions', align = 'end', kind = 'ghost', glyph = 'more' } = {}) {
  const list = items.filter(Boolean);
  const btn = typeof trigger === 'string' || trigger == null
    ? h('button', { class: `btn ${trigger ? '' : 'icon-btn '}${kind}`, type: 'button', 'aria-haspopup': 'menu', 'aria-expanded': 'false', 'aria-label': trigger ? null : label, title: trigger ? null : label },
      trigger ? [trigger, icon('down')] : icon(glyph))
    : trigger;
  const panel = h('div', { class: 'menu-panel', role: 'menu', hidden: true });
  const root = h('div', { class: 'menu' }, btn, panel);
  const entry = {
    root, trigger: btn,
    close() { panel.hidden = true; btn.setAttribute('aria-expanded', 'false'); if (openMenu === entry) openMenu = null; },
  };
  const choose = (item) => (e) => { entry.close(); item.onclick?.(e); };
  fill(panel, list.map((item) => item === 'sep' ? h('div', { class: 'menu-sep', role: 'separator' })
    : h(item.href ? 'a' : 'button', {
      class: 'menu-item' + (item.danger ? ' danger' : ''), role: 'menuitem', type: item.href ? null : 'button', href: item.href ?? null,
      download: item.download ? '' : null, onclick: choose(item), disabled: item.disabled || null,
    }, item.glyph ? icon(item.glyph) : h('span', { class: 'menu-gap' }), h('span', { class: 'menu-text' }, item.label, item.hint ? h('small', {}, item.hint) : null))));
  btn.addEventListener('click', (e) => {
    e.stopPropagation();
    if (!panel.hidden) { entry.close(); return; }
    closeMenus();
    panel.hidden = false;
    btn.setAttribute('aria-expanded', 'true');
    const r = btn.getBoundingClientRect();
    const w = panel.offsetWidth, hgt = panel.offsetHeight;
    const left = align === 'end' ? Math.max(8, r.right - w) : Math.min(r.left, innerWidth - w - 8);
    const below = r.bottom + 6 + hgt < innerHeight;
    panel.style.left = `${left}px`;
    panel.style.top = `${below ? r.bottom + 6 : Math.max(8, r.top - hgt - 6)}px`;
    openMenu = entry;
    panel.querySelector('.menu-item:not([disabled])')?.focus();
  });
  panel.addEventListener('keydown', (e) => {
    const items = [...panel.querySelectorAll('.menu-item:not([disabled])')];
    const i = items.indexOf(document.activeElement);
    if (e.key === 'ArrowDown') { e.preventDefault(); items[(i + 1) % items.length]?.focus(); }
    if (e.key === 'ArrowUp') { e.preventDefault(); items[(i - 1 + items.length) % items.length]?.focus(); }
  });
  return root;
}

/** A modal dialog; returns { dlg, close }. body is the content between the title and the buttons. */
export function dialog(title, body, buttons, { wide = false, onClose = null } = {}) {
  const dlg = h('dialog', { class: wide ? 'wide' : '', 'aria-label': title });
  const close = () => dlg.close();
  dlg.append(h('div', { class: 'dialog-head' }, h('h2', {}, title), iconButton('close', 'Close', close)),
    h('div', { class: 'dialog-body' }, body),
    ...(buttons?.length ? [h('div', { class: 'dialog-foot' }, buttons)] : []));
  document.body.append(dlg);
  // a dialog closed because the page changed must not act on the new page
  dlg.addEventListener('close', () => { dlg.remove(); if (!dlg.dataset.replaced) onClose?.(); });
  dlg.showModal();
  return { dlg, close };
}

/** A panel that slides in from the right over the page. Returns { dlg, body, close }. */
export function drawer(title, { subtitle = null, actions = [], onClose = null, className = '' } = {}) {
  const body = h('div', { class: 'drawer-body' });
  const dlg = h('dialog', { class: `drawer ${className}`.trim(), 'aria-label': typeof title === 'string' ? title : null });
  const close = () => dlg.close();
  const head = h('div', { class: 'drawer-head' },
    h('div', { class: 'drawer-title' }, typeof title === 'string' ? h('h2', {}, title) : title, subtitle ? h('p', {}, subtitle) : null),
    h('div', { class: 'actions' }, actions.filter(Boolean), iconButton('close', 'Close', close)));
  dlg.append(head, body);
  document.body.append(dlg);
  // a click on the backdrop lands on the dialog element itself
  dlg.addEventListener('click', (e) => { if (e.target === dlg) close(); });
  // a dialog closed because the page changed must not act on the new page
  dlg.addEventListener('close', () => { dlg.remove(); if (!dlg.dataset.replaced) onClose?.(); });
  dlg.showModal();
  return { dlg, head, body, close };
}

/** Underlined tabs. tabs: [[key, label, extra?]]. onSelect(key) is called on click. */
export function tabBar(tabs, current, onSelect, { label = 'Sections', className = '' } = {}) {
  const bar = h('div', { class: `tabs ${className}`.trim(), role: 'tablist', 'aria-label': label });
  fill(bar, tabs.filter(Boolean).map(([key, text, extra]) => h('button', {
    role: 'tab', type: 'button', 'aria-selected': String(key === current), tabindex: key === current ? '0' : '-1',
    onclick: () => onSelect(key),
  }, text, extra ?? null)));
  bar.addEventListener('keydown', (e) => {
    if (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft') return;
    const all = [...bar.querySelectorAll('[role="tab"]')];
    const i = all.indexOf(document.activeElement);
    const next = all[(i + (e.key === 'ArrowRight' ? 1 : -1) + all.length) % all.length];
    next?.focus();
    next?.click();
  });
  // on narrow screens the bar scrolls sideways: keep the chosen tab in view
  requestAnimationFrame(() => {
    const sel = bar.querySelector('[aria-selected="true"]');
    if (sel && bar.scrollWidth > bar.clientWidth) bar.scrollLeft = Math.max(0, sel.offsetLeft - bar.offsetLeft - 16);
  });
  return bar;
}

/** A collapsible group of settings; opens by itself when it holds values. */
export function disclosure(title, content, { open = false, hint = null, className = '' } = {}) {
  return h('details', { class: `disclosure ${className}`.trim(), open: open || null },
    h('summary', {}, icon('chevron'), h('span', { class: 'disclosure-title' }, title), hint ? h('span', { class: 'disclosure-hint' }, hint) : null),
    h('div', { class: 'disclosure-body' }, content));
}

export function empty(text, action = null) {
  return h('div', { class: 'empty' }, h('p', {}, text), action);
}

export function banner(title, text, kind = 'error') {
  return h('div', { class: `banner ${kind}`, role: kind === 'error' ? 'alert' : 'note' }, icon(kind === 'error' ? 'warn' : 'info'),
    h('div', {}, title ? h('strong', {}, title) : null, text ? [' ', text] : null));
}

export const SOURCE_LABELS = { mllp: 'MLLP', http: 'HTTP', soap: 'SOAP', file: 'File', sftp: 'SFTP', ftp: 'FTP', s3: 'S3', dicom: 'DICOM', database: 'Database', channel: 'Channel reader', script: 'JavaScript', email: 'E-mail' };
export const DATA_TYPE_LABELS = { hl7v2: 'HL7 v2', json: 'JSON', xml: 'XML', raw: 'Raw text', delimited: 'Delimited', x12: 'X12', dicom: 'DICOM' };

export function sampleFor(type) {
  if (type === 'json') return JSON.stringify({ patient: { mrn: 'MRN100001', name: 'Jane Doe' }, event: 'admit' }, null, 2);
  if (type === 'xml') return '<order id="ORD1"><patient mrn="MRN100001"><name>Jane Doe</name></patient></order>';
  // metadata only: the test bench has no object to send, so a DICOM sender would report that
  if (type === 'dicom') return JSON.stringify({ patientId: 'MRN100001', patientName: 'Doe^Jane', modality: 'CT', accessionNumber: 'ACC1001', studyInstanceUid: '2.25.271828182845904523536028747135266249', tags: { InstitutionName: 'NORTH' } }, null, 2);
  const ts = new Date().toISOString().replace(/\D/g, '').slice(0, 14);
  return [`MSH|^~\\&|HIS|NORTH|SWITCHBOARD|NORTH|${ts}||ADT^A01|TEST${ts.slice(8)}|P|2.5`, `EVN|A01|${ts}`,
    'PID|1||MRN100001^^^NORTH^MR||Doe^Jane^Q||19800101|F', 'PV1|1|I|ICU^04^A'].join('\n');
}

/** Light, dark, or whatever the operating system uses. Kept in this browser only. */
export function themeSwitch() {
  const current = () => document.documentElement.dataset.theme ?? 'system';
  const box = h('div', { class: 'theme-switch', role: 'group', 'aria-label': 'Theme' });
  const draw = () => fill(box, [['light', 'Light', 'sun'], ['dark', 'Dark', 'moon'], ['system', 'System', 'system']].map(([value, label, glyph]) =>
    h('button', { type: 'button', 'aria-pressed': String(current() === value), title: value === 'system' ? 'Follow the operating system' : `${label} theme`,
      onclick: (e) => {
        e.stopPropagation();
        if (value === 'system') delete document.documentElement.dataset.theme; else document.documentElement.dataset.theme = value;
        try { value === 'system' ? localStorage.removeItem('switchboard.theme') : localStorage.setItem('switchboard.theme', value); } catch { /* the choice lasts until the page reloads */ }
        draw();
      } }, icon(glyph), label)));
  draw();
  return box;
}
