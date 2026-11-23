/* ============================================================================
   Enigma2 receivers (OpenWebif): several boxes, their bouquets and channels watched in YOURINADVB (with zapping),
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
const E2 = { info: null, infoFor: '', bouquets: [], services: [], loading: '', err: '', playing: null, pending: null, borrowed: false, current: null, signal: null, grab: '', tab: 'channels', q: '',
  src: 'fav', stype: 'tv', stack: [], epg: {}, settings: null, setQ: '', timers: null, movies: null };
/* The receiver's own lists, as its channel list shows them: favourites (bouquets), all channels, by satellite, by provider */
const E2_FILTER = { tv: '(type == 1) || (type == 17) || (type == 22) || (type == 25) || (type == 31) || (type == 134) || (type == 195)', radio: '(type == 2) || (type == 10)' };
function e2RootRef(src, stype) {
  const f = E2_FILTER[stype] || E2_FILTER.tv, head = `1:7:${stype === 'radio' ? 2 : 1}:0:0:0:0:0:0:0:`;
  return src === 'sat' ? `${head}${f} FROM SATELLITES ORDER BY satellitePosition` : src === 'prov' ? `${head}${f} FROM PROVIDERS ORDER BY name` : `${head}${f} ORDER BY name`;
}
/* OpenWebif gives "<n/a>" as the name of a satellite or provider folder: the name is then read from the reference
   ("... satellitePosition == 3300" = 30.0°W, "... provider_name == \"Abertis\"", "... userbouquet.x.tv"). */
function e2Name(name, ref) {
  const n = String(name || '').trim();
  if (n && n !== '<n/a>' && n !== 'n/a') return n;
  const r = String(ref || '');
  let m = /satellitePosition\s*==\s*(-?\d+)/.exec(r);
  if (m) {
    let p = Number(m[1]);
    if (p > 1800) p -= 3600;
    const tail = /FROM PROVIDERS/i.test(r) ? ' – Providers' : / New/i.test(r) && /flags/i.test(r) ? ' – New' : '';
    return `${(Math.abs(p) / 10).toFixed(1)}°${p < 0 ? 'W' : 'E'}${tail}`;
  }
  m = /provider_name\s*==\s*"([^"]+)"/.exec(r);
  if (m) return m[1];
  m = /"(?:userbouquet|subbouquet)\.([^".]+)\.(?:tv|radio)"/.exec(r);
  if (m) return m[1];
  return n || r;
}
/* a list entry that opens another list (a satellite, a provider): flag "is directory" in the 2nd field */
function e2IsDir(ref) { const p = String(ref || '').split(':'); return p.length > 2 && p[0] === '1' && (parseInt(p[1], 10) & 1) === 1; }
const E2S = () => (S.e2 ||= { boxes: [], cur: '', bouquet: '' });

/* the boxes; an address set in the old Tuner source panel becomes the first box */
function e2Boxes() {
  const s = E2S();
  if (!s.boxes.length) {
    const old = S.tunerSource?.enigma2 || S.settings?.tunerSource?.enigma2 || null;   /* the receiver entered in Settings › Tuner source */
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
      .map(s => ({ ref: s.servicereference, name: e2Name(s.servicename, s.servicereference), iptv: !!e2StreamOf(s.servicereference), dir: e2IsDir(s.servicereference) }));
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
function e2Api(path, b = e2Box(), ms = 20000) {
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
  /* some images report the box only through /api/deviceinfo */
  if (!E2.info || !E2.info.model) {
    const d = await e2Api('/api/deviceinfo', b, 15000);
    try { const j = JSON.parse(d.text || '{}'); const di = j.info || j; if (d.ok && di && (di.model || di.brand)) E2.info = { ...(E2.info || {}), ...di }; } catch (e) { /* keep what /api/about gave */ }
  }
  E2.infoFor = b.id;
  E2.settings = null; E2.timers = null; E2.movies = null;
  E2.loading = '';
  await e2LoadList();
  e2Status();
}
/* the list chosen above the channels: favourites (bouquets), all channels, satellites or providers, TV or radio */
async function e2LoadList() {
  E2.stack = []; E2.err = '';
  if (E2.src !== 'fav') { await e2LoadServices(e2RootRef(E2.src, E2.stype)); return; }
  E2.loading = 'services'; E2.services = []; e2Render();
  const rb = await e2Api(`/api/bouquets?stype=${E2.stype}`);
  E2.bouquets = rb.ok ? e2ParseBouquets(rb.text) : [];
  E2.loading = '';
  if (!E2.bouquets.length) { E2.err = rb.ok ? t('The receiver has no bouquets.') : e2Err(rb); e2Render(); return; }
  const s = E2S();
  if (!E2.bouquets.some(x => x.ref === s.bouquet)) s.bouquet = E2.bouquets[0]?.ref || '';
  save();
  if (s.bouquet) await e2LoadBouquet(s.bouquet); else e2Render();
}
async function e2LoadServices(ref) {
  E2.loading = 'services'; E2.services = []; E2.epg = {}; e2Render();
  const r = await e2Api(`/api/getservices?sRef=${encodeURIComponent(ref)}`, undefined, 45000);
  E2.loading = '';
  E2.services = r.ok ? e2ParseServices(r.text) : [];
  /* some images give the satellite list only through /api/getsatellites (and that one carries the names) */
  if (!E2.stack.length && E2.src === 'sat' && (!E2.services.length || E2.services.every(x => /^-?\d+\.\d°[EW]/.test(x.name)))) {
    const rs = await e2Api(`/api/getsatellites?stype=${E2.stype}`, undefined, 30000);
    if (rs.ok) { E2.services = e2ParseSatellites(rs.text); if (E2.services.length) { E2.err = ''; e2Render(); return; } }
  }
  if (!r.ok) E2.err = e2Err(r);
  e2Render();
  if (r.ok && E2.services.some(x => !x.dir)) e2LoadEpgNow(ref);
}
/* what is on now on every channel of the list (one request for the whole bouquet) */
async function e2LoadEpgNow(ref) {
  const r = await e2Api(`/api/epgnow?bRef=${encodeURIComponent(ref)}`, undefined, 20000);
  if (!r.ok) return;
  try {
    const map = {};
    for (const ev of JSON.parse(r.text).events || []) if (ev && ev.sref && ev.title) map[ev.sref] = ev.title;
    E2.epg = map;
    if (S.view === 'enigma2' && E2.tab === 'channels') e2Render();
  } catch (e) { /* the receiver has no guide for this list */ }
}
/* /api/getsatellites: { satellites: [ { service, name } ] } - every satellite opens its own channel list */
function e2ParseSatellites(text) {
  try {
    const j = typeof text === 'string' ? JSON.parse(text) : text;
    return (j.satellites || []).filter(x => x && x.service).map(x => ({ ref: x.service, name: e2Name(x.name, x.service), iptv: false, dir: true }));
  } catch (e) { return []; }
}
function e2OpenDir(svc) { E2.stack.push({ ref: svc.ref, name: svc.name }); e2LoadServices(svc.ref); }
function e2Back() {
  E2.stack.pop();
  const top = E2.stack[E2.stack.length - 1];
  if (top) e2LoadServices(top.ref); else if (E2.src === 'fav') e2LoadBouquet(E2S().bouquet); else e2LoadServices(e2RootRef(E2.src, E2.stype));
}
async function e2LoadBouquet(ref) {
  E2S().bouquet = ref; save();
  E2.stack = [];
  await e2LoadServices(ref);
}
/* the receiver's settings (read from it as they are), its timers and its recordings */
async function e2LoadSettings() {
  E2.settings = 'loading'; e2Render();
  const r = await e2Api('/api/settings', undefined, 20000);
  let list = [];
  try { const j = JSON.parse(r.text || '{}'); list = (j.settings || []).filter(x => Array.isArray(x) && x[0]).map(x => [String(x[0]), String(x[1] ?? '')]); } catch (e) { list = []; }
  E2.settings = r.ok ? list : { error: e2Err(r) };
  e2Render();
}
async function e2LoadTimers() {
  E2.timers = 'loading'; e2Render();
  const r = await e2Api('/api/timerlist', undefined, 20000);
  let list = [];
  try { list = JSON.parse(r.text || '{}').timers || []; } catch (e) { list = []; }
  E2.timers = r.ok ? list : { error: e2Err(r) };
  e2Render();
}
async function e2LoadMovies() {
  E2.movies = 'loading'; e2Render();
  const r = await e2Api('/api/movielist', undefined, 30000);
  let list = [];
  try { list = JSON.parse(r.text || '{}').movies || []; } catch (e) { list = []; }
  E2.movies = r.ok ? list : { error: e2Err(r) };
  e2Render();
}
/* a recording on the receiver's disk, played over its web interface */
function e2MovieUrl(b, file) {
  const auth = b.user ? `${encodeURIComponent(b.user)}:${encodeURIComponent(b.pass || '')}@` : '';
  return `${b.https ? 'https' : 'http'}://${auth}${b.host}:${Number(b.port) || 80}/file?file=${encodeURIComponent(file)}`;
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
  e2Api(`/api/remotecontrol?command=${code}`, undefined, 6000).then(r => { if (!r.ok) toast(e2Err(r), 'warn'); else { clearTimeout(e2LiveT); e2LiveT = setTimeout(e2LiveTick, 450); } });
}
/* The receiver's own screen (its skin, menus and picture) next to the remote, refreshed while the tab is open,
   so the receiver is fully controlled from here. */
let e2LiveT = 0, e2LiveBusy = false;
function e2LiveTick() {
  clearTimeout(e2LiveT);
  if (S.view !== 'enigma2' || (E2.tab !== 'remote' && E2.tab !== 'box') || E2.live === false || !e2Box() || document.hidden) return;
  if (e2LiveBusy) return;
  e2LiveBusy = true;
  e2Api('/grab?format=jpg&r=720&mode=all', undefined, 10000).then(r => {
    e2LiveBusy = false;
    if (r.ok && r.dataUrl) {
      E2.liveImg = r.dataUrl;
      const im = document.getElementById('e2-live'); if (im) { im.src = r.dataUrl; im.hidden = false; }
      const w = document.getElementById('e2-live-wait'); if (w) w.remove();
    } else { const w = document.getElementById('e2-live-wait'); if (w) w.textContent = e2Err(r); }
    e2LiveT = setTimeout(e2LiveTick, 1500);
  });
}

/* ---------- watching a receiver channel in YOURINADVB ---------- */
function e2Watch(svc) {
  const b = e2Box(); if (!b || !svc) return;
  const url = e2StreamOf(svc.ref);
  E2.playing = { ref: svc.ref, name: svc.name, iptv: !!url };
  E2.tab = 'channels';                                        /* the picture is shown on the Channels tab */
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
  /* a receiver stream arrives in bursts over the network: a larger buffer keeps the picture smooth */
  const o = playOpts(null);
  e2Post({ cmd: 'play', sid: p.sid, name: p.name, provider: '', freqMHz: 0, pol: 'H', symbolRate: 0, satPosition: 0, number: 0, serviceType: 0, diseqcPort: 0, opts: { ...o, buffer: Math.max(Number(o.buffer) || 0, 1500) } });
  return true;
}
/* what the receiver stream is doing, under the picture: receiving, waiting, or the error in words */
function e2FlowText() {
  if (!E2.playing || E2.playing.iptv) return '';
  const live = typeof Engine !== 'undefined' && Engine.opened && Engine.caps?.sourceKind === 'enigma2';
  const net = live ? Engine.signal?.net : null;
  if (!net) return `${ic('clock')} ${t('Connecting to the receiver stream…')}`;
  if (net.idleMs != null && net.idleMs < 2500 && net.bytes > 0) {
    const kb = Engine.signal?.bitrateKbps;
    return `${ic('circle')} ${t('Receiving')}${kb ? ` · ${(kb / 1000).toFixed(1)} Mb/s` : ''}`;
  }
  const why = net.lastError ? ` — ${esc(net.lastError)}` : '';
  return `${ic('alert')} ${t('No picture data from the receiver yet')}${why}. ${t('Check the stream port (8001), the streaming login (Edit the receiver) and that the receiver has a free tuner for this channel.')}`;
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
  const tabs = [['channels', 'list', 'Channels'], ['remote', 'tune', 'Remote control'], ['box', 'info', 'Receiver'], ['settings', 'gear', 'Settings'], ['timers', 'clock', 'Timers'], ['movies', 'film', 'Recordings']];
  const boxBar = `<div class="row" style="flex-wrap:wrap;gap:6px">${boxes.map(x => `<button class="btn sm ${x.id === b.id ? 'primary' : ''}" data-act="e2-pick-box" data-v="${x.id}">${ic('tv')}${esc(x.name || x.host)}</button>`).join('')}
    <span class="sp"></span><button class="btn sm" data-act="e2-edit" data-v="${b.id}">${ic('edit')}${t('Edit')}</button><button class="btn sm" data-act="e2-connect">${ic('refresh')}${t('Reconnect')}</button></div>`;
  const tabBar = `<div class="seg" role="tablist">${tabs.map(([k, i, l]) => `<button data-act="e2-tab" data-v="${k}" aria-pressed="${E2.tab === k}">${ic(i)}${t(l)}</button>`).join('')}</div>`;
  const body = E2.tab === 'remote' ? e2RemoteHTML() : E2.tab === 'box' ? e2BoxHTML(b) : E2.tab === 'settings' ? e2SettingsHTML() : E2.tab === 'timers' ? e2TimersHTML() : E2.tab === 'movies' ? e2MoviesHTML() : e2ChannelsHTML();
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
      <button class="icon-btn" data-act="e2-full" ${E2.playing ? '' : 'disabled'} data-tip="${t('Full screen')}" aria-label="${t('Full screen')}">${ic('expand')}</button>
      <button class="btn sm danger" data-act="e2-stop" ${E2.playing || E2.borrowed ? '' : 'disabled'} data-tip="${t('Stop Enigma2 and go back to the satellite card')}">${ic('stop')}${t('Stop · back to card')}</button></div>
    <div id="e2-flow" class="hint" style="padding:0 8px 8px" dir="auto">${e2FlowText()}</div></section>`;
  const nowOf = x => E2.epg[x.ref] || E2.epg[x.ref.replace(/:$/, '')] || '';
  const rows = E2.loading === 'services' || E2.loading === 'connect'
    ? `<div class="empty"><div class="radar"></div><span>${t(E2.loading === 'connect' ? 'Connecting to the receiver…' : 'Loading channels…')}</span></div>`
    : list.length ? `<div class="scroll" style="display:grid;gap:2px;max-height:58vh">${list.slice(0, 6000).map(x => x.dir
        ? `<button type="button" class="row nw e2-ch" data-act="e2-open" data-v="${esc(x.ref)}" style="min-height:34px;text-align:start">${ic(E2.src === 'sat' ? 'sat' : 'folder')}<span class="sp" dir="auto" style="min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(x.name)}</span>${ic('chev')}</button>`
        : `<button type="button" class="row nw e2-ch ${E2.playing?.ref === x.ref ? 'on' : ''}" data-act="e2-watch" data-v="${esc(x.ref)}" style="min-height:34px;text-align:start">${ic(x.iptv ? 'globe' : E2.stype === 'radio' ? 'radio' : 'tv')}<span class="sp" style="min-width:0;display:grid"><span dir="auto" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(x.name)}</span>${nowOf(x) ? `<small class="muted" dir="auto" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(nowOf(x))}</small>` : ''}</span>${x.iptv ? `<span class="badge">IPTV</span>` : ''}</button>`).join('')}</div>`
      : `<div class="empty">${ic('list')}<span>${t('No channels in this list.')}</span></div>`;
  const srcs = [['fav', 'star', 'Favourites'], ['all', 'list', 'All channels'], ['sat', 'sat', 'Satellites'], ['prov', 'tag', 'Providers']];
  const srcBar = `<div class="seg" style="flex-wrap:wrap">${srcs.map(([k, i, l]) => `<button data-act="e2-src" data-v="${k}" aria-pressed="${E2.src === k}">${ic(i)}${t(l)}</button>`).join('')}</div>
    <div class="row" style="gap:6px"><div class="seg">${[['tv', 'tv', 'TV'], ['radio', 'radio', 'Radio']].map(([k, i, l]) => `<button data-act="e2-stype" data-v="${k}" aria-pressed="${E2.stype === k}">${ic(i)}${t(l)}</button>`).join('')}</div>
      <span class="sp"></span>${E2.stack.length ? `<button class="btn sm" data-act="e2-back">${ic('undo')}${t('Back')}</button>` : ''}</div>
    ${E2.stack.length ? `<div class="hint" dir="auto">${E2.stack.map(x => esc(x.name)).join(' › ')}</div>` : ''}`;
  return `<div class="panes" style="grid-template-columns:minmax(0,1fr) 360px;align-items:start">${stage}
    <section class="card pane" style="padding:10px;display:grid;gap:8px">
      ${srcBar}
      ${E2.src === 'fav' && E2.bouquets.length && !E2.stack.length ? `<label class="field"><span>${t('Bouquet')}</span><select data-chg="e2-bouquet">${E2.bouquets.map(x => `<option value="${esc(x.ref)}" ${x.ref === s.bouquet ? 'selected' : ''}>${esc(x.name)}</option>`).join('')}</select></label>` : ''}
      <label class="field"><span>${t('Search')}</span><input id="e2-q" value="${esc(E2.q)}" data-chg="e2-q" autocomplete="off"></label>${rows}</section></div>`;
}
function e2RemoteHTML() {
  const k = (name, label, cls = '') => `<button class="btn e2-k ${cls}" data-act="e2-key" data-v="${name}" aria-label="${esc(label)}" data-tip="${esc(label)}">${label}</button>`;
  if (E2.live !== false) setTimeout(e2LiveTick, 60);
  const screen = `<section class="card e2-screen"><div class="row" style="padding:8px 10px;gap:8px"><b class="sp">${t('Receiver screen')}</b>
      <label class="row" style="gap:6px"><input type="checkbox" data-chg="e2-live" ${E2.live !== false ? 'checked' : ''}>${t('Live')}</label></div>
    <div class="e2-screen-img">${E2.live !== false ? `<img id="e2-live" alt="${t('Receiver screen')}" ${E2.liveImg ? `src="${E2.liveImg}"` : 'hidden'}>${E2.liveImg ? '' : `<span id="e2-live-wait" class="muted">${t('Loading…')}</span>`}` : `<span class="muted">${t('Live screen is off.')}</span>`}</div>
    <p class="hint" style="padding:0 10px 10px">${t('What the receiver shows on its TV: its skin, menus and settings. Use the remote to move through them.')}</p></section>`;
  return `<div class="e2-remote-wrap">${screen}<section class="card e2-remote">
    <div class="e2-rrow">${k('power', '⏻', 'danger')}<span class="sp"></span>${k('mute', '🔇')}</div>
    <div class="e2-grid3">${[1, 2, 3, 4, 5, 6, 7, 8, 9].map(n => k(String(n), String(n))).join('')}${k('prev', '↺')}${k('0', '0')}${k('help', '?')}</div>
    <div class="e2-rrow">${k('volup', 'VOL +')}${k('chup', 'CH +')}</div><div class="e2-rrow">${k('voldown', 'VOL −')}${k('chdown', 'CH −')}</div>
    <div class="e2-rrow">${k('menu', 'MENU')}${k('info', 'INFO')}${k('epg', 'EPG')}${k('exit', 'EXIT')}</div>
    <div class="e2-dpad"><span></span>${k('up', '▲')}<span></span>${k('left', '◀')}${k('ok', 'OK', 'primary')}${k('right', '▶')}<span></span>${k('down', '▼')}<span></span></div>
    <div class="e2-rrow">${k('red', '', 'e2-red')}${k('green', '', 'e2-green')}${k('yellow', '', 'e2-yellow')}${k('blue', '', 'e2-blue')}</div>
    <div class="e2-rrow">${k('tv', 'TV')}${k('radio', 'RADIO')}${k('audio', 'AUDIO')}${k('subtitle', 'SUB')}${k('text', 'TXT')}${k('list', 'LIST')}</div>
    <div class="e2-rrow">${k('rewind', '⏪')}${k('play', '▶')}${k('pause', '⏸')}${k('stop', '⏹')}${k('ff', '⏩')}${k('rec', '⏺', 'danger')}</div>
    <p class="hint">${t('The keys act on the receiver itself, as its own remote does. Arrow keys, Enter and Escape on the keyboard work too while this tab is open.')}</p></section></div>`;
}
function e2BoxHTML(b) {
  const i = E2.info || {}, sg = E2.signal || {}, cur = E2.current?.info || {}, now = E2.current?.now || {};
  const tuners = Array.isArray(i.tuners) ? i.tuners.map(x => `${x.name || ''} ${x.type || ''}`.trim()).join(', ') : '';
  const hdd = Array.isArray(i.hdd) ? i.hdd.map(x => `${x.model || ''} ${x.free || ''}/${x.capacity || ''}`.trim()).join(', ') : '';
  const row = (l, v) => v ? `<dt>${t(l)}</dt><dd dir="auto">${esc(String(v))}</dd>` : '';
  const ifaces = Array.isArray(i.ifaces) ? i.ifaces.map(x => [x.name, x.ip, x.mac].filter(Boolean).join(' ')).join(', ') : '';
  /* every other plain value the receiver reports, so nothing it tells is hidden */
  const shown = new Set(['friendlyname', 'brand', 'model', 'imagedistro', 'imagever', 'enigmaver', 'kernelver', 'chipset', 'mem1', 'mem2', 'uptime', 'webifver', 'driverdate', 'tuners', 'hdd', 'ifaces']);
  const extra = Object.entries(i).filter(([k, v]) => !shown.has(k) && v != null && v !== '' && (typeof v !== 'object')).map(([k, v]) => [k, String(v)]);
  const st = E2.statusinfo || {};
  if (E2.statusFor !== b.id) { E2.statusFor = b.id; setTimeout(e2StatusInfo, 0); }
  if (E2.live !== false) setTimeout(e2LiveTick, 60);
  /* the receiver as it is now: its own screen live, standby or on, what it shows and records */
  const live = `<section class="card e2-screen" style="grid-column:1/-1"><div class="row" style="padding:8px 10px;gap:8px"><b class="sp">${t('Receiver screen')}</b>
      ${st.inStandby != null ? `<span class="badge ${String(st.inStandby) === 'true' ? '' : 'good'}">${t(String(st.inStandby) === 'true' ? 'Standby' : 'On')}</span>` : ''}${String(st.isRecording) === 'true' ? `<span class="badge">${t('Recording')}</span>` : ''}
      <label class="row" style="gap:6px"><input type="checkbox" data-chg="e2-live" ${E2.live !== false ? 'checked' : ''}>${t('Live')}</label></div>
    <div class="e2-screen-img">${E2.live !== false ? `<img id="e2-live" alt="${t('Receiver screen')}" ${E2.liveImg ? `src="${E2.liveImg}"` : 'hidden'}>${E2.liveImg ? '' : `<span id="e2-live-wait" class="muted">${t('Loading…')}</span>`}` : `<span class="muted">${t('Live screen is off.')}</span>`}</div></section>`;
  return `<div class="panes" style="grid-template-columns:minmax(0,1fr) minmax(0,1fr);align-items:start">${live}
    <section class="card pane" style="padding:12px;display:grid;gap:10px"><div class="card-head">${ic('info')}<h2>${t('Receiver')}</h2></div>
      <dl class="kv">${row('Name', i.friendlyname || b.name)}${row('Model', [i.brand, i.model].filter(Boolean).join(' '))}${row('Image', [i.imagedistro, i.imagever].filter(Boolean).join(' '))}
        ${row('Enigma2', i.enigmaver)}${row('Kernel', i.kernelver)}${row('Chipset', i.chipset)}${row('Memory', [i.mem1, i.mem2].filter(Boolean).join(' / '))}${row('Uptime', i.uptime)}
        ${row('Web interface', i.webifver)}${row('Driver date', i.driverdate)}${row('Tuners', tuners)}${row('Hard disk', hdd)}${row('Network', ifaces)}${row('Address', `${b.host}:${b.port}`)}</dl>
      ${extra.length ? `<details><summary>${t('All details')} (${extra.length})</summary><dl class="kv">${extra.map(([k, v]) => `<dt class="ltr">${esc(k)}</dt><dd dir="auto">${esc(v)}</dd>`).join('')}</dl></details>` : ''}
      <div class="card-head">${ic('signal')}<h2>${t('On the receiver now')}</h2><span class="sp"></span><button class="btn sm" data-act="e2-status">${ic('refresh')}${t('Refresh')}</button></div>
      <dl class="kv">${row('Channel', cur.name || st.currservice_station || st.currservice_name)}${row('Now', st.currservice_name && st.currservice_station ? st.currservice_name : '')}${row('Programme', now.title)}${row('SNR', sg.snr_db || (sg.snr != null ? `${sg.snr}%` : ''))}${row('AGC', sg.agc != null ? `${sg.agc}%` : '')}${row('BER', sg.ber)}</dl></section>
    <section class="card pane" style="padding:12px;display:grid;gap:10px"><div class="card-head">${ic('power')}<h2>${t('Power')}</h2></div>
      <div class="row" style="flex-wrap:wrap;gap:6px">
        <button class="btn sm" data-act="e2-power" data-v="0">${t('Standby / wake')}</button><button class="btn sm" data-act="e2-power" data-v="3">${t('Restart the interface')}</button>
        <button class="btn sm" data-act="e2-power" data-v="2">${t('Reboot')}</button><button class="btn sm danger" data-act="e2-power" data-v="1">${t('Deep standby')}</button></div>
      <div class="card-head">${ic('chat')}<h2>${t('Message on the TV')}</h2></div>
      <div class="row" style="gap:6px"><label class="field sp" style="margin:0"><input id="e2-msg" dir="auto" maxlength="200" placeholder="${t('Text shown on the receiver screen')}" aria-label="${t('Message on the TV')}"></label><button class="btn sm primary" data-act="e2-msg">${t('Send')}</button></div>
      <div class="card-head">${ic('vol')}<h2>${t('Volume')}</h2><span class="sp"></span>${st.volume != null ? `<span class="muted ltr">${esc(String(st.volume))}${st.muted ? ' 🔇' : ''}</span>` : ''}</div>
      <div class="row" style="gap:6px"><button class="btn sm" data-act="e2-vol" data-v="down">${ic('min')}</button><button class="btn sm" data-act="e2-vol" data-v="up">${ic('plus')}</button><button class="btn sm" data-act="e2-vol" data-v="mute">${ic('mute')}${t('Mute')}</button></div></section></div>`;
}

function e2Waiting(v, load, emptyText) {
  if (v == null) { setTimeout(load, 0); return `<section class="card"><div class="empty"><div class="radar"></div><span>${t('Loading…')}</span></div></section>`; }
  if (v === 'loading') return `<section class="card"><div class="empty"><div class="radar"></div><span>${t('Loading…')}</span></div></section>`;
  if (v.error) return `<section class="card"><div class="note bad">${ic('alert')}<div>${esc(v.error)}</div></div></section>`;
  if (!v.length) return `<section class="card"><div class="empty">${ic('list')}<span>${t(emptyText)}</span></div></section>`;
  return '';
}
function e2SettingsHTML() {
  const w = e2Waiting(E2.settings, e2LoadSettings, 'The receiver reported no settings.');
  if (w) return w;
  const q = E2.setQ.trim().toLowerCase();
  const list = E2.settings.filter(([k, v]) => !q || k.toLowerCase().includes(q) || v.toLowerCase().includes(q));
  return `<section class="card" style="padding:12px;display:grid;gap:10px">
    <div class="row" style="gap:8px"><label class="search sp">${ic('search')}<input id="e2-setq" type="search" value="${esc(E2.setQ)}" data-chg="e2-setq" placeholder="${t('Search settings...')}" aria-label="${t('Search settings...')}"></label>
      <span class="muted">${list.length} / ${E2.settings.length}</span><button class="btn sm" data-act="e2-settings-reload">${ic('refresh')}${t('Refresh')}</button></div>
    <p class="hint">${t('All settings of the receiver, as it reports them. Change them on the receiver with the Remote control tab (MENU).')}</p>
    <div class="scroll" style="max-height:62vh"><table class="tbl"><tbody>${list.slice(0, 4000).map(([k, v]) => `<tr><td class="ltr mono" style="word-break:break-all">${esc(k)}</td><td dir="auto" style="word-break:break-word">${esc(v)}</td></tr>`).join('')}</tbody></table></div></section>`;
}
const e2Time = sec => { const n = Number(sec); return n ? new Date(n * 1000).toLocaleString(locale(), { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' }) : ''; };
function e2TimersHTML() {
  const w = e2Waiting(E2.timers, e2LoadTimers, 'No timers on the receiver.');
  if (w) return w;
  return `<section class="card" style="padding:12px;display:grid;gap:8px">
    <div class="row"><b class="sp">${t('Timers')} (${E2.timers.length})</b><button class="btn sm" data-act="e2-timers-reload">${ic('refresh')}${t('Refresh')}</button></div>
    <div class="scroll" style="display:grid;gap:4px;max-height:64vh">${E2.timers.map((x, i) => `<div class="row nw" style="gap:8px;padding:6px 8px;border-radius:8px;background:var(--surface-2)">
      ${ic(x.disabled ? 'eyeoff' : 'clock')}<span class="sp" style="min-width:0;display:grid"><b dir="auto" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(x.name || '')}</b>
      <small class="muted" dir="auto">${esc(x.servicename || '')} · ${esc(e2Time(x.begin))} – ${esc(e2Time(x.end).split(' ').pop())}</small></span>
      <button class="icon-btn" data-act="e2-timer-del" data-v="${i}" data-tip="${t('Delete')}" aria-label="${t('Delete')}">${ic('trash')}</button></div>`).join('')}</div></section>`;
}
function e2MoviesHTML() {
  const w = e2Waiting(E2.movies, e2LoadMovies, 'No recordings on the receiver.');
  if (w) return w;
  return `<section class="card" style="padding:12px;display:grid;gap:8px">
    <div class="row"><b class="sp">${t('Recordings')} (${E2.movies.length})</b><button class="btn sm" data-act="e2-movies-reload">${ic('refresh')}${t('Refresh')}</button></div>
    <div class="scroll" style="display:grid;gap:4px;max-height:64vh">${E2.movies.map((x, i) => `<div class="row nw" style="gap:8px;padding:6px 8px;border-radius:8px;background:var(--surface-2)">
      ${ic('film')}<span class="sp" style="min-width:0;display:grid"><b dir="auto" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(x.eventname || x.filename || '')}</b>
      <small class="muted" dir="auto">${esc([x.servicename, x.begintime || e2Time(x.recordingtime), x.length, x.filesize_readable].filter(Boolean).join(' · '))}</small></span>
      <button class="icon-btn" data-act="e2-movie-play" data-v="${i}" data-tip="${t('Watch')}" aria-label="${t('Watch')}">${ic('play')}</button>
      <button class="icon-btn" data-act="e2-movie-del" data-v="${i}" data-tip="${t('Delete')}" aria-label="${t('Delete')}">${ic('trash')}</button></div>`).join('')}</div></section>`;
}

/* standby, volume, what is on and whether it records (/api/statusinfo) */
async function e2StatusInfo() {
  const r = await e2Api('/api/statusinfo', undefined, 10000);
  try { if (r.ok) E2.statusinfo = JSON.parse(r.text); } catch (e) { /* older images have no statusinfo */ }
  if (S.view === 'enigma2' && E2.tab === 'box') e2Render();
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
A['e2-pick-box'] = el => { E2S().cur = el.dataset.v; save(); E2.infoFor = ''; E2.err = ''; E2.grab = ''; E2.liveImg = ''; E2.statusFor = ''; E2.statusinfo = null; E2.settings = null; E2.timers = null; E2.movies = null; e2Render(); };
A['e2-connect'] = () => { E2.err = ''; e2Connect(); };
A['e2-tab'] = el => { E2.tab = el.dataset.v; if (E2.tab === 'box') e2Status(); e2Render(); };
A['e2-watch'] = el => e2Watch(E2.services.find(s => s.ref === el.dataset.v));
A['e2-open'] = el => { const d = E2.services.find(s => s.ref === el.dataset.v); if (d) e2OpenDir(d); };
A['e2-back'] = () => e2Back();
A['e2-vol'] = el => e2Api(`/api/vol?set=${encodeURIComponent(el.dataset.v)}`, undefined, 6000).then(r => { if (!r.ok) toast(e2Err(r), 'warn'); else setTimeout(e2StatusInfo, 300); });
A['e2-src'] = el => { E2.src = el.dataset.v; E2.q = ''; e2LoadList(); };
A['e2-stype'] = el => { E2.stype = el.dataset.v; E2.q = ''; e2LoadList(); };
A['e2-settings-reload'] = () => e2LoadSettings();
A['e2-timers-reload'] = () => e2LoadTimers();
A['e2-movies-reload'] = () => e2LoadMovies();
A['e2-timer-del'] = el => {
  const x = Array.isArray(E2.timers) ? E2.timers[Number(el.dataset.v)] : null; if (!x) return;
  confirmBox({ title: t('Delete timer'), msg: `${x.name || ''} (${x.servicename || ''})`, yes: t('Delete'), onYes: () => e2Api(`/api/timerdelete?sRef=${encodeURIComponent(x.serviceref)}&begin=${x.begin}&end=${x.end}`).then(r => { toast(r.ok ? t('Timer deleted') : e2Err(r), r.ok ? 'good' : 'warn'); e2LoadTimers(); }) });
};
A['e2-movie-play'] = el => {
  const x = Array.isArray(E2.movies) ? E2.movies[Number(el.dataset.v)] : null, b = e2Box(); if (!x || !b) return;
  E2.playing = { ref: x.serviceref || x.filename, name: x.eventname || x.filename, iptv: true };
  E2.tab = 'channels'; e2Render();
  e2Post({ cmd: 'playStream', url: e2MovieUrl(b, x.filename), opts: playOpts(null) });
};
A['e2-movie-del'] = el => {
  const x = Array.isArray(E2.movies) ? E2.movies[Number(el.dataset.v)] : null; if (!x) return;
  confirmBox({ title: t('Delete recording'), msg: x.eventname || x.filename, yes: t('Delete'), onYes: () => e2Api(`/api/moviedelete?sRef=${encodeURIComponent(x.serviceref)}`).then(r => { toast(r.ok ? t('Recording deleted') : e2Err(r), r.ok ? 'good' : 'warn'); e2LoadMovies(); }) });
};
let e2sT = 0;
CHG['e2-setq'] = el => { E2.setQ = el.value; clearTimeout(e2sT); e2sT = setTimeout(() => { e2Render(); const i = document.getElementById('e2-setq'); if (i) { i.focus(); i.setSelectionRange(i.value.length, i.value.length); } }, 200); };
A['e2-zap'] = el => e2Zap(Number(el.dataset.v) || 1);
A['e2-zap-box'] = () => { if (E2.playing) e2Api(`/api/zap?sRef=${encodeURIComponent(E2.playing.ref)}`).then(r => toast(r.ok ? t('The receiver shows this channel now.') : e2Err(r), r.ok ? 'good' : 'warn')); };
A['e2-full'] = () => e2Theater(!E2.theater);
A['e2-stop'] = () => {
  if (E2.theater) e2Theater(false);
  const iptv = E2.playing?.iptv;
  if (!(typeof e2BackToCard === 'function' && e2BackToCard())) { if (iptv || E2.playing) e2Post({ cmd: 'stop' }); E2.playing = null; E2.pending = null; }
  e2Render();
};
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
CHG['e2-live'] = el => { E2.live = el.checked; e2Render(); };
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
/* in the top menu too (it was only in the side menu, so the screen was easy to miss) */
if (typeof NAV !== 'undefined' && !NAV.some(x => x[0] === 'enigma2')) {
  const at = NAV.findIndex(x => x[0] === 'iptv');
  NAV.splice(at >= 0 ? at + 1 : NAV.length - 1, 0, ['enigma2', 'tv', 'Enigma2']);
}
VIEWS.push('enigma2');

if (typeof module !== 'undefined') module.exports = { e2Sid, e2StreamOf, e2StreamUrl, e2ParseBouquets, e2ParseServices, e2IsMarker, e2IsDir, e2RootRef, e2MovieUrl, e2ParseSatellites, e2Name, E2_KEYS };
