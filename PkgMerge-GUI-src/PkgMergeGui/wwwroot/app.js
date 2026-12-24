// PkgMerge GUI - vanilla JS, no build step, no framework. Keeps this tiny and fast to load.
'use strict';

const App = document.getElementById('app');
const Toast = document.getElementById('toast');

const api = {
  get: (p) => fetch(p).then(r => r.json()),
  post: (p, body) => fetch(p, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body || {}) }).then(r => r.json()),
};

const fmtBytes = (b) => {
  if (b == null) return '-';
  const u = ['B', 'KB', 'MB', 'GB', 'TB']; let i = 0; let v = b;
  while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
  return (v >= 100 ? v.toFixed(0) : v >= 10 ? v.toFixed(1) : v.toFixed(2)) + ' ' + u[i];
};
const fmtSeconds = (s) => {
  if (s == null || !isFinite(s)) return '-';
  s = Math.max(0, Math.round(s));
  if (s < 60) return s + 's';
  if (s < 3600) return Math.floor(s / 60) + 'm ' + (s % 60) + 's';
  return Math.floor(s / 3600) + 'h ' + Math.floor((s % 3600) / 60) + 'm';
};
const esc = (s) => (s == null ? '' : String(s)).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const basename = (p) => { if (!p) return ''; const parts = p.replace(/\\/g, '/').split('/'); return parts[parts.length - 1] || p; };

function showToast(msg, ms) {
  Toast.textContent = msg; Toast.classList.add('show');
  clearTimeout(showToast._t);
  showToast._t = setTimeout(() => Toast.classList.remove('show'), ms || 3200);
}

// ---------------------------------------------------------------- icons (inline SVG, no network requests)
const ICONS = {
  disc: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="12" cy="12" r="9"/><circle cx="12" cy="12" r="2.4" fill="currentColor"/></svg>',
  update: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M21 12a9 9 0 1 1-2.64-6.36"/><path d="M21 4v6h-6"/></svg>',
  folder: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7z"/></svg>',
  check: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="M4 12l6 6L20 6"/></svg>',
  x: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"><path d="M6 6l12 12M18 6L6 18"/></svg>',
  warn: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 9v4M12 17h.01"/><path d="M10.3 3.9 2.6 18a2 2 0 0 0 1.7 3h15.4a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z"/></svg>',
  chev: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M9 6l6 6-6 6"/></svg>',
  back: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M19 12H5"/><path d="M12 19l-7-7 7-7"/></svg>',
  sun: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><circle cx="12" cy="12" r="4.2"/><path d="M12 2v2.5M12 19.5V22M4.2 4.2l1.8 1.8M18 18l1.8 1.8M2 12h2.5M19.5 12H22M4.2 19.8 6 18M18 6l1.8-1.8"/></svg>',
  moon: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M21 12.8A9 9 0 1 1 11.2 3a7 7 0 0 0 9.8 9.8z"/></svg>',
};

// ---------------------------------------------------------------- state
const S = {
  settings: null,
  screen: 'loading',
  pick: { base: null, update: null, outDir: null, baseInfo: null, updateInfo: null, format: 'pkgz' },
  preflight: null,
  preflightLoading: false,
  es: null,
  job: null,
  browser: { kind: null, path: '', listing: null, loading: false },
};

// ---------------------------------------------------------------- theme
function applyTheme(theme) {
  if (theme === 'dark' || theme === 'light') document.documentElement.setAttribute('data-theme', theme);
  else document.documentElement.removeAttribute('data-theme');
  const dark = theme === 'dark' || (theme !== 'light' && window.matchMedia('(prefers-color-scheme: dark)').matches);
  document.getElementById('btnTheme').innerHTML = dark ? ICONS.sun : ICONS.moon;
}
async function cycleTheme() {
  const cur = S.settings.theme;
  const next = cur === 'dark' ? 'light' : cur === 'light' ? 'auto' : 'dark';
  S.settings.theme = next; applyTheme(next);
  await api.post('/api/settings', { theme: next });
  if (S.screen === 'settings') render();
}

// ---------------------------------------------------------------- init
async function init() {
  S.settings = await api.get('/api/state');
  applyTheme(S.settings.theme);
  document.getElementById('btnTheme').onclick = cycleTheme;
  document.getElementById('btnSettings').onclick = () => { S.screen = S.screen === 'settings' ? (S.job ? 'progress' : (S.preflight ? 'preflight' : 'pick')) : 'settings'; render(); };

  setInterval(() => api.post('/api/heartbeat').catch(() => {}), 4000);
  setInterval(pollUpdateStatus, 12000);

  if (S.settings.lastOutputDir) S.pick.outDir = S.settings.lastOutputDir;
  S.screen = S.settings.firstRunGuideShown ? 'pick' : 'guide';
  render();
}

let updateToastShown = false;
async function pollUpdateStatus() {
  try {
    const st = await api.get('/api/update/status');
    if (st.applying && !updateToastShown) { updateToastShown = true; showToast('A new version is ready - PkgMerge will restart in a moment...', 8000); }
  } catch { /* offline is fine, this is purely informational */ }
}

// ---------------------------------------------------------------- render dispatch
function render() {
  if (S.screen === 'loading') { App.innerHTML = ''; return; }
  if (S.screen === 'guide') return renderGuide();
  if (S.screen === 'pick') return renderPick();
  if (S.screen === 'preflight') return renderPreflight();
  if (S.screen === 'progress') return renderProgress();
  if (S.screen === 'done') return renderDone();
  if (S.screen === 'error') return renderError();
  if (S.screen === 'settings') return renderSettings();
}

function dots(active, total) {
  let h = '<div class="step-dots">';
  for (let i = 0; i < total; i++) h += `<i class="${i === active ? 'on' : ''}"></i>`;
  return h + '</div>';
}

// ---------------------------------------------------------------- 0. first-run guide
function renderGuide() {
  App.innerHTML = `
    ${dots(0, 1)}
    <div class="card">
      <h1>Welcome to PkgMerge</h1>
      <p class="lead">This tool combines a PS4 game and its update into a single installable file, so you only need one package instead of two. It never changes your original files.</p>
      <div class="guide-step"><div class="guide-num">1</div><div class="guide-text"><b>Pick your base game</b><span>The original .pkg file for the game (version 1.00).</span></div></div>
      <div class="guide-step"><div class="guide-num">2</div><div class="guide-text"><b>Pick the update</b><span>The update .pkg for the same game (e.g. version 1.05).</span></div></div>
      <div class="guide-step"><div class="guide-num">3</div><div class="guide-text"><b>Pick where to save</b><span>We'll check there's enough free space before starting anything.</span></div></div>
      <div class="guide-step"><div class="guide-num">4</div><div class="guide-text"><b>Watch it work</b><span>You'll see live progress while your merged package is written.</span></div></div>
      <button class="btn" id="g-start">Got it, let's start</button>
    </div>`;
  document.getElementById('g-start').onclick = async () => { await api.post('/api/settings', { firstRunGuideShown: true }); S.settings.firstRunGuideShown = true; S.screen = 'pick'; render(); };
}

// ---------------------------------------------------------------- 1. pick files
function pickRowHtml(kind, label, hint, value, info) {
  const filled = !!value;
  const title = filled ? basename(value) : label;
  let sub = filled ? value : hint;
  let meta = '';
  if (info) {
    if (info.ok === false) { meta = `<div class="pick-meta" style="color:var(--bad)">${esc(info.error || 'Could not read this file')}</div>`; }
    else if (info.title) { meta = `<div class="pick-meta">${esc(info.title)}${info.version ? ' - v' + esc(info.version) : ''} - ${fmtBytes(info.fileSize)}</div>`; }
  }
  const cls = filled ? (info && info.ok === false ? 'bad' : 'filled') : '';
  const icon = kind === 'outDir' ? ICONS.folder : kind === 'base' ? ICONS.disc : ICONS.update;
  return `
    <div class="pickrow ${cls}" data-pick="${kind}">
      <div class="pick-ic">${icon}</div>
      <div class="pick-text">
        <div class="pick-title">${esc(title)}</div>
        <div class="pick-sub">${esc(sub || '')}</div>
        ${meta}
      </div>
      <div class="chev">${filled ? ICONS.check : ICONS.chev}</div>
    </div>`;
}

function formatHint(fmt) {
  return fmt === 'pkg'
    ? 'A standard merged .pkg that any PS4 can install. ~40-45% larger.'
    : 'A custom container with per-file compression (xz / zstd). Needs a dedicated .pkgz reader on the console.';
}

function renderPick() {
  const p = S.pick;
  const ready = p.base && p.update && p.outDir;
  App.innerHTML = `
    ${dots(0, 1)}
    <div class="card">
      <h1>Merge a game + update</h1>
      <p class="lead">Pick the two .pkg files and where to save the result.</p>
      ${pickRowHtml('base', 'Base game (.pkg)', 'The original game file', p.base, p.baseInfo)}
      ${pickRowHtml('update', 'Update (.pkg)', 'The update file for the same game', p.update, p.updateInfo)}
      ${pickRowHtml('outDir', 'Save merged file to...', 'Choose a folder with enough free space', p.outDir, null)}
      <div class="fmt-block">
        <div class="fmt-title">Output format</div>
        <div class="seg" id="fmt-seg">
          <button data-f="pkgz" class="${p.format !== 'pkg' ? 'on' : ''}">.pkgz (compressed)</button>
          <button data-f="pkg" class="${p.format === 'pkg' ? 'on' : ''}">.pkg (classic)</button>
        </div>
        <div class="fmt-hint" id="fmt-hint">${formatHint(p.format)}</div>
      </div>
      <button class="btn" id="p-continue" ${ready ? '' : 'disabled'} style="margin-top:18px">Merge</button>
    </div>`;
  App.querySelectorAll('[data-pick]').forEach(el => el.onclick = () => startPick(el.dataset.pick));
  App.querySelectorAll('#fmt-seg button').forEach(el => el.onclick = () => { S.pick.format = el.dataset.f; renderPick(); });
  const btn = document.getElementById('p-continue');
  if (ready) btn.onclick = () => { S.screen = 'preflight'; render(); runPreflight(); };
}

async function startPick(kind) {
  const isFolder = kind === 'outDir';
  const r = await api.post('/api/browse/native', { kind: isFolder ? 'folder' : 'pkg' });
  if (r.available) {
    if (r.path) await applyPick(kind, r.path);
    return;
  }
  openBrowserModal(kind);
}

async function applyPick(kind, path) {
  if (kind === 'base') { S.pick.base = path; S.pick.baseInfo = await api.get('/api/inspect?path=' + encodeURIComponent(path)).catch(() => null); }
  else if (kind === 'update') { S.pick.update = path; S.pick.updateInfo = await api.get('/api/inspect?path=' + encodeURIComponent(path)).catch(() => null); }
  else { S.pick.outDir = path; }
  render();
}

// ------- in-app folder/file browser modal (fallback when no OS dialog tool is available) -------
function openBrowserModal(kind) {
  S.browser = { kind, path: '', listing: null, loading: true };
  renderBrowserModal();
  loadBrowserListing('');
}
async function loadBrowserListing(path) {
  S.browser.loading = true; renderBrowserModal();
  const pkgOnly = S.browser.kind !== 'outDir';
  const listing = await api.get('/api/browse/list?path=' + encodeURIComponent(path || '') + '&pkgOnly=' + pkgOnly);
  S.browser.listing = listing; S.browser.path = listing.path || ''; S.browser.loading = false;
  renderBrowserModal();
}
function renderBrowserModal() {
  let existing = document.getElementById('browserModal'); if (existing) existing.remove();
  const b = S.browser; const l = b.listing;
  const titleFor = { base: 'Choose the base game .pkg', update: 'Choose the update .pkg', outDir: 'Choose a folder to save to' }[b.kind];
  const back = document.createElement('div');
  back.className = 'modal-backdrop'; back.id = 'browserModal';
  back.innerHTML = `
    <div class="modal">
      <h2>${titleFor}</h2>
      <p class="lead" style="margin-bottom:10px">${esc(l ? l.path || 'This computer' : '')}</p>
      <div class="browser">
        ${b.loading ? '<div style="padding:20px;text-align:center;color:var(--text-dim)"><span class="spinner"></span> Loading...</div>' : browserRows(l)}
      </div>
      <div class="row" style="margin-top:14px">
        ${b.kind === 'outDir' && l && l.path ? '<button class="btn" id="b-use">Use this folder</button>' : ''}
        <button class="btn secondary" id="b-cancel">Cancel</button>
      </div>
    </div>`;
  document.body.appendChild(back);
  back.addEventListener('click', (e) => { if (e.target === back) back.remove(); });
  document.getElementById('b-cancel').onclick = () => back.remove();
  if (document.getElementById('b-use')) document.getElementById('b-use').onclick = async () => { await applyPick('outDir', l.path); back.remove(); };
  if (l && l.parent) {
    const up = back.querySelector('[data-nav="__up__"]'); if (up) up.onclick = () => loadBrowserListing(l.parent);
  }
  back.querySelectorAll('[data-nav]').forEach(el => { if (el.dataset.nav !== '__up__') el.onclick = () => loadBrowserListing(el.dataset.nav); });
  back.querySelectorAll('[data-file]').forEach(el => el.onclick = async () => { await applyPick(b.kind, el.dataset.file); back.remove(); });
}
function browserRows(l) {
  if (!l || l.ok === false) return `<div style="padding:16px;color:var(--bad)">${esc(l && l.error || 'Could not open this location')}</div>`;
  let h = '';
  if (l.parent) h += `<div class="browser-row" data-nav="__up__">${ICONS.chev.replace('<svg', '<svg style="transform:rotate(180deg)"')} <span class="bname">.. (up a level)</span></div>`;
  for (const e of l.entries) {
    if (e.isDir) h += `<div class="browser-row" data-nav="${esc(e.name)}">${ICONS.folder} <span class="bname">${esc(basename(e.name))}</span></div>`;
    else h += `<div class="browser-row" data-file="${esc(e.name)}">${ICONS.disc} <span class="bname">${esc(e.name)}</span><span class="bsize">${fmtBytes(e.size)}</span></div>`;
  }
  if (l.entries.length === 0 && !l.parent) h += `<div style="padding:16px;color:var(--text-dim)">Nothing here yet - try a drive or folder above.</div>`;
  return h;
}

// ---------------------------------------------------------------- 2. preflight
async function runPreflight() {
  S.preflightLoading = true; S.preflight = null; render();
  const r = await api.post('/api/preflight', { basePkg: S.pick.base, updatePkg: S.pick.update, outDir: S.pick.outDir, format: S.pick.format }).catch(e => ({ ok: false, error: String(e) }));
  S.preflightLoading = false; S.preflight = r; render();
}
function renderPreflight() {
  const pf = S.preflight;
  let body;
  if (S.preflightLoading || !pf) {
    body = `<div class="center" style="padding:30px 0"><span class="spinner"></span><p class="lead" style="margin-top:14px">Checking your files...</p></div>`;
  } else if (!pf.ok) {
    body = `
      <div class="banner bad">${ICONS.warn}<div>${esc(pf.error || 'Something looks wrong with one of the files.')}</div></div>
      <button class="btn secondary" id="pf-back">Go back and check the files</button>`;
  } else {
    const warn = pf.swapWarning ? `<div class="banner warn">${ICONS.warn}<div>${esc(pf.swapWarning)}</div></div>` : '';
    const spaceBanner = pf.spaceOk
      ? `<div class="banner good">${ICONS.check}<div>Enough free space: <b>${fmtBytes(pf.freeBytes)}</b> available, about <b>${fmtBytes(pf.outputBytes)}</b> needed.</div></div>`
      : `<div class="banner bad">${ICONS.warn}<div>Not enough free space here. You have <b>${fmtBytes(pf.freeBytes)}</b>, but need about <b>${fmtBytes(pf.outputBytes)}</b>. Pick a different folder or drive.</div></div>`;
    body = `
      ${warn}
      ${spaceBanner}
      <div class="kv">
        <div class="k">Title</div><div class="v">${esc(pf.updateInfo?.title || pf.baseInfo?.title || pf.contentId)}</div>
        <div class="k">Result size (about)</div><div class="v">${fmtBytes(pf.outputBytes)}</div>
        <div class="k">Estimated time</div><div class="v">~${fmtSeconds(pf.estimatedSeconds)}</div>
        <div class="k">Files from update</div><div class="v">${pf.filesOverridden + pf.filesAdded}</div>
      </div>
      <hr class="sep">
      <div class="row">
        <button class="btn secondary" id="pf-back">Back</button>
        <button class="btn" id="pf-start" ${pf.spaceOk ? '' : 'disabled'}>Start merge</button>
      </div>`;
  }
  App.innerHTML = `${dots(1, 2)}<div class="card"><h1>Ready to check</h1><p class="lead">We'll scan the files first - nothing is written yet.</p>${body}</div>`;
  const back = document.getElementById('pf-back'); if (back) back.onclick = () => { S.screen = 'pick'; S.preflight = null; render(); };
  const start = document.getElementById('pf-start'); if (start) start.onclick = startMerge;
}

// ---------------------------------------------------------------- 3. progress
async function startMerge() {
  const r = await api.post('/api/merge/start', { basePkg: S.pick.base, updatePkg: S.pick.update, outDir: S.pick.outDir, recompress: true, verify: false, format: S.pick.format });
  if (!r.started) { showToast("A merge is already running."); return; }
  S.screen = 'progress'; render();
  subscribeProgress();
}
function subscribeProgress() {
  if (S.es) S.es.close();
  S.es = new EventSource('/api/merge/stream');
  S.es.addEventListener('state', (ev) => { S.job = JSON.parse(ev.data); onJobUpdate(); });
}
function onJobUpdate() {
  const j = S.job;
  if (!j) return;
  if (j.status === 'done') { S.screen = 'done'; if (S.es) { S.es.close(); S.es = null; } render(); return; }
  if (j.status === 'failed') { S.screen = 'error'; if (S.es) { S.es.close(); S.es = null; } render(); return; }
  if (S.screen === 'progress') updateProgressDom(j); else render();
}
function renderProgress() {
  const j = S.job || { percent: 0, phaseLabel: 'Getting ready', status: 'running' };
  App.innerHTML = `
    ${dots(1, 2)}
    <div class="card">
      <h1>Merging...</h1>
      <p class="lead">You can leave this window open and do something else. Please don't turn off your PC.</p>
      <div class="progress-shell">
        <div class="progress-top"><div class="progress-pct" id="pg-pct">${Math.round(j.percent)}%</div></div>
        <div class="progress-track"><div class="progress-fill" id="pg-fill" style="width:${j.percent}%"></div></div>
        <div class="progress-label" id="pg-label">${esc(j.phaseLabel)}</div>
        <div class="progress-stats" id="pg-stats">${progressStats(j)}</div>
      </div>
      <hr class="sep">
      <button class="btn secondary" id="pg-cancel">Cancel</button>
      <details><summary>Show technical details</summary><pre class="log" id="pg-log">${esc((j.log || []).join('\n'))}</pre></details>
    </div>`;
  document.getElementById('pg-cancel').onclick = async () => { if (confirm('Stop the merge now? Any partial file will be deleted.')) await api.post('/api/merge/cancel'); };
}
function progressStats(j) {
  let s = `<span>Elapsed: ${fmtSeconds(j.elapsedSeconds)}</span>`;
  if (j.bytesPerSecond) s += `<span>Speed: ${fmtBytes(j.bytesPerSecond)}/s</span>`;
  if (j.etaSeconds != null) s += `<span>About ${fmtSeconds(j.etaSeconds)} left</span>`;
  return s;
}
function updateProgressDom(j) {
  const pct = document.getElementById('pg-pct'), fill = document.getElementById('pg-fill'), label = document.getElementById('pg-label'), stats = document.getElementById('pg-stats'), log = document.getElementById('pg-log');
  if (!pct) { renderProgress(); return; }
  pct.textContent = Math.round(j.percent) + '%';
  fill.style.width = j.percent + '%';
  label.textContent = j.phaseLabel;
  stats.innerHTML = progressStats(j);
  if (log) log.textContent = (j.log || []).join('\n');
}

// ---------------------------------------------------------------- 4. done
function renderDone() {
  const j = S.job || {};
  App.innerHTML = `
    ${dots(1, 2)}
    <div class="card center">
      <div class="bigicon good">${ICONS.check}</div>
      <h1>All done!</h1>
      <p class="lead">Your merged package is ready${(j.outputPath || '').endsWith('.pkgz') ? ' - copy it and your .pkgz reader to the console.' : '.'}</p>
      <div class="kv" style="text-align:left">
        <div class="k">Saved to</div><div class="v" style="word-break:break-all">${esc(basename(j.outputPath))}</div>
        <div class="k">Format</div><div class="v">${(j.outputPath || '').endsWith('.pkgz') ? '.pkgz' : '.pkg'}</div>
        <div class="k">Size</div><div class="v">${fmtBytes(j.outputBytes)}</div>
        <div class="k">Took</div><div class="v">${fmtSeconds(j.elapsedSeconds)}</div>
      </div>
      <div class="row" style="margin-top:16px">
        <button class="btn secondary" id="d-open">Open folder</button>
        <button class="btn" id="d-again">Merge another</button>
      </div>
    </div>`;
  document.getElementById('d-open').onclick = () => api.get('/api/open-folder?path=' + encodeURIComponent(j.outputPath || ''));
  document.getElementById('d-again').onclick = () => { S.pick.base = null; S.pick.update = null; S.pick.baseInfo = null; S.pick.updateInfo = null; S.preflight = null; S.job = null; S.screen = 'pick'; render(); };
}

// ---------------------------------------------------------------- 5. error
function renderError() {
  const j = S.job || {};
  App.innerHTML = `
    ${dots(1, 2)}
    <div class="card center">
      <div class="bigicon bad">${ICONS.x}</div>
      <h1>Something went wrong</h1>
      <p class="lead">${esc(j.error || 'The merge could not finish.')}</p>
      <div class="row">
        <button class="btn secondary" id="e-back">Back to start</button>
        <button class="btn" id="e-copy">Copy details</button>
      </div>
      <details><summary>Show technical details</summary><pre class="log">${esc((j.log || []).join('\n'))}</pre></details>
    </div>`;
  document.getElementById('e-back').onclick = () => { S.preflight = null; S.job = null; S.screen = 'pick'; render(); };
  document.getElementById('e-copy').onclick = async () => {
    const text = `PkgMerge error report\nversion: ${(await api.get('/api/version')).version}\nerror: ${j.error}\n\n${(j.log || []).join('\n')}`;
    try { await navigator.clipboard.writeText(text); } catch { const ta = document.createElement('textarea'); ta.value = text; document.body.appendChild(ta); ta.select(); document.execCommand('copy'); ta.remove(); }
    showToast('Copied. You can paste this into a forum post or bug report.');
  };
}

// ---------------------------------------------------------------- 6. settings
function renderSettings() {
  const s = S.settings;
  App.innerHTML = `
    <div class="card">
      <button class="btn ghost backbtn" id="s-back">${ICONS.back}<span>Back to menu</span></button>
      <h1>Settings</h1>
      <h2 style="margin-top:14px">Appearance</h2>
      <div class="seg" id="theme-seg">
        <button data-t="light" class="${s.theme === 'light' ? 'on' : ''}">Light</button>
        <button data-t="dark" class="${s.theme === 'dark' ? 'on' : ''}">Dark</button>
        <button data-t="auto" class="${s.theme !== 'light' && s.theme !== 'dark' ? 'on' : ''}">Match system</button>
      </div>
      <hr class="sep">
      <div class="settings-list">
        <div class="setting-row">
          <div><div class="setting-label">Anonymous usage reports</div><div class="setting-sub">Optional anonymous signals for selected package metadata and merge progress. Disable this any time.</div></div>
          <label class="switch"><input type="checkbox" id="tel-toggle" ${s.telemetryEnabled ? 'checked' : ''}><span class="track"><span class="thumb"></span></span></label>
        </div>
      </div>
      <hr class="sep">
      <p class="lead" style="margin-bottom:6px">FpkgZ keeps itself up to date automatically in the background, so you're always on the version that works correctly with your console.</p>
      <a class="linklike" href="https://github.com/${esc(window.__repo || '')}" target="https://github.com/R1y3n/PkgZ-Suite/" rel="noopener">View on GitHub</a>
      <hr class="sep">
      <button class="btn secondary" id="s-quit">Quit PkgMerge</button>
    </div>`;
  document.querySelectorAll('#theme-seg button').forEach(b => b.onclick = async () => {
    S.settings.theme = b.dataset.t; applyTheme(b.dataset.t); await api.post('/api/settings', { theme: b.dataset.t }); render();
  });
  document.getElementById('tel-toggle').onchange = async (e) => { S.settings.telemetryEnabled = e.target.checked; await api.post('/api/settings', { telemetryEnabled: e.target.checked }); };
  document.getElementById('s-back').onclick = () => { S.screen = S.job ? 'progress' : (S.preflight ? 'preflight' : 'pick'); render(); };
  document.getElementById('s-quit').onclick = async () => { await api.post('/api/quit'); window.close(); };
}

init();
