// The "Import from Mirth" dialog: pick an export, see what converts and what needs a person, save the channels you choose.
import { h, fill } from './dom.js';

const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;
const entries = (n) => `${n} configuration map entr${n === 1 ? 'y' : 'ies'}`;
const order = { manual: 0, warning: 1, info: 2 };

// most urgent first; the sort is stable, so findings of one level keep the channel's order
function findingList(findings) {
  return h('ul', { class: 'findings' }, [...findings].sort((a, b) => order[a.level] - order[b.level]).map((f) =>
    h('li', {}, h('span', { class: `level ${f.level}` }, f.level), ' ', h('strong', {}, f.element), ': ', f.message)));
}

function findingSummary(findings) {
  const count = (level) => findings.filter((f) => f.level === level).length;
  const manual = count('manual'), warning = count('warning'), info = count('info');
  return [manual && `${manual} manual`, warning && plural(warning, 'warning'), info && `${info} info`].filter(Boolean).join(', ');
}

function sourceLabel(definition) {
  if (!definition) return '';
  const s = definition.source;
  const where = s.type === 'mllp' ? ` port ${s.port}` : s.type === 'http' || s.type === 'soap' ? ` /in/${s.path}` : '';
  return `${s.type}${where}, ${plural(definition.destinations.length, 'destination')}`;
}

/** Opens the dialog. `api` and `toast` are the console's helpers; `onSaved` runs after channels were stored. */
export function mirthImportDialog({ api, toast, onSaved }) {
  const file = h('input', { type: 'file', accept: '.xml,application/xml,text/xml' });
  const status = h('p', { class: 'muted mirth-status', role: 'status' });
  const preview = h('div', { class: 'mirth-preview' });
  const disable = h('input', { type: 'checkbox', checked: true });
  const overwrite = h('input', { type: 'checkbox' });
  const overwriteLabel = h('label', { class: 'check hidden' }, overwrite, 'Replace channels that already exist');
  const save = h('button', { class: 'btn primary', type: 'button', disabled: true }, 'Save selected channels');
  // the configuration map, global scripts, code templates and alerts of an export, saved with the channels unless unticked
  const serverBox = h('input', { type: 'checkbox', checked: true, onchange: () => update() });
  const serverLabel = h('label', { class: 'check hidden' }, serverBox, h('span'));
  let server = null;
  let rows = [];

  const update = () => {
    const chosen = rows.filter((r) => r.box.checked);
    const withServer = server && serverBox.checked;
    save.disabled = chosen.length === 0 && !withServer;
    save.textContent = chosen.length ? `Save ${plural(chosen.length, 'channel')}${withServer ? ' and server settings' : ''}` : withServer ? 'Save server settings' : 'Save selected channels';
    overwriteLabel.classList.toggle('hidden', !chosen.some((r) => r.channel.exists));
  };

  const show = (result) => {
    const scripts = Object.entries(result.globalScripts ?? {}).filter(([, code]) => code).map(([name]) => name);
    const templates = result.templates ?? [], alerts = result.alerts ?? [];
    server = result.configuration?.length || scripts.length || templates.length || alerts.length
      ? { configuration: result.configuration ?? [], globalScripts: result.globalScripts ?? null, templates, alerts } : null;
    serverLabel.classList.toggle('hidden', !server);
    if (server) {
      const parts = [result.configuration.length ? entries(result.configuration.length) : null,
        scripts.length ? `the global ${scripts.join(', ')} script${scripts.length === 1 ? '' : 's'}` : null,
        templates.length ? `${templates.length} code template librar${templates.length === 1 ? 'y' : 'ies'}` : null,
        alerts.length ? plural(alerts.length, 'alert rule') : null].filter(Boolean);
      serverLabel.lastChild.textContent = `Also save ${parts.join(', ')} (existing entries, scripts, templates and rules are kept unless replaced)`;
    }
    rows = result.channels.map((channel) => {
      const saveable = channel.definition && channel.errors.length === 0;
      return {
        channel,
        box: h('input', { type: 'checkbox', checked: saveable, disabled: !saveable, 'aria-label': `Select ${channel.name}`, onchange: update }),
      };
    });
    const statusCell = (c) => {
      if (!c.definition) return h('span', { class: 'mirth-state bad' }, 'Not converted');
      if (c.errors.length) return [h('span', { class: 'mirth-state bad' }, 'Fix before saving'), h('ul', { class: 'errors' }, c.errors.map((e) => h('li', {}, e)))];
      return h('span', { class: 'mirth-state' + (c.exists ? ' warn' : '') }, c.exists ? 'Replaces a channel' : 'Ready');
    };
    fill(preview,
      result.findings.length ? h('div', { class: 'banner info mirth-export' }, h('div', {}, h('strong', {}, 'For the whole export'), findingList(result.findings))) : null,
      h('div', { class: 'table-card mirth-table' }, h('table', { class: 'table' },
        h('thead', {}, h('tr', {}, h('th', {}, h('span', { class: 'sr-only' }, 'Select')), h('th', {}, 'Channel'), h('th', {}, 'Source'), h('th', {}, 'Findings'), h('th', {}, 'Status'))),
        h('tbody', {}, rows.map(({ channel: c, box }) => h('tr', {},
          h('td', {}, box),
          h('td', {}, h('span', { class: 'cell-main' }, c.name), h('span', { class: 'cell-sub mono' }, c.id)),
          h('td', { class: 'muted' }, sourceLabel(c.definition)),
          h('td', {}, c.findings.length
            ? h('details', { class: 'mirth-findings' }, h('summary', {}, findingSummary(c.findings)), findingList(c.findings))
            : h('span', { class: 'muted' }, 'None')),
          h('td', {}, statusCell(c))))))));
    update();
  };

  // the chosen export, kept so the preview can be validated again when the disable option changes
  let xml = null;
  let fileName = '';
  // a preview that finishes after a newer one was started must not overwrite it
  let latest = 0;

  const runPreview = async () => {
    const run = ++latest;
    server = null;
    serverLabel.classList.add('hidden');
    rows = [];
    update();
    fill(preview);
    status.textContent = `Converting ${fileName}...`;
    try {
      const query = disable.checked ? '?disable=true' : '';
      const result = await api(`/api/import/mirth${query}`, { method: 'POST', body: xml, headers: { 'Content-Type': 'application/xml' } });
      if (run !== latest) return;
      const all = result.channels.flatMap((c) => c.findings).concat(result.findings);
      const converted = result.channels.filter((c) => c.definition).length;
      const manual = all.filter((f) => f.level === 'manual').length;
      status.textContent = `Found ${plural(result.channels.length, 'channel')}, converted ${converted}. `
        + (manual ? `${plural(manual, 'finding')} need manual work; open a row to see what to do.` : 'Nothing needs manual work.');
      show(result);
    } catch (e) {
      if (run !== latest) return;
      status.textContent = '';
      fill(preview, h('div', { class: 'banner error', role: 'alert' }, h('div', {}, h('strong', {}, 'Could not read this file. '), e.message)));
    }
  };

  file.addEventListener('change', async () => {
    const chosen = file.files[0];
    if (!chosen) return;
    xml = await chosen.text();
    fileName = chosen.name;
    await runPreview();
  });

  // a disabled listener may share a port with a running channel, so which channels can be saved depends on this option
  disable.addEventListener('change', () => { if (xml !== null) runPreview(); });

  save.addEventListener('click', async () => {
    const channels = rows.filter((r) => r.box.checked).map((r) => r.channel.definition);
    save.disabled = true;
    try {
      const extra = server && serverBox.checked ? server : {};
      const r = await api('/api/import/mirth/save', { method: 'POST', body: JSON.stringify({ channels, overwrite: overwrite.checked, disable: disable.checked, ...extra }) });
      toast(`Saved ${plural(r.saved.length, 'channel')}${disable.checked ? ', disabled' : ''}${r.configuration ? `, ${entries(r.configuration)}` : ''}${r.globalScripts?.length ? `, global ${r.globalScripts.join(', ')}` : ''}${r.templates?.length ? `, templates ${r.templates.join(', ')}` : ''}${r.alerts ? `, ${plural(r.alerts, 'alert rule')}` : ''}`);
      dlg.close();
      onSaved();
    } catch (e) {
      // the save refuses the whole request with errors keyed by channel id; keep the ids so the message says which one
      const errors = e.status === 400 && e.data?.errors;
      toast(errors ? Object.entries(errors).map(([id, list]) => `${id}: ${list.join(' ')}`).join('\n') : e.message, true);
      update();
    }
  });

  const dlg = h('dialog', { class: 'wide mirth-dialog', 'aria-labelledby': 'mirth-title' },
    h('form', { method: 'dialog' },
      h('div', { class: 'dialog-head' }, h('h2', { id: 'mirth-title' }, 'Import from Mirth Connect')),
      h('div', { class: 'dialog-body' },
        h('p', { class: 'muted' }, 'Choose a channel, channel group or server export (XML) from the Mirth Administrator. Nothing is saved until you pick the channels to keep.'),
        h('label', { class: 'field' }, h('span', { class: 'label' }, 'Export file'), file),
        status, preview,
        h('div', { class: 'mirth-options' },
          h('label', { class: 'check' }, disable, 'Save them disabled, so nothing starts before you have reviewed it'),
          overwriteLabel, serverLabel)),
      h('div', { class: 'dialog-foot' }, h('button', { class: 'btn', value: 'close' }, 'Close'), save)));
  document.body.append(dlg);
  dlg.addEventListener('close', () => dlg.remove());
  dlg.showModal();
  file.focus();
}
