// The engine's event log, shared by the Events page and the channel page.
import { h, fill } from './dom.js';
import { api, time, every, empty, sectionHead } from './ui.js';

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


const KIND_TEXT = {
  listening: 'Listening', closed: 'Closed', connected: 'Connected', disconnected: 'Disconnected', error: 'Error',
  'poll started': 'Poll started', 'poll finished': 'Poll finished', 'poll failed': 'Poll failed',
  'send started': 'Send started', 'send finished': 'Sent', 'send failed': 'Send failed',
};

/** The running channel's connection log: peers connecting, polls and sends, newest first. It lives in the server's
 * memory and starts again with each deployment; it never holds message content. */
export function connectionLog(container, channel) {
  const body = h('tbody');
  const wrap = h('div', { class: 'table-card' }, h('table', { class: 'table connections' },
    h('thead', {}, h('tr', {}, h('th', {}, 'Time'), h('th', {}, 'Connector'), h('th', {}, 'Event'), h('th', {}, 'Peer'), h('th', {}, 'Detail'))), body));
  container.append(sectionHead('Connection log', 'The last 200 connections, polls and sends of this deployment. Kept in memory only; message content never appears here.'), wrap);
  every(3000, async () => {
    let log;
    try { log = await api(`/api/channels/${encodeURIComponent(channel)}/connections`); }
    catch (e) { if (e.status === 404) { fill(wrap, empty('The channel is not deployed, so it has no connections.')); return; } throw e; }
    if (!log.events.length) { fill(wrap, empty('No connections yet.')); return; }
    if (!body.isConnected) fill(wrap, body.closest('table'));
    fill(body, log.events.map((e) => h('tr', {},
      h('td', { class: 'muted nowrap' }, time(e.at)),
      h('td', { class: 'nowrap' }, e.connector === 'source' ? 'Source' : e.connector),
      h('td', { class: 'nowrap' }, h('span', { class: `level-text${/failed|error/.test(e.kind) ? ' lvl-error' : ''}` }, KIND_TEXT[e.kind] ?? e.kind)),
      h('td', { class: 'mono nowrap' }, e.peer ?? ''),
      h('td', { class: 'wrap' }, e.detail ?? ''))));
  });
}
