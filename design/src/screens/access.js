/* CAM Manager, BISS Manager, Picon Manager */
const CAM_TYPES = ['CCcam', 'Newcamd', 'Other plugin'];
SCREENS.cam = () => `<div class="page">${pageHead('card', 'CAM Manager', 'MD-API plugins (AltDVB compatible), FFDecsa descrambling and connection profiles.', `<button class="btn primary" data-act="srv-add">${ic('plus')}${t('Add server')}</button>`)}
  <div class="note"> ${ic('shield')}<div>${t('Use only with services you are authorized to receive. Plugins are third-party modules that you install yourself.')}</div></div>
  <div class="panes" style="grid-template-columns:minmax(0,1.5fr) minmax(0,1fr)">
    <section class="card pane scroll" id="plug-box">${plugPane()}</section>
    <section class="card pane"><div class="card-head">${ic('server')}<h2>${t('Servers')}</h2><span class="sub">(${S.servers.length})</span></div>
      <div class="scroll" style="display:grid;gap:8px;align-content:start">${S.servers.map(s => `<article class="stat" style="gap:8px"><div class="row nw"><div class="sp" style="min-width:0"><b style="font-size:16px">${esc(s.label)}</b><div class="sub ltr" style="text-align:start;overflow:hidden;text-overflow:ellipsis">${esc(s.type)} &nbsp;•&nbsp; ${esc(s.host)}:${s.port} &nbsp;•&nbsp; ${esc(s.user)}</div></div>
          ${s.status === 'testing' ? stateTag('warn', 'Testing') : s.status === 'checked' ? stateTag('idle', 'Details valid, not connected') : stateTag('idle', 'Not tested')}<label class="switch" data-tip="${t(s.enabled ? 'Enabled' : 'Disabled')}"><input id="srv-${s.id}" type="checkbox" data-chg="srv-on" data-v="${s.id}" ${s.enabled ? 'checked' : ''} aria-label="${t('Enabled')}"><i></i></label></div>
        <div class="row"><span class="sub" style="flex:1">${t('Password')}: <span class="mono">••••••••</span></span>${NATIVE ? '' : `<button class="btn sm" data-act="srv-test" data-v="${s.id}">${ic('zap')}${t('Test connection')}</button>`}<button class="btn sm" data-act="srv-edit" data-v="${s.id}">${ic('edit')}${t('Edit')}</button><button class="btn sm danger" data-act="srv-del" data-v="${s.id}">${ic('trash')}${t('Delete')}</button></div></article>`).join('') || `<div class="empty">${ic('server')}<span>${t('No servers yet. Add the details your provider gave you.')}</span></div>`}</div>
      <p class="hint">${t('Server profiles are stored only. A plugin connects to a server with its own configuration file.')}</p></section>
  </div>
  <section class="card" style="padding:12px;margin-top:12px" id="relay-box">${relayPane()}</section></div>`;

/* ---------- OSCam Stream Relay (ICAM channels such as Sky) with the satellite card ----------
   YOURINADVB serves the channel from the card on the source port, Enigma2 style (/1:0:19:SID:TSID:ONID:NS:0:0:0:);
   OSCam reads it there, descrambles it with its Stream Relay and sends it back on its relay port, which the player
   opens. The source stream carries the channel's ECM PID, so OSCam (with its Radegast module) reads the ECMs from it,
   as on Enigma2; an MD-API plugin that sends the ECMs over dvbapi works too. */
const RELAY_DEF = { on: false, host: '127.0.0.1', port: 17999, src: 8001, caids: '098C, 098D' };
const relayCfg = () => ({ ...RELAY_DEF, ...((typeof S !== 'undefined' && S.settings?.relay) || {}) });
function relayCaids(text) {
  return String(text || '').split(/[\s,;]+/).map(x => parseInt(x.replace(/^0x/i, ''), 16)).filter(n => Number.isFinite(n) && n > 0 && n <= 0xFFFF);
}
/* Read only the Stream Relay section from OSCam/Ncam config; importing a file never touches it. */
function relayParseOscamConfig(text) {
  let section = '', enabled = null, port = null, caids = [];
  for (const raw of String(text || '').split(/\r?\n/)) {
    const line = raw.replace(/[;#].*$/, '').trim();
    if (!line) continue;
    const head = line.match(/^\[([^\]]+)\]$/);
    if (head) { section = head[1].trim().toLowerCase(); continue; }
    if (section !== 'streamrelay') continue;
    const eq = line.indexOf('='); if (eq < 0) continue;
    const key = line.slice(0, eq).trim().toLowerCase(), value = line.slice(eq + 1).trim();
    if (key === 'stream_relay_ctab') caids = [...new Set([...caids, ...relayCaids(value)])];
    else if (key === 'stream_relay_port') { const n = Number(value); if (Number.isInteger(n) && n > 0 && n <= 65535) port = n; }
    else if (key === 'stream_relay_enabled') enabled = /^(1|true|yes|on)$/i.test(value);
  }
  return { caids, port, enabled };
}
/* through Stream Relay? the channel's own choice first, then its CA systems against the list */
function relayFor(ch, cfg = relayCfg()) {
  if (!ch || !cfg.on) return false;
  if (ch.relay === true || ch.relay === false) return ch.relay;
  const ids = relayCaids(cfg.caids);
  return (ch.caids || []).some(id => ids.includes(Number(id)));
}
/* Enigma2 service reference: orbital position (west = 3600 - x) in the namespace's upper 16 bits */
function relayRef(ch, sat) {
  const h = v => (Number(v) >>> 0).toString(16).toUpperCase();
  let pos = Math.round((Number(sat?.pos) || 0) * 10);
  if (String(sat?.dir || 'E').toUpperCase() === 'W') pos = 3600 - pos;
  const ns = ((pos & 0xFFFF) * 0x10000) >>> 0;
  return `1:0:${h(Number(ch.svcType) || 1)}:${h(ch.sid)}:${h(ch.tsid || 0)}:${h(ch.onid || 0)}:${h(ns)}:0:0:0:`;
}
function relayField(ch, sat) {
  const c = relayCfg();
  if (!relayFor(ch, c)) return null;
  return { host: String(c.host || '127.0.0.1').trim(), port: Number(c.port) || 17999, sourcePort: Number(c.src) || 8001, ref: relayRef(ch, sat) };
}
/* Enigma2's whitelist_streamrelay: one service reference a line. The channels it names (SID, TSID, ONID and orbital
   position) are set to "Always"; lines for channels that are not in the list are counted. */
function relayWhitelist(text, channels, satOf) {
  const key = ref => {
    const p = ref.split(':'), n = i => parseInt(p[i], 16) || 0;
    return p.length < 10 ? '' : `${n(3)}:${n(4)}:${n(5)}:${n(6) >>> 16}`;
  };
  const wanted = new Set(String(text || '').split(/\r?\n/).map(l => l.trim()).filter(l => l.startsWith('1:0:')).map(key).filter(Boolean));
  const found = new Set(), matched = [];
  for (const ch of channels) {
    const k = key(relayRef(ch, satOf(ch)));
    if (wanted.has(k)) { matched.push(ch); found.add(k); }
  }
  return { matched, lines: wanted.size, missing: wanted.size - found.size };
}
function relayPane() {
  const c = relayCfg(), ch = typeof curCh === 'function' && S.player?.ch ? curCh() : null;
  const sat = ch && typeof satById === 'function' ? satById(ch.sat) : null;
  const mode = ch ? (ch.relay === true ? 'on' : ch.relay === false ? 'off' : 'auto') : 'auto';
  const f = (label, key, val, extra = '') => `<label class="field"><span>${t(label)}</span><input data-chg="relay-set" data-v="${key}" value="${esc(String(val))}" dir="ltr" ${extra}></label>`;
  return `<div class="card-head">${ic('link')}<h2>${t('OSCam Stream Relay')}</h2><span class="sp"></span><label class="switch"><input type="checkbox" data-chg="relay-on" ${c.on ? 'checked' : ''} aria-label="${t('Enabled')}"><i></i></label></div>
    <p class="hint">${t('For ICAM channels (Sky...): the channel from the satellite card goes to OSCam, which descrambles it with Stream Relay and sends it back to the player. OSCam reads the ECMs from that stream.')}</p>
    <div class="grid2">${f('OSCam address', 'host', c.host, 'placeholder="127.0.0.1"')}${f('Stream Relay port', 'port', c.port, 'inputmode="numeric"')}</div>
    <div class="grid2">${f('Source port (YOURINADVB)', 'src', c.src, 'inputmode="numeric"')}${f('CAIDs through Stream Relay', 'caids', c.caids, 'placeholder="098C, 098D"')}</div>
    ${ch ? `<div class="set-row"><div><b dir="auto">${esc(ch.name)}</b><small class="ltr">${esc(relayRef(ch, sat))}${(ch.caids || []).length ? ` · CA ${(ch.caids || []).map(x => Number(x).toString(16).toUpperCase().padStart(4, '0')).join(', ')}` : ''}</small></div>
      <div class="seg">${[['auto', 'Auto'], ['on', 'Always'], ['off', 'Never']].map(([k, l]) => `<button data-act="relay-ch" data-v="${k}" aria-pressed="${mode === k}">${t(l)}</button>`).join('')}</div></div>
      <div class="row"><span class="badge ${relayFor(ch, c) ? 'good' : ''}">${t(relayFor(ch, c) ? 'This channel plays through Stream Relay' : 'This channel plays directly')}</span></div>` : ''}
    <div class="row"><button class="btn sm" data-act="relay-import">${ic('upload')}${t('Import whitelist_streamrelay')}</button><button class="btn sm" data-act="relay-config-import">${ic('upload')}${t('Import OSCam relay settings')}</button></div>
    <details><summary>${t('OSCam settings (oscam.conf)')}</summary><pre class="mono ltr" style="white-space:pre-wrap;user-select:text">[streamrelay]
stream_relay_enabled = 1
stream_relay_port    = ${Number(c.port) || 17999}
stream_relay_ctab    = ${relayCaids(c.caids).map(x => x.toString(16).toUpperCase().padStart(4, '0')).join(',')}
stream_client_source_host = 0
stream_source_host   = ${String(c.host || '').trim() === '127.0.0.1' || !String(c.host || '').trim() ? '127.0.0.1' : t('the address of this PC')}
stream_source_port   = ${Number(c.src) || 8001}

[radegast]
port    = 9090
allowed = 127.0.0.1
user    = anonymous</pre><p class="hint">${t('In oscam.user, add an account named anonymous, allow the radegast protocol, and give it access to the reader used for this channel.')}</p><p class="hint">${t('Names as in recent OSCam versions; check them against your OSCam. OSCam must be built with Stream Relay and Radegast.')}</p></details>`;
}
const relayRender = () => { const b = document.getElementById('relay-box'); if (b) b.innerHTML = relayPane(); };
/* replays the channel on screen, so a change takes effect at once */
function relayReplay() { if (typeof post === 'function' && typeof playMsg === 'function' && S.player?.ch && S.player.playing !== false && NATIVE) { const c = curCh(); if (c) post(playMsg(c)); } }
CHG['relay-on'] = el => { S.settings.relay = { ...relayCfg(), on: el.checked }; save(); relayRender(); relayReplay(); };
CHG['relay-set'] = el => {
  const k = el.dataset.v, v = el.value.trim();
  const val = k === 'port' || k === 'src' ? (Math.round(Number(v)) || RELAY_DEF[k]) : (v || RELAY_DEF[k]);
  S.settings.relay = { ...relayCfg(), [k]: val }; save(); relayRender(); relayReplay();
};
A['relay-import'] = async () => {
  const [file] = await pickFiles('');
  if (!file) return;
  const r = relayWhitelist(await readText(file), S.channels, ch => satById(ch.sat));
  if (!r.matched.length) { toast(`${t('No channel of your list is in this file')} (${r.lines})`, 'warn'); return; }
  for (const ch of r.matched) ch.relay = true;
  S.settings.relay = { ...relayCfg(), on: true };
  save(); relayRender(); relayReplay();
  toast(`${t('Channels set to Stream Relay')}: ${r.matched.length} · ${t('Lines without a channel')}: ${r.missing}`, 'good');
};
A['relay-config-import'] = async () => {
  const [file] = await pickFiles('.conf,.cfg,.txt');
  if (!file) return;
  const cfg = relayParseOscamConfig(await readText(file));
  if (!cfg.caids.length && !cfg.port && cfg.enabled === null) { toast(t('No Stream Relay settings found in this file'), 'warn'); return; }
  const old = relayCfg(), next = { ...old };
  if (cfg.caids.length) next.caids = cfg.caids.map(x => x.toString(16).toUpperCase().padStart(4, '0')).join(', ');
  if (cfg.port) next.port = cfg.port;
  if (cfg.enabled !== null) next.on = cfg.enabled;
  S.settings.relay = next; save(); relayRender(); relayReplay();
  const bits = [];
  if (cfg.caids.length) bits.push(`${t('CAIDs')}: ${cfg.caids.length}`);
  if (cfg.port) bits.push(`${t('Stream Relay port')}: ${cfg.port}`);
  if (cfg.enabled !== null) bits.push(`${t('Relay enabled')}: ${cfg.enabled ? t('Yes') : t('No')}`);
  toast(`${t('OSCam relay settings imported')} · ${bits.join(' · ')}`, 'good');
};
A['relay-ch'] = el => {
  const ch = S.player?.ch ? curCh() : null; if (!ch) return;
  if (el.dataset.v === 'on') ch.relay = true; else if (el.dataset.v === 'off') ch.relay = false; else delete ch.relay;
  save(); relayRender(); relayReplay();
};
if (typeof module !== 'undefined') module.exports = { ...(module.exports || {}), relayWhitelist, relayCaids, relayParseOscamConfig, relayFor, relayRef, relayField, RELAY_DEF };

/* ---------- MD-API plugins and FFDecsa (live status from the engine) ---------- */
Object.assign(AR, {
  'MD-API plugins (AltDVB compatible), FFDecsa descrambling and connection profiles.': 'إضافات MD-API (متوافقة مع AltDVB)، فك التشفير FFDecsa وملفات الاتصال.',
  'Use only with services you are authorized to receive. Plugins are third-party modules that you install yourself.': 'استعملها فقط مع القنوات المرخص لك باستقبالها. الإضافات برامج خارجية تثبتها بنفسك.',
  'Server profiles are stored only. A plugin connects to a server with its own configuration file.': 'ملفات السيرفرات محفوظة فقط. الإضافة تتصل بالسيرفر عبر ملف إعداداتها الخاص.',
  'MD-API plugins': 'إضافات MD-API', 'Plugins run in the Windows app.': 'الإضافات تعمل في تطبيق Windows فقط.', 'Waiting for the engine...': 'في انتظار المحرك...',
  'Loading plugins...': 'جارٍ تحميل الإضافات...', 'No plugin found.': 'لا توجد إضافات.', 'Open plugins folder': 'فتح مجلد الإضافات', 'Open Csa folder': 'فتح مجلد Csa',
  'Put 32-bit MD-API plugins (with their ini and key files, each in its own sub-folder if you like) in the plugins folder, and FFDecsa.dll in the Csa folder, then restart YOURINADVB.': 'ضع إضافات MD-API بنسخة 32-bit مع ملفات ini والمفاتيح الخاصة بها (يمكن وضع كل إضافة في مجلد فرعي) في مجلد الإضافات، وضع FFDecsa.dll في مجلد Csa، ثم أعد تشغيل YOURINADVB.',
  'filters': 'فلاتر', 'data blocks': 'كتل بيانات', 'Open': 'فتح', 'Decryption (CSA)': 'فك التشفير (CSA)', 'Loaded': 'محمّل', 'Not loaded': 'غير محمّل',
  'Even key': 'المفتاح الزوجي', 'Odd key': 'المفتاح الفردي', 'Key source': 'مصدر المفتاح', 'Keys received': 'المفاتيح المستلمة', 'Channel': 'القناة',
  'Waiting for the channel data': 'في انتظار بيانات القناة', 'No data': 'لا توجد بيانات', 'Scrambled': 'مشفرة', 'Descrambled': 'تم فك التشفير', 'Free to air': 'مفتوحة',
  'No channel playing': 'لا توجد قناة قيد التشغيل', 'Running': 'تعمل', 'Disabled': 'معطلة', 'Not responding': 'لا تستجيب', 'Load failed': 'فشل التحميل', 'Start failed': 'فشل التشغيل', 'Incompatible': 'غير متوافقة', 'Found': 'موجودة', 'Stopped': 'متوقفة',
  'A plugin was disabled because it crashed the engine': 'تم تعطيل إضافة لأنها أوقفت المحرك',
  'This channel is scrambled. It needs a decryption plugin and FFDecsa.dll (CAM page).': 'هذه القناة مشفرة. تحتاج إضافة فك تشفير وملف FFDecsa.dll (صفحة CAM).',
  'Descrambling, not verified yet': 'فك التشفير جارٍ، لم يتم التحقق بعد', 'Descrambling fails (wrong key?)': 'فك التشفير لا ينجح (مفتاح خاطئ؟)', 'Descrambled (verified)': 'تم فك التشفير (تم التحقق)',
  'BISS key': 'مفتاح BISS', 'BISS key of the T2-MI PID (if it is scrambled)': 'مفتاح BISS لـ PID الخاص بـ T2-MI (إذا كان مشفراً)',
  'The PID is descrambled before T2-MI. The key is saved in BISS Manager with the transponder when you save the channels.': 'يُفك تشفير PID قبل T2-MI. يُحفظ المفتاح في إدارة BISS مع التردد عند حفظ القنوات.',
  'These PIDs carry most of the stream and are fully scrambled. They may be T2-MI feeds scrambled with BISS: choose one as T2-MI PID, enter its BISS key, then Start scan.': 'هذه الـ PIDs تحمل أغلب البث ومشفرة بالكامل. قد تكون بث T2-MI مشفراً بـ BISS: اختر واحداً كـ PID لـ T2-MI، أدخل مفتاح BISS الخاص به، ثم ابدأ البحث.',
  'Use PID': 'استعمل PID', 'scrambled': 'مشفرة', 'not descrambled': 'لم يُفك تشفيرها', 'FFDecsa.dll did not descramble': 'FFDecsa.dll لم يفك التشفير', 'no packets on this PID': 'لا توجد حزم على هذا PID', 'No T2-MI packets after descrambling: wrong key or wrong PID.': 'لا توجد حزم T2-MI بعد فك التشفير: مفتاح خاطئ أو PID خاطئ.',
  'Key for the T2-MI PID of this transponder (descrambled before T2-MI)': 'مفتاح لـ PID الخاص بـ T2-MI في هذا التردد (يُفك قبل T2-MI)',
  'T2-MI PID (before T2-MI)': 'PID الخاص بـ T2-MI (قبل T2-MI)', 'Scan form': 'نموذج البحث',
  'Link the key to a transponder that has T2-MI on.': 'اربط المفتاح بتردد مفعّل فيه T2-MI.',
  'That file is not a key list (YOURINADVB JSON, or lines of: SatPos Frequency Polarity PID KEY).': 'هذا الملف ليس قائمة مفاتيح (YOURINADVB JSON، أو أسطر: SatPos Frequency Polarity PID KEY).',
  'These keys decrypt the T2-MI PID before decapsulation. Scan each transponder with T2-MI on (that PID) to receive its channels.': 'هذه المفاتيح تفك تشفير PID الخاص بـ T2-MI قبل فك التغليف. ابحث في كل تردد مع تفعيل T2-MI (بذلك الـ PID) لاستقبال قنواته.', 'Not applied: the engine refused the key': 'لم يُطبَّق: المحرك رفض المفتاح', 'Replaced by plugin keys': 'استُبدل بمفاتيح الإضافة', 'No BISS key for this channel': 'لا يوجد مفتاح BISS لهذه القناة',
  'A BISS key is linked, but FFDecsa.dll is not loaded (CAM page).': 'يوجد مفتاح BISS مرتبط، لكن FFDecsa.dll غير محمّل (صفحة CAM).',
  'Two different BISS keys match this channel. None was applied: fix the links in BISS Manager.': 'مفتاحا BISS مختلفان يطابقان هذه القناة. لم يُطبَّق أي منهما: صحّح الربط في إدارة BISS.',
  'A key linked to a channel or transponder is applied with FFDecsa.dll when that channel plays (CAM page).': 'المفتاح المرتبط بقناة أو تردد يُطبَّق بواسطة FFDecsa.dll عند تشغيل تلك القناة (صفحة CAM).',
});
const nativePost = o => window.chrome?.webview?.postMessage(o);
const PLUG_STATE = { Running: ['good', 'Running'], Disabled: ['idle', 'Disabled'], NotResponding: ['bad', 'Not responding'], LoadFailed: ['bad', 'Load failed'], StartFailed: ['bad', 'Start failed'], Incompatible: ['bad', 'Incompatible'], Found: ['idle', 'Found'], Loaded: ['idle', 'Found'], Stopped: ['idle', 'Stopped'] };
/* "descrambled" comes from the engine only after valid PES headers were found in the descrambled packets;
   "checking" = keys are set and the scrambling bits are cleared, but the content is not confirmed yet. */
const PROG_STATE = { waiting: ['idle', 'Waiting for the channel data'], nodata: ['warn', 'No data'], scrambled: ['bad', 'Scrambled'], checking: ['warn', 'Descrambling, not verified yet'], badkey: ['bad', 'Descrambling fails (wrong key?)'], descrambled: ['good', 'Descrambled (verified)'], free: ['good', 'Free to air'] };
const BISS_ENGINE = { none: ['idle', 'No BISS key for this channel'], verified: ['good', 'Descrambling verified'], failed: ['bad', 'Applied, not descrambling (wrong key?)'], nocsa: ['bad', 'Applied, FFDecsa.dll not loaded'], clear: ['idle', 'Applied, channel not scrambled'], checking: ['warn', 'Applied, checking...'], waiting: ['warn', 'Applied, checking...'], invalid: ['bad', 'Not applied: the engine refused the key'], replaced: ['idle', 'Replaced by plugin keys'] };
function plugPane() {
  const head = `<div class="card-head">${ic('plug')}<h2>${t('MD-API plugins')}</h2></div>`;
  if (!NATIVE) return `${head}<p class="hint">${t('Plugins run in the Windows app.')}</p>`;
  const P = typeof Engine !== 'undefined' ? Engine.plugins : null;
  if (!P) return `${head}<div class="empty">${ic('plug')}<span>${t('Waiting for the engine...')}</span></div>`;
  const list = (P.plugins || []).map(p => {
    const st = PLUG_STATE[p.state] || ['idle', p.state];
    return `<article class="stat" style="gap:6px"><div class="row nw"><div class="sp" style="min-width:0"><b style="font-size:15px">${esc(p.name || p.file)}</b>
      <div class="sub ltr" style="text-align:start;overflow:hidden;text-overflow:ellipsis">${esc(p.file)} &nbsp;•&nbsp; ${p.filters} ${t('filters')} &nbsp;•&nbsp; ${p.sections + p.packets} ${t('data blocks')}${p.sections + p.packets ? ` &nbsp;•&nbsp; ${p.cbAvgUs} µs / max ${p.cbMaxMs} ms` : ''}</div></div>
      ${stateTag(st[0], st[1])}<label class="switch"><input type="checkbox" data-chg="md-on" data-v="${esc(p.file)}" ${p.enabled ? 'checked' : ''} ${p.state === 'Incompatible' ? 'disabled' : ''} aria-label="${t('Enabled')}"><i></i></label></div>
      <div class="row"><span class="sub ltr" style="flex:1;text-align:start">${esc(p.status || '')}</span>${p.canOpen ? `<button class="btn sm" data-act="md-open" data-v="${esc(p.file)}">${ic('sliders')}${t('Open')}</button>` : ''}</div></article>`;
  }).join('') || `<div class="empty">${ic('plug')}<span>${t(P.loading ? 'Loading plugins...' : 'No plugin found.')}</span></div>`;
  const c = P.csa || {}, g = P.program;
  const ps = g ? (PROG_STATE[g.state] || ['idle', g.state]) : null;
  return `${head}
    ${P.crashed ? `<div class="note">${ic('alert')}<div>${t('A plugin was disabled because it crashed the engine')}: <b class="ltr">${esc(P.crashed)}</b></div></div>` : ''}
    <div style="display:grid;gap:8px">${list}</div>
    <div class="row" style="margin:10px 0 4px"><button class="btn sm" data-act="md-folder" data-v="plugins">${ic('folder')}${t('Open plugins folder')}</button><button class="btn sm" data-act="md-folder" data-v="csa">${ic('folder')}${t('Open Csa folder')}</button></div>
    <p class="hint">${t('Put 32-bit MD-API plugins (with their ini and key files, each in its own sub-folder if you like) in the plugins folder, and FFDecsa.dll in the Csa folder, then restart YOURINADVB.')}</p>
    <div class="card-head" style="margin-top:8px">${ic('key')}<h2>${t('Decryption (CSA)')}</h2></div>
    <div class="set-row"><div><b>FFDecsa</b><small class="ltr" style="word-break:break-all">${esc(c.loaded ? c.path || '' : c.error || '')}</small></div>${stateTag(c.loaded ? 'good' : 'bad', c.loaded ? 'Loaded' : 'Not loaded')}</div>
    <div class="set-row"><div><b>${t('Channel')}</b><small class="ltr">${g ? `${esc(g.name)} &nbsp;•&nbsp; SID ${g.sid}${g.ca ? ` &nbsp;•&nbsp; CA ${esc(g.ca)}` : ''}` : t('No channel playing')}</small></div>${ps ? stateTag(ps[0], ps[1]) : ''}</div>
    ${P.biss ? `<div class="set-row"><div><b>${t('BISS key')}</b><small>${esc(P.biss.label || '—')}${P.biss.id ? ` &nbsp;•&nbsp; <span class="ltr">PES ${P.biss.pesOk || 0} / ${(P.biss.pesOk || 0) + (P.biss.pesBad || 0)}</span>` : ''}</small></div>${stateTag(...(BISS_ENGINE[P.biss.state] || ['idle', P.biss.state]))}</div>` : ''}
    <div class="set-row"><div><b>${t('Even key')}</b></div><span class="mono ltr">${esc(c.even || '--')}</span></div>
    <div class="set-row"><div><b>${t('Odd key')}</b></div><span class="mono ltr">${esc(c.odd || '--')}</span></div>
    <div class="set-row"><div><b>${t('Key source')}</b></div><span>${esc(c.source || '—')}</span></div>
    <div class="set-row"><div><b>${t('Keys received')}</b></div><span class="mono">${c.count || 0}${c.last ? ` (${esc(c.last)})` : ''}</span></div>`;
}
CHG['md-on'] = el => nativePost({ to: 'engine', cmd: 'pluginEnable', file: el.dataset.v, on: el.checked });
A['md-open'] = el => nativePost({ to: 'engine', cmd: 'pluginOpen', file: el.dataset.v });
A['md-folder'] = el => { const P = Engine.plugins; if (P) nativePost({ cmd: 'openFolder', path: el.dataset.v === 'csa' ? P.csaFolder : P.pluginsFolder }); };
const renderPlugins = () => { const b = document.getElementById('plug-box'); if (b) b.innerHTML = plugPane(); };
function srvModal(s) {
  const id = uid('sv');
  A[id] = () => {
    const m = modals[modals.length - 1], v = formVals(m), port = Number(v.port);
    const hostOk = /^[a-z0-9.-]+$/i.test(v.host.trim()), portOk = Number.isInteger(port) && port > 0 && port < 65536;
    setErr(m, 'label', v.label.trim() ? '' : t('Enter a name for this profile.')); setErr(m, 'host', hostOk ? '' : t('Enter a host name or IP address.')); setErr(m, 'port', portOk ? '' : t('Enter a port from 1 to 65535.'));
    if (!v.label.trim() || !hostOk || !portOk) return;
    const data = { label: v.label.trim(), type: v.type, host: v.host.trim(), port, user: v.user.trim(), pass: v.pass || s?.pass || '', status: 'untested' };
    if (s) Object.assign(s, data); else S.servers.push({ id: uid('s'), enabled: false, ...data });
    save(); closeModal(); refresh(); toast(t('Server saved'), 'good');
  };
  openModal({ title: t(s ? 'Edit server' : 'Add server'), width: 500, body: `${field('Profile name', 'label', s?.label)}<div class="grid2">${selectF('Type', 'type', CAM_TYPES, s?.type || 'CCcam')}${field('Port', 'port', s?.port ?? 12000, 'inputmode="numeric"')}</div>${field('Host', 'host', s?.host, 'dir="ltr"')}<div class="grid2">${field('User name', 'user', s?.user, 'dir="ltr"')}${field('Password', 'pass', '', `type="password" dir="ltr" placeholder="${s ? t('Unchanged') : ''}"`)}</div>
    <div class="note">${ic('lock')}<div>${t(NATIVE ? 'Passwords are never written to logs. This build does not store them yet.' : 'Passwords are never written to logs. This preview does not store them after you close the page.')}</div></div>`,
    foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}">${t('Save')}</button>` });
}
A['srv-add'] = () => srvModal();
A['srv-edit'] = el => srvModal(S.servers.find(s => s.id === el.dataset.v));
A['srv-del'] = el => { const s = S.servers.find(x => x.id === el.dataset.v); confirmBox({ title: `${t('Delete')} ${s.label}?`, msg: t('The profile and its password are removed.'), yes: t('Delete'), onYes: () => { S.servers = S.servers.filter(x => x !== s); save(); refresh(); } }); };
CHG['srv-on'] = el => { const s = S.servers.find(x => x.id === el.dataset.v); s.enabled = el.checked; save(); toast(t(s.enabled ? 'Server enabled' : 'Server disabled')); };
A['srv-test'] = async el => {
  const s = S.servers.find(x => x.id === el.dataset.v); s.status = 'testing'; refresh();
  await new Promise(r => setTimeout(r, 900));
  s.status = 'checked'; save(); if (S.view === 'cam') refresh();
  toast(t('Details look valid. This preview cannot open a network connection, so nothing was contacted.'), 'warn');
};

/* ---------- BISS ----------
   Format checks, matching and file handling are in biss.js. A status here never says a channel is descrambled
   unless the engine measured it (valid PES headers after descrambling: see TsRouter/PluginEngine). */
Object.assign(AR, {
  'Keys for fixed-key feeds you are authorized to receive.': 'مفاتيح البثوث ذات المفتاح الثابت المرخص لك باستقبالها.',
  'Invalid': 'غير صالح', 'Unsupported (BISS2 / AES)': 'غير مدعوم (BISS2 / AES)', 'Stored, not linked': 'محفوظ، غير مرتبط',
  'Unmatched': 'لا توجد قناة مطابقة', 'Stored, matched': 'محفوظ، مطابق لقناة', 'Descrambling verified': 'تم التحقق من فك التشفير',
  'Verified on air': 'تم التحقق على البث', 'Applied, checking...': 'مُطبَّق، جارٍ التحقق...', 'Applied, not descrambling (wrong key?)': 'مُطبَّق، لا يفك التشفير (مفتاح خاطئ؟)',
  'Applied, FFDecsa.dll not loaded': 'مُطبَّق، FFDecsa.dll غير محمّل', 'Applied, channel not scrambled': 'مُطبَّق، القناة غير مشفرة',
  'linked by hand': 'ربط يدوي', 'by saved channel identity': 'حسب هوية القناة المحفوظة', 'by SID, ONID and TSID': 'حسب SID و ONID و TSID',
  'by SID and frequency': 'حسب SID والتردد', 'by PID and frequency': 'حسب PID والتردد', 'whole transponder': 'التردد كاملاً',
  'Matched': 'مطابقة', 'Not matched': 'غير مطابقة', 'Problems': 'مشاكل', 'Verified': 'تم التحقق', 'Search keys...': 'بحث في المفاتيح...',
  'No key matches this filter.': 'لا يوجد مفتاح يطابق هذا الفلتر.', 'From the key file': 'من ملف المفاتيح',
  'This key is already stored with the same link.': 'هذا المفتاح محفوظ مسبقاً بنفس الربط.',
  'Another key is already linked here': 'يوجد مفتاح آخر مرتبط هنا', 'Edit or delete that key first.': 'عدّل ذلك المفتاح أو احذفه أولاً.',
  'The same key is also stored as': 'نفس المفتاح محفوظ أيضاً باسم',
  'This is a 32-digit BISS2 (AES-128) key. YOURINADVB descrambles DVB-CSA only (FFDecsa.dll), so it cannot use this key.': 'هذا مفتاح BISS2 (AES-128) من 32 رقماً. YOURINADVB يفك تشفير DVB-CSA فقط (FFDecsa.dll)، لذلك لا يمكنه استعمال هذا المفتاح.',
  'Enter a key.': 'أدخل مفتاحاً.', 'Use only 0-9 and A-F.': 'استعمل فقط 0-9 و A-F.', 'A BISS key has 12 or 16 hex digits.': 'مفتاح BISS يتكون من 12 أو 16 رقماً ست عشرياً.',
  'Format and checksum are valid.': 'الصيغة ومجموع التحقق صحيحان.', 'Checksum bytes added.': 'تمت إضافة بايتات مجموع التحقق.',
  'Format is valid, but the checksum bytes do not match. Check the key.': 'الصيغة صحيحة لكن بايتات مجموع التحقق غير متطابقة. راجع المفتاح.',
  'Key import': 'استيراد المفاتيح', 'imported': 'تم استيرادها', 'duplicates skipped': 'مكررة تم تجاوزها', 'already linked to another key': 'مرتبطة مسبقاً بمفتاح آخر',
  'invalid': 'غير صالحة', 'unsupported (BISS2 / AES)': 'غير مدعومة (BISS2 / AES)', 'Not a key record.': 'ليس سجل مفتاح.',
  'That file is not a key list (YOURINADVB JSON: { "biss": [ ... ] } or a list of keys).': 'هذا الملف ليس قائمة مفاتيح (YOURINADVB JSON: { "biss": [ ... ] } أو قائمة مفاتيح).',
  'That file could not be read as JSON.': 'تعذرت قراءة الملف بصيغة JSON.',
  'YOURINADVB checks the key format and finds the channel here. In the Windows app a matched key is applied with FFDecsa.dll when its channel plays, and the status shows whether the picture was really descrambled.': 'يتحقق YOURINADVB هنا من صيغة المفتاح ويجد القناة المطابقة. في تطبيق Windows يُطبَّق المفتاح المطابق بواسطة FFDecsa.dll عند تشغيل قناته، وتُظهر الحالة هل تم فك التشفير فعلاً.',
  'A key is applied with FFDecsa.dll (DVB-CSA) when its channel plays. "Descrambling verified" appears only after the engine found valid video or audio data in the descrambled stream. BISS2 (AES) and BISS-E with an injected ID are not supported.': 'يُطبَّق المفتاح بواسطة FFDecsa.dll (DVB-CSA) عند تشغيل قناته. لا تظهر «تم التحقق من فك التشفير» إلا بعد أن يجد المحرك بيانات صوت أو صورة صالحة في البث بعد فك التشفير. BISS2 (AES) و BISS-E بمعرّف مُدخَل غير مدعومين.',
});
const maskKey = k => `${k.slice(0, 2)}•• •••• •••• ••${k.slice(-2)}`;
const fmtKey = k => (k || '').match(/.{1,4}/g)?.join(' ') || '';
const bissTarget = v => { if (!v) return '—'; const c = chById(v); if (c) return c.name; for (const s of S.sats) { const p = s.tps.find(x => x.id === v); if (p) return `${s.name} ${p.freq} ${p.pol}`; } return '—'; };
const BISS_HOW = { t2mi: 'T2-MI PID (before T2-MI)', target: 'linked by hand', link: 'by saved channel identity', 'dvb-id': 'by SID, ONID and TSID', sid: 'by SID and frequency', pid: 'by PID and frequency', 'target-tp': 'whole transponder', 'link-tp': 'whole transponder', transponder: 'whole transponder' };
/* Live state of the key the engine is using now (Windows app), or null. */
const bissLive = b => {
  if (typeof Engine === 'undefined') return null;
  if (b.scope === 't2mi') { const K = Engine.t2miKey; return K && String(K.id) === String(b.id) ? K : null; }
  const L = Engine.plugins?.biss; return L && L.id && L.id === b.id && S.player.playing ? L : null;
};
function bissStatus(b, res) {
  if (res.state === 'invalid') return ['bad', 'Invalid'];
  if (res.state === 'unsupported') return ['bad', 'Unsupported (BISS2 / AES)'];
  if (res.state === 'disabled') return ['idle', 'Disabled'];
  const L = bissLive(b);
  if (L) return BISS_ENGINE[L.state] || ['warn', 'Applied, checking...'];
  if (b.verifiedAt) return ['good', 'Verified on air'];
  return { unlinked: ['idle', 'Stored, not linked'], unmatched: ['warn', 'Unmatched'], matched: ['idle', 'Stored, matched'] }[res.state] || ['idle', res.state];
}
const bissGroup = (b, res) => (['invalid', 'unsupported'].includes(res.state) || res.warn ? 'problems' : b.verifiedAt || bissLive(b)?.state === 'verified' ? 'verified' : res.state === 'matched' ? 'matched' : 'unmatched');
const BM = { q: '', f: 'all' };
const shown = new Set();
/* A file field list for the edit window, as written in the file (nothing converted). */
const bissFileLine = b => [['satpos', b.satpos], ['frequency', b.frequency], ['polarity', b.polarity], ['SID', b.sid], ['ONID', b.onid], ['TSID', b.tsid], ['PID', b.pid]].filter(x => x[1] != null && x[1] !== '').map(x => `${x[0]} ${x[1]}`).join(' · ');
SCREENS.biss = () => {
  const all = bissResolveAll(S.biss, S.channels, S.sats);
  const rows = S.biss.map(b => { const res = all.get(b.id) || { state: 'invalid' }; return { b, res, g: bissGroup(b, res) }; });
  const q = BM.q.trim().toLowerCase();
  const list = rows.filter(r => (BM.f === 'all' || r.g === BM.f) && (!q || `${r.b.label} ${r.res.label || ''} ${bissTarget(r.b.target)}`.toLowerCase().includes(q) || bissCheck(r.b.key).key?.includes(q.toUpperCase().replace(/\s/g, ''))));
  const n = g => rows.filter(r => g === 'all' || r.g === g).length;
  return `<div class="page">${pageHead('key', 'BISS Manager', 'Keys for fixed-key feeds you are authorized to receive.', `<button class="btn" data-act="biss-import">${ic('upload')}${t('Import')}</button><button class="btn" data-act="biss-export" ${S.biss.length ? '' : 'disabled'}>${ic('download')}${t('Export')}</button><button class="btn danger" data-act="biss-clear" ${S.biss.length ? '' : 'disabled'}>${ic('trash')}${t('Delete all')}</button><button class="btn primary" data-act="biss-add">${ic('plus')}${t('Add key')}</button>`)}
  <section class="card pane" style="flex:1">
    ${S.biss.length ? `<div class="row"><div class="seg" style="width:min(100%,520px)">${['all', 'matched', 'unmatched', 'problems', 'verified'].map(f => `<button data-act="biss-f" data-v="${f}" aria-pressed="${BM.f === f}">${t({ all: 'All', matched: 'Matched', unmatched: 'Not matched', problems: 'Problems', verified: 'Verified' }[f])} (${n(f)})</button>`).join('')}</div>
      <label class="search" style="flex:1 1 180px">${ic('search')}<input id="biss-q" type="search" value="${esc(BM.q)}" placeholder="${t('Search keys...')}" data-chg="biss-q" aria-label="${t('Search keys...')}"></label></div>` : ''}
    <div class="tbl-wrap"><table class="tbl"><thead><tr><th>${t('Name')}</th><th>${t('Key')}</th><th>${t('Linked to')}</th><th>${t('Status')}</th><th></th></tr></thead><tbody>
    ${list.map(({ b, res }) => { const st = bissStatus(b, res), k = bissCheck(b.key).key || String(b.key || ''); return `<tr data-biss="${esc(b.id)}"><td>${esc(b.label)}</td><td class="mono ltr">${shown.has(b.id) ? esc(fmtKey(k)) : esc(maskKey(k))}</td>
      <td>${esc(res.label || bissTarget(b.target))}${res.how ? `<small class="sub" style="display:block">${t(BISS_HOW[res.how] || res.how)}</small>` : ''}</td>
      <td>${stateTag(st[0], st[1])}${res.warn ? ' ' + stateTag('warn', 'Check key') : ''}${b.verifiedAt && !bissLive(b) ? `<small class="sub ltr" style="display:block">${esc(fmtDayShort(b.verifiedAt))} ${esc(fmtTime(b.verifiedAt))}${b.verifiedOn ? ` · ${esc(b.verifiedOn)}` : ''}</small>` : ''}</td>
      <td><div class="acts"><button class="icon-btn" data-act="biss-show" data-v="${b.id}" aria-label="${t(shown.has(b.id) ? 'Hide key' : 'Show key')}" data-tip="${t(shown.has(b.id) ? 'Hide key' : 'Show key')}">${ic(shown.has(b.id) ? 'eyeoff' : 'eye')}</button><button class="icon-btn" data-act="biss-edit" data-v="${b.id}" aria-label="${t('Edit')}" data-tip="${t('Edit')}">${ic('edit')}</button><button class="icon-btn" data-act="biss-del" data-v="${b.id}" aria-label="${t('Delete')}" data-tip="${t('Delete')}">${ic('trash')}</button></div></td></tr>`; }).join('')}</tbody></table>
    ${S.biss.length ? (list.length ? '' : `<div class="empty">${ic('search')}<span>${t('No key matches this filter.')}</span></div>`) : `<div class="empty">${ic('key')}<span>${t('No keys yet.')}</span></div>`}</div>
    <div class="note">${ic('shield')}<div>${t(NATIVE ? 'A key is applied with FFDecsa.dll (DVB-CSA) when its channel plays. "Descrambling verified" appears only after the engine found valid video or audio data in the descrambled stream. BISS2 (AES) and BISS-E with an injected ID are not supported.' : 'YOURINADVB checks the key format and finds the channel here. In the Windows app a matched key is applied with FFDecsa.dll when its channel plays, and the status shows whether the picture was really descrambled.')}</div></div></section></div>`;
};
/* Set in native.js: re-sends the key of the channel that is playing after keys changed (no restart of the picture). */
let bissApplyNow = () => {};
function bissModal(b) {
  const id = uid('bk');
  A[id] = () => {
    const m = modals[modals.length - 1], v = formVals(m), c = bissCheck(v.key);
    setErr(m, 'label', v.label.trim() ? '' : t('Enter a name.')); setErr(m, 'key', c.ok ? '' : t(c.msg)); setErr(m, 'target', '');
    if (!v.label.trim() || !c.ok) return;
    const link = bissLinkFor(v.target, S.channels, S.sats);
    const cand = { ...(b || {}), label: v.label.trim(), key: c.key, target: v.target, savedAt: new Date().toISOString() };   /* savedAt: a key you type later wins over an older feed post */
    if (link) cand.link = link; else delete cand.link;
    if (m.querySelector('#f-scope')?.checked) {
      if (link?.kind !== 'tp' || link.t2miPid == null) { setErr(m, 'target', t('Link the key to a transponder that has T2-MI on.')); return; }
      cand.scope = 't2mi';
    } else delete cand.scope;
    const others = S.biss.filter(x => x !== b);
    if (others.some(x => bissSame(x, cand))) { setErr(m, 'key', t('This key is already stored with the same link.')); return; }
    const clash = others.find(x => bissClash(x, cand));
    if (clash) { setErr(m, 'target', `${t('Another key is already linked here')}: ${clash.label}. ${t('Edit or delete that key first.')}`); return; }
    const twin = others.find(x => bissCheck(x.key).key === c.key);
    if (b) {
      if (bissCheck(b.key).key !== c.key) { delete cand.verifiedAt; delete cand.verifiedOn; }   /* a new key has not been seen working */
      Object.keys(b).forEach(k => delete b[k]); Object.assign(b, cand);
    } else S.biss.push({ id: uid('b'), status: 'unverified', ...cand });
    save(); closeModal(); refresh(); bissApplyNow();
    toast(twin ? `${t('Key saved')}. ${t('The same key is also stored as')} ${twin.label}` : t('Key saved'), 'good');
  };
  const opts = [['', 'Not linked'], ...S.channels.map(c => [c.id, c.name]), ...S.sats.flatMap(s => s.tps.map(p => [p.id, `${s.name} ${p.freq} ${p.pol}${p.t2mi ? ` · T2-MI PID ${Number(p.t2miPid) || 4096}${isSet(p.plp) ? ` PLP ${p.plp}` : ''}` : ''}`]))];
  const fileLine = b ? bissFileLine(b) : '';
  openModal({ title: t(b ? 'Edit key' : 'Add key'), width: 480, body: `${field('Name', 'label', b?.label)}
    <label class="field"><span>${t('Key (12 or 16 hex digits)')}</span><input id="f-key" name="key" class="mono" dir="ltr" value="${esc(b ? fmtKey(bissCheck(b.key).key || String(b.key || '')) : '')}" data-chg="biss-live" autocomplete="off" spellcheck="false" placeholder="1122 3366 4455 66FF"><small class="err" data-err="key"></small></label>
    ${selectF('Link to channel or transponder', 'target', opts, b?.target || '')}<small class="err" data-err="target"></small>
    <label class="check"><input id="f-scope" type="checkbox" ${b?.scope === 't2mi' ? 'checked' : ''}>${t('Key for the T2-MI PID of this transponder (descrambled before T2-MI)')}</label>
    ${fileLine ? `<p class="hint">${t('From the key file')}: <span class="ltr mono">${esc(fileLine)}</span></p>` : ''}`,
    foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}">${t('Save')}</button>` });
}
CHG['biss-live'] = el => { const e = $('[data-err="key"]', el.closest('.modal')); const c = bissCheck(el.value); if (!el.value.trim()) { e.textContent = ''; return; } e.className = c.ok && !c.warn ? 'ok' : 'err'; e.textContent = t(c.msg); };
CHG['biss-q'] = el => { BM.q = el.value; const p = el.selectionStart; refresh(); const i = $('#biss-q'); if (i) { i.focus(); i.setSelectionRange(p, p); } };
A['biss-f'] = el => { BM.f = el.dataset.v; refresh(); };
A['biss-add'] = () => bissModal();
A['biss-edit'] = el => bissModal(S.biss.find(b => b.id === el.dataset.v));
A['biss-show'] = el => { const i = el.dataset.v; shown.has(i) ? shown.delete(i) : shown.add(i); refresh(); };
A['biss-del'] = el => { const b = S.biss.find(x => x.id === el.dataset.v); if (!b) return; confirmBox({ title: `${t('Delete')} ${b.label}?`, msg: t('This key is removed from this computer.'), yes: t('Delete'), onYes: () => { S.biss = S.biss.filter(x => x !== b); save(); refresh(); bissApplyNow(); } }); };
A['biss-clear'] = () => {
  if (!S.biss.length) return;
  confirmBox({ title: t('Delete all keys?'), msg: `${t('All')} ${S.biss.length} ${t('BISS keys will be removed from this computer. This cannot be undone.')}`, yes: t('Delete all'), onYes: () => { S.biss = []; shown.clear(); save(); refresh(); bissApplyNow(); toast(t('All BISS keys were deleted.'), 'good'); } });
};
A['biss-export'] = () => saveFile('nova-biss-keys.json', JSON.stringify(bissExport(S.biss), null, 2));
A['biss-import'] = async () => {
  const [f] = await pickFiles('.json,.ini,.key,.txt,application/json,text/plain'); if (!f) return;
  const text = await readText(f);
  let r, kind = '';
  const trimmed = text.replace(/^\uFEFF/, '').trimStart();
  if (trimmed.startsWith('{') || trimmed.startsWith('[')) {
    let d;
    try { d = JSON.parse(text); } catch (e) { toast(t('That file could not be read as JSON.'), 'bad'); return; }
    try { r = bissImport(d, S.biss, uid); } catch (e) { toast(t('That file is not a key list (YOURINADVB JSON: { "biss": [ ... ] } or a list of keys).'), 'bad'); return; }
  } else {
    /* SoftCam-style "fixed keys before T2-MI" text file */
    try { r = bissImportKeyFile(text, S.biss, uid); kind = 't2mi'; } catch (e) { toast(t('That file is not a key list (YOURINADVB JSON, or lines of: SatPos Frequency Polarity PID KEY).'), 'bad'); return; }
  }
  S.biss.push(...r.added);
  save(); refresh(); bissApplyNow();
  const parts = [`${r.added.length} ${t('imported')}`];
  if (r.duplicates) parts.push(`${r.duplicates} ${t('duplicates skipped')}`);
  if (r.clashes.length) parts.push(`${r.clashes.length} ${t('already linked to another key')}`);
  if (r.invalid.length) parts.push(`${r.invalid.length} ${t('invalid')}`);
  if (r.unsupported.length) parts.push(`${r.unsupported.length} ${t('unsupported (BISS2 / AES)')}`);
  const problems = [...r.invalid.map(x => `${x.label}: ${t(x.reason)}`), ...r.clashes.map(x => `${x}: ${t('already linked to another key')}`), ...r.unsupported.map(x => `${x}: ${t('unsupported (BISS2 / AES)')}`)];
  const hint = kind === 't2mi' && r.added.length ? `<p class="hint">${t('These keys decrypt the T2-MI PID before decapsulation. Scan each transponder with T2-MI on (that PID) to receive its channels.')}</p>` : '';
  if (!problems.length) { if (hint) openModal({ title: t('Key import'), width: 520, body: `<p>${esc(parts.join(' · '))}</p>${hint}`, foot: `<button class="btn primary" data-act="modal-close">${t('Close')}</button>` }); else toast(parts.join(' · '), r.added.length ? 'good' : 'warn'); return; }
  openModal({ title: t('Key import'), width: 560, body: `<p>${esc(parts.join(' · '))}</p>${hint}<ul class="sub" style="max-height:300px;overflow:auto;margin:0;padding-inline-start:18px">${problems.slice(0, 50).map(x => `<li>${esc(x)}</li>`).join('')}${problems.length > 50 ? `<li>… +${problems.length - 50}</li>` : ''}</ul>`,
    foot: `<button class="btn primary" data-act="modal-close">${t('Close')}</button>` });
};

/* ---------- Picons ---------- */
const PM = { filter: 'all', q: '' };
/* A logo is kept only when the browser can actually decode it. */
const imageOk = src => new Promise(res => { const i = new Image(); i.onload = () => res(i.naturalWidth > 0 && i.naturalHeight > 0); i.onerror = () => res(false); i.src = src; });
const norm = s => s.toLowerCase().replace(/\.[a-z0-9]+$/, '').replace(/[^a-z0-9]/g, '');
SCREENS.picons = () => {
  const all = chans(), missing = all.filter(c => !S.picons[c.id]);
  const list = (PM.filter === 'missing' ? missing : all).filter(c => c.name.toLowerCase().includes(PM.q.toLowerCase()));
  const src = S.settings.piconSource === 'custom' ? t('your own server') : 'picons (github.com/picons/picons)';
  return `<div class="page">${pageHead('pic', 'Picon Manager', 'Channel logos from the internet or from your own files. PNG and SVG, transparent backgrounds supported.', `<button class="btn" data-act="pic-bulk" ${all.length ? '' : 'disabled'}>${ic('upload')}${t('Import logo set')}</button>${NATIVE ? `<button class="btn" data-act="pic-clear">${ic('trash')}${t('Clear logo cache')}</button>` : ''}<button class="btn primary" data-act="pic-online" ${all.length && !PIC.busy ? '' : 'disabled'}>${ic('download')}${t('Download logos')}</button>`)}
    <div class="note">${ic('globe')}<div>${t('Logo source')}: <b class="ltr">${esc(src)}</b>. ${t('YOURINADVB matches each channel by its service reference, then by its name.')} <button class="link" data-act="pic-site">${t('Open the picons website')}</button> <button class="link" data-act="open-settings" data-v="picons">${t('Logo settings')}</button></div></div>
    ${PIC.busy ? `<div class="pic-progress"><span>${t('Downloading logos')}: ${PIC.done} / ${PIC.total}</span><span class="bar"><i style="width:${PIC.total ? PIC.done / PIC.total * 100 : 0}%"></i></span></div>` : ''}
    <section class="card pane" style="flex:1"><div class="row">
      <div class="seg" style="width:240px"><button data-act="pic-f" data-v="all" aria-pressed="${PM.filter === 'all'}">${t('All')} (${all.length})</button><button data-act="pic-f" data-v="missing" aria-pressed="${PM.filter === 'missing'}">${t('Missing')} (${missing.length})</button></div>
      <label class="search" style="flex:1 1 180px">${ic('search')}<input id="pic-q" type="search" value="${esc(PM.q)}" placeholder="${t('Search channels...')}" data-chg="pic-q" aria-label="${t('Search channels...')}"></label>
      <label class="row nw"><span class="lbl">${t('Size')}</span><input id="pic-size" type="range" min="44" max="110" value="${S.piconSize}" style="width:130px;--val:${(S.piconSize - 44) / 66 * 100}%" data-chg="pic-size" aria-label="${t('Size')}"></label></div>
      <div class="scroll" style="--ps:${S.piconSize}px" id="pic-scroll">${all.length ? `<div class="pic-grid">${list.map(c => `<div class="pic-cell">${picon(c)}<span class="nm" data-tip="${esc(c.name)}">${esc(c.name)}</span><div class="acts">
        <button class="icon-btn" data-act="pic-view" data-v="${c.id}" aria-label="${t('Preview')}" data-tip="${t('Preview')}" ${S.picons[c.id] ? '' : 'disabled'}>${ic('eye')}</button><button class="icon-btn" data-act="pic-find" data-v="${c.id}" aria-label="${t('Find a logo')}" data-tip="${t('Find a logo')}">${ic('globe')}</button><button class="icon-btn" data-act="pic-set" data-v="${c.id}" aria-label="${t('Replace')}" data-tip="${t('Choose a logo file')}">${ic('upload')}</button><button class="icon-btn" data-act="pic-del" data-v="${c.id}" aria-label="${t('Delete')}" data-tip="${t('Delete')}" ${S.picons[c.id] ? '' : 'disabled'}>${ic('trash')}</button></div></div>`).join('')}</div>${list.length ? '' : `<div class="empty">${ic('check')}<span>${t('Every channel has a logo.')}</span></div>`}` : `<div class="empty">${ic('pic')}<b>${t('No channels yet')}</b><span>${t('Logos attach to channels. Scan or import channels first.')}</span></div>`}</div></section></div>`;
};
A['pic-f'] = el => { PM.filter = el.dataset.v; refresh(); };
CHG['pic-q'] = el => { PM.q = el.value; const p = el.selectionStart; refresh(); const i = $('#pic-q'); i.focus(); i.setSelectionRange(p, p); };
CHG['pic-size'] = el => { S.piconSize = Number(el.value); el.style.setProperty('--val', (S.piconSize - 44) / 66 * 100 + '%'); $('#pic-scroll')?.style.setProperty('--ps', S.piconSize + 'px'); save(); };
A['pic-set'] = async el => {
  const [f] = await pickFiles('image/png,image/jpeg,image/svg+xml,.png,.jpg,.jpeg,.svg'); if (!f) return;
  if (!/\.(png|svg|jpe?g)$/i.test(f.name)) { toast(t('Choose a PNG, JPEG or SVG file.'), 'bad'); return; }
  if (f.size > 1.5e6) { toast(t('That logo is over 1.5 MB. Use a smaller file.'), 'bad'); return; }
  const url = await readURL(f);
  if (!(await imageOk(url))) { toast(t('That file is not a picture that can be shown.'), 'bad'); return; }
  S.picons[el.dataset.v] = url; save(); refresh(); toast(t('Logo updated'), 'good');
};
A['pic-del'] = el => { delete S.picons[el.dataset.v]; save(); refresh(); toast(t('Logo removed')); };
A['pic-view'] = el => { const c = chById(el.dataset.v); openModal({ title: c.name, width: 420, body: `<div style="display:grid;place-items:center;padding:20px;--s:0px"><span style="--ps:110px" class="pic-cell">${picon(c)}</span></div>`, foot: `<button class="btn" data-act="modal-close">${t('Close')}</button>` }); };
A['pic-bulk'] = async () => {
  const files = await pickFiles('image/png,image/jpeg,image/svg+xml,.png,.jpg,.jpeg,.svg', true); if (!files.length) return;
  const map = new Map(S.channels.map(c => [norm(c.name), c.id])); let hit = 0;
  for (const f of files) { const id = map.get(norm(f.name)); if (id && f.size <= 1.5e6) { const url = await readURL(f); if (await imageOk(url)) { S.picons[id] = url; hit++; } } }
  save(); refresh(); toast(`${hit} ${t('of')} ${files.length} ${t('logos matched by file name')}`, hit ? 'good' : 'warn');
};
