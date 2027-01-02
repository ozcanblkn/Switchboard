// Entry point: the shell (navigation, account menu), routing and the sign-in page. Each page lives in its own module.
import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { state, hooks, api, toast, go, can, num, pageHead, menu, themeSwitch, banner } from './ui.js';
import { eventsList } from './events.js';
import { signInOptions, usersView, auditView, accountView } from './identity.js';
import { dashboardView, mapView } from './dashboard.js';
import { channelView } from './channel.js';
import { editorPage } from './editor.js';
import { messagesView } from './messages.js';
import { alertsView } from './alerts.js';
import { libraryView } from './library.js';

// what identity.js needs from the shell
const ui = { api, toast, go, get me() { return state.me; } };

function route() {
  const [path, query] = location.hash.slice(1).split('?');
  return { parts: (path || '/').split('/').filter(Boolean), params: new URLSearchParams(query ?? '') };
}

// unsaved edits: ask before a link or the back button leaves the editor
let shownHash = location.hash;
let restoring = false;
window.addEventListener('hashchange', () => {
  if (restoring) { restoring = false; return; }
  if (state.dirty && !confirm('You have unsaved changes. Leave this page and discard them?')) {
    restoring = true;
    location.hash = shownHash;
    return;
  }
  state.dirty = false;
  render();
});
window.addEventListener('beforeunload', (e) => { if (state.dirty) { e.preventDefault(); e.returnValue = ''; } });

hooks.render = render;

async function render() {
  const id = ++state.renderId;
  state.timers.forEach(clearInterval);
  state.timers = [];
  shownHash = location.hash;
  document.querySelectorAll('dialog').forEach((d) => { d.dataset.replaced = '1'; d.close(); });
  const root = document.getElementById('app');
  if (state.me === undefined) {
    try { state.me = await api('/api/auth/me'); } catch { state.me = null; }
  }
  // a newer render (hash change while we awaited) owns the page now
  if (id !== state.renderId) return;
  const { parts, params } = route();
  // on the public demo everyone is signed in as a visitor, so #/login is how an administrator reaches the form
  if (!state.me || (parts[0] === 'login' && state.me.demo)) { document.title = 'Sign in · Switchboard'; root.replaceChildren(loginView()); return; }

  const section = parts[0] ?? 'channels';
  const main = h('main', { id: 'main', tabindex: '-1' });
  const nav = sidebar(section === 'new' ? 'channels' : section);
  const shell = h('div', { class: 'shell' }, nav, h('div', { class: 'content' }, topbar(nav), main));
  root.replaceChildren(shell);
  if (state.me.demo) main.append(banner(null, state.me.demo.banner, 'info'));
  try {
    if (section === 'channels' && parts[1]) await channelView(main, decodeURIComponent(parts[1]), params);
    else if (section === 'new') await editorPage(main, null);
    else if (section === 'messages') await messagesView(main, params);
    else if (section === 'map') await mapView(main);
    else if (section === 'events') await eventsView(main);
    else if (section === 'alerts') await alertsView(main);
    else if (section === 'library') await libraryView(main, params);
    else if (section === 'users' && can('admin')) await usersView(main, ui);
    else if (section === 'audit' && can('admin')) await auditView(main, ui, params);
    else if (section === 'account') await accountView(main, ui);
    else await dashboardView(main);
    const title = main.querySelector('h1')?.textContent;
    document.title = title ? `${title} · Switchboard` : 'Switchboard';
  } catch (e) {
    if (e.message !== 'Signed out') main.append(banner('Could not load this page.', e.message));
  }
}

export const logo = (size = 28) => {
  const s = h('span', {
    html: `<svg width="${size}" height="${size}" viewBox="0 0 32 32" aria-hidden="true"><rect width="32" height="32" rx="8" fill="var(--accent)"/><circle cx="9" cy="16" r="3.2" fill="var(--on-accent)"/><circle cx="23" cy="9" r="3.2" fill="var(--on-accent)"/><circle cx="23" cy="23" r="3.2" fill="var(--on-accent)"/><path d="M12 16c5 0 5-7 8-7M12 16c5 0 5 7 8 7" stroke="var(--on-accent)" stroke-width="2" fill="none"/></svg>`,
  });
  return s.firstChild;
};

function sidebar(section) {
  const link = (href, label, key, extra) => h('a', { href, class: 'nav-link', 'aria-current': section === key ? 'page' : null }, icon(key), h('span', {}, label), extra);
  const errors = state.dashboard?.totals?.errored;
  const nav = h('nav', { class: 'sidebar', 'aria-label': 'Main' },
    h('a', { class: 'brand', href: '#/' }, logo(), h('span', {}, 'Switchboard')),
    h('div', { class: 'nav-group' },
      link('#/', 'Channels', 'channels'),
      link('#/messages', 'Messages', 'messages', errors ? h('span', { class: 'nav-count', title: `${num(errors)} messages with errors` }, num(errors)) : null),
      link('#/map', 'Channel map', 'map'),
      link('#/alerts', 'Alerts', 'alerts'),
      link('#/events', 'Events', 'events'),
      link('#/library', 'Templates and lookups', 'library')),
    can('admin') ? h('div', { class: 'nav-group' }, h('div', { class: 'nav-label' }, 'Administration'),
      link('#/users', 'Users', 'users'),
      link('#/audit', 'Audit', 'audit')) : null,
    h('div', { class: 'nav-spacer' }),
    accountMenu(section));
  return nav;
}

/** The signed-in user at the foot of the navigation; the theme and sign-out sit behind it. */
function accountMenu(section) {
  const me = state.me;
  const who = h('span', { class: 'who' },
    h('span', { class: 'avatar', 'aria-hidden': 'true' }, me.demo ? 'D' : me.username.slice(0, 1).toUpperCase()),
    h('span', { class: 'who-text' },
      h('span', { class: 'who-name' }, me.demo ? 'Demo visitor' : me.username),
      h('span', { class: 'who-role' }, me.demo ? 'Read-only' : { admin: 'Administrator', operator: 'Operator', viewer: 'Viewer' }[me.role] ?? me.role)));
  const trigger = h('button', { class: 'account-button', type: 'button', 'aria-haspopup': 'menu', 'aria-expanded': 'false', 'aria-current': section === 'account' ? 'page' : null }, who, icon('up'));
  const m = menu(trigger, me.demo
    ? [{ label: 'Administrator sign-in', glyph: 'user', href: '#/login' }]
    : [{ label: 'Your account', glyph: 'user', href: '#/account' },
      // ask the server who we are now: on a demo instance signing out turns the session back into a visitor
      { label: 'Sign out', glyph: 'signout', onclick: async () => { await api('/api/auth/logout', { method: 'POST' }); state.me = undefined; state.dirty = false; render(); } }],
  { align: 'start' });
  const panel = m.querySelector('.menu-panel');
  panel.prepend(h('div', { class: 'menu-theme' }, h('span', { class: 'menu-caption' }, 'Theme'), themeSwitch()), h('div', { class: 'menu-sep', role: 'separator' }));
  return h('div', { class: 'account' }, m);
}

/** On narrow screens the navigation becomes a drawer behind a menu button. */
function topbar(nav) {
  const toggle = h('button', { class: 'btn icon-btn ghost', type: 'button', 'aria-label': 'Open navigation', 'aria-expanded': 'false', onclick: () => {
    const open = !nav.classList.contains('open');
    nav.classList.toggle('open', open);
    toggle.setAttribute('aria-expanded', String(open));
    scrim.hidden = !open;
  } }, icon('menu'));
  const scrim = h('div', { class: 'scrim', hidden: true, onclick: () => toggle.click() });
  return h('div', { class: 'topbar' }, toggle, h('a', { class: 'brand', href: '#/' }, logo(24), h('span', {}, 'Switchboard')), scrim);
}

// ---------------------------------------------------------------- sign-in

function loginView() {
  const error = h('div', { class: 'form-error', role: 'alert' });
  const form = h('form', {
    class: 'login-card',
    onsubmit: async (e) => {
      e.preventDefault();
      const data = Object.fromEntries(new FormData(form));
      try {
        state.me = await api('/api/auth/login', { method: 'POST', body: JSON.stringify(data) });
        // the demo's #/login page has done its job; anywhere else stay on the page that asked for a sign-in
        if (route().parts[0] === 'login') go('#/'); else render();
      } catch (err) { error.textContent = err.status === 429 ? 'Too many attempts. Wait a minute and try again.' : err.message; }
    },
  },
  h('div', { class: 'login-brand' }, logo(36), h('h1', {}, 'Switchboard')),
  h('p', { class: 'lede' }, 'Sign in to manage the interfaces on this engine.'),
  h('label', { class: 'field' }, h('span', { class: 'label' }, 'Username'), h('input', { type: 'text', name: 'username', autocomplete: 'username', required: true, autofocus: true })),
  h('label', { class: 'field' }, h('span', { class: 'label' }, 'Password'), h('input', { type: 'password', name: 'password', autocomplete: 'current-password', required: true })),
  error,
  h('button', { class: 'btn primary block', type: 'submit' }, 'Sign in'));
  // after the single sign-on button, if there is one
  signInOptions(form, error).finally(() => { if (state.me?.demo) form.append(h('a', { href: '#/', class: 'back' }, 'Back to the demo')); });
  return h('div', { class: 'login' }, h('div', { class: 'login-theme' }, themeSwitch()), form);
}

// ---------------------------------------------------------------- events

async function eventsView(main) {
  main.append(pageHead('Events', 'Deployments, starts and stops, configuration errors and operator actions.'));
  await eventsList(main, null);
}

render();
