// Channel actions shared by the channel list and the channel page: start, pause, stop, send a message, reprocess, reset statistics.
import { h, fill } from './dom.js';
import { contentView } from './hl7view.js';
import { api, toast, hooks, statusChip, dialog, button, sampleFor, num, time } from './ui.js';

const DONE = { start: 'started', pause: 'paused', stop: 'stopped' };

export async function channelAction(c, action, after = () => hooks.render()) {
  try {
    await api(`/api/channels/${encodeURIComponent(c.id)}/${action}`, { method: 'POST' });
    toast(`${c.name} ${DONE[action]}`);
    after();
  } catch (e) { toast(e.message, true); }
}

/** Menu items for a channel's state: what can be done from where it is now. */
export function stateItems(c, after) {
  const running = c.state === 'started';
  return [
    running ? { label: 'Pause', hint: 'Stop accepting messages; queues keep sending', glyph: 'pause', onclick: () => channelAction(c, 'pause', after) } : null,
    !running ? { label: c.state === 'paused' ? 'Resume' : 'Start', hint: 'Accept and process messages', glyph: 'play', onclick: () => channelAction(c, 'start', after) } : null,
    c.state !== 'stopped' ? { label: 'Stop', hint: 'Stop receiving and sending', glyph: 'stop', onclick: () => channelAction(c, 'stop', after) } : null,
  ];
}

export function sendDialog(c) {
  const input = h('textarea', { rows: 12, spellcheck: 'false', 'aria-label': 'Message', placeholder: 'Paste a message' }, sampleFor(c.dataType));
  const result = h('div', { class: 'send-result', 'aria-live': 'polite' });
  const send = button('Send', async () => {
    send.disabled = true;
    try {
      const r = await api(`/api/channels/${encodeURIComponent(c.id)}/messages`, { method: 'POST', body: JSON.stringify({ message: input.value.replace(/\n/g, '\r') }) });
      fill(result, h('p', {}, 'Message ', h('a', { href: `#/messages?channel=${c.id}&id=${r.messageId}` }, `#${r.messageId}`), ' ', statusChip(r.status), r.error ? h('span', { class: 'error-text' }, ` ${r.error}`) : ''),
        r.response ? [h('h3', { class: 'small-title' }, 'Response'), contentView(r.response)] : null);
    } catch (err) { toast(err.message, true); } finally { send.disabled = false; }
  }, { kind: 'primary', glyph: 'send' });
  const { close } = dialog(`Send a message to ${c.name}`,
    [h('p', { class: 'muted' }, 'It goes through the whole channel as if the source had received it.'), input, result],
    [button('Close', () => close()), send]);
  input.focus();
}

/**
 * Asks which destinations to reprocess to and whether to overwrite, then calls url with reprocessTo and overwrite
 * added to its query. names are the channel's destinations; an empty list offers only the overwrite choice.
 */
export function reprocessDialog(title, url, names, done) {
  const boxes = names.map((n) => h('input', { type: 'checkbox', checked: true, value: n }));
  const overwrite = h('input', { type: 'checkbox' });
  const go = button('Reprocess', async () => {
    const chosen = boxes.filter((b) => b.checked).map((b) => b.value);
    if (names.length && !chosen.length) { toast('Tick at least one destination.', true); return; }
    const q = new URLSearchParams();
    if (chosen.length < names.length) for (const n of chosen) q.append('reprocessTo', n);
    if (overwrite.checked) q.set('overwrite', 'true');
    try {
      const r = await api(url + (url.includes('?') ? '&' : '?') + q, { method: 'POST' });
      close();
      done(r);
    } catch (err) { toast(err.message, true); }
  }, { kind: 'primary', glyph: 'retry' });
  const { close } = dialog(title, [
    names.length ? h('fieldset', { class: 'check-group' }, h('legend', { class: 'label' }, 'Send to'), names.map((n, i) => h('label', { class: 'check' }, boxes[i], n))) : null,
    h('label', { class: 'check' }, overwrite, 'Overwrite the original instead of creating a new message'),
    h('p', { class: 'hint' }, 'Overwriting keeps the message id and replaces its results; destinations left unticked keep what they recorded. A message with queued deliveries cannot be overwritten.'),
  ], [button('Cancel', () => close()), go]);
}

/** Hover text for a count shown since the last reset: the lifetime total, when it differs. */
export const lifetimeTitle = (current, lifetime) => lifetime != null && lifetime !== current ? `Lifetime: ${num(lifetime)}` : null;

/** "Counting since 2 Jan, 10:04:11" under a channel's counts, with what the lifetime totals are. */
export function resetNote(s) {
  if (!s?.resetAt) return null;
  const l = s.lifetime;
  return h('p', { class: 'hint stat-note' }, `Counting since ${time(s.resetAt)}, when the statistics were reset. Lifetime: `,
    `${num(l.received)} received, ${num(l.sent)} sent, ${num(l.filtered)} filtered, ${num(l.errored)} errors.`);
}

async function postReset(url, done, after) {
  try {
    await api(url, { method: 'POST' });
    toast(done);
    after();
  } catch (e) { toast(e.message, true); }
}

/** The channel row's quick reset: the whole channel, after a confirmation. */
export function resetChannelStatistics(c, after = () => hooks.render()) {
  if (!confirm(`Reset the statistics of ${c.name} and its destinations? Counts start again from zero. Lifetime totals and stored messages are kept.`)) return;
  postReset(`/api/channels/${encodeURIComponent(c.id)}/statistics/reset`, `Statistics of ${c.name} reset`, after);
}

/** The channel page's reset: the whole channel or one destination. */
export function resetStatisticsDialog(c, after = () => hooks.render()) {
  const choice = (value, label, checked = false) => {
    const input = h('input', { type: 'radio', name: 'reset-scope', value, checked });
    return { input, label: h('label', { class: 'check' }, input, label) };
  };
  const options = [choice('', 'The whole channel and its destinations', true), ...c.destinations.map((d) => choice(d.name, `Only ${d.name}`))];
  const reset = button('Reset', () => {
    const scope = options.find((o) => o.input.checked)?.input.value ?? '';
    close();
    postReset(`/api/channels/${encodeURIComponent(c.id)}/statistics/reset${scope ? `?destination=${encodeURIComponent(scope)}` : ''}`,
      scope ? `Statistics of ${scope} reset` : `Statistics of ${c.name} reset`, after);
  }, { kind: 'danger', glyph: 'retry' });
  const { close } = dialog(`Reset statistics of ${c.name}`, [
    h('p', { class: 'muted' }, 'Received, sent, filtered and error counts start again from zero. Queued counts are the live queue and stay. Lifetime totals and stored messages are kept.'),
    h('fieldset', { class: 'check-group stacked' }, h('legend', { class: 'label' }, 'Reset'), options.map((o) => o.label)),
  ], [button('Cancel', () => close()), reset]);
}

export function resetAllStatistics(after = () => hooks.render()) {
  if (!confirm('Reset the statistics of every channel and destination? Counts start again from zero. Lifetime totals and stored messages are kept.')) return;
  postReset('/api/statistics/reset', 'Statistics of every channel reset', after);
}
