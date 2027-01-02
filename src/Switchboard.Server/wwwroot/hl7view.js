// Renders HL7 v2 with every field addressable: hover shows its path (PID-5.1) and what it means.

const NAMES = {
  'MSH-3': 'Sending application', 'MSH-4': 'Sending facility', 'MSH-5': 'Receiving application', 'MSH-6': 'Receiving facility',
  'MSH-7': 'Date/time of message', 'MSH-9': 'Message type', 'MSH-10': 'Message control ID', 'MSH-11': 'Processing ID', 'MSH-12': 'Version',
  'EVN-1': 'Event type code', 'EVN-2': 'Recorded date/time',
  'PID-1': 'Set ID', 'PID-2': 'Patient ID (external)', 'PID-3': 'Patient identifier list', 'PID-5': 'Patient name', 'PID-6': "Mother's maiden name",
  'PID-7': 'Date of birth', 'PID-8': 'Administrative sex', 'PID-10': 'Race', 'PID-11': 'Patient address', 'PID-13': 'Phone (home)',
  'PID-18': 'Patient account number', 'PID-19': 'SSN', 'PID-29': 'Death date/time', 'PID-30': 'Death indicator',
  'PV1-2': 'Patient class', 'PV1-3': 'Assigned patient location', 'PV1-4': 'Admission type', 'PV1-7': 'Attending doctor',
  'PV1-10': 'Hospital service', 'PV1-19': 'Visit number', 'PV1-44': 'Admit date/time', 'PV1-45': 'Discharge date/time',
  'ORC-1': 'Order control', 'ORC-2': 'Placer order number', 'ORC-3': 'Filler order number', 'ORC-5': 'Order status',
  'OBR-2': 'Placer order number', 'OBR-3': 'Filler order number', 'OBR-4': 'Universal service ID', 'OBR-7': 'Observation date/time',
  'OBR-16': 'Ordering provider', 'OBR-22': 'Results report date/time', 'OBR-25': 'Result status',
  'OBX-1': 'Set ID', 'OBX-2': 'Value type', 'OBX-3': 'Observation identifier', 'OBX-4': 'Observation sub-ID', 'OBX-5': 'Observation value',
  'OBX-6': 'Units', 'OBX-7': 'Reference range', 'OBX-8': 'Abnormal flags', 'OBX-11': 'Result status', 'OBX-14': 'Observation date/time',
  'MSA-1': 'Acknowledgment code', 'MSA-2': 'Message control ID', 'MSA-3': 'Text message',
  'ERR-3': 'HL7 error code', 'ERR-4': 'Severity', 'ERR-8': 'User message',
  'AL1-3': 'Allergen', 'DG1-3': 'Diagnosis code', 'NK1-2': 'Next of kin name', 'NK1-3': 'Relationship', 'NTE-3': 'Comment',
};

/** The field's name in the HL7 v2 standard, or "" when it is not in the table above. */
export const fieldName = (segment, field) => NAMES[`${segment}-${field}`] ?? '';

const esc = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');

export function looksLikeHl7(text) {
  return typeof text === 'string' && /^MSH.{5}/.test(text.trimStart());
}

/** Returns a <pre> element; the caller appends it. */
export function renderHl7(text) {
  const pre = document.createElement('pre');
  pre.className = 'hl7';
  const lines = text.replace(/\r\n/g, '\r').replace(/\n/g, '\r').split('\r').filter((l) => l.length);
  const fs = lines[0]?.[3] ?? '|';
  const counts = {};
  const html = [];
  for (const line of lines) {
    const id = line.slice(0, 3);
    counts[id] = (counts[id] ?? 0) + 1;
    const occ = counts[id] > 1 ? `[${counts[id]}]` : '';
    const fields = id === 'MSH' ? [id, fs, ...line.slice(4).split(fs)] : line.split(fs);
    let out = `<span class="sid">${esc(id)}</span>`;
    for (let i = 1; i < fields.length; i++) {
      if (id === 'MSH' && i === 1) continue; // MSH-1 is the separator itself
      const path = `${id}${occ}-${i}`;
      out += `<span class="sep">${esc(fs)}</span>`;
      if (fields[i].length) out += `<span class="f" data-path="${path}" data-name="${esc(NAMES[`${id}-${i}`] ?? '')}">${esc(fields[i])}</span>`;
    }
    html.push(`<span class="seg">${out}</span>`);
  }
  pre.innerHTML = html.join('');
  attachTips(pre);
  return pre;
}

let tip;
function attachTips(pre) {
  pre.addEventListener('mousemove', (e) => {
    const f = e.target.closest('.f');
    if (!f) return hide();
    tip ??= Object.assign(document.createElement('div'), { className: 'hl7-tip' });
    if (!tip.isConnected) document.body.append(tip);
    const name = f.dataset.name;
    const value = f.textContent.length > 60 ? f.textContent.slice(0, 57) + '…' : f.textContent;
    tip.innerHTML = `<b>${f.dataset.path}</b>${name ? ' ' + esc(name) : ''}<br>${esc(value)}`;
    tip.style.left = Math.min(e.clientX + 14, innerWidth - 380) + 'px';
    tip.style.top = e.clientY + 16 + 'px';
  });
  pre.addEventListener('mouseleave', hide);
}
function hide() { tip?.remove(); }

/** The segment terminator of an X12 interchange (the character after ISA-16), or null when the text is not X12. */
function x12Terminator(text) {
  const t = text.trimStart();
  if (!t.startsWith('ISA') || t.length < 4) return null;
  const sep = t[3];
  let at = 3;
  for (let n = 1; n < 16; n++) { at = t.indexOf(sep, at + 1); if (at < 0) return null; }
  return t[at + 2] ?? null;
}

/** Pretty-prints JSON when it parses and puts X12 segments on their own lines; anything else is returned unchanged. */
export function pretty(text) {
  if (typeof text !== 'string') return '';
  const t = text.trim();
  if (t.startsWith('{') || t.startsWith('[')) {
    try { return JSON.stringify(JSON.parse(t), null, 2); } catch { /* not JSON */ }
  }
  const terminator = x12Terminator(text);
  if (terminator && terminator !== '\n' && terminator !== '\r') {
    return text.split(terminator).map((s) => s.replace(/^[\r\n]+|[\r\n]+$/g, '')).filter(Boolean).map((s) => s + terminator).join('\n');
  }
  return text.replace(/\r(?!\n)/g, '\n');
}

export function contentView(text) {
  if (looksLikeHl7(text)) return renderHl7(text);
  const pre = document.createElement('pre');
  pre.className = 'code';
  pre.textContent = pretty(text);
  return pre;
}
