// The engine's event log, shared by the Events page and the channel page.
import { h, fill } from './dom.js';
import { api, time, every, empty } from './ui.js';

const LEVEL_TEXT = { info: 'Info', warn: 'Warning', error: 'Error' };

/** The engine's event log, newest first; channel narrows it to one channel. */
export async function eventsList(container, channel) {
  const body = h('tbody');
  const wrap = h('div', { class: 'table-card' }, h('table', { class: 'table events' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Time'), h('th', {}, 'Level'), channel ? null : h('th', {}, 'Channel'), h('th', {}, 'Event'))), body));
  container.append(wrap);
  every(5000, async () => {
    const events = await api(`/api/events${channel ? `?channel=${encodeURIComponent(channel)}` : ''}`);
    if (!events.length) { fill(wrap, empty('Nothing has happened yet.')); return; }
    fill(body, events.map((e) => h('tr', {},
      h('td', { class: 'muted nowrap' }, time(e.at)),
      h('td', {}, h('span', { class: `level-text lvl-${e.level}` }, LEVEL_TEXT[e.level] ?? e.level)),
      channel ? null : h('td', { class: 'nowrap' }, e.channelId ? h('a', { href: `#/channels/${e.channelId}` }, e.channelId) : h('span', { class: 'muted' }, 'Engine')),
      h('td', { class: 'wrap' }, e.text))));
  });
}

