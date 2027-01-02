// One channel: how it is doing (overview), its settings (the editor) and its events.
import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { state, api, toast, go, hooks, can, num, time, every, pageHead, sectionHead, menu, tabBar, empty, stateBadge, statusChip, button, SOURCE_LABELS, DATA_TYPE_LABELS } from './ui.js';
import { channelAction, stateItems, sendDialog, lifetimeTitle, resetNote, resetStatisticsDialog } from './actions.js';
import { editorPage } from './editor.js';
import { eventsList, connectionLog } from './events.js';

export async function channelView(main, id, params) {
  // "definition" is the old name of the settings tab, still used by bookmarks
  let tab = params.get('tab') ?? 'overview';
  if (tab === 'definition') tab = 'settings';
  const data = await api(`/api/channels/${encodeURIComponent(id)}`);
  const c = data.status;
  const def = data.definition;
  const name = c?.name ?? def?.name ?? id;
  const enc = encodeURIComponent(id);

  const primary = c && can('operate')
    ? (c.state === 'started'
      ? button('Pause', () => channelAction(c, 'pause'), { glyph: 'pause', title: 'Stop accepting messages; queues keep sending' })
      : button(c.state === 'paused' ? 'Resume' : 'Start', () => channelAction(c, 'start'), { kind: 'primary', glyph: 'play' }))
    : null;
  const more = menu(null, [
    c && can('operate') ? { label: 'Send a message', glyph: 'send', onclick: () => sendDialog(c) } : null,
    c && can('operate') && c.state !== 'stopped' ? stateItems(c).find((i) => i?.label === 'Stop') : null,
    { label: 'View messages', glyph: 'messages', href: `#/messages?channel=${id}` },
    c && can('operate') ? { label: 'Reset statistics', hint: 'The channel or one destination', glyph: 'retry', onclick: () => resetStatisticsDialog(c) } : null,
    def ? { label: 'Export', hint: 'The channel as a JSON file', glyph: 'download', href: `/api/channels/${enc}/export`, download: true } : null,
    def && can('admin') ? { label: 'Clone', hint: 'A disabled copy under a new id', glyph: 'copy', onclick: async () => {
      const copy = prompt('Id of the copy (lower-case letters, digits and dashes). It starts disabled.', `${id}-copy`);
      if (!copy) return;
      try { await api(`/api/channels/${enc}/clone`, { method: 'POST', body: JSON.stringify({ id: copy }) }); toast(`Cloned as ${copy}`); go(`#/channels/${copy}?tab=settings`); }
      catch (e) { toast(e.message, true); }
    } } : null,
    def && can('admin') ? 'sep' : null,
    def && can('admin') ? { label: 'Delete', glyph: 'trash', danger: true, onclick: async () => {
      if (!confirm(`Delete channel ${name}? Its file is removed and the channel undeployed. Stored messages are kept until pruned.`)) return;
      try { await api(`/api/channels/${enc}`, { method: 'DELETE' }); toast('Channel deleted'); go('#/'); }
      catch (e) { toast(e.message, true); }
    } } : null,
  ], { label: 'More actions for this channel', kind: '' });

  const title = h('div', { class: 'title-line' }, h('h1', {}, name), c ? stateBadge(c.state) : h('span', { class: 'state stopped' }, 'Not deployed'));
  const description = c?.state === 'failed' && c.lastError ? h('p', { class: 'error-text' }, c.lastError) : def?.description ? h('p', {}, def.description) : null;
  main.append(
    pageHead(title, description, [c && can('operate') ? button('Send a message', () => sendDialog(c), { glyph: 'send' }) : null, primary, more],
      h('a', { class: 'crumb', href: '#/' }, icon('back'), 'Channels')),
    tabBar([['overview', 'Overview'], ['settings', 'Settings'], ['events', 'Events']], tab, (t) => go(`#/channels/${id}?tab=${t}`), { label: 'Channel', className: 'page-tabs' }));
  const body = h('div', { class: 'tab-body' });
  main.append(body);

  if (tab === 'settings') return editorPage(body, id, def, params.get('section'));
  if (tab === 'events') {
    eventsList(body, id);
    connectionLog(body, id);
    return;
  }
  if (!c) { body.append(h('div', { class: 'card' }, empty('This channel is not deployed. Open Settings to fix and save it.'))); return; }

  const stats = h('div', { class: 'stat-strip', role: 'list' });
  const note = h('div');
  const routes = h('div', { class: 'card patchbay' });
  const queues = h('div');
  const recent = h('div', { class: 'table-card' });
  body.append(stats, note,
    sectionHead('Routes', 'The source on the left, one cable per destination. Colour and motion show how each route is doing.'), routes, queues,
    sectionHead('Recent messages', null, [h('a', { class: 'btn ghost', href: `#/messages?channel=${id}` }, 'View all', icon('arrow'))]), recent);
  every(3000, async () => {
    const dash = await api('/api/dashboard');
    state.dashboard = dash;
    const entry = dash.channels.find((x) => x.channel.id === id);
    if (entry) {
      const st = entry.channel, s = entry.stats;
      const stat = (label, value, cls, href, title = null) => h(href && value ? 'a' : 'div', { class: `stat ${cls}${value ? '' : ' zero'}`, role: 'listitem', href: href && value ? href : null, title },
        h('span', { class: 'stat-label' }, label), h('span', { class: 'stat-value' }, num(value)));
      const l = s.lifetime ?? {};
      fill(stats, stat('Received', s.received, 'received', null, lifetimeTitle(s.received, l.received)), stat('Sent', s.sent, 'sent', null, lifetimeTitle(s.sent, l.sent)),
        stat('Filtered', s.filtered, 'filtered', null, lifetimeTitle(s.filtered, l.filtered)),
        stat('Queued', s.queued, 'queued'), stat('Errors', s.errored, 'errored', `#/messages?channel=${id}&status=error`, lifetimeTitle(s.errored, l.errored)));
      fill(note, resetNote(s));
      fill(routes, patchBay(st));
      fill(queues, queueActions(st));
    }
    const page = await api(`/api/messages?channel=${enc}&limit=10`);
    fill(recent, page.items.length ? recentTable(page.items, id) : empty('No messages yet.'));
  });
}

function recentTable(items, id) {
  return h('table', { class: 'table' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Received'), h('th', {}, 'Type'), h('th', {}, 'Control ID'), h('th', {}, 'Status'), h('th', { class: 'c-dests' }, 'Destinations'))),
    h('tbody', {}, items.map((m) => h('tr', { class: 'clickable', tabindex: 0, onclick: () => go(`#/messages?channel=${id}&id=${m.id}`), onkeydown: (e) => { if (e.key === 'Enter') go(`#/messages?channel=${id}&id=${m.id}`); } },
      h('td', { class: 'muted nowrap' }, time(m.receivedAt)), h('td', { class: 'mono' }, m.summary ?? ''), h('td', { class: 'mono' }, m.correlationId ?? ''),
      h('td', {}, statusChip(m.status)),
      h('td', { class: 'c-dests' }, h('div', { class: 'pill-list' }, m.destinations.map((d) => h('span', { class: `status ${d.status}`, title: `${d.name}: ${d.status}` }, d.name))))))));
}

function queueActions(c) {
  const waiting = c.destinations.filter((d) => d.queueDepth > 0);
  if (!waiting.length || !can('operate')) return null;
  return h('div', { class: 'queue-list' }, waiting.map((d) => h('div', { class: 'banner warn' }, icon('clock'),
    h('div', { class: 'grow' }, h('strong', {}, d.name), ` has ${num(d.queueDepth)} message${d.queueDepth > 1 ? 's' : ''} waiting`, d.lastError ? h('span', { class: 'muted' }, `: ${d.lastError}`) : null),
    button('Retry now', () => api(`/api/channels/${c.id}/destinations/${encodeURIComponent(d.name)}/retry`, { method: 'POST' }).then(() => toast('Retrying now'), (e) => toast(e.message, true)), { kind: 'sm', glyph: 'retry' }),
    can('admin') ? button('Clear queue', async () => {
      if (!confirm(`Mark all ${d.queueDepth} queued messages for ${d.name} as errors? They will not be sent. You can reprocess them later.`)) return;
      const r = await api(`/api/channels/${c.id}/destinations/${encodeURIComponent(d.name)}/clear-queue`, { method: 'POST' });
      toast(`${r.cleared} messages moved out of the queue`);
      hooks.render();
    }, { kind: 'sm danger' }) : null)));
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
  const clip = (t, max) => (t.length > max ? t.slice(0, max - 1) + '…' : t);
  const running = c.state === 'started' || c.state === 'paused';
  const connectionTitle = (conn) => [`${conn.text} since ${new Date(conn.since).toLocaleTimeString()}`, conn.error].filter(Boolean).join('. ');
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
    const live = running && d.connection ? d.connection : null;
    const g = s('g', { class: 'jack', transform: `translate(${x2} ${y - 30})` });
    g.append(s('rect', { width: jackW, height: 60, rx: 8 }), s('circle', { cx: 0, cy: 30, r: 5 }),
      s('text', { x: 16, y: 22 }, clip(d.name, live ? 18 : 30) + (d.enabled ? '' : ' (disabled)')),
      live ? s('text', { x: jackW - 12, y: 22, 'text-anchor': 'end', class: `conn-svg conn-${live.state}` }, s('title', {}, connectionTitle(live)), clip(live.text, 24)) : '',
      s('text', { x: 16, y: 39, class: 'meta' }, clip(d.endpoint, 40)),
      s('text', { x: 16, y: 54, class: 'counts' },
        // counts since the last reset; the hover text keeps the lifetime totals within reach
        st.resetAt && st.lifetime ? s('title', {}, `Since ${time(st.resetAt)}. Lifetime: ${num(st.lifetime.sent)} sent, ${num(st.lifetime.filtered)} filtered, ${num(st.lifetime.errored)} errors`) : '',
        s('tspan', { class: 'ok' }, `${num(st.sent)} sent`), '  ',
        st.filtered ? s('tspan', { class: 'meta' }, `${num(st.filtered)} filtered  `) : '',
        d.queueDepth ? s('tspan', { class: 'q' }, `${num(d.queueDepth)} queued  `) : '',
        st.errored ? s('tspan', { class: 'err' }, `${num(st.errored)} errors`) : ''));
    svg.append(g);
  });
  // a running channel's jack grows a line for what the source is doing; the cable still meets it in the middle
  const srcLive = running ? c.sourceConnection : null;
  const half = srcLive ? 42 : 34;
  const src = s('g', { class: 'jack source', transform: `translate(0 ${srcY - half})` });
  src.append(s('rect', { width: srcW, height: half * 2, rx: 8 }), s('circle', { cx: srcW, cy: half, r: 5 }),
    s('text', { x: 16, y: 24 }, `Source: ${SOURCE_LABELS[c.sourceType] ?? c.sourceType}`),
    s('text', { x: 16, y: 42, class: 'meta' }, clip(c.source, 36)),
    s('text', { x: 16, y: 58, class: 'meta' }, `${DATA_TYPE_LABELS[c.dataType] ?? c.dataType}${c.startedAt ? `, up since ${new Date(c.startedAt).toLocaleTimeString()}` : ''}`),
    srcLive ? s('text', { x: 16, y: 75, class: `conn-svg conn-${srcLive.state}` }, s('title', {}, connectionTitle(srcLive)), clip(srcLive.text, 34)) : '');
  svg.append(src);
  if (!c.destinations.length) svg.append(s('text', { x: srcW + 40, y: srcY + 4, class: 'meta' }, 'No destinations: messages are stored and go nowhere.'));
  return svg;
}
