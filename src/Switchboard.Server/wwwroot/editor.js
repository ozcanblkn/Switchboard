// The channel editor: the form in tabs, the JSON view, the test bench and a save bar that appears with unsaved changes.
// The JSON text is what gets saved and tested; the form writes into the model and the model is serialised into it.
import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { contentView } from './hl7view.js';
import { channelForm } from './form.js';
import { state, api, toast, go, hooks, can, debounce, pageHead, drawer, button, statusChip, sampleFor } from './ui.js';

const NEW_CHANNEL = {
  id: 'new-channel',
  name: 'New channel',
  description: 'What this interface does and who owns it.',
  enabled: false,
  dataType: 'hl7v2',
  source: { type: 'mllp', port: 6680, response: 'afterProcessing' },
  filter: { rules: [{ field: 'MSH-9.1', op: 'equals', value: 'ADT' }] },
  transformer: [{ type: 'set', field: 'MSH-5', value: 'EMR' }],
  destinations: [{ type: 'file', name: 'archive', directory: 'out/new-channel', fileName: '${MSH-10}.hl7' }],
};

// the test message survives closing the bench and moving between channels of the same format
const samples = {};

export async function editorPage(container, id, definition, initialSection = null) {
  const isNew = !id;
  if (isNew) container.append(pageHead('New channel', 'Whatever you save is written to a JSON file in the config folder, so it can be reviewed and versioned with git.', [],
    h('a', { class: 'crumb', href: '#/' }, icon('back'), 'Channels')));
  const readOnly = !can('admin');
  const text = (m) => JSON.stringify(m, null, 2);
  let baseline = text(definition ?? NEW_CHANNEL);
  let model = JSON.parse(baseline);
  const editor = h('textarea', { class: 'json-editor', spellcheck: 'false', 'aria-label': 'Channel definition (JSON)', readonly: readOnly || null }, baseline);
  const jsonError = h('p', { class: 'field-error', hidden: true });

  const [dash, lookups] = await Promise.all([state.dashboard ?? api('/api/dashboard'), api('/api/lookups')]);
  const ctx = { channels: dash.channels.map((c) => c.channel), lookups: lookups.map((l) => l.name), isNew, selfId: id };

  const parse = () => { try { return JSON.parse(editor.value); } catch (e) { return e; } };

  // ---- save bar
  const barText = h('span', { class: 'savebar-text' });
  const problemsButton = h('button', { type: 'button', class: 'btn sm ghost problems-link', hidden: true, onclick: () => { const s = form.firstErrorSection(); if (s) { setMode('form'); form.show(s); } } });
  const discard = button('Discard', () => {
    if (!confirm('Discard your changes?')) return;
    editor.value = baseline;
    model = JSON.parse(baseline);
    drawForm();
    update();
  }, { kind: 'ghost' });
  const save = button(isNew ? 'Create channel' : 'Save and deploy', () => doSave(), { kind: 'primary' });
  const savebar = h('div', { class: 'savebar', role: 'region', 'aria-label': 'Unsaved changes', hidden: true },
    h('div', { class: 'savebar-inner' }, icon('info'), barText, problemsButton, h('span', { class: 'grow' }), isNew ? null : discard, save));

  let lastErrors = [];
  const update = () => {
    const dirty = editor.value !== baseline;
    state.dirty = !readOnly && dirty;
    savebar.hidden = readOnly || !(dirty || isNew);
    barText.textContent = isNew ? 'A new channel. It is created disabled unless you enable it under Summary.' : 'You have unsaved changes.';
  };
  const showProblems = (errors) => {
    lastErrors = errors;
    form.setErrors(errors);
    problemsButton.hidden = !errors.length;
    problemsButton.textContent = errors.length ? `${errors.length} problem${errors.length > 1 ? 's' : ''} to fix` : '';
  };

  const validate = debounce(async () => {
    const value = parse();
    if (value instanceof Error) { jsonError.hidden = false; jsonError.textContent = `The JSON does not parse: ${value.message}`; return; }
    jsonError.hidden = true;
    try {
      const r = await api('/api/channels/validate', { method: 'POST', body: editor.value });
      showProblems(r.valid ? [] : r.errors);
    } catch { /* validation is a convenience; saving validates again */ }
  }, 450);

  // ---- form and JSON
  const formBox = h('div', { class: 'channel-form' });
  const formWrap = h('fieldset', { class: 'form-wrap', disabled: readOnly || null }, h('legend', { class: 'sr-only' }, 'Channel settings'), formBox);
  const jsonWrap = h('div', { class: 'json-wrap', hidden: true },
    h('p', { class: 'hint' }, 'The file as it is saved. Changes here show in the form when you switch back.'), editor, jsonError);
  let form;
  let section = initialSection;
  const onSection = (s) => {
    section = s;
    // remember the tab in the address, so a reload or a save comes back to it
    if (!isNew) {
      const [path, query] = location.hash.split('?');
      const p = new URLSearchParams(query ?? '');
      p.set('tab', 'settings');
      p.set('section', s);
      history.replaceState(null, '', `${path}?${p}`);
    }
  };
  const drawForm = () => {
    form = channelForm(formBox, model, ctx, () => { editor.value = text(model); update(); validate(); }, { section: section ?? 'summary', onSection });
    fill(tabsSlot, form.nav);
    if (lastErrors.length) form.setErrors(lastErrors);
  };
  const tabsSlot = h('div', { class: 'editor-tabs-slot' });

  let mode = 'form';
  const modeSwitch = h('div', { class: 'segmented', role: 'group', 'aria-label': 'View' });
  const setMode = (next) => {
    if (next === mode) return;
    if (next === 'form') {
      const value = parse();
      if (value instanceof Error) { toast('The JSON has an error. Fix it before switching to the form.', true); return; }
      model = value;
      drawForm();
    }
    mode = next;
    formWrap.hidden = mode !== 'form';
    tabsSlot.hidden = mode !== 'form';
    jsonWrap.hidden = mode !== 'json';
    drawMode();
  };
  const drawMode = () => fill(modeSwitch, [['form', 'Form'], ['json', 'JSON']].map(([k, l]) =>
    h('button', { type: 'button', 'aria-pressed': String(mode === k), onclick: () => setMode(k) }, k === 'json' ? icon('code') : null, l)));

  editor.addEventListener('input', () => { update(); validate(); });
  editor.addEventListener('keydown', (e) => {
    if (e.key === 'Tab' && !e.shiftKey && !readOnly) {
      e.preventDefault();
      editor.setRangeText('  ', editor.selectionStart, editor.selectionEnd, 'end');
    }
  });
  container.addEventListener('keydown', (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key === 's') { e.preventDefault(); if (!readOnly) doSave(); }
  });

  async function doSave() {
    const value = parse();
    if (value instanceof Error) { toast('Fix the JSON first.', true); return; }
    save.disabled = true;
    try {
      const r = await api('/api/channels/validate', { method: 'POST', body: editor.value });
      if (!r.valid) {
        showProblems(r.errors);
        const s = form.firstErrorSection();
        if (s && mode === 'form') form.show(s);
        toast(`The channel has ${r.errors.length} problem${r.errors.length > 1 ? 's' : ''}. They are marked in the form.`, true);
        return;
      }
      await api(`/api/channels/${encodeURIComponent(value.id)}`, { method: 'PUT', body: editor.value });
      baseline = editor.value;
      state.dirty = false;
      toast(`${value.name} saved and deployed`);
      if (isNew || value.id !== id) go(`#/channels/${value.id}?tab=settings${section ? `&section=${section}` : ''}`);
      else hooks.render();
    } catch (e) { toast(e.message, true); } finally { save.disabled = false; }
  }

  const testButton = can('operate') ? button('Test', () => testBench(parse, (definition ?? NEW_CHANNEL).dataType), { glyph: 'beaker', title: 'Run the filters and transformers on a message' }) : null;
  drawForm();
  drawMode();
  container.append(...[
    readOnly ? h('p', { class: 'readonly-note' }, icon('info'), 'You can look at the settings. Changing them needs an administrator.') : null,
    h('div', { class: 'editor' },
      h('div', { class: 'editor-bar' }, tabsSlot, h('div', { class: 'editor-tools' }, testButton, modeSwitch)),
      formWrap, jsonWrap),
    savebar].filter(Boolean));
  update();
  validate();
}

/** Runs the filters and transformers in the editor, saved or not, against a pasted message. Nothing is stored or sent. */
function testBench(parse, dataType) {
  const value = parse();
  if (value instanceof Error) { toast('Fix the JSON first.', true); return; }
  const type = value.dataType ?? dataType ?? 'hl7v2';
  const sample = h('textarea', { rows: 10, spellcheck: 'false', 'aria-label': 'Test message' }, samples[type] ?? sampleFor(type));
  sample.addEventListener('input', () => { samples[type] = sample.value; });
  const out = h('div', { class: 'test-result', 'aria-live': 'polite' });
  const run = button('Run test', async () => {
    const current = parse();
    if (current instanceof Error) { toast('Fix the JSON first.', true); return; }
    run.disabled = true;
    try {
      const r = await api('/api/channels/test', { method: 'POST', body: JSON.stringify({ channel: current, message: sample.value.replace(/\n/g, '\r') }) });
      fill(out, testResult(r));
    } catch (e) { toast(e.message, true); } finally { run.disabled = false; }
  }, { kind: 'primary', glyph: 'play' });
  const { body } = drawer('Test bench', { subtitle: 'Runs the filters and transformers in the editor, saved or not, on this message. Nothing is stored or sent.', className: 'test-drawer' });
  body.append(h('label', { class: 'field' }, h('span', { class: 'label' }, 'Message'), sample), h('div', { class: 'row-actions start' }, run), out);
  sample.focus();
}

function testResult(r) {
  if (!r.parsed) return [h('div', { class: 'banner error' }, icon('warn'), h('div', {}, h('strong', {}, 'The message does not parse. '), r.parseError))];
  const stage = (s) => h('div', { class: 'stage' },
    h('div', { class: 'stage-head' }, h('strong', {}, s.name), s.error ? statusChip('error') : s.accepted ? statusChip('sent', 'Accepted') : statusChip('filtered')),
    s.filterReason ? h('p', { class: 'hint' }, s.filterReason) : null,
    s.error ? h('p', { class: 'error-text' }, s.error) : null,
    s.output ? contentView(s.output) : null);
  const maps = Object.keys(r.channelMap ?? {}).length ? h('div', { class: 'stage' }, h('div', { class: 'stage-head' }, h('strong', {}, 'channelMap')), h('pre', { class: 'code' }, JSON.stringify(r.channelMap, null, 2))) : null;
  const log = r.log?.length ? h('div', { class: 'stage' }, h('div', { class: 'stage-head' }, h('strong', {}, 'Script log')), h('pre', { class: 'code' }, r.log.map((l) => `${l.level.padEnd(5)} ${l.text}`).join('\n'))) : null;
  const response = r.response ? h('div', { class: 'stage' }, h('div', { class: 'stage-head' }, h('strong', {}, 'Response to the sender')), contentView(r.response)) : null;
  return [stage(r.source), ...r.destinations.map(stage), maps, log, response];
}
