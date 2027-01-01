// Throughput chart and sparklines, drawn as plain SVG. Colours come from --chart-ok and --chart-err (validated for
// colour-vision deficiency and contrast in light and dark mode; see app.css).

import { h } from './dom.js';

const NS = 'http://www.w3.org/2000/svg';
const s = (tag, attrs = {}, ...children) => {
  const el = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) if (v != null) el.setAttribute(k, v);
  el.append(...children);
  return el;
};

const nf = new Intl.NumberFormat();
const span = (seconds) => (seconds > 2 * 86400 ? `${Math.round(seconds / 86400)} days` : seconds >= 5400 ? `${Math.round(seconds / 3600)} hours` : 'hour');
const clock = (d) => d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' });
const dayClock = (d) => d.toLocaleString(undefined, { weekday: 'short', hour: '2-digit', minute: '2-digit' });

/** One entry per bucket from since to now, with zeros where nothing was received. */
export function densify(buckets, since, bucketSeconds) {
  const step = bucketSeconds * 1000;
  const start = new Date(since).getTime();
  const count = Math.max(1, Math.ceil((Date.now() - start) / step));
  const byStart = new Map(buckets.map((b) => [new Date(b.start).getTime(), b]));
  return Array.from({ length: count }, (_, i) => {
    const t = start + i * step;
    const b = byStart.get(t);
    return { start: new Date(t), end: new Date(t + step), received: b?.received ?? 0, errored: b?.errored ?? 0 };
  });
}

function niceMax(v) {
  if (v <= 4) return 4;
  const p = 10 ** Math.floor(Math.log10(v));
  return [1, 2, 2.5, 5, 10].map((m) => m * p).find((m) => m >= v);
}

/** Stacked columns: processed without error below, errors on top. One y axis: both are message counts. */
export function throughputChart(data, controls = null) {
  const rows = densify(data.buckets, data.since, data.bucketSeconds);
  const total = rows.reduce((a, r) => a + r.received, 0);
  const errors = rows.reduce((a, r) => a + r.errored, 0);
  const wrap = h('figure', { class: 'chart' });
  const legend = h('div', { class: 'chart-head' },
    h('figcaption', {}, h('strong', {}, nf.format(total)), ' messages', errors ? [', ', h('strong', {}, nf.format(errors)), ' with errors'] : null,
      h('span', { class: 'muted' }, ` in the last ${span(rows.length * data.bucketSeconds)}`)),
    controls,
    h('ul', { class: 'legend' }, h('li', {}, h('i', { class: 'sw ok' }), 'Processed'), h('li', {}, h('i', { class: 'sw err' }), 'Errors')));

  const W = 960, H = 180, L = 36, R = 8, T = 8, B = 22;
  const iw = W - L - R, ih = H - T - B;
  const max = niceMax(Math.max(...rows.map((r) => r.received)));
  const y = (v) => T + ih - (v / max) * ih;
  const slot = iw / rows.length;
  const bw = Math.max(2, Math.min(18, slot - Math.max(2, slot * 0.28)));
  const svg = s('svg', { viewBox: `0 0 ${W} ${H}`, role: 'img', 'aria-label': `Messages per ${data.bucketSeconds / 60} minutes: ${total} received, ${errors} with errors` });

  for (const v of [0, max / 2, max]) {
    svg.append(s('line', { class: v ? 'grid' : 'base', x1: L, x2: W - R, y1: y(v), y2: y(v) }),
      s('text', { class: 'tick', x: L - 6, y: y(v) + 4, 'text-anchor': 'end' }, nf.format(v)));
  }
  const labelEvery = Math.ceil(rows.length / 6);
  const tip = h('div', { class: 'chart-tip', hidden: true });
  const radius = Math.min(4, bw / 2);
  // a column with rounded top corners, square at the baseline
  const column = (x, top, bottom, cls) => {
    const hgt = bottom - top;
    if (hgt <= 0) return null;
    const r = Math.min(radius, hgt);
    return s('path', { class: cls, d: `M${x},${bottom}V${top + r}q0,-${r} ${r},-${r}h${bw - 2 * r}q${r},0 ${r},${r}V${bottom}Z` });
  };
  rows.forEach((r, i) => {
    const x = L + i * slot + (slot - bw) / 2;
    const ok = r.received - r.errored;
    const g = s('g', { class: 'col' });
    if (ok > 0) {
      // 2px surface gap between the two segments when both are present
      g.append(r.errored ? s('rect', { class: 'ok', x, y: y(ok), width: bw, height: Math.max(0, y(0) - y(ok)) }) : column(x, y(ok), y(0), 'ok'));
    }
    if (r.errored > 0) {
      const bottom = ok > 0 ? y(ok) - 2 : y(0);
      g.append(column(x, Math.min(bottom - 1, y(r.received)), bottom, 'err'));
    }
    const hit = s('rect', { class: 'hit', x: L + i * slot, y: T, width: slot, height: ih });
    const show = () => {
      g.classList.add('on');
      tip.hidden = false;
      tip.replaceChildren(h('div', { class: 'muted' }, `${rows.length * data.bucketSeconds > 86400 ? dayClock(r.start) : clock(r.start)} to ${clock(r.end)}`),
        h('div', {}, h('i', { class: 'sw ok' }), `${nf.format(ok)} processed`), h('div', {}, h('i', { class: 'sw err' }), `${nf.format(r.errored)} errors`));
      const box = svg.getBoundingClientRect();
      const px = ((L + (i + 0.5) * slot) / W) * box.width;
      tip.style.left = `${Math.min(Math.max(px, 70), box.width - 70)}px`;
    };
    hit.addEventListener('pointerenter', show);
    hit.addEventListener('pointerleave', () => { g.classList.remove('on'); tip.hidden = true; });
    svg.append(g, hit);
    if (i % labelEvery === 0) svg.append(s('text', { class: 'tick', x: L + (i + 0.5) * slot, y: H - 6, 'text-anchor': 'middle' }, clock(r.start)));
  });

  const table = h('details', { class: 'chart-table' }, h('summary', {}, 'Show as a table'),
    h('table', {}, h('thead', {}, h('tr', {}, h('th', {}, 'From'), h('th', { class: 'n' }, 'Received'), h('th', { class: 'n' }, 'Errors'))),
      h('tbody', {}, rows.filter((r) => r.received).map((r) => h('tr', {}, h('td', {}, dayClock(r.start)), h('td', { class: 'n' }, nf.format(r.received)), h('td', { class: 'n' }, nf.format(r.errored)))))));
  wrap.append(legend, h('div', { class: 'plot' }, svg, tip), table);
  return wrap;
}

/** A 2px line of messages received per bucket; errors show as a dot above the bucket they happened in. */
export function sparkline(buckets, since, bucketSeconds) {
  const rows = densify(buckets ?? [], since, bucketSeconds);
  const W = 120, H = 28, P = 3;
  const max = Math.max(1, ...rows.map((r) => r.received));
  const x = (i) => P + (i / Math.max(1, rows.length - 1)) * (W - 2 * P);
  const y = (v) => H - P - (v / max) * (H - 2 * P - 3);
  const total = rows.reduce((a, r) => a + r.received, 0);
  const errs = rows.reduce((a, r) => a + r.errored, 0);
  const svg = s('svg', { class: 'spark', viewBox: `0 0 ${W} ${H}`, width: W, height: H, role: 'img', 'aria-label': `${total} messages in 24 hours${errs ? `, ${errs} with errors` : ''}` });
  svg.append(s('title', {}, `${nf.format(total)} messages in 24 h${errs ? `, ${nf.format(errs)} with errors` : ''}`));
  svg.append(s('line', { class: 'base', x1: P, x2: W - P, y1: H - P, y2: H - P }));
  if (total) svg.append(s('path', { class: 'line', d: rows.map((r, i) => `${i ? 'L' : 'M'}${x(i).toFixed(1)},${y(r.received).toFixed(1)}`).join('') }));
  rows.forEach((r, i) => { if (r.errored) svg.append(s('circle', { class: 'err', cx: x(i), cy: y(r.received), r: 3 })); });
  return svg;
}
