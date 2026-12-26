// Feedy web app: three areas like the Windows version (feeds, article list,
// article), with tabs at the bottom. No framework, DOM built with h().
import { h, field, setFieldError, announce, clearAnnouncement, dialog } from './dom.js';
import { get, post, put, del, api, ApiError } from './api.js';
import { t, tn, loadLang, lang, fmtDate, isoDate } from './i18n.js';
import * as notify from './notify.js';

const main = document.getElementById('main');
const tabbar = document.getElementById('tabbar');
const statusEl = document.getElementById('status');

// Cleaned article HTML is the only HTML that ever enters the page as markup. The server cleans
// it by allowlist; the CSP forbids inline scripts; and with Trusted Types only this policy may
// hand HTML (and the address of the service worker) to the browser.
const policy = window.trustedTypes
  ? window.trustedTypes.createPolicy('feedy-article', {
    createHTML: (s) => s,
    createScriptURL: (u) => { if (u !== 'sw.js') throw new TypeError('unexpected script'); return u; },
  })
  : { createHTML: (s) => s, createScriptURL: (u) => u };

const store = {
  get filter() { return localStorage.getItem('feedy-filter') || 'all'; },
  set filter(v) { localStorage.setItem('feedy-filter', v); },
};

let state = { auth: false, setup: false, limited: false, redis: null, version: '' };
let feedNames = {};       // base id -> name
let listCtx = null;       // the last article list: { route, items } for previous / next
let focusAfter = null;    // id of the article to focus after returning to a list

const errText = (e) => t(e instanceof ApiError ? e.message : 'err.internal');

function setStatus(text, speak = true) {
  statusEl.textContent = text;
  if (speak) announce(text);
}

async function guard(fn) {
  try { return await fn(); } catch (e) {
    if (e instanceof ApiError && e.status === 401) { state.auth = false; route(); return undefined; }
    setStatus(errText(e));
    return undefined;
  }
}

function page(title, ...children) {
  document.title = title + ' – Feedy';
  const h1 = h('h1', { tabindex: '-1' }, title);
  main.replaceChildren(h1, ...children.flat(Infinity).filter(Boolean));
  return h1;
}

/** After a page change the heading gets the focus, so screen readers start there. */
function focusHeading(h1) { h1.focus({ preventScroll: false }); window.scrollTo(0, 0); }

const btn = (label, onclick, cls = '') => h('button', { type: 'button', class: 'btn ' + cls, onclick }, label);

// ------------------------------------------------------------ tabs

function tabs(current) {
  const items = [['#/', 'tab.feeds', '📰', 'feeds'], ['#/marked', 'tab.marked', '🔖', 'marked'],
    ['#/archive', 'tab.archive', '🗄️', 'archive'], ['#/settings', 'tab.settings', '⚙️', 'settings']];
  tabbar.hidden = false;
  document.documentElement.classList.add('appview');
  tabbar.replaceChildren(h('ul', {}, items.map(([href, key, icon, id]) =>
    h('li', {}, h('a', { href, 'aria-current': id === current ? 'page' : null },
      h('span', { class: 'tab-icon', 'aria-hidden': 'true' }, icon), t(key))))));
}

function noTabs() { tabbar.hidden = true; document.documentElement.classList.remove('appview'); }

// ------------------------------------------------------------ setup and login

function viewSetup() {
  noTabs();
  const code = h('input', { type: 'text', autocomplete: 'one-time-code', autocapitalize: 'none', spellcheck: false });
  const pw = h('input', { type: 'password', autocomplete: 'new-password', minlength: 10 });
  const pw2 = h('input', { type: 'password', autocomplete: 'new-password', minlength: 10 });
  const form = h('form', { class: 'card', novalidate: true, onsubmit: async (e) => {
    e.preventDefault();
    [code, pw, pw2].forEach(i => setFieldError(i, ''));
    if (pw.value.length < 10) { setFieldError(pw, t('err.password')); pw.focus(); return; }
    if (pw.value !== pw2.value) { setFieldError(pw2, t('setup.mismatch')); pw2.focus(); return; }
    try {
      await post('/setup', { code: code.value, password: pw.value });
      await boot();
    } catch (err) {
      const target = err.code === 'bad_code' ? code : pw;
      setFieldError(target, errText(err)); target.focus();
    }
  } },
  field(t('setup.code'), code, { help: t('setup.codeHelp'), required: true }),
  field(t('setup.password'), pw, { help: t('setup.passwordHelp'), required: true }),
  field(t('setup.password2'), pw2, { required: true }),
  h('div', { class: 'actions' }, h('button', { type: 'submit', class: 'btn primary' }, t('setup.save'))));
  focusHeading(page(t('setup.title'), h('p', {}, t('setup.intro')), form));
}

function viewLogin() {
  noTabs();
  const pw = h('input', { type: 'password', autocomplete: 'current-password' });
  const form = h('form', { class: 'card', novalidate: true, onsubmit: async (e) => {
    e.preventDefault();
    setFieldError(pw, '');
    try { await post('/login', { password: pw.value }); await boot(); } catch (err) { setFieldError(pw, errText(err)); pw.focus(); }
  } },
  field(t('login.password'), pw, { help: t('login.help'), required: true }),
  h('div', { class: 'actions' }, h('button', { type: 'submit', class: 'btn primary' }, t('login.submit'))));
  focusHeading(page(t('login.title'), h('img', { class: 'login-logo', src: 'icons/logo.svg', alt: '' }), form));
}

// ------------------------------------------------------------ feeds

const counts = (c) => (c && c.total ? t('feeds.counts', { unread: c.unread, total: c.total }) : t('feeds.empty'));

function redisNotice() {
  if (!state.redis || state.redis.ok) return null;
  return h('div', { class: 'card warn' },
    h('p', {}, state.redis.configured ? t('redis.down') + (state.redis.error ? ' (' + state.redis.error + ')' : '') : t('redis.missing')),
    h('p', {}, h('a', { href: '#/settings' }, t('redis.toSettings'))));
}

async function viewFeeds() {
  tabs('feeds');
  if (state.redis && !state.redis.ok) { focusHeading(page(t('tab.feeds'), redisNotice())); return; }
  const data = await guard(() => get('/feeds'));
  if (!data) return;
  feedNames = { ALL: t('feeds.all') };
  data.feeds.forEach(f => { feedNames[f.id] = f.name; });
  const rows = [h('li', {}, h('a', { class: 'row-link', href: '#/f/ALL' }, h('span', { class: 'row-title' }, t('feeds.all')), h('span', { class: 'row-meta' }, counts(data.all))))];
  for (const f of data.feeds) {
    const edit = h('button', { type: 'button', class: 'btn small', 'aria-label': t('feeds.editOf', { name: f.name }), onclick: () => feedDialog(f) }, t('feeds.edit'));
    rows.push(h('li', {},
      f.sub ? h('span', { class: 'row-link' }, h('span', { class: 'row-title' }, f.name), h('span', { class: 'row-meta' }, t('feeds.sub', { base: f.id.split('.')[0] })))
        : h('a', { class: 'row-link', href: '#/f/' + encodeURIComponent(f.id) }, h('span', { class: 'row-title' }, f.name),
          h('span', { class: 'row-meta' }, counts(f) + (f.notify ? ' · ' + t('feeds.notifyOn') : ''))),
      edit));
  }
  const h1 = page(t('tab.feeds'),
    h('div', { class: 'toolbar' }, btn(t('feeds.add'), () => feedDialog(null), 'primary'), btn(t('sync.now'), syncNow)),
    data.feeds.length ? null : h('p', {}, t('feeds.none')),
    h('ul', { class: 'rows', 'aria-label': t('tab.feeds') }, rows));
  focusHeading(h1);
}

async function syncNow() {
  setStatus(t('sync.running'));
  const r = await guard(() => post('/sync'));
  if (!r) return;
  let msg = r.redisDown ? t('err.redis') : (r.new ? tn('sync.new', r.new) : t('sync.none'));
  if (r.failed) msg += ' ' + tn('sync.failed', r.failed);
  await route(false);
  setStatus(msg);
}

function feedDialog(f) {
  const isNew = !f;
  const name = h('input', { type: 'text', value: f ? f.name : '', maxlength: 120 });
  const url = h('input', { type: 'url', value: f ? f.url : '', inputmode: 'url', autocapitalize: 'none', spellcheck: false });
  const id = h('input', { type: 'text', value: f ? f.id : '', autocapitalize: 'none', spellcheck: false, readOnly: !isNew });
  const notif = h('input', { type: 'checkbox', checked: f ? f.notify : false });
  let dlg;
  const save = async () => {
    [name, url, id].forEach(i => setFieldError(i, ''));
    const body = { name: name.value.trim(), url: url.value.trim(), notify: notif.checked };
    try {
      if (isNew) await post('/feeds', { ...body, id: id.value.trim() }); else await put('/feeds/' + encodeURIComponent(f.id), body);
      dlg.close();
      await route(false);
      setStatus(t(isNew ? 'feeds.added' : 'feeds.saved'));
    } catch (e) {
      const target = e.code === 'bad_url' ? url : (e.code === 'bad_id' || e.code === 'id_taken' ? id : name);
      setFieldError(target, errText(e)); target.focus();
    }
  };
  const remove = () => {
    const purge = h('input', { type: 'checkbox' });
    let confirmDlg;
    confirmDlg = dialog(t('feeds.deleteTitle', { name: f.name }), [h('p', {}, t('feeds.deleteText')), field(t('feeds.purge'), purge)], [
      btn(t('cancel'), () => confirmDlg.close()),
      btn(t('feeds.delete'), async () => {
        const ok = await guard(() => del('/feeds/' + encodeURIComponent(f.id) + (purge.checked ? '?purge=1' : '')));
        confirmDlg.close();
        if (ok) { dlg.close(); await route(false); setStatus(t('feeds.deleted')); }
      }, 'danger')]);
  };
  dlg = dialog(isNew ? t('feeds.add') : t('feeds.editOf', { name: f.name }),
    h('form', { novalidate: true, onsubmit: (e) => { e.preventDefault(); save(); } },
      field(t('feeds.name'), name, { required: true }),
      field(t('feeds.url'), url, { required: true, help: t('feeds.urlHelp') }),
      field(t('feeds.id'), id, { help: t(isNew ? 'feeds.idHelp' : 'feeds.idFixed') }),
      field(t('feeds.notify'), notif, { help: t('feeds.notifyHelp') }),
      h('button', { type: 'submit', hidden: true })),
    [btn(t('cancel'), () => dlg.close()), isNew ? null : btn(t('feeds.delete'), remove, 'danger'), btn(t('save'), save, 'primary')]);
  name.focus();
}

// ------------------------------------------------------------ article list

const viewOf = (r) => (r === 'marked' ? 'marked' : (r === 'archive' ? 'archived' : 'default'));

async function viewList(routeName, feedId) {
  tabs(routeName === 'feed' ? 'feeds' : routeName);
  if (state.redis && !state.redis.ok) { focusHeading(page(t('tab.' + (routeName === 'feed' ? 'feeds' : routeName)), redisNotice())); return; }
  const view = viewOf(routeName);
  const feed = routeName === 'feed' ? feedId : 'ALL';
  if (!feedNames.ALL) {
    const fd = await guard(() => get('/feeds'));
    if (!fd) return;
    feedNames = { ALL: t('feeds.all') };
    fd.feeds.forEach(f => { feedNames[f.id] = f.name; });
  }
  const title = routeName === 'feed' ? (feedNames[feed] || feed) : t('tab.' + routeName);
  let query = '';
  let items = [];
  let total = 0;
  const list = h('ul', { class: 'rows articles' });
  const count = h('p', { class: 'muted', id: 'list-count' });
  const more = btn(t('list.more'), () => load(true));
  const undoBtn = btn(t('list.undo'), undo);
  const search = h('input', { type: 'search', id: 'search', autocomplete: 'off', enterkeyhint: 'search' });
  const filter = h('select', { id: 'filter', onchange: () => { store.filter = filter.value; load(false, true); } },
    ['all', 'unread', 'read'].map(v => h('option', { value: v, selected: store.filter === v }, t('filter.' + v))));

  const prefix = (a) => (a.deleted ? t('list.deletedPrefix') + ' ' : '') + (a.read && store.filter === 'all' ? t('list.readPrefix') + ' ' : '');

  function row(a) {
    const link = h('a', { class: 'row-link' + (a.read ? ' is-read' : ''), href: '#/a/' + encodeURIComponent(a.id), dataset: { id: a.id },
      'aria-keyshortcuts': 'Delete', onkeydown: (e) => { if (e.key === 'Delete' && !e.ctrlKey && !e.altKey && !e.metaKey) { e.preventDefault(); act(a, 'delete'); } } },
    h('span', { class: 'row-title' }, prefix(a) + a.title),
    h('span', { class: 'row-meta' }, (feed === 'ALL' && feedNames[a.feedId.split('.')[0]] ? feedNames[a.feedId.split('.')[0]] + ' · ' : ''), h('time', { datetime: isoDate(a.date) }, fmtDate(a.date))));
    return h('li', { dataset: { id: a.id } }, link,
      h('button', { type: 'button', class: 'btn small', 'aria-haspopup': 'dialog', 'aria-label': t('list.actionsOf', { title: a.title }), onclick: () => actions(a) }, t('list.actions')));
  }

  function render() {
    list.replaceChildren(...items.map(row));
    list.setAttribute('aria-label', title);
    count.textContent = total ? tn('list.count', total) + (store.filter !== 'all' ? ', ' + t('filter.' + store.filter) : '') : t('list.empty');
    more.hidden = items.length >= total;
    listCtx = { route: location.hash, items };
  }

  async function load(append = false, speak = false) {
    const p = new URLSearchParams({ feed, view, filter: store.filter, q: query, offset: append ? items.length : 0, limit: 200 });
    const data = await guard(() => get('/articles?' + p));
    if (!data) return;
    items = append ? items.concat(data.items) : data.items;
    total = data.total;
    undoBtn.hidden = !data.canUndo;
    render();
    if (speak) setStatus(count.textContent);
  }

  /** Removes a row and moves the focus to the next (older) article, as in the Windows version. */
  function removeRow(a) {
    const i = items.findIndex(x => x.id === a.id);
    if (i < 0) return;
    items.splice(i, 1);
    total--;
    render();
    const next = items[Math.min(i, items.length - 1)];
    const el = next && list.querySelector(`a[data-id="${CSS.escape(next.id)}"]`);
    if (el) el.focus(); else main.querySelector('h1').focus();
  }

  async function act(a, what) {
    if (what === 'delete') {
      if (!await guard(() => post('/articles/delete', { ids: [a.id] }))) return;
      removeRow(a); undoBtn.hidden = false; setStatus(t('list.deleted'));
      return;
    }
    const r = await guard(() => post('/articles/flag', { ids: [a.id], flag: what }));
    if (!r) return;
    a[what] = !a[what];
    const stays = what === 'read' ? (store.filter === 'all') : (view === 'default' ? !a.archived && !a.marked : (view === 'marked' ? a.marked : a.archived));
    const msg = t(`list.${what}.${a[what] ? 'on' : 'off'}`);
    if (stays) { render(); const el = list.querySelector(`a[data-id="${CSS.escape(a.id)}"]`); if (el) el.focus(); } else removeRow(a);
    setStatus(msg);
  }

  function actions(a) {
    let dlg;
    const go = (what) => async () => { dlg.close(); await act(a, what); };
    dlg = dialog(a.title, h('p', { class: 'muted' }, fmtDate(a.date)), [
      btn(t(a.marked ? 'act.unmark' : 'act.mark'), go('marked')),
      btn(t(a.archived ? 'act.unarchive' : 'act.archive'), go('archived')),
      btn(t(a.read ? 'act.unread' : 'act.read'), go('read')),
      btn(t('act.delete'), go('delete'), 'danger'),
      btn(t('close'), () => dlg.close())]);
  }

  async function undo() {
    const r = await guard(() => post('/articles/undo'));
    if (!r) return;
    await load();
    setStatus(r.restored.length ? tn('list.restored', r.restored.length) : t('list.nothingToUndo'));
  }

  async function markAll() {
    const ids = items.filter(a => !a.read).map(a => a.id);
    if (!ids.length) { setStatus(t('list.noUnread')); return; }
    const r = await guard(() => post('/articles/flag', { ids, flag: 'read', value: true }));
    if (!r) return;
    await load();
    setStatus(tn('list.markedRead', r.changed));
  }

  let timer;
  search.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => { query = search.value.trim(); load(false, true); }, 300); });

  const h1 = page(title,
    h('div', { class: 'toolbar' },
      routeName === 'feed' ? h('a', { class: 'btn', href: '#/' }, t('back.feeds')) : null,
      btn(t('sync.now'), syncNow), btn(t('list.markAll'), markAll), undoBtn),
    h('div', { class: 'filters' },
      h('div', { class: 'field' }, h('label', { for: 'search' }, t('list.search')), search),
      h('div', { class: 'field' }, h('label', { for: 'filter' }, t('filter.label')), filter)),
    count, list, h('div', { class: 'actions' }, more));
  await load();
  const back = focusAfter && list.querySelector(`a[data-id="${CSS.escape(focusAfter.id)}"]`);
  const fallback = focusAfter && !back && items.length ? list.querySelectorAll('a.row-link')[Math.min(focusAfter.index, items.length - 1)] : null;
  focusAfter = null;
  if (back || fallback) (back || fallback).focus(); else focusHeading(h1);
}

// ------------------------------------------------------------ article

async function viewArticle(id) {
  const ctx = listCtx;
  const backHref = ctx ? ctx.route : '#/';
  tabs(backHref.startsWith('#/marked') ? 'marked' : (backHref.startsWith('#/archive') ? 'archive' : 'feeds'));
  setStatus(t('article.loading'), false);
  const data = await guard(() => get('/articles/' + encodeURIComponent(id)));
  if (!data) { if (!main.querySelector('h1')) location.hash = backHref; return; }
  const a = data.article;
  const index = ctx ? ctx.items.findIndex(x => x.id === id) : -1;
  const prev = index > 0 ? ctx.items[index - 1] : null;
  const next = index >= 0 && index < ctx.items.length - 1 ? ctx.items[index + 1] : null;
  if (!a.read) {
    post('/articles/flag', { ids: [id], flag: 'read', value: true }).catch(() => {});
    if (index >= 0) ctx.items[index].read = true;
  }
  const leave = () => { focusAfter = { id, index: Math.max(index, 0) }; location.hash = backHref; };
  const flag = async (what) => {
    const r = await guard(() => post('/articles/flag', { ids: [id], flag: what }));
    if (!r) return;
    a[what] = !a[what];
    setStatus(t(`list.${what}.${a[what] ? 'on' : 'off'}`));
    toolbar();
  };
  const remove = async () => {
    if (!await guard(() => post('/articles/delete', { ids: [id] }))) return;
    setStatus(t('list.deleted'));
    if (index >= 0) ctx.items.splice(index, 1);
    focusAfter = { id: next ? next.id : '', index: Math.max(index, 0) };
    location.hash = backHref;
  };
  const bar = h('div', { class: 'toolbar', role: 'group', 'aria-label': t('article.nav') });
  const more = h('div', { class: 'toolbar', role: 'group', 'aria-label': t('article.tools') });
  function toolbar() {
    // above the text only what is needed to move on; the actions for the article follow after the text
    bar.replaceChildren(...[
      btn(t('back.list'), leave),
      prev ? h('a', { class: 'btn', href: '#/a/' + encodeURIComponent(prev.id) }, t('article.prev')) : null,
      next ? h('a', { class: 'btn', href: '#/a/' + encodeURIComponent(next.id) }, t('article.next')) : null,
      a.link ? h('a', { class: 'btn', href: a.link, target: '_blank', rel: 'noopener noreferrer' }, t('article.original')) : null,
    ].filter(Boolean));
    more.replaceChildren(
      btn(t(a.marked ? 'act.unmark' : 'act.mark'), () => flag('marked')),
      btn(t(a.archived ? 'act.unarchive' : 'act.archive'), () => flag('archived')),
      btn(t('act.unread'), async () => { await guard(() => post('/articles/flag', { ids: [id], flag: 'read', value: false })); if (index >= 0) ctx.items[index].read = false; setStatus(t('list.read.off')); }),
      btn(t('act.delete'), remove, 'danger'),
      btn(t('back.list'), leave),
      next ? h('a', { class: 'btn', href: '#/a/' + encodeURIComponent(next.id) }, t('article.next')) : null);
  }
  toolbar();
  const content = h('div', { class: 'article-body' });
  // the cleaned HTML of the server; see the policy at the top of this file
  content.innerHTML = policy.createHTML(data.body.html || '');
  if (!data.body.html) content.append(h('p', {}, t('note.empty')));
  const feedName = feedNames[a.feedId.split('.')[0]];
  const h1 = page(a.title,
    h('p', { class: 'muted' }, feedName ? feedName + ' · ' : '', h('time', { datetime: isoDate(a.date) }, fmtDate(a.date)),
      index >= 0 ? ' · ' + t('article.position', { n: index + 1, total: ctx.items.length }) : ''),
    bar,
    data.body.note && data.body.note !== 'note.empty' ? h('p', { class: 'card warn' }, t(data.body.note) + (data.body.detail ? ' (' + data.body.detail + ')' : '')) : null,
    h('article', { 'aria-label': a.title }, content),
    more);
  setStatus('', false);
  focusHeading(h1);
  articleKeys = { leave };
}

let articleKeys = null;
document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape' && articleKeys && !document.querySelector('dialog[open]') && location.hash.startsWith('#/a/')) { e.preventDefault(); articleKeys.leave(); }
});

// ------------------------------------------------------------ settings

async function viewSettings() {
  tabs('settings');
  const s = await guard(() => get('/settings'));
  if (!s) return;
  const sections = [];

  // --- notifications
  const pushBox = h('div', {});
  async function renderPush() {
    const nodes = [];
    if (!notify.supported()) {
      nodes.push(h('p', {}, t(notify.needsInstall() ? 'push.install' : 'push.unsupported')));
    } else if (notify.blocked()) {
      nodes.push(h('p', {}, t('push.blocked')));
    } else {
      let st = null;
      try { st = await notify.status(); } catch { /* shown as off */ }
      const on = !!(st && st.this);
      nodes.push(h('p', {}, t(on ? 'push.on' : 'push.off')),
        h('div', { class: 'toolbar' },
          btn(t(on ? 'push.disable' : 'push.enable'), async () => {
            try { if (on) await notify.disable(); else await notify.enable(); setStatus(t(on ? 'push.disabled' : 'push.enabled')); } catch (e) { setStatus(t(e.message === 'denied' ? 'push.blocked' : 'err.push')); }
            renderPush();
          }, on ? '' : 'primary'),
          on ? btn(t('push.test'), async () => { const r = await guard(() => post('/push/test')); if (r) setStatus(tn('push.sent', r.sent)); }) : null));
    }
    const fd = state.redis && state.redis.ok ? await guard(() => get('/feeds')) : null;
    if (fd && fd.feeds.length) {
      nodes.push(h('fieldset', {}, h('legend', {}, t('push.perFeed')), fd.feeds.map(f => {
        const cb = h('input', { type: 'checkbox', checked: f.notify, onchange: async () => {
          const ok = await guard(() => put('/feeds/' + encodeURIComponent(f.id), { name: f.name, url: f.url, notify: cb.checked }));
          if (ok) { f.notify = cb.checked; setStatus(t(cb.checked ? 'push.feedOn' : 'push.feedOff', { name: f.name })); } else cb.checked = f.notify;
        } });
        return field(f.name, cb);
      })));
    }
    pushBox.replaceChildren(...nodes.filter(Boolean));
  }
  sections.push(h('section', { class: 'card' }, h('h2', {}, t('push.title')), h('p', { class: 'muted' }, t('push.intro', { n: s.devices })), pushBox));

  // With a login by API key, the key list, the Redis connection and the password are not available.
  const ownerOnly = (title) => h('section', { class: 'card' }, h('h2', {}, title), h('p', {}, t('limited.note')));

  // --- redis
  const host = h('input', { type: 'text', value: s.redis.host || '', autocapitalize: 'none', spellcheck: false });
  const port = h('input', { type: 'number', value: s.redis.port || 6379, min: 1, max: 65535, inputmode: 'numeric' });
  const rpw = h('input', { type: 'password', autocomplete: 'off', placeholder: s.redis.hasPassword ? t('redis.pwKeep') : '' });
  const rstate = h('p', { role: 'status' }, s.redis.state.ok ? t('redis.ok') : (s.redis.state.configured ? t('redis.down') + (s.redis.state.error ? ' (' + s.redis.state.error + ')' : '') : t('redis.missing')));
  sections.push(state.limited ? ownerOnly(t('redis.title')) : h('section', { class: 'card' }, h('h2', {}, t('redis.title')), h('p', { class: 'muted' }, t('redis.intro')),
    h('form', { novalidate: true, onsubmit: async (e) => {
      e.preventDefault();
      const body = { host: host.value.trim(), port: Number(port.value) };
      if (rpw.value !== '' || !s.redis.hasPassword) body.password = rpw.value;
      try {
        const r = await put('/settings/redis', body);
        state.redis = r; feedNames = {};
        const msg = r.ok ? t('redis.ok') : t('redis.down') + (r.error ? ' (' + r.error + ')' : '');
        rstate.textContent = msg; setStatus(msg);
      } catch (err) { setFieldError(host, errText(err)); host.focus(); }
    } },
    field(t('redis.host'), host, { required: true }), field(t('redis.port'), port, { required: true }),
    field(t('redis.password'), rpw, { help: t('redis.passwordHelp') }),
    h('div', { class: 'actions' }, h('button', { type: 'submit', class: 'btn primary' }, t('redis.save')))), rstate));

  // --- display and sync
  const images = h('input', { type: 'checkbox', checked: s.images });
  const minutes = h('input', { type: 'number', value: s.syncMinutes, min: 1, max: 1440, inputmode: 'numeric' });
  const langSel = h('select', {}, [['de', 'Deutsch'], ['en', 'English']].map(([v, n]) => h('option', { value: v, selected: lang === v }, n)));
  sections.push(h('section', { class: 'card' }, h('h2', {}, t('app.title')),
    h('form', { novalidate: true, onsubmit: async (e) => {
      e.preventDefault();
      const ok = await guard(() => put('/settings/app', { images: images.checked, syncMinutes: Number(minutes.value) }));
      if (!ok) return;
      if (langSel.value !== lang) { localStorage.setItem('feedy-lang', langSel.value); await loadLang(langSel.value); await route(false); }
      setStatus(t('saved'));
    } },
    field(t('app.images'), images, { help: t('app.imagesHelp') }),
    field(t('app.minutes'), minutes), field(t('app.lang'), langSel),
    h('div', { class: 'actions' }, h('button', { type: 'submit', class: 'btn primary' }, t('save'))))));

  // --- data: OPML and configuration
  const pick = (accept, onText) => {
    const input = h('input', { type: 'file', accept, class: 'sr-only', tabindex: '-1', 'aria-hidden': 'true', onchange: async () => {
      const file = input.files[0];
      input.remove();
      if (file && file.size <= 2 * 1024 * 1024) onText(await file.text()); else if (file) setStatus(t('err.tooLarge'));
    } });
    document.body.append(input);
    input.click();
  };
  const imported = (r) => setStatus(t('data.imported', { added: r.added, existing: r.existing, invalid: r.invalid }));
  sections.push(h('section', { class: 'card' }, h('h2', {}, t('data.title')), h('p', { class: 'muted' }, t('data.intro')),
    h('div', { class: 'toolbar' },
      h('a', { class: 'btn', href: 'api/v1/config', download: 'config.json' }, t('data.configExport')),
      btn(t('data.configImport'), () => pick('.json,application/json', async (text) => { const r = await guard(() => api('POST', '/config', text)); if (r) imported(r); })),
      h('a', { class: 'btn', href: 'api/v1/opml', download: 'feedy-feeds.opml' }, t('data.opmlExport')),
      btn(t('data.opmlImport'), () => pick('.opml,.xml,text/xml', async (text) => { const r = await guard(() => api('POST', '/opml', text)); if (r) imported(r); })))));

  // --- API keys
  const keyList = h('ul', { class: 'rows' });
  const renderKeys = (keys) => keyList.replaceChildren(...(keys.length ? keys.map(k => h('li', {},
    h('span', { class: 'row-link' }, h('span', { class: 'row-title' }, k.name), h('span', { class: 'row-meta' }, t('keys.created', { date: fmtDate(k.created) }) + (k.lastUsed ? ' · ' + t('keys.used', { date: fmtDate(k.lastUsed) }) : ''))),
    h('button', { type: 'button', class: 'btn small danger', 'aria-label': t('keys.revokeOf', { name: k.name }), onclick: async () => {
      if (!await guard(() => del('/keys/' + encodeURIComponent(k.id)))) return;
      const fresh = await guard(() => get('/settings')); if (fresh) renderKeys(fresh.keys);
      setStatus(t('keys.revoked'));
    } }, t('keys.revoke')))) : [h('li', {}, h('span', { class: 'row-link muted' }, t('keys.none')))]));
  renderKeys(s.keys);
  const keyName = h('input', { type: 'text', maxlength: 60 });
  sections.push(state.limited ? ownerOnly(t('keys.title')) : h('section', { class: 'card' }, h('h2', {}, t('keys.title')), h('p', { class: 'muted' }, t('keys.intro')), keyList,
    h('form', { novalidate: true, onsubmit: async (e) => {
      e.preventDefault();
      setFieldError(keyName, '');
      try {
        const r = await post('/keys', { name: keyName.value.trim() });
        keyName.value = '';
        const out = h('input', { type: 'text', readOnly: true, value: r.key, class: 'mono', onfocus: (ev) => ev.target.select() });
        let dlg;
        dlg = dialog(t('keys.newTitle'), [h('p', {}, t('keys.once')), field(t('keys.key'), out)], [
          btn(t('keys.copy'), async () => { try { await navigator.clipboard.writeText(r.key); setStatus(t('keys.copied')); } catch { out.focus(); } }, 'primary'),
          btn(t('close'), () => dlg.close())]);
        out.focus();
        const fresh = await guard(() => get('/settings')); if (fresh) renderKeys(fresh.keys);
      } catch (err) { setFieldError(keyName, errText(err)); keyName.focus(); }
    } }, field(t('keys.name'), keyName, { help: t('keys.nameHelp'), required: true }),
    h('div', { class: 'actions' }, h('button', { type: 'submit', class: 'btn' }, t('keys.create'))))));

  // --- password, logout
  const oldPw = h('input', { type: 'password', autocomplete: 'current-password' });
  const newPw = h('input', { type: 'password', autocomplete: 'new-password', minlength: 10 });
  sections.push(h('section', { class: 'card' }, h('h2', {}, t('pw.title')),
    state.limited ? h('p', {}, t('limited.note')) : h('form', { novalidate: true, onsubmit: async (e) => {
      e.preventDefault();
      [oldPw, newPw].forEach(i => setFieldError(i, ''));
      try { await post('/password', { old: oldPw.value, new: newPw.value }); oldPw.value = newPw.value = ''; setStatus(t('pw.changed')); } catch (err) {
        const target = err.code === 'weak_password' ? newPw : oldPw; setFieldError(target, errText(err)); target.focus();
      }
    } }, field(t('pw.old'), oldPw, { required: true }), field(t('pw.new'), newPw, { required: true, help: t('setup.passwordHelp') }),
    h('div', { class: 'actions' }, h('button', { type: 'submit', class: 'btn' }, t('pw.change')))),
    h('div', { class: 'toolbar' }, btn(t('logout'), async () => { await post('/logout').catch(() => {}); state.auth = false; route(); }))));

  sections.push(h('p', { class: 'muted' }, t('version', { v: s.version }), ' · ', h('a', { href: 'https://github.com/mtsonline/feedy', target: '_blank', rel: 'noopener noreferrer' }, 'github.com/mtsonline/feedy')));
  focusHeading(page(t('tab.settings'), sections));
  renderPush();
}

// ------------------------------------------------------------ routing

async function route(announcePage = true) {
  articleKeys = null;
  if (announcePage) clearAnnouncement(1500);
  if (state.setup) return viewSetup();
  if (!state.auth) return viewLogin();
  const parts = location.hash.replace(/^#\/?/, '').split('/').map(decodeURIComponent);
  switch (parts[0]) {
    case '': return viewFeeds();
    case 'f': return viewList('feed', parts[1] || 'ALL');
    case 'marked': return viewList('marked');
    case 'archive': return viewList('archive');
    case 'a': return viewArticle(parts.slice(1).join('/'));
    case 'settings': return viewSettings();
    default: location.hash = '#/'; return undefined;
  }
}

async function boot() {
  try { state = await get('/state'); } catch (e) {
    page('Feedy', h('p', {}, errText(e)), btn(t('retry'), boot, 'primary'));
    return;
  }
  await route();
  if (state.auth) notify.heal().catch(() => {});
}

window.addEventListener('hashchange', () => route());
window.addEventListener('online', () => { document.getElementById('offline').hidden = true; });
window.addEventListener('offline', () => { const o = document.getElementById('offline'); o.textContent = t('offline'); o.hidden = false; });

if ('serviceWorker' in navigator) {
  navigator.serviceWorker.register(policy.createScriptURL('sw.js')).catch(() => {});
  // a tap on a notification opens its article in the running app
  navigator.serviceWorker.addEventListener('message', (e) => {
    if (e.data && e.data.type === 'open') { try { const u = new URL(e.data.url); if (u.origin === location.origin) location.hash = u.hash || '#/'; } catch { /* ignore */ } }
  });
}

await loadLang(localStorage.getItem('feedy-lang') || ((navigator.language || 'de').toLowerCase().startsWith('de') ? 'de' : 'en'));
await boot();
