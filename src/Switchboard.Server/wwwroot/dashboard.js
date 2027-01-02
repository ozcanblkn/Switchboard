// The channel list (the start page) and the channel map.
import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { throughputChart } from './charts.js';
import { channelMap } from './map.js';
import { mirthImportDialog } from './mirth.js';
import { state, api, toast, go, hooks, can, num, ago, every, pageHead, sectionHead, menu, empty, stateBadge, connectionStatus, SOURCE_LABELS, DATA_TYPE_LABELS } from './ui.js';
import { stateItems, sendDialog, lifetimeTitle, resetChannelStatistics, resetAllStatistics } from './actions.js';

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
      hooks.render();
    } catch (e) { toast(e.message, true); }
  });
  document.body.append(input);
  input.click();
}

/** Export, import and the Mirth importer behind one button. */
function configMenu() {
  return menu('Import and export', [
    { label: 'Export all', hint: 'Channels, templates, lookups and alert rules as one file', glyph: 'download', href: '/api/config/export', download: true },
    { label: 'Import a file', hint: 'A channel or a configuration bundle exported here', glyph: 'upload', onclick: importConfig },
    'sep',
    { label: 'Import from Mirth Connect', hint: 'Convert channel or server exports, with a preview', glyph: 'transfer', onclick: () => mirthImportDialog({ api, toast, onSaved: hooks.render }) },
  ], { kind: '' });
}

/** "MLLP 0.0.0.0:6661" reads better as a label and an address; a running channel adds what the source is doing. */
function sourceCell(c) {
  const label = SOURCE_LABELS[c.sourceType] ?? c.sourceType;
  const rest = c.source.startsWith(`${label} `) ? c.source.slice(label.length).trim() : c.source === label ? '' : c.source;
  const live = c.state === 'started' || c.state === 'paused' ? connectionStatus(c.sourceConnection) : null;
  // the state gets a line of its own: beside the label, "Connected (2 connections)" pushed the table wider than the page
  return h('td', { class: 'c-source' }, h('span', { class: 'cell-main' }, label),
    h('span', { class: 'cell-sub mono', title: c.source }, rest || DATA_TYPE_LABELS[c.dataType] || c.dataType),
    live ? h('span', { class: 'cell-sub' }, live) : null);
}

const count = (value, cls = '', href = null, title = null) => {
  const text = num(value);
  return h('td', { class: `n${value ? ` ${cls}` : ' zero'}`, title }, href && value ? h('a', { href, title: 'Show these messages', onclick: (e) => e.stopPropagation() }, text) : text);
};

function channelRow(c, s) {
  const open = () => go(`#/channels/${c.id}`);
  const actions = can('operate') ? menu(null, [
    { label: 'Open', glyph: 'arrow', onclick: open },
    ...stateItems(c),
    { label: 'Send a message', glyph: 'send', onclick: () => sendDialog(c) },
    { label: 'View messages', glyph: 'messages', href: `#/messages?channel=${c.id}` },
    'sep',
    { label: 'Reset statistics', hint: 'Counts start again from zero', glyph: 'retry', onclick: () => resetChannelStatistics(c) },
  ], { label: `Actions for ${c.name}` }) : null;
  return h('tr', { class: 'clickable', onclick: (e) => { if (!e.target.closest('button, a, .menu')) open(); } },
    h('td', { class: 'c-state' }, stateBadge(c.state)),
    h('td', { class: 'c-name' },
      h('a', { class: 'row-title', href: `#/channels/${c.id}` }, c.name),
      c.state === 'failed' && c.lastError ? h('span', { class: 'cell-sub error-text', title: c.lastError }, c.lastError)
        : c.description ? h('span', { class: 'cell-sub', title: c.description }, c.description) : null),
    sourceCell(c),
    count(s.received, '', null, lifetimeTitle(s.received, s.lifetime?.received)), count(s.sent, '', null, lifetimeTitle(s.sent, s.lifetime?.sent)),
    count(s.filtered, 'filtered', null, lifetimeTitle(s.filtered, s.lifetime?.filtered)), count(s.queued, 'queued'),
    count(s.errored, 'errored', `#/messages?channel=${c.id}&status=error`, lifetimeTitle(s.errored, s.lifetime?.errored)),
    h('td', { class: 'c-last muted nowrap' }, ago(s.lastMessageAt)),
    h('td', { class: 'c-actions' }, actions));
}

// Folded groups are remembered per browser, so a long list stays the way the operator left it.
const FOLDED_KEY = 'switchboard.foldedGroups';
const folded = () => { try { return new Set(JSON.parse(localStorage.getItem(FOLDED_KEY) ?? '[]')); } catch { return new Set(); } };
function toggleFolded(name) {
  const set = folded();
  if (!set.delete(name)) set.add(name);
  localStorage.setItem(FOLDED_KEY, JSON.stringify([...set]));
}

/**
 * Channel rows under one collapsible heading per group (the channel's "group" field), groups in name order and
 * ungrouped channels last. Without any group the list stays flat. While searching every group is open, so a match
 * is never hidden in a folded one.
 */
function groupedRows(rows, searching, redraw) {
  if (!rows.some(({ channel: c }) => c.group)) return rows.map(({ channel: c, stats: s }) => channelRow(c, s));
  const names = [...new Set(rows.map(({ channel: c }) => c.group ?? ''))]
    .sort((a, b) => (a === '') - (b === '') || a.localeCompare(b, undefined, { sensitivity: 'base' }));
  const closed = folded();
  return names.map((name) => {
    const members = rows.filter(({ channel: c }) => (c.group ?? '') === name);
    const open = searching || !closed.has(name);
    const errors = members.reduce((n, { stats: s }) => n + (s.errored ?? 0), 0);
    const running = members.filter(({ channel: c }) => c.state === 'started').length;
    const head = h('tr', { class: 'group-row' }, h('td', { colspan: 10 },
      h('button', { type: 'button', class: 'group-toggle', 'aria-expanded': String(open), disabled: searching || null,
        onclick: () => { toggleFolded(name); redraw(); } },
        icon(open ? 'down' : 'chevron'), h('span', { class: 'group-name' }, name || 'Ungrouped'),
        h('span', { class: 'group-meta' }, `${members.length} channel${members.length === 1 ? '' : 's'}, ${running} running`),
        errors ? h('span', { class: 'group-meta errored' }, `${num(errors)} error${errors === 1 ? '' : 's'}`) : null)));
    return [head, open ? members.map(({ channel: c, stats: s }) => channelRow(c, s)) : null];
  });
}

export async function dashboardView(main) {
  const summary = h('p');
  const problems = h('div');
  const stats = h('div', { class: 'stat-strip', role: 'list' });
  const search = h('input', { type: 'search', placeholder: 'Find a channel', 'aria-label': 'Find a channel', value: state.channelFilter ?? '',
    oninput: () => { state.channelFilter = search.value; draw(); } });
  const body = h('tbody');
  const tableBox = h('div', { class: 'table-card' });
  const chart = h('div');
  main.append(
    pageHead('Channels', summary, [
      can('operate') ? menu(null, [
        { label: 'Reset all statistics', hint: 'Counts of every channel start again from zero', glyph: 'retry', danger: true, onclick: () => resetAllStatistics() },
      ], { label: 'More actions for the channel list', kind: '' }) : null,
      can('admin') ? configMenu() : null,
      can('admin') ? h('a', { class: 'btn primary', href: '#/new' }, icon('plus'), 'New channel') : null]),
    problems, stats,
    h('div', { class: 'toolbar' }, h('div', { class: 'search-box' }, icon('search'), search)),
    tableBox,
    sectionHead('Activity', 'Messages received on this engine, with the ones that failed.'), chart);

  let data = null;
  const draw = () => {
    if (!data) return;
    if (!data.channels.length) {
      fill(tableBox, empty('No channels yet. Add a JSON file to the channels folder, or create one here.',
        can('admin') ? h('a', { class: 'btn primary', href: '#/new' }, icon('plus'), 'New channel') : null));
      return;
    }
    const q = (state.channelFilter ?? '').trim().toLowerCase();
    const rows = data.channels.filter(({ channel: c }) => !q || [c.name, c.id, c.description, c.group, ...(c.tags ?? [])].some((t) => t?.toLowerCase().includes(q)));
    fill(body, rows.length ? groupedRows(rows, !!q, draw)
      : h('tr', {}, h('td', { colspan: 10, class: 'empty-row' }, `No channel matches "${search.value.trim()}".`)));
    if (!body.isConnected) fill(tableBox, h('table', { class: 'table channels-table' },
      h('thead', {}, h('tr', {},
        h('th', { class: 'c-state' }, 'Status'), h('th', {}, 'Channel'), h('th', { class: 'c-source' }, 'Source'),
        h('th', { class: 'n' }, 'Received'), h('th', { class: 'n' }, 'Sent'), h('th', { class: 'n' }, 'Filtered'), h('th', { class: 'n' }, 'Queued'), h('th', { class: 'n' }, 'Errors'),
        h('th', { class: 'c-last' }, 'Last message'), h('th', { class: 'c-actions' }, h('span', { class: 'sr-only' }, 'Actions')))),
      body));
  };

  every(3000, async () => {
    data = await api('/api/dashboard');
    state.dashboard = data;
    const t = data.totals;
    const stat = (label, value, cls, href, title = null) => h(href && value ? 'a' : 'div', { class: `stat ${cls}${value ? '' : ' zero'}`, role: 'listitem', href: href && value ? href : null, title },
      h('span', { class: 'stat-label' }, label), h('span', { class: 'stat-value' }, num(value)));
    const l = t.lifetime ?? {};
    fill(stats, stat('Received', t.received, 'received', null, lifetimeTitle(t.received, l.received)), stat('Sent', t.sent, 'sent', null, lifetimeTitle(t.sent, l.sent)),
      stat('Filtered', t.filtered, 'filtered', null, lifetimeTitle(t.filtered, l.filtered)),
      stat('Queued', t.queued, 'queued'), stat('Errors', t.errored, 'errored', '#/messages?status=error', lifetimeTitle(t.errored, l.errored)));
    fill(problems, data.problems.length ? h('div', { class: 'banner error', role: 'alert' }, icon('warn'), h('div', {},
      h('strong', {}, `${data.problems.length} configuration file${data.problems.length > 1 ? 's' : ''} could not be deployed`),
      h('ul', {}, data.problems.map((p) => h('li', {}, h('span', { class: 'mono' }, p.file), ': ', p.error))))) : null);
    const running = data.channels.filter((x) => x.channel.state === 'started').length;
    summary.textContent = data.channels.length
      ? `${running} of ${data.channels.length} channels running. Counts cover the retained messages since each channel's last statistics reset; hover a count for its lifetime total.`
      : 'Every interface on this engine appears here.';
    draw();
  });

  const ranges = [[1, '1 hour'], [24, '24 hours'], [168, '7 days']];
  const drawChart = async () => {
    let hours = state.chartHours ?? 24;
    let all = await api(`/api/throughput?hours=${hours}`);
    // a fresh engine has a few minutes of traffic: open on the last hour rather than a nearly empty day
    if (state.chartHours == null) {
      const first = Math.min(...all.buckets.map((b) => new Date(b.start).getTime()));
      state.chartHours = hours = all.buckets.length && Date.now() - first < 2 * 3600e3 ? 1 : 24;
      if (hours === 1) all = await api('/api/throughput?hours=1');
    }
    const picker = h('div', { class: 'segmented', role: 'group', 'aria-label': 'Time range' }, ranges.map(([v, l]) =>
      h('button', { type: 'button', 'aria-pressed': String(v === hours), onclick: () => { state.chartHours = v; drawChart(); } }, l)));
    fill(chart, all.buckets.length ? throughputChart(all, picker) : h('div', { class: 'card' }, empty('No messages in this period.')));
  };
  every(60000, drawChart);
}

export async function mapView(main) {
  const body = h('div');
  main.append(pageHead('Channel map', 'How messages move between the channels on this engine. Cable colours show how each route is doing.'), body);
  every(5000, async () => {
    const d = await api('/api/dashboard');
    state.dashboard = d;
    fill(body, d.channels.length ? channelMap(d.channels.map((x) => x.channel), go) : h('div', { class: 'card' }, empty('No channels yet.')));
  });
}
