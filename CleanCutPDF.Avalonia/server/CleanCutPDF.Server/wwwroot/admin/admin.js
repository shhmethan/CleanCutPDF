'use strict';
// Only shows things and passes clicks on. Whether something is allowed is decided on the server for every call.
// Everything people typed is put on the page as text (never as HTML).

const $ = id => document.getElementById(id);
let csrf = null;
let tab = 'requests';
let selected = null;
let loadNumber = 0;
const filter = { requests: 'Pending', feedback: 'New' };
const filters = { requests: ['Pending', 'Approved', 'Rejected', 'Revoked'], feedback: ['New', 'InProgress', 'Done'] };
const words = { InProgress: 'In progress' };

function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [name, value] of Object.entries(props)) {
    if (name === 'class') node.className = value;
    else if (name === 'onclick') node.addEventListener('click', value);
    else if (name in node) node[name] = value;
    else node.setAttribute(name, value);
  }
  node.append(...children.filter(child => child !== null && child !== undefined));
  return node;
}

async function api(path, body, background = false) {
  const options = body === undefined ? { headers: background ? { 'X-Background': '1' } : {} } : {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrf ?? '' },
    body: JSON.stringify(body)
  };
  const response = await fetch('/admin/api/' + path, { credentials: 'same-origin', ...options });
  const text = await response.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { /* Reported below. */ }
  if (!response.ok) {
    const error = new Error(data?.error ?? `The server answered ${response.status}.`);
    error.code = data?.code;
    if (error.code === 'signed_out') showSignIn();
    throw error;
  }
  return data;
}

function showSignIn() {
  csrf = null;
  if ($('dialog').open) $('dialog').close();
  $('list').replaceChildren();
  $('detail').replaceChildren();
  $('app').hidden = true;
  $('signin').hidden = false;
  $('password').focus();
}

function report(error) {
  $('notice').textContent = error?.message ?? '';
  $('notice').hidden = !error;
}

/** Runs a button's work once, with the button off meanwhile. */
function action(text, work, kind = '') {
  const button = el('button', { type: 'button', class: kind }, text);
  button.addEventListener('click', async () => {
    button.disabled = true;
    try { report(null); await work(); } catch (error) { report(error); } finally { button.disabled = false; }
  });
  return button;
}

const date = value => value ? new Date(value).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : '';
const badge = status => el('span', { class: 'badge ' + status }, words[status] ?? status);
const row = (label, value) => value ? [el('dt', {}, label), el('dd', {}, value)] : [];

// ───── Loading ─────

async function start() {
  try {
    csrf = (await api('session')).csrf;
  } catch (error) {
    if (error.code !== 'signed_out') { showSignIn(); $('signin-error').textContent = error.message; }
    return;
  }
  $('signin').hidden = true;
  $('app').hidden = false;
  await load();
}

async function load() {
  const number = ++loadNumber;
  report(null);
  for (const button of $('tabs').children) {
    if (button.dataset.tab === tab) button.setAttribute('aria-current', 'page'); else button.removeAttribute('aria-current');
  }
  $('filters').replaceChildren(...(filters[tab] ? [...filters[tab], ''] : []).map(value =>
    el('button', { type: 'button', 'aria-pressed': String(filter[tab] === value), onclick: () => { filter[tab] = value; selected = null; load(); } },
      value ? words[value] ?? value : 'All')));
  const table = !filters[tab];
  document.querySelector('.columns').classList.toggle('wide', table);
  $('detail').hidden = table;
  try {
    const query = new URLSearchParams();
    if (filter[tab]) query.set('status', filter[tab]);
    if ($('search').value.trim()) query.set('q', $('search').value.trim());
    const [session, items] = await Promise.all([api('session'), api(tab + (table ? '' : '?' + query))]);
    if (number !== loadNumber) return; // Something newer was chosen meanwhile.
    $('list-name').textContent = 'License list: ' + session.list;
    showCounts(session);
    ({ requests: showRequests, feedback: showFeedback, licenses: showLicenses, audit: showAudit })[tab](items);
  } catch (error) {
    if (number === loadNumber) { $('list').replaceChildren(); $('detail').replaceChildren(); report(error); }
  }
}

function showCounts(session) {
  for (const [id, count] of [['pending-count', session.pending], ['feedback-count', session.newFeedback]]) {
    $(id).textContent = count;
    $(id).hidden = !count;
  }
  const news = session.pending + session.newFeedback;
  document.title = (news ? `(${news}) ` : '') + 'CleanCutPDF Admin';
}

/** Looks for new arrivals. The list is only redrawn when nothing is open, so notes being typed are safe. */
async function lookForNews() {
  if (!csrf || $('dialog').open) return;
  try {
    const before = document.title;
    showCounts(await api('session', undefined, true));
    if (document.title !== before && !selected && filters[tab]) await load();
  } catch { /* Signed out, or the server was stopped. */ }
}

function showItems(items, describe, detail) {
  const current = items.find(item => item.id === selected);
  $('list').replaceChildren(...(items.length ? items.map(item => el('button', {
    type: 'button', class: 'item', 'aria-pressed': String(item.id === selected),
    onclick: () => { selected = item.id; showItems(items, describe, detail); }
  }, ...describe(item))) : [el('p', { class: 'muted' }, 'Nothing here.')]));
  $('detail').replaceChildren(current ? detail(current) : el('p', { class: 'muted' }, items.length ? 'Choose one from the list.' : ''));
}

// ───── Requests ─────

function showRequests(items) {
  showItems(items, r => [el('strong', {}, r.licensedTo ?? r.company), `${r.name} · ${date(r.createdUtc)} `, badge(r.status)], requestDetail);
}

function requestDetail(r) {
  const buttons = [];
  if (r.unfinished) buttons.push(action('Finish', async () => { await api(`requests/${r.id}/finish`, {}); await load(); }, 'primary'));
  else if (r.status === 'Pending') buttons.push(action('Approve…', () => approve(r), 'primary'), action('Reject…', () => reject(r), 'danger'));
  else if (r.status === 'Approved') buttons.push(action('Rename…', () => rename(r.keyHash, r.licensedTo)), action('Replace Key…', () => replaceKey(r.keyHash, r.licensedTo)), action('Revoke…', () => revoke(r.keyHash, r.licensedTo), 'danger'));

  return el('div', { class: 'card' },
    el('h2', {}, r.licensedTo ?? r.company), badge(r.status),
    r.unfinished ? el('p', { class: 'warning' }, 'An approval was cut off. Finish checks the license list to see whether the key was added.') : null,
    r.sameEmail.length ? el('p', { class: 'warning' }, 'Other requests from this email: ' + r.sameEmail.map(o => `${o.id} (${o.status})`).join(', ')) : null,
    el('dl', {},
      ...row('Request', r.id), ...row('Name', r.name), ...row('Email', r.email), ...row('Received', date(r.createdUtc)),
      ...row('App version', r.appVersion), ...row('Decided', date(r.decidedUtc)), ...(r.licensedTo && r.licensedTo !== r.company ? row('Asked for as', r.company) : []),
      ...(r.keyHash ? row('Expires', r.expires ?? 'Never') : []),
      ...(r.status === 'Approved' ? row('License key', keyBox(r.keyHash, r.keySaved)) : []),
      ...row('Key hash', r.keyHash ? el('code', {}, r.keyHash) : null),
      ...(r.status === 'Approved' ? row('Delivered', r.deliveredUtc ? date(r.deliveredUtc) : 'Not picked up by the app yet') : []),
      ...row('Message sent', r.messageToRequester)),
    r.note ? el('p', { class: 'message' }, r.note) : null,
    notes(r.adminNotes, text => api(`requests/${r.id}/notes`, { text })),
    el('div', { class: 'actions' }, ...buttons));
}

function notes(value, save) {
  const box = el('textarea', { value, maxLength: 4000, id: 'notes' });
  const button = action('Save Notes', async () => { await save(box.value); await load(); });
  return el('div', {}, el('label', { htmlFor: 'notes' }, 'Your notes (private)'), box, el('div', { class: 'actions' }, button));
}

async function approve(r) {
  const nextYear = new Date();
  nextYear.setFullYear(nextYear.getFullYear() + 1);
  const local = d => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
  const licensedTo = el('input', { id: 'to', value: r.company, maxLength: 100, required: true });
  const expires = el('input', { id: 'expires', type: 'date', value: local(nextYear), min: local(new Date()), required: true });
  const never = el('input', { type: 'checkbox' });
  never.addEventListener('change', () => { expires.disabled = never.checked; });
  const message = el('textarea', { id: 'message', maxLength: 1000 });
  let confirmDuplicate = false;
  await ask('Approve this request?', 'Approve', [
    el('p', { class: 'muted' }, 'A new key is generated and its hash goes into the license list. The name below is public there.'),
    el('label', { htmlFor: 'to' }, 'Licensed to'), licensedTo,
    el('label', { htmlFor: 'expires' }, 'Expires'), expires,
    el('label', { class: 'check' }, never, 'Never expires'),
    el('label', { htmlFor: 'message' }, 'Message to the requester (optional)'), message
  ], async fail => {
    try {
      const issued = await api(`requests/${r.id}/approve`, {
        expires: never.checked ? null : expires.value, neverExpires: never.checked, licensedTo: licensedTo.value, message: message.value, confirmDuplicate
      });
      return () => showKey(issued);
    } catch (error) {
      if (error.code === 'active_license') { confirmDuplicate = true; fail(error.message + ' Press Approve again to go ahead.'); return null; }
      throw error;
    }
  });
  await load();
}

async function reject(r) {
  const message = el('textarea', { id: 'message', maxLength: 1000 });
  await ask('Reject this request?', 'Reject', [el('label', { htmlFor: 'message' }, 'Message to the requester (optional)'), message],
    async () => { await api(`requests/${r.id}/reject`, { text: message.value }); return () => {}; });
  await load();
}

async function replaceKey(keyHash, company) {
  const moveApps = el('input', { type: 'checkbox', checked: true });
  await ask('Replace this key?', 'Replace Key', [
    el('p', {}, `“${company ?? 'Unknown'}” gets a new key, and the old one can no longer be entered anywhere. The name and end date stay the same.`),
    el('label', { class: 'check' }, moveApps, 'Apps that already use this license switch to the new key by themselves'),
    el('p', { class: 'muted' }, 'They switch at their next start, or within an hour while open (CleanCutPDF 2.0.1 or newer). Older versions lock until they are updated or the new key is entered. Untick this if someone who should not have the license is using it: then every computer needs the new key.')
  ], async () => { const issued = await api('licenses/replace', { keyHash, moveApps: moveApps.checked }); return () => showKey(issued); });
  await load();
}

async function rename(keyHash, company) {
  const name = el('input', { id: 'to', value: company ?? '', maxLength: 100, required: true });
  await ask('Change the name?', 'Save Name', [
    el('p', { class: 'muted' }, 'The key keeps working. This name is public in the license list, and the app shows it at its next start, or within an hour while open.'),
    el('label', { htmlFor: 'to' }, 'Licensed to'), name
  ], async () => { await api('licenses/rename', { keyHash, name: name.value }); return () => {}; });
  await load();
}

async function addKey(keyHash) {
  const key = el('input', { id: 'key', maxLength: 200, required: true, autocomplete: 'off', spellcheck: false });
  await ask('Add the key?', 'Save Key', [
    el('p', { class: 'muted' }, 'The server only has the hash of this older license. Enter its key once and it is saved, encrypted, so you can show and copy it here. It has to be the key of exactly this license.'),
    el('label', { htmlFor: 'key' }, 'License key'), key
  ], async () => { await api('licenses/add-key', { keyHash, key: key.value }); return () => {}; });
  await load();
}

/** The key stays on the server until Show or Copy is pressed. */
function keyBox(keyHash, saved) {
  if (!saved) return action('Add Key…', () => addKey(keyHash));
  const text = el('code', {}, '••••••••');
  const fetchKey = async () => (await api('licenses/show-key', { keyHash })).key;
  let shown = false;
  const show = action('Show', async () => {
    text.textContent = shown ? '••••••••' : await fetchKey();
    shown = !shown;
    show.textContent = shown ? 'Hide' : 'Show';
  });
  const copy = action('Copy', async () => {
    await navigator.clipboard.writeText(shown ? text.textContent : await fetchKey());
    copy.textContent = 'Copied';
    setTimeout(() => { copy.textContent = 'Copy'; }, 2000);
  });
  return el('div', { class: 'keybox' }, text, show, copy);
}

async function revoke(keyHash, company) {
  await ask('Revoke this license?', 'Revoke', [
    el('p', {}, `The license for “${company ?? 'unknown'}” is removed from the list. CleanCutPDF locks on those computers at their next start, or within an hour while open.`)
  ], async () => { await api('licenses/revoke', { keyHash }); return () => {}; });
  await load();
}

/** A dialog that stays open until the work succeeds or it is cancelled. */
function ask(title, confirmText, content, work) {
  return new Promise(resolve => {
    let then = null;
    const problem = el('p', { class: 'error', role: 'alert' });
    const confirm = el('button', { class: 'primary' }, confirmText);
    const cancel = el('button', { type: 'button', onclick: () => $('dialog').close() }, 'Cancel');
    $('dialog-form').replaceChildren(el('h2', {}, title), ...content, problem, el('div', { class: 'actions' }, confirm, cancel));
    $('dialog-form').onsubmit = async event => {
      event.preventDefault();
      if (confirm.disabled) return;
      confirm.disabled = cancel.disabled = true;
      problem.textContent = '';
      try {
        then = await work(text => { problem.textContent = text; });
        if (then) $('dialog').close();
      } catch (error) {
        problem.textContent = error.message;
      } finally {
        confirm.disabled = cancel.disabled = false;
      }
    };
    $('dialog').oncancel = event => { if (confirm.disabled) event.preventDefault(); };
    $('dialog').onclose = async () => {
      $('dialog-form').replaceChildren();
      if (then) await then();
      resolve();
    };
    $('dialog').showModal();
  });
}

function showKey(issued) {
  return new Promise(resolve => {
    let key = issued.key;
    const copy = el('button', { type: 'button', class: 'primary' }, 'Copy Key');
    copy.addEventListener('click', async () => {
      try { await navigator.clipboard.writeText(key); copy.textContent = 'Copied'; } catch { copy.textContent = 'Select the key and press Ctrl+C'; }
    });
    $('dialog-form').onsubmit = null;
    $('dialog').oncancel = null;
    $('dialog-form').replaceChildren(el('h2', {}, 'License key'),
      el('p', {}, 'The app that asked for it picks the key up by itself, so you only need to copy it if you want to send it yourself. You can show it again on the Licenses page.'),
      el('code', { class: 'key' }, key),
      el('p', { class: 'muted' }, 'It can take about five minutes until GitHub hands out the new list and the key works.'),
      el('div', { class: 'actions' }, copy, el('button', {}, 'Done')));
    $('dialog').onclose = () => { key = null; $('dialog-form').replaceChildren(); resolve(); };
    $('dialog').showModal();
  });
}

// ───── Feedback ─────

function showFeedback(items) {
  showItems(items, f => [
    el('strong', {}, f.message.split('\n')[0].slice(0, 90)),
    `${f.name || 'No name'} · ${f.kind} · ${date(f.createdUtc)}${f.attachments.length ? ` · ${f.attachments.length} file(s)` : ''} `, badge(f.status)
  ], feedbackDetail);
}

async function reply(f) {
  const text = el('textarea', { id: 'reply', maxLength: 4000, required: true });
  await ask(`Reply to ${f.name || 'this message'}`, 'Send Reply', [
    el('p', { class: 'muted' }, 'It appears in CleanCutPDF on the computer that sent the message, the next time the app looks while this server is on (at its start, and every 10 minutes while open).'),
    el('label', { htmlFor: 'reply' }, 'Your reply'), text
  ], async () => { await api(`feedback/${f.id}/reply`, { text: text.value }); return () => {}; });
  await load();
}

function feedbackDetail(f) {
  const change = status => action(status === 'Done' ? 'Mark Done' : status === 'New' ? 'Mark New' : 'Mark In Progress',
    async () => { await api('feedback/' + f.id, { status }); await load(); });
  return el('div', { class: 'card' },
    el('h2', {}, `${f.kind} from ${f.name || 'someone without a name'}`), badge(f.status),
    el('dl', {}, ...row('Received', date(f.createdUtc)), ...row('Email', f.email), ...row('App version', f.appVersion), ...row('ID', f.id)),
    el('p', { class: 'message' }, f.message),
    el('div', { class: 'attachments' }, ...f.attachments.map((a, index) => {
      const url = `/admin/api/feedback/${encodeURIComponent(f.id)}/attachments/${index}`;
      const link = el('a', { href: url, target: '_blank', rel: 'noopener', download: a.name }, `${a.name} (${Math.ceil(a.size / 1024)} KB)`);
      return el('div', {}, a.contentType.startsWith('image/') ? el('img', { src: url, alt: a.name, loading: 'lazy' }) : null, link);
    })),
    ...f.replies.map(r => el('div', { class: 'reply' },
      el('p', { class: 'message' }, r.text),
      el('p', { class: 'muted' }, `Your reply, ${date(r.sentUtc)} · ` + (r.deliveredUtc ? `reached their computer ${date(r.deliveredUtc)}` : 'not picked up by the app yet')))),
    f.canReply ? null : el('p', { class: 'muted' }, 'Sent with an older version of CleanCutPDF, which cannot receive replies.'),
    notes(f.adminNotes, text => api('feedback/' + f.id, { notes: text })),
    el('div', { class: 'actions' }, f.canReply ? action('Reply…', () => reply(f), 'primary') : null, ...filters.feedback.filter(s => s !== f.status).map(change),
      action('Copy Text', () => navigator.clipboard.writeText(f.message)),
      action('Delete…', async () => {
        await ask('Delete this feedback?', 'Delete', [el('p', {}, 'The message, its attachments, and your replies are deleted for good. A reply the app has not picked up yet will not arrive.')],
          async () => { await api(`feedback/${f.id}/delete`, {}); return () => {}; });
        await load();
      }, 'danger')));
}

// ───── Tables ─────

function table(headings, rows) {
  $('list').replaceChildren(rows.length ? el('div', { class: 'card scroll' }, el('table', {},
    el('thead', {}, el('tr', {}, ...headings.map(h => el('th', {}, h)))),
    el('tbody', {}, ...rows.map(cells => el('tr', {}, ...cells.map(c => el('td', {}, c ?? ''))))))) : el('p', { class: 'muted' }, 'Nothing here.'));
}

const found = (...values) => values.join(' ').toLowerCase().includes($('search').value.trim().toLowerCase());

function showLicenses(items) {
  table(['Licensed to', 'Expires', 'Key', 'Request', 'Hash', ''], items.filter(l => found(l.company, l.expires, l.keyHash, l.requestId)).map(l =>
    [l.company, l.expires ?? 'Never', keyBox(l.keyHash, l.keySaved), l.requestId, el('code', { title: l.keyHash }, l.keyHash.slice(0, 12) + '…'),
      el('div', { class: 'keybox' }, action('Rename…', () => rename(l.keyHash, l.company)), action('Replace Key…', () => replaceKey(l.keyHash, l.company)), action('Revoke…', () => revoke(l.keyHash, l.company), 'danger'))]));
}

function showAudit(items) {
  table(['When', 'What', 'Item', 'Details', 'Address'], items.filter(a => found(a.action, a.subject, a.detail, a.address)).map(a =>
    [date(a.whenUtc), a.action, a.subject, a.detail, a.address]));
}

// ───── Wiring ─────

$('signin-form').addEventListener('submit', async event => {
  event.preventDefault();
  $('signin-error').textContent = '';
  try {
    await api('login', { password: $('password').value });
    $('password').value = '';
    await start();
  } catch (error) {
    $('signin-error').textContent = error.message;
  }
});
$('signout').addEventListener('click', async () => { try { await api('logout', {}); } catch { /* Signed out already. */ } showSignIn(); });
$('refresh').addEventListener('click', load);
$('tabs').addEventListener('click', event => {
  const button = event.target.closest('button');
  if (button) { tab = button.dataset.tab; selected = null; $('search').value = ''; load(); }
});
setInterval(lookForNews, 20000);
let typing;
$('search').addEventListener('input', () => { clearTimeout(typing); typing = setTimeout(load, 250); });
start();
