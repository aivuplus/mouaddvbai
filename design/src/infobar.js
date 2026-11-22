/* Info bar: the banner shown over the picture on every channel change, in the style of a satellite receiver.
   It shows the logo, number and name, clock and date, now and next with progress, satellite and transponder,
   signal meters, picture format badges, and the audio, subtitle and teletext buttons.
   In the browser it is drawn in HTML. In the Windows app the picture is a native window, so the same
   ready-made data goes to a transparent window that sits on top of it (OsdWindow.cs). */
const IB = { until: 0, pinned: false, timer: 0, last: '', hover: false };
/* Version 0.2.1 made the bar smaller: older saved settings move to the new compact size once. */
if (S.settings.osdSizeV !== 2) { S.settings.osdSize = 'compact'; S.settings.osdSizeV = 2; }
/* 5 seconds was too short to read now / next: the default becomes 8 seconds, once. */
if (!S.settings.osdTimeV) { if (String(S.settings.osdSec) === '5' || S.settings.osdSec == null) S.settings.osdSec = '8'; S.settings.osdTimeV = 1; }
const osdSecs = () => { const n = Number(S.settings.osdSec ?? 8); return Number.isFinite(n) ? n : 8; };
const pad3 = n => String(n ?? '').padStart(3, '0');
const resOf = ch => (ch?.res || '').split(/\s*[x\u00d7]\s*/).map(Number);
function qualityOf(ch) {
  if (ch.type === 'radio') return '';
  const [w, h] = resOf(ch);
  if (w >= 3800) return '4K';
  if (w >= 1900 || h >= 1000) return 'FHD';
  if (w >= 1200 || h >= 700) return 'HD';
  if (w) return 'SD';
  return { '4K': '4K', HD: 'HD', SD: 'SD' }[ch.q] || '';
}
function aspectOf(w, h) {
  const r = w / h;
  if (Math.abs(r - 16 / 9) < 0.06) return '16:9';
  if (Math.abs(r - 4 / 3) < 0.06) return '4:3';
  if (Math.abs(r - 21 / 9) < 0.1) return '21:9';
  return '';
}
const fmtDayLong = d => new Date(d).toLocaleDateString(locale(), { weekday: 'long', day: '2-digit', month: 'long', year: 'numeric' });
const langName = code => ({ ara: 'Arabic', eng: 'English', fre: 'French', fra: 'French', ger: 'German', deu: 'German', spa: 'Spanish', tur: 'Turkish', ita: 'Italian', por: 'Portuguese', qaa: 'Original', und: '' }[String(code || '').toLowerCase()] ?? code);
const cssVar = n => getComputedStyle(document.documentElement).getPropertyValue(n).trim();

/* Signal for the meters. The Windows app has only what the driver reports: signal quality, and signal
   strength when the driver gives it as a percentage. The browser preview shows simulated values. */
function ibSignal() {
  if (S.mode !== 'live') return { snr: null, agc: null };
  if (NATIVE) {
    const m = Engine.signal;
    if (!m) return { snr: null, agc: null, text: '—' };                  /* waiting for the first reading of this tuning */
    const pct = v => (v == null || v < 0 || v > 100 ? null : Math.round(v));
    /* the driver gave no value, or one that is not a percentage (strength in its own unit): N/A, never a guess */
    /* StreamReader measures SNR in dB and RF level in dBm: shown as measured */
    return { snr: pct(m.quality), agc: pct(m.strength), text: t('N/A'), db: m.snrDb != null ? Number(m.snrDb).toFixed(1) : null, rf: m.rfLevelDbm != null ? m.rfLevelDbm : null };
  }
  return { snr: Math.round(sig.q), agc: Math.round(sig.agc) };
}

function infobarData(ch = curCh()) {
  if (!ch || !hasDevice()) return null;
  const sat = satById(ch.sat), tp = tpOf(ch), now = Date.now();
  const [n, x] = nowNext(ch);
  const q = qualityOf(ch), [w, h] = resOf(ch);
  const badges = [];
  if (q) badges.push({ t: q, k: 'q' });
  if (ch.vcodec) badges.push({ t: ch.vcodec, k: '' });
  if (w && h && q !== 'SD' && aspectOf(w, h)) badges.push({ t: aspectOf(w, h), k: '' });
  if (w && h && (S.settings.osdSize || 'compact') !== 'compact') badges.push({ t: `${w}\u00d7${h}`, k: 'res' });   /* the small bar keeps room for the name */
  const sg = ibSignal();
  const audioLang = ch.audio?.[S.player.audio] ?? ch.audio?.[0];
  return {
    num: pad3(ch.lcn), name: ch.name, fav: !!ch.fav?.length, fta: !!ch.fta,
    access: `${t(ch.type === 'radio' ? 'Radio' : 'TV')} (${ch.fta ? t('Free') : ((typeof caSystemsLabel === 'function' && caSystemsLabel(ch.caids)) || t('Scrambled'))})`,
    badges, time: fmtTime(now), date: new Date(now).toLocaleDateString(locale(), { weekday: 'short', day: 'numeric', month: 'short' }),
    now: n ? { time: `${fmtTime(n.start)} - ${fmtTime(n.end)}`, title: (typeof trEpg === 'function' ? trEpg(n.title) : n.title), pct: clamp((now - n.start) / (n.end - n.start) * 100, 0, 100), left: `+${Math.max(0, Math.ceil((n.end - now) / 6e4))} ${t('min')}` } : null,
    next: x ? { time: `${fmtTime(x.start)} - ${fmtTime(x.end)}`, title: (typeof trEpg === 'function' ? trEpg(x.title) : x.title) } : null,
    noEpg: t('No program information for this channel yet'),
    sat: sat ? `${sat.name} (${sat.pos.toFixed(1)}°${sat.dir})` : '—',
    tp: tp ? [tp.freq, tp.pol, tp.sr, tp.fec, tp.std, tp.mod].filter(v => v != null && v !== '' && v !== 'Auto').join('  ') : '—',
    /* the BDA driver gives quality and strength, not SNR or AGC, so the meters are named after what they show */
    snr: { label: sg.db != null ? 'SNR' : t('QUAL'), pct: sg.snr, text: sg.text || '', db: sg.db }, agc: { label: sg.rf != null ? 'RF' : t('LEVEL'), pct: sg.agc, text: sg.text || '', dbm: sg.rf },
    radio: typeof ipaBarState === 'function' ? ipaBarState(ch) : null,
    audio: { label: t('AUDIO'), sub: [ch.acodec, t(langName(audioLang) || '')].filter(Boolean).join(' · '), on: !!(ch.audio?.length || ch.acodec) },
    sub: { label: t('SUB'), sub: ch.subs?.length ? `${ch.subs.length}` : '', on: !!ch.subs?.length },
    txt: { label: t('TXT'), sub: '', on: !!ch.txt },
    picon: { src: S.picons[ch.id] && S.picons[ch.id] !== 'auto' ? S.picons[ch.id] : '', code: ch.code, num: ch.num || '', c1: ch.p1, c2: ch.p2 },
    accent: cssVar('--accent'), accent2: cssVar('--accent-2'), size: S.settings.osdSize || 'compact', style: S.settings.osdStyle || 'nova',
    /* the wide bar (2.0): channel line, quality badge, codec line, channel bit rate, satellite line, buttons */
    ch: `${t('CH')} ${pad3(ch.lcn)}`, q: q || '', codec: [ch.vcodec, w && h ? aspectOf(w, h) : '', w && h ? `${w}\u00d7${h}` : ''].filter(Boolean).join(' · '),
    rate: ibRate(ch), satLine: [sat ? `${sat.name} ${sat.pos.toFixed(1)}°${sat.dir}` : '', tp ? [tp.freq, tp.pol, tp.sr, tp.fec, tp.std, tp.mod].filter(v => v != null && v !== '' && v !== 'Auto').join(' ') : ''].filter(Boolean).join('  ·  '),
    sLabel: 'S', qLabel: 'Q', btns: ibButtons(ch),
    e2: e2Data(ch, sat, tp, n, x, q, w, h, sg, audioLang, now),
    e2Next: t('NEXT'), e2Tuners: t('TUNERS'),
    layout: 'enigma2',      /* every design is the receiver-skin layout; the design only changes colours and shape */
  };
}
/* The Enigma2-style bar (like the receiver skins): transponder line, now/next with minutes left and duration,
   flag boxes, the conditional-access letters of the channel, SNR and AGC with bars, tuner letters. */
const E2_CA = [['S', 0x0100, 0x01FF], ['V', 0x0500, 0x05FF], ['I', 0x0600, 0x06FF], ['Nd', 0x0900, 0x09FF], ['Co', 0x0B00, 0x0BFF], ['Cw', 0x0D00, 0x0DFF], ['B', 0x2600, 0x26FF], ['N', 0x1800, 0x18FF]];
function e2Data(ch, sat, tp, n, x, q, w, h, sg, audioLang, now) {
  const ids = (ch.caids || []).map(Number);
  const vc = String(ch.vcodec || '');
  const codec = /265|hevc/i.test(vc) ? 'MPEG-H H.265' : /264|avc/i.test(vc) ? 'MPEG4 H.264' : /mpeg-?2|mp2v/i.test(vc) ? 'MPEG2' : vc;
  const ac = String(ch.acodec || '').toUpperCase();
  const dolby = /AC-?3|E-?AC|DOLBY|DD/.test(ac);
  const mins = ms => `${Math.max(0, Math.round(ms / 6e4))} ${t('Mins')}`;
  const locked = NATIVE ? !!Engine.signal?.locked : S.mode === 'live';
  return {
    tpLine: [tp?.std, tp?.freq, tp?.pol, tp?.sr, tp && tp.fec !== 'Auto' ? tp.fec : '', tp?.mod, sat ? `${sat.pos.toFixed(1)}°${sat.dir}` : ''].filter(v => v != null && v !== '').join('   '),
    provider: ch.provider || sat?.name || '',
    nowLeft: n ? `+${Math.max(0, Math.ceil((n.end - now) / 6e4))} ${t('Mins')}` : '', nextDur: x ? mins(x.end - x.start) : '',
    nowStart: n ? fmtTime(n.start) : '', nowEnd: n ? fmtTime(n.end) : '', nextStart: x ? fmtTime(x.start) : '', nextEnd: x ? fmtTime(x.end) : '',
    flags: [
      { t: q === 'FHD' ? 'HD' : q || 'SD', on: !!q }, { t: w && h ? `${w}x${h}` : '—', on: !!(w && h), res: true }, { t: codec || '—', on: !!codec, wide: true },
      { t: 'DOLBY', on: dolby }, { t: w && h && aspectOf(w, h) ? aspectOf(w, h) : '16:9', on: !!(w && h) }, { t: 'TXT', on: !!ch.txt }, { t: 'SUB', on: !!ch.subs?.length }, { t: 'HBBTV', on: false },
    ],
    crypt: !ch.fta, ca: E2_CA.map(([l, a, b]) => ({ t: l, on: ids.some(id => id >= a && id <= b) })),
    snrPct: sg.snr, snrDb: sg.db, agcPct: sg.agc, rfDbm: sg.rf, lock: locked,
    tuners: [{ t: 'A', on: true }],
    ids: [`SID ${ch.sid ?? '—'}`, ch.vpid ? `VPID ${ch.vpid}` : '', ch.apid ? `APID ${ch.apid}` : ''].filter(Boolean).join('  ·  '),
    audioLine: [audioLang ? String(audioLang).toUpperCase().slice(0, 3) : '', ac || ''].filter(Boolean).join(' · '),
    res: w && h ? `${w}x${h}` : '',
  };
}
function enigma2HTML(d) {
  const e = d.e2, p = d.picon;
  const logo = p.src ? `<img src="${esc(p.src)}" alt="">` : `<span class="ib-mono" style="background:linear-gradient(130deg,${esc(p.c1 || '#3a4678')},${esc(p.c2 || '#1d2547')})">${esc(p.code || 'TV')}</span>`;
  const bar = (pct, cls) => `<span class="e2-bar ${cls || ''}"><i style="width:${pct == null ? 0 : clamp(pct, 0, 100)}%"></i></span>`;
  return `<div class="e2-left"><div class="e2-logo">${logo}</div><div class="e2-num ltr">${esc(d.num)}</div></div>
    <div class="e2-mid">
      <div class="e2-row1"><b class="e2-name" dir="auto">${esc(d.name)}</b><span class="e2-prov" dir="auto">${esc(e.provider)}</span></div>
      <div class="e2-tp ltr">${esc(e.tpLine)}</div>
      ${d.now ? `<div class="e2-now"><span class="ltr">${esc(e.nowStart)}</span><span class="e2-dash ltr">- ${esc(e.nowEnd)}</span><b dir="auto">${esc(d.now.title)}</b><span class="e2-left-min ltr">${esc(e.nowLeft)}</span></div>
        <div class="e2-prog"><i style="width:${d.now.pct}%"></i></div>` : `<div class="e2-now"><b>${esc(d.noEpg)}</b></div><div class="e2-prog"></div>`}
      <div class="e2-next"><span class="e2-lbl">${t('NEXT')}</span><span class="ltr e2-nt">${esc(e.nextStart)}</span><span class="ltr e2-nt">${e.nextEnd ? '- ' + esc(e.nextEnd) : ''}</span><span dir="auto" class="e2-ntitle">${esc(d.next?.title || '')}</span><span class="ltr e2-dur">${esc(e.nextDur)}</span></div>
      <div class="e2-foot ltr"><span class="e2-ids">${esc(e.ids)}</span>${(d.btns || []).length ? `<span class="e2-btns">${d.btns.map(b => `<button class="e2-btn ${b.on ? '' : 'off'} ${b.active ? 'active' : ''} ${b.state ? 'st-' + esc(b.state) : ''}" data-act="ib-act" data-v="${b.id}" aria-label="${esc(b.label)}" data-tip="${esc(b.label)}">${ic(b.id === 'wx' ? b.sym : IB_ICON[b.id] || 'info', b.id === 'fav' && b.active ? 'fill' : '')}</button>`).join('')}</span>` : ''}<span class="e2-aud">${esc(e.audioLine)}</span></div>
    </div>
    <div class="e2-right">
      <div class="e2-clock"><b class="ltr">${esc(d.time)}</b><span class="ltr">${esc(d.date)}</span><em class="${e.lock ? 'on' : 'off'}">${e.lock ? 'LOCK' : 'NO LOCK'}</em></div>
      <div class="e2-flags">${e.flags.map(f => `<span class="e2-flag ${f.on ? 'on' : ''} ${f.wide ? 'wide' : ''} ${f.res ? 'res' : ''} ltr">${esc(f.t)}</span>`).join('')}</div>
      <div class="e2-ca"><span class="e2-crypt ${e.crypt ? 'on' : ''}">${e.crypt ? 'CRYPT' : 'FTA'}</span>${e.ca.map(c => `<span class="${c.on ? 'on' : ''}">${c.t}</span>`).join('')}</div>
      <div class="e2-sig">
        <div><span class="e2-k">SNR</span><b class="ltr">${e.snrPct == null ? '—' : e.snrPct + '%'}</b><span class="ltr e2-db">${e.snrDb != null ? e.snrDb + ' dB' : ''}</span>${bar(e.snrPct)}</div>
        <div><span class="e2-k">AGC</span><b class="ltr">${e.agcPct == null ? (e.rfDbm != null ? e.rfDbm + ' dBm' : '—') : e.agcPct + '%'}</b><span></span>${bar(e.agcPct, 'agc')}</div>
      </div>
      <div class="e2-tun"><span class="e2-k">${t('TUNERS')}</span><span class="ltr">${e.tuners.map(x => `<i class="${x.on ? 'on' : ''}">${x.t}</i>`).join('')}</span><small class="ltr">${esc(e.res)}</small></div>
    </div>`;
}
/* Bit rate of this channel as measured by the app (packets of its PIDs), or N/A. Never a fixed number. */
function ibRate(ch) {
  if (NATIVE) { const k = Engine.signal?.programKbps; return k ? `${t('Bitrate')}: ${(k / 1000).toFixed(1)} Mb/s` : `${t('Bitrate')}: ${t('N/A')}`; }
  return ch.kbps ? `${t('Bitrate')}: ${(ch.kbps / 1000).toFixed(1)} Mb/s` : '';
}
/* The buttons of the bar. Each one does what it says (ibAction); the slim design shows them as icons. */
function ibButtons(ch) {
  const r = typeof ipaBarState === 'function' ? ipaBarState(ch) : null;
  const audioLang = ch.audio?.[S.player.audio] ?? ch.audio?.[0];
  // The info bar shows the weather whenever a city is set and a forecast is loaded, independent of the
  // top-bar weather switch, so it is always available over the picture.
  const wx = typeof WX !== 'undefined' && WXS().city && WX.data?.now ? WX.data.now : null;
  const list = [
    { id: 'epg', label: t('Guide'), on: true },
    { id: 'fav', label: t('Fav'), on: true, active: !!ch.fav?.length },
    { id: 'ipa', label: t('IP Audio'), sub: r ? t({ playing: 'Playing', connecting: 'Connecting', retrying: 'Reconnecting', failed: 'Could not play', stopped: 'Stopped' }[r.state] || '') : '', state: r?.state || '', on: true },
    { id: 'audio', label: t('Audio'), sub: [ch.acodec, t(langName(audioLang) || '')].filter(Boolean).join(' · '), on: !!(ch.audio?.length || ch.acodec) },
    { id: 'sub', label: t('Subtitle'), sub: ch.subs?.length ? `${ch.subs.length}` : '', on: !!ch.subs?.length },
    { id: 'txt', label: 'TXT', on: !!ch.txt },
  ];
  if (wx) list.push({ id: 'wx', label: wxTemp(wx.temp), sub: WXS().city.name, sym: wxKind(wx.symbol)?.icon || 'wx-cloud', on: true });
  list.push({ id: 'set', label: t('Settings'), on: true });
  return list;
}
/* A button of the bar, pressed in the page or (in the Windows app) on the bar over the picture. */
function ibAction(id) {
  const c = curCh();
  if (id === 'audio') return A['ib-audio']();
  if (id === 'sub') return A['ib-sub']();
  if (id === 'txt') return A['ib-txt']();
  ibHide();
  if (id === 'epg') go('epg');
  else if (id === 'fav' && c) A['toggle-fav']({ dataset: { v: c.id } });
  else if (id === 'ipa') A['ipa-pick']?.();
  else if (id === 'wx') A['wx-open']?.();
  else if (id === 'set') { setCat = 'osd'; go('preferences'); }
}
A['ib-act'] = el => ibAction(el.dataset.v);
if (NATIVE) window.chrome.webview.addEventListener('message', e => { if (e.data?.evt === 'osdAction') ibAction(e.data.act); });

/* ---------- Drawing ---------- */
const IBI = {   /* icons drawn for the bar only */
  dish: '<path d="M4 10a7.31 7.31 0 0 0 10 10Z"/><path d="m9 15 3-3"/><path d="M17 13a6 6 0 0 0-6-6"/><path d="M21 13A10 10 0 0 0 11 3"/>',
  tower: '<path d="M4.9 16.1a10 10 0 0 1 0-13.2"/><path d="M7.8 13.2a6 6 0 0 1 0-7.4"/><path d="M16.2 5.8a6 6 0 0 1 0 7.4"/><path d="M19.1 2.9a10 10 0 0 1 0 13.2"/><circle cx="12" cy="9.5" r="1.5"/><path d="M12 11v10M9 21h6"/>',
};
const ibIcon = n => `<svg class="i" viewBox="0 0 24 24" aria-hidden="true">${IBI[n]}</svg>`;
function ibLogo(d) {
  const p = d.picon;
  const inner = p.src ? `<img src="${esc(p.src)}" alt="">` : `<span class="ib-mono" style="background:linear-gradient(130deg,${esc(p.c1 || '#3a4678')},${esc(p.c2 || '#1d2547')})">${esc(p.code || 'TV')}${p.num ? `<em>${esc(p.num)}</em>` : ''}</span>`;
  return `<div class="ib-logo"><span class="ib-logo-in">${inner}</span></div>`;
}
Object.assign(ICONS, { note: '<path d="M9 18V5l12-2v13"></path><circle cx="6" cy="18" r="3"></circle><circle cx="18" cy="16" r="3"></circle>' });
const IB_ICON = { epg: 'tv', fav: 'star', ipa: 'note', audio: 'vol', sub: 'cc', txt: 'text', set: 'gear', info: 'info' };
function ibSeg(pct) {
  const n = pct == null ? 0 : Math.round(pct / 10);
  return `<span class="ib-seg">${Array.from({ length: 10 }, (_, i) => `<i class="${i < n ? 'on' : ''}"></i>`).join('')}</span>`;
}
function infobarHTML(d) {
  const slim = d.style === 'minimal';
  const val = m => (m.db != null ? `${m.db} dB` : m.dbm != null ? `${m.dbm} dBm` : m.pct == null ? esc(m.text || '—') : `${m.pct}%`);
  const sigRow = (icon, label, m) => `<div class="ib-srow">${icon}<b>${label}</b><span class="ltr">${val(m)}</span>${ibSeg(m.pct)}</div>`;
  const btn = b => `<button class="ib-btn ${b.on ? '' : 'off'} ${b.active ? 'active' : ''} ${b.state ? 'st-' + esc(b.state) : ''}" data-act="ib-act" data-v="${b.id}" aria-label="${esc(b.label)}" data-tip="${esc(b.label)}">${ic(b.id === 'wx' ? b.sym : IB_ICON[b.id] || 'info', b.id === 'fav' && b.active ? 'fill' : '')}${slim ? '' : `<span>${esc(b.label)}</span>${b.sub ? `<small dir="auto">${esc(b.sub)}</small>` : ''}`}</button>`;
  const btns = slim ? d.btns.filter(b => ['ipa', 'audio', 'sub', 'fav', 'wx'].includes(b.id)) : d.btns;
  const epg = d.now || d.next
    ? `<div class="ib-now"><span class="ib-t ltr">${esc(d.now?.time || '')}</span><b dir="auto">${esc(d.now?.title || '—')}</b></div>
       <div class="ib-progrow"><span class="ib-prog"><i style="width:${d.now?.pct ?? 0}%"></i></span><span class="ib-left ltr">${esc(d.now?.left || '')}</span></div>
       ${slim ? '' : `<div class="ib-next"><span class="ib-t ltr">${esc(d.next?.time || '')}</span><span dir="auto">${esc(d.next?.title || '—')}</span></div>`}`
    : `<div class="ib-none">${esc(d.noEpg)}</div>`;
  return `<div class="ib-top">${ibLogo(d)}
      <div class="ib-id"><b dir="auto">${esc(d.name)}</b><span class="ib-ch">${esc(d.ch)}${d.fav ? ic('star', 'fill') : ''}${ic(d.fta ? 'unlock' : 'lock')}</span>${slim ? '' : `<small class="ib-satl ltr">${esc(d.satLine)}</small>`}</div>
      <div class="ib-epg">${epg}</div>
      <div class="ib-sig">${sigRow(ibIcon('dish'), d.sLabel, d.agc)}${sigRow(ic('signal'), d.qLabel, d.snr)}${slim || !d.rate ? '' : `<small class="ib-rate ltr">${esc(d.rate)}</small>`}</div>
      ${d.q || d.codec ? `<div class="ib-q">${d.q ? `<span class="ib-hd">${esc(d.q)}</span>` : ''}${slim ? '' : `<small class="ltr">${esc(d.codec)}</small>`}</div>` : ''}
      ${slim ? `<div class="ib-btns">${btns.map(btn).join('')}</div>` : ''}
      <div class="ib-clock"><b class="ltr">${esc(d.time)}</b><span dir="auto">${esc(d.date)}</span></div></div>
    ${slim ? '' : `<div class="ib-btns">${btns.map(btn).join('')}</div>`}`;
}

/* ---------- Showing and hiding ---------- */
const ibOn = () => IB.pinned || IB.hover || Date.now() < IB.until;
function ibRender() {
  const visible = ibOn() && S.view === 'live' && S.layout.video && S.mode === 'live' && S.player.playing && !$('#stage-over')?.children.length;
  const d = visible ? infobarData() : null;
  if (NATIVE) {
    const msg = JSON.stringify(d);
    if (msg !== IB.last) { IB.last = msg; window.chrome.webview.postMessage({ cmd: 'osd', show: !!d, data: d }); }
    return;
  }
  const stage = $('#stage');
  if (!stage) return;
  let el = $('#ib');
  if (!el) { el = document.createElement('div'); el.id = 'ib'; el.className = 'ib-wrap'; el.setAttribute('role', 'status'); stage.append(el); }
  stage.classList.toggle('ib-on', !!d);
  el.classList.toggle('show', !!d);
  el.dataset.size = S.settings.osdSize || 'compact';
  el.dataset.style = S.settings.osdStyle || 'nova';
  /* every design draws the receiver-skin layout; v-<design> only changes the colours and the shape */
  if (d) el.innerHTML = `<div class="ib s-enigma2 v-${esc(d.style)}" dir="ltr">${enigma2HTML(d)}</div>`;
}
/* Shows the bar for the chosen time (Settings, Info bar). Showing it again only ever makes the time longer,
   and it stays while the mouse is over it; it hides when the time is up and the mouse has left. */
function ibShow(sec) {
  const s = sec ?? osdSecs();
  if (s === 0) IB.pinned = true;
  IB.until = Math.max(IB.until, Date.now() + (s || 8) * 1000);
  ibArm();
  ibRender();
}
function ibArm() {
  clearTimeout(IB.timer);
  if (!IB.pinned) IB.timer = setTimeout(ibRender, Math.max(0, IB.until - Date.now()) + 30);
}
function ibHide() { IB.pinned = false; IB.hover = false; IB.until = 0; clearTimeout(IB.timer); ibRender(); }
A.infobar = () => (ibOn() ? ibHide() : ibShow(osdSecs() || 8));
/* The mouse over the bar keeps it; leaving it gives two more seconds. */
function ibHover(on) {
  IB.hover = on;
  if (!on) { IB.until = Math.max(IB.until, Date.now() + 2000); ibArm(); }
  ibRender();
}

/* A channel change shows the bar, when the setting allows it. */
const tuneBase = tune;
tune = id => { tuneBase(id); if (S.settings.osdZap !== false && chById(id)) ibShow(); };

A['ib-audio'] = el => {
  if (NATIVE) { window.chrome.webview.postMessage({ cmd: 'cycleAudio' }); return; }
  A.tracks(el);
};
A['ib-sub'] = el => {
  if (NATIVE) { window.chrome.webview.postMessage({ cmd: 'cycleSub' }); return; }
  A.tracks(el);
};
A['ib-txt'] = () => {
  if (NATIVE) { window.chrome.webview.postMessage({ cmd: 'teletext' }); return; }
  toast(t(curCh()?.txt ? 'Teletext shows in the Windows app.' : 'This channel carries no teletext.'), 'warn');
};

document.addEventListener('keydown', e => {
  if (e.target.matches?.('input,select,textarea') || modals.length || S.view !== 'live') return;
  const k = e.key.toLowerCase();
  if (k === 'i') A.infobar();
  else if (k === 'escape' && ibOn()) ibHide();
  else if (k === 'a' && NATIVE) A['ib-audio']();
  else if (k === 's' && NATIVE) A['ib-sub']();
  else if (k === 't' && NATIVE) A['ib-txt']();
});
/* Moving the mouse over the picture brings the bar back for a moment, like a receiver remote's info key. */
let ibMoveAt = 0;
$('#main')?.addEventListener('mousemove', e => {
  if (S.settings.osdMouse === false || !e.target.closest?.('#stage') || e.target.closest?.('.controls')) return;
  if (e.target.closest?.('#ib')) { if (!IB.hover) ibHover(true); return; }
  if (IB.hover) ibHover(false);
  if (Date.now() - ibMoveAt < 400) return;            /* moving keeps the bar up, without redrawing it all the time */
  ibMoveAt = Date.now();
  ibShow();
});
$('#main')?.addEventListener('mouseleave', () => { if (IB.hover) ibHover(false); });
setInterval(() => { if (ibOn()) ibRender(); }, 1000);
onPlayerDrawn = () => { if (ibOn() || IB.last !== 'null') ibRender(); };
