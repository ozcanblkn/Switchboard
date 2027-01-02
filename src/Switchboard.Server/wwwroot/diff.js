// Compares two stages of a message: field by field for HL7 v2, line by line for anything else.
import { h } from './dom.js';
import { looksLikeHl7, pretty, fieldName } from './hl7view.js';

/** Segments keyed like the path syntax (PID, OBX[2]), each with its fields numbered as in HL7 (MSH-2 is the encoding characters). */
function segments(text) {
  const lines = text.replace(/\r\n/g, '\r').replace(/\n/g, '\r').split('\r').filter((l) => l.length);
  const fs = lines[0]?.[3] ?? '|';
  const counts = {};
  const out = new Map();
  for (const line of lines) {
    const id = line.slice(0, 3);
    counts[id] = (counts[id] ?? 0) + 1;
    const key = counts[id] > 1 ? `${id}[${counts[id]}]` : id;
    out.set(key, { id, fields: id === 'MSH' ? [id, fs, ...line.slice(4).split(fs)] : line.split(fs) });
  }
  return out;
}

/** Rows of { path, name, before, after, kind } for every field that differs, in message order. */
export function hl7Changes(before, after) {
  const a = segments(before), b = segments(after);
  const keys = [...b.keys(), ...[...a.keys()].filter((k) => !b.has(k))];
  const rows = [];
  for (const key of keys) {
    const x = a.get(key), y = b.get(key);
    if (!x || !y) {
      rows.push({ path: key, name: 'Segment', before: x ? x.fields.slice(1).join('|') : '', after: y ? y.fields.slice(1).join('|') : '', kind: x ? 'removed' : 'added' });
      continue;
    }
    const n = Math.max(x.fields.length, y.fields.length);
    for (let i = 1; i < n; i++) {
      if (x.id === 'MSH' && i === 1) continue;
      const v1 = x.fields[i] ?? '', v2 = y.fields[i] ?? '';
      if (v1 === v2) continue;
      rows.push({ path: `${key}-${i}`, name: fieldName(x.id, i), before: v1, after: v2, kind: !v1 ? 'added' : !v2 ? 'removed' : 'changed' });
    }
  }
  return rows;
}

/** A line diff (longest common subsequence): [{ op: ' ' | '-' | '+', text }]. Large inputs fall back to before-then-after. */
export function lineChanges(before, after) {
  const a = pretty(before).split('\n'), b = pretty(after).split('\n');
  if (a.length * b.length > 4_000_000) return [...a.map((text) => ({ op: '-', text })), ...b.map((text) => ({ op: '+', text }))];
  const L = Array.from({ length: a.length + 1 }, () => new Uint32Array(b.length + 1));
  for (let i = a.length - 1; i >= 0; i--) for (let j = b.length - 1; j >= 0; j--) L[i][j] = a[i] === b[j] ? L[i + 1][j + 1] + 1 : Math.max(L[i + 1][j], L[i][j + 1]);
  const out = [];
  let i = 0, j = 0;
  while (i < a.length && j < b.length) {
    if (a[i] === b[j]) { out.push({ op: ' ', text: a[i] }); i++; j++; }
    else if (L[i + 1][j] >= L[i][j + 1]) out.push({ op: '-', text: a[i++] });
    else out.push({ op: '+', text: b[j++] });
  }
  while (i < a.length) out.push({ op: '-', text: a[i++] });
  while (j < b.length) out.push({ op: '+', text: b[j++] });
  return out;
}

function hl7Table(rows) {
  const counts = { changed: 0, added: 0, removed: 0 };
  rows.forEach((r) => counts[r.kind]++);
  const summary = Object.entries(counts).filter(([, n]) => n).map(([k, n]) => `${n} ${k}`).join(', ');
  return h('div', {},
    h('p', { class: 'diff-summary' }, `${rows.length} field${rows.length === 1 ? '' : 's'} differ: ${summary}.`),
    h('div', { class: 'table-wrap diff-table' }, h('table', {},
      h('thead', {}, h('tr', {}, h('th', {}, 'Field'), h('th', {}, 'Before'), h('th', {}, 'After'))),
      h('tbody', {}, rows.map((r) => h('tr', { class: `diff-${r.kind}` },
        h('td', {}, h('span', { class: 'mono' }, r.path), r.name ? h('span', { class: 'sub' }, r.name) : null),
        h('td', { class: 'mono before' }, r.before || h('span', { class: 'muted' }, 'empty')),
        h('td', { class: 'mono after' }, r.after || h('span', { class: 'muted' }, 'empty'))))))));
}

function lineView(changes) {
  const added = changes.filter((c) => c.op === '+').length, removed = changes.filter((c) => c.op === '-').length;
  return h('div', {},
    h('p', { class: 'diff-summary' }, `${added} line${added === 1 ? '' : 's'} added, ${removed} removed.`),
    h('pre', { class: 'code diff-lines' }, changes.map((c) => h('span', { class: c.op === '+' ? 'add' : c.op === '-' ? 'del' : 'same' }, `${c.op} ${c.text}\n`))));
}

/** Two pickers and the comparison. stages: [[label, text]] with at least two entries. */
export function compareView(stages, initial = [0, 1]) {
  const result = h('div', { 'aria-live': 'polite' });
  const picker = (index) => h('select', { 'aria-label': index ? 'Compare with' : 'Compare' },
    stages.map(([label], i) => h('option', { value: i, selected: i === initial[index] || null }, label)));
  const from = picker(0), to = picker(1);
  const draw = () => {
    const a = stages[from.value][1], b = stages[to.value][1];
    if (a === b) { result.replaceChildren(h('p', { class: 'diff-summary' }, 'No differences.')); return; }
    result.replaceChildren(looksLikeHl7(a) && looksLikeHl7(b) ? hl7Table(hl7Changes(a, b)) : lineView(lineChanges(a, b)));
  };
  from.addEventListener('change', draw);
  to.addEventListener('change', draw);
  draw();
  return h('div', { class: 'compare' }, h('div', { class: 'compare-pick' }, from, h('span', { class: 'muted' }, 'with'), to), result);
}
