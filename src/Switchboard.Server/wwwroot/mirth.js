// The "Import from Mirth" dialog: pick an export, see what converts and what needs a person, save the channels you choose.
import { h, fill } from './dom.js';

const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;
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
  let rows = [];

  const update = () => {
    const chosen = rows.filter((r) => r.box.checked);
    save.disabled = chosen.length === 0;
    save.textContent = chosen.length ? `Save ${plural(chosen.length, 'channel')}` : 'Save selected channels';
    overwriteLabel.classList.toggle('hidden', !chosen.some((r) => r.channel.exists));
  };

  const show = (result) => {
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
      result.findings.length ? h('div', { class: 'note mirth-export' }, h('strong', {}, 'For the whole export'), findingList(result.findings)) : null,
      h('div', { class: 'table-wrap mirth-table' }, h('table', {},
        h('thead', {}, h('tr', {}, h('th', {}, h('span', { class: 'hidden' }, 'Select')), h('th', {}, 'Channel'), h('th', {}, 'Source'), h('th', {}, 'Findings'), h('th', {}, 'Status'))),
        h('tbody', {}, rows.map(({ channel: c, box }) => h('tr', {},
          h('td', {}, box),
          h('td', {}, h('span', { class: 'name' }, c.name), h('span', { class: 'sub mono' }, c.id)),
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
      fill(preview, h('div', { class: 'banner', role: 'alert' }, h('strong', {}, 'Could not read this file. '), e.message));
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
      const r = await api('/api/import/mirth/save', { method: 'POST', body: JSON.stringify({ channels, overwrite: overwrite.checked, disable: disable.checked }) });
      toast(`Saved ${plural(r.saved.length, 'channel')}${disable.checked ? ', disabled' : ''}`);
      dlg.close();
      onSaved();
    } catch (e) {
      // the save refuses the whole request with errors keyed by channel id; keep the ids so the message says which one
      const errors = e.status === 400 && e.data?.errors;
      toast(errors ? Object.entries(errors).map(([id, list]) => `${id}: ${list.join(' ')}`).join('\n') : e.message, true);
      update();
    }
  });

  const dlg = h('dialog', { class: 'wide', 'aria-labelledby': 'mirth-title' },
    h('form', { method: 'dialog' },
      h('h2', { id: 'mirth-title' }, 'Import from Mirth'),
      h('p', { class: 'muted', style: 'margin:0' }, 'Choose a channel, channel group or server export (XML) from the Mirth Administrator. Nothing is saved until you pick the channels to keep.'),
      h('label', { class: 'field' }, h('span', { class: 'label' }, 'Export file'), file),
      status, preview,
      h('div', { class: 'mirth-options' },
        h('label', { class: 'check' }, disable, 'Save them disabled, so nothing starts before you have reviewed it'),
        overwriteLabel),
      h('div', { class: 'buttons' }, h('button', { class: 'btn', value: 'close' }, 'Close'), save)));
  document.body.append(dlg);
  dlg.addEventListener('close', () => dlg.remove());
  dlg.showModal();
  file.focus();
}
