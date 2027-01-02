// The message browser: a short filter bar, the results, and a drawer with every stage of the chosen message.
import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { contentView } from './hl7view.js';
import { compareView } from './diff.js';
import { traceLink } from './trace.js';
import { state, api, toast, go, can, num, time, pageHead, menu, drawer, tabBar, empty, statusChip, button } from './ui.js';
import { reprocessDialog } from './actions.js';

const PERIODS = [['', 'Any time'], ['1h', 'Last hour'], ['24h', 'Last 24 hours'], ['7d', 'Last 7 days'], ['custom', 'Between dates…']];
const PERIOD_MS = { '1h': 3600e3, '24h': 86400e3, '7d': 7 * 86400e3 };
const ADVANCED = ['error', 'destination', 'destinationStatus', 'contentType', 'minSize', 'maxSize'];

const localInput = (iso) => {
  if (!iso) return '';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
};

export async function messagesView(main, params) {
  const channels = (state.dashboard ?? await api('/api/dashboard')).channels.map((c) => c.channel);
  const protection = await api('/api/data-protection').catch(() => null);
  const contentSearch = protection?.fullTextSearch !== false;
  const searchHint = protection?.masked
    ? ['Search by control ID', 'Patient fields are masked for your role, so search matches the control ID only, not message content.']
    : ['Search by control ID or message type', 'Message content is encrypted at rest, so search finds control IDs and message types, not names or MRNs. To find a patient, filter on a metadata column.'];

  const apply = () => { params.delete('id'); go(`#/messages?${params}`); };
  const setParam = (k, v) => { if (v) params.set(k, v); else params.delete(k); };

  // a selected channel's metadata columns become filters (meta.name=value)
  const selected = params.get('channel');
  const selectedDefinition = selected ? (await api(`/api/channels/${encodeURIComponent(selected)}`).catch(() => null))?.definition : null;
  const destinationNames = (selectedDefinition?.destinations ?? []).map((d) => d.name);
  const metaCols = (selectedDefinition?.metadata ?? []).filter((c) => !(protection?.masked && c.sensitive)); // the server refuses searches on masked columns

  const search = h('input', { type: 'search', placeholder: contentSearch ? 'Search content: name, MRN, code, control ID' : searchHint[0], value: params.get('q') ?? '', 'aria-label': 'Search messages',
    onkeydown: (e) => { if (e.key === 'Enter') { setParam('q', search.value.trim()); apply(); } } });
  const channel = h('select', { 'aria-label': 'Channel', onchange: () => {
    setParam('channel', channel.value);
    for (const key of [...params.keys()]) if (key.startsWith('meta.')) params.delete(key);
    params.delete('destination');
    apply();
  } }, h('option', { value: '' }, 'All channels'), channels.map((c) => h('option', { value: c.id, selected: selected === c.id || null }, c.name)));
  const status = h('select', { 'aria-label': 'Status', onchange: () => { setParam('status', status.value); apply(); } },
    h('option', { value: '' }, 'Any status'), [['sent', 'Sent'], ['queued', 'Queued'], ['error', 'Error'], ['filtered', 'Filtered'], ['received', 'Received']].map(([v, l]) => h('option', { value: v, selected: params.get('status') === v || null }, l)));
  const period = h('select', { 'aria-label': 'Received', onchange: () => {
    setParam('period', period.value);
    if (period.value !== 'custom') { params.delete('from'); params.delete('to'); apply(); } else { more.open = true; fromInput.focus(); }
  } }, PERIODS.map(([v, l]) => h('option', { value: v, selected: (params.get('period') ?? '') === v || null }, l)));

  // the less common filters sit behind "More filters", open whenever one of them is set
  const fromInput = h('input', { type: 'datetime-local', value: localInput(params.get('from')) });
  const toInput = h('input', { type: 'datetime-local', value: localInput(params.get('to')) });
  const metaInputs = metaCols.map((c) => h('input', { type: 'search', placeholder: 'exact value', value: params.get(`meta.${c.name}`) ?? '' }));
  const advanced = {
    error: h('input', { type: 'search', placeholder: 'e.g. connection refused', value: params.get('error') ?? '' }),
    destination: h('select', {}, h('option', { value: '' }, 'Any destination'), destinationNames.map((n) => h('option', { value: n, selected: params.get('destination') === n || null }, n))),
    destinationStatus: h('select', {}, h('option', { value: '' }, 'Any delivery status'),
      [['sent', 'Sent'], ['queued', 'Queued'], ['error', 'Error'], ['filtered', 'Filtered']].map(([v, l]) => h('option', { value: v, selected: params.get('destinationStatus') === v || null }, l))),
    contentType: h('select', {}, [['', 'Received or transformed'], ['raw', 'Received only'], ['transformed', 'Transformed only'], ['response', 'Responses (not when encrypted)']]
      .map(([v, l]) => h('option', { value: v, selected: (params.get('contentType') ?? '') === v || null }, l))),
    minSize: h('input', { type: 'number', min: 0, placeholder: 'any', value: params.get('minSize') ?? '' }),
    maxSize: h('input', { type: 'number', min: 0, placeholder: 'any', value: params.get('maxSize') ?? '' }),
  };
  const labelled = (label, control) => h('label', { class: 'field' }, h('span', { class: 'label' }, label), control);
  const activeAdvanced = ADVANCED.filter((k) => params.get(k)).length + [...params.keys()].filter((k) => k.startsWith('meta.')).length + (params.get('period') === 'custom' ? 1 : 0);
  const more = h('details', { class: 'more-filters', open: activeAdvanced ? true : null },
    h('summary', { class: 'btn ghost' }, icon('filter'), 'More filters', activeAdvanced ? h('span', { class: 'tab-badge' }, activeAdvanced) : null),
    h('div', { class: 'more-filters-body card' },
      metaCols.length ? [h('h3', { class: 'small-title' }, `Metadata of ${selectedDefinition.name ?? selected}`), h('div', { class: 'form-grid' }, metaCols.map((c, i) => labelled(c.name, metaInputs[i])))] : null,
      h('h3', { class: 'small-title' }, 'Received between'),
      h('div', { class: 'form-grid' }, labelled('From', fromInput), labelled('Until', toInput)),
      h('h3', { class: 'small-title' }, 'Delivery and content'),
      h('div', { class: 'form-grid' },
        labelled('Error text', advanced.error),
        selected ? labelled('Destination', advanced.destination) : null,
        labelled('Delivery status', advanced.destinationStatus),
        labelled('Search text in', advanced.contentType),
        labelled('Received size at least (characters)', advanced.minSize),
        labelled('Received size at most (characters)', advanced.maxSize)),
      h('div', { class: 'row-actions start' },
        button('Apply filters', () => {
          for (const [i, c] of metaCols.entries()) setParam(`meta.${c.name}`, metaInputs[i].value.trim());
          for (const k of ADVANCED) setParam(k, advanced[k].value.trim());
          if (fromInput.value || toInput.value) {
            params.set('period', 'custom');
            setParam('from', fromInput.value ? new Date(fromInput.value).toISOString() : '');
            setParam('to', toInput.value ? new Date(toInput.value).toISOString() : '');
          } else if (params.get('period') === 'custom') params.delete('period');
          setParam('q', search.value.trim());
          apply();
        }, { kind: 'primary' }),
        button('Clear all filters', () => go('#/messages'), { kind: 'ghost' }))));

  // what the server is asked for: the period presets become a from time now
  const query = new URLSearchParams();
  for (const [k, v] of params) if (['channel', 'status', 'q', ...ADVANCED].includes(k) || k.startsWith('meta.')) query.set(k, v);
  const p = params.get('period');
  if (PERIOD_MS[p]) query.set('from', new Date(Date.now() - PERIOD_MS[p]).toISOString());
  if (p === 'custom') { if (params.get('from')) query.set('from', params.get('from')); if (params.get('to')) query.set('to', params.get('to')); }
  const filtered = [...query.keys()].length > 0;

  const exportMenu = menu('Download', [
    { label: 'HL7 file', hint: 'The received messages that match, as one file', glyph: 'download', href: `/api/messages/export?${query}`, download: true },
    { label: 'JSON lines', hint: 'Every stage and delivery, one message per line', glyph: 'download', href: `/api/messages/export?format=ndjson&${query}`, download: true },
  ], { kind: '' });
  const bulk = filtered && can('operate') ? menu('Bulk actions', [
    { label: 'Reprocess all matches', hint: 'Up to 1,000, oldest first', glyph: 'retry', onclick: () =>
      reprocessDialog('Reprocess every message this search matches', `/api/messages/reprocess?${query}`, destinationNames, (r) => {
        toast(`Reprocessed ${r.reprocessed} messages${r.skipped ? `, ${r.skipped} skipped` : ''}`);
        go(`#/messages?${params}`);
      }) },
    can('admin') ? { label: 'Remove all matches', hint: 'Content, deliveries and attachments are deleted', glyph: 'trash', danger: true, onclick: async () => {
      if (!confirm('Remove every message this search matches? Their content, delivery records and attachments are deleted for good. Messages with queued deliveries are kept.')) return;
      try {
        const r = await api(`/api/messages/remove?${query}`, { method: 'POST' });
        toast(`Removed ${num(r.removed)} messages${r.kept ? `, kept ${num(r.kept)} still in progress` : ''}${r.more ? '. More match: run it again.' : ''}`);
        params.delete('id');
        go(`#/messages?${params}`);
      } catch (e) { toast(e.message, true); }
    } } : null,
  ], { kind: '' }) : null;

  const list = h('div', { class: 'table-card' });
  const more_ = h('div', { class: 'load-more' });
  main.append(
    pageHead('Messages', 'Every message, every stage and every delivery attempt.', [bulk, exportMenu]),
    h('div', { class: 'filter-bar' },
      h('div', { class: 'search-box grow' }, icon('search'), search),
      channel, status, period,
      button('Search', () => { setParam('q', search.value.trim()); apply(); }, { kind: 'primary' })),
    h('div', { class: 'filter-extra' }, more, filtered ? h('a', { class: 'clear-link', href: '#/messages' }, 'Clear filters') : null),
    ...(contentSearch ? [] : [h('p', { class: 'readonly-note' }, icon('info'), searchHint[1])]),
    list, more_);

  let items = [];
  const select = (m) => {
    params.set('id', m.id);
    history.replaceState(null, '', `#/messages?${params}`);
    highlight(m.id);
    messageDetail(m.id, params, protection?.masked);
  };
  const highlight = (id) => list.querySelectorAll('tbody tr').forEach((tr) => tr.classList.toggle('selected', Number(tr.dataset.id) === id));
  const load = async (before) => {
    const q = new URLSearchParams(query);
    q.set('limit', '50');
    if (before) q.set('before', before);
    const page = await api(`/api/messages?${q}`);
    items = before ? items.concat(page.items) : page.items;
    fill(list, items.length ? messageTable(items, select, !params.get('channel')) : empty(filtered ? 'No messages match these filters.' : 'No messages yet.'));
    fill(more_, page.nextBefore ? button('Load older messages', () => load(page.nextBefore)) : null);
    highlight(Number(params.get('id')));
  };
  await load();
  const openId = Number(params.get('id'));
  if (openId) messageDetail(openId, params, protection?.masked);
}

function messageTable(items, onSelect, showChannel) {
  // custom metadata columns of the messages on this page, in first-seen order, at most three
  const meta = [...new Set(items.flatMap((m) => Object.keys(m.metadata ?? {})))].slice(0, 3);
  return h('table', { class: 'table messages-table' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Received'), showChannel ? h('th', {}, 'Channel') : null, h('th', {}, 'Type'),
      h('th', { class: 'c-control' }, 'Control ID'), meta.map((k) => h('th', { class: 'c-meta' }, k)), h('th', {}, 'Status'), h('th', { class: 'c-dests' }, 'Destinations'), h('th', { class: 'n c-ms' }, 'Time (ms)'))),
    h('tbody', {}, items.map((m) => h('tr', { class: 'clickable', 'data-id': m.id, tabindex: 0, onclick: () => onSelect(m), onkeydown: (e) => { if (e.key === 'Enter') onSelect(m); } },
      h('td', { class: 'nowrap' }, h('span', { class: 'cell-main' }, time(m.receivedAt)), h('span', { class: 'cell-sub' }, `#${m.id}`)),
      showChannel ? h('td', { class: 'nowrap' }, m.channelId) : null,
      h('td', { class: 'mono nowrap' }, m.summary ?? ''),
      h('td', { class: 'mono c-control' }, m.correlationId ?? ''),
      meta.map((k) => h('td', { class: 'nowrap c-meta' }, m.metadata?.[k] ?? '')),
      h('td', {}, statusChip(m.status), m.error ? h('span', { class: 'cell-sub error-text', title: m.error }, m.error.length > 60 ? m.error.slice(0, 59) + '…' : m.error) : null),
      h('td', { class: 'c-dests' }, destinationPills(m.destinations)),
      h('td', { class: 'n muted c-ms' }, m.processingMs.toFixed(1))))));
}

let detailSeq = 0;

/** At most three deliveries by name; the rest as a count, with every name and status in its tooltip. */
function destinationPills(list) {
  const shown = list.slice(0, 3);
  const rest = list.slice(3);
  return h('div', { class: 'pill-list' }, shown.map((d) => h('span', { class: `status ${d.status}`, title: `${d.name}: ${d.status}${d.attempts > 1 ? `, ${d.attempts} attempts` : ''}` }, d.name)),
    rest.length ? h('span', { class: 'status filtered', title: rest.map((d) => `${d.name}: ${d.status}`).join('\n') }, `+${rest.length}`) : null);
}

async function messageDetail(id, params, masked = false) {
  const token = ++detailSeq;
  document.querySelectorAll('dialog.message-drawer').forEach((d) => { d.dataset.replaced = '1'; d.close(); });
  const [m, files] = await Promise.all([api(`/api/messages/${id}`), api(`/api/messages/${id}/attachments`).catch(() => null)]);
  // fetched once per page load; a failure only means no link
  const telemetry = m.sourceMap?.traceId ? (state.telemetry ??= await api('/api/telemetry').catch(() => ({}))) : null;
  // a newer click, or another page, owns the screen now
  if (token !== detailSeq || !location.hash.startsWith('#/messages')) return;
  const s = m.message;
  const stages = [['Received', m.raw], ['Transformed', m.transformed], ...m.destinations.filter((d) => d.encoded).map((d) => [`Sent to ${d.name}`, d.encoded])]
    .filter(([, text]) => typeof text === 'string');

  const close = () => {
    params.delete('id');
    history.replaceState(null, '', params.size ? `#/messages?${params}` : '#/messages');
    document.querySelectorAll('.messages-table tr.selected').forEach((tr) => tr.classList.remove('selected'));
  };
  const actions = [
    can('operate') && m.raw ? button('Reprocess', () =>
      reprocessDialog(`Reprocess message ${s.id}`, `/api/messages/${s.id}/reprocess`, m.destinations.map((d) => d.name), (r) => {
        toast(r.messageId === s.id ? `Reprocessed message ${s.id} in place` : `Reprocessed as message ${r.messageId}`);
        params.set('id', r.messageId);
        go(`#/messages?${params}`);
      }), { kind: 'sm', glyph: 'retry' }) : null,
    can('admin') ? menu(null, [{ label: 'Remove message', hint: 'Content, deliveries and attachments are deleted for good', glyph: 'trash', danger: true, onclick: async () => {
      if (!confirm(`Remove message ${s.id}? Its content, delivery records and attachments are deleted for good.`)) return;
      try { await api(`/api/messages/${s.id}`, { method: 'DELETE' }); toast(`Removed message ${s.id}`); params.delete('id'); go(`#/messages?${params}`); }
      catch (e) { toast(e.message, true); }
    } }], { label: 'More actions for this message' }) : null,
  ];
  const title = h('div', { class: 'title-line' }, h('h2', {}, `Message ${s.id}`), statusChip(s.status));
  const { body } = drawer(title, {
    subtitle: [h('a', { href: `#/channels/${s.channelId}` }, s.channelId), ` · ${time(s.receivedAt)} · processed in ${s.processingMs.toFixed(1)} ms`],
    actions, onClose: close, className: 'message-drawer',
  });

  const tabs = [
    ['overview', 'Overview'],
    ['raw', 'Received'],
    m.transformed != null ? ['transformed', 'Transformed'] : null,
    m.response != null ? ['response', 'Response'] : null,
    m.destinations.length ? ['deliveries', `Deliveries (${m.destinations.length})`] : null,
    stages.length >= 2 ? ['compare', 'Compare'] : null,
  ].filter(Boolean);
  let current = params.get('view') ?? 'overview';
  if (!tabs.some((t) => t[0] === current)) current = 'overview';
  const pane = h('div', { class: 'drawer-pane' });
  const bar = h('div');
  const kv = (label, value) => value == null || value === '' ? null : [h('dt', {}, label), h('dd', {}, value)];
  const mapList = (obj) => Object.keys(obj ?? {}).length ? h('div', { class: 'mono' }, Object.entries(obj).map(([k, v]) => h('div', {}, `${k} = ${v}`))) : null;
  const text = (t) => (typeof t === 'string' ? contentView(t) : h('p', { class: 'muted' }, 'Content was not stored for this channel (metadata only).'));
  const show = (key) => {
    current = key;
    fill(bar, tabBar(tabs, key, show, { label: 'Message', className: 'sub-tabs' }));
    if (key === 'overview') {
      fill(pane,
        s.error ? h('div', { class: 'banner error' }, icon('warn'), h('div', {}, s.error)) : null,
        m.filterReason ? h('div', { class: 'banner info' }, icon('filter'), h('div', {}, h('strong', {}, 'Filtered. '), m.filterReason)) : null,
        h('dl', { class: 'kv' },
          kv('Channel', h('a', { href: `#/channels/${s.channelId}` }, s.channelId)),
          kv('Received', time(s.receivedAt)),
          kv('Type', s.summary ? h('span', { class: 'mono' }, s.summary) : null),
          kv('Control ID', s.correlationId ? h('span', { class: 'mono' }, s.correlationId) : null),
          kv('Trace', m.sourceMap?.traceId ? h('span', { class: 'mono' }, traceLink(m.sourceMap.traceId, telemetry?.traceUrlTemplate)) : null),
          kv('Deliveries', m.destinations.length ? h('div', { class: 'pill-list wrap' }, m.destinations.map((d) => h('span', { class: `status ${d.status}` }, d.name))) : null),
          files?.attachments?.length ? kv('Attachments', h('div', {}, files.attachments.map((a, i) => h('div', {},
            files.downloadable ? h('a', { href: `/api/messages/${s.id}/attachments/${a.id}`, download: '' }, `Attachment ${i + 1}`) : h('span', { title: 'Your role cannot download patient documents' }, `Attachment ${i + 1}`),
            h('span', { class: 'muted' }, ` ${a.mimeType}, ${num(a.size)} bytes${a.base64 ? ' (base64)' : ''}`))))) : null,
          kv('Metadata', mapList(s.metadata)), kv('sourceMap', mapList(m.sourceMap)), kv('channelMap', mapList(m.channelMap)),
          kv('Script log', m.log?.length ? h('div', { class: 'mono' }, m.log.map((l) => h('div', {}, `${l.level} ${l.text}`))) : null)),
        masked ? h('p', { class: 'readonly-note' }, icon('info'), 'Patient fields are masked for your role and shown as ***.') : null);
    } else if (key === 'raw') fill(pane, text(m.raw));
    else if (key === 'transformed') fill(pane, text(m.transformed));
    else if (key === 'response') fill(pane, text(m.response));
    else if (key === 'compare') fill(pane, compareView(stages, [0, stages[1][1] === stages[0][1] && stages.length > 2 ? 2 : 1]));
    else if (key === 'deliveries') fill(pane, m.destinations.map((d, i) => h('details', { class: 'delivery', open: i === 0 || d.status === 'error' || null },
      h('summary', {}, icon('chevron'), h('strong', {}, d.name), statusChip(d.status), d.attempts > 1 ? h('span', { class: 'muted' }, `${d.attempts} attempts`) : null),
      h('div', { class: 'delivery-body' },
        h('dl', { class: 'kv' },
          kv('Attempts', String(d.attempts)),
          kv('Sent', d.sentAt ? time(d.sentAt) : null),
          kv('Waiting', d.waitingForPrevious ? 'For the destination before it to be delivered or give up' : null),
          kv('Next attempt', d.nextAttemptAt ? time(d.nextAttemptAt) : null),
          kv('Filtered', d.filterReason),
          kv('Error', d.error ? h('span', { class: 'error-text' }, d.error) : null)),
        d.encoded ? [h('h3', { class: 'small-title' }, 'Sent'), contentView(d.encoded)] : null,
        d.response ? [h('h3', { class: 'small-title' }, 'Response'), contentView(d.response)] : null))));
  };
  body.append(bar, pane);
  show(current);
}
