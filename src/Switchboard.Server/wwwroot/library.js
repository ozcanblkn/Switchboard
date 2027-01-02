// What every channel shares: code templates, lookup tables, the configuration map, global scripts and the global map.
import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { api, toast, go, can, pageHead, tabBar, empty, button, iconButton } from './ui.js';

const TABS = [['templates', 'Code templates'], ['lookups', 'Lookup tables'], ['configuration', 'Configuration map'], ['scripts', 'Global scripts'], ['globals', 'Global map']];

export async function libraryView(main, params) {
  let tab = params.get('tab') ?? 'templates';
  if (!TABS.some(([k]) => k === tab)) tab = 'templates';
  main.append(pageHead('Templates and lookups', 'Shared code, code tables and settings that every channel can use.'),
    tabBar(TABS, tab, (t) => go(`#/library?tab=${t}`), { label: 'Library', className: 'page-tabs' }));
  const body = h('div', { class: 'tab-body' });
  main.append(body);
  const editable = can('admin');
  if (tab === 'templates') await templatesTab(body, editable);
  else if (tab === 'lookups') await lookupsTab(body, editable);
  else if (tab === 'configuration') await configurationTab(body, editable);
  else if (tab === 'scripts') await globalScriptsTab(body, editable);
  else await globalMapTab(body);
}

const saveText = (url, area, note) => async () => {
  try { await api(url, { method: 'PUT', body: JSON.stringify({ text: area.value }) }); toast(note); }
  catch (e) { toast(e.message, true); }
};

/** A list of named files on the left and the chosen one's text on the right. */
function fileBrowser(body, items, render) {
  if (!items.length) return;
  let current = 0;
  const list = h('ul', { class: 'script-list' });
  const pane = h('div', { class: 'script-main' });
  const draw = () => {
    fill(list, items.map((it, i) => h('li', {}, h('button', { type: 'button', class: 'script-item', 'aria-current': i === current ? 'true' : null, onclick: () => { current = i; draw(); } },
      h('span', { class: 'mono' }, it.label), it.mark ? h('span', { class: 'script-mark' + (it.markClass ? ` ${it.markClass}` : '') }, it.mark) : null))));
    fill(pane, render(items[current]));
  };
  draw();
  body.append(h('div', { class: 'card script-layout' }, h('div', { class: 'script-side' }, list), pane));
}

async function templatesTab(body, editable) {
  const templates = await api('/api/templates');
  body.append(h('p', { class: 'tab-intro' }, 'JavaScript functions every script can call. Each file in the templates folder is one library.'));
  if (!templates.length) { body.append(h('div', { class: 'card' }, empty('No templates. Add .js files to the templates folder.'))); return; }
  fileBrowser(body, templates.map((t) => ({ label: `${t.name}.js`, t, mark: t.error ? 'Error' : null, markClass: 'error' })), ({ t }) => {
    const area = h('textarea', { class: 'code-input', rows: Math.max(12, Math.min(28, t.code.split('\n').length + 2)), spellcheck: 'false', readonly: !editable || null, 'aria-label': `Template ${t.name}` }, t.code);
    return [h('h3', {}, `templates/${t.name}.js`),
      t.error ? h('p', { class: 'field-error' }, icon('warn'), h('span', {}, t.error)) : null, area,
      editable ? h('div', { class: 'row-actions start' }, button('Save', saveText(`/api/templates/${t.name}`, area, 'Saved. Channels use it from the next message.'), { kind: 'primary' })) : null];
  });
}

async function lookupsTab(body, editable) {
  const lookups = await api('/api/lookups');
  body.append(h('p', { class: 'tab-intro' }, 'Code tables for Translate a code steps and for lookup(table, code, fallback) in scripts. One code and its value per line, separated by a comma.'));
  if (!lookups.length) { body.append(h('div', { class: 'card' }, empty('No lookup tables. Add .csv files to the lookups folder.'))); return; }
  fileBrowser(body, lookups.map((l) => ({ label: `${l.name}.csv`, l, mark: `${Object.keys(l.rows).length}` })), ({ l }) => {
    const csv = Object.entries(l.rows).map(([k, v]) => `${k},${v}`).join('\n');
    const area = h('textarea', { class: 'code-input', rows: Math.max(10, Math.min(24, Object.keys(l.rows).length + 2)), spellcheck: 'false', readonly: !editable || null, 'aria-label': `Lookup ${l.name}` }, csv);
    return [h('h3', {}, `lookups/${l.name}.csv`), h('p', { class: 'hint' }, `${Object.keys(l.rows).length} codes`), area,
      editable ? h('div', { class: 'row-actions start' }, button('Save', saveText(`/api/lookups/${l.name}`, area, 'Saved. Channels use it from the next message.'), { kind: 'primary' })) : null];
  });
}

/** Server-wide key/value settings in config/configuration.json, read with $cfg(key) and ${cfg:key}. */
async function configurationTab(body, editable) {
  const { entries, error } = await api('/api/configuration');
  const rows = entries.map((e) => ({ ...e }));
  const tbody = h('tbody');
  const draw = () => fill(tbody, rows.length ? rows.map((e, i) => h('tr', {},
    h('td', {}, h('input', { type: 'text', value: e.key, readonly: !editable || null, spellcheck: 'false', 'aria-label': 'Key', oninput: (ev) => { e.key = ev.target.value; } })),
    h('td', {}, h('input', { type: e.isSecret || e.secret ? 'password' : 'text', value: e.value ?? '', readonly: !editable || null, spellcheck: 'false', autocomplete: 'new-password', 'aria-label': `Value of ${e.key}`,
      oninput: (ev) => { e.value = ev.target.value; } })),
    h('td', { class: 'nowrap' }, h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: e.secret || null, disabled: !editable || null, onchange: (ev) => { e.secret = ev.target.checked; draw(); } }), 'Secret')),
    h('td', {}, h('input', { type: 'text', value: e.description ?? '', readonly: !editable || null, 'aria-label': `Description of ${e.key}`, oninput: (ev) => { e.description = ev.target.value; } })),
    editable ? h('td', { class: 'c-actions' }, iconButton('close', `Remove ${e.key}`, () => { rows.splice(i, 1); draw(); })) : null))
    : h('tr', {}, h('td', { colspan: 5, class: 'empty-row' }, 'No entries.')));
  draw();
  const save = async () => {
    try {
      await api('/api/configuration', { method: 'PUT', body: JSON.stringify({ entries: rows.map(({ key, value, secret, description }) => ({ key, value: value ?? '', secret: !!secret, description })) }) });
      toast('Saved. Scripts and templates read the new values from the next message.');
    } catch (e) { toast(e.message, true); }
  };
  body.append(
    h('p', { class: 'tab-intro' }, 'Server-wide settings in configuration.json. Scripts read them with $cfg(\'key\') or configurationMap.get(\'key\'), message templates with ${cfg:key}. A value can itself be ${env:NAME}. Secret values, and keys that end in password, secret, token or apiKey, are hidden from everyone but administrators.'),
    ...(error ? [h('p', { class: 'field-error' }, icon('warn'), h('span', {}, `configuration.json: ${error}`))] : []),
    h('div', { class: 'table-card' }, h('table', { class: 'table edit-table' },
      h('thead', {}, h('tr', {}, h('th', {}, 'Key'), h('th', {}, 'Value'), h('th', {}, h('span', { class: 'sr-only' }, 'Secret')), h('th', {}, 'Description'), editable ? h('th', { class: 'c-actions' }, h('span', { class: 'sr-only' }, 'Remove')) : null)), tbody)),
    ...(editable ? [h('div', { class: 'row-actions start' },
      button('Add entry', () => { rows.push({ key: '', value: '' }); draw(); }, { glyph: 'plus' }),
      button('Save', save, { kind: 'primary' }))] : []));
}

const GLOBAL_SCRIPT_NOTES = {
  deploy: 'Runs when any channel starts, before its deploy script.',
  undeploy: 'Runs when any channel stops, after its undeploy script.',
  preprocessor: 'Runs on every message\'s raw text before the channel\'s preprocessor. Return the text to use.',
  postprocessor: 'Runs after every channel\'s postprocessor. A value it returns is the reply only when the channel\'s postprocessor returned none.',
};

async function globalScriptsTab(body, editable) {
  const scripts = await api('/api/global-scripts');
  body.append(h('p', { class: 'tab-intro' }, 'Scripts that run for every channel, kept in the global folder. Leave one empty to remove it.'));
  fileBrowser(body, scripts.map((s) => ({ label: `${s.name}.js`, s, mark: s.error ? 'Error' : s.code ? 'Set' : 'Empty', markClass: s.error ? 'error' : s.code ? 'set' : '' })), ({ s }) => {
    const area = h('textarea', { class: 'code-input', rows: Math.max(12, Math.min(28, s.code.split('\n').length + 2)), spellcheck: 'false', readonly: !editable || null, 'aria-label': `Global ${s.name} script` }, s.code);
    return [h('h3', {}, `global/${s.name}.js`), h('p', { class: 'hint' }, GLOBAL_SCRIPT_NOTES[s.name] ?? ''),
      s.error ? h('p', { class: 'field-error' }, icon('warn'), h('span', {}, s.error)) : null, area,
      editable ? h('div', { class: 'row-actions start' }, button('Save', saveText(`/api/global-scripts/${s.name}`, area, 'Saved. Channels use it from the next message or start.'), { kind: 'primary' })) : null];
  });
}

async function globalMapTab(body) {
  const globals = await api('/api/global-map');
  body.append(h('p', { class: 'tab-intro' }, 'Values scripts share across channels with globalMap. Cleared when the engine restarts.'),
    Object.keys(globals).length
      ? h('div', { class: 'table-card' }, h('table', { class: 'table' }, h('thead', {}, h('tr', {}, h('th', {}, 'Key'), h('th', {}, 'Value'))),
        h('tbody', {}, Object.entries(globals).map(([k, v]) => h('tr', {}, h('td', { class: 'mono' }, k), h('td', { class: 'mono wrap' }, v ?? ''))))))
      : h('div', { class: 'card' }, empty('The global map is empty.')));
}
