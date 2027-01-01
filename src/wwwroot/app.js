// Oberfläche ohne Baukasten: Der Dienst rechnet, hier wird nur angezeigt und bedient.
const $ = (s, r = document) => r.querySelector(s);
const esc = v => String(v ?? '').replace(/[&<>"']/g, c => '&#' + c.charCodeAt(0) + ';');
const num = (v, d = 1) => v == null ? '–' : v.toLocaleString('de-DE', { minimumFractionDigits: d, maximumFractionDigits: d });
const watt = v => v == null ? '–' : num(Math.round(v), 0) + ' W';
const kwh = (v, d = 1) => v == null ? '–' : num(v, d) + ' kWh';
const parse = t => { t = t.trim().replace(',', '.'); return t === '' ? null : Number(t); };
const field = v => v == null ? '' : String(Math.round(v * 100) / 100).replace('.', ',');
const clock = t => t.slice(11, 16);          // Zeiten kommen in Ortszeit des Dienstes, nicht des Browsers
const view = $('#view');

let S = null, tab = (() => { try { const t = sessionStorage.getItem('sc-tab'); sessionStorage.removeItem('sc-tab'); return t || 'home'; } catch { return 'home'; } })(), desktop = false, timer = 0;
// Farben: „dark“, „light“ oder „auto“ (wie das Gerät). Die Einstellung liegt beim Dienst, die Kopie im Browser verhindert ein Aufblitzen beim Laden.
const light = matchMedia('(prefers-color-scheme:light)');
let theme = 'dark'; try { theme = localStorage.getItem('sc-theme') || 'dark'; } catch { /* nicht erlaubt */ }
function paint(t = theme) {
  if (t !== theme) { theme = t; try { localStorage.setItem('sc-theme', t); } catch { /* nicht erlaubt */ } }
  document.documentElement.dataset.theme = t === 'light' || t === 'auto' && light.matches ? 'light' : 'dark';
}
paint(); light.addEventListener('change', () => paint());
const MODE_INFO = {
  ccu: ['<path d="M4.5 12a7.5 7.5 0 0 1 13-5.1L20 9.4M20 4.5v4.9h-4.9M19.5 12a7.5 7.5 0 0 1-13 5.1L4 14.6M4 19.5v-4.9h4.9"/>', 'CCU regelt selbst'],
  plan: ['<circle cx="12" cy="12" r="8.5"/><path d="M12 7.2V12l3.2 2"/>', 'Lädt nach Strompreis'],
  charge: ['<rect x="3" y="7" width="15.5" height="10" rx="2.2"/><path d="M21.2 10.6v2.8M11.6 8.9L8.6 12.4h4.2l-3 3.4"/>', 'Jetzt aus dem Netz'],
  hold: ['<rect x="3" y="7" width="15.5" height="10" rx="2.2"/><path d="M21.2 10.6v2.8M9.2 10v4M12.3 10v4"/>', 'Speicher schonen'],
};
const MODES = { ccu: 'Automatisch', plan: 'Ladeautomatik', charge: 'Laden', hold: 'Halten' };
const TABS = { home: 'Übersicht', prices: 'Strompreise', history: 'Verlauf', solar: 'Solar', control: 'Steuern', setup: 'Einstellungen', help: 'Hilfe' };
const ASIDE = ['setup', 'help'];             // am Handy oben rechts statt in der Leiste
const ICON = {
  home: '<path d="M3 11l9-8 9 8M5 9.5V20h14V9.5M10 20v-6h4v6"/>',
  prices: '<circle cx="12" cy="12" r="9"/><path d="M15.5 8.6A4.5 4.5 0 1 0 15.5 15.4M6.8 10.8h6M6.8 13.4h5"/>',
  history: '<path d="M4 20h16M6.5 20v-6M12 20V5M17.5 20v-10"/>',
  solar: '<circle cx="12" cy="12" r="4"/><path d="M12 3v2M12 19v2M3 12h2M19 12h2M5.6 5.6L7 7M17 17l1.4 1.4M5.6 18.4L7 17M17 7l1.4-1.4"/>',
  control: '<path d="M4 7h9M17 7h3M4 17h3M11 17h9"/><circle cx="15" cy="7" r="2"/><circle cx="9" cy="17" r="2"/>',
  setup: '<circle cx="12" cy="12" r="3"/><path d="M12 2.8v3M12 18.2v3M2.8 12h3M18.2 12h3M5.5 5.5l2.1 2.1M16.4 16.4l2.1 2.1M5.5 18.5l2.1-2.1M16.4 7.6l2.1-2.1"/><circle cx="12" cy="12" r="6.4"/>',
  help: '<circle cx="12" cy="12" r="9"/><path d="M9.4 9.3a2.7 2.7 0 1 1 3.9 2.5c-.9.5-1.3 1-1.3 2M12 17v.01"/>',
};
const icon = k => `<svg viewBox="0 0 24 24" aria-hidden="true">${ICON[k]}</svg>`;

async function api(path, body, method) {
  let r;
  try {
    r = await fetch('api/' + path, body !== undefined || method
      ? { method: method || 'POST', headers: { 'Content-Type': 'application/json', 'X-Smart-Control': '1' }, body: body === undefined ? undefined : JSON.stringify(body) } : undefined);
  } catch { throw new Error('Das Programm antwortet nicht. Läuft es noch?'); }
  let j = null;
  try { j = await r.json(); } catch { /* keine Daten */ }
  if (!r.ok) throw new Error(j?.error || `Fehler ${r.status}`);
  return j;
}

/** Rückfrage. Liefert den Schlüssel des gedrückten Knopfs, beim Abbrechen null. */
function ask(title, text, buttons) {
  const d = $('#ask');
  $('h2', d).textContent = title;
  $('.text', d).textContent = text;
  $('.buttons', d).innerHTML = '<button class="btn" value="">Abbrechen</button>' + buttons.map(([k, t], i) => `<button class="btn ${i === buttons.length - 1 ? 'main' : ''}" value="${k}">${esc(t)}</button>`).join('');
  d.returnValue = '';
  d.showModal();
  return new Promise(ok => d.addEventListener('close', () => ok(d.returnValue || null), { once: true }));
}

/** Führt etwas aus und zeigt das Ergebnis neben dem Knopf. */
async function act(button, out, work) {
  if (button) button.disabled = true;
  if (out) { out.className = 'muted'; out.textContent = 'Einen Moment …'; }
  try { const t = await work(); if (out) out.textContent = t || ''; return true; }
  catch (e) { if (out) { out.className = 'warn'; out.textContent = e.message; } else notice(e.message); return false; }
  finally { if (button) button.disabled = false; }
}
let noticeUntil = 0;
function notice(t) { noticeUntil = Date.now() + 8000; $('#alert').textContent = t; $('#alert').hidden = false; }

// ------------------------------------------------------------------ Rahmen

$('#tabs').innerHTML = Object.entries(TABS).map(([k, t]) => `<button role="tab" data-tab="${k}" class="${ASIDE.includes(k) ? 'aside' : ''}">${icon(k)}<span>${t}</span></button>`).join('');
$('#more').innerHTML = ASIDE.map(k => `<button data-tab="${k}" aria-label="${TABS[k]}" title="${TABS[k]}">${icon(k)}</button>`).join('');
for (const bar of [$('#tabs'), $('#more')]) bar.addEventListener('click', e => { const b = e.target.closest('button'); if (b) { open(b.dataset.tab); scrollTo(0, 0); } });
const wide = matchMedia('(min-width:1000px)');
wide.addEventListener('change', () => open(tab));

function open(t) {
  tab = wide.matches && t === 'home' ? 'prices' : t;
  document.body.classList.toggle('at-home', tab === 'home');
  for (const b of $('#tabs').children) { const on = b.dataset.tab === tab; b.setAttribute('aria-selected', on); }
  for (const b of $('#more').children) b.setAttribute('aria-pressed', b.dataset.tab === tab);
  hideTip();
  if (!S) return;
  if (tab === 'help') { help(); return; }
  if (!S.known) { welcome(); return; }
  view.innerHTML = '';
  ({ prices, history, solar, control, setup })[tab]?.();
}

let helpText = null;
async function help() {
  try { if (!helpText) { const r = await fetch('help.html'); if (!r.ok) throw 0; helpText = await r.text(); } } catch { view.innerHTML = '<p class="warn">Die Hilfe ließ sich nicht laden.</p>'; return; }
  if (tab === 'help') view.innerHTML = `<div class="help">${helpText}</div>`;
}

async function tick() {
  clearTimeout(timer);
  if (!document.hidden) {
    try {
      const r = await api('state');
      const before = S;
      // Nach einem Update läuft hier noch die alte Oberfläche: neu laden, aber nicht mitten in einer Eingabe
      if (before && before.version !== r.engine.version) {
        if (!$('#ask').open && !document.activeElement?.matches('input,select')) { try { sessionStorage.setItem('sc-tab', tab); } catch { /* nicht erlaubt */ } location.reload(); return; }
        r.engine.version = before.version;   // beim nächsten Durchlauf erneut versuchen
      }
      S = r.engine; desktop = r.desktop; paint(r.theme); document.body.classList.toggle('addon', !!r.addon);
      showState();
      if (!before || before.known !== S.known) open(tab);
      else if (before.mode !== S.mode || before.modeText !== S.modeText) { if (tab === 'prices') loadPrices(); }
      if (!S.known && tab !== 'help' && before && before.searching !== S.searching) welcome();
      if (S.testing || before?.testing) { const p = $('#testText'); if (p) p.textContent = S.test || ''; }
    } catch (e) { setStatus('bad', e.message); }
  }
  timer = setTimeout(tick, 3000);
}
document.addEventListener('visibilitychange', () => { if (!document.hidden) tick(); });

function setStatus(kind, text) { $('#status .dot').className = 'dot ' + kind; $('#status span').textContent = text; }

function showState() {
  const s = S;
  setStatus(s.fresh ? 'ok' : s.known ? 'bad' : '', s.fresh ? s.time : s.known ? 'CCU antwortet nicht' : 'Keine CCU');
  $('#version').textContent = 'Version ' + s.version;
  const alert = s.modeWarn ? s.modeText : s.winter.warn ? s.winter.text : s.saveError ? 'Einstellungen ließen sich nicht speichern: ' + s.saveError : '';
  if (alert) { $('#alert').textContent = alert; $('#alert').hidden = false; } else if (Date.now() > noticeUntil) $('#alert').hidden = true;
  $('#home').hidden = !s.known;
  $('#vPv').textContent = watt(s.pv);
  $('#vHouse').textContent = watt(s.house);
  $('#lGrid').textContent = s.grid == null ? 'Netz' : s.grid < -5 ? 'Einspeisung' : 'Netzbezug';
  $('#vGrid').textContent = watt(s.grid == null ? null : Math.abs(s.grid));
  $('#vCcu').textContent = watt(s.output);
  $('#vTemp').textContent = s.temp == null ? '' : num(s.temp, 0) + ' °C';
  const charging = s.batteryW < -20 && s.pv < -s.batteryW - 50;
  $('#flowPv').toggleAttribute('hidden', !(s.pv > 5));
  $('#flowHouse').toggleAttribute('hidden', !(s.output > 5 || s.grid > 5));
  $('#flowIn').toggleAttribute('hidden', !(s.grid > 5 && (charging || !(s.output > 5))));
  $('#flowOut').toggleAttribute('hidden', !(s.grid < -5));
  const many = s.batteries.length > 1;
  $('#vPvEach').innerHTML = many ? s.batteries.map(b => `<span>${esc(b.name)}</span><span>${watt(b.pv)}</span>`).join('') : '';
  const flow = w => w < -5 ? 'lädt mit ' + watt(-w) : w > 5 ? 'entlädt mit ' + watt(w) : 'in Ruhe';
  $('#total').innerHTML = s.soc == null ? '' : `<b>${num(s.soc, 0)} %${s.storedKwh == null ? '' : ' = ' + kwh(s.storedKwh)}</b><p>${esc(flow(s.batteryW))}${s.until ? ', reicht bis ca. ' + esc(s.until) + ' Uhr' : ''}</p>`;
  const short = w => w < -5 ? 'lädt ' + watt(-w) : w > 5 ? 'entlädt ' + watt(w) : 'in Ruhe';
  $('#batteries').innerHTML = s.batteries.length ? `<div class="bat head" role="row"><span role="columnheader">Speicher</span><span role="columnheader">Ladestand</span><span role="columnheader">Leistung</span><span role="columnheader">Module</span></div>` + s.batteries.map(b => `<div class="bat" role="row"><span role="cell" title="${esc(b.name)}">${esc(b.name)}</span><span role="cell"><b>${num(b.soc, 0)} %</b>${b.size ? `<small>${num(b.kwh)} von ${num(b.size)} kWh</small>` : ''}</span><span role="cell">${esc(short(b.dc))}</span><span role="cell">${watt(b.pv)}</span>
    <div class="bar"><i style="width:${Math.max(0, Math.min(100, b.soc))}%"></i></div></div>`).join('') : '';
  const m = $('#modeText'); if (m) { m.textContent = s.modeText; m.className = s.modeWarn ? 'warn' : 'muted'; m.hidden = s.mode === 'plan' && !s.modeWarn; }
  document.querySelectorAll('.modes button').forEach(b => b.setAttribute('aria-checked', b.dataset.mode === s.mode));
}

function welcome() {
  document.body.classList.remove('at-home');
  if ($('#find') && !S.searching && !view.dataset.searching) return;
  view.dataset.searching = S.searching ? '1' : '';
  view.innerHTML = `<div class="welcome"><h2>Willkommen!</h2>
    <p>${S.searching ? 'Ich suche deine CCU im Heimnetz. Das dauert bis zu einer Minute.' : 'Zuerst braucht das Programm deine CCU. Sie muss im selben Heimnetz sein.'}</p>
    <div class="row" style="justify-content:center"><button class="btn main" id="find" ${S.searching ? 'disabled' : ''}>CCU im Heimnetz suchen</button></div>
    <form id="byIp"><label class="field"><span>Oder die IP-Adresse eintragen</span><input name="host" placeholder="192.168.178.50" inputmode="decimal" autocomplete="off"></label>
    <div class="row" style="justify-content:center"><button class="btn">Verbinden</button></div></form><p id="findText" class="muted"></p></div>`;
  $('#find').onclick = e => act(e.target, $('#findText'), async () => {
    const r = await api('scan', {});
    return r.found ? 'Gefunden!' : 'Keine CCU gefunden. Trage die IP-Adresse ein, sie steht in deinem Router.';
  }).then(tick);
  $('#byIp').onsubmit = e => { e.preventDefault(); act(e.submitter, $('#findText'), async () => { await api('ccus', { host: e.target.host.value }); return 'Verbunden.'; }).then(tick); };
}

// ------------------------------------------------------------------ Diagramme

const tip = $('#tip');
function showTip(html, x, y) {
  tip.innerHTML = html; tip.hidden = false;
  const w = tip.offsetWidth, h = tip.offsetHeight;
  tip.style.left = scrollX + Math.max(8, Math.min(document.documentElement.clientWidth - w - 8, x - w / 2)) + 'px';
  tip.style.top = scrollY + (y - h - 16 < 60 ? y + 20 : y - h - 16) + 'px';
}
// Angetippt bleibt das Fenster offen und scrollt mit, bis man woanders tippt. Beim Darüberfahren mit der Maus folgt es dem Zeiger.
let pinned = null;
function hideTip() { tip.hidden = true; if (pinned) { const p = pinned; pinned = null; p.clear(); } }
document.addEventListener('scroll', () => { if (!pinned) hideTip(); }, { passive: true });
document.addEventListener('pointerdown', e => { if (pinned && !pinned.host.contains(e.target)) hideTip(); });
document.addEventListener('keydown', e => { if (e.key === 'Escape') hideTip(); });

/** Runde Achsenschritte zwischen a und b. */
function steps(a, b, count = 4) {
  const raw = (b - a) / count || 1, mag = 10 ** Math.floor(Math.log10(raw)), s = [1, 2, 2.5, 5, 10].find(f => f * mag >= raw) * mag;
  const list = [];
  for (let v = Math.ceil(a / s - 1e-9) * s; v <= b + 1e-9; v += s) list.push(Math.abs(v) < 1e-9 ? 0 : v);
  return list;
}

/** Zeichnet in der echten Breite, damit Schrift und Linien auf dem Handy nicht schrumpfen. */
function plot(host, height, draw, tipAt, count) {
  host.className = 'chart'; host.tabIndex = 0;
  const L = 40, R = 8, T = 10, B = 24;
  let last = 0, at = -1;
  const render = () => {
    const w = host.clientWidth; if (!w || w === last) return; last = w; if (pinned?.host === host) hideTip();
    host.innerHTML = `<svg viewBox="0 0 ${w} ${height}" role="img" aria-label="${esc(host.dataset.label || 'Diagramm')}">${draw({ w, h: height, L, R, T, B, iw: w - L - R, ih: height - T - B })}<line class="cross" y1="${T}" y2="${height - B}" stroke="var(--text)" stroke-opacity=".5" visibility="hidden"/></svg>`;
  };
  render();
  new ResizeObserver(render).observe(host);
  const mark = (i, y) => {
    at = i; const iw = last - L - R, box = host.getBoundingClientRect(), x = L + iw * (i + .5) / count, c = $('.cross', host);
    c.setAttribute('x1', x); c.setAttribute('x2', x); c.setAttribute('visibility', 'visible');
    showTip(tipAt(i), box.left + x, y ?? box.top + 20);
  };
  const clear = () => $('.cross', host)?.setAttribute('visibility', 'hidden');
  const off = () => { clear(); hideTip(); };
  const index = e => { const box = host.getBoundingClientRect(), i = Math.floor((e.clientX - box.left - L) / (last - L - R) * count); return i >= 0 && i < count ? i : -1; };
  const here = () => pinned?.host === host;
  let down = false, was = -1;
  host.onpointermove = e => { if (here() && !down) return; const i = index(e); if (i >= 0) mark(i, e.clientY); else if (!here()) off(); };
  host.onpointerdown = e => { down = true; was = here() ? at : -1; const i = index(e); if (i >= 0) mark(i, e.clientY); };
  host.onpointerup = e => { down = false; const i = index(e); if (i < 0 || i === was) { off(); return; } pinned = { host, clear }; };
  host.onpointercancel = () => { down = false; if (!here()) off(); };   // der Finger scrollt die Seite
  host.onpointerleave = () => { down = false; if (!here()) off(); };
  host.onblur = () => { if (!here()) off(); };
  host.onkeydown = e => { if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') { e.preventDefault(); mark(Math.max(0, Math.min(count - 1, at + (e.key === 'ArrowRight' ? 1 : -1)))); } if (e.key === 'Escape') off(); };
}
const yAxis = (c, a, b, unit, d = 0) => { const y = v => c.T + c.ih * (1 - (v - a) / (b - a || 1)); return { y, svg: steps(a, b).map(v => `<line class="gridline" x1="${c.L}" x2="${c.w - c.R}" y1="${y(v)}" y2="${y(v)}"/><text x="${c.L - 6}" y="${y(v) + 4}" text-anchor="end">${num(v, Number.isInteger(v) ? 0 : d || 1)}</text>`).join('') + `<text x="${c.L}" y="${c.T - 1}" dy="-1" text-anchor="start" style="font-size:11px">${unit}</text>` }; };

// ------------------------------------------------------------------ Strompreise

let P = null, C = null;
const KIND = { charge: 'Netzstrom kaufen', hold: 'Speicher halten', use: 'Speicher nutzen', '': 'Nichts geplant' };

async function prices() {
  view.innerHTML = '<p class="muted">Lade Strompreise …</p>';
  try { C = await api('settings'); } catch (e) { view.innerHTML = `<p class="warn">${esc(e.message)}</p>`; return; }
  if (tab !== 'prices') return;
  const opt = (v, t, cur) => `<option value="${v}" ${String(v) === String(cur) ? 'selected' : ''}>${t}</option>`;
  const hour = cur => Array.from({ length: 24 }, (_, i) => opt(i, String(i).padStart(2, '0') + ':00', cur)).join('');
  view.innerHTML = `<h2>Betriebsart</h2>
    <div class="modes" role="radiogroup" aria-label="Betriebsart">${Object.entries(MODES).map(([k, t]) => `<button role="radio" data-mode="${k}" aria-checked="${S.mode === k}"><svg viewBox="0 0 24 24" aria-hidden="true">${MODE_INFO[k][0]}</svg><b>${t}</b><small>${MODE_INFO[k][1]}</small></button>`).join('')}</div>
    <p id="modeText" class="${S.modeWarn ? 'warn' : 'muted'}" ${S.mode === 'plan' && !S.modeWarn ? 'hidden' : ''}>${esc(S.modeText)}</p>
    <h3 id="pHead">Lade Strompreise …</h3><p id="pNote"></p><details id="pWhy" class="slim" hidden><summary>So wurde gerechnet</summary><p id="pMore" class="muted"></p></details>
    <div id="pStats" class="stats"></div><div id="pChart" data-label="Strompreise der kommenden 24 Stunden"></div><div id="pLegend" class="legend"></div>
    <div id="pTimes" class="times"></div><p id="pSun" class="muted"></p>
    <div class="row" id="pApplyRow" hidden><button class="btn" id="pApply">Diesen Vorschlag einmal übernehmen</button><span id="pApplyText" class="muted" role="status"></span></div>
    <h3>Einstellungen zum Laden</h3><form id="pForm">
      <div class="fields">
        <label class="field"><span>Laden aus dem Netz</span><select name="priceHours">${opt(0, 'Nach Bedarf', C.priceHours)}${Array.from({ length: 8 }, (_, i) => opt(i + 1, i ? `${i + 1} günstigste Stunden` : 'Günstigste Stunde', C.priceHours)).join('')}</select><small>„Nach Bedarf“ rechnet mit Verbrauch, Sonne und Ladestand.</small></label>
        <label class="field"><span>Preisabstand (ct/kWh)</span><input name="priceSpread" inputmode="decimal" placeholder="wird berechnet" value="${field(C.priceSpread)}"><small>So viel teurer muss es sein, damit der Speicher genutzt wird. Dein Wert gilt auch, wenn er sich nicht rechnet.</small></label>
        <label class="field"><span>Zuschläge (ct/kWh, brutto)</span><input name="priceExtra" inputmode="decimal" placeholder="nur Börsenpreis zeigen" value="${field(C.priceExtra)}"><small>Netzentgelt, Steuern, Umlagen und Aufschlag aus deinem Vertrag.</small></label>
      </div>
      <label class="check"><input type="checkbox" name="planHolds" ${C.planHolds ? 'checked' : ''}><span>Haltezeiten mitplanen<br><small>Schont den Speicher in mittelteuren Zeiten für die teuersten.</small></span></label>
      <details><summary>Weitere Kosten und Tarif</summary>
        <div class="fields">
          <label class="field"><span>Andere Zuschläge zu einer Tageszeit</span><input name="priceExtraLow" inputmode="decimal" placeholder="keine" value="${field(C.priceExtraLow)}"><small>Zum Beispiel günstigeres Netzentgelt in der Nacht.</small></label>
          <div class="field"><span>Diese gelten von / bis</span><div class="two"><select name="lowFrom" aria-label="von">${hour(C.lowFrom)}</select><select name="lowTo" aria-label="bis">${hour(C.lowTo)}</select></div></div>
          <label class="field"><span>Verluste (%)</span><input name="lossPercent" inputmode="decimal" value="${field(C.lossPercent)}"><small>Laden und Entladen zusammen. Gemessen wurden 21 bis 30 %.</small></label>
          <label class="field"><span>Abnutzung (ct/kWh)</span><input name="wearCent" inputmode="decimal" value="${field(C.wearCent)}"><small>Was dir der Verschleiß des Speichers je geladener kWh wert ist. 0 = nicht einrechnen.</small></label>
          <label class="field"><span>Preiszone</span><select name="priceZone">${opt('DE-LU', 'Deutschland', C.priceZone)}${opt('AT', 'Österreich', C.priceZone)}</select></label>
        </div>
        <label class="check"><input type="checkbox" name="priceVat" ${C.priceVat ? 'checked' : ''}><span>Mehrwertsteuer auf den Börsenpreis</span></label>
        <label class="check"><input type="checkbox" name="priceHourly" ${C.priceHourly ? 'checked' : ''}><span>Mein Tarif rechnet nach Stunden ab, nicht nach Viertelstunden<br><small>Steht in deinem Vertrag.</small></span></label>
        <label class="check"><input type="checkbox" name="priceForecast" ${C.priceForecast ? 'checked' : ''}><span>Preisprognose zeigen, solange die Preise für morgen fehlen<br><small>Die Ladeautomatik plant nur mit echten Preisen.</small></span></label>
      </details><p id="pSaved" class="muted" role="status"></p>
    </form>
    <details><summary>Preise als Tabelle</summary><div class="grid" id="pTable"></div></details>
    <p id="pSource" class="muted"></p>`;
  $('.modes').onclick = e => { const b = e.target.closest('button'); if (b) setMode(b); };
  $('#pForm').onsubmit = e => e.preventDefault();
  $('#pForm').onchange = async e => {
    const f = e.target; let v = f.type === 'checkbox' ? f.checked : f.name === 'priceZone' ? f.value : f.tagName === 'SELECT' ? +f.value : parse(f.value);
    if (Number.isNaN(v)) { $('#pSaved').className = 'warn'; $('#pSaved').textContent = 'Bitte eine Zahl eintragen.'; return; }
    if (await act(null, $('#pSaved'), async () => { C = await api('settings', { [f.name]: v }); return 'Gespeichert.'; })) { if (f.tagName === 'INPUT' && f.type !== 'checkbox') f.value = field(C[f.name]); loadPrices(); }
  };
  $('#pApply').onclick = async e => {
    const list = [...P.charge.map(t => 'Laden ' + t), ...P.hold.map(t => 'Halten ' + t)].join('\n');
    if (await ask('Vorschlag übernehmen?', `${list}\n\nEin vorhandener Zeitplan in der CCU wird ersetzt.${P.guessInPlan ? '\nEin Teil beruht auf Prognosepreisen.' : ''}\n\nOb die CCU den Plan nach einem Tag beendet, ist nur sicher, wenn du unter „Steuern“ das Enddatum geprüft hast. Sonst wiederholt er sich womöglich täglich.`, [['ok', 'Übernehmen']]))
      act(e.target, $('#pApplyText'), async () => (await api('plan/proposal', {})).text);
  };
  loadPrices();
}

async function setMode(b) {
  const mode = b.dataset.mode;
  if (mode === S.mode) return;
  const text = {
    ccu: 'Die CCU regelt wieder selbst. Ein Zeitplan des Programms wird beendet.',
    plan: `Das Programm schreibt ab jetzt selbstständig Ladezeiten in deine CCU. ${C?.priceHours ? `Der Speicher lädt in jeweils 24 Stunden in ${C.priceHours === 1 ? 'der günstigsten Stunde' : `den ${C.priceHours} günstigsten Stunden`} Strom aus dem Netz.` : 'Der Speicher lädt aus dem Netz, wenn es nach Preis, Verbrauch und Sonne passt.'}\n\nDas Programm muss dafür laufen. Ein vorhandener Zeitplan wird ersetzt. Sinnvoll ist das nur mit einem dynamischen Stromtarif.`,
    charge: 'Der Speicher lädt ab sofort Strom aus dem Netz, egal wie teuer er gerade ist. Das gilt, bis du die Betriebsart wieder änderst.',
    hold: 'Der Speicher gibt nichts mehr ab, dein Haus läuft am Netz. Das gilt, bis du die Betriebsart wieder änderst.',
  }[mode];
  if (!await ask(`„${MODES[mode]}“ einschalten?`, text, [['ok', 'Einschalten']])) return;
  document.querySelectorAll('.modes button').forEach(x => x.disabled = true);
  try { await api('mode', { mode }); } catch (e) { notice(e.message); }
  document.querySelectorAll('.modes button').forEach(x => x.disabled = false);
  await tick(); if (tab === 'prices') loadPrices();
}

async function loadPrices() {
  let p; try { p = await api('prices'); } catch (e) { notice(e.message); return; }
  if (tab !== 'prices' || !$('#pChart')) return;
  P = p;
  $('#pHead').textContent = p.head; { const at = p.note.search(/Erwartet in |Gerechnet mit /), more = at >= 0 ? p.note.slice(at) : ''; $('#pNote').textContent = (at >= 0 ? p.note.slice(0, at) : p.note).trim().replace(/^Grund: /, ''); $('#pMore').textContent = more; $('#pWhy').hidden = !more; } $('#pSun').textContent = p.sun || ''; $('#pSource').textContent = p.source;
  $('#pApplyRow').hidden = S.mode !== 'ccu' || !p.slots.length;
  $('#pStats').innerHTML = p.points.length ? [['Jetzt', p.now], ['Tiefstpreis', p.min], ['Höchstpreis', p.max], ['Durchschnitt', p.average]].map(([t, v]) => `<div class="tile"><small>${t}</small><br><b>${num(v)}</b> <small>ct/kWh</small></div>`).join('') : '';
  $('#pTimes').innerHTML = [['charge', 'Laden', p.charge], ['hold', 'Halten', p.hold]].filter(x => x[2].length).map(([k, t, l]) => `<div class="tile" style="--c:var(--${k})"><small>${p.planned ? 'Geplant' : 'Vorschlag'}: ${t}</small>${l.map(x => `<div>${esc(x)}</div>`).join('')}</div>`).join('');
  const kinds = ['charge', 'hold', 'use'].filter(k => p.points.some(x => x.kind === k));
  $('#pLegend').innerHTML = kinds.map(k => `<span style="--c:var(--${k})"><i></i>${{ charge: 'Kaufen', hold: 'Halten', use: 'Nutzen' }[k]}</span>`).join('') + (p.points.some(x => x.guess) ? '<span class="muted">blass = Prognose</span>' : '');
  $('#pTable').innerHTML = priceTable(p.points);
  const host = $('#pChart'), fresh = host.cloneNode(false); host.replaceWith(fresh);
  if (!p.points.length) { if (p.error) { fresh.innerHTML = '<button class="btn">Erneut versuchen</button>'; $('button', fresh).onclick = e => act(e.target, null, () => api('prices/reload', {})).then(loadPrices); } else setTimeout(loadPrices, 2000); return; }
  priceChart(fresh, p);
}

/** Eine Zeile je Stunde mit den vier Viertelstunden, eingefärbt nach Plan. */
function priceTable(points) {
  if (!points.length) return '';
  const rows = [];
  for (const x of points) { const k = x.time.slice(0, 13); if (rows.at(-1)?.k !== k) rows.push({ k, q: {} }); rows.at(-1).q[x.time.slice(14, 16)] = x; }
  const quarters = ['00', '15', '30', '45'], today = points[0].time.slice(0, 10);
  const hourly = rows.every(r => { const v = Object.values(r.q); return v.every(x => x.cent === v[0].cent && x.kind === v[0].kind); }), cols = hourly ? 1 : 4;
  const cell = (x, span) => x ? `<td colspan="${span}" class="${x.guess ? 'guess' : ''}" ${x.kind ? `style="--c:var(--${x.kind})"` : ''}><span>${num(x.cent)}</span></td>` : `<td></td>`;
  let day = today, out = '';
  for (const r of rows) {
    const d = r.k.slice(0, 10), h = r.k.slice(11, 13);
    if (d !== day) { day = d; out += `<tr class="day"><td colspan="${cols + 1}">Morgen, ${d.slice(8, 10)}.${d.slice(5, 7)}.</td></tr>`; }
    out += `<tr><td>${h}${hourly ? '–' + String((+h + 1) % 24).padStart(2, '0') : ''} Uhr</td>${hourly ? cell(Object.values(r.q)[0], 1) : quarters.map(m => cell(r.q[m], 1)).join('')}</tr>`;
  }
  return `<p class="muted">Preise in ct/kWh${hourly ? '' : ' je Viertelstunde'}. Die Farbe zeigt Kaufen, Halten oder Nutzen wie im Diagramm.${points.some(x => x.guess) ? ' Blasse Schrift = Prognose.' : ''}</p>
    <table><thead><tr><th>Heute</th>${hourly ? '<th>Preis</th>' : quarters.map(m => `<th>:${m}</th>`).join('')}</tr></thead><tbody>${out}</tbody></table>`;
}

function priceChart(host, p) {
  const pts = p.points, n = pts.length, lo = Math.min(...pts.map(x => x.cent)), hi = Math.max(...pts.map(x => x.cent), ...p.lines.filter(l => l.value < p.max + (p.max - p.min) * .4).map(l => l.value));
  const from = lo > .35 * hi ? Math.max(0, lo - (hi - lo) * .25 - .5) : Math.min(0, lo), to = hi + (hi - from) * .06;
  plot(host, 280, c => {
    const { y, svg } = yAxis(c, from, to, 'ct/kWh'), x = i => c.L + c.iw * i / n, base = y(Math.max(from, 0));
    let out = svg;
    for (let i = 0; i < n;) {              // gleiche Abschnitte am Stück zeichnen
      let e = i; while (e < n && pts[e].kind === pts[i].kind && pts[e].guess === pts[i].guess) e++;
      const col = `var(--${pts[i].kind || 'idle'})`; let d = '';
      for (let k = i; k < e; k++) d += `${k === i ? 'M' : 'L'}${x(k).toFixed(1)} ${y(pts[k].cent).toFixed(1)}H${x(k + 1).toFixed(1)}`;
      out += `<path d="${d}V${base}H${x(i)}Z" fill="${col}" fill-opacity="${pts[i].guess ? .14 : .3}"/><path d="${d}" fill="none" stroke="${col}" stroke-width="2" ${pts[i].guess ? 'stroke-opacity=".6"' : ''}/>`;
      i = e;
    }
    for (const l of p.lines) if (l.value >= from && l.value <= to) out += `<line x1="${x(l.from)}" x2="${x(l.to)}" y1="${y(l.value)}" y2="${y(l.value)}" stroke="var(--${l.kind})" stroke-width="2"/><text x="${x(l.to) - 4}" y="${y(l.value) - 5}" text-anchor="end" style="fill:var(--text)">${l.kind === 'charge' ? 'kaufen bis' : 'nutzen ab'} ${num(l.value)}</text>`;
    const every = c.iw < 420 ? 6 : 3;
    pts.forEach((q, i) => { const h = +q.time.slice(11, 13); if (q.time.slice(14, 16) === '00' && h % every === 0) out += `<line class="gridline" x1="${x(i)}" x2="${x(i)}" y1="${c.T}" y2="${c.T + c.ih}" stroke-dasharray="2 4"/><text x="${x(i)}" y="${c.h - 4}" text-anchor="${i > n * .94 ? 'end' : 'middle'}">${h ? String(h).padStart(2, '0') : 'morgen'}</text>`; });
    return out;
  }, i => { const q = pts[i], e = pts[i + 1]?.time; return `${clock(q.time)}${e ? ' bis ' + clock(e) : ''} Uhr<br><b>${num(q.cent)} ct/kWh</b>${q.guess ? ' (Prognose)' : ''}${q.kind ? '<br>' + KIND[q.kind] : ''}`; }, n);
}

// ------------------------------------------------------------------ Verlauf

const SERIES = [['pv', 'Solarmodule', 'pv'], ['output', 'CCU-Abgabe', 'ccu'], ['house', 'Hausverbrauch', 'house'], ['grid', 'Netz', 'grid']];
const RANGES = { hour: '1 Std.', six: '6 Std.', today: 'Heute', week: '7 Tage', month: '30 Tage', this: 'Monat' };
let range = 'today'; const off = new Set();

function history() {
  const month = range === 'this' || range === 'last', d = new Date(); if (range === 'last') d.setMonth(d.getMonth() - 1, 1);
  view.innerHTML = `<h2>Verlauf</h2><div class="ranges" role="group" aria-label="Zeitraum">${Object.entries(RANGES).map(([k, t]) => `<button data-r="${k}" aria-pressed="${k === (month ? 'this' : range)}">${t}</button>`).join('')}</div>
    ${month ? `<div class="pager"><button data-r="last" aria-label="Voriger Monat" ${range === 'last' ? 'disabled' : ''}>‹</button><b>${d.toLocaleDateString('de-DE', { month: 'long', year: 'numeric' })}</b><button data-r="this" aria-label="Nächster Monat" ${range === 'this' ? 'disabled' : ''}>›</button></div>` : ''}
    <div id="hBody"><p class="muted">Lese Verlauf aus der CCU …</p></div>`;
  view.querySelectorAll('[data-r]').forEach(b => b.onclick = () => { range = b.dataset.r; history(); });
  loadHistory(range);
}
const dm = t => `${t.slice(8, 10)}.${t.slice(5, 7)}.`;
function gapText(h) {
  let t = '';
  if (h.gap?.first) t += range === 'today' ? `Die Aufzeichnung beginnt heute erst um ${clock(h.gap.first)} Uhr. ` : `Die CCU hat Werte erst ab ${dm(h.gap.first)} `;
  if (h.gap?.hours) t += `Messlücken: Für zusammen ${num(h.gap.hours, 1)} Stunden hat die CCU keine Netzwerte. Hochgerechnet wären es etwa ${kwh(h.gap.import, 0)} Netzbezug statt ${kwh(h.sums.import, 0)}. `;
  if (h.chargeUnknownDays && h.sums.charge >= .05) t += `Für ${h.chargeUnknownDays} ${h.chargeUnknownDays === 1 ? 'Tag' : 'Tage'} ist nicht bekannt, was aus dem Netz geladen wurde. Der Hausverbrauch kann dort zu hoch sein.`;
  return t ? `<p class="warn" id="hGap">${t.trim()}</p>` : '';
}
function otherBox(h) {
  const last = new Date(new Date(h.to) - 1), d = x => `${String(x.getDate()).padStart(2, '0')}.${String(x.getMonth() + 1).padStart(2, '0')}.`;
  return `<p class="muted">Zeitraum: ${dm(h.from)} 0 Uhr bis ${range === 'last' ? d(last) + ' 24 Uhr' : 'jetzt'}. Zum Vergleich mit dem Stromzähler dieselben Zeitpunkte nehmen.</p>
    <label for="oKwh">Ertrag weiterer Balkonkraftwerke in diesem Monat (kWh)</label><input id="oKwh" inputmode="decimal" placeholder="z. B. 50" value="${h.other == null ? '' : String(h.other).replace('.', ',')}">
    <p class="muted">Die CCU sieht diesen Strom nicht. Trage ihn hier ein, dann zählt er zur Summe beim Hausverbrauch${h.other ? ' (ist oben enthalten, in den Säulen nicht)' : ''}.</p>
    <div class="row"><button class="btn" id="oSave">Speichern</button><span id="oText" class="muted"></span></div>`;
}
async function loadHistory(want) {
  let h; try { h = await api('history?range=' + want); } catch (e) { if ($('#hBody')) $('#hBody').innerHTML = `<p class="warn">${esc(e.message)}</p>`; return; }
  const body = $('#hBody'); if (!body || want !== range) return;
  const pts = h.points; if (!pts.length) { body.innerHTML = '<p>Für diesen Zeitraum hat die CCU keine Daten gespeichert.</p>'; return; }
  const label = q => h.power ? clock(q.time) : want === 'today' ? q.time.slice(11, 13) : q.time.slice(8, 10) + '.';
  const long = q => h.power ? clock(q.time) + ' Uhr' : want === 'today' ? `${q.time.slice(11, 13)} bis ${String((+q.time.slice(11, 13) + 1) % 24).padStart(2, '0')} Uhr` : `${q.time.slice(8, 10)}.${q.time.slice(5, 7)}.`;
  const unit = h.power ? watt : v => kwh(v, 2);
  const tipAt = i => long(pts[i]) + SERIES.filter(s => !off.has(s[0])).map(s => `<br>${s[1] === 'Netz' && !h.power ? 'Netzbezug' : s[1]}: <b>${unit(pts[i][s[0]])}</b>`).join('');
  const short = { pv: 'Solar', output: 'CCU', house: 'Haus', grid: 'Netz' }, cell = v => h.power ? num(v, 0) : num(v, 2);
  const time = q => h.power || want === 'today' ? (h.power ? clock(q.time) : `${q.time.slice(11, 13)}–${String((+q.time.slice(11, 13) + 1) % 24).padStart(2, '0')}`) : long(q);
  const total = { pv: h.sums.pv, output: h.sums.output, house: h.sums.house - (h.other || 0), grid: h.sums.import };
  const table = `<details class="values"><summary>Als Tabelle</summary><p class="muted">${h.power ? 'Leistung in Watt.' : 'Energie in kWh.'} CCU = Abgabe ans Haus, Netz = ${h.power ? 'Bezug, bei Einspeisung negativ' : 'Bezug'}.</p><div class="${pts.length > 60 ? 'scroll' : ''}"><table>
    <thead><tr><th>${h.power || want === 'today' ? 'Uhr' : 'Tag'}</th>${SERIES.map(s => `<th><i style="--c:var(--${s[2]})"></i>${short[s[0]]}</th>`).join('')}</tr></thead>
    <tbody>${pts.map(q => `<tr><td>${time(q)}</td>${SERIES.map(s => `<td class="${q[s[0]] ? '' : 'zero'}">${cell(q[s[0]])}</td>`).join('')}</tr>`).join('')}</tbody>
    ${h.power ? '' : `<tfoot><tr><td>Summe</td>${SERIES.map(s => `<td>${cell(total[s[0]])}</td>`).join('')}</tr></tfoot>`}</table></div></details>`;
  if (h.power) {
    body.innerHTML = `<div class="legend">${SERIES.map(s => `<button style="--c:var(--${s[2]})" data-s="${s[0]}" aria-pressed="${!off.has(s[0])}"><i></i>${s[1]}</button>`).join('')}</div><div id="hChart" data-label="Leistung in Watt"></div>${table}`;
    $('.legend', body).onclick = e => { const b = e.target.closest('button'); if (!b) return; off.has(b.dataset.s) ? off.delete(b.dataset.s) : off.add(b.dataset.s); loadHistory(range); };
    const on = SERIES.filter(s => !off.has(s[0])), all = on.flatMap(s => pts.map(q => q[s[0]])).filter(v => v != null), a = Math.min(0, ...all), b = Math.max(100, ...all);
    plot($('#hChart'), 280, c => {
      const { y, svg } = yAxis(c, a, b * 1.05, 'W'), x = i => c.L + c.iw * (i + .5) / pts.length; let out = svg;
      for (const s of on) { let d = '', pen = false; pts.forEach((q, i) => { const v = q[s[0]]; if (v == null) { pen = false; return; } d += `${pen ? 'L' : 'M'}${x(i).toFixed(1)} ${y(v).toFixed(1)}`; pen = true; }); out += `<path d="${d}" fill="none" stroke="var(--${s[2]})" stroke-width="2" stroke-linejoin="round"/>`; }
      const every = want === 'hour' ? 10 : c.iw < 420 ? 120 : 60;
      pts.forEach((q, i) => { if ((+q.time.slice(11, 13) * 60 + +q.time.slice(14, 16)) % every === 0) out += `<text x="${x(i)}" y="${c.h - 4}" text-anchor="middle">${label(q)}</text>`; });
      return out;
    }, tipAt, pts.length);
    return;
  }
  // Energie: je Größe ein eigenes kleines Diagramm mit gleicher Skala, statt vier Säulen nebeneinander
  const sum = { pv: h.sums.pv, output: h.sums.output, house: h.sums.house, grid: h.sums.import }, max = Math.max(.1, ...SERIES.flatMap(s => pts.map(q => q[s[0]] || 0)));
  body.innerHTML = `<div class="multi">${SERIES.map(s => `<div><h4><span style="--c:var(--${s[2]})"><i></i>${s[0] === 'grid' ? 'Netzbezug' : s[1]}</span><span>${kwh(sum[s[0]], 2)}</span></h4><div data-s="${s[0]}" data-label="${s[1]} in Kilowattstunden"></div></div>`).join('')}</div>
    <p class="muted">Eingespeist: ${kwh(h.sums.export, 2)}.${h.sums.charge >= .05 ? ` Aus dem Netz in den Speicher geladen: etwa ${kwh(h.sums.charge, 2)}, im Netzbezug enthalten und beim Hausverbrauch abgezogen.` : ''}</p>${gapText(h)}${h.month ? otherBox(h) : ''}${table}`;
  if (h.month) {
    const save = v => act($('#oSave'), $('#oText'), async () => { await api('history/other', { month: h.month, kwh: v }); await loadHistory(range); });
    $('#oSave').onclick = () => { const t = $('#oKwh').value.trim(); if (!t) return save(null); const v = Number(t.replace(',', '.')); if (!Number.isFinite(v)) { $('#oText').className = 'warn'; $('#oText').textContent = 'Bitte eine Zahl eintragen.'; return; } save(v); };
  }
  off.clear();
  for (const s of SERIES) plot($(`[data-s=${s[0]}]`, body), 110, c => {
    const { y, svg } = yAxis(c, 0, max * 1.05, 'kWh'), slot = c.iw / pts.length, w = Math.min(90, Math.max(2, Math.min(slot * .8, slot - 2))); let out = svg;
    pts.forEach((q, i) => { const v = q[s[0]] || 0, x = c.L + slot * (i + .5) - w / 2, t = y(v), hh = c.T + c.ih - t, r = Math.min(4, w / 2, hh); if (hh > .3) out += `<path d="M${x} ${c.T + c.ih}V${t + r}q0 ${-r} ${r} ${-r}h${w - 2 * r}q${r} 0 ${r} ${r}V${c.T + c.ih}Z" fill="var(--${s[2]})"/>`;
      if (i % Math.ceil(28 / slot) === 0) out += `<text x="${c.L + slot * (i + .5)}" y="${c.h - 6}" text-anchor="middle">${label(q)}</text>`; });
    return out;
  }, tipAt, pts.length);
}

// ------------------------------------------------------------------ Solar

const DIR = [['Nord', 0], ['Nordost', 45], ['Ost', 90], ['Südost', 135], ['Süd', 180], ['Südwest', 225], ['West', 270], ['Nordwest', 315]];
let day = 0;
async function solar(edit) {
  let s; try { s = await api('solar'); } catch (e) { view.innerHTML = `<p class="warn">${esc(e.message)}</p>`; return; }
  if (tab !== 'solar') return;
  if (!s.ready || edit) return solarSetup(s);
  view.innerHTML = `<h2>Solarprognose</h2><p class="muted">${esc(s.setup.place)}, ${num(s.kwp, 2)} kWp</p><div id="sBody"></div><p class="muted">${esc(s.learnText)} Wetterdaten: Open-Meteo.com (CC BY 4.0).</p><div class="row"><button class="btn" id="sEdit">Anlage ändern</button></div>`;
  $('#sEdit').onclick = () => solar(true);
  const body = $('#sBody');
  if (!s.days) { body.innerHTML = `<p>${s.error ? 'Die Solarprognose ist gerade nicht erreichbar: ' + esc(s.error) : 'Lade Solarprognose …'}</p>`; if (!s.error) setTimeout(() => tab === 'solar' && solar(), 3000); return; }
  const sum = s.days.reduce((a, d) => a + d.kwh, 0);
  body.innerHTML = `<div class="stats">${[['Heute', s.days[0].kwh], ['Davon noch übrig', s.left], ['Morgen', s.days[1].kwh], ['7 Tage', sum]].map(([t, v]) => `<div class="tile"><small>${t}</small><br><b>${kwh(v)}</b></div>`).join('')}</div>
    <div class="ranges days" id="sDays">${s.days.map((d, i) => `<button data-d="${i}" aria-pressed="${i === day}" aria-label="${esc(d.name)}, ${kwh(d.kwh)}">${i ? esc(new Date(Date.now() + i * 864e5).toLocaleDateString('de-DE', { weekday: 'short' })) : 'Heute'}<b>${num(d.kwh)}</b></button>`).join('')}</div><h3 id="sHead"></h3><div id="sChart" data-label="Erwarteter Solarertrag je Stunde"></div>`;
  $('#sDays').onclick = e => { const b = e.target.closest('button'); if (b) { day = +b.dataset.d; solar(); } };
  const d = s.days[day], best = Array.from({ length: 24 }, (_, h) => Math.max(...s.days.map(x => x.hours[h]))), max = Math.max(50, ...best);
  let a = best.findIndex(v => v > 1), b = 23 - [...best].reverse().findIndex(v => v > 1); if (a < 0) [a, b] = [6, 18];
  const hours = Array.from({ length: b - a + 1 }, (_, i) => a + i);
  $('#sHead').textContent = `${d.name}: ${kwh(d.kwh)}${d.weather ? `, ${d.weather}, ${num(d.min, 0)} bis ${num(d.max, 0)} °C` : ''}`;
  plot($('#sChart'), 200, c => {
    const { y, svg } = yAxis(c, 0, max * 1.05, 'Wh'), slot = c.iw / hours.length, w = Math.min(90, slot * .8, slot - 2); let out = svg;
    hours.forEach((h, i) => { const x = c.L + slot * (i + .5) - w / 2, t = y(d.hours[h]), hh = c.T + c.ih - t, r = Math.min(4, w / 2, hh);
      if (hh > .3) out += `<path d="M${x} ${c.T + c.ih}V${t + r}q0 ${-r} ${r} ${-r}h${w - 2 * r}q${r} 0 ${r} ${r}V${c.T + c.ih}Z" fill="var(--pv)"/>`;
      out += `<line x1="${x}" x2="${x + w}" y1="${y(best[h])}" y2="${y(best[h])}" stroke="var(--muted)" stroke-width="2"/>`;
      if (i % Math.ceil(24 / slot) === 0) out += `<text x="${x + w / 2}" y="${c.h - 6}" text-anchor="middle">${String(h).padStart(2, '0')}</text>`; });
    return out;
  }, i => `${hours[i]} bis ${hours[i] + 1} Uhr<br><b>${num(d.hours[hours[i]], 0)} Wh</b><br>Bester Tag der Woche: ${num(best[hours[i]], 0)} Wh`, hours.length);
}

function solarSetup(s) {
  let place = s.setup.place ? { place: s.setup.place, lat: s.setup.lat, lon: s.setup.lon } : null;
  const area = a => `<div class="area"><label class="field"><span>Module</span><input name="count" inputmode="numeric" value="${field(a.count)}"></label><label class="field"><span>Wp je Modul</span><input name="wp" inputmode="decimal" value="${field(a.wp)}"></label>
    <label class="field"><span>Neigung (°)</span><input name="tilt" inputmode="decimal" value="${field(a.tilt)}"></label><label class="field"><span>Ausrichtung</span><select name="azimuth">${(DIR.some(d => d[1] === a.azimuth) ? DIR : [...DIR, [num(a.azimuth, 0) + '°', a.azimuth]]).map(d => `<option value="${d[1]}" ${d[1] === a.azimuth ? 'selected' : ''}>${d[0]}</option>`).join('')}</select></label>
    <button type="button" class="btn" data-del>Entfernen</button></div>`;
  const blank = { count: 2, wp: 445, tilt: 25, azimuth: 180 };
  view.innerHTML = `<h2>Deine Solaranlage</h2><p class="muted">Damit schätzt das Programm den Ertrag der nächsten Tage und kauft weniger Strom, wenn Sonne kommt.</p>
    <form id="sForm"><label class="field"><span>Postleitzahl und Ort, oder Link von prognose.ms-wiki.de</span><input name="q" value="${esc(s.setup.place)}" autocomplete="off"><small>Zum Beispiel 63065 Offenbach, ohne Straße.</small></label>
    <div class="row"><button type="button" class="btn" id="sFind">Suchen</button><span id="sPlace" class="muted" role="status"></span></div>
    <h3>Modulflächen</h3><p class="muted">Für jede Ausrichtung eine eigene Fläche anlegen, zum Beispiel Ost und West getrennt.</p><div id="sAreas">${(s.setup.areas.length ? s.setup.areas : [blank]).map(area).join('')}</div>
    <button type="button" class="btn" id="sAdd">Fläche hinzufügen</button>
    <div class="fields"><label class="field"><span>Systemverluste (%)</span><input name="loss" inputmode="decimal" value="${field(s.setup.loss)}"><small>Kabel, Wandler, Verschmutzung: üblich sind 10 bis 16 %. Ist die Prognose dauerhaft zu hoch, erhöhe den Wert.</small></label></div>
    <label class="check"><input type="checkbox" name="learn" ${s.setup.learn ? 'checked' : ''}><span>Aus dem echten Ertrag lernen<br><small>Gleicht zum Beispiel Schatten aus.</small></span></label>
    <div class="row"><button class="btn main">Speichern</button>${s.ready ? '<button type="button" class="btn" id="sCancel">Abbrechen</button>' : ''}<span id="sText" class="muted" role="status"></span></div></form>`;
  const f = $('#sForm');
  const find = () => act($('#sFind'), $('#sPlace'), async () => {
    const r = await api('solar/place', { query: f.q.value });
    if (r.setup) { place = { place: r.setup.place, lat: r.setup.lat, lon: r.setup.lon }; f.q.value = place.place; $('#sAreas').innerHTML = r.setup.areas.map(area).join(''); f.loss.value = field(r.setup.loss); return 'Anlage aus dem Link übernommen.'; }
    place = { ...r, place: f.q.value.trim() }; return 'Gefunden: ' + r.place;
  });
  f.q.oninput = () => { place = null; };
  $('#sFind').onclick = find;
  $('#sAdd').onclick = () => $('#sAreas').insertAdjacentHTML('beforeend', area(blank));
  $('#sAreas').onclick = e => { if (e.target.matches('[data-del]') && $('#sAreas').children.length > 1) e.target.closest('.area').remove(); };
  if ($('#sCancel')) $('#sCancel').onclick = () => solar();
  f.onsubmit = async e => {
    e.preventDefault();
    if (!place && !await find()) return;
    const areas = [...$('#sAreas').children].map(r => Object.fromEntries([...r.querySelectorAll('input,select')].map(i => [i.name, parse(i.value)])));
    if (areas.some(a => Object.values(a).some(v => v == null || Number.isNaN(v))) || !Number.isInteger(areas[0].count)) { $('#sText').className = 'warn'; $('#sText').textContent = 'Bitte alle Felder mit Zahlen ausfüllen.'; return; }
    if (await act(e.submitter, $('#sText'), () => api('solar', { ...place, areas, loss: parse(f.loss.value) ?? 14, learn: f.learn.checked }).then(() => ''))) { day = 0; solar(); }
  };
}

// ------------------------------------------------------------------ Steuern

let ccu = '';
async function control() {
  const w = S.winter;
  const months = Array.from({ length: 12 }, (_, i) => new Date(2024, i, 1).toLocaleDateString('de-DE', { month: 'long' }));
  const day = (name, label, v) => `<div class="field"><span>${label}</span><div class="daypick"><select name="${name}D" aria-label="${label}: Tag"><option value="">–</option>${Array.from({ length: 31 }, (_, i) => String(i + 1).padStart(2, '0')).map(d => `<option value="${d}" ${v?.slice(3) === d ? 'selected' : ''}>${+d}.</option>`).join('')}</select><select name="${name}M" aria-label="${label}: Monat"><option value="">–</option>${months.map((m, i) => { const k = String(i + 1).padStart(2, '0'); return `<option value="${k}" ${v?.slice(0, 2) === k ? 'selected' : ''}>${m}</option>`; }).join('')}</select></div></div>`;
  view.innerHTML = `<h2>Wintermodus</h2><p class="muted">Sammelt erst Sonnenstrom und gibt ihn dann am Stück ab, statt den Speicher dauernd fast leer zu halten. Verstellt nur den Mindest-Ladestand.</p>
    <form id="wForm"><label class="check"><input type="checkbox" name="enabled" ${w.enabled ? 'checked' : ''}><span>Wintermodus einschalten<br><small id="wState">${esc(w.text)}</small></span></label>
      <div class="fields"><label class="field"><span>Sammeln ab (%)</span><input name="low" inputmode="numeric" value="${w.low}"><small>Fällt der Ladestand auf diesen Wert, beginnt das Sammeln. 10 bis 45 %.</small></label><label class="field"><span>Abgeben ab (%)</span><input name="high" inputmode="numeric" value="${w.high}"><small>Ab hier versorgt der Speicher wieder das Haus. 50 bis 95 %.</small></label>
      <label class="field"><span>Pause ab (kWh Sonne am Tag)</span><input name="dayKwh" inputmode="decimal" placeholder="${w.autoKwh ? num(w.autoKwh) + ', automatisch' : ''}" value="${field(w.dayKwh)}"><small>Schnitt der nächsten drei Tage. Leer = halbe Speicherkapazität.</small></label>
      ${day('from', 'Nur im Zeitraum von', w.from)}${day('to', 'bis einschließlich', w.to)}</div><p class="muted">Gilt jedes Jahr, auch über Silvester. Leer = ganzjährig.</p>
      <label class="check"><input type="checkbox" name="useForecast" ${w.useForecast ? 'checked' : ''}><span>Solarprognose einbeziehen<br><small>Pausiert bei genug Sonne. Dafür müssen unter „Solar“ deine Module eingetragen sein.</small></span></label>
      <div class="row"><button class="btn main">Wintermodus speichern</button><span id="wText" class="muted" role="status"></span></div></form>
    <h3>Eigener Zeitplan</h3>${ccuPick()}<div id="cBody"><p class="muted">Lese Zeitplan …</p></div>
    <p class="muted">Mindest-Ladestand, Leistungen und USV-Modus stehen unter <button type="button" class="link" id="toSetup">Einstellungen</button>.</p>`;
  bindPick(loadCcu);
  $('#toSetup').onclick = () => { open('setup'); scrollTo(0, 0); };
  $('#wForm').onsubmit = async e => {
    e.preventDefault(); const f = e.target, on = f.enabled.checked, date = n => f[n + 'D'].value || f[n + 'M'].value ? `${f[n + 'M'].value}-${f[n + 'D'].value}` : '';
    if (on && !w.enabled && !await ask('Wintermodus einschalten?', 'Das Programm verstellt ab jetzt selbstständig den Mindest-Ladestand deiner CCU. Beim Ausschalten kommt der bisherige Wert zurück.\n\nLäuft in Home Assistant schon ein eigener Wintermodus, schalte ihn vorher aus. Sonst arbeiten beide gegeneinander.', [['ok', 'Einschalten']])) return;
    if (await act(e.submitter, $('#wText'), async () => { await api('winter', { enabled: on, low: parse(f.low.value), high: parse(f.high.value), dayKwh: parse(f.dayKwh.value), useForecast: f.useForecast.checked, from: date('from'), to: date('to') }); return 'Gespeichert.'; })) { await tick(); w.enabled = on; if ($('#wState')) $('#wState').textContent = S.winter.text; }
  };
  loadCcu();
}

/** Auswahl der CCU, wenn es mehrere gibt. */
const ccuPick = () => { if (!S.ccus.some(c => c.serial === ccu)) ccu = S.ccus[0]?.serial; return S.ccus.length > 1 ? `<div class="seg" id="cPick">${S.ccus.map(c => `<button data-c="${esc(c.serial)}" aria-pressed="${c.serial === ccu}">${c.name}</button>`).join('')}</div>` : ''; };
function bindPick(load) {
  const p = $('#cPick'); if (!p) return;
  p.onclick = e => { const b = e.target.closest('button'); if (!b) return; ccu = b.dataset.c; for (const x of p.children) x.setAttribute('aria-pressed', x === b); load(); };
}

/** Reiter „Einstellungen“: Grenzen und Leistungen der CCU. */
async function loadLimits(message) {
  const want = ccu, body = () => want === ccu ? $('#lBody') : null; let c;
  try { c = await api('ccus/' + encodeURIComponent(want)); } catch (e) { const b = body(); if (b) { b.innerHTML = `<p class="warn">${esc(e.message)}</p><button class="btn">Erneut lesen</button>`; $('button', b).onclick = () => loadLimits(); } return; }
  if (!body()) return;
  body().innerHTML = `<form id="cForm"><div class="fields">${c.fields.filter(f => f.value != null).map(f => `<label class="field"><span>${f.label} (${f.unit})</span><input name="${f.key}" inputmode="numeric" value="${f.value}" ${f.locked ? 'disabled' : ''}><small>${esc(f.hint)}</small></label>`).join('')}</div>
      ${c.ups == null ? '' : `<label class="check"><input type="checkbox" name="upsMode" ${c.ups ? 'checked' : ''}><span>USV-Modus<br><small>Hält Strom für einen Stromausfall zurück.</small></span></label>`}
      <div class="row"><button class="btn main">In die CCU schreiben</button><span id="cText" class="muted" role="status">${esc(message || '')}</span></div></form>`;
  $('#cForm').onsubmit = async e => {
    e.preventDefault(); const f = e.target, ch = {}, list = [];
    for (const x of c.fields) { const i = f[x.key]; if (!i || i.disabled) continue; const v = parse(i.value); if (v !== x.value) { ch[x.key] = v; list.push(`${x.label}: ${i.value} ${x.unit}`); if (v == null || !Number.isInteger(v)) { $('#cText').className = 'warn'; $('#cText').textContent = `${x.label}: Bitte eine ganze Zahl eintragen.`; return; } } }
    if (f.upsMode && f.upsMode.checked !== c.ups) { ch.upsMode = f.upsMode.checked; list.push('USV-Modus: ' + (ch.upsMode ? 'an' : 'aus')); }
    if (!list.length) { $('#cText').className = 'muted'; $('#cText').textContent = 'Es gibt keine Änderungen.'; return; }
    if (!await ask('In die CCU schreiben?', list.join('\n') + '\n\nDie Änderung wirkt sofort auf den Speicher.', [['ok', 'Schreiben']])) return;
    let t = ''; if (await act(e.submitter, $('#cText'), async () => t = (await api('ccus/' + encodeURIComponent(want), ch)).text)) loadLimits(t);
  };
}

/** Reiter „Steuern“: eigener Zeitplan. */
async function loadCcu() {
  const want = ccu; let c;
  try { c = await api('ccus/' + encodeURIComponent(want)); } catch (e) { if ($('#cBody')) { $('#cBody').innerHTML = `<p class="warn">${esc(e.message)}</p><button class="btn">Erneut lesen</button>`; $('#cBody button').onclick = () => loadCcu(); } return; }
  const body = $('#cBody'); if (!body || want !== ccu) return;
  const slot = s => `<div class="slot"><input aria-label="Beginn" value="${s.start}" maxlength="5"><input aria-label="Ende" value="${s.end}" maxlength="5"><select aria-label="Art"><option value="charge" ${s.mode === 'charge' ? 'selected' : ''}>Laden</option><option value="hold" ${s.mode === 'hold' ? 'selected' : ''}>Halten</option></select><button type="button" class="btn" data-del aria-label="Zeitfenster entfernen">✕</button></div>`;
  const busy = S.mode !== 'ccu';
  body.innerHTML = `<div id="own">
      ${busy ? '<p class="muted">Gerade steuert das Programm den Zeitplan. Stelle unter „Strompreise“ die Betriebsart auf „Automatisch“, um einen eigenen anzulegen.</p>' : ''}
      ${c.gridCharging ? '' : '<p class="warn">Diese CCU darf laut ihren eigenen Einstellungen nicht aus dem Netz laden.</p>'}
      <fieldset style="border:0;padding:0;margin:0" ${busy ? 'disabled' : ''}><div id="slots">${c.slots.map(slot).join('')}</div>
      <div class="row"><button type="button" class="btn" id="slotAdd">Zeitfenster hinzufügen</button></div>
      <label class="check"><input type="checkbox" id="once"><span>Nur für die nächsten 24 Stunden<br><small>${c.endDate == null ? 'Ob deine CCU das Enddatum beachtet, ist noch nicht geprüft.' : c.endDate ? 'Geprüft: Deine CCU beachtet das Enddatum.' : 'Geprüft: Deine CCU beachtet das Enddatum nicht, der Plan würde sich täglich wiederholen.'}</small></span></label>
      <div class="row"><button type="button" class="btn main" id="planSave">Zeitplan schreiben</button>${c.chargePlan !== 'none' ? '<button type="button" class="btn" id="planEnd">Zeitplan beenden</button>' : ''}<button type="button" class="btn" id="test">Enddatum prüfen</button></div></fieldset>
      <p id="planText" class="muted" role="status"></p><p id="testText" class="muted" role="status">${esc(S.test || '')}</p></div>`;
  $('#slotAdd').onclick = () => $('#slots').insertAdjacentHTML('beforeend', slot({ start: '02:00', end: '04:00', mode: 'charge' }));
  $('#slots').onclick = e => { if (e.target.matches('[data-del]')) e.target.closest('.slot').remove(); };
  const write = async (b, slots, once) => { let ok = await act(b, $('#planText'), async () => (await api('plan', { serial: want, slots, once })).text); const t = $('#planText').textContent; if (ok) { await loadCcu(); if ($('#planText')) { $('#planText').textContent = t; } } };
  $('#planSave').onclick = async e => {
    const b = e.target, slots = [...$('#slots').children].map(r => { const [a, z] = r.querySelectorAll('input'); return { start: a.value.trim(), end: z.value.trim(), mode: $('select', r).value }; }), once = $('#once').checked;
    if (!slots.length) { $('#planText').className = 'warn'; $('#planText').textContent = 'Lege zuerst ein Zeitfenster an.'; return; }
    if (await ask('Zeitplan in die CCU schreiben?', slots.map(s => `${s.start} bis ${s.end} ${s.mode === 'charge' ? 'Laden' : 'Halten'}`).join('\n') + (once ? '\n\nGilt für die nächsten 24 Stunden.' : '\n\nWiederholt sich jeden Tag, bis du ihn änderst.') + '\nEin vorhandener Zeitplan wird ersetzt.', [['ok', 'Schreiben']])) write(b, slots, once);
  };
  if ($('#planEnd')) $('#planEnd').onclick = async e => { const b = e.target; if (await ask('Zeitplan beenden?', 'Die CCU regelt danach wieder selbst.', [['ok', 'Beenden']])) write(b, [], false); };
  $('#test').onclick = async e => { const b = e.target; if (await ask('Enddatum prüfen?', 'Das Programm schreibt nacheinander zwei Testpläne in die CCU:\n\n1. Der erste ist jetzt gültig, der Speicher lädt kurz aus dem Netz.\n2. Der zweite ist seit gestern abgelaufen. Hört das Laden auf, beachtet die CCU das Datum.\n\nDanach kommt dein bisheriger Zeitplan zurück. Das dauert etwa fünf Minuten. Schalte so lange keine großen Geräte ein.', [['ok', 'Prüfen']])) act(b, $('#planText'), async () => { await api(`ccus/${encodeURIComponent(want)}/test`, {}); return ''; }); };
}

// ------------------------------------------------------------------ Einstellungen

async function setup() {
  let c, log; try { [c, log] = await Promise.all([api('settings'), api('log')]); } catch (e) { view.innerHTML = `<p class="warn">${esc(e.message)}</p>`; return; }
  if (tab !== 'setup') return;
  view.innerHTML = `<h2>CCU-Einstellungen</h2><p class="muted">Diese Werte stehen in der CCU selbst und gelten auch ohne dieses Programm.</p>${ccuPick()}<div id="lBody"><p class="muted">Lese Einstellungen …</p></div>
    <h3>Verbundene CCUs</h3>${S.ccus.map(x => `<div class="row tile"><span style="flex:1"><b>${x.name}</b><br><small>${esc(x.serial)}<br>${esc(x.host)}, ${x.online ? 'verbunden' : 'antwortet nicht'}</small></span><button class="btn" data-remove="${esc(x.serial)}">Entfernen</button></div>`).join('')}
    <form id="addCcu"><label class="field" for="newHost"><span>IP-Adresse einer weiteren CCU</span></label><div class="inline"><input id="newHost" name="host" placeholder="192.168.178.51" autocomplete="off"><button class="btn">Hinzufügen</button></div><div class="row"><button type="button" class="btn" id="scan">Heimnetz durchsuchen</button><span id="ccuText" class="muted" role="status"></span></div></form>
    <h3>Namen der Module</h3><form id="names"><div class="fields">${S.batteries.map(b => `<label class="field"><span>${esc(b.serial.split('-').pop())}, Speicher ${b.number}</span><input name="${esc(b.key)}" maxlength="40" placeholder="z. B. Garagendach" value="${esc(c.pvNames[b.key] || '')}"></label>`).join('')}</div></form>
    <h3>Darstellung</h3><div class="ranges three" id="theme">${[['dark', 'Dunkel'], ['light', 'Hell'], ['auto', 'Wie das Gerät']].map(([k, t]) => `<button data-t="${k}" aria-pressed="${k === theme}">${t}</button>`).join('')}</div>
    <h3>Home Assistant (MQTT)</h3><p class="muted">Meldet Betriebsart, Strompreis, Plan und Messwerte als Gerät an Home Assistant. Die Betriebsart lässt sich dort umschalten, auch von EOS oder eigenen Automationen. Stand: <b id="mState">${esc(S.mqtt)}</b></p>
    <form id="mqtt"><label class="check"><input type="checkbox" name="mqttEnabled" ${c.mqttEnabled ? 'checked' : ''}><span>Verbinden</span></label>
      <details><summary>Eigener Broker</summary><p class="muted">Als App in Home Assistant leer lassen, dann wird der eingebaute Broker benutzt.</p><div class="fields"><label class="field"><span>Adresse</span><input name="mqttHost" value="${esc(c.mqttHost)}" autocomplete="off"></label><label class="field"><span>Port</span><input name="mqttPort" inputmode="numeric" value="${c.mqttPort}"></label>
      <label class="field"><span>Benutzer</span><input name="mqttUser" value="${esc(c.mqttUser)}" autocomplete="off"></label><label class="field"><span>Passwort</span><input name="mqttPass" type="password" placeholder="${c.mqttHasPass ? 'gespeichert' : ''}" autocomplete="new-password"></label></div></details><p id="mText" class="muted" role="status"></p></form>
    <details><summary>Suche in einem anderen Netz</summary><form id="net"><label class="field"><span>Netz der CCU</span><input name="scanNet" placeholder="192.168.178" value="${esc(c.scanNet)}"><small>Nur nötig, wenn die Suche nichts findet.</small></label></form></details>
    <details><summary>Protokoll</summary><pre>${esc(log.join('\n'))}</pre></details>
    ${desktop ? '<h3>Programm</h3><p class="muted">Das Programm läuft weiter, auch wenn du dieses Fenster schließt. Starte es erneut, um das Fenster wieder zu öffnen.</p><div class="row"><button class="btn" id="quit">Programm beenden</button></div>' : ''}`;
  bindPick(loadLimits); loadLimits();
  view.onclick = async e => {
    const b = e.target.closest('[data-remove]'); if (!b || tab !== 'setup') return;
    if (await ask('CCU entfernen?', 'Das Programm zeigt und steuert sie danach nicht mehr. An der CCU selbst ändert sich nichts.', [['ok', 'Entfernen']])) { if (await act(b, $('#ccuText'), () => api('ccus/' + encodeURIComponent(b.dataset.remove), undefined, 'DELETE').then(() => ''))) { await tick(); if (S.known) setup(); } }
  };
  $('#addCcu').onsubmit = async e => { e.preventDefault(); if (await act(e.submitter, $('#ccuText'), () => api('ccus', { host: e.target.host.value }).then(() => ''))) { await tick(); setup(); } };
  $('#scan').onclick = async e => { let t; if (await act(e.target, $('#ccuText'), async () => { const r = await api('scan', {}); return t = r.found ? `${r.found} gefunden.` : 'Keine CCU gefunden.'; })) { await tick(); await setup(); if ($('#ccuText')) $('#ccuText').textContent = t; } };
  $('#theme').onclick = async e => { const b = e.target.closest('button'); if (b && await act(b, null, () => api('settings', { theme: b.dataset.t }).then(() => ''))) { paint(b.dataset.t); for (const x of $('#theme').children) x.setAttribute('aria-pressed', x === b); } };
  $('#names').onsubmit = e => e.preventDefault();
  $('#names').onchange = e => { c.pvNames[e.target.name] = e.target.value.trim(); act(null, null, () => api('settings', { pvNames: c.pvNames })); };
  const save = out => e => { const f = e.target, v = f.type === 'checkbox' ? f.checked : f.name === 'mqttPort' ? parse(f.value) : f.value; act(null, out, () => api('settings', { [f.name]: v }).then(() => 'Gespeichert.')); };
  $('#mqtt').onsubmit = $('#net').onsubmit = e => e.preventDefault();
  $('#mqtt').onchange = save($('#mText')); $('#net').onchange = save(null);
  if ($('#quit')) $('#quit').onclick = quit;
}

async function quit() {
  await tick();
  const a = S.planInCcu
    ? await ask('Programm beenden?', 'In deiner CCU steht noch ein Zeitplan des Programms. Ohne das Programm wird er nicht mehr angepasst und wiederholt sich womöglich täglich.', [['keep', 'Plan behalten'], ['end', 'Plan beenden']])
    : await ask('Programm beenden?', 'Danach wird nichts mehr automatisch geplant.', [['end', 'Beenden']]);
  if (!a) return;
  try { await api('quit', { keepPlan: a === 'keep' }); }
  catch (e) { if (!await ask('Plan nicht beendet', e.message, [['force', 'Trotzdem schließen']])) return; await api('quit', { force: true }).catch(() => { }); }
  clearTimeout(timer); document.body.innerHTML = '<p style="text-align:center;padding:4rem 1rem">Maxxisun Smart Control ist beendet. Du kannst dieses Fenster schließen.</p>';
}

setInterval(() => { if (!document.hidden && S?.known && tab === 'prices') loadPrices(); if (tab === 'setup' && $('#mState')) $('#mState').textContent = S.mqtt; }, 60000);
open(tab);
tick();
