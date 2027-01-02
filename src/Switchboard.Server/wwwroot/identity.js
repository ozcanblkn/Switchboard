// Sign-in options, user management, the audit trail and the account page.
// The pages receive app.js's helpers as `ui` ({ api, toast, go, me }) instead of importing them, so app.js stays the only entry point.
import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { pageHead, menu, button, empty } from './ui.js';

const ROLES = [['viewer', 'Viewer'], ['operator', 'Operator'], ['admin', 'Admin']];
const MIN_PASSWORD = 12;

const when = (iso) => (iso ? new Date(iso).toLocaleString(undefined, { year: 'numeric', month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit' }) : '');

/** A random passphrase an admin can hand over once; the user changes it under Your account. */
function generatePassword() {
  const alphabet = 'abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789';
  const bytes = crypto.getRandomValues(new Uint8Array(18));
  return Array.from(bytes, (b) => alphabet[b % alphabet.length]).join('').replace(/(.{6})(?!$)/g, '$1-');
}

function passwordField(label, name, autocomplete, withGenerate = false) {
  const input = h('input', { type: 'password', name, autocomplete, required: true, minlength: MIN_PASSWORD, maxlength: 256 });
  const generate = withGenerate ? h('button', { class: 'btn', type: 'button', onclick: () => { input.type = 'text'; input.value = generatePassword(); input.select(); } }, 'Generate') : null;
  return h('label', { class: 'field' }, h('span', { class: 'label' }, label), h('span', { class: 'password-row' }, input, generate),
    h('span', { class: 'hint' }, `At least ${MIN_PASSWORD} characters.`));
}

/** A modal form. `submit` gets the form values and may throw; its message is shown in the dialog. */
function formDialog(title, intro, fields, submitLabel, submit) {
  const error = h('div', { class: 'form-error', role: 'alert' });
  const form = h('form', { method: 'dialog' },
    h('div', { class: 'dialog-head' }, h('h2', {}, title)),
    h('div', { class: 'dialog-body' }, intro ? h('p', { class: 'muted' }, intro) : null, fields, error),
    h('div', { class: 'dialog-foot' }, h('button', { class: 'btn', value: 'cancel', formnovalidate: true }, 'Cancel'), h('button', { class: 'btn primary', value: 'ok' }, submitLabel)));
  const dlg = h('dialog', { class: 'narrow' }, form);
  form.addEventListener('submit', async (e) => {
    if (e.submitter?.value !== 'ok') return;
    e.preventDefault();
    try {
      await submit(Object.fromEntries(new FormData(form)));
      dlg.close();
    } catch (err) { error.textContent = err.message; }
  });
  document.body.append(dlg);
  dlg.addEventListener('close', () => dlg.remove());
  dlg.showModal();
}

// ---------------------------------------------------------------- sign-in page

const SIGNIN_ERRORS = {
  'no-role': 'Your account has no Switchboard role. Ask an administrator for access.',
  failed: 'Single sign-on did not finish. Try again, or ask an administrator if it keeps failing.',
  unavailable: 'The identity provider cannot be reached right now. Try again in a few minutes.',
};

/** Adds "Sign in with ..." to the login form, and removes the password fields when local sign-in is off. */
export async function signInOptions(form, error) {
  const reason = new URLSearchParams(location.hash.split('?')[1] ?? '').get('signin-error');
  if (reason) {
    error.textContent = SIGNIN_ERRORS[reason] ?? SIGNIN_ERRORS.failed;
    history.replaceState(null, '', location.pathname);
  }
  let providers;
  try { providers = await (await fetch('/api/auth/providers')).json(); } catch { return; }
  if (providers.firstSignIn && providers.localLogin) {
    const user = form.querySelector('input[name="username"]');
    if (user && !user.value) user.value = 'admin';
    form.querySelector('input[name="password"]')?.focus();
    form.insertBefore(h('div', { class: 'first-signin', role: 'note' },
      h('strong', {}, 'First sign-in'),
      h('span', {}, 'Sign in as admin. The password was generated when the server first started: it is in ',
        h('code', {}, 'data/initial-admin-password.txt'), ' and in the server log (',
        h('code', {}, 'docker compose logs switchboard'), '). Change it under Your account after you sign in; the file is deleted then.')),
    form.querySelector('label.field'));
  }
  if (providers.ldap) {
    form.insertBefore(h('p', { class: 'note' }, providers.localLogin
      ? `Use a Switchboard account or your ${providers.ldap.displayName} account.`
      : `Use your ${providers.ldap.displayName} account.`), form.querySelector('label.field'));
  }
  if (!providers.oidc) return;
  const sso = h('a', { class: 'btn sso', href: providers.oidc.url }, `Sign in with ${providers.oidc.displayName}`);
  if (providers.localLogin || providers.ldap) {
    form.append(h('div', { class: 'or', 'aria-hidden': 'true' }, 'or'), sso);
  } else {
    form.querySelectorAll('label.field, button[type="submit"]').forEach((el) => el.remove());
    form.insertBefore(sso, error);
    sso.focus();
  }
}

// ---------------------------------------------------------------- users

export async function usersView(main, ui) {
  const body = h('tbody');
  main.append(
    pageHead('Users', 'People who sign in with a password. Users from the server configuration are shown for reference and can only be changed there; single sign-on users get their role from the identity provider.',
      [button('Add user', () => addUser(ui, load), { kind: 'primary', glyph: 'plus' })]),
    h('div', { class: 'table-card' }, h('table', { class: 'table' },
      h('thead', {}, h('tr', {}, h('th', {}, 'User'), h('th', {}, 'Role'), h('th', {}, 'Status'), h('th', {}, 'Stored in'), h('th', {}, 'Last changed'),
        h('th', { class: 'c-actions' }, h('span', { class: 'sr-only' }, 'Actions')))),
      body)));

  const act = async (request, done) => {
    try { await request(); ui.toast(done); } catch (e) { ui.toast(e.message, true); }
    await load();
  };

  async function load() {
    const users = await ui.api('/api/users');
    fill(body, users.map((u) => {
      const self = u.username.toLowerCase() === ui.me.username.toLowerCase();
      const name = encodeURIComponent(u.username);
      const role = u.managed
        ? h('select', { 'aria-label': `Role of ${u.username}`, onchange: (e) => act(() => ui.api(`/api/users/${name}/role`, { method: 'PUT', body: JSON.stringify({ role: e.target.value }) }), `${u.username} is now ${e.target.value}`) },
          ROLES.map(([v, l]) => h('option', { value: v, selected: u.role === v || null }, l)))
        : ROLES.find(([v]) => v === u.role)?.[1] ?? u.role;
      return h('tr', {},
        h('td', {}, h('strong', {}, u.username), self ? h('span', { class: 'muted' }, ' (you)') : null),
        h('td', {}, role),
        h('td', {}, u.disabled ? h('span', { class: 'status error' }, 'Disabled') : h('span', { class: 'status sent' }, 'Enabled')),
        h('td', { class: 'muted' }, u.managed ? 'Switchboard' : 'Server configuration'),
        h('td', { class: 'muted nowrap' }, when(u.updatedAt)),
        h('td', { class: 'c-actions' }, u.managed ? menu(null, [
          { label: 'Reset password', glyph: 'retry', onclick: () => resetPassword(ui, u, load) },
          { label: u.disabled ? 'Enable' : 'Disable', glyph: u.disabled ? 'play' : 'pause', onclick: () => act(() => ui.api(`/api/users/${name}/${u.disabled ? 'enable' : 'disable'}`, { method: 'POST' }), `${u.username} ${u.disabled ? 'enabled' : 'disabled'}`) },
          'sep',
          { label: 'Delete', glyph: 'trash', danger: true, onclick: () => {
            if (!confirm(`Delete ${u.username}? They are signed out at once. Their entries in the audit trail stay.`)) return;
            act(() => ui.api(`/api/users/${name}`, { method: 'DELETE' }), `${u.username} deleted`);
          } }], { label: `Actions for ${u.username}` }) : null));
    }));
  }
  await load();
}

function addUser(ui, reload) {
  formDialog('Add a user', 'Give the password to the person over a separate channel. They can change it under Your account.', [
    h('label', { class: 'field' }, h('span', { class: 'label' }, 'Username'), h('input', { type: 'text', name: 'username', required: true, maxlength: 64, pattern: '[A-Za-z0-9][A-Za-z0-9._@\\-]*', autocomplete: 'off', title: 'Letters, digits, dots, dashes, underscores and @' })),
    h('label', { class: 'field' }, h('span', { class: 'label' }, 'Role'), h('select', { name: 'role' }, ROLES.map(([v, l]) => h('option', { value: v }, l)))),
    passwordField('Password', 'password', 'new-password', true),
  ], 'Add user', async (v) => {
    await ui.api('/api/users', { method: 'POST', body: JSON.stringify(v) });
    ui.toast(`${v.username} added`);
    await reload();
  });
}

function resetPassword(ui, user, reload) {
  const self = user.username.toLowerCase() === ui.me.username.toLowerCase();
  formDialog(`Reset the password of ${user.username}`, self ? 'Your other sessions end when you save. This one stays signed in.' : 'Their current sessions end when you save.', [passwordField('New password', 'password', 'new-password', true)],
    'Reset password', async (v) => {
      await ui.api(`/api/users/${encodeURIComponent(user.username)}/password`, { method: 'POST', body: JSON.stringify(v) });
      ui.toast(`Password of ${user.username} reset`);
      await reload();
    });
}

// ---------------------------------------------------------------- audit trail

const ACTION_GROUPS = { auth: 'Sign-in', user: 'Users', message: 'Messages', channel: 'Channels', template: 'Templates', lookup: 'Lookups', alerts: 'Alerts', config: 'Configuration', audit: 'Audit trail' };

function auditTarget(e) {
  if (!e.target) return '';
  if (e.action.startsWith('message.') && /^\d+$/.test(e.target)) return h('a', { href: `#/messages?id=${e.target}` }, `#${e.target}`);
  if (e.action.startsWith('channel.')) return h('a', { href: `#/channels/${encodeURIComponent(e.target.split('/')[0])}` }, e.target);
  return e.target;
}

export async function auditView(main, ui, params) {
  const actions = await ui.api('/api/audit/actions');
  const groups = [...new Set(actions.map((a) => a.split('.')[0]))];
  const local = (iso) => {
    if (!iso) return '';
    const d = new Date(iso);
    return Number.isNaN(d.getTime()) ? '' : new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
  };

  const user = h('input', { type: 'search', name: 'user', placeholder: 'User', 'aria-label': 'User', value: params.get('user') ?? '' });
  const target = h('input', { type: 'search', name: 'target', placeholder: 'Target', title: 'A channel id, message id or user name', 'aria-label': 'Target', value: params.get('target') ?? '' });
  const action = h('select', { name: 'action', 'aria-label': 'Action' }, h('option', { value: '' }, 'Any action'),
    groups.map((g) => h('optgroup', { label: ACTION_GROUPS[g] ?? g },
      h('option', { value: g, selected: params.get('action') === g || null }, `All ${(ACTION_GROUPS[g] ?? g).toLowerCase()}`),
      actions.filter((a) => a.startsWith(`${g}.`)).map((a) => h('option', { value: a, selected: params.get('action') === a || null }, a)))));
  const from = h('input', { type: 'datetime-local', name: 'from', 'aria-label': 'From', value: local(params.get('from')) });
  const to = h('input', { type: 'datetime-local', name: 'to', 'aria-label': 'Until', value: local(params.get('to')) });

  const query = new URLSearchParams();
  for (const k of ['user', 'action', 'target', 'from', 'to']) if (params.get(k)) query.set(k, params.get(k));

  const dates = h('details', { class: 'more-filters', open: params.get('from') || params.get('to') ? true : null },
    h('summary', { class: 'btn ghost' }, icon('clock'), 'Dates'),
    h('div', { class: 'more-filters-body card' }, h('div', { class: 'form-grid' },
      h('label', { class: 'field' }, h('span', { class: 'label' }, 'From'), from),
      h('label', { class: 'field' }, h('span', { class: 'label' }, 'Until'), to))));
  const form = h('form', { class: 'audit-filters', onsubmit: (e) => {
    e.preventDefault();
    const next = new URLSearchParams();
    for (const [k, v] of new FormData(form)) {
      if (!v) continue;
      next.set(k, k === 'from' || k === 'to' ? new Date(v).toISOString() : v.trim());
    }
    ui.go(`#/audit?${next}`);
  } },
  h('div', { class: 'filter-bar' }, h('div', { class: 'search-box grow' }, icon('search'), user), action, target, h('button', { class: 'btn primary', type: 'submit' }, 'Search')),
  h('div', { class: 'filter-extra' }, dates, query.toString() ? h('a', { class: 'clear-link', href: '#/audit' }, 'Clear filters') : null));

  const note = h('p', { class: 'hint audit-note' });
  const list = h('div');
  main.append(
    pageHead('Audit', 'Who signed in, read message content, exported, reprocessed or changed configuration, users and channels. Entries cannot be edited.',
      [h('a', { class: 'btn', href: `/api/audit/export?${query}`, download: '' }, icon('download'), 'Download CSV')]),
    form, list, note);

  let items = [];
  const load = async (before) => {
    const q = new URLSearchParams(query);
    q.set('limit', '100');
    if (before) q.set('before', before);
    const page = await ui.api(`/api/audit?${q}`);
    items = before ? items.concat(page.items) : page.items;
    note.textContent = page.retentionDays > 0 ? `Entries are kept for ${page.retentionDays} days.` : 'Entries are kept until you remove them.';
    fill(list, h('div', { class: 'table-card' }, items.length ? h('table', { class: 'table audit-table' },
      h('thead', {}, h('tr', {}, h('th', {}, 'Time'), h('th', {}, 'User'), h('th', {}, 'Action'), h('th', {}, 'Target'), h('th', { class: 'c-detail' }, 'Detail'), h('th', { class: 'c-address' }, 'Address'))),
      h('tbody', {}, items.map((e) => h('tr', { class: e.action === 'auth.sign-in-failed' ? 'failed' : null },
        h('td', { class: 'muted nowrap' }, when(e.time)),
        h('td', { class: 'nowrap' }, h('span', { class: 'cell-main' }, e.user ?? ''), e.role ? h('span', { class: 'cell-sub' }, e.role) : null),
        h('td', { class: 'mono nowrap' }, e.action), h('td', { class: 'mono' }, auditTarget(e)), h('td', { class: 'audit-detail c-detail' }, e.detail ?? ''),
        h('td', { class: 'mono muted c-address' }, e.address ?? ''))))) : empty('No entries match.')),
    page.nextBefore ? h('div', { class: 'load-more' }, h('button', { class: 'btn', type: 'button', onclick: () => load(page.nextBefore) }, 'Load older entries')) : null);
  };
  await load();
}

// ---------------------------------------------------------------- your account

export async function accountView(main, ui) {
  const me = await ui.api('/api/auth/me');
  const source = { local: 'Password', oidc: 'Single sign-on', ldap: 'Directory (LDAP)' }[me.source] ?? 'API key';
  main.append(pageHead('Your account', 'Who you are signed in as, and your password.'),
    h('dl', { class: 'kv card account-facts' }, h('dt', {}, 'User'), h('dd', {}, me.username), h('dt', {}, 'Role'), h('dd', {}, { admin: 'Administrator', operator: 'Operator', viewer: 'Viewer' }[me.role] ?? me.role), h('dt', {}, 'Signed in with'), h('dd', {}, source)));

  if (!me.canChangePassword) {
    main.append(h('p', { class: 'readonly-note' }, icon('info'), me.source === 'oidc' || me.source === 'ldap'
      ? `Your password and role come from your ${me.source === 'ldap' ? 'directory' : 'identity provider'}. Change them there.`
      : 'Your account is defined in the server configuration. Ask the person who runs the server to change its password.'));
    return;
  }
  const error = h('div', { class: 'form-error', role: 'alert' });
  const form = h('form', { class: 'card account', onsubmit: async (e) => {
    e.preventDefault();
    const v = Object.fromEntries(new FormData(form));
    if (v.newPassword !== v.confirm) { error.textContent = 'The new passwords do not match.'; return; }
    try {
      await ui.api('/api/auth/password', { method: 'POST', body: JSON.stringify({ currentPassword: v.currentPassword, newPassword: v.newPassword }) });
      form.reset();
      error.textContent = '';
      ui.toast('Password changed. Your other sessions were signed out.');
    } catch (err) { error.textContent = err.message; }
  } },
  h('h3', {}, 'Change your password'),
  h('label', { class: 'field' }, h('span', { class: 'label' }, 'Current password'), h('input', { type: 'password', name: 'currentPassword', autocomplete: 'current-password', required: true })),
  passwordField('New password', 'newPassword', 'new-password'),
  h('label', { class: 'field' }, h('span', { class: 'label' }, 'Repeat the new password'), h('input', { type: 'password', name: 'confirm', autocomplete: 'new-password', required: true })),
  error,
  h('div', {}, h('button', { class: 'btn primary', type: 'submit' }, 'Change password')));
  main.append(form);
}
