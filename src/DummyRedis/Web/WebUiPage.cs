namespace DummyRedis.Web;

/// <summary>The single-page web UI (vanilla HTML/CSS/JS, no external dependencies so it works offline).</summary>
public static class WebUiPage
{
    public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>DummyRedis</title>
<style>
:root {
  --bg: #f6f7f9; --panel: #ffffff; --text: #1c2024; --muted: #6b7280; --border: #e2e5e9;
  --accent: #d6342c; --accent-weak: #fde8e7; --sel: #eef2ff; --input: #ffffff; --code: #f3f4f6;
  --ok: #15803d; --warn: #b45309;
}
@media (prefers-color-scheme: dark) {
  :root { --bg: #111317; --panel: #1a1d23; --text: #e6e8eb; --muted: #9aa1ab; --border: #2c313a;
    --accent: #f0605a; --accent-weak: #3a1f1f; --sel: #23293a; --input: #14171c; --code: #14171c; --ok: #4ade80; --warn: #fbbf24; }
}
* { box-sizing: border-box; }
html, body { margin: 0; height: 100%; }
body { background: var(--bg); color: var(--text); font: 14px/1.45 system-ui, -apple-system, "Segoe UI", "Malgun Gothic", sans-serif; display: flex; flex-direction: column; }
header { display: flex; align-items: center; gap: 16px; padding: 8px 16px; background: var(--panel); border-bottom: 1px solid var(--border); flex-wrap: wrap; }
header h1 { font-size: 16px; margin: 0; display: flex; align-items: center; gap: 8px; }
header h1 .dot { width: 12px; height: 12px; border-radius: 3px; background: var(--accent); display: inline-block; }
header .stats { color: var(--muted); font-size: 12px; display: flex; gap: 14px; flex-wrap: wrap; }
nav { display: flex; gap: 4px; margin-left: auto; }
nav button { background: none; border: none; color: var(--muted); padding: 6px 12px; border-radius: 6px; cursor: pointer; font: inherit; }
nav button.active { background: var(--accent-weak); color: var(--accent); font-weight: 600; }
main { flex: 1; min-height: 0; display: flex; }
.view { display: none; flex: 1; min-height: 0; }
.view.active { display: flex; }
#browser { gap: 0; }
aside { width: 360px; max-width: 45vw; border-right: 1px solid var(--border); background: var(--panel); display: flex; flex-direction: column; min-height: 0; }
.toolbar { display: flex; gap: 6px; padding: 8px; border-bottom: 1px solid var(--border); flex-wrap: wrap; align-items: center; }
input, select, textarea { background: var(--input); color: var(--text); border: 1px solid var(--border); border-radius: 6px; padding: 5px 8px; font: inherit; }
textarea { font-family: ui-monospace, Consolas, monospace; font-size: 13px; width: 100%; }
button.btn { background: var(--panel); color: var(--text); border: 1px solid var(--border); border-radius: 6px; padding: 5px 10px; cursor: pointer; font: inherit; white-space: nowrap; }
button.btn:hover { border-color: var(--muted); }
button.primary { background: var(--accent); color: #fff; border-color: var(--accent); }
button.danger { color: var(--accent); }
button.small { padding: 2px 7px; font-size: 12px; }
#keylist { flex: 1; overflow: auto; }
.keyrow { display: flex; align-items: center; gap: 8px; padding: 5px 10px; border-bottom: 1px solid var(--border); cursor: pointer; }
.keyrow:hover { background: var(--sel); }
.keyrow.sel { background: var(--sel); box-shadow: inset 3px 0 var(--accent); }
.keyrow .name { flex: 1; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-family: ui-monospace, Consolas, monospace; font-size: 13px; }
.keyrow .ttl { color: var(--warn); font-size: 11px; }
.badge { font-size: 10px; text-transform: uppercase; padding: 1px 6px; border-radius: 4px; font-weight: 700; letter-spacing: .3px; background: var(--code); color: var(--muted); min-width: 48px; text-align: center; }
.t-string { color: #2563eb; } .t-list { color: #16a34a; } .t-hash { color: #9333ea; } .t-set { color: #ea580c; } .t-zset { color: #db2777; } .t-stream { color: #0891b2; }
.count { padding: 6px 10px; color: var(--muted); font-size: 12px; border-top: 1px solid var(--border); }
section.detail { flex: 1; min-width: 0; overflow: auto; padding: 16px 20px; }
.empty { color: var(--muted); padding: 40px; text-align: center; }
.kh { display: flex; align-items: center; gap: 10px; flex-wrap: wrap; margin-bottom: 4px; }
.kh h2 { margin: 0; font-size: 18px; font-family: ui-monospace, Consolas, monospace; word-break: break-all; }
.meta { color: var(--muted); font-size: 12px; display: flex; gap: 14px; flex-wrap: wrap; margin-bottom: 12px; }
.actions { display: flex; gap: 6px; flex-wrap: wrap; margin: 10px 0 14px; }
table { border-collapse: collapse; width: 100%; }
th, td { border-bottom: 1px solid var(--border); padding: 4px 6px; text-align: left; vertical-align: top; }
th { color: var(--muted); font-weight: 600; font-size: 12px; position: sticky; top: 0; background: var(--bg); }
td input { width: 100%; font-family: ui-monospace, Consolas, monospace; font-size: 13px; }
td.idx { color: var(--muted); width: 50px; font-size: 12px; }
pre { background: var(--code); border: 1px solid var(--border); border-radius: 6px; padding: 10px; overflow: auto; font-size: 13px; margin: 0; white-space: pre-wrap; word-break: break-all; }
.msg { margin-left: 8px; font-size: 12px; }
.msg.ok { color: var(--ok); } .msg.err { color: var(--accent); }
#console, #monitor, #info { flex-direction: column; padding: 12px 16px; gap: 8px; }
#out { flex: 1; overflow: auto; background: var(--code); border: 1px solid var(--border); border-radius: 6px; padding: 10px; font: 13px/1.4 ui-monospace, Consolas, monospace; white-space: pre-wrap; }
#out .cmd { color: var(--accent); }
.consolebar { display: flex; gap: 6px; }
.consolebar input#cmd { flex: 1; font-family: ui-monospace, Consolas, monospace; }
#mon { flex: 1; overflow: auto; background: var(--code); border: 1px solid var(--border); border-radius: 6px; font: 12px/1.5 ui-monospace, Consolas, monospace; padding: 6px 10px; }
#mon .e { color: var(--accent); }
#mon .tm { color: var(--muted); }
dialog { background: var(--panel); color: var(--text); border: 1px solid var(--border); border-radius: 10px; padding: 18px; width: min(520px, 92vw); }
dialog::backdrop { background: rgba(0,0,0,.4); }
dialog label { display: block; margin: 8px 0 3px; color: var(--muted); font-size: 12px; }
dialog input, dialog select, dialog textarea { width: 100%; }
.row { display: flex; gap: 8px; justify-content: flex-end; margin-top: 14px; }
@media (max-width: 760px) {
  main { flex-direction: column; }
  aside { width: 100%; max-width: none; height: 45vh; border-right: none; border-bottom: 1px solid var(--border); }
  nav { margin-left: 0; }
}
</style>
</head>
<body>
<header>
  <h1><span class="dot"></span>DummyRedis</h1>
  <div class="stats" id="stats"></div>
  <nav>
    <button data-view="browser" class="active">Browser</button>
    <button data-view="console">Console</button>
    <button data-view="monitor">Monitor</button>
    <button data-view="info">Info</button>
  </nav>
</header>
<main>
  <div class="view active" id="browser">
    <aside>
      <div class="toolbar">
        <select id="db" title="Database"></select>
        <input id="pattern" placeholder="pattern (e.g. user:*)" value="*" style="flex:1;min-width:120px">
        <select id="typeFilter" title="Type filter">
          <option value="">all types</option><option>string</option><option>list</option><option>hash</option>
          <option>set</option><option>zset</option><option>stream</option><option>ReJSON-RL</option>
          <option>vectorset</option><option>TSDB-TYPE</option><option>MBbloom--</option>
        </select>
      </div>
      <div class="toolbar">
        <button class="btn primary" id="newKey">+ New key</button>
        <button class="btn" id="refresh">Refresh</button>
        <label style="font-size:12px;color:var(--muted)"><input type="checkbox" id="auto"> auto</label>
        <span style="flex:1"></span>
        <button class="btn small" id="export" title="Download all keys of this DB as JSON">Export</button>
        <button class="btn small" id="import" title="Import keys from a JSON export">Import</button>
        <button class="btn small danger" id="flush" title="FLUSHDB">Flush</button>
        <input type="file" id="importFile" accept=".json,application/json" hidden>
      </div>
      <div id="keylist"></div>
      <div class="count" id="count"></div>
    </aside>
    <section class="detail" id="detail"><div class="empty">Select a key to view and edit it.</div></section>
  </div>
  <div class="view" id="console">
    <div id="out"></div>
    <div class="consolebar">
      <input id="cmd" placeholder="Type a Redis command, e.g. HSET user:1 name Alice  (↑/↓ history)" autocomplete="off">
      <select id="resp" title="Reply protocol"><option value="2">RESP2</option><option value="3">RESP3</option></select>
      <button class="btn primary" id="run">Run</button>
      <button class="btn" id="clearOut">Clear</button>
    </div>
  </div>
  <div class="view" id="monitor">
    <div class="consolebar">
      <input id="monFilter" placeholder="filter (substring)" style="flex:1">
      <button class="btn" id="monToggle">Pause</button>
      <button class="btn" id="monClear">Clear</button>
    </div>
    <div id="mon"></div>
  </div>
  <div class="view" id="info">
    <div class="consolebar"><button class="btn" id="infoRefresh">Refresh</button></div>
    <pre id="infoText" style="flex:1"></pre>
  </div>
</main>

<dialog id="dlg"><form method="dialog" id="dlgForm"></form></dialog>

<script>
const $ = s => document.querySelector(s);
const state = { db: 0, key: null, keyb64: null, data: null, history: [], hidx: -1, monPaused: false, monLines: [] };

async function api(path, opts = {}) {
  const res = await fetch(path, { headers: { 'Content-Type': 'application/json' }, ...opts });
  const text = await res.text();
  let body; try { body = text ? JSON.parse(text) : {}; } catch { body = { error: text }; }
  if (!res.ok) throw new Error(body.error || res.statusText);
  return body;
}
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
function fmtTtl(ms) {
  if (ms < 0) return '';
  const s = Math.round(ms / 1000);
  if (s < 60) return s + 's';
  if (s < 3600) return Math.floor(s / 60) + 'm ' + (s % 60) + 's';
  if (s < 86400) return Math.floor(s / 3600) + 'h ' + Math.floor(s % 3600 / 60) + 'm';
  return Math.floor(s / 86400) + 'd ' + Math.floor(s % 86400 / 3600) + 'h';
}
const typeClass = t => 't-' + t;

// ---------- header / navigation ----------
document.querySelectorAll('nav button').forEach(b => b.onclick = () => {
  document.querySelectorAll('nav button').forEach(x => x.classList.toggle('active', x === b));
  document.querySelectorAll('.view').forEach(v => v.classList.toggle('active', v.id === b.dataset.view));
  if (b.dataset.view === 'info') loadInfo();
  if (b.dataset.view === 'monitor') startMonitor();
  if (b.dataset.view === 'console') $('#cmd').focus();
});

async function loadServer() {
  try {
    const s = await api('/api/server');
    const keys = s.databases.reduce((a, d) => a + d.keys, 0);
    $('#stats').innerHTML = `<span>Redis ${esc(s.redisVersion)} compatible</span><span>port ${s.port}</span><span>${keys} keys</span>` +
      `<span>${esc(s.usedMemoryHuman)}</span><span>${s.clients} clients</span><span>${s.commands} cmds</span>` +
      `<span>${s.appendonly ? 'AOF on' : (s.save ? 'RDB save: ' + esc(s.save) : 'in-memory')}</span>`;
    const sel = $('#db'); const cur = state.db;
    sel.innerHTML = s.databases.map(d => `<option value="${d.index}">db${d.index}${d.keys ? ' (' + d.keys + ')' : ''}</option>`).join('');
    sel.value = cur;
    $('#infoText').textContent = s.info;
  } catch (e) { $('#stats').textContent = 'disconnected: ' + e.message; }
}

// ---------- key list ----------
async function loadKeys() {
  const p = new URLSearchParams({ db: state.db, pattern: $('#pattern').value || '*', type: $('#typeFilter').value });
  try {
    const r = await api('/api/keys?' + p);
    $('#keylist').innerHTML = r.keys.map(k => `<div class="keyrow${k.key === state.key ? ' sel' : ''}" data-key="${esc(k.key)}">` +
      `<span class="badge ${typeClass(k.type)}">${esc(k.type.length > 8 ? k.type.slice(0, 8) : k.type)}</span>` +
      `<span class="name" title="${esc(k.key)}">${esc(k.key)}</span>${k.ttlMs >= 0 ? `<span class="ttl">⏱ ${fmtTtl(k.ttlMs)}</span>` : ''}</div>`).join('');
    $('#count').textContent = `${r.total} key(s)` + (r.truncated ? ` — showing first ${r.keys.length}` : '');
    document.querySelectorAll('.keyrow').forEach(el => el.onclick = () => openKey(el.dataset.key));
  } catch (e) { $('#keylist').innerHTML = `<div class="empty">${esc(e.message)}</div>`; }
}

// ---------- key detail ----------
async function openKey(key) {
  state.key = key;
  document.querySelectorAll('.keyrow').forEach(el => el.classList.toggle('sel', el.dataset.key === key));
  try {
    state.data = await api('/api/key?' + new URLSearchParams({ db: state.db, key }));
    renderDetail();
  } catch (e) {
    $('#detail').innerHTML = `<div class="empty">${esc(e.message)}</div>`;
  }
}

function renderDetail(msg, ok = true) {
  const d = state.data;
  if (!d) { $('#detail').innerHTML = '<div class="empty">Select a key to view and edit it.</div>'; return; }
  let h = `<div class="kh"><span class="badge ${typeClass(d.type)}">${esc(d.type)}</span><h2>${esc(d.key)}</h2></div>`;
  h += `<div class="meta"><span>TTL: ${d.ttlMs < 0 ? 'none' : fmtTtl(d.ttlMs) + ' (' + d.ttlMs + ' ms)'}</span><span>encoding: ${esc(d.encoding)}</span>` +
       (d.size >= 0 ? `<span>${d.type === 'string' ? 'length' : 'elements'}: ${d.size}</span>` : '') + `<span>~${d.memory} bytes</span></div>`;
  h += `<div class="actions">` +
       (d.editable ? `<button class="btn primary" id="save">Save</button>` : '') +
       `<button class="btn" id="reload">Reload</button><button class="btn" id="ttlBtn">Set TTL</button>` +
       `<button class="btn" id="renameBtn">Rename</button><button class="btn danger" id="delBtn">Delete</button>` +
       `<span class="msg ${ok ? 'ok' : 'err'}" id="msg">${esc(msg || '')}</span></div>`;
  h += `<div id="editor">${renderEditor(d)}</div>`;
  $('#detail').innerHTML = h;
  $('#reload').onclick = () => openKey(state.key);
  $('#delBtn').onclick = deleteKey;
  $('#ttlBtn').onclick = setTtl;
  $('#renameBtn').onclick = renameKey;
  if ($('#save')) $('#save').onclick = saveKey;
  bindEditor(d);
}

function rowsTable(head, rows, addLabel) {
  return `<table><thead><tr>${head.map(x => `<th>${x}</th>`).join('')}<th style="width:40px"></th></tr></thead><tbody id="rows">${rows}</tbody></table>` +
         `<div class="actions"><button class="btn small" id="addRow">${addLabel}</button></div>`;
}
const inp = (v, cls = '') => `<input class="${cls}" value="${esc(v)}">`;

function renderEditor(d) {
  switch (d.type) {
    case 'string': {
      if (d.binary) return `<p class="msg err">Binary value (not valid UTF-8) — shown as base64, read-only here. Use the console to modify.</p><pre>${esc(d.base64)}</pre>`;
      let pretty = null; try { const j = JSON.parse(d.value); if (typeof j === 'object' && j) pretty = JSON.stringify(j, null, 2); } catch {}
      return `<textarea id="strval" rows="${Math.min(30, Math.max(6, (pretty || d.value).split('\n').length + 1))}">${esc(d.value)}</textarea>` +
        (pretty ? `<div class="actions"><button class="btn small" id="fmtJson">Format JSON</button></div>` : '');
    }
    case 'list': return rowsTable(['#', 'value'], d.value.map((v, i) => `<tr><td class="idx">${i}</td><td>${inp(v, 'v')}</td><td><button class="btn small danger del">✕</button></td></tr>`).join(''), '+ Add element');
    case 'set': return rowsTable(['member'], d.value.map(v => `<tr><td>${inp(v, 'v')}</td><td><button class="btn small danger del">✕</button></td></tr>`).join(''), '+ Add member');
    case 'hash': return rowsTable(['field', 'value', 'field TTL (ms)'], d.value.map(f => `<tr><td>${inp(f.field, 'f')}</td><td>${inp(f.value, 'v')}</td><td style="width:130px">${inp(f.ttlMs >= 0 ? f.ttlMs : '', 't')}</td><td><button class="btn small danger del">✕</button></td></tr>`).join(''), '+ Add field');
    case 'zset': return rowsTable(['score', 'member'], d.value.map(m => `<tr><td style="width:160px">${inp(m.score, 's')}</td><td>${inp(m.member, 'v')}</td><td><button class="btn small danger del">✕</button></td></tr>`).join(''), '+ Add member');
    case 'stream': {
      let h = `<table><thead><tr><th>ID</th><th>fields</th></tr></thead><tbody>` +
        d.value.map(e => `<tr><td style="white-space:nowrap;font-family:monospace">${esc(e.id)}</td><td><pre>${esc(JSON.stringify(e.fields, null, 1))}</pre></td></tr>`).join('') + `</tbody></table>`;
      if (d.groups && d.groups.length) h += `<h3>Consumer groups</h3><pre>${esc(JSON.stringify(d.groups, null, 2))}</pre>`;
      h += `<div class="actions"><input id="xfields" placeholder='field value [field value ...]' style="flex:1"><button class="btn" id="xadd">XADD *</button></div>`;
      return h;
    }
    case 'ReJSON-RL': return `<textarea id="jsonval" rows="20">${esc(JSON.stringify(d.value, null, 2))}</textarea>`;
    default: return `<p class="meta">Read-only view. Use the console to modify this type.</p><pre>${esc(typeof d.value === 'string' ? d.value : JSON.stringify(d.value, null, 2))}</pre>`;
  }
}

function bindEditor(d) {
  document.querySelectorAll('.del').forEach(b => b.onclick = () => b.closest('tr').remove());
  const add = $('#addRow');
  if (add) add.onclick = () => {
    const tr = document.createElement('tr');
    const cells = { list: `<td class="idx">new</td><td>${inp('', 'v')}</td>`, set: `<td>${inp('', 'v')}</td>`,
      hash: `<td>${inp('', 'f')}</td><td>${inp('', 'v')}</td><td>${inp('', 't')}</td>`, zset: `<td>${inp('0', 's')}</td><td>${inp('', 'v')}</td>` }[d.type];
    tr.innerHTML = cells + `<td><button class="btn small danger del">✕</button></td>`;
    tr.querySelector('.del').onclick = () => tr.remove();
    $('#rows').appendChild(tr);
    tr.querySelector('input').focus();
  };
  if ($('#fmtJson')) $('#fmtJson').onclick = () => { $('#strval').value = JSON.stringify(JSON.parse($('#strval').value), null, 2); };
  if ($('#xadd')) $('#xadd').onclick = async () => {
    const r = await api('/api/command', { method: 'POST', body: JSON.stringify({ db: state.db, line: `XADD ${quote(state.key)} * ${$('#xfields').value}` }) });
    if (r.json && r.json.error) renderDetail(r.json.error, false); else { await openKey(state.key); renderDetail('added ' + r.output); }
  };
}
const quote = s => '"' + s.replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"';

function collectValue(d) {
  const rows = [...document.querySelectorAll('#rows tr')];
  switch (d.type) {
    case 'string': return $('#strval').value;
    case 'list': case 'set': return rows.map(r => r.querySelector('.v').value);
    case 'hash': return rows.map(r => ({ field: r.querySelector('.f').value, value: r.querySelector('.v').value, ttlMs: r.querySelector('.t').value ? Number(r.querySelector('.t').value) : -1 }));
    case 'zset': return rows.map(r => ({ score: r.querySelector('.s').value, member: r.querySelector('.v').value }));
    case 'ReJSON-RL': return JSON.stringify(JSON.parse($('#jsonval').value));
  }
}

async function saveKey() {
  const d = state.data;
  try {
    const value = collectValue(d);
    const r = await api('/api/key', { method: 'PUT', body: JSON.stringify({ db: state.db, keyb64: d.keyb64, type: d.type, value }) });
    if (r.deleted) { state.data = null; renderDetail(); loadKeys(); return; }
    state.data = r; renderDetail('saved'); loadKeys(); loadServer();
  } catch (e) { renderDetail(e.message, false); }
}

async function deleteKey() {
  if (!confirm('Delete key "' + state.data.key + '"?')) return;
  await api('/api/key?' + new URLSearchParams({ db: state.db, keyb64: state.data.keyb64 }), { method: 'DELETE' });
  state.key = null; state.data = null; renderDetail(); loadKeys(); loadServer();
}

function dialog(html, onOk) {
  const f = $('#dlgForm');
  f.innerHTML = html + `<div class="row"><button class="btn" value="cancel">Cancel</button><button class="btn primary" value="ok" id="dlgOk">OK</button></div>`;
  const dlg = $('#dlg');
  dlg.onclose = async () => { if (dlg.returnValue === 'ok') { try { await onOk(f); } catch (e) { alert(e.message); } } };
  dlg.showModal();
  const first = f.querySelector('input,textarea,select'); if (first) first.focus();
}

function setTtl() {
  dialog(`<h3>Set TTL</h3><label>TTL in seconds (empty or -1 = persist)</label><input name="ttl" value="${state.data.ttlMs >= 0 ? Math.round(state.data.ttlMs / 1000) : ''}">`, async f => {
    const v = f.ttl.value.trim(); const ttlMs = v === '' || Number(v) < 0 ? -1 : Math.round(Number(v) * 1000);
    await api('/api/key/ttl', { method: 'POST', body: JSON.stringify({ db: state.db, keyb64: state.data.keyb64, ttlMs }) });
    await openKey(state.key); loadKeys();
  });
}

function renameKey() {
  dialog(`<h3>Rename key</h3><label>New name</label><input name="nk" value="${esc(state.data.key)}">`, async f => {
    await api('/api/key/rename', { method: 'POST', body: JSON.stringify({ db: state.db, keyb64: state.data.keyb64, newKey: f.nk.value }) });
    state.key = f.nk.value; await openKey(state.key); loadKeys();
  });
}

$('#newKey').onclick = () => dialog(`<h3>New key</h3><label>Key</label><input name="k" required>
  <label>Type</label><select name="t"><option>string</option><option>list</option><option>hash</option><option>set</option><option>zset</option><option value="ReJSON-RL">json</option></select>
  <label>Value (string: text · list/set: one item per line · hash: field=value per line · zset: score member per line · json: JSON)</label><textarea name="v" rows="6"></textarea>
  <label>TTL seconds (optional)</label><input name="ttl">`, async f => {
  const t = f.t.value, lines = f.v.value.split('\n').filter(x => x.length);
  let value;
  if (t === 'string' || t === 'ReJSON-RL') value = f.v.value;
  else if (t === 'list' || t === 'set') value = lines;
  else if (t === 'hash') value = lines.map(l => { const i = l.indexOf('='); return { field: i < 0 ? l : l.slice(0, i), value: i < 0 ? '' : l.slice(i + 1) }; });
  else value = lines.map(l => { const i = l.indexOf(' '); return { score: l.slice(0, i), member: l.slice(i + 1) }; });
  const ttl = f.ttl.value.trim();
  await api('/api/key', { method: 'PUT', body: JSON.stringify({ db: state.db, key: f.k.value, type: t, value, ttlMs: ttl ? Math.round(Number(ttl) * 1000) : null }) });
  await loadKeys(); openKey(f.k.value); loadServer();
});

$('#db').onchange = () => { state.db = Number($('#db').value); state.key = null; state.data = null; renderDetail(); loadKeys(); };
$('#pattern').onkeydown = e => { if (e.key === 'Enter') loadKeys(); };
$('#typeFilter').onchange = loadKeys;
$('#refresh').onclick = () => { loadKeys(); loadServer(); if (state.key) openKey(state.key); };
$('#flush').onclick = async () => { if (!confirm(`FLUSHDB on db${state.db}?`)) return; await api('/api/flushdb', { method: 'POST', body: JSON.stringify({ db: state.db }) }); state.data = null; renderDetail(); loadKeys(); loadServer(); };
$('#export').onclick = () => { location.href = '/api/export?db=' + state.db; };
$('#import').onclick = () => $('#importFile').click();
$('#importFile').onchange = async e => {
  const file = e.target.files[0]; if (!file) return;
  const data = JSON.parse(await file.text());
  const r = await api('/api/import', { method: 'POST', body: JSON.stringify({ db: state.db, keys: data.keys || data }) });
  alert(`Imported ${r.imported} key(s)` + (r.errors.length ? `\nErrors:\n${r.errors.join('\n')}` : ''));
  e.target.value = ''; loadKeys(); loadServer();
};
setInterval(() => { if ($('#auto').checked && document.visibilityState === 'visible') { loadKeys(); loadServer(); } }, 2000);

// ---------- console ----------
async function runCmd() {
  const line = $('#cmd').value.trim(); if (!line) return;
  state.history.push(line); state.hidx = state.history.length; $('#cmd').value = '';
  const out = $('#out');
  out.insertAdjacentHTML('beforeend', `<div class="cmd">db${state.db}&gt; ${esc(line)}</div>`);
  try {
    const r = await api('/api/command', { method: 'POST', body: JSON.stringify({ db: state.db, line, resp: Number($('#resp').value) }) });
    out.insertAdjacentHTML('beforeend', `<div>${esc(r.output)}</div>`);
    if (r.db !== state.db) { state.db = r.db; $('#db').value = r.db; loadKeys(); }
  } catch (e) { out.insertAdjacentHTML('beforeend', `<div class="cmd">${esc(e.message)}</div>`); }
  out.scrollTop = out.scrollHeight;
  loadServer();
}
$('#run').onclick = runCmd;
$('#clearOut').onclick = () => $('#out').innerHTML = '';
$('#cmd').onkeydown = e => {
  if (e.key === 'Enter') runCmd();
  else if (e.key === 'ArrowUp' && state.hidx > 0) { state.hidx--; $('#cmd').value = state.history[state.hidx]; e.preventDefault(); }
  else if (e.key === 'ArrowDown') { state.hidx = Math.min(state.history.length, state.hidx + 1); $('#cmd').value = state.history[state.hidx] || ''; e.preventDefault(); }
};

// ---------- monitor ----------
let es = null;
function startMonitor() {
  if (es) return;
  es = new EventSource('/api/monitor');
  es.onmessage = ev => {
    if (state.monPaused) return;
    const m = JSON.parse(ev.data);
    const text = m.args.map(a => /[\s"]/.test(a) || a === '' ? JSON.stringify(a) : a).join(' ');
    const f = $('#monFilter').value;
    if (f && !text.toLowerCase().includes(f.toLowerCase())) return;
    const t = new Date(m.time).toLocaleTimeString();
    const div = document.createElement('div');
    div.innerHTML = `<span class="tm">${t} [${m.db} ${esc(m.client)}${m.name ? ' ' + esc(m.name) : ''}]</span> ${esc(text)}` + (m.error ? ` <span class="e">→ ${esc(m.error)}</span>` : '');
    const mon = $('#mon'); const atBottom = mon.scrollTop + mon.clientHeight >= mon.scrollHeight - 20;
    mon.appendChild(div);
    while (mon.childNodes.length > 2000) mon.removeChild(mon.firstChild);
    if (atBottom) mon.scrollTop = mon.scrollHeight;
  };
}
$('#monToggle').onclick = () => { state.monPaused = !state.monPaused; $('#monToggle').textContent = state.monPaused ? 'Resume' : 'Pause'; };
$('#monClear').onclick = () => $('#mon').innerHTML = '';

// ---------- info ----------
async function loadInfo() { const r = await api('/api/command', { method: 'POST', body: JSON.stringify({ db: state.db, line: 'INFO everything' }) }); $('#infoText').textContent = r.output; }
$('#infoRefresh').onclick = loadInfo;

loadServer().then(loadKeys);
</script>
</body>
</html>
""";
}
