'use strict';
const $ = s => document.querySelector(s);
const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
const MONTH = new Intl.DateTimeFormat('he-IL', { month: 'long', year: 'numeric' });
const DAY = new Intl.DateTimeFormat('he-IL', { dateStyle: 'long', timeStyle: 'short' });
const PLAYABLE = new Set(['mp4', 'm4v', 'mov', 'webm']);
const TILE = { small: 130, medium: 190, large: 290 };
const GAP = 14, CAPTION = 34, HEADER = 48;

// ---------- talking to the program ----------

async function api(path, data) {
  let r;
  try {
    r = await fetch(path, data === undefined ? {} : { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data) });
  } catch {
    return { ok: false, error: 'אין חיבור לתוכנה. ייתכן שהיא נסגרה. פתחו אותה מחדש.' };
  }
  if (r.status === 403) return { ok: false, error: 'החלון איבד את החיבור לתוכנה. סגרו אותו ופתחו את התוכנה מחדש.' };
  const j = await r.json().catch(() => ({ ok: false, error: 'תשובה לא צפויה מהתוכנה' }));
  if (!r.ok && j.ok === undefined) j.ok = false;
  return j;
}

function toast(text, opts = {}) {
  const t = el('div', 'toast' + (opts.error ? ' err' : ''));
  t.append(el('span', null, text));
  if (opts.action) {
    const b = el('button', 'link', opts.action.label);
    b.onclick = () => { opts.action.run(); t.remove(); };
    t.append(b);
  }
  $('#toasts').append(t);
  setTimeout(() => t.remove(), opts.ms || (opts.error ? 9000 : 5000));
}

function confirmBox(text, okLabel = 'אישור') {
  const d = $('#confirmDlg');
  $('#confirmText').textContent = text;
  $('#confirmOk').textContent = okLabel;
  d.returnValue = '';
  d.showModal();
  return new Promise(res => d.addEventListener('close', () => res(d.returnValue === 'ok'), { once: true }));
}

const fmtSize = b => b >= 1073741824 ? (b / 1073741824).toFixed(2) + ' GB' : b >= 1048576 ? (b / 1048576).toFixed(1) + ' MB' : Math.max(1, Math.round(b / 1024)) + ' KB';
const fmtDur = ms => { const s = Math.round(ms / 1000); return s >= 3600 ? `${Math.floor(s / 3600)}:${String(Math.floor(s / 60) % 60).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}` : `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`; };
const personName = p => p ? (p.name || 'ללא שם') : 'לא מזוהה';

// ---------- state ----------

let L = null;            // the loaded library
let S = null, systemFolders = [];  // the settings, and the folders Windows and programs live in
let list = [];           // files shown, in order
const sel = new Set();   // chosen file ids
let anchor = null;       // for shift-click ranges
let loading = null, lastLoad = 0, loadTook = 0, viewerIndex = -1;
const F = defaults();

function defaults() {
  return { q: '', kind: 'all', person: null, group: null, city: '', exts: new Set(), minMB: '', maxMB: '', from: '', to: '', folder: '', people: 'any', quality: '0', liked: false, selected: false, pinned: false, dupes: false, failed: false, sort: 'date-desc' };
}

function ingest(d) {
  if (!d.files) Object.assign(d, { files: L.files.map(f => f.raw), version: L.version });  // only the people changed
  const byId = new Map(), facesByFile = new Map(), personFiles = new Map(), hashes = new Map(), cities = new Map(), dirs = new Set();
  const files = d.files.map(a => {
    const rel = a[1], cut = rel.lastIndexOf('\\'), name = rel.slice(cut + 1), dot = name.lastIndexOf('.');
    const f = { raw: a, id: a[0], rel, name, lname: name.toLowerCase(), dir: cut < 0 ? '' : rel.slice(0, cut), ext: dot < 0 ? '' : name.slice(dot + 1).toLowerCase(), size: a[2], video: !!a[3], w: a[4], h: a[5],
      taken: a[6], dur: a[7], liked: !!a[8], status: a[9], error: a[10], hash: a[11], mtime: a[12], lat: a[13], lon: a[14], city: a[15] || '', faces: [], dup: false };
    byId.set(f.id, f);
    if (f.city) cities.set(f.city, (cities.get(f.city) || 0) + 1);
    for (let p = f.dir; p; p = p.slice(0, Math.max(0, p.lastIndexOf('\\')))) { dirs.add(p); if (p.indexOf('\\') < 0) break; }
    if (f.hash) hashes.set(f.hash, (hashes.get(f.hash) || 0) + 1);
    return f;
  });
  for (const f of files) f.dup = !!f.hash && hashes.get(f.hash) > 1;
  let unknown = new Set();
  for (const a of d.faces) {
    const x = { id: a[0], file: a[1], person: a[2], x: a[3], y: a[4], w: a[5], h: a[6], ts: a[7] };
    const f = byId.get(x.file);
    if (!f) continue;
    f.faces.push(x);
    if (x.person == null) unknown.add(f.id);
    else { if (!personFiles.has(x.person)) personFiles.set(x.person, new Set()); personFiles.get(x.person).add(f.id); }
  }
  const persons = new Map(d.persons.map(p => [p[0], { id: p[0], name: p[1], cover: p[2] }]));
  const people = [...persons.values()].filter(p => personFiles.has(p.id))
    .map(p => Object.assign(p, { count: personFiles.get(p.id).size }))
    // Named people alphabetically, then the unnamed, most photographed first.
    .sort((a, b) => a.name && b.name ? a.name.localeCompare(b.name, 'he', { numeric: true }) : (!!b.name - !!a.name) || b.count - a.count);
  const groups = d.groups.map(g => ({ id: g[0], name: g[1], members: new Set(g[2]) }));
  personFiles.set(-1, unknown);
  return { root: d.root, version: d.version, files, byId, persons, people, groups, personFiles, hashes, cities: [...cities].sort((a, b) => a[0].localeCompare(b[0], 'he')), dirs: [...dirs].sort((a, b) => a.localeCompare(b, 'he')) };
}

async function load(...args) {
  while (loading) await loading;
  loading = fetchLibrary(...args);
  try { await loading; } finally { loading = null; }
}

const reloadPeople = () => load(L.root, true, true);

async function fetchLibrary(root, keepView, peopleOnly) {
  const started = Date.now();
  const d = await api('/api/library?root=' + encodeURIComponent(root) + (peopleOnly ? '&people=1' : ''));
  lastLoad = Date.now();
  if (d.ok === false) { toast(d.error, { error: true }); return; }
  const firstTime = !L || L.root !== d.root;
  L = ingest(d);
  if (firstTime && !keepView) { Object.assign(F, defaults(), { sort: F.sort }); sel.clear(); $('#grid').scrollTop = 0; }
  for (const id of [...sel]) if (!L.byId.has(id)) sel.delete(id);
  if (F.person != null && !L.personFiles.has(F.person)) F.person = null;
  if (!L.groups.some(g => g.id === F.group)) F.group = null;
  $('#root').value = L.root;
  buildFilterOptions();
  renderPeople();
  apply();
  if (!peopleOnly) loadTook = Date.now() - started;
  if (viewerIndex >= 0) showViewerFile(currentViewed && L.byId.get(currentViewed.id));
}

// ---------- filters ----------

function buildFilterOptions() {
  const box = $('#exts'), exts = new Map();
  for (const f of L.files) if (!isHiddenIcon(f)) exts.set(f.ext, (exts.get(f.ext) || 0) + 1);
  box.replaceChildren(...[...exts].sort((a, b) => b[1] - a[1]).map(([ext, n]) => {
    const lab = el('label');
    const c = el('input'); c.type = 'checkbox'; c.value = ext; c.checked = F.exts.has(ext);
    c.onchange = () => { c.checked ? F.exts.add(ext) : F.exts.delete(ext); apply(); };
    lab.append(c, `${ext || '?'} ${n}`);
    return lab;
  }));
  if (F.folder && F.folder !== '.' && !L.dirs.includes(F.folder)) F.folder = '';
  const located = L.files.reduce((n, f) => n + (f.lat != null), 0);
  $('#city').disabled = !L.cities.length;
  $('#cityNote').textContent = located ? (S.map ? 'פתחו תמונה עם 📍 כדי לראות מפה (בישראל בלבד).' : 'המפה כבויה בהגדרות.') : 'לאף קובץ כאן אין מיקום שמור, ולכן אין מפה.';
  $('#city').replaceChildren(new Option('הכל', ''), ...L.cities.map(([c, n]) => new Option(`${c} (${n})`, c)));
  if (!L.cities.some(c => c[0] === F.city)) F.city = '';
  syncControls();
}

// ---------- folder picker: a browser drop-down cannot hold thousands of folders ----------

const folderLabel = d => d === '' ? 'כל התיקיות' : d === '.' ? 'רק התיקייה הראשית' : d.slice(d.lastIndexOf('\\') + 1);
const FOLDERS_SHOWN = 200;

function renderFolders() {
  const box = $('#folder'), pop = $('#folderList');
  const words = box.value === folderLabel(F.folder) ? [] : box.value.toLowerCase().split(/\s+/).filter(Boolean);
  const name = d => d.slice(d.lastIndexOf('\\') + 1).toLowerCase();
  let found = L.dirs;
  if (words.length) {
    found = found.filter(d => { const p = d.toLowerCase(); return words.every(w => p.includes(w)); });
    // Folders called exactly that first, folders that merely sit inside one last.
    const rank = d => Math.min(...words.map(w => name(d) === w ? 0 : name(d).startsWith(w) ? 1 : name(d).includes(w) ? 2 : 3));
    found = found.map(d => [rank(d), d]).sort((a, b) => a[0] - b[0]).map(x => x[1]);
  }
  const items = (words.length ? [] : ['', '.']).concat(found.slice(0, FOLDERS_SHOWN)).map((d, i) => {
    const o = el('div');
    o.id = 'fo' + i; o.role = 'option'; o.dataset.dir = d;
    o.setAttribute('aria-selected', d === F.folder);
    o.append(el('b', null, folderLabel(d)));
    if (d.includes('\\')) o.append(el('small', null, d));
    return o;
  });
  if (!items.length) items.push(el('p', null, 'לא נמצאה תיקייה כזו.'));
  if (found.length > FOLDERS_SHOWN) items.push(el('p', null, `מוצגות ${FOLDERS_SHOWN} מתוך ${found.length.toLocaleString('he-IL')} תיקיות. כתבו חלק מהשם כדי לצמצם.`));
  pop.replaceChildren(...items);
  pop.hidden = false;
  pop.scrollTop = 0;
  const r = box.getBoundingClientRect();
  pop.style.right = document.documentElement.clientWidth - r.right + 'px';
  // Opens towards the roomier side, so it never covers the box being typed in.
  const below = innerHeight - r.bottom - 12, above = r.top - 12, down = below >= Math.min(360, above);
  pop.style.maxHeight = Math.min(360, down ? below : above) + 'px';
  pop.style.top = down ? r.bottom + 4 + 'px' : 'auto';
  pop.style.bottom = down ? 'auto' : innerHeight - r.top + 4 + 'px';
  box.setAttribute('aria-expanded', true);
  markFolder(words.length ? 0 : -1);
}

function markFolder(i) {
  const os = [...$('#folderList').querySelectorAll('[role=option]')];
  os.forEach((o, n) => o.classList.toggle('on', n === i));
  os[i]?.scrollIntoView({ block: 'nearest' });
  $('#folder').setAttribute('aria-activedescendant', os[i]?.id || '');
}

function closeFolders() {
  $('#folderList').hidden = true;
  $('#folder').setAttribute('aria-expanded', false);
  $('#folder').value = folderLabel(F.folder);
}

function chooseFolder(d) {
  F.folder = d;
  grid.scrollTop = 0;
  closeFolders();
  apply();
}

$('#folder').addEventListener('focus', e => { if (L) { e.target.select(); renderFolders(); } });
$('#folder').addEventListener('click', () => { if (L && $('#folderList').hidden) renderFolders(); });
$('#folder').addEventListener('input', () => L && renderFolders());
$('#folder').addEventListener('blur', closeFolders);
$('#folder').addEventListener('keydown', e => {
  if (!L) return;
  if (e.code === 'Escape') return closeFolders();
  if (!['ArrowDown', 'ArrowUp', 'Enter'].includes(e.code)) return;
  e.preventDefault();
  if ($('#folderList').hidden) return renderFolders();
  const os = [...$('#folderList').querySelectorAll('[role=option]')], i = os.findIndex(o => o.classList.contains('on'));
  if (e.code === 'Enter') { if (os[i]) chooseFolder(os[i].dataset.dir); } else markFolder(Math.max(0, Math.min(os.length - 1, i + (e.code === 'ArrowDown' ? 1 : -1))));
});
// mousedown would take the focus, and with it the list, before the click lands
$('#folderList').addEventListener('mousedown', e => e.preventDefault());
$('#folderList').addEventListener('click', e => { const o = e.target.closest('[role=option]'); if (o) chooseFolder(o.dataset.dir); });

function syncControls() {
  $('#search').value = F.q; $('#minMB').value = F.minMB; $('#maxMB').value = F.maxMB; $('#from').value = F.from; $('#to').value = F.to;
  $('#peopleCount').value = F.people; $('#quality').value = F.quality; $('#sort').value = F.sort; $('#folder').value = folderLabel(F.folder); $('#city').value = F.city;
  $('#onlyLiked').checked = F.liked; $('#onlySelected').checked = F.selected; $('#onlyPinned').checked = F.pinned; $('#onlyDupes').checked = F.dupes; $('#onlyFailed').checked = F.failed;
  for (const c of $('#exts').querySelectorAll('input')) c.checked = F.exts.has(c.value);
}

function passes(f, ignoreKind) {
  if (!ignoreKind && (F.kind === 'photo' ? f.video : F.kind === 'video' ? !f.video : false)) return false;
  if (F.person != null && !L.personFiles.get(F.person)?.has(f.id)) return false;
  if (F.group != null && F.person == null && !groupFiles.has(f.id)) return false;
  if (isHiddenIcon(f) || (f.status === 2 && !F.failed)) return false;
  for (const t of terms) if (!f.lname.includes(t.w) && !t.files.has(f.id)) return false;
  if (F.city && f.city !== F.city) return false;
  if (F.exts.size && !F.exts.has(f.ext)) return false;
  if (F.minMB !== '' && f.size < F.minMB * 1048576) return false;
  if (F.maxMB !== '' && f.size > F.maxMB * 1048576) return false;
  if (F.from && f.taken < new Date(F.from + 'T00:00').getTime()) return false;
  if (F.to && f.taken > new Date(F.to + 'T23:59:59.999').getTime()) return false;
  if (F.folder === '.' ? f.dir !== '' : F.folder && f.dir !== F.folder && !f.dir.startsWith(F.folder + '\\')) return false;
  if (F.liked && !f.liked) return false;
  if (F.selected && !sel.has(f.id)) return false;
  if (F.pinned && f.lat == null) return false;
  if (F.dupes && !f.dup) return false;
  if (F.failed && f.status !== 2) return false;
  if (F.people !== 'any') {
    const n = new Set(f.faces.map(x => x.person ?? -x.id)).size;  // one person seen twice in a video counts once
    if (F.people === '0' ? n !== 0 : F.people === '1' ? n !== 1 : n < +F.people) return false;
  }
  const mp = f.w * f.h / 1e6, q = +F.quality;
  if (q > 0 && mp < q) return false;
  if (q < 0 && (mp >= 1 || !f.w)) return false;
  return true;
}

// Icons and other tiny pictures of nobody: scanning a whole drive finds tens of thousands of them.
const isHiddenIcon = f => S.hide_small && !f.video && !f.liked && f.status === 1 && f.w > 0 && Math.max(f.w, f.h) <= 256 && !f.faces.length;

const BY_NAME = new Intl.Collator('he', { numeric: true });
const SORTS = {
  'date-desc': (a, b) => b.taken - a.taken, 'date-asc': (a, b) => a.taken - b.taken,
  'size-desc': (a, b) => b.size - a.size, 'size-asc': (a, b) => a.size - b.size,
  'name': (a, b) => BY_NAME.compare(a.rel, b.rel),
};

let terms = [];  // each searched word, with the files of everyone whose name contains it
let groupFiles = new Set();  // files showing anyone from the chosen group

function apply() {
  if (!L) return renderEmpty();
  terms = F.q.toLowerCase().split(/\s+/).filter(Boolean).map(w => ({ w, files: new Set(L.people.filter(p => p.name?.toLowerCase().includes(w)).flatMap(p => [...L.personFiles.get(p.id)])) }));
  groupFiles = new Set(F.group == null ? [] : shownPeople().flatMap(p => [...L.personFiles.get(p.id)]));
  const counts = { all: 0, photo: 0, video: 0 };
  list = [];
  for (const f of L.files) {
    if (!passes(f, true)) continue;
    counts.all++; counts[f.video ? 'video' : 'photo']++;
    if (F.kind === 'all' || (F.kind === 'video') === f.video) list.push(f);
  }
  list.sort(SORTS[F.sort]);
  if (F.dupes) list = [...Map.groupBy(list, f => f.hash).values()].flat();  // copies side by side, groups in the chosen order
  for (const t of document.querySelectorAll('.tabs button')) {
    t.setAttribute('aria-selected', t.dataset.kind === F.kind);
    t.querySelector('span').textContent = counts[t.dataset.kind].toLocaleString('he-IL');
  }
  renderPersonHead();
  layout();
  renderEmpty();
  renderSelection();
  const total = list.reduce((s, f) => s + f.size, 0), failed = L.files.filter(f => f.status === 2).length;
  $('#stat').textContent = `${list.length.toLocaleString('he-IL')} מוצגים מתוך ${L.files.length.toLocaleString('he-IL')} · ${fmtSize(total)}`;
  const icons = L.files.reduce((n, f) => n + isHiddenIcon(f), 0);
  statLink('#statIcons', icons, `${icons.toLocaleString('he-IL')} אייקונים ותמונות זעירות מוסתרים`);
  statLink('#statFailed', F.failed ? 0 : failed, `${failed.toLocaleString('he-IL')} לא נקראו`);
}

function statLink(id, n, text) {
  $(id).hidden = !n;
  $(id).textContent = text;
}

async function showIcons() {
  if (!await saveSettings({ hide_small: false })) return;
  buildFilterOptions();
  apply();
  toast('האייקונים מוצגים.', { action: { label: 'להסתיר שוב', run: async () => { await saveSettings({ hide_small: true }); buildFilterOptions(); apply(); } } });
}

function renderEmpty() {
  const e = $('#empty');
  if (L && list.length) { e.hidden = true; return; }
  e.hidden = false;
  const card = el('div', 'card');
  if (!L || !L.files.length) {
    const scanning = lastStatus?.scan.running;
    card.append(el('h2', null, scanning ? 'סורק…' : L ? 'לא נמצאו תמונות או סרטונים' : 'בחרו תיקייה עם תמונות וסרטונים'),
      el('p', null, scanning ? 'הקבצים יופיעו כאן תוך כדי הסריקה.' : 'הסריקה רצה במחשב שלכם בלבד. הקבצים המקוריים לא משתנים.'));
    if (!scanning) { const b = el('button', 'btn primary', 'בחירת תיקייה…'); b.onclick = browse; card.append(b); }
  } else {
    card.append(el('h2', null, 'אין קבצים שמתאימים לסינון'), el('p', null, 'נסו להרחיב את הסינון.'));
    const b = el('button', 'btn', 'איפוס הסינון'); b.onclick = resetFilters; card.append(b);
  }
  e.replaceChildren(card);
}

function resetFilters() {
  Object.assign(F, defaults(), { sort: F.sort });
  syncControls();
  renderPeople();
  apply();
}

// ---------- people ----------

function chip(p, pressed, onclick) {
  const b = el('button', 'chip' + (p.name ? '' : ' unnamed'));
  b.setAttribute('aria-pressed', pressed);
  b.dataset.person = p.id ?? -1;
  if (p.cover) { const i = el('img'); i.src = '/crop/' + p.cover; i.alt = ''; i.loading = 'lazy'; b.append(i); }
  else b.append(el('span', 'ph', '?'));
  b.append(el('b', null, p.label || personName(p)), el('small', null, `${p.count} קבצים`));
  b.title = p.label || personName(p);
  b.onclick = onclick;
  return b;
}

function shownPeople() {
  const g = L.groups.find(g => g.id === F.group);
  return g ? L.people.filter(p => g.members.has(p.id)) : L.people;
}

function groupTab(label, pressed, onclick, cls = '') {
  const b = el('button', 'gtab ' + cls, label);
  b.type = 'button';
  if (!cls) b.setAttribute('aria-pressed', pressed);
  b.onclick = onclick;
  return b;
}

function renderGroupTabs(box) {
  const tabs = [groupTab('כולם', F.group == null, () => setGroup(null)),
    ...L.groups.map(g => groupTab(`${g.name} ${L.people.filter(p => g.members.has(p.id)).length}`, F.group === g.id, () => setGroup(g.id))),
    groupTab('+ קבוצה', false, async () => { const id = await newGroup(); if (id) { await reloadPeople(); setGroup(id); } }, 'new')];
  if (F.group != null) { const d = el('button', 'link', 'מחיקת הקבוצה'); d.onclick = deleteGroup; tabs.push(d); }
  box.replaceChildren(...tabs);
}

function setGroup(id) {
  F.group = id;
  F.person = null;
  grid.scrollTop = 0;
  renderPeople();
  apply();
  if ($('#facesDlg').open) renderAllFaces();
}

async function newGroup() {
  const d = $('#groupDlg');
  $('#groupName').value = '';
  d.returnValue = '';
  d.showModal();
  await new Promise(res => d.addEventListener('close', res, { once: true }));
  if (d.returnValue !== 'ok') return null;
  const r = await api('/api/group/add', { name: $('#groupName').value });
  if (r.ok === false) { toast(r.error, { error: true }); return null; }
  return r.id;
}

async function deleteGroup() {
  const g = L.groups.find(g => g.id === F.group);
  if (!g || !await confirmBox(`למחוק את הקבוצה "${g.name}"? האנשים והתמונות נשארים.`, 'מחיקה')) return;
  const r = await api('/api/group/delete', { id: g.id });
  if (r.ok === false) return toast(r.error, { error: true });
  await reloadPeople();
  if ($('#facesDlg').open) renderAllFaces();
}

async function setMember(person, group, member) {
  const r = await api('/api/group/member', { person, group, member });
  if (r.ok === false) toast(r.error, { error: true });
  await reloadPeople();
}

function renderAllFaces() {
  renderGroupTabs($('#facesGroups'));
  const q = $('#facesSearch').value.trim().toLowerCase();
  const open = id => { $('#facesDlg').close(); setPerson(id); $('#people .chip[aria-pressed=true]')?.scrollIntoView({ inline: 'center', block: 'nearest' }); };
  const found = shownPeople().filter(p => !q || (p.name || '').toLowerCase().includes(q));
  $('#facesGrid').replaceChildren(...(found.length ? found.map(p => chip(p, F.person === p.id, () => open(p.id)))
    : [el('p', 'muted', q ? 'אין אדם בשם הזה.' : 'הקבוצה עדיין ריקה. בוחרים אדם, ומסמנים את הקבוצה מתחת לשם שלו.')]));
}

// ---------- one person split in two ----------

let pairs = [];

async function openSame() {
  pairs = await api('/api/people/look-alikes');
  if (!Array.isArray(pairs)) return toast(pairs.error, { error: true });
  $('#sameDlg').showModal();
  renderSame();
}

function renderSame() {
  // Pairs change as people merge, and someone may appear only in another folder.
  pairs = pairs.filter(p => p.every(id => L.personFiles.has(id)));
  $('#sameLeft').textContent = pairs.length ? `נשארו ${pairs.length} זוגות לבדיקה` : '';
  $('#sameButtons').hidden = !pairs.length;
  if (!pairs.length) return $('#samePair').replaceChildren(el('p', 'muted', 'אין עוד זוגות דומים לבדיקה.'));
  $('#samePair').replaceChildren(...pairs[0].map(id => {
    const p = L.persons.get(id), box = el('figure'), faces = el('div', 'same-faces');
    const seen = [...L.personFiles.get(id)].flatMap(f => L.byId.get(f).faces.filter(x => x.person === id).map(x => x.id)).filter(x => x !== p.cover);
    for (const x of [p.cover, ...seen.slice(0, 4)]) { const i = el('img'); i.src = '/crop/' + x; i.alt = ''; faces.append(i); }
    box.append(faces, el('figcaption', null, `${personName(p)}, ${L.personFiles.get(id).size} קבצים`));
    return box;
  }));
}

async function answerSame(same) {
  const pair = pairs[0];
  if (same) {
    // A name wins; otherwise the person with more photos stays.
    const [dst, src] = [...pair].sort((a, b) => !!L.persons.get(b).name - !!L.persons.get(a).name || L.personFiles.get(b).size - L.personFiles.get(a).size);
    const r = await api('/api/person/merge', { src, dst });
    if (r.ok === false) return toast(r.error, { error: true });
    $('#sameUndo').hidden = false;
    $('#sameUndo').onclick = async () => { $('#sameUndo').hidden = true; await api('/api/person/split', { faces: r.moved }); await refreshSame(); };
  } else {
    const r = await api('/api/person/distinct', { a: pair[0], b: pair[1] });
    if (r.ok === false) return toast(r.error, { error: true });
    $('#sameUndo').hidden = true;
  }
  pairs.shift();
  if (same) await refreshSame(); else renderSame();
}

async function refreshSame() {
  await reloadPeople();
  const fresh = await api('/api/people/look-alikes');
  if (Array.isArray(fresh)) pairs = fresh;
  renderSame();
}

$('#sameBtn').onclick = openSame;
$('#sameYes').onclick = () => answerSame(true);
$('#sameNo').onclick = () => answerSame(false);
$('#sameSkip').onclick = () => { pairs.push(pairs.shift()); renderSame(); };
$('#sameClose').onclick = () => $('#sameDlg').close();

function renderPeople() {
  const nav = $('#people'), people = shownPeople();
  const unknown = F.group == null ? L.personFiles.get(-1).size : 0;
  $('#peopleBar').hidden = !L.people.length && !unknown;
  renderGroupTabs($('#groups'));
  $('#sameBtn').hidden = L.people.length < 2;
  $('#allFaces').textContent = `כל הפרצופים (${L.people.length})`;
  const chips = people.map(p => chip(p, F.person === p.id, () => setPerson(F.person === p.id ? null : p.id)));
  if (!people.length && F.group != null) chips.push(el('p', 'muted', 'הקבוצה עדיין ריקה. בוחרים אדם, ומסמנים את הקבוצה מתחת לשם שלו.'));
  if (unknown) chips.push(chip({ label: 'לא מזוהים', count: unknown }, F.person === -1, () => setPerson(F.person === -1 ? null : -1)));
  nav.replaceChildren(...chips);
  $('#names').replaceChildren(...L.people.filter(p => p.name).map(p => new Option(p.name)));
}

function setPerson(id) {
  F.person = id;
  $('#mergePop').hidden = true;
  for (const c of $('#people').querySelectorAll('.chip')) c.setAttribute('aria-pressed', +c.dataset.person === id);
  $('#grid').scrollTop = 0;
  apply();
}

function renderPersonHead() {
  const p = F.person > 0 ? L.persons.get(F.person) : null;
  $('#personHead').hidden = !p;
  $('#aNotPerson').hidden = !p;
  if (!p) return;
  $('#phImg').src = p.cover ? '/crop/' + p.cover : '';
  if (document.activeElement !== $('#phName')) $('#phName').value = p.name || '';
  $('#phCount').textContent = `מופיע/ה ב-${L.personFiles.get(p.id).size} קבצים`;
  $('#aNotPerson').textContent = p.name ? `זה לא ${p.name}` : 'זה אדם אחר';
  $('#phGroups').replaceChildren(...L.groups.map(g => groupTab(g.name, g.members.has(p.id), () => setMember(p.id, g.id, !g.members.has(p.id)))),
    groupTab('+ קבוצה', false, async () => { const id = await newGroup(); if (id) setMember(p.id, id, true); }, 'new'));
}

async function renamePerson() {
  const p = L.persons.get(F.person), name = $('#phName').value.trim();
  if (!p || name === (p.name || '')) return;
  const r = await api('/api/person/rename', { id: p.id, name });
  if (r.ok === false) return toast(r.error, { error: true });
  if (r.conflict) {
    const other = L.persons.get(r.conflict);
    if (await confirmBox(`כבר יש אדם בשם "${name}". אם זה אותו אדם, אפשר למזג ביניהם. למזג?`, 'מיזוג')) {
      await api('/api/person/merge', { src: p.id, dst: r.conflict });
      F.person = r.conflict;
      toast(`מוזג עם ${personName(other)}`);
    } else $('#phName').value = p.name || '';
  } else toast(name ? `השם נשמר: ${name}` : 'השם הוסר');
  await reloadPeople();
}

async function openMerge() {
  const pop = $('#mergePop');
  if (!pop.hidden) { pop.hidden = true; return; }
  const me = F.person;
  const ids = await api(`/api/person/${me}/similar`);
  const options = (Array.isArray(ids) ? ids : []).map(id => L.persons.get(id)).filter(p => p && L.personFiles.has(p.id))
    .map(p => Object.assign(p, { count: L.personFiles.get(p.id).size }));
  $('#mergeList').replaceChildren(...(options.length ? options.map(p => chip(p, false, async () => {
    pop.hidden = true;
    if (!await confirmBox(`למזג את "${personName(L.persons.get(me))}" עם "${personName(p)}"? כל התמונות יהיו תחת אדם אחד.`, 'מיזוג')) return;
    await api('/api/person/merge', { src: me, dst: p.id });
    F.person = p.id;
    await reloadPeople();
    toast('המיזוג בוצע');
  })) : [el('p', 'muted', 'אין אנשים נוספים למיזוג.')]));
  pop.hidden = false;
}

async function notThisPerson() {
  const pid = F.person, p = L.persons.get(pid);
  const faceIds = [...sel].flatMap(id => L.byId.get(id)?.faces.filter(x => x.person === pid).map(x => x.id) || []);
  if (!faceIds.length) return toast(`אין בקבצים שנבחרו פנים של ${personName(p)}`);
  if (!await confirmBox(`להוציא ${faceIds.length} פנים מ"${personName(p)}"? הסריקות הבאות לא יחזירו אותן לאדם הזה.`, 'הוצאה')) return;
  await api('/api/faces/reject', { ids: faceIds });
  sel.clear();
  await reloadPeople();
}

// ---------- grid (only rows near the screen exist in the page) ----------

const grid = $('#grid'), canvas = $('#canvas');
const headed = () => F.dupes || F.sort.startsWith('date');  // rows sit under headings: a month, or one set of copies
let rows = [], heads = [], rowH = 0, tileW = 0, shown = new Map();

function layout() {
  const width = canvas.clientWidth || grid.clientWidth - 36;
  const cols = Math.max(1, Math.floor((width + GAP) / (TILE[S.size] + GAP)));
  tileW = (width - GAP * (cols - 1)) / cols;
  rowH = tileW - 12 + CAPTION + GAP;
  rows = []; heads = [];
  let y = 0, key = null, cur = null, header = null;
  for (const f of list) {
    if (headed()) {
      const d = new Date(f.taken), k = F.dupes ? f.hash : d.getFullYear() * 12 + d.getMonth();
      if (k !== key) { header = { type: 'h', y, label: F.dupes ? f.name : MONTH.format(d), n: 0, copies: F.dupes && L.hashes.get(f.hash), size: f.size }; rows.push(header); heads.push(header); y += HEADER; key = k; cur = null; }
      header.n++;
    }
    if (!cur || cur.items.length === cols) { cur = { type: 't', y, items: [] }; rows.push(cur); y += rowH; }
    cur.items.push(f);
  }
  canvas.style.height = (y + (headed() ? 0 : GAP) + 24) + 'px';
  canvas.style.paddingTop = headed() ? '0' : GAP + 'px';
  for (const n of shown.values()) n.remove();
  shown.clear();
  paint();
}

function paint() {
  const top = grid.scrollTop - 800, bottom = grid.scrollTop + grid.clientHeight + 800, off = headed() ? 0 : GAP;
  let lo = 0, hi = rows.length;
  while (lo < hi) { const m = (lo + hi) >> 1; if (rows[m].y + off + rowH < top) lo = m + 1; else hi = m; }
  const want = new Set();
  for (let i = lo; i < rows.length && rows[i].y + off < bottom; i++) want.add(i);
  for (const [i, n] of shown) if (!want.has(i)) { n.remove(); shown.delete(i); }
  const frag = document.createDocumentFragment();
  for (const i of want) if (!shown.has(i)) { const n = renderRow(rows[i], off); shown.set(i, n); frag.append(n); }
  canvas.append(frag);
  canvas.classList.toggle('selecting', sel.size > 0);
}

function renderRow(r, off) {
  if (r.type === 'h') {
    const h = el('div', 'month', r.label);
    h.append(el('small', null, !r.copies ? `${r.n} קבצים` : `${r.copies} עותקים זהים, ${fmtSize(r.size)} כל אחד` + (r.n < r.copies ? ` (${r.n} מתאימים לסינון)` : '')));
    h.style.top = r.y + off + 'px';
    return h;
  }
  const row = el('div', 'row');
  row.style.top = r.y + off + 'px';
  for (const f of r.items) row.append(renderTile(f));
  return row;
}

function renderTile(f) {
  const t = el('div', 'tile' + (f.video ? ' video' : '') + (f.liked ? ' liked' : '') + (sel.has(f.id) ? ' sel' : '') + (f.dup ? ' dup' : '') + (f.status === 2 ? ' failed' : ''));
  t.dataset.id = f.id;
  t.tabIndex = 0;
  t.style.width = tileW + 'px';
  t.setAttribute('aria-label', `${f.video ? 'סרטון' : 'תמונה'} ${f.name}`);
  const box = el('div', 'img');
  box.style.height = (tileW - 12) + 'px';
  if (f.status === 2) box.append(el('span', null, f.error || 'הקובץ לא נקרא'));
  else if (f.status === 3) box.append(el('span', null, 'הקובץ שמור רק בענן ולא נסרק'));
  else if (f.status === 0) box.append(el('span', null, 'ממתין לסריקה'));
  else { const i = el('img'); i.src = `/thumb/${f.id}?v=${f.mtime}`; i.alt = ''; i.loading = 'lazy'; i.decoding = 'async'; box.append(i); }
  if (f.video) {
    const v = el('span', 'vbadge');
    v.innerHTML = '<svg><use href="#play"/></svg>';
    v.append(f.dur ? fmtDur(f.dur) : '');
    box.append(v);
  }
  if (f.lat != null) box.append(el('span', 'pbadge', '📍 ' + f.city));
  if (f.dup) box.append(el('span', 'dbadge', 'כפול'));
  const heart = el('button', 'heart'); heart.innerHTML = '<svg><use href="#heart"/></svg>'; heart.setAttribute('aria-label', 'אהבתי'); heart.setAttribute('aria-pressed', f.liked); heart.tabIndex = -1;
  const check = el('button', 'check'); check.innerHTML = '<svg viewBox="0 0 24 24"><use href="#tick"/></svg>'; check.setAttribute('aria-label', 'בחירה'); check.tabIndex = -1;
  const cap = el('div', 'cap');
  // Copies share a name, so what tells them apart is the folder.
  cap.append(el('span', 'n', F.dupes ? f.dir.split('\\').slice(-2).join('\\') || 'התיקייה הראשית' : f.name), el('span', null, fmtSize(f.size)));
  t.title = f.rel;
  t.append(box, heart, check, cap);
  return t;
}

function refreshTile(id) {
  const t = canvas.querySelector(`.tile[data-id="${id}"]`), f = L.byId.get(id);
  if (!t || !f) return;
  t.classList.toggle('liked', f.liked);
  t.classList.toggle('sel', sel.has(id));
  t.querySelector('.heart').setAttribute('aria-pressed', f.liked);
}

let whenTimer = 0;
grid.addEventListener('scroll', () => {
  requestAnimationFrame(paint);
  // In a long library the scrollbar alone says nothing about where you are.
  const h = !F.dupes && heads.findLast(h => h.y <= grid.scrollTop + HEADER);
  $('#when').hidden = !h || heads.length < 3;
  if (h) $('#when').textContent = h.label;
  clearTimeout(whenTimer);
  whenTimer = setTimeout(() => { $('#when').hidden = true; }, 900);
}, { passive: true });
new ResizeObserver(() => { if (L) layout(); }).observe(grid);

grid.addEventListener('click', e => {
  const t = e.target.closest('.tile');
  if (!t) return;
  const id = +t.dataset.id;
  if (e.target.closest('.heart')) return like([id], !L.byId.get(id).liked);
  if (e.target.closest('.check') || e.ctrlKey || e.metaKey || e.shiftKey || sel.size) return pick(id, e.shiftKey);
  openViewer(list.findIndex(f => f.id === id));
});
grid.addEventListener('keydown', e => {
  const t = e.target.closest?.('.tile');
  if (!t) return;
  if (e.code === 'Enter') { openViewer(list.findIndex(f => f.id === +t.dataset.id)); e.preventDefault(); }
  if (e.code === 'Space') { pick(+t.dataset.id, e.shiftKey); e.preventDefault(); }
  if (e.code === 'KeyL') { const f = L.byId.get(+t.dataset.id); like([f.id], !f.liked); }
});

// ---------- selection, likes ----------

function pick(id, range) {
  if (range && anchor != null) {
    const a = list.findIndex(f => f.id === anchor), b = list.findIndex(f => f.id === id);
    if (a >= 0 && b >= 0) {
      for (let i = Math.min(a, b); i <= Math.max(a, b); i++) { sel.add(list[i].id); refreshTile(list[i].id); }
      return renderSelection();
    }
  }
  sel.has(id) ? sel.delete(id) : sel.add(id);
  anchor = id;
  refreshTile(id);
  renderSelection();
}

function renderSelection() {
  const n = sel.size;
  $('#actions').hidden = !n;
  canvas.classList.toggle('selecting', n > 0);
  if (!n) return;
  let size = 0, photos = 0;
  for (const id of sel) { const f = L.byId.get(id); size += f.size; photos += !f.video; }
  const videos = n - photos;
  $('#selInfo').textContent = `${n} נבחרו (${[photos && `${photos} תמונות`, videos && `${videos} סרטונים`].filter(Boolean).join(', ')}) · ${fmtSize(size)}`;
  if (viewerIndex >= 0) $('#vSel').classList.toggle('on', sel.has(currentViewed?.id));
}

async function like(ids, liked) {
  const r = await api('/api/like', { ids, liked });
  if (r.ok === false) return toast(r.error, { error: true });
  for (const id of ids) { const f = L.byId.get(id); f.liked = liked; f.raw[8] = +liked; refreshTile(id); }
  if (currentViewed && ids.includes(currentViewed.id)) $('#vLike').classList.toggle('on', liked);
  if (F.liked) apply();
}

// ---------- viewer ----------

let currentViewed = null;

function openViewer(i) {
  if (i < 0) return;
  viewerIndex = i;
  $('#viewer').hidden = false;
  showViewerFile(list[i]);
}

function closeViewer() {
  const v = $('#vMedia video');
  if (v) v.pause();
  $('#vMedia').replaceChildren();
  clearTimeout(mapTimer); $('#vMapBox').replaceChildren(); mapShown = '';
  $('#viewer').hidden = true;
  viewerIndex = -1;
  if (currentViewed) canvas.querySelector(`.tile[data-id="${currentViewed.id}"]`)?.focus({ preventScroll: true });
  currentViewed = null;
}

const viewUrl = f => `/view/${f.id}?v=${f.mtime}`;
let zoom = { s: 1, x: 0, y: 0 };

function zoomTo(s, x, y) {
  const p = $('#vMedia .pic');
  if (!p) return;
  zoom = s <= 1 ? { s: 1, x: 0, y: 0 } : { s, x, y };
  p.style.transform = zoom.s === 1 ? '' : `translate(${zoom.x}px, ${zoom.y}px) scale(${zoom.s})`;
  p.classList.toggle('zoomed', zoom.s > 1);
}

function zoomAt(e, factor) {
  const r = $('#vMedia .pic')?.getBoundingClientRect();
  if (!r) return;
  const s = Math.min(8, zoom.s * factor), k = s / zoom.s - 1;
  // Keeps the point under the pointer where it is.
  zoomTo(s, zoom.x - (e.clientX - r.left - r.width / 2) * k, zoom.y - (e.clientY - r.top - r.height / 2) * k);
}

$('#vMedia').addEventListener('wheel', e => { if ($('#vMedia .pic')) { e.preventDefault(); zoomAt(e, e.deltaY < 0 ? 1.25 : 0.8); } }, { passive: false });
$('#vMedia').addEventListener('dblclick', e => zoomAt(e, zoom.s > 1 ? 0 : 2.5));
$('#vMedia').addEventListener('pointerdown', e => { if (zoom.s > 1 && e.target.closest('.pic')) $('#vMedia').setPointerCapture(e.pointerId); });
$('#vMedia').addEventListener('pointermove', e => { if ($('#vMedia').hasPointerCapture(e.pointerId)) zoomTo(zoom.s, zoom.x + e.movementX, zoom.y + e.movementY); });

function step(d) {
  const i = viewerIndex + d;
  if (i < 0 || i >= list.length) return;
  viewerIndex = i;
  showViewerFile(list[i]);
}

function showViewerFile(f) {
  if (!f) return closeViewer();
  currentViewed = f;
  const i = list.indexOf(f);
  if (i >= 0) viewerIndex = i;
  $('#vPrev').disabled = viewerIndex <= 0;
  $('#vNext').disabled = viewerIndex >= list.length - 1;
  $('#vLike').classList.toggle('on', f.liked);
  $('#vSel').classList.toggle('on', sel.has(f.id));
  $('#vName').textContent = f.name;
  const info = [['תיקייה', f.dir || '(התיקייה הראשית)'], ['גודל', fmtSize(f.size)], ['מידות', f.w ? `${f.w}×${f.h}` : '—'], ['תאריך', f.taken ? DAY.format(new Date(f.taken)) : '—']];
  $('#vEdit').hidden = f.video;
  info.push(['מקום', f.lat == null ? 'אין מיקום שמור בקובץ' : (f.city || `${f.lat}, ${f.lon}`) + (!S.map ? '' : !inIsrael(f) ? ' (GovMap מציג מפה רק בישראל)' : !navigator.onLine ? ' (אין אינטרנט, אז אין מפה)' : '')]);
  if (f.video) info.push(['אורך', fmtDur(f.dur)]);
  if (f.dup) info.push(['כפילות', `יש ${L.files.filter(x => x.hash === f.hash).length - 1} עותקים זהים נוספים`]);
  if (f.status === 2) info.push(['שגיאה', f.error || '']);
  $('#vInfo').replaceChildren(...info.flatMap(([k, v]) => [el('dt', null, k), el('dd', null, v)]));

  showMap(f);
  const media = $('#vMedia');
  const old = media.querySelector('video');
  if (old) old.pause();
  let boxes = null;
  if (f.status === 2) {
    media.replaceChildren(message(f, 'אי אפשר להציג את הקובץ. ' + (f.error || '')));
  } else if (f.video) {
    if (PLAYABLE.has(f.ext)) {
      const v = el('video');
      v.controls = true; v.autoplay = true; v.preload = 'auto'; v.poster = `/thumb/${f.id}?v=${f.mtime}`; v.src = '/media/' + f.id;
      v.onerror = () => media.replaceChildren(message(f, 'החלון לא יודע לנגן את הסרטון הזה.'));
      media.replaceChildren(v);
    } else media.replaceChildren(message(f, `סרטוני ${f.ext.toUpperCase()} לא מתנגנים בחלון הזה.`));
  } else {
    const wrap = el('div', 'pic'), img = el('img');
    img.alt = f.name;
    img.src = viewUrl(f);
    img.draggable = false;
    img.onload = () => { for (const n of [list[viewerIndex + 1], list[viewerIndex - 1]]) if (n && !n.video && n.status === 1) new Image().src = viewUrl(n); };  // the neighbours, so moving on is instant
    img.onerror = () => media.replaceChildren(message(f, 'אי אפשר להציג את התמונה בחלון הזה.'));
    wrap.append(img);
    boxes = new Map();
    for (const x of f.faces) {
      const b = el('div', 'fbox');
      Object.assign(b.style, { left: x.x * 100 + '%', top: x.y * 100 + '%', width: x.w * 100 + '%', height: x.h * 100 + '%' });
      boxes.set(x.id, b);
      wrap.append(b);
    }
    media.replaceChildren(wrap);
    zoomTo(1, 0, 0);
  }
  renderViewerFaces(f, boxes);
}

const inIsrael = f => f.lon > 34.2 && f.lon < 35.95 && f.lat > 29.4 && f.lat < 33.4;
let mapTimer = 0, mapShown = '';

function showMap(f) {
  const box = $('#vMap');
  // GovMap covers Israel only; elsewhere, and without internet, the city name is what there is.
  const here = S.map && f.lat != null && navigator.onLine && inIsrael(f);
  box.hidden = !here;
  clearTimeout(mapTimer);
  const url = here && box.open ? `https://www.govmap.gov.il/?c=${f.lon},${f.lat}&z=7&b=0&mk=1` : '';
  if (url === mapShown) return;
  $('#vMapBox').replaceChildren();
  mapShown = '';
  // The wait keeps quick browsing with the arrow keys from loading a map for every photo.
  if (url) mapTimer = setTimeout(() => {
    const i = el('iframe');
    i.title = 'מפת GovMap'; i.referrerPolicy = 'no-referrer'; i.sandbox = 'allow-scripts allow-same-origin'; i.src = url;
    $('#vMapBox').replaceChildren(i);
    mapShown = url;
  }, 700);
}

function message(f, text) {
  const m = el('div', 'v-msg');
  if (f.status === 1) { const i = el('img'); i.src = `/thumb/${f.id}?v=${f.mtime}`; i.alt = ''; m.append(i); }
  m.append(el('p', null, text));
  const b = el('button', 'btn', 'פתיחה בתוכנה של Windows');
  b.onclick = () => api('/api/open', { id: f.id });
  m.append(b);
  return m;
}

function renderViewerFaces(f, boxes) {
  $('#vFacesTitle').textContent = f.faces.length ? `אנשים בקובץ (${f.faces.length})` : 'לא נמצאו פנים בקובץ';
  $('#vFaces').replaceChildren(...f.faces.map(x => {
    const p = x.person != null ? L.persons.get(x.person) : null;
    const li = el('li');
    const img = el('img'); img.src = '/crop/' + x.id; img.alt = '';
    const input = el('input');
    input.value = p?.name || ''; input.placeholder = p ? 'אדם ללא שם: הוסיפו שם' : 'לא מזוהה: מי זה?';
    input.setAttribute('list', 'names'); input.setAttribute('aria-label', 'שם האדם');
    input.onkeydown = e => { if (e.code === 'Enter') input.blur(); e.stopPropagation(); };
    input.onchange = async () => {
      const name = input.value.trim();
      if (!name || name === (p?.name || '')) return;
      if (p && !p.name) {
        // naming an unnamed group names everyone in it, like Google Photos
        const r = await api('/api/person/rename', { id: p.id, name });
        if (r.conflict) await api('/api/person/merge', { src: p.id, dst: r.conflict });
      } else await api('/api/face/assign', { id: x.id, name });
      toast(`נשמר: ${name}`);
      await reloadPeople();
    };
    const actions = el('div', 'fa');
    if (p) {
      const all = el('button', 'link', 'כל הקבצים שלו/ה');
      all.onclick = () => { closeViewer(); setPerson(p.id); renderPeople(); };
      const no = el('button', 'link', p.name ? `זה לא ${p.name}` : 'זה אדם אחר');
      no.onclick = async () => { await api('/api/faces/reject', { ids: [x.id] }); await reloadPeople(); };
      actions.append(all, no);
    }
    if (f.video && x.ts != null) {
      const go = el('button', 'link', `קפיצה ל-${fmtDur(x.ts)}`);
      go.onclick = () => { const v = $('#vMedia video'); if (v) { v.currentTime = x.ts / 1000; v.play(); } };
      actions.append(go);
    }
    li.append(img, input, actions);
    if (boxes) {
      li.onmouseenter = () => boxes.get(x.id)?.classList.add('on');
      li.onmouseleave = () => boxes.get(x.id)?.classList.remove('on');
    }
    return li;
  }));
}

$('#vMap').addEventListener('toggle', () => currentViewed && showMap(currentViewed));
$('#vClose').onclick = closeViewer;
$('#vPrev').onclick = () => step(-1);
$('#vNext').onclick = () => step(1);
$('#vLike').onclick = () => currentViewed && like([currentViewed.id], !currentViewed.liked);
$('#vSel').onclick = () => currentViewed && pick(currentViewed.id, false);
$('#vOpen').onclick = () => currentViewed && api('/api/open', { id: currentViewed.id });
$('#vReveal').onclick = () => currentViewed && api('/api/reveal', { id: currentViewed.id });

document.addEventListener('keydown', e => {
  if (document.querySelector('dialog[open]')) return;
  const typing = e.target.matches?.('input, select, textarea');
  if (!$('#viewer').hidden) {
    if (e.code === 'Escape') return closeViewer();
    if (typing) return;
    // Right-to-left: the previous file is on the right.
    if (e.code === 'ArrowLeft') { step(1); e.preventDefault(); }
    if (e.code === 'ArrowRight') { step(-1); e.preventDefault(); }
    if (e.code === 'KeyL') $('#vLike').click();
    if (e.code === 'Space' && !e.target.matches('video')) { $('#vSel').click(); e.preventDefault(); }
    return;
  }
  if (e.code === 'KeyF' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); $('#search').select(); return; }
  if (typing) return;
  if (e.code === 'Escape') { if (!$('#mergePop').hidden) $('#mergePop').hidden = true; else if (sel.size) { const ids = [...sel]; sel.clear(); ids.forEach(refreshTile); renderSelection(); } }
  if (e.code === 'KeyA' && (e.ctrlKey || e.metaKey) && L) { e.preventDefault(); selectAllShown(); }
});

function selectAllShown() {
  for (const f of list) sel.add(f.id);
  for (const t of canvas.querySelectorAll('.tile')) t.classList.add('sel');
  renderSelection();
}

// ---------- Photopea: an online editor, shown in a frame ----------

const PEA = 'https://www.photopea.com';
let peaFile = null;  // the photo waiting for the editor to finish loading

function openPea(f) {
  if (!navigator.onLine) return toast('Photopea עובד רק עם אינטרנט.', { error: true });
  peaFile = f;
  $('#peaTitle').textContent = f ? `עריכת עותק של ${f.name}` : 'Photopea';
  $('#peaState').textContent = 'טוען את Photopea…';
  const i = el('iframe');
  i.title = 'Photopea'; i.src = PEA + '#' + encodeURI('{"environment":{}}');  // without settings it opens on its welcome page
  i.allow = 'clipboard-read; clipboard-write';
  $('#peaBox').replaceChildren(i);
  $('#peaDlg').showModal();
}

// Photopea says "done" when it has loaded, and again after everything it was asked to do.
addEventListener('message', async e => {
  const w = $('#peaBox iframe')?.contentWindow;
  if (!w || e.source !== w || e.origin !== PEA || e.data !== 'done') return;
  $('#peaState').textContent = 'לשמירה: תפריט "קובץ" ואז ייצוא (Export as). נשמר קובץ חדש, והמקור לא משתנה.';
  const f = peaFile;
  peaFile = null;
  if (!f) return;
  const r = await fetch(`/original/${f.id}`).catch(() => null);
  if (!r?.ok) return toast('לא הצלחתי לקרוא את הקובץ.', { error: true });
  const data = await r.arrayBuffer();
  w.postMessage(data, PEA, [data]);
});

async function closePea() {
  if (!await confirmBox('לסגור את Photopea? שינויים שלא שמרתם יאבדו.', 'סגירה')) return;
  $('#peaDlg').close();
  $('#peaBox').replaceChildren();
}

$('#openPea').onclick = () => { $('#settings').hidePopover(); openPea(null); };
$('#vEdit').onclick = () => currentViewed && openPea(currentViewed);
$('#peaClose').onclick = closePea;
$('#peaDlg').addEventListener('cancel', e => { e.preventDefault(); closePea(); });

// ---------- settings ----------

async function saveSettings(changes) {
  const r = await api('/api/settings', changes);
  if (r.ok === false) toast(r.error, { error: true });
  else S = r.settings;
  showSettings();
  return r.ok !== false;
}

function showSettings() {
  document.documentElement.dataset.theme = S.theme;
  for (const i of $('#settings').querySelectorAll('input')) i.checked = i.type === 'radio' ? S[i.name] === i.value : S[i.name];
  $('#skipList').replaceChildren(...S.skip.map(p => {
    const li = el('li'), b = el('button', 'link', 'הסרה');
    b.type = 'button';
    b.setAttribute('aria-label', 'הסרה מהרשימה: ' + p);
    b.onclick = () => setSkip(S.skip.filter(x => x !== p));
    li.append(el('span', null, p), b);
    return li;
  }));
  $('#skipNote').textContent = S.skip.length ? 'הקבצים בתיקיות האלה מוסתרים ולא נסרקים. שום דבר לא נמחק. אחרי שמסירים תיקייה מהרשימה, לחצו "סריקה חוזרת".' : 'אפשר להסתיר תיקיות שלא מעניינות אתכם, למשל של תוכנות. שום דבר לא נמחק.';
  $('#skipSystem').hidden = systemFolders.every(p => S.skip.includes(p));
}

async function setSkip(skip) {
  if (await saveSettings({ skip }) && L) await load(L.root, true);
}

$('#settings').onsubmit = e => e.preventDefault();
$('#settings').addEventListener('change', async e => {
  const i = e.target;
  if (!await saveSettings({ [i.name]: i.type === 'checkbox' ? i.checked : i.value }) || !L) return;
  if (i.name === 'size') {
    const at = grid.scrollTop / canvas.offsetHeight;
    layout();
    grid.scrollTop = at * canvas.offsetHeight;  // stay around the same photos
  }
  if (i.name === 'map' || i.name === 'hide_small') { buildFilterOptions(); apply(); }
});
$('#skipAdd').onclick = async () => {
  const r = await api('/api/pick-folder', {});
  if (r.path) setSkip([...S.skip, r.path]);
};
$('#skipSystem').onclick = () => setSkip([...S.skip, ...systemFolders]);

// ---------- scanning, export, status ----------

async function browse() {
  const r = await api('/api/pick-folder', { start: $('#root').value || null });
  if (r.path) { $('#root').value = r.path; startScan(); }
}

async function startScan() {
  const root = $('#root').value.trim();
  if (!root) return toast('כתבו נתיב או לחצו "עיון…"');
  const r = await api('/api/scan', { root });
  if (r.ok === false) return toast(r.error, { error: true });
  lastStatus = null;
  await load(r.root);
  poll();
}

let lastStatus = null, wasScanning = false, wasExporting = false;

async function poll() {
  const s = await api('/api/status');
  if (s.ok === false || !s.scan) return;
  lastStatus = s;
  const sc = s.scan, ex = s.export, p = $('#progress');
  if (sc.running) {
    p.hidden = false;
    $('#phase').textContent = sc.paused ? 'מושהה' : sc.phase;
    const pct = sc.total ? 100 * sc.done / sc.total : sc.percent;
    $('#pcount').textContent = (sc.total ? '' : 'כ-') + `${Math.floor(pct)}% · ` + (sc.total ? `${sc.done.toLocaleString('he-IL')} / ${sc.total.toLocaleString('he-IL')}` + (sc.eta != null && !sc.paused ? ` · נותרו כ-${eta(sc.eta)}` : '') : `${sc.done.toLocaleString('he-IL')} קבצים ב-${sc.folders.toLocaleString('he-IL')} תיקיות`);
    $('#pbar').style.width = pct + '%';
    $('#pauseBtn').textContent = sc.paused ? 'המשך' : 'השהיה';
    $('#pauseBtn').hidden = $('#stopBtn').hidden = false;
  } else if (ex.running) {
    p.hidden = false;
    $('#phase').textContent = 'יוצר קובץ ZIP';
    $('#pcount').textContent = Math.round(ex.progress * 100) + '%';
    $('#pbar').style.width = ex.progress * 100 + '%';
    $('#pauseBtn').hidden = true;
    $('#stopBtn').hidden = false;
  } else p.hidden = true;
  $('#scanBtn').disabled = sc.running;
  $('#scanBtn').textContent = L && L.root === $('#root').value.trim() && L.files.length ? 'סריקה חוזרת' : 'סריקה';

  if (wasScanning && !sc.running) {
    if (sc.error) toast(sc.error, { error: true });
    else toast(sc.phase + (sc.failed ? ` · ${sc.failed} קבצים לא נקראו` : ''), sc.failed ? { action: { label: 'הצג אותם', run: () => { F.failed = true; syncControls(); apply(); } } } : {});
  }
  if (wasExporting && !ex.running) {
    if (ex.error) toast(ex.error, { error: true });
    else if (ex.result) toast(`נשמר: ${ex.result.split('\\').pop()}` + (ex.skipped ? ` · ${ex.skipped} קבצים לא נקראו ודולגו` : ''), { ms: 12000, action: { label: 'הצג בתיקייה', run: () => api('/api/export/reveal', {}) } });
  }
  wasScanning = sc.running; wasExporting = ex.running;
  if (L && s.version !== L.version && !loading && Date.now() - lastLoad > (sc.running ? Math.max(2500, 8 * loadTook) : 0)) load(L.root, true);
}

const eta = sec => sec < 60 ? 'פחות מדקה' : sec < 3600 ? `${Math.round(sec / 60)} דק׳` : `${(sec / 3600).toFixed(1)} שעות`;

function scheduleStatus() {
  // Fast while work is running; slow otherwise. The checks also tell the program the window is still open.
  setTimeout(async () => { await poll(); scheduleStatus(); }, lastStatus?.scan.running || lastStatus?.export.running ? 700 : 3000);
}

$('#pauseBtn').onclick = () => api(lastStatus?.scan.paused ? '/api/resume' : '/api/pause', {}).then(poll);
$('#stopBtn').onclick = () => api(lastStatus?.export.running ? '/api/export/cancel' : '/api/stop', {}).then(poll);

async function exportZip() {
  if (!sel.size) return;
  let size = 0;
  for (const id of sel) size += L.byId.get(id).size;
  $('#exSummary').textContent = `${sel.size} קבצים, ${fmtSize(size)} בסך הכל.`;
  const d = $('#exportDlg');
  d.returnValue = '';
  d.showModal();
  await new Promise(res => d.addEventListener('close', res, { once: true }));
  if (d.returnValue !== 'ok') return;
  const r = await api('/api/export', { ids: [...sel], root: L.root, keep_tree: d.querySelector('input[name=tree]:checked').value === '1', report: $('#exReport').checked });
  if (r.ok === false) return toast(r.error, { error: true });
  if (!r.cancelled) { wasExporting = true; poll(); }
}

// ---------- wiring ----------

$('#folderForm').onsubmit = e => { e.preventDefault(); startScan(); };
$('#browse').onclick = browse;
$('#root').addEventListener('change', () => { const v = $('#root').value.trim(); if (v && (!L || v !== L.root)) load(v); });
for (const t of document.querySelectorAll('.tabs button')) t.onclick = () => { F.kind = t.dataset.kind; grid.scrollTop = 0; apply(); };
const bind = (id, key, conv = v => v) => $(id).addEventListener('change', e => { F[key] = conv(e.target.type === 'checkbox' ? e.target.checked : e.target.value); apply(); });
let searchTimer = 0;
$('#search').addEventListener('input', e => { clearTimeout(searchTimer); searchTimer = setTimeout(() => { F.q = e.target.value; grid.scrollTop = 0; apply(); }, 150); });
bind('#minMB', 'minMB'); bind('#maxMB', 'maxMB'); bind('#from', 'from'); bind('#to', 'to'); bind('#city', 'city');
bind('#peopleCount', 'people'); bind('#quality', 'quality'); bind('#sort', 'sort');
bind('#onlyLiked', 'liked'); bind('#onlySelected', 'selected'); bind('#onlyPinned', 'pinned'); bind('#onlyDupes', 'dupes'); bind('#onlyFailed', 'failed');
$('#resetFilters').onclick = resetFilters;
$('#statIcons').onclick = showIcons;
$('#statFailed').onclick = () => { Object.assign(F, defaults(), { sort: F.sort, failed: true }); syncControls(); renderPeople(); apply(); };
$('#phName').addEventListener('change', renamePerson);
$('#phName').addEventListener('keydown', e => { if (e.code === 'Enter') e.target.blur(); });
$('#allFaces').onclick = () => { $('#facesSearch').value = ''; renderAllFaces(); $('#facesDlg').showModal(); };
$('#facesSearch').oninput = renderAllFaces;
$('#facesClose').onclick = () => $('#facesDlg').close();
$('#phClose').onclick = () => setPerson(null);
$('#mergeBtn').onclick = openMerge;
$('#aLike').onclick = () => like([...sel], true);
$('#aUnlike').onclick = () => like([...sel], false);
$('#aNotPerson').onclick = notThisPerson;
$('#aAll').onclick = selectAllShown;
$('#aClear').onclick = () => { const ids = [...sel]; sel.clear(); ids.forEach(refreshTile); renderSelection(); if (F.selected) apply(); };
$('#aExport').onclick = exportZip;
$('#people').addEventListener('wheel', e => { if (Math.abs(e.deltaY) > Math.abs(e.deltaX)) { e.currentTarget.scrollBy({ left: -e.deltaY }); e.preventDefault(); } }, { passive: false });
document.addEventListener('click', e => { const pop = $('#mergePop'); if (!pop.hidden && !e.target.closest('#mergePop, #mergeBtn')) pop.hidden = true; });

(async () => {
  const s = await api('/api/state');
  if (s.ok === false) return toast(s.error, { error: true });
  S = s.settings; systemFolders = s.system_folders;
  showSettings();
  $('#engine').textContent = 'מנוע זיהוי: ' + s.engine;
  $('#recent').replaceChildren(...s.recent.map(r => new Option(r)));
  await poll();
  if (s.recent.length) await load(lastStatus?.scan.root || s.recent[0]);
  else renderEmpty();
  scheduleStatus();
})();
