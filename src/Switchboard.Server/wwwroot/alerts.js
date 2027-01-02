// Alert rules, the notices they sent, and the alerts.json editor for administrators.
import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { api, toast, hooks, can, time, pageHead, sectionHead, empty, banner, statusChip, button, menu } from './ui.js';

const ALERT_EXAMPLES = {
  error: { id: 'errors', name: 'Errors', condition: 'error', throttleMinutes: 15, actions: [{ type: 'email', to: 'integration-team@example.org' }] },
  queueDepth: { id: 'queue-backlog', name: 'Queue backlog', condition: 'queueDepth', threshold: 50, actions: [{ type: 'webhook', url: 'https://hooks.example.org/switchboard' }] },
  inactivity: { id: 'quiet-adt', name: 'No ADT during the day', condition: 'inactivity', minutes: 30, activeHours: '07:00-19:00', activeDays: ['mon', 'tue', 'wed', 'thu', 'fri'], channels: ['tag:adt'], actions: [{ type: 'email', to: 'on-call@example.org' }] },
};
const CONDITIONS = { error: 'Errors', queueDepth: 'Queue depth', inactivity: 'Inactivity' };

function describeRule(r) {
  const where = r.channels?.length ? r.channels.join(', ') : 'every channel';
  const when = { error: 'a message fails', queueDepth: `${r.threshold ?? 100} or more messages wait in a destination queue`, inactivity: `no message arrives for ${r.minutes ?? 30} minutes` }[r.condition];
  const hours = r.activeHours || r.activeDays?.length ? ` (only ${[r.activeDays?.join(', '), r.activeHours].filter(Boolean).join(' ')})` : '';
  return `When ${when} in ${where}${hours}. At most one notice per ${r.throttleMinutes ?? 15} min.`;
}

const actionText = (a) => (a.type === 'email' ? `E-mail ${a.to}` : a.type === 'webhook' ? `Webhook ${(() => { try { return new URL(a.url).host; } catch { return a.url; } })()}` : `Channel ${a.channel}`);

export async function alertsView(main) {
  const data = await api('/api/alerts');
  const editBox = h('div');
  main.append(pageHead('Alerts', 'Rules that notify people when messages fail, queues back up or an interface goes quiet.',
    [can('admin') ? button('Edit rules', () => { editBox.hidden = !editBox.hidden; if (!editBox.hidden) editBox.querySelector('textarea')?.focus(); }, { glyph: 'code' }) : null]));
  if (data.error) main.append(banner('alerts.json was not loaded.', `${data.error} The previous rules keep running.`));
  if (!data.smtpConfigured) main.append(h('p', { class: 'readonly-note' }, icon('info'), 'E-mail actions need a mail server: set Switchboard:Smtp:Host (and From, credentials) in the server settings. Webhook and channel actions work without it.'));
  main.append(editBox);

  const test = async (r) => {
    try {
      const e = await api(`/api/alerts/${r.id}/test`, { method: 'POST' });
      const failed = e.deliveries.filter((d) => !d.ok);
      toast(failed.length ? `${failed[0].action}: ${failed[0].error}` : 'Test notice sent', failed.length > 0);
      hooks.render();
    } catch (err) { toast(err.message, true); }
  };
  main.append(sectionHead('Rules'), data.rules.length
    ? h('div', { class: 'table-card' }, h('table', { class: 'table' },
      h('thead', {}, h('tr', {}, h('th', {}, 'Rule'), h('th', {}, 'Condition'), h('th', {}, 'Notifies'), h('th', { class: 'c-actions' }, h('span', { class: 'sr-only' }, 'Actions')))),
      h('tbody', {}, data.rules.map((r) => h('tr', { class: r.enabled === false ? 'off' : null },
        h('td', { class: 'wrap' }, h('span', { class: 'cell-main' }, r.name ?? r.id, r.enabled === false ? h('span', { class: 'tag' }, 'Disabled') : null), h('span', { class: 'cell-sub' }, describeRule(r))),
        h('td', { class: 'nowrap' }, CONDITIONS[r.condition] ?? r.condition),
        h('td', {}, h('div', { class: 'pill-list wrap' }, r.actions.map((a) => h('span', { class: 'tag' }, actionText(a))))),
        h('td', { class: 'c-actions' }, can('operate') ? menu(null, [{ label: 'Send a test notice', glyph: 'send', onclick: () => test(r) }], { label: `Actions for ${r.name ?? r.id}` }) : null))))))
    : h('div', { class: 'card' }, empty('No alert rules yet.', can('admin') ? button('Add a rule', () => { editBox.hidden = false; }, { kind: 'primary', glyph: 'plus' }) : null)));

  main.append(sectionHead('Recent notices', 'Sent since the engine started.'), data.history.length
    ? h('div', { class: 'table-card' }, h('table', { class: 'table' },
      h('thead', {}, h('tr', {}, h('th', {}, 'Time'), h('th', {}, 'Rule'), h('th', {}, 'Notice'), h('th', {}, 'Delivered to'))),
      h('tbody', {}, data.history.map((e) => h('tr', {},
        h('td', { class: 'muted nowrap' }, time(e.notice.at)), h('td', { class: 'nowrap' }, e.notice.ruleName),
        h('td', { class: 'wrap' }, e.notice.resolved ? statusChip('sent', 'Resolved') : statusChip('error', 'Raised'), ' ', e.notice.channelId !== 'test' ? h('a', { href: `#/channels/${e.notice.channelId}` }, e.notice.subject) : e.notice.subject,
          e.notice.messageId ? [' ', h('a', { href: `#/messages?id=${e.notice.messageId}` }, `#${e.notice.messageId}`)] : null),
        h('td', {}, h('div', { class: 'pill-list wrap' }, e.deliveries.map((d) => h('span', { class: `status ${d.ok ? 'sent' : 'error'}`, title: d.error ?? 'Delivered' }, d.action)))))))))
    : h('div', { class: 'card' }, empty('Nothing sent since the engine started.')));

  if (!can('admin')) return;
  const area = h('textarea', { rows: 18, spellcheck: 'false', class: 'code-input', 'aria-label': 'alerts.json' }, data.text);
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
  editBox.hidden = data.rules.length > 0;
  fill(editBox, h('div', { class: 'card form-block edit-card' },
    h('div', { class: 'form-block-head' }, h('h3', {}, 'alerts.json'),
      h('p', {}, 'condition is error, queueDepth or inactivity. channels takes channel ids or tag:name (empty watches all). Actions: email (to), webhook (url, headers) or channel (routes the notice into a channel with a channel source).')),
    area,
    h('div', { class: 'row-actions start' },
      button('Save rules', async () => {
        try { const r = await api('/api/alerts', { method: 'PUT', body: JSON.stringify({ text: area.value }) }); toast(`Saved ${r.rules} rule${r.rules === 1 ? '' : 's'}`); hooks.render(); }
        catch (e) { toast(e.message, true); }
      }, { kind: 'primary' }), add)));
}
