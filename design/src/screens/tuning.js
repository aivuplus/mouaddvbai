/* Satellite Manager and Transponder Scan */
const lonOf = s => (s.dir === 'W' ? -s.pos : s.pos);
const FECS = ['1/2', '3/5', '2/3', '3/4', '4/5', '5/6', '6/7', '7/8', '8/9', '9/10', 'Auto'];
const curSat = () => satById(S.selSat) || S.sats[0];

function arcSVG() {
  const X = l => 40 + (clamp(l, -70, 70) + 70) / 140 * 820;
  const Y = x => 92 - 56 * (1 - Math.pow((x - 450) / 440, 2));
  const pts = []; for (let x = 40; x <= 860; x += 10) pts.push(`${x},${Y(x).toFixed(1)}`);
  const cur = curSat();
  return `<svg class="arc" viewBox="0 0 900 118" role="img" aria-label="${t('Orbital positions')}">
    <polyline points="${pts.join(' ')}" fill="none" stroke="var(--line-2)" stroke-width="1.5" stroke-dasharray="3 5"/>
    ${[-60, -30, 0, 30, 60].map(l => `<g><line x1="${X(l)}" x2="${X(l)}" y1="${Y(X(l)) - 5}" y2="${Y(X(l)) + 5}" stroke="var(--line-2)"/><text x="${X(l)}" y="112" text-anchor="middle">${Math.abs(l)}°${l < 0 ? 'W' : l > 0 ? 'E' : ''}</text></g>`).join('')}
    ${S.sats.map(s => { const x = X(lonOf(s)), y = Y(x), on = cur?.id === s.id; return `<g><title>${esc(satLabel(s))}</title><circle class="dot ${on ? 'on' : ''}" cx="${x}" cy="${y}" r="${on ? 7 : 5}" data-act="sat-pick" data-v="${s.id}"/>${on ? `<text class="lbl-on" x="${x}" y="${y - 13}" text-anchor="middle">${esc(s.name)}</text>` : ''}</g>`; }).join('')}
  </svg>`;
}
/* Satellite lists in the Enigma2 satellites.xml format. Keeps Ku-band transponders from 30W to 42E. */
const SAT_LIST_URL = 'https://raw.githubusercontent.com/OpenPLi/tuxbox-xml/master/xml/satellites.xml';
function parseSatXml(text) {
  const doc = new DOMParser().parseFromString(text, 'application/xml');
  if (doc.querySelector('parsererror') || !doc.querySelector('sat')) throw new Error('not a satellite list');
  const POL = ['H', 'V', 'L', 'R'], FEC = ['Auto', '1/2', '2/3', '3/4', '5/6', '7/8', '8/9', '3/5', '4/5', '9/10', '6/7'];
  const MOD = ['Auto', 'QPSK', '8PSK', 'QPSK', '16APSK', '32APSK'], RO = ['0.35', '0.25', '0.20'], PILOT = ['Off', 'On', 'Auto'];
  const byPos = new Map();
  $$('sat', doc).forEach(sat => {
    const lon = Number(sat.getAttribute('position')) / 10;
    if (!(lon >= -30 && lon <= 42)) return;
    const name = (sat.getAttribute('name') || '').replace(/^[\d.]+[EW]\s+/, '').replace(/^(Ku|C)-band\s+/, '').trim();
    $$('transponder', sat).forEach(t => {
      const at = k => Number(t.getAttribute(k) || 0), freq = Math.round(at('frequency') / 1000);
      if (freq < 10700 || freq > 12750) return;
      /* Enigma2 lists: multistream (is_id, pls_mode, pls_code) and T2-MI (t2mi_plp_id, t2mi_pid) */
      const has = k => t.hasAttribute(k) && t.getAttribute(k) !== '' && at(k) >= 0;
      const ms = {};
      if (has('is_id') && at('is_id') <= 255) Object.assign(ms, { isi: at('is_id'), pls: ['Root', 'Gold', 'Combo'][at('pls_mode')] || 'Root', plsCode: has('pls_code') ? at('pls_code') : 0 });
      if (has('t2mi_plp_id') && at('t2mi_plp_id') <= 255) Object.assign(ms, { t2mi: true, plp: at('t2mi_plp_id'), t2miPid: has('t2mi_pid') && at('t2mi_pid') ? at('t2mi_pid') : 4096 });
      const key = Math.round(lon * 10);
      if (!byPos.has(key)) byPos.set(key, { name, lon, tps: new Map() });
      const s2 = at('system') === 1, pol = POL[at('polarization')] || 'H', mod = MOD[at('modulation')] || 'QPSK';
      byPos.get(key).tps.set(`${freq}${pol}${streamKey(ms)}`, { ...ms, freq, pol, sr: Math.round(at('symbol_rate') / 1000), fec: FEC[at('fec_inner')] || 'Auto', mod: mod === 'Auto' ? 'QPSK' : mod, std: s2 ? 'DVB-S2' : 'DVB-S', ro: s2 ? RO[at('rolloff')] || '0.35' : '0.35', pilot: s2 ? PILOT[t.hasAttribute('pilot') ? at('pilot') : 2] : 'Off' });
    });
  });
  return [...byPos.values()].map(s => ({ ...s, tps: [...s.tps.values()].sort((a, b) => a.freq - b.freq) }));
}
/* Replaces list entries but keeps each satellite's DiSEqC setup, transponders you added, and any in use by a channel. */
function mergeSatList(list) {
  let count = 0;
  const used = (s, p) => S.channels.some(c => c.sat === s.id && c.f === p.freq && c.p === p.pol && (c.sk || '') === streamKey(p));
  list.forEach(n => {
    const dir = n.lon < 0 ? 'W' : 'E', pos = Math.abs(n.lon);
    let s = S.sats.find(x => Math.abs(lonOf(x) - n.lon) < 0.25);
    if (!s) { s = { id: `sat${Math.round(n.lon * 10)}`, name: n.name, pos, dir, tps: [] }; S.sats.push(s); }
    s.name = n.name; s.pos = pos; s.dir = dir;
    const keep = s.tps.filter(p => (p.u || used(s, p)) && !n.tps.some(q => q.freq === p.freq && q.pol === p.pol && streamKey(q) === streamKey(p)));
    s.tps = [...n.tps.map((p, i) => ({ id: `${s.id}t${p.freq}${p.pol}${streamKey(p)}`, ...p })), ...keep].sort((a, b) => a.freq - b.freq);
    count += n.tps.length;
  });
  save();
  return { sats: list.length, tps: count };
}
function applySatXml(text) {
  const r = mergeSatList(parseSatXml(text));
  S.satListAt = Date.now();
  save();
  return r;
}
const SM = { q: '', tq: '' };
/* "MIS 3 · PLS Gold 8192 · T2-MI PLP 1" for the transponder table and the scan log */
const streamLabel = p => [isSet(p.isi) ? `MIS ${p.isi}` : '', isSet(p.plsCode) && Number(p.plsCode) > 0 ? `PLS ${p.pls || 'Root'} ${p.plsCode}` : '', p.t2mi ? `T2-MI${isSet(p.plp) ? ` PLP ${p.plp}` : ''}${Number(p.t2miPid) && Number(p.t2miPid) !== 4096 ? ` PID ${p.t2miPid}` : ''}` : ''].filter(Boolean).join(' · ');
SCREENS.satellites = () => {
  const s = curSat(), q = SM.q.trim().toLowerCase(), tq = SM.tq.trim();
  const satList = [...S.sats].sort((a, b) => lonOf(a) - lonOf(b)).filter(x => !q || x.name.toLowerCase().includes(q) || `${x.pos}${x.dir}`.toLowerCase().includes(q.replace(/[°\s]/g, '')));
  const tpList = s ? s.tps.filter(p => !tq || String(p.freq).includes(tq) || String(p.sr).includes(tq)) : [];
  return `<div class="page">${pageHead('sat', 'Satellite Manager', 'Satellites and transponders stored on this computer. Entries here are examples to check before use.',
    `${NATIVE ? `<button class="btn" data-act="sat-update">${ic('refresh')}${t('Update from internet')}</button>` : ''}<button class="btn" data-act="sat-import">${ic('upload')}${t('Import')}</button><button class="btn" data-act="sat-export">${ic('download')}${t('Export')}</button><button class="btn primary" data-act="sat-add">${ic('plus')}${t('Add satellite')}</button>`)}
    <section class="card pane" style="padding-block:6px 4px">${arcSVG()}</section>
    <div class="panes" style="grid-template-columns:300px minmax(0,1fr)">
      <section class="card pane"><div class="card-head">${ic('sat')}<h2>${t('Satellites')}</h2><span class="sub">(${S.sats.length})</span></div>
        <label class="search">${ic('search')}<input id="sat-q" type="search" value="${esc(SM.q)}" placeholder="${t('Search satellites...')}" data-chg="sat-q" aria-label="${t('Search satellites...')}"></label>
        <div class="scroll" style="display:grid;gap:2px;align-content:start">${satList.map(x => `<button class="list-item ${x.id === s?.id ? 'on' : ''}" data-act="sat-pick" data-v="${x.id}"><div><b>${esc(x.name)}</b><small><span class="ltr">${x.pos.toFixed(1)}°${x.dir}</span> &nbsp;•&nbsp; ${x.tps.length} ${t('transponders')}</small></div></button>`).join('')}
        ${S.sats.length ? '' : `<div class="empty">${ic('sat')}<span>${t('No satellites yet. Add one to begin.')}</span></div>`}</div></section>
      <section class="card pane">${s ? `<div class="card-head"><h2>${esc(satLabel(s))}</h2><span class="sp"></span>
          <button class="btn sm" data-act="sat-edit" data-v="${s.id}">${ic('edit')}${t('Edit')}</button><button class="btn sm danger" data-act="sat-del" data-v="${s.id}">${ic('trash')}${t('Delete')}</button>
          <button class="btn sm" data-act="sat-scan" data-v="${s.id}">${ic('dish')}${t('Scan')}</button><button class="btn sm" data-act="sat-export-ini" data-v="${s.id}" ${s.tps.length ? '' : 'disabled'}>${ic('download')}${t('Export .ini')}</button><button class="btn sm primary" data-act="tp-add">${ic('plus')}${t('Add transponder')}</button></div>
        <label class="search" style="max-width:260px">${ic('search')}<input id="tp-q" type="search" value="${esc(SM.tq)}" placeholder="${t('Frequency or symbol rate')}" data-chg="tp-q" aria-label="${t('Frequency or symbol rate')}" inputmode="numeric"></label>
        <div class="tbl-wrap"><table class="tbl"><thead><tr><th>${t('Frequency')}</th><th>${t('Pol.')}</th><th>${t('Symbol Rate')}</th><th>FEC</th><th>${t('Modulation')}</th><th>${t('Standard')}</th><th>Roll-off</th><th>Pilot</th><th></th></tr></thead>
        <tbody>${tpList.map(p => `<tr ${p.skip ? `class="tp-skip" title="${t('Skipped by automatic scans')}"` : ''}><td class="ltr">${p.freq} MHz${streamLabel(p) ? ` <span class="tag ms-tag">${esc(streamLabel(p))}</span>` : ''}</td><td>${p.pol}</td><td>${p.sr}</td><td>${p.fec}</td><td>${p.mod}</td><td>${p.std}</td><td>${p.ro}</td><td>${t(p.pilot)}</td>
          <td><div class="acts"><button class="icon-btn ${p.skip ? 'on' : ''}" data-act="tp-skip" data-v="${p.id}" aria-pressed="${p.skip ? 'true' : 'false'}" aria-label="${t(p.skip ? 'Scan this transponder again' : 'Skip in automatic scans')}" data-tip="${t(p.skip ? 'Scan this transponder again' : 'Skip in automatic scans')}">${ic(p.skip ? 'eyeoff' : 'eye')}</button><button class="icon-btn" data-act="tp-edit" data-v="${p.id}" aria-label="${t('Edit')}" data-tip="${t('Edit')}">${ic('edit')}</button><button class="icon-btn" data-act="tp-del" data-v="${p.id}" aria-label="${t('Delete')}" data-tip="${t('Delete')}">${ic('trash')}</button></div></td></tr>`).join('')}</tbody></table>
        ${s.tps.length ? '' : `<div class="empty">${ic('signal')}<span>${t('No transponders on this satellite yet.')}</span></div>`}</div>` : `<div class="empty">${ic('sat')}<span>${t('Select a satellite.')}</span></div>`}</section>
    </div></div>`;
};
CHG['sat-q'] = el => { SM.q = el.value; const pos = el.selectionStart; refresh(); const i = $('#sat-q'); i.focus(); i.setSelectionRange(pos, pos); };
CHG['tp-q'] = el => { SM.tq = el.value; const pos = el.selectionStart; refresh(); const i = $('#tp-q'); i.focus(); try { i.setSelectionRange(pos, pos); } catch (e) { /* numeric inputs */ } };
A['sat-pick'] = el => { S.selSat = el.dataset.v; save(); refresh(); };
function satModal(sat) {
  const id = uid('sv');
  A[id] = () => {
    const m = modals[modals.length - 1], v = formVals(m), pos = parseFloat(v.pos);
    setErr(m, 'name', v.name.trim() ? '' : t('Enter a satellite name.'));
    const bad = !(pos >= 0 && pos <= 180);
    setErr(m, 'pos', bad ? t('Enter a position from 0 to 180 degrees.') : '');
    if (!v.name.trim() || bad) return;
    const data = { name: v.name.trim(), pos, dir: v.dir, port: v.port, uncommitted: v.uncommitted, motorPos: clamp(Number(v.motorPos) || 0, 0, 255) };
    if (sat) Object.assign(sat, data);
    else { const n = { id: uid('sat'), tps: [], ...data }; S.sats.push(n); S.selSat = n.id; }
    save(); closeModal(); refresh(); toast(t('Satellite saved'), 'good');
  };
  openModal({ title: t(sat ? 'Edit satellite' : 'Add satellite'), width: 440,
    body: `${field('Name', 'name', sat?.name)}<div class="grid2">${field('Orbital position (degrees)', 'pos', sat?.pos ?? '', 'inputmode="decimal"')}${selectF('Direction', 'dir', [['E', 'East'], ['W', 'West']], sat?.dir || 'E')}</div>
      <div class="set-h">${t('How this satellite is reached')}</div>
      <div class="grid3">${selectF('DiSEqC 1.0 port', 'port', ['None', 'A', 'B', 'C', 'D'], sat?.port || 'None')}${selectF('DiSEqC 1.1 port', 'uncommitted', ['None', ...Array.from({ length: 16 }, (_, i) => String(i + 1))], sat?.uncommitted || 'None')}${field('Motor position', 'motorPos', sat?.motorPos || 0, 'inputmode="numeric"')}</div>
      <p class="hint">${t('Choose the DiSEqC mode in Settings. Motor position 0 means no motor for this satellite.')}</p>`,
    foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}">${t('Save')}</button>` });
}
A['sat-add'] = () => satModal();
A['sat-edit'] = el => satModal(satById(el.dataset.v));
A['sat-del'] = el => {
  const s = satById(el.dataset.v), n = S.channels.filter(c => c.sat === s.id).length;
  confirmBox({ title: `${t('Delete')} ${s.name}?`, msg: `${t('This removes the satellite, its transponders and')} ${n} ${t('channels.')}`, yes: t('Delete'), onYes: () => {
    S.sats = S.sats.filter(x => x !== s); S.channels.filter(c => c.sat === s.id).forEach(c => { delete S.picons[c.id]; }); S.channels = S.channels.filter(c => c.sat !== s.id); if (!chById(S.player.ch)) S.player.ch = S.channels[0]?.id; S.selSat = S.sats[0]?.id; save(); refresh(); toast(t('Satellite deleted'), 'good'); } });
};
A['sat-scan'] = el => { scan.sat = el.dataset.v; go('scan'); };
function tpModal(tp) {
  const s = curSat(), id = uid('tv');
  A[id] = () => {
    const m = modals[modals.length - 1], v = formVals(m), f = Number(v.freq), r = Number(v.sr);
    const fok = (f >= 10700 && f <= 12750) || (f >= 3400 && f <= 4800);
    setErr(m, 'freq', fok ? '' : t('Use 10700 to 12750 MHz for Ku band, or 3400 to 4800 MHz for C band.'));
    const rok = r >= 1000 && r <= 67500;
    setErr(m, 'sr', rok ? '' : t('Enter a symbol rate from 1000 to 67500.'));
    if (!fok || !rok) return;
    /* multistream and T2-MI: empty fields mean an ordinary transponder */
    const num = (x, lo, hi) => { const n = String(x ?? '').trim() === '' ? '' : Number(x); return n === '' || (Number.isInteger(n) && n >= lo && n <= hi) ? n : NaN; };
    const isi = num(v.isi, 0, 255), plsCode = num(v.plsCode, 0, 262143), plp = num(v.plp, 0, 255), t2miPid = num(v.t2miPid, 32, 8190);
    setErr(m, 'isi', Number.isNaN(isi) ? t('Stream ID is a number from 0 to 255, or empty.') : '');
    setErr(m, 'plsCode', Number.isNaN(plsCode) ? t('PLS code is a number from 0 to 262143, or empty.') : '');
    setErr(m, 'plp', Number.isNaN(plp) ? t('PLP is a number from 0 to 255, or empty for the first one found.') : '');
    setErr(m, 't2miPid', Number.isNaN(t2miPid) ? t('T2-MI PID is a number from 32 to 8190 (usually 4096).') : '');
    if ([isi, plsCode, plp, t2miPid].some(Number.isNaN)) return;
    const ms = { isi, pls: v.pls || 'Root', plsCode, t2mi: v.t2mi === '1', t2miPid: t2miPid === '' ? 4096 : t2miPid, plp };
    const twin = s.tps.find(p => p !== tp && p.pol === v.pol && Math.abs(p.freq - f) <= 3 && streamKey(p) === streamKey(ms));
    setErr(m, 'freq', twin ? `${t('This transponder already exists')}: ${twin.freq} ${twin.pol}` : '');
    if (twin) return;
    const data = { freq: f, pol: v.pol, sr: r, fec: v.fec, mod: v.std === 'DVB-S' ? 'QPSK' : v.mod, std: v.std, ro: v.std === 'DVB-S' ? '0.35' : v.ro, pilot: v.std === 'DVB-S' ? 'Off' : v.pilot, ...ms };
    if (tp) Object.assign(tp, data, { u: 1 }); else s.tps.push({ id: uid('tp'), u: 1, ...data });
    s.tps.sort((a, b) => a.freq - b.freq);
    save(); closeModal(); refresh(); toast(t('Transponder saved'), 'good');
  };
  openModal({ title: t(tp ? 'Edit transponder' : 'Add transponder'), width: 560,
    body: `<div class="grid2">${field('Frequency (MHz)', 'freq', tp?.freq, 'inputmode="numeric"')}${selectF('Polarization', 'pol', [['H', 'H (Horizontal)'], ['V', 'V (Vertical)'], ['L', 'L (Circular left)'], ['R', 'R (Circular right)']], tp?.pol || 'H')}
      ${field('Symbol Rate', 'sr', tp?.sr, 'inputmode="numeric"')}${selectF('FEC', 'fec', FECS, tp?.fec || '3/4')}
      ${selectF('Standard', 'std', ['DVB-S', 'DVB-S2', 'DVB-S2X'], tp?.std || 'DVB-S2')}${selectF('Modulation', 'mod', ['QPSK', '8PSK', '16APSK', '32APSK'], tp?.mod || '8PSK')}
      ${selectF('Roll-off', 'ro', ['0.35', '0.25', '0.20', '0.15', '0.10', '0.05'], tp?.ro || '0.35')}${selectF('Pilot', 'pilot', ['Auto', 'On', 'Off'], tp?.pilot || 'Auto')}</div>
      <p class="hint">${t('Roll-off and Pilot apply to DVB-S2 and newer. Your card and driver decide what can actually tune.')}</p>
      <div class="set-h">${t('Multistream and T2-MI')}</div>
      <div class="grid2">${field('Stream ID (ISI)', 'isi', isSet(tp?.isi) ? tp.isi : '', 'inputmode="numeric" placeholder="—"')}${selectF('PLS mode', 'pls', ['Root', 'Gold', 'Combo'], tp?.pls || 'Root')}
      ${field('PLS code', 'plsCode', isSet(tp?.plsCode) && tp.plsCode !== 0 ? tp.plsCode : '', 'inputmode="numeric" placeholder="0"')}${selectF('T2-MI', 't2mi', [['', 'Off'], ['1', 'On']], tp?.t2mi ? '1' : '')}
      ${field('T2-MI PID', 't2miPid', tp?.t2miPid || 4096, 'inputmode="numeric"')}${field('PLP', 'plp', isSet(tp?.plp) ? tp.plp : '', 'inputmode="numeric" placeholder="auto"')}</div>
      <p class="hint">${t('For multistream transponders (several streams on one frequency) enter the stream ID, and the PLS mode and code when the feed uses them. T2-MI: the transponder carries a DVB-T2 feed; YOURINADVB rebuilds its channels from the T2-MI PID and PLP. Leave everything empty for an ordinary transponder.')}</p>`,
    foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}">${t('Save')}</button>` });
}
A['tp-add'] = () => tpModal();
/* Blacklist: a skipped transponder stays in the list (and its channels stay) but automatic scans pass it by. */
A['tp-skip'] = el => {
  const p = curSat()?.tps.find(x => x.id === el.dataset.v); if (!p) return;
  if (p.skip) delete p.skip; else p.skip = true;
  save(); refresh();
  toast(p.skip ? `${p.freq} ${p.pol}: ${t('skipped in automatic scans')}` : `${p.freq} ${p.pol}: ${t('scanned again')}`, 'good');
};
/* The transponders of a satellite as an .ini list, the format ProgDVB and DVB Dream read (and Import reads back). */
A['sat-export-ini'] = el => {
  const s = satById(el.dataset.v); if (!s) return;
  saveFile(`${(s.name || 'satellite').replace(/[^\w.-]+/g, '_')}.ini`, satToIni(s));
};
A['tp-edit'] = el => tpModal(curSat().tps.find(p => p.id === el.dataset.v));
const chansOnTp = (s, p) => S.channels.filter(c => c.sat === s.id && c.p === p.pol && Math.abs(c.f - p.freq) <= 3);
A['tp-del'] = el => {
  const s = curSat(), p = s.tps.find(x => x.id === el.dataset.v); if (!p) return;
  const gone = chansOnTp(s, p);
  confirmBox({ title: `${t('Delete transponder?')} ${p.freq} ${p.pol}`, msg: `${t('This removes the transponder and its')} ${gone.length} ${t('channels.')}`, yes: t('Delete'), onYes: () => {
    const ids = new Set(gone.map(c => c.id));
    s.tps = s.tps.filter(x => x !== p);
    S.channels = S.channels.filter(c => !ids.has(c.id)); ids.forEach(id => { delete S.picons[id]; });
    if (!chById(S.player.ch)) S.player.ch = S.channels[0]?.id;
    save(); refresh(); toast(`${t('Transponder deleted')}: ${gone.length} ${t('channels removed')}`, 'good');
  } });
};
/* Satellites from a YOURINADVB JSON file: one record per orbital position (within 0.25°), transponders merged
   within 3 MHz on the same polarization. Returns old id -> new id, so imported channels can follow. */
function importSats(list) {
  const r = { added: 0, merged: 0, tps: 0, ids: new Map() };
  for (const n of list || []) {
    const pos = Number(n.pos);
    if (!n.name || !Array.isArray(n.tps) || !(pos >= 0 && pos <= 180)) continue;
    const lon = n.dir === 'W' ? -pos : pos;
    let s = S.sats.find(x => Math.abs(lonOf(x) - lon) < 0.25);
    if (!s) { s = { id: uid('sat'), name: String(n.name), pos, dir: n.dir === 'W' ? 'W' : 'E', port: n.port || 'None', uncommitted: n.uncommitted || 'None', motorPos: Number(n.motorPos) || 0, tps: [] }; S.sats.push(s); r.added++; }
    else r.merged++;
    r.ids.set(n.id, s.id);
    for (const p of n.tps) {
      const f = Number(p.freq), sr = Number(p.sr);
      if (!(f > 0 && sr > 0) || !['H', 'V', 'L', 'R'].includes(p.pol)) continue;
      if (s.tps.some(q => q.pol === p.pol && Math.abs(q.freq - f) <= 3)) continue;
      s.tps.push({ id: uid('tp'), freq: f, pol: p.pol, sr, fec: p.fec || 'Auto', mod: p.mod || 'QPSK', std: p.std || 'DVB-S', ro: p.ro || '0.35', pilot: p.pilot || 'Auto', u: 1 });
      r.tps++;
    }
    s.tps.sort((a, b) => a.freq - b.freq);
  }
  return r;
}
A['sat-export'] = () => saveFile('yourinadvb-satellites.json', JSON.stringify({ app: 'YOURINADVB', kind: 'satellites', sats: S.sats }, null, 2));
A['sat-import'] = async () => {
  const files = await pickFiles('.json,.xml,.ini,application/json,text/xml', true);
  if (!files.length) return;
  /* .ini transponder lists from other Windows programs (ProgDVB, DVB Dream...): one satellite per file, several at once */
  if (files.some(x => /\.ini$/i.test(x.name))) {
    let sats = 0, tps = 0, bad = 0;
    for (const x of files) {
      try { const r = mergeSatList(parseSatIni(await readText(x), x.name)); sats += r.sats; tps += r.tps; } catch (e) { bad++; }
    }
    refresh();
    toast(sats ? `${sats} ${t('satellites')}, ${tps} ${t('transponders')}${bad ? ` · ${bad} ${t('files not read')}` : ''}` : t('No transponders were found in those files.'), sats ? 'good' : 'bad');
    return;
  }
  const f = files[0];
  try {
    const text = await readText(f);
    if (text.trimStart().startsWith('<')) {
      const r = applySatXml(text);
      refresh(); toast(`${r.sats} ${t('satellites')}, ${r.tps} ${t('transponders')}`, 'good');
      return;
    }
    const d = JSON.parse(text);
    if (!Array.isArray(d.sats)) throw new Error('shape');
    const r = importSats(d.sats);
    save(); refresh(); toast(`${t('New')}: ${r.added} · ${t('Updated')}: ${r.merged} · ${r.tps} ${t('transponders')}`, 'good');
  } catch (e) { toast(t('That file is not a YOURINADVB satellite list.'), 'bad'); }
};

/* ---------- Transponder Scan ---------- */
const scan = { status: 'idle', pct: 0, i: 0, found: [], log: [], sat: null, mode: 'auto', tv: true, radio: true, fta: false, net: true, timer: 0, tps: [], mf: 11747, mp: 'H', ms: 27500 };
/* Blind scan / spectrum range from the LNB: C-band 3400-4200 MHz, otherwise Ku 10700-12750 MHz. */
function blindRange() { const lof = Number(S.settings.lof1) || 9750; return lof < 7000 ? [3400, 4200] : [10700, 12750]; }
/* RF level measured by the card (StreamReader RFScan): H in magenta, V in yellow, dBm on the vertical axis. */
function rfSpectrumSVG() {
  const rf = scan.rf, W = 600, H = 120;
  const all = Object.values(rf.series || {}).flat();
  if (!all.length) return `<p class="hint">${t(rf.running ? 'Measuring the RF level across the band…' : 'No RF readings came back from the card.')}</p>`;
  const lo = Math.min(...all.map(p => p[0])), hi = Math.max(...all.map(p => p[0])), dmin = Math.min(...all.map(p => p[1])), dmax = Math.max(...all.map(p => p[1]));
  const X = f => (hi > lo ? (f - lo) / (hi - lo) : 0) * W, Y = d => H - 6 - (dmax > dmin ? (d - dmin) / (dmax - dmin) : 0) * (H - 16);
  const line = (pts, color) => `<polyline fill="none" stroke="${color}" stroke-width="1.6" points="${pts.map(p => `${X(p[0]).toFixed(1)},${Y(p[1]).toFixed(1)}`).join(' ')}"/>`;
  return `<svg class="spectrum" viewBox="0 0 ${W} ${H}" preserveAspectRatio="none" role="img" aria-label="${t('RF spectrum')}">
    ${rf.series.H ? line(rf.series.H, '#e05bd0') : ''}${rf.series.V ? line(rf.series.V, '#e8c547') : ''}</svg>
    <div class="row hint ltr"><span>${lo} MHz</span><span class="sp"></span><span style="color:#e05bd0">H</span>&nbsp;<span style="color:#e8c547">V</span>&nbsp;${dmin.toFixed(0)}…${dmax.toFixed(0)} dBm<span class="sp"></span><span>${hi} MHz</span></div>`;
}
function spectrumSVG() {
  if (NATIVE && scan.rf) return rfSpectrumSVG();
  const sat = satById(scan.sat) || curSat(), W = 600, H = 86, lo = 10700, hi = 12750;
  const X = f => (f - lo) / (hi - lo) * W;
  const done = scan.tps.slice(0, scan.i);
  return `<svg class="spectrum" viewBox="0 0 ${W} ${H}" preserveAspectRatio="none" role="img" aria-label="${t('Scanned transponders')}">
    ${(sat?.tps || []).map(p => `<rect x="${X(p.freq) - 3}" y="${H - 8}" width="6" height="8" fill="var(--line-2)"/>`).join('')}
    ${done.map(p => `<rect x="${X(p.freq) - 4}" y="${22 + (p.freq % 17)}" width="8" height="${H - 22 - (p.freq % 17)}" rx="2" fill="var(--accent-2)"/>`).join('')}
    ${scan.status === 'running' && scan.tps[scan.i] ? `<line x1="${X(scan.tps[scan.i].freq)}" x2="${X(scan.tps[scan.i].freq)}" y1="0" y2="${H}" stroke="var(--accent-3)" stroke-width="2"/>` : ''}</svg>
    <div class="row hint"><span class="ltr">10.70 GHz</span><span class="sp"></span><span class="ltr">12.75 GHz</span></div>`;
}
SCREENS.scan = () => {
  scan.sat = scan.sat && satById(scan.sat) ? scan.sat : curSat()?.id;
  const run = scan.status === 'running', pause = scan.status === 'paused', busy = run || pause;
  const r = 66, c = 2 * Math.PI * r;
  const devNote = NATIVE ? (hasDevice() ? '' : demoNote('No tuner is connected, so a scan cannot start.')) : !hasDevice() ? demoNote('No tuner is connected, so a scan cannot start. Connect a card, or switch the review state to Demo data to see the scan flow.')
    : S.mode === 'lost' ? demoNote('The tuner has no signal right now. Check the dish and cable before scanning.')
      : demoNote('Simulated scan with invented results. It shows the flow; it does not read a tuner.');
  return `<div class="page">${pageHead('dish', 'Transponder Scan', 'Find TV and radio channels and save them to your channel list.', stateTag(run ? 'good' : pause ? 'warn' : scan.status === 'done' ? 'good' : 'idle', { idle: 'Ready', running: 'Scanning', paused: 'Paused', done: 'Finished' }[scan.status]))}
    <div class="panes" style="grid-template-columns:300px minmax(0,1fr) 320px">
      <section class="card pane scroll"><div class="card-head">${ic('tune')}<h2>${t('Scan setup')}</h2></div>
        <fieldset style="all:unset;display:grid;gap:11px" ${busy ? 'disabled' : ''}>
        ${selectF('Satellite', 'scan-sat', S.sats.map(s => [s.id, satLabel(s)]), scan.sat, 'data-chg="scan-opt" data-k="sat"')}
        ${selectF('Scan mode', 'scan-mode', [['auto', 'Automatic: all known transponders'], ['manual', 'Manual: one transponder'], ...(!NATIVE || (typeof Engine !== 'undefined' && Engine.caps?.blindScan) ? [['blind', 'Blind scan: card must support it']] : [])], scan.mode, 'data-chg="scan-opt" data-k="mode"')}
        ${scan.mode === 'manual' ? `<div class="grid2">${field('Frequency (MHz)', 'mf', scan.mf, 'data-chg="scan-opt" data-k="mf"')}${selectF('Polarization', 'mp', ['H', 'V'], scan.mp, 'data-chg="scan-opt" data-k="mp"')}</div>${field('Symbol Rate', 'ms', scan.ms, 'data-chg="scan-opt" data-k="ms"')}
          <div class="grid2">${selectF('Standard', 'mstd', ['DVB-S', 'DVB-S2'], scan.mstd || 'DVB-S', 'data-chg="scan-opt" data-k="mstd"')}${selectF('Modulation', 'mmod', ['QPSK', '8PSK', '16APSK', '32APSK'], scan.mmod || 'QPSK', 'data-chg="scan-opt" data-k="mmod"')}
          ${field('Stream ID (ISI)', 'misi', scan.misi ?? '', 'inputmode="numeric" placeholder="—" data-chg="scan-opt" data-k="misi"')}${selectF('PLS mode', 'mpls', ['Root', 'Gold', 'Combo'], scan.mpls || 'Root', 'data-chg="scan-opt" data-k="mpls"')}
          ${field('PLS code', 'mplsc', scan.mplsc ?? '', 'inputmode="numeric" placeholder="0" data-chg="scan-opt" data-k="mplsc"')}${selectF('T2-MI', 'mt2', [['', 'Off'], ['1', 'On']], scan.mt2 || '', 'data-chg="scan-opt" data-k="mt2"')}
          ${selectF('FEC', 'mfec', ['Auto', '1/2', '2/3', '3/4', '5/6', '7/8', '8/9', '9/10'], scan.mfec || 'Auto', 'data-chg="scan-opt" data-k="mfec"')}<span></span>
          ${field('T2-MI PID', 'mt2pid', scan.mt2pid ?? 4096, 'inputmode="numeric" data-chg="scan-opt" data-k="mt2pid"')}${field('PLP', 'mplp', scan.mplp ?? '', 'inputmode="numeric" placeholder="auto" data-chg="scan-opt" data-k="mplp"')}</div>
          ${scan.mt2 === '1' ? `${field('BISS key of the T2-MI PID (if it is scrambled)', 'mt2key', scan.mt2key ?? '', 'class="mono" dir="ltr" autocomplete="off" spellcheck="false" placeholder="1122 3366 4455 66FF" data-chg="scan-opt" data-k="mt2key"')}<p class="hint">${t('The PID is descrambled before T2-MI. The key is saved in BISS Manager with the transponder when you save the channels.')}</p>` : ''}` : ''}
        ${scan.mode === 'manual' && NATIVE ? `<div class="row" style="gap:8px;flex-wrap:wrap"><button class="btn sm" data-act="scan-abertis">${t('Abertis 30°W preset')}</button><button class="btn sm" data-act="scan-analyze" ${hasDevice() && scan.an?.status !== 'running' ? '' : 'disabled'}>${ic('search')}${t('Analyze stream')}</button></div>` : ''}
        ${scan.mode === 'blind' ? `${NATIVE ? `<div class="grid2">${field('From (MHz)', 'bstart', scan.bstart ?? blindRange()[0], 'inputmode="numeric" data-chg="scan-opt" data-k="bstart"')}${field('To (MHz)', 'bstop', scan.bstop ?? blindRange()[1], 'inputmode="numeric" data-chg="scan-opt" data-k="bstop"')}</div>
          ${selectF('Polarization', 'bpol', [['HV', 'Horizontal and vertical'], ['H', 'Horizontal'], ['V', 'Vertical']], scan.bpol || 'HV', 'data-chg="scan-opt" data-k="bpol"')}` : ''}<p class="hint">${t('Blind scan depends on the tuner chip and driver. YOURINADVB enables it only when the card reports support.')}${NATIVE ? ' ' + t('The card finds the transponders first (BLScan2), then their channels are scanned.') : ''}</p>` : ''}
        <div class="lbl">${t('Include')}</div>
        <label class="check"><input id="scan-tv" type="checkbox" data-chg="scan-opt" data-k="tv" ${scan.tv ? 'checked' : ''}>${t('TV channels')}</label>
        <label class="check"><input id="scan-radio" type="checkbox" data-chg="scan-opt" data-k="radio" ${scan.radio ? 'checked' : ''}>${t('Radio channels')}</label>
        <label class="check"><input id="scan-fta" type="checkbox" data-chg="scan-opt" data-k="fta" ${scan.fta ? 'checked' : ''}>${t('Free-to-air only')}</label>
        ${scan.mode === 'manual' ? '' : `<label class="check"><input id="scan-net" type="checkbox" data-chg="scan-opt" data-k="net" ${scan.net ? 'checked' : ''}>${t('Read network table (NIT) for new transponders')}</label>`}
        ${NATIVE ? `<label class="check"><input id="scan-t2auto" type="checkbox" data-chg="scan-opt" data-k="t2auto" ${S.settings.scanT2auto !== false ? 'checked' : ''}>${t('Look inside T2-MI feeds (finds the channels carried in T2-MI)')}</label>
        ${selectF('Scan speed', 'scanspeed', [['fast', 'Fast (gives up dead transponders sooner)'], ['careful', 'Careful (weak signals, slow-locking cards)']], S.settings.scanSpeed || 'fast', 'data-chg="scan-opt" data-k="scanspeed"')}` : ''}
        </fieldset>${devNote}</section>
      <section class="card pane"><div class="card-head">${ic('signal')}<h2>${t('Progress')}</h2><span class="sp"></span><span class="sub ltr">${scan.tps.length ? Math.min(scan.i, scan.tps.length) + ' / ' + scan.tps.length : ''}</span></div>
        <div class="scan-ring"><svg viewBox="0 0 150 150"><circle cx="75" cy="75" r="${r}" fill="none" stroke="var(--surface-3)" stroke-width="9"/><circle cx="75" cy="75" r="${r}" fill="none" stroke="var(--accent-2)" stroke-width="9" stroke-linecap="round" stroke-dasharray="${c}" stroke-dashoffset="${c * (1 - scan.pct / 100)}"/></svg><b>${Math.round(scan.pct)}%</b></div>
        <div>${spectrumSVG()}</div>
        ${NATIVE && typeof Engine !== 'undefined' && Engine.caps?.spectrum ? `<div class="row" style="justify-content:center"><button class="btn sm" data-act="scan-rf" ${busy || scan.rf?.running ? 'disabled' : ''}>${ic('signal')}${t(scan.rf?.running ? 'Measuring…' : 'Spectrum')}</button></div>` : ''}
        <div class="row" style="justify-content:center">
          ${!busy ? `<button class="btn primary" data-act="scan-start" ${hasDevice() && (NATIVE || S.mode !== 'lost') ? '' : 'disabled'}>${ic('play')}${t(scan.status === 'done' ? 'Scan again' : 'Start scan')}</button>` : ''}
          ${run ? `<button class="btn" data-act="scan-pause">${ic('pause')}${t('Pause')}</button>` : ''}${pause ? `<button class="btn primary" data-act="scan-resume">${ic('play')}${t('Resume')}</button>` : ''}
          ${busy ? `<button class="btn danger" data-act="scan-stop">${ic('stop')}${t('Stop')}</button>` : ''}</div>
        ${scan.last ? `<div class="row hint" id="scan-last" style="justify-content:center">${t('Last save')}: ${t('New')} <b>${scan.last.added}</b> · ${t('Updated')} <b>${scan.last.updated}</b> · ${t('Removed')} <b>${scan.last.removed}</b> · ${t('Kept (favorite or renamed)')} <b>${scan.last.kept}</b> · ${t('Duplicates prevented')} <b>${scan.last.duplicates}</b></div>` : ''}
        ${analysisHTML()}
        <div class="scroll log" id="scan-log" aria-live="polite">${scan.log.map(l => `<span class="ltr">${l}</span>`).join('') || `<span class="hint">${t('The scan log appears here.')}</span>`}</div></section>
      <section class="card pane"><div class="card-head">${ic('list')}<h2>${t('Found')}</h2><span class="sub">(${scan.found.length})</span>${(() => { const isNew = scanNewTest(), n = scan.found.filter(isNew).length; return n ? `<span class="badge good" title="${t('Not in your channel list yet')}">${t('New')} ${n}</span>` : ''; })()}<span class="sp"></span><button class="btn sm primary" data-act="scan-save" ${scan.found.length && !run ? '' : 'disabled'}>${t('Save')}</button></div>
        <div class="scroll" style="display:grid;gap:1px;align-content:start">${(() => { const isNew = scanNewTest(); return scan.found.map(f => `<div class="row nw" style="min-height:30px;font-size:13px">${ic(f.type === 'tv' ? 'tv' : 'radio')}<span class="sp" style="min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(f.name)}</span>${isNew(f) ? `<span class="badge good">${t('New')}</span>` : ''}<span class="badge">${t(f.fta ? 'FTA' : 'CA')}</span></div>`).join(''); })() || `<div class="empty">${ic('search')}<span>${t('Channels found during the scan appear here.')}</span></div>`}</div></section>
    </div></div>`;
};
/* Which found services are not in the channel list yet (same satellite, service ID, polarization and frequency
   within the usual tolerance). Services without an ID (the design preview) are never marked. */
function scanNewTest() {
  const bySid = new Map();
  for (const c of S.channels) {
    if (c.sat !== scan.sat || c.sid == null) continue;
    const tp = typeof tpOf === 'function' ? tpOf(c) : null;
    if (!tp) continue;
    const k = Number(c.sid);
    if (!bySid.has(k)) bySid.set(k, []);
    bySid.get(k).push(tp);
  }
  return f => f.sid != null && f.tp && !(bySid.get(Number(f.sid)) || []).some(tp => tp.pol === f.tp.pol && Math.abs(Number(tp.freq) - Number(f.tp.freq)) <= 3);
}
CHG['scan-opt'] = el => {
  const k = el.dataset.k; scan[k] = el.type === 'checkbox' ? el.checked : el.value;
  if (k === 't2auto') { S.settings.scanT2auto = el.checked; save(); }          /* remembered for the next scans */
  if (k === 'scanspeed') { S.settings.scanSpeed = el.value; save(); }
  if (k === 'mode' || k === 'sat') refresh();
};
function scanStep() {
  if (scan.status !== 'running') return;
  if (scan.i >= scan.tps.length) { scan.status = 'done'; scan.pct = 100; scan.log.unshift(`Done: ${scan.found.length} services`); if (S.view === 'scan') refresh(); toast(`${t('Scan finished')}: ${scan.found.length}`, 'good'); return; }
  const p = scan.tps[scan.i], n = 2 + (p.freq % 4);
  let added = 0;
  for (let i = 0; i < n; i++) {
    const radio = i === n - 1, fta = (p.freq + i) % 3 !== 0;
    if ((radio && !scan.radio) || (!radio && !scan.tv) || (scan.fta && !fta)) continue;
    scan.found.push({ name: `${radio ? 'Sample Radio' : 'Sample TV'} ${p.freq % 1000}-${i + 1}`, type: radio ? 'radio' : 'tv', fta, tp: p });
    added++;
  }
  scan.log.unshift(`${p.freq} ${p.pol} ${p.sr}  <b>lock</b>  +${added}`);
  scan.i++; scan.pct = scan.i / scan.tps.length * 100;
  if (S.view === 'scan') refresh();
  scan.timer = setTimeout(scanStep, 520);
}
A['scan-start'] = () => {
  const s = satById(scan.sat);
  const tps = scan.mode === 'manual' ? [{ freq: Number(scan.mf), pol: scan.mp, sr: Number(scan.ms), fec: 'Auto', mod: 'QPSK', std: 'DVB-S' }] : (s?.tps || []).filter(p => !p.skip);
  if (!tps.length) { toast(t('This satellite has no transponders to scan.'), 'warn'); return; }
  Object.assign(scan, { status: 'running', pct: 0, i: 0, found: [], log: [], tps });
  refresh(); scan.timer = setTimeout(scanStep, 300);
};
A['scan-pause'] = () => { scan.status = 'paused'; clearTimeout(scan.timer); refresh(); };
A['scan-resume'] = () => { scan.status = 'running'; refresh(); scanStep(); };
A['scan-stop'] = () => { scan.status = 'done'; clearTimeout(scan.timer); scan.log.unshift('Stopped by user'); refresh(); };
A['scan-save'] = () => {
  const sat = satById(scan.sat), base = S.channels.length;
  scan.found.forEach((f, i) => {
    let tpi = sat.tps.findIndex(p => p.freq === f.tp.freq && p.pol === f.tp.pol);
    if (tpi < 0) { sat.tps.push({ id: uid('tp'), ro: '0.35', pilot: 'Off', ...f.tp }); tpi = sat.tps.length - 1; }
    const q = f.type === 'radio' ? 'R' : 'SD';
    S.channels.push({ id: uid('ch'), lcn: base + i + 1, name: f.name, code: 'S', num: '', kind: f.type === 'radio' ? 'radio' : 'news', q, p1: '#3a4678', p2: '#1d2547', type: f.type, sat: sat.id, tp: tpi, vcodec: f.type === 'radio' ? '' : 'MPEG-2', acodec: 'MPEG Audio', res: f.type === 'radio' ? '' : '720 x 576', kbps: f.type === 'radio' ? 192 : 3600, sid: 5000 + i, vpid: f.type === 'radio' ? 0 : 900 + i, apid: 1200 + i, audio: ['Default'], subs: [], fta: f.fta, fav: [], locked: false, hidden: false });
  });
  const n = scan.found.length; scan.found = []; save(); refresh(); toast(`${n} ${t('channels saved to your list')}`, 'good');
};

/* Result of "Analyze stream": measured facts only. */
function analysisHTML() {
  const a = scan.an;
  if (!a) return '';
  if (a.status === 'running') return `<div class="card an-box" id="an-box"><div class="hint">${t('Analyzing the stream…')}</div></div>`;
  const r = a.res, n = x => Number(x).toLocaleString('en-US');
  const pct = (x, tot) => tot ? Math.round(x / tot * 100) : 0;
  const pidRows = list => list.slice(0, 12).map(x => `<tr><td class="ltr">${x.pid}</td><td>${esc(x.name || '')}</td><td class="ltr">${n(x.packets)}</td><td>${x.scrambled ? `<b class="an-bad">${t('Scrambled')} ${pct(x.scrambled, x.packets)}%</b>` : t('Clear')}</td></tr>`).join('');
  const table = list => list.length ? `<table class="an-tbl"><tr><th>PID</th><th></th><th>${t('Packets')}</th><th>${t('Encryption')}</th></tr>${pidRows(list)}</table>` : '';
  if (!r.locked) return `<div class="card an-box" id="an-box"><b>${t('The tuner did not lock.')}</b><div class="hint">${t('Check frequency, polarization, symbol rate, modulation, FEC, DiSEqC and the dish. Nothing was assumed about this stream.')}</div>${r.stream === 'unsupported' ? `<div class="hint">${t('the driver has no stream ID setting')}</div>` : ''}</div>`;
  const kbps = r.seconds ? Math.round(r.bytes * 8 / 1000 / r.seconds) : 0;
  const t2 = (r.t2mi || []).map(f => `<div class="an-t2"><b>T2-MI ${t('confirmed on PID')} ${f.pid}</b> <span class="hint ltr">${n(f.packets)} ${t('packets')}, ${t('PLPs found')}: ${(f.plps || []).join(', ') || '—'}, CRC ${t('errors')}: ${f.crcErrors}</span>
      <div class="hint">${t('Inner stream (PLP')} ${f.plp}): PAT ${f.pat ? '✓' : '✗'} · SDT ${f.sdt ? '✓' : '✗'} · ${n(f.innerPackets)} ${t('packets')}</div>${table(f.innerPids)}
      <button class="btn sm primary" data-act="scan-inner" data-pid="${f.pid}" data-plp="${f.plp}">${t('Scan the inner stream')}</button></div>`).join('');
  /* Big PIDs scrambled all the time and no T2-MI found: often T2-MI whose PID is scrambled with BISS (the T2-MI
     sync cannot be seen before descrambling). Offered as a guess to try, never assumed. */
  const big = r.t2mi?.length ? [] : (r.pids || []).filter(x => x.packets >= r.packets * 0.05 && x.scrambled >= x.packets * 0.9);
  const hint = big.length ? `<div class="note warn">${ic('key')}<div>${t('These PIDs carry most of the stream and are fully scrambled. They may be T2-MI feeds scrambled with BISS: choose one as T2-MI PID, enter its BISS key, then Start scan.')}
    <div class="row" style="gap:6px;flex-wrap:wrap;margin-top:6px">${big.map(x => `<button class="btn sm" data-act="scan-t2pid" data-pid="${x.pid}">${t('Use PID')} ${x.pid}</button>`).join('')}</div></div></div>` : '';
  return `<div class="card an-box" id="an-box"><b>${t('Stream analysis')}</b> <span class="hint ltr">${r.seconds} s · ${n(kbps)} kbps · ${n(r.packets)} ${t('packets')}</span>
    <div class="hint">${t('Locked')}. PAT ${r.pat ? '✓' : '✗'} · SDT ${r.sdt ? '✓' : '✗'} · ${r.t2mi?.length ? t('T2-MI found') : t('No T2-MI found in this stream')}</div>
    ${hint}${table(r.pids || [])}${t2}</div>`;
}
