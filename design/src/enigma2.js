/* ============================================================================
   Enigma2 receivers (OpenWebif): several boxes, their bouquets and channels watched in MouadDVB (with zapping),
   a full remote control, and the receiver itself (info, signal, power, message to the TV, its screenshot).
   Requests go through the Windows app (e2Api), which allows only OpenWebif paths and sends the login when set.
   The channel stream comes from the receiver's stream port (8001); the receiver tunes on its own tuner.
   ============================================================================ */
Object.assign(ICONS, {
  power: '<path d="M12 2v10"></path><path d="M18.4 6.6a9 9 0 1 1-12.77.04"></path>',
  chat: '<path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"></path>',
});
const e2Post = o => window.chrome?.webview?.postMessage(o);
const e2Engine = (cmd, data = {}) => e2Post({ to: 'engine', cmd, ...data });
const E2 = { info: null, infoFor: '', bouquets: [], services: [], loading: '', err: '', playing: null, pending: null, borrowed: false, current: null, signal: null, grab: '', tab: 'channels', q: '' };
const E2S = () => (S.e2 ||= { boxes: [], cur: '', bouquet: '' });

/* the boxes; an address set in the old Tuner source panel becomes the first box */
function e2Boxes() {
  const s = E2S();
  if (!s.boxes.length) {
    const old = S.settings?.tunerSource?.enigma2 || (typeof TS === 'function' ? TS().enigma2 : null);
    if (old && String(old.host || '').trim()) s.boxes.push({ id: uid('e2'), name: 'Enigma2', host: String(old.host).trim(), port: Number(old.webPort) || 80, stream: Number(old.streamPort) || 8001, https: false, user: '', pass: '' });
  }
  if (s.boxes.length && !s.boxes.some(b => b.id === s.cur)) s.cur = s.boxes[0].id;
  return s.boxes;
}
const e2Box = () => e2Boxes().find(b => b.id === E2S().cur) || null;

/* ---------- pure helpers (tested) ---------- */
/* the service ID is the 4th field of a DVB service reference (hex): 1:0:19:3EC:50DC:16E:A00000:0:0:0: -> 1004 */
function e2Sid(ref) { const p = String(ref || '').split(':'); const v = parseInt(p[3], 16); return Number.isFinite(v) ? v : 0; }
/* IPTV services in a bouquet (4097, 5001, 5002, 8193...) carry their own URL in the 11th field */
function e2StreamOf(ref) {
  const p = String(ref || '').split(':');
  if (p.length < 11 || p[0] === '1') return '';
  try { const u = decodeURIComponent(p[10]); return /^(https?|rtsp|rtmp|udp|rtp):\/\//i.test(u) ? u : ''; } catch (e) { return ''; }
}
const e2IsMarker = ref => /^1:64:/.test(String(ref || '')) || /^1:832:/.test(String(ref || ''));
/* stream address on the receiver; a login goes in the address and the app sends it as Basic authentication */
function e2StreamUrl(b, ref) {
  const auth = b.user ? `${encodeURIComponent(b.user)}:${encodeURIComponent(b.pass || '')}@` : '';
  return `http://${auth}${b.host}:${Number(b.stream) || 8001}/${String(ref).trim()}`;
}
function e2ParseBouquets(text) {
  try { const j = JSON.parse(text); return (j.bouquets || []).filter(x => Array.isArray(x) && x[0]).map(x => ({ ref: x[0], name: x[1] || x[0] })); } catch (e) { return []; }
}
function e2ParseServices(text) {
  try {
    const j = JSON.parse(text);
    return (j.services || []).filter(s => s && s.servicereference && !e2IsMarker(s.servicereference))
      .map(s => ({ ref: s.servicereference, name: s.servicename || s.servicereference, iptv: !!e2StreamOf(s.servicereference) }));
  } catch (e) { return []; }
}
/* Enigma2 key codes (KEY_* of the Linux input layer, what OpenWebif's remote control expects) */
const E2_KEYS = {
  power: 116, mute: 113, 1: 2, 2: 3, 3: 4, 4: 5, 5: 6, 6: 7, 7: 8, 8: 9, 9: 10, 0: 11, prev: 412, help: 138,
  volup: 115, voldown: 114, chup: 402, chdown: 403, menu: 139, exit: 174, info: 358, epg: 365,
  up: 103, down: 108, left: 105, right: 106, ok: 352, red: 398, green: 399, yellow: 400, blue: 401,
  tv: 377, radio: 385, audio: 392, subtitle: 370, text: 388, rewind: 168, play: 207, pause: 119, stop: 128, ff: 208, rec: 167, list: 393,
};

/* ---------- requests ---------- */
function e2Api(path, b = e2Box(), ms = 15000) {
  if (!NATIVE || !b) return Promise.resolve({ ok: false, error: NATIVE ? 'nobox' : 'native' });
  return hostAsk({ cmd: 'e2Api', host: b.host, port: Number(b.port) || 80, https: !!b.https, user: b.user || '', pass: b.pass || '', path }, ms);
}
const e2Err = r => (r.status === 401 ? t('The receiver asks for a login: enter its user name and password.') : r.error === 'timeout' ? t('The receiver did not answer. Check its address and that it is on.') : r.error || (r.status ? `HTTP ${r.status}` : t('No answer')));
async function e2Connect() {
  const b = e2Box(); if (!b) return;
  E2.loading = 'connect'; E2.err = ''; E2.bouquets = []; E2.services = []; E2.info = null; e2Render();
  const r = await e2Api('/api/about');
  if (!r.ok) { E2.loading = ''; E2.err = e2Err(r); e2Render(); return; }
  try { E2.info = JSON.parse(r.text).info || null; } catch (e) { E2.info = null; }
  E2.infoFor = b.id;
  const rb = await e2Api('/api/bouquets');
  E2.bouquets = rb.ok ? e2ParseBouquets(rb.text) : [];
  E2.loading = '';
  if (!E2.bouquets.length) E2.err = rb.ok ? t('The receiver has no bouquets.') : e2Err(rb);
  const s = E2S();
  if (!E2.bouquets.some(x => x.ref === s.bouquet)) s.bouquet = E2.bouquets[0]?.ref || '';
  save();
  if (s.bouquet) await e2LoadBouquet(s.bouquet); else e2Render();
  e2Status();
}
async function e2LoadBouquet(ref) {
  E2S().bouquet = ref; save();
  E2.loading = 'services'; E2.services = []; e2Render();
  const r = await e2Api(`/api/getservices?sRef=${encodeURIComponent(ref)}`);
  E2.loading = '';
  E2.services = r.ok ? e2ParseServices(r.text) : [];
  if (!r.ok) E2.err = e2Err(r);
  e2Render();
}
/* what the receiver itself shows now, and its signal */
async function e2Status() {
  const [c, s] = await Promise.all([e2Api('/api/getcurrent', undefined, 8000), e2Api('/api/signal', undefined, 8000)]);
  try { E2.current = c.ok ? JSON.parse(c.text) : null; } catch (e) { E2.current = null; }
  try { E2.signal = s.ok ? JSON.parse(s.text) : null; } catch (e) { E2.signal = null; }
  if (S.view === 'enigma2' && E2.tab === 'box') e2Render();
}
function e2Key(name) {
  const code = E2_KEYS[name]; if (!code) return;
  e2Api(`/api/remotecontrol?command=${code}`, undefined, 6000).then(r => { if (!r.ok) toast(e2Err(r), 'warn'); });
}

/* ---------- watching a receiver channel in MouadDVB ---------- */
function e2Watch(svc) {
  const b = e2Box(); if (!b || !svc) return;
  const url = e2StreamOf(svc.ref);
  E2.playing = { ref: svc.ref, name: svc.name, iptv: !!url };
  if (url) {                                                 /* an IPTV service of the bouquet: the player opens its URL */
    e2Post({ cmd: 'playStream', url, opts: playOpts(null) });
  } else {
    E2.pending = { sid: e2Sid(svc.ref), name: svc.name };
    E2.borrowed = true;                                      /* the engine reads the receiver now; a satellite channel reopens the card */
    Engine.lastTune = null;
    e2Engine('open', { source: 'enigma2', url: e2StreamUrl(b, svc.ref) });
  }
  e2Render();
}
function e2Zap(step) {
  const list = E2.services.filter(s => !e2IsMarker(s.ref));
  if (!list.length) return;
  const i = list.findIndex(s => s.ref === E2.playing?.ref);
  e2Watch(list[(i + step + list.length) % list.length]);
}
/* the engine opened the receiver stream: play the channel (its SID from the service reference) */
function e2OnOpened() {
  const p = E2.pending; if (!p) return false;
  E2.pending = null;
  e2Post({ cmd: 'play', sid: p.sid, name: p.name, provider: '', freqMHz: 0, pol: 'H', symbolRate: 0, satPosition: 0, number: 0, serviceType: 0, diseqcPort: 0, opts: playOpts(null) });
  return true;
}
const e2Stage = () => (S.view === 'enigma2' && E2.playing ? document.getElementById('e2-stage') : null);
function e2Theater(on) {
  E2.theater = on;
  document.documentElement.classList.toggle('ip-theater', on);
  if (NATIVE) e2Post({ cmd: 'fullscreen', on });
}

/* ---------- screen ---------- */
function e2Render() { if (S.view === 'enigma2') refresh(); }
SCREENS.enigma2 = () => {
  const boxes = e2Boxes(), b = e2Box();
  const head = pageHead('tv', 'Enigma2 receivers', 'Watch the channels of your Enigma2 receivers here, zap, and control the receiver with a full remote.',
    `<button class="btn primary" data-act="e2-add">${ic('plus')}${t('Add receiver')}</button>`);
  if (!NATIVE) return `<div class="page">${head}<div class="note">${ic('alert')}<div>${t('Enigma2 receivers work only in the Windows app.')}</div></div></div>`;
  if (!boxes.length) return `<div class="page">${head}<div class="empty">${ic('tv')}<b>${t('No receiver yet')}</b><span>${t('Add your receiver with its address on the network (for example 192.168.1.20).')}</span><button class="btn primary" data-act="e2-add">${ic('plus')}${t('Add receiver')}</button></div></div>`;
  if (E2.infoFor !== b.id && !E2.loading && !E2.err) setTimeout(e2Connect, 0);
  const tabs = [['channels', 'list', 'Channels'], ['remote', 'tune', 'Remote control'], ['box', 'info', 'Receiver']];
  const boxBar = `<div class="row" style="flex-wrap:wrap;gap:6px">${boxes.map(x => `<button class="btn sm ${x.id === b.id ? 'primary' : ''}" data-act="e2-pick-box" data-v="${x.id}">${ic('tv')}${esc(x.name || x.host)}</button>`).join('')}
    <span class="sp"></span><button class="btn sm" data-act="e2-edit" data-v="${b.id}">${ic('edit')}${t('Edit')}</button><button class="btn sm" data-act="e2-connect">${ic('refresh')}${t('Reconnect')}</button></div>`;
  const tabBar = `<div class="seg" role="tablist">${tabs.map(([k, i, l]) => `<button data-act="e2-tab" data-v="${k}" aria-pressed="${E2.tab === k}">${ic(i)}${t(l)}</button>`).join('')}</div>`;
  const body = E2.tab === 'remote' ? e2RemoteHTML() : E2.tab === 'box' ? e2BoxHTML(b) : e2ChannelsHTML();
  return `<div class="page">${head}<section class="card" style="padding:10px 12px;display:grid;gap:8px">${boxBar}
      ${E2.err ? `<div class="note bad">${ic('alert')}<div>${esc(E2.err)}</div></div>` : ''}${tabBar}</section>${body}</div>`;
};
function e2ChannelsHTML() {
  const s = E2S(), q = E2.q.trim().toLowerCase();
  const list = E2.services.filter(x => !q || x.name.toLowerCase().includes(q));
  const stage = `<section class="card e2-player"><div id="e2-stage" class="ip-stage" data-act="e2-stage">${E2.playing ? '' : `<div class="empty">${ic('tv')}<span>${t('Pick a channel to watch it here.')}</span></div>`}</div>
    <div class="row" style="padding:6px 8px;gap:6px"><b dir="auto" class="sp" style="min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(E2.playing?.name || '')}</b>
      <button class="icon-btn" data-act="e2-zap" data-v="-1" ${E2.playing ? '' : 'disabled'} data-tip="${t('Previous channel')}" aria-label="${t('Previous channel')}">${ic('up')}</button>
      <button class="icon-btn" data-act="e2-zap" data-v="1" ${E2.playing ? '' : 'disabled'} data-tip="${t('Next channel')}" aria-label="${t('Next channel')}">${ic('down')}</button>
      <button class="icon-btn" data-act="e2-zap-box" ${E2.playing && !E2.playing.iptv ? '' : 'disabled'} data-tip="${t('Show this channel on the receiver too')}" aria-label="${t('Show this channel on the receiver too')}">${ic('tv')}</button>
      <button class="icon-btn" data-act="e2-full" ${E2.playing ? '' : 'disabled'} data-tip="${t('Full screen')}" aria-label="${t('Full screen')}">${ic('expand')}</button></div></section>`;
  const rows = E2.loading === 'services' || E2.loading === 'connect'
    ? `<div class="empty"><div class="radar"></div><span>${t(E2.loading === 'connect' ? 'Connecting to the receiver…' : 'Loading channels…')}</span></div>`
    : list.length ? `<div class="scroll" style="display:grid;gap:2px;max-height:62vh">${list.slice(0, 3000).map(x => `<button type="button" class="row nw e2-ch ${E2.playing?.ref === x.ref ? 'on' : ''}" data-act="e2-watch" data-v="${esc(x.ref)}" style="min-height:34px;text-align:start">${ic(x.iptv ? 'globe' : 'tv')}<span class="sp" dir="auto" style="min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(x.name)}</span>${x.iptv ? `<span class="badge">IPTV</span>` : ''}</button>`).join('')}</div>`
      : `<div class="empty">${ic('list')}<span>${t('No channels in this bouquet.')}</span></div>`;
  return `<div class="panes" style="grid-template-columns:minmax(0,1fr) 360px;align-items:start">${stage}
    <section class="card pane" style="padding:10px;display:grid;gap:8px">
      ${E2.bouquets.length ? `<label class="field"><span>${t('Bouquet')}</span><select data-chg="e2-bouquet">${E2.bouquets.map(x => `<option value="${esc(x.ref)}" ${x.ref === s.bouquet ? 'selected' : ''}>${esc(x.name)}</option>`).join('')}</select></label>` : ''}
      <label class="field"><span>${t('Search')}</span><input id="e2-q" value="${esc(E2.q)}" data-chg="e2-q" autocomplete="off"></label>${rows}</section></div>`;
}
function e2RemoteHTML() {
  const k = (name, label, cls = '') => `<button class="btn e2-k ${cls}" data-act="e2-key" data-v="${name}" aria-label="${esc(label)}" data-tip="${esc(label)}">${label}</button>`;
  return `<section class="card e2-remote">
    <div class="e2-rrow">${k('power', '⏻', 'danger')}<span class="sp"></span>${k('mute', '🔇')}</div>
    <div class="e2-grid3">${[1, 2, 3, 4, 5, 6, 7, 8, 9].map(n => k(String(n), String(n))).join('')}${k('prev', '↺')}${k('0', '0')}${k('help', '?')}</div>
    <div class="e2-rrow">${k('volup', 'VOL +')}${k('chup', 'CH +')}</div><div class="e2-rrow">${k('voldown', 'VOL −')}${k('chdown', 'CH −')}</div>
    <div class="e2-rrow">${k('menu', 'MENU')}${k('info', 'INFO')}${k('epg', 'EPG')}${k('exit', 'EXIT')}</div>
    <div class="e2-dpad"><span></span>${k('up', '▲')}<span></span>${k('left', '◀')}${k('ok', 'OK', 'primary')}${k('right', '▶')}<span></span>${k('down', '▼')}<span></span></div>
    <div class="e2-rrow">${k('red', '', 'e2-red')}${k('green', '', 'e2-green')}${k('yellow', '', 'e2-yellow')}${k('blue', '', 'e2-blue')}</div>
    <div class="e2-rrow">${k('tv', 'TV')}${k('radio', 'RADIO')}${k('audio', 'AUDIO')}${k('subtitle', 'SUB')}${k('text', 'TXT')}${k('list', 'LIST')}</div>
    <div class="e2-rrow">${k('rewind', '⏪')}${k('play', '▶')}${k('pause', '⏸')}${k('stop', '⏹')}${k('ff', '⏩')}${k('rec', '⏺', 'danger')}</div>
    <p class="hint">${t('The keys act on the receiver itself, as its own remote does. Arrow keys, Enter and Escape on the keyboard work too while this tab is open.')}</p></section>`;
}
function e2BoxHTML(b) {
  const i = E2.info || {}, sg = E2.signal || {}, cur = E2.current?.info || {}, now = E2.current?.now || {};
  const tuners = Array.isArray(i.tuners) ? i.tuners.map(x => `${x.name || ''} ${x.type || ''}`.trim()).join(', ') : '';
  const hdd = Array.isArray(i.hdd) ? i.hdd.map(x => `${x.model || ''} ${x.free || ''}/${x.capacity || ''}`.trim()).join(', ') : '';
  const row = (l, v) => v ? `<dt>${t(l)}</dt><dd dir="auto">${esc(String(v))}</dd>` : '';
  return `<div class="panes" style="grid-template-columns:minmax(0,1fr) minmax(0,1fr);align-items:start">
    <section class="card pane" style="padding:12px;display:grid;gap:10px"><div class="card-head">${ic('info')}<h2>${t('Receiver')}</h2></div>
      <dl class="kv">${row('Name', i.friendlyname || b.name)}${row('Model', [i.brand, i.model].filter(Boolean).join(' '))}${row('Image', [i.imagedistro, i.imagever].filter(Boolean).join(' '))}
        ${row('Enigma2', i.enigmaver)}${row('Tuners', tuners)}${row('Hard disk', hdd)}${row('Address', `${b.host}:${b.port}`)}</dl>
      <div class="card-head">${ic('signal')}<h2>${t('On the receiver now')}</h2><span class="sp"></span><button class="btn sm" data-act="e2-status">${ic('refresh')}${t('Refresh')}</button></div>
      <dl class="kv">${row('Channel', cur.name)}${row('Programme', now.title)}${row('SNR', sg.snr_db || (sg.snr != null ? `${sg.snr}%` : ''))}${row('AGC', sg.agc != null ? `${sg.agc}%` : '')}${row('BER', sg.ber)}</dl></section>
    <section class="card pane" style="padding:12px;display:grid;gap:10px"><div class="card-head">${ic('power')}<h2>${t('Power')}</h2></div>
      <div class="row" style="flex-wrap:wrap;gap:6px">
        <button class="btn sm" data-act="e2-power" data-v="0">${t('Standby / wake')}</button><button class="btn sm" data-act="e2-power" data-v="3">${t('Restart the interface')}</button>
        <button class="btn sm" data-act="e2-power" data-v="2">${t('Reboot')}</button><button class="btn sm danger" data-act="e2-power" data-v="1">${t('Deep standby')}</button></div>
      <div class="card-head">${ic('chat')}<h2>${t('Message on the TV')}</h2></div>
      <div class="row" style="gap:6px"><label class="field sp" style="margin:0"><input id="e2-msg" dir="auto" maxlength="200" placeholder="${t('Text shown on the receiver screen')}" aria-label="${t('Message on the TV')}"></label><button class="btn sm primary" data-act="e2-msg">${t('Send')}</button></div>
      <div class="card-head">${ic('camera')}<h2>${t('Receiver screenshot')}</h2><span class="sp"></span><button class="btn sm" data-act="e2-grab">${ic('refresh')}${t('Take')}</button></div>
      ${E2.grab ? `<img src="${E2.grab}" alt="${t('Receiver screenshot')}" style="width:100%;border-radius:8px">` : `<p class="hint">${t('Shows what the receiver shows on its TV, picture and menus.')}</p>`}</section></div>`;
}

/* ---------- actions ---------- */
function e2Form(b) {
  return `<div class="grid2">${field('Name', 'e2name', b.name || '')}${field('Address', 'e2host', b.host || '', 'dir="ltr" placeholder="192.168.1.20"')}</div>
    <div class="grid2">${field('Web port', 'e2port', b.port || 80, 'dir="ltr" inputmode="numeric"')}${field('Stream port', 'e2stream', b.stream || 8001, 'dir="ltr" inputmode="numeric"')}</div>
    <div class="grid2">${field('User name', 'e2user', b.user || '', 'dir="ltr" placeholder="root"')}<label class="field"><span>${t('Password')}</span><input id="f-e2pass" type="password" value="${esc(b.pass || '')}" dir="ltr" autocomplete="off"></label></div>
    <label class="check"><input id="f-e2https" type="checkbox" ${b.https ? 'checked' : ''}>${t('The web interface uses HTTPS')}</label>
    <p class="hint">${t('Leave user name and password empty if the receiver does not ask for a login. They stay on this PC.')}</p>`;
}
function e2Save(id) {
  const v = n => document.getElementById('f-' + n)?.value?.trim() || '';
  const host = v('e2host').replace(/^https?:\/\//i, '').replace(/\/.*$/, '');
  if (!host) { toast(t('Enter the receiver address.'), 'warn'); return; }
  const s = E2S(), b = s.boxes.find(x => x.id === id) || { id: uid('e2') };
  Object.assign(b, { name: v('e2name') || host, host, port: Math.round(Number(v('e2port'))) || 80, stream: Math.round(Number(v('e2stream'))) || 8001, user: v('e2user'), pass: document.getElementById('f-e2pass')?.value || '', https: !!document.getElementById('f-e2https')?.checked });
  if (!s.boxes.includes(b)) s.boxes.push(b);
  s.cur = b.id; save(); closeModal();
  E2.infoFor = ''; E2.err = ''; e2Render();
}
A['e2-add'] = () => openModal({ title: t('Add receiver'), body: e2Form({}), foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="e2-save" data-v="">${t('Save')}</button>` });
A['e2-edit'] = el => {
  const b = E2S().boxes.find(x => x.id === el.dataset.v); if (!b) return;
  openModal({ title: b.name || b.host, body: e2Form(b), foot: `<button class="btn danger" data-act="e2-del" data-v="${b.id}">${t('Delete')}</button><span class="sp"></span><button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="e2-save" data-v="${b.id}">${t('Save')}</button>` });
};
A['e2-save'] = el => e2Save(el.dataset.v);
A['e2-del'] = el => { const s = E2S(); s.boxes = s.boxes.filter(x => x.id !== el.dataset.v); s.cur = s.boxes[0]?.id || ''; save(); closeModal(); E2.infoFor = ''; E2.err = ''; e2Render(); };
A['e2-pick-box'] = el => { E2S().cur = el.dataset.v; save(); E2.infoFor = ''; E2.err = ''; E2.grab = ''; e2Render(); };
A['e2-connect'] = () => { E2.err = ''; e2Connect(); };
A['e2-tab'] = el => { E2.tab = el.dataset.v; if (E2.tab === 'box') e2Status(); e2Render(); };
A['e2-watch'] = el => e2Watch(E2.services.find(s => s.ref === el.dataset.v));
A['e2-zap'] = el => e2Zap(Number(el.dataset.v) || 1);
A['e2-zap-box'] = () => { if (E2.playing) e2Api(`/api/zap?sRef=${encodeURIComponent(E2.playing.ref)}`).then(r => toast(r.ok ? t('The receiver shows this channel now.') : e2Err(r), r.ok ? 'good' : 'warn')); };
A['e2-full'] = () => e2Theater(!E2.theater);
A['e2-stage'] = () => {};
A['e2-key'] = el => e2Key(el.dataset.v);
A['e2-status'] = () => e2Status();
A['e2-power'] = el => {
  const v = el.dataset.v, label = { 0: 'Standby / wake', 1: 'Deep standby', 2: 'Reboot', 3: 'Restart the interface' }[v];
  const go2 = () => e2Api(`/api/powerstate?newstate=${v}`).then(r => toast(r.ok ? `${t(label)}: ${t('sent')}` : e2Err(r), r.ok ? 'good' : 'warn'));
  if (v === '0') go2(); else confirmBox({ title: t(label), msg: t('The receiver stops what it is doing. Continue?'), yes: t(label), onYes: go2 });
};
A['e2-msg'] = () => {
  const text = document.getElementById('e2-msg')?.value?.trim(); if (!text) return;
  e2Api(`/api/message?text=${encodeURIComponent(text)}&type=1&timeout=10`).then(r => toast(r.ok ? t('Message sent') : e2Err(r), r.ok ? 'good' : 'warn'));
};
A['e2-grab'] = async () => {
  toast(t('Taking the receiver screenshot…'));
  const r = await e2Api('/grab?format=jpg&r=1280', undefined, 25000);
  if (r.ok && r.dataUrl) { E2.grab = r.dataUrl; e2Render(); } else toast(e2Err(r), 'warn');
};
CHG['e2-bouquet'] = el => e2LoadBouquet(el.value);
let e2qT = 0;
CHG['e2-q'] = el => { E2.q = el.value; clearTimeout(e2qT); e2qT = setTimeout(() => { e2Render(); const i = document.getElementById('e2-q'); if (i) { i.focus(); i.setSelectionRange(i.value.length, i.value.length); } }, 150); };

/* keyboard: zapping while watching, and the remote's arrows/OK/EXIT in the Remote tab */
document.addEventListener('keydown', e => {
  if (S.view !== 'enigma2' || modals.length || e.target.matches?.('input,select,textarea')) return;
  if (e.key === 'Escape' && E2.theater) { e2Theater(false); return; }
  if (E2.tab === 'remote') {
    const map = { ArrowUp: 'up', ArrowDown: 'down', ArrowLeft: 'left', ArrowRight: 'right', Enter: 'ok', Escape: 'exit', Backspace: 'exit', PageUp: 'chup', PageDown: 'chdown' };
    const k = map[e.key] || (/^[0-9]$/.test(e.key) ? e.key : '');
    if (k) { e.preventDefault(); e2Key(k); }
    return;
  }
  if (E2.playing && (e.key === 'ArrowUp' || e.key === 'ArrowDown' || e.key === 'PageUp' || e.key === 'PageDown')) { e.preventDefault(); e2Zap(e.key === 'ArrowUp' || e.key === 'PageUp' ? -1 : 1); }
  if (E2.playing && (e.key === 'f' || e.key === 'F')) e2Theater(!E2.theater);
});
document.addEventListener('dblclick', e => { if (S.view === 'enigma2' && e.target.closest?.('#e2-stage') && E2.playing) e2Theater(!E2.theater); });

if (NATIVE) window.chrome.webview.addEventListener('message', e => {
  const m = e.data;
  if (m?.evt === 'e2Reply' && m.id && HostReq.has(m.id)) { HostReq.get(m.id)(m); HostReq.delete(m.id); }
  if (m?.evt === 'streamError' && E2.playing?.iptv) toast(t('The player could not open this stream.'), 'bad');
});

SIDE.splice(SIDE.findIndex(x => x[0] === 'recordings'), 0, ['enigma2', 'tv', 'Enigma2 receivers']);
VIEWS.push('enigma2');

if (typeof module !== 'undefined') module.exports = { e2Sid, e2StreamOf, e2StreamUrl, e2ParseBouquets, e2ParseServices, e2IsMarker, E2_KEYS };
