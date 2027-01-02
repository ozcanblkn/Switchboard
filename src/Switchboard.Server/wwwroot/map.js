// The channel map: every channel as a card, with a cable wherever one channel feeds another, either through a
// channel destination or over the network (an MLLP, HTTP or SOAP destination aimed at another channel's listener here).
import { h } from './dom.js';

const LOCAL = new Set(['127.0.0.1', 'localhost', '0.0.0.0', '::1', '[::1]', '*', '']);
const NS = 'http://www.w3.org/2000/svg';
const s = (tag, attrs, ...kids) => {
  const el = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) if (v != null) el.setAttribute(k, v);
  kids.flat().forEach((k) => el.append(typeof k === 'string' ? document.createTextNode(k) : k));
  return el;
};
const clip = (text, n) => (text.length > n ? text.slice(0, n - 1) + '…' : text);

/** Which channel, if any, a destination delivers to. */
export function targetOf(destination, channels) {
  const e = destination.endpoint ?? '';
  let m = /^Channel (\S+)$/.exec(e);
  if (m) return channels.find((c) => c.id === m[1]) ?? null;
  m = /^MLLP (\S+):(\d+)$/.exec(e);
  if (m && LOCAL.has(m[1])) return channels.find((c) => c.sourceType === 'mllp' && c.source.endsWith(`:${m[2]}`)) ?? null;
  m = /^HTTP \S+ https?:\/\/([^/:]+)(?::\d+)?\/in\/([^?#\s]*)/.exec(e);
  if (m && LOCAL.has(m[1])) return channels.find((c) => c.sourceType === 'http' && c.source === `HTTP /in/${m[2].replace(/\/+$/, '')}`) ?? null;
  m = /^SOAP https?:\/\/([^/:]+)(?::\d+)?\/in\/([^?#\s]*)/.exec(e);
  if (m && LOCAL.has(m[1])) return channels.find((c) => c.sourceType === 'soap' && c.source === `SOAP /in/${m[2].replace(/\/+$/, '')}`) ?? null;
  return null;
}

function health(d) {
  const st = d.stats ?? { sent: 0, errored: 0 };
  const failing = d.lastErrorAt && (!d.lastSentAt || d.lastErrorAt > d.lastSentAt);
  return !d.enabled ? 'disabled' : d.queueDepth > 0 ? 'queued' : failing ? 'error' : st.sent === 0 && st.errored === 0 ? 'idle' : 'sent';
}

/** Columns by longest path from the channels nothing feeds; edges that would close a loop are drawn but do not add depth. */
function layers(channels, edges) {
  const depth = new Map(channels.map((c) => [c.id, 0]));
  const incoming = new Map(channels.map((c) => [c.id, []]));
  edges.forEach((e) => incoming.get(e.to)?.push(e.from));
  const visiting = new Set();
  const visit = (id) => {
    if (visiting.has(id)) return 0;
    visiting.add(id);
    const d = Math.max(0, ...incoming.get(id).map((f) => visit(f) + 1));
    visiting.delete(id);
    depth.set(id, Math.max(depth.get(id), d));
    return d;
  };
  channels.forEach((c) => visit(c.id));
  return depth;
}

/** The map as an element; call again with fresh data to redraw. */
export function channelMap(channels, go) {
  const edges = [];
  for (const c of channels)
    c.destinations.forEach((d, i) => {
      const t = targetOf(d, channels);
      if (t && t.id !== c.id) edges.push({ from: c.id, to: t.id, row: i, cls: health(d), name: d.name });
    });
  const depth = layers(channels, edges);
  const columns = [];
  for (const c of channels) (columns[depth.get(c.id)] ??= []).push(c);

  const W = 280, GAP_X = 96, HEAD = 58, ROW = 22, PAD = 12, GAP_Y = 22;
  const heightOf = (c) => HEAD + c.destinations.length * ROW + PAD;
  const pos = new Map();
  let H = 0;
  columns.forEach((col, x) => {
    let y = 0;
    col.forEach((c) => { pos.set(c.id, { x: x * (W + GAP_X), y, h: heightOf(c) }); y += heightOf(c) + GAP_Y; });
    H = Math.max(H, y - GAP_Y);
  });
  const totalW = columns.length * (W + GAP_X) - GAP_X;

  const svg = s('svg', { viewBox: `-8 -8 ${totalW + 16} ${H + 16}`, width: totalW + 16, role: 'img', 'aria-label': `Channel map: ${channels.length} channels, ${edges.length} connections between them` });
  const cables = s('g', { class: 'map-cables' });
  svg.append(cables);

  for (const e of edges) {
    const a = pos.get(e.from), b = pos.get(e.to);
    const x1 = a.x + W, y1 = a.y + HEAD + e.row * ROW + ROW / 2 - 4;
    const x2 = b.x, y2 = b.y + 29;
    const back = x2 <= x1;
    const d = back
      ? `M${x1} ${y1} C ${x1 + 60} ${y1}, ${x1 + 60} ${Math.max(a.y + a.h, b.y + b.h) + 30}, ${(x1 + x2) / 2} ${Math.max(a.y + a.h, b.y + b.h) + 30} S ${x2 - 60} ${y2}, ${x2} ${y2}`
      : `M${x1} ${y1} C ${x1 + GAP_X / 2} ${y1}, ${x2 - GAP_X / 2} ${y2}, ${x2} ${y2}`;
    cables.append(s('path', { class: `cable ${e.cls}`, d }, s('title', {}, `${e.from} → ${e.to} (${e.name}): ${e.cls}`)));
  }

  for (const c of channels) {
    const p = pos.get(c.id);
    const g = s('g', { class: 'map-node', transform: `translate(${p.x} ${p.y})`, tabindex: 0, role: 'link', 'aria-label': `${c.name}, ${c.state}` });
    const open = () => go(`#/channels/${c.id}`);
    g.addEventListener('click', open);
    g.addEventListener('keydown', (ev) => { if (ev.key === 'Enter') open(); });
    g.append(
      s('rect', { class: 'map-card', width: W, height: p.h, rx: 8 }),
      s('circle', { class: `map-lamp ${c.state}`, cx: 16, cy: 20, r: 5 }),
      s('text', { class: 'map-name', x: 30, y: 24 }, clip(c.name, 30)),
      s('text', { class: 'map-meta', x: 16, y: 44 }, clip(`in: ${c.source}`, 40)),
      s('line', { class: 'map-rule', x1: 0, x2: W, y1: HEAD - 6, y2: HEAD - 6 }),
      s('circle', { class: 'map-jack', cx: 0, cy: 29, r: 4 }));
    c.destinations.forEach((d, i) => {
      const y = HEAD + i * ROW + ROW / 2;
      const internal = targetOf(d, channels);
      g.append(s('text', { class: `map-dest ${health(d)}`, x: 16, y: y + 4 },
        s('tspan', { class: 'map-dot' }, '● '), clip(d.name, 16),
        // the card fits about 38 characters after the dot: the name first, then as much of the endpoint as is left
        s('tspan', { class: 'map-meta', dx: 6 }, clip(internal ? `→ ${internal.name}` : d.endpoint, Math.max(10, 36 - Math.min(d.name.length, 16))))));
      if (internal) g.append(s('circle', { class: 'map-jack out', cx: W, cy: y - 4, r: 4 }));
    });
    svg.append(g);
  }

  const internal = edges.length;
  return h('div', {},
    h('p', { class: 'map-legend' },
      `${channels.length} channels, ${internal} connection${internal === 1 ? '' : 's'} between them. `,
      'Cables follow channel destinations and MLLP or HTTP destinations aimed at a listener on this engine. Select a channel to open it.'),
    h('div', { class: 'map-wrap' }, svg));
}
