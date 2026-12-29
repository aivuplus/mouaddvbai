/* Windows app mode. Runs only inside the YOURINADVB window, where the page talks to the real engine.
   In a browser this file does nothing and the demo stays as it was reviewed. */
const Engine = { tuners: [], opened: false, name: '', caps: null, signal: null, stats: {}, lastTune: null, lockWait: 0, retryAt: 0, recording: false, recStart: 0, satipServers: [], satipScanning: false, enigma2Services: [], enigma2Loading: false };
if (NATIVE) (() => {
  const post = o => window.chrome.webview.postMessage(o);
  const engine = (cmd, data = {}) => post({ to: 'engine', cmd, ...data });
  document.documentElement.classList.add('native');

  /* ---------- Tuning ---------- */
  const portIndex = p => ({ A: 0, B: 1, C: 2, D: 3 }[p] ?? -1);
  function tuneRequest(sat, tp) {
    const s = S.settings, mode = s.diseqc;
    return {
      freqMHz: tp.freq, pol: tp.pol, symbolRate: tp.sr, fec: tp.fec, mod: tp.mod, std: tp.std, rollOff: tp.ro, pilot: tp.pilot,
      lnb: { lowMHz: Number(s.lof1), highMHz: Number(s.lof2), switchMHz: Number(s.lofSw) },
      diseqc: mode,
      port: mode === 'None' ? -1 : portIndex(sat.port || 'None'),
      uncommitted: (mode === '1.1' || mode === '1.2') && sat.uncommitted && sat.uncommitted !== 'None' ? Number(sat.uncommitted) - 1 : -1,
      motorPosition: mode === '1.2' ? Number(sat.motorPos) || 0 : 0,
      isi: isSet(tp.isi) ? Number(tp.isi) : -1, plsMode: tp.pls || 'Root', plsCode: Number(tp.plsCode) || 0,
      t2mi: !!tp.t2mi, t2miPid: Number(tp.t2miPid) || 4096, t2miPlp: tp.t2mi && isSet(tp.plp) ? Number(tp.plp) : -1,
      ...t2miKeyFields(sat, tp),
    };
  }
  /* BISS key of a scrambled T2-MI PID: the engine descrambles that PID before T2-MI decapsulation. */
  function t2miKeyFields(sat, tp) {
    const m = tp.t2mi && S.biss?.length ? bissForT2mi(S.biss, tp, sat, knownIds(S.channels, S.sats)) : { key: null };
    return m.key ? { t2miBiss: bissCheck(m.key.key).key, t2miBissId: String(m.key.id), t2miBissLabel: m.key.label || '' } : { t2miBiss: '', t2miBissId: '', t2miBissLabel: '' };
  }
  const sameTp = (a, b) => a && b && a.freqMHz === b.freqMHz && a.pol === b.pol && a.symbolRate === b.symbolRate && a.port === b.port && a.uncommitted === b.uncommitted
    && a.isi === b.isi && a.plsCode === b.plsCode && a.plsMode === b.plsMode && a.t2mi === b.t2mi && a.t2miPid === b.t2miPid && a.t2miPlp === b.t2miPlp && (a.t2miBiss || '') === (b.t2miBiss || '');

  /* Playback settings that LibVLC applies (Settings: Playback, Audio, Video) and the channel's own audio delay. */
  const LANGS = { Arabic: 'ara,ar', English: 'eng,en', French: 'fre,fra,fr' };
  playOpts = ch => {
    const s = S.settings;
    return { hw: s.hwAccel !== false, buffer: clamp(Math.round(Number(s.buffer) || 600), 100, 5000), deint: s.deinterlace || 'Auto',
      engine: s.engine === 'lav' ? 'lav' : '',
      alang: LANGS[s.audioLang] || '', slang: LANGS[s.subLang] || '', delayMs: ch ? clamp(Math.round(Number(ch.audioDelay) || 0), -5000, 5000) : 0 };
  };
  /* "play" also tells the engine which program is watched: plugins (MD-API) get it with On_Channel_Change. */
  function playMsg(ch, sat, tp, req) {
    sat = sat || satById(ch.sat); tp = tp || tpOf(ch); req = req || (sat && tp ? tuneRequest(sat, tp) : null);
    const pos = sat ? Math.round((Number(sat.pos) || 0) * 10) * (sat.dir === 'W' ? -1 : 1) : 0;
    return { cmd: 'play', sid: ch.sid, name: ch.name || '', provider: ch.provider || '', freqMHz: tp ? tp.freq : 0, pol: tp ? tp.pol : 'H', symbolRate: tp ? tp.sr : 0,
      satPosition: pos, number: Number(ch.lcn) || 0, serviceType: Number(ch.svcType) || 0, diseqcPort: req && req.port >= 0 ? req.port + 1 : 0,
      ...bissFields(ch, sat, tp), ...(typeof relayField === 'function' && relayField(ch, sat) ? { relay: relayField(ch, sat) } : {}), opts: playOpts(ch) };
  }
  /* The BISS key for a channel (biss.js rules: hand link, saved identity, or SID/ONID/TSID, frequency, polarization,
     satpos and PID from the key file; never PID or satpos alone). Two different keys at the same rank: none is sent. */
  function bissMatch(ch, sat, tp) {
    if (!S.biss?.length) return { key: null };
    return bissFor(S.biss, ch, tp, sat, knownIds(S.channels, S.sats));
  }
  function bissFields(ch, sat, tp) {
    const m = bissMatch(ch, sat, tp);
    /* Feed keys (Feed Keys screen): the newest key posted for this transponder, unless your own key is newer
       (feeds.js feedChoice). A T2-MI inner channel takes its key from the T2-MI rules only. */
    const feed = S.settings.feedAuto !== false && FEEDS.list.length && !(tp && tp.t2mi)
      ? feedFor(FEEDS.list, Number(tp?.freq ?? ch.f), tp?.pol ?? ch.p, satTenths(sat), Number(tp?.sr) || 0) : null;
    const pick = feedChoice(m, feed);
    if (pick.use === 'feed') return { biss: feed.key, bissId: feedKeyId(feed), bissLabel: feed.name, bissHow: 'feed' };
    if (!m.key) return { biss: '', bissId: '', bissLabel: '', bissHow: m.ambiguous ? 'conflict' : '' };
    return { biss: bissCheck(m.key.key).key, bissId: String(m.key.id), bissLabel: m.key.label || '', bissHow: m.how };
  }
  /* ---------- Feed keys: posts of the owner's key channel, through the license server ---------- */
  feedsFetch = force => {
    if (FEEDS.loading && !force) return;
    FEEDS.loading = true; FEEDS.tried = Date.now();
    post({ cmd: 'feedsFetch' });
    setTimeout(() => { if (FEEDS.loading && Date.now() - FEEDS.tried >= 30000) { FEEDS.loading = false; if (S.view === 'feeds') refresh(); } }, 30500);
  };
  function onFeeds(m) {
    const ch = Engine.opened && S.player.playing ? curCh() : null;
    const before = ch ? bissFields(ch, satById(ch.sat), tpOf(ch)).biss : '';
    if (!feedsOnData(m)) return;
    if (!ch) return;
    const f = bissFields(ch, satById(ch.sat), tpOf(ch));
    if (f.biss !== before) {
      bissApplyNow();                                       /* a new key for the channel that plays: used at once */
      if (f.bissHow === 'feed') toast(`${t('Key from your key channel applied')}: ${f.bissLabel}`, 'good');
    }
  }
  /* every 30 s: a new list when the last one is older than the chosen interval (default 2 minutes) */
  setInterval(() => {
    if (S.settings.feedAuto === false && S.view !== 'feeds') return;
    const every = (Number(S.settings.feedEvery) || 2) * 60e3, since = Date.now() - (FEEDS.at || 0);
    if (since >= every && Date.now() - (FEEDS.tried || 0) >= Math.min(every, 60e3)) feedsFetch();
  }, 30e3);
  setTimeout(() => feedsFetch(), 8000);                    /* after the license check of the start */
  /* Keys changed while a channel plays: the engine takes the new key without restarting the picture. */
  bissApplyNow = () => {
    if (!Engine.opened || !S.player.playing) return;
    const ch = curCh(); if (!ch) return;
    const f = bissFields(ch, satById(ch.sat), tpOf(ch));
    engine('programKey', { sid: ch.sid, biss: f.biss, bissId: f.bissId, bissLabel: f.bissLabel });
  };
  /* Engine status: a key is marked verified only when the engine measured it (valid PES after descrambling). */
  function bissOnStatus(m) {
    const L = m.biss, now = L && L.id ? `${L.id}|${L.state}` : '';
    if (now === Engine.bissState) return;
    Engine.bissState = now;
    if (L && String(L.id || '').startsWith('feed:')) {         /* a feed key (Feed Keys screen) */
      if (L.state === 'verified') toast(`${t('Feed key verified')}: ${L.label || ''}`, 'good');
      else if (L.state === 'failed') toast(`${L.label || ''} (${t('from your key channel')}): ${t('Applied, not descrambling (wrong key?)')}`, 'bad');
      else if (L.state === 'nocsa') toast(t('A BISS key is linked, but FFDecsa.dll is not loaded (CAM page).'), 'warn');
      if (S.view === 'feeds' && !modals.length) refresh();
      return;
    }
    const b = L && L.id ? (S.biss || []).find(x => String(x.id) === String(L.id)) : null;
    if (b && L.state === 'verified') {
      b.verifiedAt = new Date().toISOString(); b.verifiedOn = L.channel || curCh()?.name || ''; save();
      toast(`${t('Descrambling verified')}: ${b.label}`, 'good');
    } else if (b && L.state === 'failed') toast(`${b.label}: ${t('Applied, not descrambling (wrong key?)')}`, 'bad');
    else if (b && L.state === 'nocsa') toast(t('A BISS key is linked, but FFDecsa.dll is not loaded (CAM page).'), 'warn');
    if (S.view === 'biss' && !modals.length) refresh();
  }
  /* When a scrambled channel is descrambled only after a delay (the card server can take 10-20 s to return the first
     control word), VLC has already been fed scrambled data and gives up on the audio/video (it does not recover on
     its own). The moment the engine confirms descrambling, restart the player once so VLC re-initialises on the clean
     stream. The duplicate play is ignored by the engine's program guard, so the card session is not disturbed. A
     channel that descrambles quickly (within ~2.5 s, e.g. a ready key) never triggers this - VLC already had a clean
     start. Free-to-air channels never scramble, so they never need it either. */
  function cleanRestart(m) {
    const st = m && m.program && m.program.state;
    if (st !== 'descrambled') return;
    if (!S.player.playing || Engine.descrRestarted) return;
    Engine.descrRestarted = true;                               /* once per channel change, whatever we decide */
    if (Date.now() - (Engine.playStartedAt || 0) < 2500) return;  /* fast key: VLC already started on clean data */
    const ch = curCh(); if (!ch) return;
    post(playMsg(ch, satById(ch.sat), tpOf(ch)));               /* re-init VLC on the now-clean stream */
  }
  const sendAudio = () => { post({ cmd: 'volume', value: S.player.vol }); post({ cmd: 'mute', value: S.player.muted }); };
  /* leave the Enigma2 receiver stream and give the engine back to the satellite card (then the last channel plays again) */
  window.e2BackToCard = () => {
    if (typeof E2 === 'undefined') return false;
    const wasE2 = E2.borrowed || Engine.caps?.sourceKind === 'enigma2' || Engine.e2Resume;
    E2.borrowed = false; E2.playing = null; E2.pending = null; Engine.e2Resume = null;
    if (!wasE2) return false;
    post({ cmd: 'stop' });
    Engine.resumeTune = S.player?.ch && chById(S.player.ch) ? S.player.ch : ''; Engine.opening = true; Engine.lastTune = null;
    engine('open', TS().kind === 'streamreader' ? { source: 'streamreader', index: Number(TSsr().index) || 0 } : { index: Number(S.settings.device) || 0 });
    toast(t('Switching back to the satellite card…'));
    return true;
  };
  tune = id => {
    const ch = chById(id);
    if (!ch) return;
    if (ch.locked && !unlocked.has(id)) { askPin(ch); return; }
    /* the engine was reading an Enigma2 receiver (Enigma2 screen): reopen the satellite card, then tune */
    if (typeof E2 !== 'undefined' && E2.borrowed && Engine.caps?.sourceKind === 'enigma2') {
      E2.borrowed = false; E2.playing = null; Engine.resumeTune = id; Engine.opening = true; Engine.lastTune = null;
      engine('open', TS().kind === 'streamreader' ? { source: 'streamreader', index: Number(TSsr().index) || 0 } : { index: Number(S.settings.device) || 0 });
      toast(t('Switching back to the satellite card…'));
      return;
    }
    if (!Engine.opened) { toast(t('No satellite tuner found'), 'warn'); return; }
    const sat = satById(ch.sat), tp = tpOf(ch);
    if (!sat || !tp) { toast(t('This channel has no transponder. Scan it again.'), 'bad'); return; }
    const req = tuneRequest(sat, tp);
    if (Engine.recording && !sameTp(req, Engine.lastTune)) { toast(t('A recording is running on another transponder. Stop it first, or pick a channel on the same transponder.'), 'warn'); return; }
    S.player.ch = id; S.player.audio = 0; S.player.sub = -1; S.player.playing = true; save();
    if (!sameTp(req, Engine.lastTune)) {
      if ((Engine.pips || []).length) post({ cmd: 'pipCloseAll' });   /* PIP shows channels of the old transponder only */
      engine('tune', req); Engine.lastTune = req; Engine.lockWait = Date.now() + 8000;
      Engine.signal = null; Engine.tuneSeq = (Engine.tuneSeq || 0) + 1;     /* nothing from the previous transponder is shown */
    } else if (Engine.signal) Engine.signal = { ...Engine.signal, programKbps: null };   /* same transponder: only the channel rate is new */
    updateSignalView(true);
    sendAudio();
    post({ cmd: 'aspect', value: S.player.aspect });
    if (typeof picMsg === 'function') post(picMsg());
    post({ cmd: 'stereo', mode: S.settings.stereo || 'stereo' });
    Engine.extActive = false;                                    /* a new channel plays here again */
    post(playMsg(ch, sat, tp, req));
    Engine.playStartedAt = Date.now(); Engine.descrRestarted = false;   /* for the clean-restart below */
    tuning = true;
    if (S.view === 'live') { renderPlayer(); renderList(true); renderNow(); renderCards(); renderStatus(); }
    const P = Engine.plugins, bm = bissMatch(ch, sat, tp);
    if (bm.ambiguous) toast(t('Two different BISS keys match this channel. None was applied: fix the links in BISS Manager.'), 'warn');
    else if (bm.key) { if (P && P.csa && !P.csa.loaded) toast(t('A BISS key is linked, but FFDecsa.dll is not loaded (CAM page).'), 'warn'); }
    else if (!ch.fta && !(P && P.csa && P.csa.loaded && (P.plugins || []).some(x => x.state === 'Running'))) toast(t('This channel is scrambled. It needs a decryption plugin and FFDecsa.dll (CAM page).'), 'warn');
    setTimeout(() => { tuning = false; if (S.view === 'live') renderPlayer(); }, 700);
  };
  A['toggle-play'] = () => {
    const p = S.player; p.playing = !p.playing; save();
    if (p.playing) { const c = curCh(); if (c) post(playMsg(c)); } else post({ cmd: 'stop' });
    renderPlayer();
  };
  A.stop = () => { S.player.playing = false; save(); post({ cmd: 'stop' }); renderPlayer(); };
  const baseMute = A['toggle-mute'];
  A['toggle-mute'] = () => { baseMute(); post({ cmd: 'mute', value: S.player.muted }); };
  const baseVol = CHG.vol;
  CHG.vol = el => { baseVol(el); post({ cmd: 'volume', value: S.player.vol }); post({ cmd: 'mute', value: S.player.muted }); };
  A['set-aspect'] = el => { S.player.aspect = el.dataset.v; save(); closePop(); post({ cmd: 'aspect', value: el.dataset.v }); renderPlayer(); };
  let trackAnchor = null;
  A.tracks = el => { trackAnchor = el; post({ cmd: 'tracks' }); };
  /* Audio delay of the current channel: the wanted value is saved with the channel; the line under it shows
     only what LibVLC reported as applied. */
  const delayHTML = () => {
    const c = curCh(), want = Math.round(Number(c?.audioDelay) || 0), ap = Engine.audioDelay;
    const applied = ap && ap.ch === c?.id ? (ap.ok ? `${t('Applied by the player')}: <b class="ltr">${ap.ms} ms</b>` : t('The player refused this delay.')) : t('Not confirmed by the player yet.');
    return `<h4>${t('Audio delay')}</h4><div class="row nw" style="padding:2px 9px;gap:6px"><button class="btn sm" data-act="ad-step" data-v="-50">−50</button><b class="ltr" id="ad-val" style="min-width:70px;text-align:center">${want} ms</b><button class="btn sm" data-act="ad-step" data-v="50">+50</button><button class="btn sm" data-act="ad-step" data-v="0">${t('Reset')}</button></div>
      <div class="hint" id="ad-state" style="padding:2px 9px 6px">${applied}</div>`;
  };
  function showTracks(m) {
    if (!trackAnchor?.isConnected) return;
    const list = (items, act) => items.map(i => mi(act, i.name, { v: i.id })).join('');
    openPop(trackAnchor, `<h4>${t('Audio track')}</h4>${list(m.audio, 'set-audio') || `<div class="hint" style="padding:4px 9px">${t('Not available')}</div>`}<h4>${t('Subtitles')}</h4>${list(m.subs, 'set-sub') || `<div class="hint" style="padding:4px 9px">${t('This channel carries no subtitle stream.')}</div>`}${mi('sub-file', 'Load subtitle file (SRT)…', { icon: 'cc' })}<div id="ad-box">${curCh() && S.view !== 'iptv' ? delayHTML() : ''}</div>`);
  }
  A['ad-step'] = el => {
    const c = curCh(); if (!c) return;
    const d = Number(el.dataset.v);
    c.audioDelay = d === 0 ? 0 : clamp(Math.round(Number(c.audioDelay) || 0) + d, -5000, 5000);
    if (!c.audioDelay) delete c.audioDelay;
    save();
    Engine.audioDelay = null;                                       /* until the player confirms the new value */
    post({ cmd: 'audioDelay', ms: Math.round(Number(c.audioDelay) || 0) });
    const b = $('#ad-box'); if (b) b.innerHTML = delayHTML();
  };
  /* an external subtitle file for what plays now (the app opens the Windows file dialog) */
  A['sub-file'] = () => { closePop(); post({ cmd: 'subFile' }); };
  window.chrome.webview.addEventListener('message', e => {
    const m = e.data;
    if (m.evt !== 'subFileLoaded') return;
    toast(m.ok ? `${t('Subtitles')}: ${m.name}` : t('The player could not use that subtitle file. Start playing first, then load it.'), m.ok ? 'good' : 'bad');
  });
  A['set-audio'] = el => { post({ cmd: 'setAudio', id: Number(el.dataset.v) }); closePop(); };
  A['set-sub'] = el => { post({ cmd: 'setSub', id: Number(el.dataset.v) }); closePop(); };
  /* External player: the Windows app serves the channel on screen on 127.0.0.1 and starts MPC-HC / MPC-BE / PotPlayer /
     VLC with it; the built-in player stops so the picture is decoded once. Press the same button to watch here again. */
  A['ext-detect'] = () => post({ cmd: 'extPlayers' });
  const udpMsg = () => ({ cmd: 'udpStart', host: String(S.settings.udpHost || '127.0.0.1').trim(), port: clamp(Math.round(Number(S.settings.udpPort) || 1234), 1, 65535), whole: !!S.settings.udpWhole });
  A['udp-toggle'] = () => {
    const on = !(Engine.udp && Engine.udp.on);
    S.settings.udpOn = on; save();
    post(on ? udpMsg() : { cmd: 'udpStop' });
  };
  A['ext-browse'] = () => post({ cmd: 'extBrowse' });
  /* ---------- Picture in picture: other channels of the tuned transponder, in small windows ---------- */
  const tpMates = ch => { const tp = ch && tpOf(ch); return tp ? S.channels.filter(c => c.id !== ch.id && c.sat === ch.sat && !c.hidden && c.sid != null && (() => { const x = tpOf(c); return x && x.pol === tp.pol && Math.abs(Number(x.freq) - Number(tp.freq)) <= 3 && streamKey(x) === streamKey(tp); })()) : []; };
  const pipOpen = c => post({ cmd: 'pipOpen', sid: c.sid, name: c.name || '', opts: playOpts(c) });
  function pipPopHTML() {
    const ch = curCh(), mates = tpMates(ch), open = new Set(Engine.pips || []);
    return `<h4>${t('Picture in picture')}</h4>`
      + (mates.length ? `<div class="scroll" style="display:grid;gap:2px;max-height:320px">${mates.map(c => `<div class="row nw" style="min-height:30px"><span class="sp" style="min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(c.name)}</span>`
        + `<button class="btn sm ${open.has(c.sid) ? 'danger' : ''}" data-act="pip-one" data-v="${esc(c.id)}">${t(open.has(c.sid) ? 'Close' : 'Open')}</button></div>`).join('')}</div>`
        : `<p class="hint">${t('No other channel of this transponder is in your list.')}</p>`)
      + `<div class="row"><button class="btn sm" data-act="pip-all" ${mates.length ? '' : 'disabled'}>${ic('layers')}${t('Open the first four')}</button><button class="btn sm" data-act="pip-close-all" ${open.size ? '' : 'disabled'}>${ic('x')}${t('Close all')}</button></div>`
      + `<p class="hint">${t('Same transponder only: no second tuner is needed. Each window decodes its own picture, so a weak PC may manage only one or two. Double-click a window to watch it here.')}</p>`;
  }
  A['pip-pop'] = el => openPop(el, pipPopHTML());
  /* Screenshot of the picture (LibVLC), saved as PNG; the toast offers to show it in its folder */
  Object.assign(ICONS, { camera: '<path d="M14.5 4h-5L7 7H4a2 2 0 0 0-2 2v9a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V9a2 2 0 0 0-2-2h-3l-2.5-3z"></path><circle cx="12" cy="13" r="3"></circle>' });
  A.snapshot = () => {
    const c = curCh(), name = S.view === 'iptv' && typeof IP !== 'undefined' && IP.cur ? IP.cur.name : c?.name;
    post({ cmd: 'snapshot', name: name || 'YOURINADVB', folder: String(S.settings.snapFolder || '').trim() });
  };
  A['snapshot-show'] = () => post({ cmd: 'showSnapshot' });
  /* the list is open: show the new state (the player bar may have been redrawn, so find its button again) */
  const pipRefresh = () => { const a = $('[data-act="pip-pop"]'); if (a && popEl && popEl.querySelector('[data-act="pip-close-all"]')) openPop(a, pipPopHTML()); };
  A['pip-one'] = el => { const c = chById(el.dataset.v); if (!c) return; if ((Engine.pips || []).includes(c.sid)) post({ cmd: 'pipClose', sid: c.sid }); else pipOpen(c); };
  A['pip-all'] = () => { const open = new Set(Engine.pips || []); tpMates(curCh()).filter(c => !open.has(c.sid)).slice(0, Math.max(0, 4 - open.size)).forEach(pipOpen); };
  A['pip-close-all'] = () => post({ cmd: 'pipCloseAll' });
  A['ext-open'] = () => {
    if (Engine.extActive) { Engine.extActive = false; const c = curCh(); if (c) post(playMsg(c)); renderPlayer(); return; }
    const path = S.settings.extPlayer || '';
    if (!path) { toast(t('Choose an external player first: Settings, Playback, External player.'), 'warn'); return; }
    post({ cmd: 'extOpen', path });
  };
  A.fullscreen = () => {
    /* In the IPTV section, double-click / F / Enter enlarge the IPTV picture (its own full screen), not Live TV's. */
    if (S.view === 'iptv' && typeof IP !== 'undefined' && IP.playing && typeof ipTheater === 'function') { ipTheater(!IP.theater); return; }
    if (S.view === 'enigma2' && typeof E2 !== 'undefined' && E2.playing && typeof e2Theater === 'function') { e2Theater(!E2.theater); return; }
    const on = document.documentElement.classList.toggle('fs');
    post({ cmd: 'fullscreen', on });
    if (on) toast(t('Press Esc or double-click the picture to leave full screen'));
  };
  document.addEventListener('keydown', e => { if (e.key === 'Escape' && document.documentElement.classList.contains('fs')) A.fullscreen(); });
  A['sat-update'] = el => { el.disabled = true; el.textContent = t('Updating'); post({ cmd: 'fetchText', url: SAT_LIST_URL }); };
  function onSatList(m) {
    if (!m.ok) { toast(t('Could not download the transponder list. Check the internet connection.'), 'bad'); if (S.view === 'satellites') refresh(); return; }
    try {
      const r = applySatXml(m.text);
      if (S.view === 'satellites' || S.view === 'scan') refresh();
      toast(`${r.sats} ${t('satellites')}, ${r.tps} ${t('transponders')}`, 'good');
    } catch (e) { toast(t('That file is not a YOURINADVB satellite list.'), 'bad'); }
  }
  A.detect = el => { if (el?.disabled !== undefined) el.disabled = true; engine('list'); };
  A.detect2 = () => engine('list');

  /* ---------- Scan ---------- */
  /* Real HD/SD/4K from the broadcast itself: the DVB service type first, then the actual video codec.
     The channel name is never used to guess quality (an "HD" in a name does not make the stream HD). The
     exact value still comes from the decoded picture when the channel is watched (see 'videoInfo'). */
  const qFromStream = (svcType, codec, radio) => {
    if (radio) return 'R';
    const st = Number(svcType) || 0, cv = (codec || '').toUpperCase();
    if (st === 0x1F) return '4K';                               // HEVC UHD service type
    if (st === 0x11 || st === 0x19 || st === 0x20) return 'HD'; // MPEG-2 HD / H.264 HD / HEVC HD
    if (st === 0x01 || st === 0x16) return 'SD';                // declared SD (MPEG-2 SD / H.264 SD)
    if (cv.includes('265') || cv.includes('HEVC')) return 'HD'; // service type not conclusive: judge by codec
    if (cv.includes('264') || cv.includes('AVC')) return 'HD';
    if (cv.includes('MPEG')) return 'SD';
    return 'SD';
  };
  /* When the picture size could not be read in the scan (scrambled, or no header in time): an H.264/HEVC channel
     declared as SD (type 0x01 is formally MPEG-2 SD, 0x16 H.264 SD - both often set on HD channels) is taken as HD
     when its measured video bitrate is that of HD. The decoded picture corrects it when watched. */
  const qFromScan = f => {
    const q = qFromStream(f.svcType, f.video?.codec, f.type === 'radio');
    const st = Number(f.svcType) || 0, cv = String(f.video?.codec || '').toUpperCase();
    if (q === 'SD' && (st === 0x01 || st === 0x16) && /264|265|AVC|HEVC/.test(cv) && f.vkbps >= 5000) return 'HD';
    return q;
  };
  /* Old lists carried a made-up "720 x 576" for channels never watched, which kept them SD: a size is kept only
     when it was read (scan) or decoded (watching). Once. */
  if (!S.settings.resV) { S.channels.forEach(c => { if (c.res && !c.resSrc) delete c.res; }); S.settings.resV = 1; }
  /* Refresh saved lists with the real value, except channels whose size was read or decoded. */
  S.channels.forEach(c => { if (c.type !== 'radio' && !c.res) { const q = qFromStream(c.svcType, c.vcodec, false); if (q) c.q = q; } });
  function manualTp() {
    const s2 = scan.mstd === 'DVB-S2';
    return { freq: Number(scan.mf), pol: scan.mp, sr: Number(scan.ms), fec: scan.mfec || 'Auto', mod: s2 ? scan.mmod || '8PSK' : 'QPSK', std: s2 ? 'DVB-S2' : 'DVB-S', ro: s2 ? '0.20' : '0.35', pilot: 'Auto',
      isi: isSet(scan.misi) ? Number(scan.misi) : '', pls: scan.mpls || 'Root', plsCode: Number(scan.mplsc) || 0, t2mi: scan.mt2 === '1', t2miPid: Number(scan.mt2pid) || 4096, plp: isSet(scan.mplp) ? Number(scan.mplp) : '' };
  }
  /* Abertis terrestrial feed on Hispasat 30°W: the usual starting point. Only the tuning values are filled in;
     what the stream really contains is found out by Analyze, never assumed. */
  A['scan-abertis'] = () => {
    const sat = S.sats.find(x => Math.abs(lonOf(x) + 30) < 0.6);
    if (sat) scan.sat = sat.id; else toast(t('Add the Hispasat 30°W satellite first.'), 'warn');
    Object.assign(scan, { mode: 'manual', mf: '11342', mp: 'H', ms: '30000', mstd: 'DVB-S2', mmod: '8PSK', mfec: '3/4', misi: '', mpls: 'Root', mplsc: '', mt2: '', mt2pid: 4096, mplp: '', an: null });
    refresh();
  };
  A['scan-analyze'] = () => {
    if (!Engine.opened) { toast(t('No satellite tuner found'), 'warn'); return; }
    const tp = manualTp();
    if (!tp.freq || !tp.sr) { toast(t('Enter the frequency and symbol rate first.'), 'warn'); return; }
    post({ cmd: 'stop' });
    Engine.lastTune = null;
    scan.an = { status: 'running', tp };
    refresh();
    engine('analyze', { id: 'an', seconds: 8, tune: tuneRequest(satById(scan.sat), tp) });
  };
  function onAnalyzeResult(m) {
    if (!scan.an) return;
    scan.an = { status: 'done', tp: scan.an.tp, res: m };
    if (S.view === 'scan') refresh();
  }
  /* Scan the inner stream of a confirmed T2-MI PID with the PLP the analysis looked at. */
  /* Analysis found big scrambled PIDs: try one as a BISS-scrambled T2-MI PID. */
  A['scan-t2pid'] = el => { Object.assign(scan, { mt2: '1', mt2pid: Number(el.dataset.pid) || 4096, mplp: '', mode: 'manual' }); refresh(); $('#f-mt2key')?.focus(); };
  A['scan-inner'] = el => {
    const pid = Number(el?.dataset?.pid), plp = el?.dataset?.plp;
    if (!pid) return;
    Object.assign(scan, { mt2: '1', mt2pid: pid, mplp: plp ?? '', mode: 'manual' });
    A['scan-start']();
  };
  A['scan-start'] = () => {
    const s = satById(scan.sat);
    if (!Engine.opened) { toast(t('No satellite tuner found'), 'warn'); return; }
    if (scan.mode === 'blind') {
      if (!Engine.caps?.blindScan) { toast(t('This card does not report blind scan. Use StreamReader in Settings, Tuner source.'), 'warn'); return; }
      if (!s) return;
      const [lo, hi] = blindRange(), a = Number(scan.bstart ?? lo), b = Number(scan.bstop ?? hi);
      if (!(a >= 950 && b > a && b <= 13000)) { toast(t('Enter a valid frequency range.'), 'warn'); return; }
      const pols = (scan.bpol || 'HV') === 'HV' ? ['H', 'V'] : [scan.bpol];
      post({ cmd: 'stop' });
      Engine.lastTune = null;
      Object.assign(scan, { status: 'running', pct: 0, i: 0, found: [], done: [], log: [`${t('Blind scan')} ${a}-${b} MHz ${pols.join('+')}`], tps: [], gotNit: false, blind: { pols, a, b } });
      engine('blindScan', { startMHz: a, stopMHz: b, pols, tune: tuneRequest(s, { freq: a, pol: pols[0], sr: 27500, fec: 'Auto', mod: 'QPSK', std: 'DVB-S' }) });
      refresh();
      return;
    }
    const all = scan.mode === 'manual' ? [manualTp()] : [...(s?.tps || [])];
    const tps = scan.mode === 'manual' ? all : all.filter(p => !p.skip);       /* blacklisted transponders are passed by */
    if (!tps.length) { toast(t(all.length ? 'Every transponder of this satellite is set to be skipped.' : 'This satellite has no transponders to scan.'), 'warn'); return; }
    post({ cmd: 'stop' });
    Engine.lastTune = null;
    Object.assign(scan, { status: 'running', pct: 0, i: 0, found: [], done: [], log: all.length > tps.length ? [`${t('Skipped')}: ${all.length - tps.length} ${t('transponders')}`] : [], tps, gotNit: false });
    refresh(); scanNext();
  };
  /* A manual T2-MI scan may carry the BISS key of the T2-MI PID typed in the scan form (saved with the channels). */
  const scanKey = () => { const c = bissCheck(scan.mt2key || ''); return scan.mode === 'manual' && scan.mt2 === '1' && c.ok ? c.key : ''; };
  function scanTune(sat, tp) {
    /* Auto T2-MI (Abertis): if an imported decap key points at this transponder, flag it so the scan reads its
       inner channels and applies the key - using the PID from the key file, not a guess. Only transponders you
       have a key for are ever flagged, so no other satellite or transponder is affected. */
    const req = tuneRequest(sat, tp);
    if (!tp.t2mi) return req;
    const typed = scanKey();
    if (typed) { Object.assign(req, { t2miBiss: typed, t2miBissId: '', t2miBissLabel: t('Scan form') }); return req; }
    /* no key typed: use an imported/stored T2-MI PID key that fits this transponder */
    const m = bissForT2mi(S.biss, tp, sat, knownIds(S.channels, S.sats));
    if (m.key) Object.assign(req, { t2miBiss: bissCheck(m.key.key).key, t2miBissId: String(m.key.id), t2miBissLabel: m.key.label || '' });
    return req;
  }
  function scanNext() {
    if (scan.status !== 'running') return;
    if (scan.i >= scan.tps.length) { scan.status = 'done'; scan.pct = 100; if (feedScanDone()) return; if (S.view === 'scan') refresh(); toast(`${t('Scan finished')}: ${scan.found.length}`, 'good'); return; }
    /* Faster per-transponder dwell (early-out when PAT+SDT are in). The NIT lists the whole network, so it is read
       once and then not waited for on every remaining transponder. */
    const wantNit = !!scan.net && !scan.gotNit;
    /* Fast (default): poll every 60 ms, give up a dead transponder after 1.8 s (1 s when the card reports no carrier
       and no quality at all), stop waiting for a missing PMT 1.5 s after the PAT and names. Careful: the old timings. */
    const fast = (S.settings.scanSpeed || 'fast') !== 'careful';
    /* videoMs: a short moment more for clear video headers, so HD/SD comes from the real picture size */
    const timing = fast ? { timeoutMs: 7000, lockMs: 1800, psiSettleMs: 1500, pollMs: 60, noCarrierMs: 1000, videoMs: 1200 } : { timeoutMs: 9000, lockMs: 3000, psiSettleMs: 3500, pollMs: 150, noCarrierMs: 0, videoMs: 1600 };
    const tp = scan.tps[scan.i], sat = satById(scan.sat);
    /* inside an encapsulation (descramble, TS-in-TS, then T2-MI) the channel tables arrive later: wait longer */
    if (tp.t2mi) Object.assign(timing, { timeoutMs: fast ? 14000 : 18000, lockMs: Math.max(timing.lockMs, 4000), psiSettleMs: Math.max(timing.psiSettleMs, 3000), noCarrierMs: 0 });
    /* Auto T2-MI (Abertis): every T2-MI PID the key list has a key for on this frequency is scanned inside, each
       right after this transponder (which is still scanned normally). PIDs from the keys, never guessed. */
    const keyed = tp.t2mi ? [] : t2miKeysForTp(S.biss, tp, sat);
    let at = scan.i + 1;
    for (const { pid } of keyed) {
      if (scan.tps.some(x => x.t2mi && x.pol === tp.pol && Math.abs(x.freq - tp.freq) <= 3 && Number(x.t2miPid) === pid)) continue;
      const inner = { ...tp, id: uid('tp'), t2mi: true, t2miPid: pid };
      delete inner.plp;
      scan.tps.splice(at++, 0, inner);
      scan.log.unshift(`<b>T2-MI</b> ${tp.freq} ${tp.pol}: PID ${pid} — ${t('a stored key fits it, scanning its channels next')}`);
    }
    /* T2-MI detection is on unless switched off in the scan options; always on where the key list names T2-MI PIDs */
    engine('scan', { id: scan.i, ...timing, nit: wantNit, detectT2mi: (S.settings.scanT2auto !== false || keyed.length > 0) && !tp.t2mi, tune: scanTune(sat, tp) });
  }
  function onScanResult(m) {
    const p = scan.tps[scan.i];
    if (!p) return;
    let added = 0;
    (m.services || []).forEach(sv => {
      const video = sv.streams.find(x => x.kind === 'video'), audio = sv.streams.filter(x => x.kind === 'audio');
      const radio = sv.serviceType === 2 || sv.serviceType === 0x0A || (!video && audio.length > 0);
      if (!video && !audio.length) return;
      if ((radio && !scan.radio) || (!radio && !scan.tv) || (scan.fta && !sv.freeToAir)) return;
      scan.found.push({ name: sv.name || `Service ${sv.sid}`, provider: sv.provider, type: radio ? 'radio' : 'tv', fta: sv.freeToAir, caids: Array.isArray(sv.caSystems) ? sv.caSystems : [], tp: p, sid: sv.sid, tsid: sv.tsid, onid: sv.onid || m.onid || 0, svcType: sv.serviceType, vw: Number(sv.videoWidth) || 0, vh: Number(sv.videoHeight) || 0, vkbps: Number(sv.videoKbps) || 0, video, audio, subs: sv.streams.filter(x => x.kind === 'subtitle'), txt: sv.streams.some(x => x.kind === 'teletext') });
      added++;
    });
    /* T2-MI found inside this transponder (Look inside T2-MI feeds): its inner channels are scanned next,
       as a transponder of their own (same frequency, T2-MI PID and PLP), so Save adds them like any other. */
    for (const f of m.t2miFound || []) {
      const plps = Array.isArray(f.plps) && f.plps.length > 1 ? f.plps : [f.plps?.[0] ?? -1];
      plps.forEach((plp, k) => {
        const exists = scan.tps.some(x => x.t2mi && x.pol === p.pol && Math.abs(x.freq - p.freq) <= 3 && Number(x.t2miPid) === f.pid && (plp < 0 || Number(x.plp) === plp));
        if (exists) return;
        const inner = { ...p, id: uid('tp'), t2mi: true, t2miPid: f.pid, ...(plp >= 0 && plps.length > 1 ? { plp } : {}) };
        scan.tps.splice(scan.i + 1 + k, 0, inner);
        scan.log.unshift(`<b>T2-MI</b> ${p.freq} ${p.pol}: PID ${f.pid}${plp >= 0 && plps.length > 1 ? ` PLP ${plp}` : ''} — ${t('scanning its channels next')}`);
      });
    }
    /* A scrambled PID that carries most of the transponder (BISS-scrambled T2-MI, e.g. Abertis): scanned inside
       only when a stored T2-MI key fits it - the key file's PID, a key linked to this transponder, or one saved by a
       manual T2-MI scan. Without a key nothing is added (it cannot be read), the log says so. */
    for (const f of m.t2miCandidates || []) {
      const sat = satById(scan.sat);
      if (scan.tps.some(x => x.t2mi && x.pol === p.pol && Math.abs(x.freq - p.freq) <= 3 && Number(x.t2miPid) === f.pid)) continue;
      const inner = { ...p, id: uid('tp'), t2mi: true, t2miPid: f.pid };
      delete inner.plp;
      const k = typeof bissForT2mi === 'function' ? bissForT2mi(S.biss, inner, sat, knownIds(S.channels, S.sats)) : { key: null };
      if (k.key) {
        scan.tps.splice(scan.i + 1, 0, inner);
        scan.log.unshift(`<b>T2-MI</b> ${p.freq} ${p.pol}: ${t('scrambled PID')} ${f.pid} (${f.share}%) — ${t('a stored key fits it, scanning its channels next')}`);
      } else if (f.share >= 20) scan.log.unshift(`<b>T2-MI?</b> ${p.freq} ${p.pol}: ${t('scrambled PID')} ${f.pid} (${f.share}%) — ${t('add its BISS key (T2-MI) in the BISS Manager to scan inside it')}`);
    }
    /* complete = PAT, SDT and every PMT read: only then may the old results of this transponder be replaced */
    (scan.done ||= []).push({ tp: p, ok: !!(m.locked && m.complete && (m.services || []).length), sids: (m.services || []).map(sv => sv.sid) });
    const sl = typeof streamLabel === 'function' ? streamLabel(p) : '';
    const K = m.t2mi?.key;
    /* FFDecsa not loaded at all (missing / wrong DLL) is told apart from a loaded FFDecsa that left packets scrambled */
    const nocsa = K && K.csaLoaded === false ? `${t('FFDecsa.dll is not loaded')}: ${K.csaError || ''} — ${t('copy the 32-bit FFDecsa.dll beside YOURINADVB')}` : t('FFDecsa.dll did not descramble');
    const kst = K ? `  ${t('Key')}: ${K.packets || 0} ${t('packets')}, ${K.scrambled || 0} ${t('scrambled')}, ${K.notDescrambled || 0} ${t('not descrambled')} → ${({ verified: t('Descrambling verified'), failed: t('No T2-MI packets after descrambling: wrong key or wrong PID.'), nocsa, waiting: t('no packets on this PID') })[K.state] || K.state}` : '';
    const t2 = m.t2mi ? `  ${m.t2mi.mode || 'T2-MI'}: ${m.t2mi.frames ? `PLP ${m.t2mi.plp} (${t('found')}: ${(m.t2mi.plps || []).join(', ')})` : m.t2mi.ts ? `${m.t2mi.ts} ${t('inner TS packets')}` : t('no T2-MI packets on this PID')}${kst}` : '';
    const st = m.stream === 'unsupported' ? `  ${t('the driver has no stream ID setting')}` : /^refused/.test(m.stream || '') ? `  ${t('the driver refused the stream ID')}` : '';
    scan.log.unshift(`${p.freq} ${p.pol} ${p.sr}${sl ? ` [${esc(sl)}]` : ''}  ${m.locked ? '<b>lock</b>' : 'no lock'}${m.locked && !m.complete ? ' (incomplete)' : ''}  +${added}${esc(t2)}${esc(st)}`);
    /* Network search: the NIT lists the other transponders of the network on this satellite. */
    if (Array.isArray(m.transponders) && m.transponders.length) scan.gotNit = true;   /* NIT read: stop waiting for it on later transponders */
    if (scan.net && scan.mode !== 'manual' && Array.isArray(m.transponders)) {
      const lon = lonOf(satById(scan.sat));
      let more = 0;
      m.transponders.forEach(x => {
        if (x.orbital && Math.abs(x.orbital / 10 - lon) > 0.6) return;
        if (x.freqMHz < 10700 || x.freqMHz > 12750 || !x.symbolRate) return;
        if (scan.tps.some(q => Math.abs(q.freq - x.freqMHz) <= 3 && q.pol === x.pol)) return;
        scan.tps.push({ freq: x.freqMHz, pol: x.pol, sr: x.symbolRate, fec: x.fec, mod: x.mod, std: x.std, ro: x.rollOff, pilot: 'Auto' });
        more++;
      });
      if (more) scan.log.unshift(`NIT: +${more} ${t('transponders')}`);
    }
    scan.i++; scan.pct = scan.i / scan.tps.length * 100;
    if (S.view === 'scan') refresh();
    scanNext();
  }
  A['scan-pause'] = () => { if (scan.blind && !scan.tps.length) return; scan.status = 'paused'; refresh(); };
  A['scan-resume'] = () => { scan.status = 'running'; refresh(); scanNext(); };
  A['scan-stop'] = () => {
    if (scan.blind && !scan.tps.length) engine('srStop');                /* the card stops after the band it is sweeping */
    scan.status = 'done'; scan.blind = null; scan.log.unshift('Stopped by user'); refresh();
  };
  /* ---------- Blind scan (StreamReader BLScan2): carriers first, then their channels ---------- */
  function onBlindProgress(m) {
    if (!scan.blind) return;
    scan.pct = Math.round((m.step || 0) / Math.max(1, m.steps || 1) * 50);
    scan.log.unshift(`${t('Searching')} ${m.pol === 'V' ? t('Vertical') : t('Horizontal')}…`);
    if (S.view === 'scan') refresh();
  }
  function onBlindResult(m) {
    if (!scan.blind) return;
    if (m.error === 'notSupported') { scan.status = 'done'; scan.blind = null; toast(t('This card does not report blind scan. Use StreamReader in Settings, Tuner source.'), 'warn'); refresh(); return; }
    if (m.error) toast(`${t('Blind scan')}: ${m.error}`, 'bad');
    const carriers = (m.carriers || []).filter(c => c.locked !== false && c.freqMHz > 0 && c.symbolRateK > 0);
    const tps = [];
    for (const c of carriers) {
      const base = { id: uid('tp'), freq: Math.round(c.freqMHz), pol: c.pol, sr: c.symbolRateK, fec: c.fec || 'Auto', mod: c.mod || 'QPSK', std: c.std || 'DVB-S', ro: '0.35', pilot: c.std === 'DVB-S2' ? 'Auto' : 'Off', blindSnr: c.snrDb };
      const streams = Array.isArray(c.streams) && c.streams.length > 1 ? c.streams : null;
      if (streams) streams.forEach(isi => tps.push({ ...base, id: uid('tp'), isi }));      /* one entry per input stream */
      else tps.push(base);
      scan.log.unshift(`<b>${c.freqMHz.toFixed(1)} ${c.pol} ${c.symbolRateK}</b> ${c.std} ${c.mod} ${c.fec}${c.snrDb ? `  SNR ${c.snrDb} dB` : ''}${streams ? `  ISI ${streams.join(',')}` : ''}`);
    }
    scan.log.unshift(`${t('Transponders found')}: ${carriers.length}`);
    if (m.stopped || scan.status !== 'running' || !tps.length) {
      scan.status = 'done'; scan.blind = null; scan.pct = 100;
      if (!tps.length && !m.stopped) toast(t('The blind scan found no transponder.'), 'warn');
      if (S.view === 'scan') refresh();
      return;
    }
    /* the carriers become the list for the normal channel scan; Save adds the new transponders to the satellite */
    Object.assign(scan, { tps, i: 0, pct: 50 });
    toast(`${t('Transponders found')}: ${carriers.length}. ${t('Scanning their channels…')}`, 'good');
    if (S.view === 'scan') refresh();
    scanNext();
  }
  /* ---------- RF spectrum (StreamReader RFScan) ---------- */
  A['scan-rf'] = () => {
    const s = satById(scan.sat);
    if (!s || !Engine.caps?.spectrum) return;
    const [lo, hi] = blindRange();
    scan.rf = { running: true, series: {} };
    post({ cmd: 'stop' }); Engine.lastTune = null;
    engine('rfScan', { startMHz: lo, stopMHz: hi, stepMHz: 4, pols: ['H', 'V'], tune: tuneRequest(s, { freq: lo, pol: 'H', sr: 27500, fec: 'Auto', mod: 'QPSK', std: 'DVB-S' }) });
    refresh();
  };
  function onRfScan(m) {
    scan.rf ||= { running: true, series: {} };
    if (m.evt === 'rfScanProgress' && m.pol) scan.rf.series[m.pol] = m.points || [];
    if (m.evt === 'rfScanResult') {
      scan.rf.running = false;
      if (m.series) scan.rf.series = m.series;
      if (m.error === 'notSupported') toast(t('This card does not report RF scan.'), 'warn');
      else if (m.error) toast(`${t('Spectrum')}: ${m.error}`, 'bad');
    }
    if (S.view === 'scan') refresh();
  }
  /* A new channel record from a scanned service. */
  function channelFromScan(f, sat, tp, lcn) {
    const radio = f.type === 'radio';
    const words = f.name.replace(/[^\p{L}\p{N} ]/gu, '').trim().split(/\s+/);
    return { id: uid('ch'), lcn, name: f.name, provider: f.provider || '', code: words.slice(0, 2).map(w => w[0] || '').join('').toUpperCase() || 'TV', num: '', kind: radio ? 'radio' : 'news',
      q: radio ? 'R' : (qualityFromRes(f.vw, f.vh) || qFromScan(f)), p1: '#3a4678', p2: '#1d2547', type: f.type, sat: sat.id, f: tp.freq, p: tp.pol, tp: 0,
      vcodec: f.video?.codec || '', acodec: f.audio[0]?.codec || '', res: f.vw && f.vh ? `${f.vw} x ${f.vh}` : '', ...(f.vw && f.vh ? { resSrc: 'scan' } : {}), kbps: 0, sid: f.sid, tsid: f.tsid, vpid: f.video?.pid || 0, apid: f.audio[0]?.pid || 0,
      audio: f.audio.map(a => a.lang || a.codec), subs: f.subs.map(a => a.lang), fta: f.fta, caids: f.caids || [], fav: [], locked: false, hidden: false, onid: f.onid, svcType: f.svcType, txt: f.txt };
  }
  /* The key typed for the T2-MI PID becomes a BISS Manager key linked to the saved transponder. */
  function saveScanKey(sat, tps) {
    const k = scanKey();
    if (!k) return;                                   /* only a key typed in the scan form is saved; imported keys are already stored */
    const mt = manualTp(), tp = tps.find(p => p.pol === mt.pol && Math.abs(p.freq - mt.freq) <= 3 && streamKey(p) === streamKey(mt));
    if (!tp) return;
    const pid = Number(tp.t2miPid) || 4096;
    const rec = { label: `T2-MI PID ${pid} · ${tp.freq} ${tp.pol}`, key: k, target: tp.id, scope: 't2mi', link: { kind: 'tp', sat: sat.id, pos: satTenths(sat), freq: tp.freq, pol: tp.pol, t2miPid: pid, name: `${sat.name} ${tp.freq} ${tp.pol}` } };
    const old = (S.biss || []).find(b => b.scope === 't2mi' && b.target === tp.id);
    if (old) { if (bissCheck(old.key).key !== k) { Object.assign(old, rec); delete old.verifiedAt; delete old.verifiedOn; } }
    else (S.biss ||= []).push({ id: uid('b'), status: 'unverified', ...rec });
  }
  A['scan-save'] = () => {
    const sat = satById(scan.sat);
    if (!sat) return;
    let r;
    try {
      r = mergeScan({ channels: S.channels, sat, found: scan.found, scanned: scan.done || [], build: channelFromScan, newId: uid });
    } catch (e) {
      toast(t('The scan results could not be merged. Your channel list was not changed.'), 'bad');
      return;
    }
    /* swap in only now: until here the saved list was untouched */
    S.channels = r.channels; sat.tps = r.tps;
    r.removedIds.forEach(id => { delete S.picons[id]; });
    saveScanKey(sat, r.tps);
    if (!chById(S.player.ch)) S.player.ch = S.channels[0]?.id;
    scan.found = []; scan.done = [];
    scan.last = { added: r.added, updated: r.updated, removed: r.removed, kept: r.kept, duplicates: r.duplicates };
    save(); refresh();
    toast(`${t('New')}: ${r.added} · ${t('Updated')}: ${r.updated} · ${t('Removed')}: ${r.removed} · ${t('Duplicates prevented')}: ${r.duplicates}`, 'good');
    piconAfterScan(r.newIds);
  };

  /* ---------- DiSEqC motor, DiSEqC 1.2 ---------- */
  const MOTOR = { 'Move west': 'E0316900', 'Move east': 'E0316800', 'Stop motor': 'E03160', 'Go to reference': 'E0316B00' };
  A.motor = el => {
    const name = el.dataset.v;
    if (name === 'Store position') {
      const id = uid('mp'), sat = curSat();
      A[id] = () => {
        const m = modals[modals.length - 1], v = Number(formVals(m).pos);
        if (!(v >= 1 && v <= 255)) { setErr(m, 'pos', t('Enter a position from 1 to 255.')); return; }
        engine('diseqc', { hex: 'E0316A' + v.toString(16).toUpperCase().padStart(2, '0') });
        sat.motorPos = v; save(); closeModal(); toast(`${t('Store position')}: ${sat.name} = ${v}`, 'good');
      };
      openModal({ title: `${t('Store position')}: ${sat?.name || ''}`, width: 380, body: field('Motor position (1 to 255)', 'pos', sat?.motorPos || 1, 'inputmode="numeric"'), foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}">${t('Save')}</button>` });
      return;
    }
    if (!Engine.opened) { toast(t('Motor commands need a connected tuner.'), 'warn'); return; }
    engine('diseqc', { hex: MOTOR[name] });
  };

  /* ---------- Recording ---------- */
  const recTitle = () => {
    const c = curCh(), n = S.settings.recEpgName ? nowNext(c)[0] : null;
    return n ? `${c.name} - ${n.title}` : c.name;
  };
  function startRec(title) { Engine.recTitle = title; post({ cmd: 'recPath', folder: S.settings.recFolder, title }); }
  function stopRec() {
    if (!Engine.recording) return;
    engine('recStop');
    const c = chById(Engine.recCh) || curCh(), mins = Math.max(1, Math.round((Date.now() - Engine.recStart) / 6e4));
    S.recordings.unshift({ id: uid('r'), title: Engine.recTitle || c.name, ch: c.id, at: Engine.recStart, mins, gb: +((Engine.signal?.bitrateKbps || 0) * mins * 60 / 8e6).toFixed(2), path: Engine.recPath });
    pluginEmit('recordingDone', { ...S.recordings[0] });
    Engine.recording = false; recording = null; save(); toast(t('Recording saved to Recordings'), 'good');
    if (S.view === 'live') { renderPlayer(); renderCards(); } else if (S.view === 'recordings') refresh();
  }
  A['toggle-rec'] = () => {
    if (Engine.recording) { if (Sched.active) Sched.active.stopAt = 0; stopRec(); return; }
    if (S.mode !== 'live') { toast(t('Recording needs a tuner with a locked signal.'), 'warn'); return; }
    startRec(recTitle());
  };

  /* ---------- Scheduled recordings ----------
     Checked every few seconds while YOURINADVB is open. A due schedule tunes its channel, records from the
     early margin to the late margin, then repeats daily or weekly, or is removed. */
  const Sched = { active: null };
  function finishTimer(k) {
    if (k.repeat === 'Daily' || k.repeat === 'Weekly') {
      const step = k.repeat === 'Daily' ? 864e5 : 7 * 864e5;
      while (k.start + k.mins * 6e4 <= Date.now()) k.start += step;
      delete k.pid;
    } else S.timers = S.timers.filter(x => x !== k);
    save();
    if (S.view === 'recordings') refresh();
  }
  function schedTick() {
    const now = Date.now(), early = (Number(S.settings.recPad) || 0) * 6e4, late = (Number(S.settings.recPost) || 0) * 6e4;
    const a = Sched.active;
    if (a) {
      if (now >= a.stopAt) { if (Engine.recording) stopRec(); Sched.active = null; finishTimer(a.timer); }
      return;
    }
    const due = S.timers.find(k => now >= k.start - early && now < k.start + k.mins * 6e4);
    if (!due) return;
    const ch = chById(due.ch);
    if (!ch) { finishTimer(due); return; }
    if (!Engine.opened) return;
    if (Engine.recording && Engine.recCh !== ch.id) { toast(`${t('Scheduled recording skipped, the tuner is busy')}: ${due.title}`, 'warn'); finishTimer(due); return; }
    Sched.active = { timer: due, stopAt: due.start + due.mins * 6e4 + late };
    if (Engine.recording) return;                         /* already recording this channel by hand */
    unlocked.add(ch.id);                                  /* a schedule set by the owner is not stopped by the PIN */
    if (S.player.ch !== ch.id || !Engine.lastTune) tune(ch.id);
    toast(`${t('Scheduled recording')}: ${due.title}`, 'good');
    setTimeout(() => { if (Sched.active?.timer === due && !Engine.recording) startRec(`${ch.name} - ${due.title}`); }, 4000);
  }
  setInterval(schedTick, 5000);
  Engine.schedTick = schedTick;      /* lets the tests run a check without waiting */
  A['rec-play'] = el => { const r = S.recordings.find(x => x.id === el.dataset.v); if (r?.path) { go('live'); post({ cmd: 'playFile', path: r.path, opts: playOpts(null) }); S.player.playing = true; } };

  /* ---------- Window and files ---------- */
  A['win-min'] = () => post({ cmd: 'windowMin' });
  A['win-max'] = () => post({ cmd: 'windowMax' });
  const reallyClose = () => { clearTimeout(saveTimer); epgPersist(true); post({ cmd: 'saveState', json: JSON.stringify(S, secretFilter) }); post({ cmd: 'windowClose' }); };
  A['win-close'] = () => {
    if (S.settings.confirmExit) confirmBox({ title: t('Close YOURINADVB?'), msg: Engine.recording ? t('A recording is running. Closing stops it.') : S.timers.length ? t('Scheduled recordings run only while YOURINADVB is open.') : t('Playback stops and the tuner is released.'), yes: t('Close'), onYes: reallyClose });
    else reallyClose();
  };
  A.about = () => openModal({ title: 'YOURINADVB', width: 480, body: `<dl class="kv dl-plain"><dt>${t('Version')}</dt><dd class="ltr">${esc(Engine.appVersion || '1.3.0')} &nbsp;•&nbsp; NOVA DVB Studio 0.3.0</dd><dt>${t('Tuner')}</dt><dd>${esc(Engine.name || t('No tuner'))}</dd><dt>${t('Extension')}</dt><dd>${esc(Engine.caps?.extension || '—')}</dd><dt>${t('Icons')}</dt><dd>Lucide (ISC)</dd><dt>${t('Video')}</dt><dd>LibVLC (LGPL)</dd><dt>${t('Logos')}</dt><dd>picons project (github.com/picons/picons)</dd></dl>`, foot: `<button class="btn" data-act="logs">${t('Open log folder')}</button><button class="btn primary" data-act="modal-close">${t('Close')}</button>` });
  A.logs = () => post({ cmd: 'openLogs' });
  saveFile = async (filename, text) => post({ cmd: 'saveFile', name: filename, text });
  A['pick-folder'] = el => post({ cmd: 'pickFolder', key: el.dataset.v });

  /* ---------- Settings: devices ---------- */
  CAT_BODY.devices = () => {
    const rows = Engine.tuners.map(tn => `<div class="stat" style="gap:6px"><div class="row nw"><b class="sp">${esc(tn.name)}</b>${Engine.opened && Engine.index === tn.index ? stateTag('good', 'In use') : `<button class="btn sm" data-act="open-tuner" data-v="${tn.index}">${t('Use this tuner')}</button>`}</div><span class="sub">${esc(tn.maker || t('Maker not reported'))}</span></div>`).join('');
    const c = Engine.caps;
    const yes = v => stateTag(v ? 'good' : 'idle', v ? 'Reported' : 'Not reported');
    return `${rows || `<div class="empty">${ic('unplug')}<b>${t('No DVB devices found')}</b><span>${t('Connect a card and install its BDA driver, then detect again.')}</span></div>`}
      <div class="row"><button class="btn sm" data-act="detect2">${ic('refresh')}${t('Detect again')}</button></div>
      ${c ? `<div class="set-h">${t('Reported by this tuner')}</div>
      ${sRow('Maker extension', '', `<span class="ltr">${esc(c.extension)}</span>`, true)}${sRow('DiSEqC messages', '', yes(c.rawDiseqc), true)}${sRow('LNB power control', '', yes(c.lnbPowerControl), true)}${sRow('22 kHz control', '', yes(c.toneControl), true)}${sRow('DVB-S2 parameters', '', yes(c.dvbs2Params), true)}` : ''}`;
  };
  A['open-tuner'] = el => { S.settings.device = el.dataset.v; save(); engine('open', { index: Number(el.dataset.v) }); };

  /* ---------- Tuner Source (Phase 2.1): choose BDA vs Network-TS, with a live monitor ---------- */
  /* Only the real app shows this page; the design preview keeps its reviewed screens unchanged. */
  const TS = () => (S.tunerSource ||= { kind: 'bda', net: { proto: 'udp', ip: '', port: '1234', group: '239.0.0.1', url: '' }, satip: { host: '', port: 554, src: '1', manual: '' } });
  const TSsat = () => { const s = TS(); return (s.satip ||= { host: '', port: 554, src: '1', manual: '' }); };
  const TSe2 = () => { const s = TS(); return (s.enigma2 ||= { host: '', webPort: '80', streamPort: '8001', url: '', chName: '' }); };
  CATS.splice(CATS.findIndex(c => c[0] === 'devices') + 1, 0, ['tunersource', 'plug', 'Tuner source']);

  /* The four reception sources. Only BDA and Network-TS are wired; the others are announced as coming soon. */
  const SRC = [
    ['bda', 'cpu', 'BDA – Local DVB card', 'The DVB card in this computer. Default and always available.', true],
    ['networkts', 'globe', 'Network-TS', 'A transport stream over the network (UDP, multicast, RTP or HTTP).', true],
    ['satip', 'sat', 'SAT>IP', 'A SAT>IP server on your network (discovered automatically or added by hand).', true],
    ['enigma2', 'tv', 'Enigma2', 'A receiver running an Enigma2 image — its channels stream over the network (OpenWebif).', true],
    ['streamreader', 'zap', 'StreamReader (TBS, TeVii…)', 'Your card through CrazyCat\'s StreamReader.dll: SNR in dB, blind scan (BLScan2) and RF spectrum. Copy the 32-bit StreamReader.dll beside YOURINADVB.', true]
  ];
  const TSsr = () => { const s = TS(); return (s.sr ||= { index: 0 }); };
  function streamreaderPanel() {
    const info = Engine.srInfo, live = Engine.opened && Engine.caps?.sourceKind === 'streamreader', c = Engine.caps || {};
    const devs = info?.devices || [];
    let h = `<div class="set-h">${t('StreamReader.dll')}</div>`;
    if (!info) h += `<p class="hint">${t('Looking for StreamReader.dll…')}</p>`;
    else if (!info.path) h += `<div class="note warn">${ic('alert')}<div>${t('StreamReader.dll was not found. Copy the 32-bit StreamReader.dll (and its StreamReader.ini) into the YOURINADVB folder or its engine folder, then look again.')}</div></div>`;
    else h += `<p class="hint ltr">${esc(info.path)}</p>` + (info.error && !devs.length ? `<div class="note warn">${ic('alert')}<div>${esc(info.error)}</div></div>` : '');
    if (devs.length) h += `<div style="display:grid;gap:4px">${devs.map(d => `<div class="row nw" style="min-height:34px"><span class="sp">${esc(d.name)}</span>${live && Number(TSsr().index) === d.index ? stateTag('good', 'In use', 'circle') : `<button class="btn sm primary" data-act="sr-open" data-v="${d.index}">${t('Use this card')}</button>`}</div>`).join('')}</div>`;
    h += `<div class="row"><button class="btn sm" data-act="sr-list">${ic('refresh')}${t('Look again')}</button></div>`;
    if (live) h += `<div class="set-h">${t('What this card reports through StreamReader')}</div><ul class="hint" style="margin:0;padding-inline-start:18px">`
      + [[c.snrDb, 'SNR in dB, RF level and BER'], [c.blindScan, 'Blind scan (BLScan2): Transponder Scan, mode Blind'], [c.spectrum, 'RF spectrum: Transponder Scan, Spectrum'], [c.rawDiseqc, 'Raw DiSEqC 1.1 / 1.2']]
        .map(([ok, l]) => `<li>${ok ? '✓' : '✗'} ${t(l)}</li>`).join('') + '</ul>';
    h += `<p class="hint">${t('StreamReader opens the card itself, so BDA is closed while it is in use. Choose BDA again to go back.')}</p>`;
    return h;
  }
  A['sr-list'] = () => { Engine.srInfo = null; engine('srList'); refresh(); };
  A['sr-open'] = el => {
    const i = Number(el.dataset.v) || 0;
    TS().kind = 'streamreader'; TSsr().index = i; save();
    Engine.srOpening = true; Engine.lastTune = null;
    engine('open', { source: 'streamreader', index: i });
    toast(t('Opening the card through StreamReader…'), 'good');
  };

  const isMcast = g => { const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec((g || '').trim()); return !!m && +m[1] >= 224 && +m[1] <= 239 && [m[2], m[3], m[4]].every(o => +o <= 255); };
  const isIp = s => { const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec((s || '').trim()); return !!m && [m[1], m[2], m[3], m[4]].every(o => +o <= 255); };

  /* Validate the Network-TS form and build the URL the engine understands (same shapes NetworkTsTuner.Parse accepts). */
  function netTarget() {
    const n = TS().net;
    if (n.proto === 'http') { const u = (n.url || '').trim(); return /^https?:\/\/\S+/i.test(u) ? { url: u } : { err: 'Enter a valid http:// or https:// address.' }; }
    const port = parseInt(n.port, 10);
    if (!(port >= 1 && port <= 65535)) return { err: 'Enter a port between 1 and 65535.' };
    if (n.proto === 'multicast') return isMcast(n.group) ? { url: `udp://${n.group.trim()}:${port}` } : { err: 'Enter a valid multicast group (224.0.0.0 – 239.255.255.255).' };
    const host = (n.ip || '').trim();
    if (host && !isIp(host)) return { err: 'Enter a valid IPv4 address, or leave it empty.' };
    const scheme = n.proto === 'rtp' ? 'rtp' : 'udp';
    return { url: `${scheme}://${host}:${port}` };
  }

  const fmtBytes = b => { if (b == null) return '—'; const u = ['B', 'KB', 'MB', 'GB', 'TB']; let i = 0, v = b; while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; } return `${v.toFixed(i ? 1 : 0)} ${u[i]}`; };

  /* The live monitor body is rebuilt on its own so a 'signal' event can refresh it without redrawing the whole page. */
  function netMonitorBody(kind = 'networkts') {
    const live = Engine.opened && Engine.caps?.sourceKind === kind;
    const net = (live && Engine.signal?.net) || null;
    const flowing = net && net.idleMs != null && net.idleMs < 2500;
    const status = !live ? stateTag('idle', 'Disconnected', 'unplug')
      : net && net.reconnects != null && net.idleMs >= 2500 ? stateTag('warn', 'Connected, waiting for data', 'clock')
        : flowing ? stateTag('good', 'Receiving', 'circle') : stateTag('warn', 'Connecting…', 'clock');
    const kb = live ? Engine.signal?.bitrateKbps : null;
    const last = !net || net.idleMs == null ? '—' : net.idleMs < 2500 ? t('just now') : `${Math.round(net.idleMs / 1000)} ${t('s ago')}`;
    const cell = (label, val) => `<div class="stat"><span class="sub">${t(label)}</span><b class="ltr">${val}</b></div>`;
    return `<div class="row nw" style="margin-bottom:10px;gap:8px"><b class="sp">${t('Connection status')}</b>${status}</div>
      <div class="ts-stats">
        ${cell('Received bytes', net ? fmtBytes(net.bytes) : '—')}
        ${cell('TS packets received', net && net.packets != null ? net.packets.toLocaleString('en-US') : '—')}
        ${cell('Current bitrate', kb != null ? `${(kb / 1000).toFixed(2)} Mb/s` : '—')}
        ${cell('Last data received', last)}
        ${cell('Reconnection attempts', net && net.reconnects != null ? net.reconnects : '—')}
        ${cell('Stream errors', net && net.errors != null ? net.errors : '—')}
      </div>`;
  }

  function netForm() {
    const n = TS().net;
    const protos = [['udp', 'UDP'], ['multicast', 'UDP Multicast'], ['rtp', 'RTP / UDP'], ['http', 'HTTP MPEG-TS']];
    const seg = `<div class="seg ts-seg">${protos.map(([v, l]) => `<button type="button" data-act="net-proto" data-v="${v}" aria-pressed="${n.proto === v}">${t(l)}</button>`).join('')}</div>`;
    let fields = '';
    if (n.proto === 'http') {
      fields = `<label class="field wide"><span>${t('Stream URL')}</span><input id="ts-url" dir="ltr" value="${esc(n.url)}" placeholder="http://host:8001/1:0:1:…" data-chg="ts-url" autocomplete="off"></label>`;
    } else {
      if (n.proto === 'multicast') fields += `<label class="field"><span>${t('Multicast group')}</span><input id="ts-group" dir="ltr" value="${esc(n.group)}" placeholder="239.0.0.1" data-chg="ts-group" autocomplete="off"></label>`;
      else fields += `<label class="field"><span>${t('IP address (optional)')}</span><input id="ts-ip" dir="ltr" value="${esc(n.ip)}" placeholder="${esc(t('empty = listen on all'))}" data-chg="ts-ip" autocomplete="off"></label>`;
      fields += `<label class="field"><span>${t('Port')}</span><input id="ts-port" dir="ltr" inputmode="numeric" value="${esc(n.port)}" placeholder="1234" data-chg="ts-port" autocomplete="off"></label>`;
    }
    const connected = Engine.opened && Engine.caps?.sourceKind === 'networkts';
    const btn = connected
      ? `<button class="btn danger" data-act="net-disconnect">${ic('x')}${t('Disconnect')}</button>`
      : `<button class="btn primary" data-act="net-connect">${ic('play')}${t('Connect')}</button>`;
    return `<div class="set-h">${t('Network-TS settings')}</div>
      <div class="ts-card"><div class="set-row"><div><b>${t('Protocol')}</b></div><div class="ctl free">${seg}</div></div>
      <div class="ts-fields">${fields}</div>
      <p class="hint">${t('The receiver keeps running on the local DVB card; Network-TS is an extra source and does not change it.')}</p>
      <div class="row">${btn}</div></div>`;
  }

  /* ----- SAT>IP panel: discovery, server list, manual add, DiSEqC source, RTSP + TS live status ----- */
  function satipServerUrl(s) { return `rtsp://${s.host}:${s.port || 554}?src=${encodeURIComponent(TSsat().src || '1')}`; }

  function satipPanel() {
    const sat = TSsat();
    const connected = Engine.opened && Engine.caps?.sourceKind === 'satip';
    const list = (Engine.satipServers || []).map(s => {
      const chosen = sat.host && s.host === sat.host && (s.rtspPort || 554) === (sat.port || 554);
      const meta = [s.manufacturer, s.model].filter(Boolean).join(' · ') || t('SAT>IP server');
      const fe = s.frontendCount ? ` · ${s.frontendCount} ${t('tuners')}` : '';
      return `<button type="button" class="ts-src ${chosen ? 'sel' : ''}" data-act="satip-pick" data-host="${esc(s.host)}" data-port="${s.rtspPort || 554}" data-name="${esc(s.name || s.host)}">
        <span class="ts-src-h">${ic('sat')}<b>${esc(s.name || s.host)}</b>${chosen && connected ? stateTag('good', 'In use', 'circle') : ''}</span>
        <span class="sub ltr">${esc(s.host)}${esc(fe ? '' : '')} — ${esc(meta)}${esc(fe)}</span></button>`;
    }).join('');

    const empty = Engine.satipScanning ? `<div class="empty">${ic('refresh')}<b>${t('Searching for SAT>IP servers…')}</b></div>`
      : `<div class="empty">${ic('sat')}<b>${t('No SAT>IP servers found yet')}</b><span>${t('Run a search, or add a server by its address below.')}</span></div>`;

    const srcSel = [1, 2, 3, 4].map(n => `<option value="${n}" ${String(sat.src) === String(n) ? 'selected' : ''}>${t('Source')} ${n}</option>`).join('');

    return `<div class="set-h">${t('SAT>IP servers')}</div>
      <div class="row"><button class="btn sm ${Engine.satipScanning ? '' : 'primary'}" data-act="satip-discover" ${Engine.satipScanning ? 'disabled' : ''}>${ic('refresh')}${t(Engine.satipScanning ? 'Searching…' : 'Search the network')}</button></div>
      <div class="ts-grid">${list || empty}</div>
      <div class="ts-card">
        <label class="field wide"><span>${t('Add a server by address')}</span>
          <span class="row nw" style="gap:8px"><input id="satip-manual" dir="ltr" value="${esc(sat.manual)}" placeholder="192.168.1.50 ${t('or')} rtsp://192.168.1.50:554" data-chg="satip-manual" autocomplete="off" style="flex:1">
          <button class="btn sm" data-act="satip-add">${ic('plus')}${t('Add')}</button>
          <button class="btn sm" data-act="satip-test" ${sat.host ? '' : 'disabled'}>${ic('signal')}${t('Test')}</button></span></label>
        ${satipProbeNote()}
        <div class="set-row"><div><b>${t('Satellite source (DiSEqC)')}</b><small>${t('Which input on the SAT>IP server, for a multi-LNB/DiSEqC setup.')}</small></div>
          <div class="ctl"><select class="sel" id="satip-src" data-chg="satip-src">${srcSel}</select></div></div>
        <p class="hint">${t('Frequency, polarization, symbol rate and LNB come from the channel or the scan, exactly like a local card — the server does the LNB switching.')}</p>
        <div class="row">${connected ? `<button class="btn danger" data-act="net-disconnect">${ic('x')}${t('Disconnect')}</button>` : (sat.host ? `<button class="btn primary" data-act="satip-connect">${ic('play')}${t('Connect')}</button>` : '')}</div>
      </div>
      <div class="set-h">${t('Live monitor')}</div><div class="ts-card" id="satip-monitor">${satipMonitorBody()}</div>`;
  }

  /* result of "Test": is there an RTSP (SAT>IP) server at the chosen address? */
  function satipProbeNote() {
    const p = Engine.satipProbe;
    if (!p) return '';
    if (p.pending) return `<p class="hint">${ic('clock')} ${t('Testing')} ${esc(p.host)}:${p.port}…</p>`;
    if (p.ok) return `<div class="note good">${ic('check')}<div>${t('A SAT>IP (RTSP) server answers at')} <b class="ltr">${esc(p.host)}:${p.port}</b>${p.server ? ` — <span class="ltr">${esc(p.server)}</span>` : ''}. ${t('Connect, then open a channel or scan a satellite.')}</div></div>`;
    return `<div class="note bad">${ic('alert')}<div>${t('No SAT>IP server answers at')} <b class="ltr">${esc(p.host)}:${p.port}</b> (<span class="ltr">${esc(p.error || p.status || '')}</span>). ${t('Check the address, and that the SAT>IP server is switched on in the receiver menu (port 554).')}</div></div>`;
  }

  function satipMonitorBody() {
    const live = Engine.opened && Engine.caps?.sourceKind === 'satip';
    const sp = (live && Engine.signal?.satip) || null;
    const rtsp = sp?.state || (live ? 'idle' : '');
    const rtspTag = !live ? stateTag('idle', 'Disconnected', 'unplug')
      : rtsp === 'playing' ? stateTag('good', 'Playing', 'circle')
        : rtsp === 'setup' ? stateTag('warn', 'Setting up…', 'clock')
          : rtsp === 'error' ? stateTag('bad', 'RTSP error', 'alert') : stateTag('idle', 'Ready', 'circle');
    const flowing = sp && sp.idleMs != null && sp.idleMs < 2500;
    const tsTag = !live ? stateTag('idle', '—') : flowing ? stateTag('good', 'Receiving') : stateTag('warn', 'No data yet');
    const kb = live ? Engine.signal?.bitrateKbps : null;
    const cell = (label, val) => `<div class="stat"><span class="sub">${t(label)}</span><b class="ltr">${val}</b></div>`;
    return `<div class="row nw" style="margin-bottom:10px;gap:8px"><b class="sp">${t('RTSP status')}</b>${rtspTag}</div>
      <div class="ts-stats">
        ${cell('Current bitrate', kb != null ? `${(kb / 1000).toFixed(2)} Mb/s` : '—')}
        ${cell('TS packets received', sp && sp.packets != null ? sp.packets.toLocaleString('en-US') : '—')}
        ${cell('Packet errors', sp && sp.errors != null ? sp.errors : '—')}
        ${cell('RTSP session', sp && sp.session ? sp.session : '—')}
      </div>
      <div class="row nw" style="margin-top:8px;gap:8px"><span class="sub">${t('TS reception')}</span>${tsTag}</div>
      ${live && sp?.lastError ? `<div class="note bad" style="margin-top:8px">${ic('alert')}<div dir="ltr">${esc(sp.lastError)}</div></div>` : ''}
      ${live && rtsp === 'playing' && !sp?.bytes && sp?.playingMs > 6000 ? `<div class="note warn" style="margin-top:8px">${ic('alert')}<div>${t('The server accepted the channel but no data reaches this PC. Allow YOURINADVB.Engine.exe in Windows Firewall (or set this network to Private), then tune again.')}${sp.rtpPort ? ` (UDP ${sp.rtpPort})` : ''}</div></div>` : ''}
      ${live && rtsp === 'idle' ? `<p class="hint" style="margin-top:8px">${t('Connected: now open a channel or start a scan. The server is asked for a transponder only then.')}</p>` : ''}`;
  }

  /* ----- Enigma2 panel: enter the receiver, load its channels over OpenWebif, pick one to stream ----- */
  function enigma2Panel() {
    const e = TSe2();
    const connected = Engine.opened && Engine.caps?.sourceKind === 'enigma2';
    const chans = Engine.enigma2Services || [];
    const list = chans.length
      ? `<div class="ts-grid e2-list">${chans.slice(0, 2000).map(c => {
          const sel = e.url && c.url === e.url;
          return `<button type="button" class="ts-src ${sel ? 'sel' : ''}" data-act="e2-pick" data-url="${esc(c.url)}" data-ref="${esc(c.ref || '')}" data-name="${esc(c.name)}">
            <span class="ts-src-h">${ic('tv')}<b>${esc(c.name)}</b>${sel && connected ? stateTag('good', 'In use', 'circle') : ''}</span></button>`;
        }).join('')}</div>`
      : (Engine.enigma2Loading
        ? `<div class="empty">${ic('refresh')}<b>${t('Loading channels…')}</b></div>`
        : `<div class="empty">${ic('tv')}<b>${t('No channels loaded')}</b><span>${t('Enter the receiver address and load its channels.')}</span></div>`);

    return `<div class="set-h">${t('Enigma2 receiver')}</div>
      <div class="ts-card">
        <div class="ts-fields">
          <label class="field"><span>${t('Receiver address')}</span><input id="e2-host" dir="ltr" value="${esc(e.host)}" placeholder="192.168.1.20" data-chg="e2-host" autocomplete="off"></label>
          <label class="field"><span>${t('Web port')}</span><input id="e2-web" dir="ltr" inputmode="numeric" value="${esc(e.webPort)}" placeholder="80" data-chg="e2-web" autocomplete="off"></label>
          <label class="field"><span>${t('Stream port')}</span><input id="e2-stream" dir="ltr" inputmode="numeric" value="${esc(e.streamPort)}" placeholder="8001" data-chg="e2-stream" autocomplete="off"></label>
        </div>
        <p class="hint">${t('The receiver tunes on its own tuner and streams the channel over the network (OpenWebif).')}</p>
        <div class="row"><button class="btn primary" data-act="e2-open-screen">${ic('tv')}${t('Open Enigma2 receivers')}</button><button class="btn" data-act="e2-load" ${Engine.enigma2Loading ? 'disabled' : ''}>${ic('refresh')}${t(Engine.enigma2Loading ? 'Loading…' : 'Load channels')}</button>${connected ? `<button class="btn danger" data-act="net-disconnect">${ic('x')}${t('Disconnect')}</button>` : ''}</div>
        <p class="hint">${t('Watching, zapping, all lists, the remote control and the receiver settings are in the Enigma2 receivers screen (top menu).')}</p>
      </div>
      ${chans.length ? `<div class="set-h">${t('Channels')} (${chans.length})</div>${list}` : list}
      <div class="set-h">${t('Live monitor')}</div><div class="ts-card" id="e2-monitor">${netMonitorBody('enigma2')}</div>`;
  }

  CAT_BODY.tunersource = () => {
    const picked = TS().kind;
    const active = Engine.opened ? (Engine.caps?.sourceKind || 'bda') : '';
    const cards = SRC.map(([k, icon, label, desc, ready]) => {
      const sel = picked === k;
      const tag = active === k ? stateTag('good', 'In use', 'circle') : ready ? (k === 'bda' ? stateTag('idle', 'Default') : stateTag('idle', 'Ready')) : stateTag('warn', 'Coming soon', 'clock');
      return `<button type="button" class="ts-src ${sel ? 'sel' : ''} ${ready ? '' : 'soon'}" ${ready ? `data-act="src-pick" data-v="${k}"` : 'disabled aria-disabled="true"'}>
        <span class="ts-src-h">${ic(icon)}<b>${t(label)}</b>${tag}</span>
        <span class="sub">${t(desc)}</span></button>`;
    }).join('');
    let body = `<p class="sub">${t('Choose where YOURINADVB reads the transport stream from. The local DVB card stays the default and keeps working as before.')}</p>
      <div class="ts-grid">${cards}</div>`;
    if (picked === 'networkts') body += netForm() + `<div class="set-h">${t('Live monitor')}</div><div class="ts-card" id="ts-monitor">${netMonitorBody()}</div>`;
    else if (picked === 'satip') body += satipPanel();
    else if (picked === 'enigma2') body += enigma2Panel();
    else if (picked === 'streamreader') body += streamreaderPanel();
    else if (picked === 'bda') body += `<div class="ib-sample">${ic('info')}<span>${t('The local DVB card is selected. Manage the card itself and its capabilities in the DVB Devices page.')}</span></div>`;
    return body;
  };

  /* Switch the chosen source card. BDA opens the local card immediately; Network-TS just reveals its form (Connect does the work). */
  A['src-pick'] = el => {
    const k = el.dataset.v; if (!k) return;
    TS().kind = k; save();
    if (k === 'bda') { const want = Number(S.settings.device) || 0; engine('open', { index: want }); toast(t('Switching to the local DVB card…'), 'good'); }
    if (k === 'streamreader') { Engine.srInfo = null; engine('srList'); }
    refresh();
  };
  A['net-proto'] = el => { TS().net.proto = el.dataset.v; save(); refresh(); };
  A['net-connect'] = () => {
    const r = netTarget();
    if (r.err) { toast(t(r.err), 'warn'); return; }
    TS().kind = 'networkts'; save();
    Engine.lastTune = null;                 /* a network source is not RF-tuned, so no tune retry logic applies */
    engine('open', { source: 'networkts', url: r.url });
    toast(`${t('Connecting to')} ${r.url}`, 'good');
  };
  A['net-disconnect'] = () => { engine('close'); toast(t('Disconnecting…'), 'warn'); };

  /* SAT>IP handlers */
  A['satip-discover'] = () => { Engine.satipScanning = true; engine('satipDiscover', { timeoutMs: 3500 }); refresh(); };
  A['satip-pick'] = el => {
    const sat = TSsat();
    sat.host = el.dataset.host; sat.port = Number(el.dataset.port) || 554; sat.name = el.dataset.name || sat.host;
    TS().kind = 'satip'; save(); refresh();
  };
  A['satip-add'] = () => {
    const raw = (TSsat().manual || '').trim();
    if (!raw) { toast(t('Enter a SAT>IP server address.'), 'warn'); return; }
    let host = raw, port = 554;
    const m = /^(?:rtsp:\/\/)?([^/:\s]+)(?::(\d+))?/i.exec(raw);
    if (!m) { toast(t('Enter a valid SAT>IP server address.'), 'warn'); return; }
    host = m[1]; if (m[2]) port = Number(m[2]);
    /* "192168.1.10" (a dot missing) is not an address: say so instead of trying it as a name */
    if (/^[\d.]+$/.test(host) && !isIp(host)) { toast(t('This is not a valid IP address (four numbers with dots, e.g. 192.168.1.10).'), 'bad'); return; }
    const sat = TSsat(); sat.host = host; sat.port = port; sat.name = host;
    Engine.satipProbe = null;
    // add to the visible list (deduplicated) so it can be re-picked
    const list = Engine.satipServers = (Engine.satipServers || []).filter(s => !(s.host === host && (s.rtspPort || 554) === port));
    list.unshift({ host, rtspPort: port, name: host, manufacturer: '', model: t('Added by hand'), frontendCount: 0 });
    TS().kind = 'satip'; save(); refresh();
  };
  A['satip-test'] = () => {
    const sat = TSsat(); if (!sat.host) return;
    Engine.satipProbe = { pending: true, host: sat.host, port: sat.port || 554 };
    engine('satipProbe', { host: sat.host, port: sat.port || 554 }); refresh();
  };
  A['satip-connect'] = () => {
    const sat = TSsat();
    if (!sat.host) { toast(t('Choose or add a SAT>IP server first.'), 'warn'); return; }
    if (/^[\d.]+$/.test(sat.host) && !isIp(sat.host)) { toast(t('This is not a valid IP address (four numbers with dots, e.g. 192.168.1.10).'), 'bad'); return; }
    TS().kind = 'satip'; save();
    Engine.lastTune = null;
    engine('open', { source: 'satip', url: satipServerUrl(sat) });
    toast(`${t('Connecting to')} ${sat.name || sat.host}`, 'good');
  };
  CHG['satip-manual'] = el => { TSsat().manual = el.value; save(); };
  CHG['satip-src'] = el => { TSsat().src = el.value; save(); };

  /* Enigma2 handlers */
  A['e2-load'] = () => {
    const e = TSe2();
    if (!(e.host || '').trim()) { toast(t('Enter the receiver address.'), 'warn'); return; }
    Engine.enigma2Loading = true; Engine.enigma2Services = [];
    engine('enigma2Load', { host: e.host.trim(), webPort: Number(e.webPort) || 80, streamPort: Number(e.streamPort) || 8001 });
    refresh();
  };
  /* this receiver as a box of the Enigma2 receivers screen (same address and ports), selected there */
  function e2BoxFromSettings() {
    const e = TSe2(), host = String(e.host || '').trim();
    if (!host || typeof E2S !== 'function') return null;
    const s = E2S();
    let b = s.boxes.find(x => x.host === host);
    if (!b) { b = { id: uid('e2'), name: 'Enigma2', host, port: Number(e.webPort) || 80, stream: Number(e.streamPort) || 8001, https: false, user: '', pass: '' }; s.boxes.push(b); }
    else { b.port = Number(e.webPort) || b.port || 80; b.stream = Number(e.streamPort) || b.stream || 8001; }
    s.cur = b.id; save();
    return b;
  }
  A['e2-open-screen'] = () => {
    if (!e2BoxFromSettings()) { toast(t('Enter the receiver address.'), 'warn'); return; }
    if (typeof E2 !== 'undefined') E2.infoFor = '';
    go('enigma2');
  };
  /* a channel picked here plays through the Enigma2 screen: the receiver stream is opened and the channel's own
     service (SID from its reference) is played - opening the stream alone played nothing */
  A['e2-pick'] = el => {
    const e = TSe2(); e.url = el.dataset.url; e.chName = el.dataset.name || '';
    TS().kind = 'enigma2'; save();
    const ref = el.dataset.ref || decodeURIComponent(String(e.url).replace(/^https?:\/\/[^/]+\//i, ''));
    if (!e2BoxFromSettings() || typeof e2Watch !== 'function') return;
    go('enigma2');
    e2Watch({ ref, name: e.chName || ref });
    toast(`${t('Opening')} ${e.chName || ''}`.trim(), 'good');
  };
  CHG['e2-host'] = el => { TSe2().host = el.value; save(); };
  CHG['e2-web'] = el => { TSe2().webPort = el.value; save(); };
  CHG['e2-stream'] = el => { TSe2().streamPort = el.value; save(); };

  /* ---------- In-app updates ---------- */
  CATS.splice(CATS.findIndex(c => c[0] === 'backup') + 1, 0, ['updates', 'dl', 'Updates']);
  CAT_BODY.updates = () => {
    const u = Engine.update || {}, state = u.state || 'idle';
    const cur = Engine.appVersion || u.current || '—';
    const stTag = {
      idle: stateTag('idle', 'Up to date'),
      checking: stateTag('idle', 'Checking…', 'refresh'),
      uptodate: stateTag('good', 'Up to date', 'check'),
      available: stateTag('warn', 'Update available', 'dl'),
      downloading: stateTag('idle', 'Downloading…', 'dl'),
      ready: stateTag('good', 'Installing…', 'check'),
      error: stateTag('bad', 'Check failed', 'alert'),
    }[state] || stateTag('idle', state);
    let body = sRow('This version', '', `<span class="ltr">${esc(cur)}</span>`, true)
      + `<div class="set-row"><div><b>${t('Status')}</b></div><div class="ctl free">${stTag}</div></div>`;
    if (u.configured === false) body += `<p class="hint">${t('Automatic updates are not set up in this build.')}</p>`;
    if (state === 'available') {
      body += `<div class="ts-card"><b class="sp">${t('New version')}: <span class="ltr">${esc(u.version || '')}</span></b>
        ${u.notes ? `<p class="sub" style="white-space:pre-wrap">${esc(u.notes)}</p>` : ''}
        <div class="row"><button class="btn primary" data-act="upd-install">${ic('dl')}${t('Download and install')}</button>${u.page ? `<button class="btn" data-act="upd-page" data-v="${esc(u.page)}">${ic('globe')}${t('Release page')}</button>` : ''}</div>
        ${u.mandatory ? `<p class="hint">${t('This update is required.')}</p>` : ''}</div>`;
    } else if (state === 'downloading') {
      body += `<div class="ts-card"><div class="meter"><div class="bar"><i style="width:${u.pct || 0}%"></i></div><b class="ltr">${u.pct || 0}%</b></div></div>`;
    } else if (state === 'ready') {
      body += `<p class="hint">${t('The installer is starting. YOURINADVB will close and reopen on the new version.')}</p>`;
    } else if (state === 'error') {
      body += `<p class="hint">${t('Could not check for updates.')}${u.error ? ` <span class="ltr">(${esc(u.error)})</span>` : ''}</p>`;
    }
    body += `<div class="row"><button class="btn sm" data-act="upd-check" ${state === 'checking' || state === 'downloading' ? 'disabled' : ''}>${ic('refresh')}${t('Check for updates')}</button></div>`;
    return body;
  };
  /* Update commands are handled by the desktop app (MainWindow), not the DVB tuner process, so they must go
     straight to the host with post({cmd}); engine() would tag them to:'engine' and the tuner process drops them. */
  A['upd-check'] = () => { Engine.updateUserAsked = true; post({ cmd: 'updateCheck' }); toast(t('Checking for updates…')); };
  A['upd-install'] = () => post({ cmd: 'updateInstall' });
  A['upd-page'] = el => post({ cmd: 'updatePage', url: el.dataset.v });
  function onUpdate(m) {
    Engine.update = m;
    if (m.state === 'available' && !Engine.updateNotified) { Engine.updateNotified = true; toast(`${t('Update available')}: ${m.version || ''}`, 'good'); }
    if (m.state === 'error' && Engine.updateUserAsked) { Engine.updateUserAsked = false; toast(t('Could not check for updates.'), 'warn'); }
    if (S.view === 'preferences' && setCat === 'updates') refresh();
  }

  CHG['ts-url'] = el => { TS().net.url = el.value; save(); };
  CHG['ts-ip'] = el => { TS().net.ip = el.value; save(); };
  CHG['ts-group'] = el => { TS().net.group = el.value; save(); };
  CHG['ts-port'] = el => { TS().net.port = el.value; save(); };

  /* ---------- Events from the engine and the app ---------- */
  function setMode(m) {
    if (S.mode === m) return;
    S.mode = m;
    if (S.view === 'live') { renderPlayer(); renderList(true); renderNow(); renderCards(); } else if (S.view === 'scan') refresh();
    renderStatus();
  }
  function onDevices(m) {
    Engine.tuners = m.tuners || [];
    if (!Engine.tuners.length) {
      Engine.opened = false; setMode('nodevice');
      if (S.view === 'preferences') refresh();
      toast(t('No DVB tuner was found on this computer.'), 'warn');
      return;
    }
    if (!Engine.opened && !Engine.opening && TS().kind === 'streamreader') { Engine.opening = true; Engine.srOpening = true; engine('open', { source: 'streamreader', index: Number(TSsr().index) || 0 }); }
    if (!Engine.opened && !Engine.opening) { const want = Number(S.settings.device); Engine.opening = true; engine('open', { index: Number.isInteger(want) && Engine.tuners[want] ? want : 0 }); }
    if (S.view === 'preferences') refresh();
  }
  /* SID -> channels on the tuned transponder that have no TSID stored (lists from older versions) */
  let onTpCache = { key: null, map: null };
  function channelsOnTunedTp() {
    const lt = Engine.lastTune;
    if (!lt) return null;
    const key = JSON.stringify(lt) + S.channels.length;
    if (onTpCache.key === key) return onTpCache.map;
    const map = new Map();
    for (const c of S.channels) {
      if (c.tsid != null && Number(c.tsid) > 0) continue;
      const sat = satById(c.sat), tp = tpOf(c);
      if (!sat || !tp || !sameTp(tuneRequest(sat, tp), lt)) continue;
      const k = Number(c.sid); if (!map.has(k)) map.set(k, []); map.get(k).push(c);
    }
    onTpCache = { key, map };
    return map;
  }
  /* Key of the T2-MI PID: verified when CRC-valid T2-MI packets come out after descrambling (measured by the engine). */
  function t2miKeyStatus(k) {
    Engine.t2miKey = k && k.id ? k : null;
    const now = k && k.id ? `${k.id}|${k.state}` : '';
    if (now === Engine.t2miKeyState) return;
    Engine.t2miKeyState = now;
    const b = k && k.id ? (S.biss || []).find(x => String(x.id) === String(k.id)) : null;
    if (b && k.state === 'verified') { b.verifiedAt = new Date().toISOString(); b.verifiedOn = `T2-MI PID ${k.pid}`; save(); toast(`${t('Descrambling verified')}: ${b.label}`, 'good'); }
    else if (b && k.state === 'failed') toast(`${b.label}: ${t('No T2-MI packets after descrambling: wrong key or wrong PID.')}`, 'bad');
    if (S.view === 'biss' && !modals.length) refresh();
  }
  function onSignal(m) {
    if (m.seq != null && Engine.tuneSeq && m.seq < Engine.tuneSeq) return;     /* a reading from before the last tune */
    Engine.signal = m;
    t2miKeyStatus(m.t2mi?.key);
    if (S.view === 'enigma2' && typeof e2FlowText === 'function') { const f = $('#e2-flow'); if (f) f.innerHTML = e2FlowText(); }
    if (S.view === 'preferences' && setCat === 'tunersource') {
      const net = $('#ts-monitor'); if (net) net.innerHTML = netMonitorBody();
      const sat = $('#satip-monitor'); if (sat) sat.innerHTML = satipMonitorBody();
      const e2 = $('#e2-monitor'); if (e2) e2.innerHTML = netMonitorBody('enigma2');
    }
    const now = Date.now();
    if (Engine.lastTune) {
      if (m.locked) { Engine.lockWait = 0; setMode('live'); streamWatch(m, now); }
      else if (now > Engine.lockWait) {
        setMode('lost');
        if (S.settings.reconnect && now > Engine.retryAt) { Engine.retryAt = now + Number(S.settings.reconnectSec || 5) * 1000; engine('tune', Engine.lastTune); }
      }
    }
    updateSignalView();
  }
  /* Stream watch (off by default): the card reports lock but no data arrives for 10 s - a driver that stopped
     delivering. Tune the same transponder again, at most 3 times in 10 minutes, then say so once. */
  function streamWatch(m, now) {
    if (!S.settings.streamWatch || scan.status === 'running' || !Engine.lastTune) { Engine.noDataSince = 0; return; }
    if (m.bitrateKbps > 0) { Engine.noDataSince = 0; Engine.watchWarned = false; return; }
    if (!Engine.noDataSince) { Engine.noDataSince = now; return; }
    if (now - Engine.noDataSince < 10000) return;
    Engine.noDataSince = now;
    Engine.watchHits = (Engine.watchHits || []).filter(x => now - x < 600000);
    if (Engine.watchHits.length < 3) {
      Engine.watchHits.push(now);
      Engine.lockWait = now + 8000;
      engine('tune', Engine.lastTune);
      toast(t('The card was locked but sent no data. Tuning the transponder again.'), 'warn');
    } else if (!Engine.watchWarned) {
      Engine.watchWarned = true;
      toast(t('The card keeps stopping the stream. Unplug and reconnect it, or restart YOURINADVB.'), 'bad');
    }
  }
  function updateSignalView(reset = false) {
    const m = Engine.signal, set = (id, v) => { const e = $('#' + id); if (e) e.textContent = v; }, w = (id, v) => { const e = $('#' + id); if (e) e.style.width = v + '%'; };
    if (!m) {
      if (reset) { set('m-qv', '—'); w('m-q', 0); set('m-sv', '—'); w('m-s', 0); set('m-rate', '—'); set('m-prate', '—'); set('st-down', '—'); }
      return;
    }
    set('m-prate', m.programKbps == null ? '—' : `${(m.programKbps / 1000).toFixed(2)} Mb/s`);
    const q = m.quality, st = m.strength;
    set('m-qv', q == null ? '—' : `${q}%`); w('m-q', q == null ? 0 : clamp(q, 0, 100));
    if (m.snrDb != null) set('m-snr', `${Number(m.snrDb).toFixed(1)} dB`);      /* measured by the card (StreamReader) */
    if (m.ber != null) set('m-ber', Number(m.ber).toExponential(1));
    if (m.rfLevelDbm != null) set('m-agc', `${m.rfLevelDbm} dBm`);
    set('m-sv', st == null ? '—' : String(st)); w('m-s', st == null ? 0 : clamp(st, 0, 100));
    set('st-down', `${(m.bitrateKbps / 1000).toFixed(2)} Mb/s`);
    if (Engine.lastTune) set('m-rate', `${(m.bitrateKbps / 1000).toFixed(2)} Mb/s`);
  }
  function onStats(m) {
    Engine.stats = m;
    const set = (id, v) => { const e = $('#' + id); if (e) e.textContent = v; }, w = (id, v) => { const e = $('#' + id); if (e) e.style.width = v + '%'; };
    if (m.cpu != null) { set('st-cpu', `${m.cpu}%`); w('st-cpu-b', m.cpu); }
    if (m.ram != null) { set('st-ram', `${m.ram}%`); w('st-ram-b', m.ram); }
    set('st-disk', `${m.drive} ${m.freeGb} GB`);
  }
  const epgConfig = () => engine('epgConfig', { on: (S.settings.epgSource || 'Broadcast (EIT)') === 'Broadcast (EIT)' && S.settings.epgUpdate !== 'Manually', lang: S.settings.epgLang || 'ara,eng,fre,fra' });
  settingsChanged = () => { if (Engine.opened) epgConfig(); };
  let txtOn = false;
  window.chrome.webview.addEventListener('message', e => {
    const m = e.data;
    if (m.id && HostReq.has(m.id) && (m.reply === true || m.evt === 'fetched' || m.evt === 'piconFetched' || m.evt === 'piconSaved' || m.evt === 'piconCleared')) { HostReq.get(m.id)(m); HostReq.delete(m.id); return; }
    switch (m.evt) {
      case 'epg': if (Array.isArray(m.events)) epgFromEngine(m.events, channelsOnTunedTp()); break;
      case 'epgData': epgUnpack(m.data); epgRefreshViews(); break;
      case 'videoMouse': if (S.settings.osdMouse !== false) ibShow(); break;
      case 'osdHover': ibHover(!!m.on); break;
      case 'trackChanged': {
        if (m.act === 'audio') toast(m.name ? `${t('Audio track')}: ${m.name}` : t('This channel has one audio track.'));
        else if (m.act === 'sub') toast(`${t('Subtitles')}: ${m.name === 'Off' ? t('Off') : m.name}`);
        else { toast(t(m.name === 'on' ? 'Teletext on' : txtOn ? 'Teletext off' : 'This channel carries no teletext.')); txtOn = m.name === 'on'; }
        break;
      }
      case 'ready': engine('list'); engine('pluginStatus'); break;
      case 'feeds': onFeeds(m); break;
      case 'devices': onDevices(m); break;
      case 'opened': Engine.srOpening = false; epgConfig(); Engine.opening = false; Engine.opened = true; Engine.name = m.name; Engine.caps = m.capabilities; Engine.index = Number(S.settings.device) || 0; Engine.lastTune = null; setMode('ready'); renderStatus(); if (S.view === 'preferences') refresh();
        /* a channel of an Enigma2 receiver (Enigma2 screen): play it, no "tuner ready" on every zap */
        if (m.capabilities?.sourceKind === 'enigma2' && typeof e2OnOpened === 'function' && e2OnOpened()) break;
        toast(`${t('Tuner ready')}: ${m.name}`, 'good');
        if (m.capabilities?.sourceKind === 'enigma2') break;      /* a satellite channel cannot be tuned through the receiver stream */
        if (Engine.e2Resume && typeof e2Watch === 'function' && m.capabilities?.sourceKind !== 'enigma2') { const p = Engine.e2Resume; Engine.e2Resume = null; Engine.e2ResumedAt = Date.now(); e2Watch(p); break; }
        if (Engine.resumeTune && chById(Engine.resumeTune)) { const id = Engine.resumeTune; Engine.resumeTune = ''; tune(id); break; }
        if (S.settings.startup === 'last' && S.channels.length && chById(S.player.ch)) tune(S.player.ch); break;
      case 'closed': Engine.opened = false; setMode('nodevice'); if (S.view === 'preferences') refresh(); break;
      case 'satipProbe': Engine.satipProbe = m; if (S.view === 'preferences' && setCat === 'tunersource') refresh(); break;
      case 'satipServers': Engine.satipServers = m.servers || []; Engine.satipScanning = false; if (m.error) toast(`${t('SAT>IP search failed')}: ${m.error}`, 'warn'); if (S.view === 'preferences' && setCat === 'tunersource') refresh(); break;
      case 'enigma2Services': Engine.enigma2Services = m.services || []; Engine.enigma2Loading = false; if (m.error) toast(`${t('Could not load channels')}: ${m.error}`, 'warn'); else if (m.name) toast(`${m.name}: ${(m.services || []).length} ${t('channels')}`, 'good'); if (S.view === 'preferences' && setCat === 'tunersource') refresh(); break;
      case 'appInfo': Engine.appVersion = m.version || ''; if (S.view === 'preferences') refresh(); break;
      case 'extPlayers': {
        Engine.extPlayers = Array.isArray(m.list) ? m.list : [];
        const pref = ['mpc-hc', 'mpc-be', 'potplayer', 'vlc'];
        if (!S.settings.extPlayer && Engine.extPlayers.length) {
          const pick = pref.map(id => Engine.extPlayers.find(p => p.id === id)).find(Boolean) || Engine.extPlayers[0];
          S.settings.extPlayer = pick.path; save();
        }
        if (S.view === 'preferences') refresh();
        break;
      }
      case 'extBrowse': if (m.path) { S.settings.extPlayer = m.path; save(); if (S.view === 'preferences') refresh(); } break;
      case 'srDevices':
        Engine.srInfo = { path: m.path || '', devices: m.devices || [], error: m.error || '' };
        if (S.view === 'preferences') refresh();
        break;
      case 'blindProgress': onBlindProgress(m); break;
      case 'blindResult': onBlindResult(m); break;
      case 'rfScanProgress': case 'rfScanResult': onRfScan(m); break;
      case 'lavInfo':
        Engine.lavSource = m.source || '';
        if (S.view === 'preferences') refresh();
        break;
      case 'lav':
        if (m.state === 'missing') toast(t('LAV Filters were not found, so LibVLC plays the channel. Install LAV Filters or put them in the LAV folder beside YOURINADVB.'), 'warn');
        else if (m.state === 'error') toast(`${t('LAV could not play this channel, so LibVLC plays it.')}${m.error ? ` (${m.error})` : ''}`, 'warn');
        break;
      case 'snapshot':
        if (m.ok) {
          toast(`${t('Screenshot saved')}: ${String(m.path).split(/[\\/]/).pop()}`, 'good');
          const el = $('#toasts')?.lastElementChild;
          if (el) { const b = document.createElement('button'); b.className = 'btn sm'; b.dataset.act = 'snapshot-show'; b.textContent = t('Show in folder'); el.append(b); }
        }
        else toast(t(m.error === 'lav' ? 'Screenshots work with the LibVLC engine (Settings, Playback).' : m.error === 'noPicture' ? 'No picture to take a screenshot of.' : 'The screenshot could not be saved.'), 'warn');
        break;
      case 'pip':
        Engine.pips = Array.isArray(m.list) ? m.list : [];
        if (m.error === 'max') toast(t('Up to four picture-in-picture windows can be open.'), 'warn');
        else if (m.error === 'start') toast(t('The picture-in-picture window could not start.'), 'bad');
        if (S.view === 'live') renderPlayer();
        pipRefresh();
        break;
      case 'pipPromote': {
        const cur = curCh(), c = [...tpMates(cur)].find(x => x.sid === m.sid);
        if (c) { post({ cmd: 'pipClose', sid: m.sid }); tune(c.id); }
        break;
      }
      case 'udp':
        Engine.udp = { on: !!m.on, target: m.target || '', whole: !!m.whole };
        if (m.error) { S.settings.udpOn = false; save(); toast(`${t('UDP output could not start')}: ${m.error}`, 'bad'); }
        else if (m.on) toast(`${t('Sending to')} udp://@${m.target}`, 'good');
        if (S.view === 'preferences') refresh();
        break;
      case 'extOpened':
        if (m.ok) { Engine.extActive = true; renderPlayer(); toast(t('Playing in the external player. Press the film button again to watch here.'), 'good'); }
        else toast(m.error === 'noChannel' ? t('Start a channel first.') : m.error === 'notFound' ? t('The external player was not found. Choose it again in Settings, Playback.') : `${t('Could not start the external player')}: ${m.error || ''}`, 'bad');
        break;
      case 'update': onUpdate(m); break;
      case 'signal': onSignal(m); break;
      case 'tuned': if (m.seq) Engine.tuneSeq = m.seq;
        /* a multistream channel on a card whose driver cannot pick the stream: say so instead of a silent black picture */
        if (m.stream === 'unsupported' || /^refused/.test(m.stream || '')) toast(t(m.stream === 'unsupported'
          ? 'This channel is in a multistream carrier, and the card driver has no stream selection: this card cannot show it.'
          : 'This channel is in a multistream carrier, and the card driver refused the stream number: this card cannot show it.'), 'warn');
        break;
      case 'relayError': toast(m.error === 'relay'
        ? `${t('Stream Relay: OSCam does not answer. Start OSCam and check its Stream Relay port')} (${m.host}:${m.port})`
        : `${t('Stream Relay: the source port cannot be opened')} (${m.port}): ${m.detail || ''}`, 'bad'); break;
      case 'scanResult': onScanResult(m); break;
      case 'analyzeResult': onAnalyzeResult(m); break;
      case 'stats': onStats(m); break;
      case 'fetched': onSatList(m); break;
      case 'toggleFs': A.fullscreen(); break;
      case 'videoInfo': {
        const c = curCh();
        if (c) {
          /* a late answer from the channel before a zap must not label this one (the player says which SID it decoded) */
          if (m.sid != null && (Number(m.sid) < 0 || (Number(c.sid) && Number(m.sid) !== Number(c.sid)))) break;   /* -1: a file or URL */
          if (typeof E2 !== 'undefined' && E2.playing && S.view === 'enigma2') break;                              /* an Enigma2 channel, not this one */
          c.res = `${m.width} x ${m.height}`; c.resSrc = 'decode';
          c.q = qualityFromRes(m.width, m.height) || c.q;                     /* the decoded picture is the final word */
          save();
          if (S.view === 'live') { renderNow(); renderList(true); renderPlayer(); }
        }
        break;
      }
      case 'tracks': showTracks(m); break;
      case 'audioDelay': { Engine.audioDelay = { ok: !!m.ok, ms: m.ms, ch: S.player.ch }; const b = $('#ad-box'); if (b) b.innerHTML = delayHTML(); break; }
      case 'recPath': Engine.recPath = m.path; Engine.recCh = S.player.ch; engine('recStart', { path: m.path }); Engine.recording = true; Engine.recStart = Date.now(); recording = { ch: S.player.ch, at: Date.now() }; if (S.view === 'live') { renderPlayer(); renderCards(); } toast(`${t('Recording')}: ${curCh().name}`, 'good'); break;
      case 'mdapi': Engine.plugins = m; renderPlugins(); bissOnStatus(m); cleanRestart(m); break;
      case 'diseqcResult': toast(t(m.ok ? 'DiSEqC command sent' : 'The driver refused the DiSEqC command'), m.ok ? 'good' : 'bad'); break;
      case 'fileSaved': toast(`${t('Saved')} ${m.path}`, 'good'); break;
      case 'folderPicked': S.settings[m.key] = m.path; save(); refresh(); break;
      case 'player': if (m.state === 'error') toast(t('The player could not open this stream.'), 'bad'); break;
      case 'engineExit':
        /* an Enigma2 channel was playing: after the restart it is opened again, not the satellite card's channel */
        /* only once in 2 minutes: if the engine stops again on the same stream, the card comes back instead (no loop) */
        Engine.e2Resume = typeof E2 !== 'undefined' && E2.borrowed && E2.playing && !E2.playing.iptv && Date.now() - (Engine.e2ResumedAt || 0) > 120000
          ? { ref: E2.playing.ref, name: E2.playing.name } : null;
        if (!Engine.e2Resume && typeof E2 !== 'undefined' && E2.borrowed) { E2.borrowed = false; E2.playing = null; toast(t('The Enigma2 stream stopped the engine again. Back to the satellite card.'), 'warn'); }
        Engine.opening = false; Engine.opened = false; Engine.lastTune = null; setMode('nodevice'); toast(t('The tuner engine stopped. Restarting it.'), 'bad'); setTimeout(() => engine('list'), 1500); break;
      case 'error': if (m.cmd === 'open' && Engine.srOpening) {
          Engine.srOpening = false; Engine.opening = false;
          toast(`${t('StreamReader could not open the card, so YOURINADVB uses BDA.')} (${m.message || ''})`, 'warn');
          const want = Number(S.settings.device) || 0; Engine.opening = true; engine('open', { index: want });
          break;
        }
        if (m.cmd === 'open') Engine.opening = false; toast(m.message || t('The tuner reported an error.'), 'bad'); break;
    }
  });

  /* ---------- Keeping the video window over the picture ---------- */
  let lastRect = '';
  function reportVideo() {
    /* the IPTV screen has its own picture area */
    const ipOwn = typeof iptvStage === 'function' ? iptvStage() : null;
    const e2Own = !ipOwn && typeof e2Stage === 'function' ? e2Stage() : null;      /* the Enigma2 screen has its own picture area too */
    const ipStage = ipOwn || e2Own;
    const stage = ipStage || $('#stage'), overlay = ipStage ? 0 : $('#stage-over')?.children.length;
    const show = e2Own ? !modals.length && !popEl && !document.hidden && !document.getElementById('lic-gate')
      : ipStage ? !modals.length && !popEl && !document.hidden && !document.getElementById('lic-gate') && iptvStageVisible(ipStage)
      : !!stage && S.view === 'live' && S.layout.video && !overlay && !modals.length && !popEl && S.player.playing && S.mode === 'live' && !document.hidden && !document.getElementById('lic-gate');
    const r = stage?.getBoundingClientRect(), bar = ipStage ? 0 : $('#controls')?.getBoundingClientRect().height || 0;
    const msg = { cmd: 'videoRect', x: r?.left || 0, y: r?.top || 0, w: r?.width || 0, h: Math.max(0, (r?.height || 0) - bar), dpr: window.devicePixelRatio, show };
    const key = JSON.stringify(msg);
    if (key !== lastRect) { lastRect = key; post(msg); }
  }
  setInterval(reportVideo, 120);
  addEventListener('resize', reportVideo);

  /* First contact */
  S.mode = 'nodevice';
  setTimeout(() => {
    post({ cmd: 'uiReady', bootMs: Math.round(performance.now()) });
    post({ cmd: 'extPlayers' });
    post({ cmd: 'lavInfo' });
    if (S.settings.udpOn) post(udpMsg());                              /* UDP output left on last time */                                       /* find MPC-HC / MPC-BE / PotPlayer / VLC once */
    /* the saved guide can be several megabytes: read after the first screen is up */
    setTimeout(() => post({ cmd: 'epgLoad' }), 1200);
    post({ cmd: 'pluginsList' });
    if (!S.satListAt) post({ cmd: 'fetchText', url: SAT_LIST_URL });
    if (S.settings.epgSource === 'XMLTV address' && S.settings.epgUrl && S.settings.epgUpdate !== 'Manually') setTimeout(() => loadXmltv(false), 4000);
  }, 0);
})();
