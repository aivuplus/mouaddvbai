/* IPTV: the user's own subscriptions (M3U address, M3U file or Xtream Codes). The Windows app keeps the
   passwords and stream addresses (encrypted for the Windows user, never in a log); this page only gets names,
   logos, categories and ids, and asks the app to play an id. Only the sections the subscription really has
   are shown. Favorites keep ids and names only. */
const IP = { subs: [], sub: null, tab: 'live', cat: null, q: '', items: [], total: 0, cats: [], loading: false, err: '', busy: '',
  playing: null, theater: false, searchQ: '', search: [], searching: false, loaded: false, seq: 0 };
const IP_PAGE = 120;
const ipPost = o => window.chrome?.webview?.postMessage(o);
const ipFav = () => (S.iptvFav ||= []);
const ipSub = () => IP.subs.find(s => s.id === IP.sub) || null;
const ipKey = it => `${it.sub}|${it.section}|${it.id}`;
const ipIsFav = it => ipFav().some(f => ipKey(f) === ipKey(it));
const IP_ERR = {
  login: 'The server refused the user name or password.', network: 'The server cannot be reached. Check the internet connection and the address.',
  timeout: 'The server took too long to answer.', http: 'The server answered with an error.', format: 'The server answer is not a valid list.',
  empty: 'No channel address found in that list.', file: 'This list was read from a file. Pick the file again to update it.',
  bad_url: 'Enter a list address that starts with http:// or https://.', bad_host: 'Enter the server address, for example http://server:8080.',
  bad_user: 'Enter the user name.', bad_pass: 'Enter the password.', player: 'The player is not ready yet. Try again in a moment.',
  storage: 'The subscription could not be saved on this PC.', bad_subscription: 'This subscription no longer exists.', bad_item: 'This item is no longer in the list. Update the subscription.',
};
const ipErr = r => t(IP_ERR[r?.error] || (r?.timeout ? IP_ERR.timeout : 'Something went wrong. Try again.'));
const ipAsk = (cmd, o = {}, ms = 90000) => (NATIVE ? hostAsk({ cmd, ...o }, ms) : Promise.resolve({ ok: false, error: 'native' }));
const ipSections = s => (s ? [['live', 'tv', 'Live TV', s.live], ['movies', 'film', 'Movies', s.movies], ['series', 'layers', 'Series', s.series]].filter(x => x[3] > 0) : []);

/* subscription state: end date and status as the provider reports them (Xtream); M3U lists have none */
function ipSubState(s) {
  if (!s) return null;
  const now = Date.now() / 1000;
  if (s.status === 'expired' || (s.expires && s.expires < now)) return { tone: 'bad', text: t('Subscription ended') };
  if (s.status && !['active', ''].includes(s.status)) return { tone: 'bad', text: `${t('Subscription')}: ${s.status}` };
  if (s.expires) {
    const days = Math.max(0, Math.ceil((s.expires - now) / 86400));
    const d = new Date(s.expires * 1000).toLocaleDateString(locale(), { day: '2-digit', month: 'long', year: 'numeric' });
    return { tone: days <= 7 ? 'warn' : 'good', text: `${t('Valid until')} ${d} · ${days} ${t('days left')}`, days };
  }
  return s.kind === 'xtream' ? { tone: 'good', text: t('Active') } : null;
}

async function ipLoadSubs() {
  const r = await ipAsk('iptvSubs');
  IP.loaded = true;
  if (!r.ok) { IP.err = NATIVE ? ipErr(r) : ''; ipRender(); return; }
  IP.subs = r.subs || [];
  if (!ipSub()) IP.sub = IP.subs[0]?.id || null;
  const secs = ipSections(ipSub());
  if (!IP.tab || (IP.tab !== 'fav' && IP.tab !== 'search' && !secs.some(x => x[0] === IP.tab))) IP.tab = secs[0]?.[0] || (ipFav().length ? 'fav' : 'search');
  IP.err = '';
  await ipLoadCats();
  IP.subs.forEach(s => { const st = ipSubState(s); if (st?.tone === 'warn' && !IP['warned' + s.id]) { IP['warned' + s.id] = true; toast(`${s.name}: ${st.text}`, 'warn'); } });
}
async function ipLoadCats() {
  IP.cats = []; IP.cat = null; IP.items = []; IP.total = 0;
  if (!IP.sub || !['live', 'movies', 'series'].includes(IP.tab)) { ipRender(); return; }
  const r = await ipAsk('iptvCats', { sub: IP.sub, section: IP.tab });
  IP.cats = r.ok ? r.cats || [] : [];
  await ipLoadItems(true);
}
async function ipLoadItems(reset) {
  if (!IP.sub || !['live', 'movies', 'series'].includes(IP.tab)) return;
  const seq = ++IP.seq;
  if (reset) { IP.items = []; IP.total = 0; }
  IP.loading = true; ipRender();
  const r = await ipAsk('iptvItems', { sub: IP.sub, section: IP.tab, cat: IP.cat, q: IP.q, offset: IP.items.length, limit: IP_PAGE });
  if (seq !== IP.seq) return;                       /* a newer category or search was asked for */
  IP.loading = false;
  if (r.ok) { IP.items = IP.items.concat(r.items || []); IP.total = r.total || 0; IP.err = ''; }
  else IP.err = ipErr(r);
  ipRender();
}
function ipRender() { if (S.view === 'iptv') refresh(); }

/* ---------- the screen ---------- */
const ipImg = (src, cls, icon) => (src ? `<img class="${cls}" src="${esc(src)}" alt="" loading="lazy" referrerpolicy="no-referrer" onerror="this.replaceWith(Object.assign(document.createElement('span'),{className:'${cls} ph',innerHTML:''}))">` : `<span class="${cls} ph">${ic(icon)}</span>`);
function ipCard(it) {
  const fav = ipIsFav(it), poster = it.section !== 'live';
  const meta = [it.year, it.rating && it.rating !== '0' ? `★ ${it.rating}` : ''].filter(Boolean).join(' · ');
  const act = it.section === 'live' ? 'ip-play' : 'ip-open';
  return `<div class="ip-card ${poster ? 'ip-poster' : 'ip-live'} ${IP.playing && ipKey(IP.playing) === ipKey(it) ? 'on' : ''}">
    <button class="ip-hit" data-act="${act}" data-v="${esc(ipKey(it))}" aria-label="${esc(it.name)}">${ipImg(it.logo, 'ip-img', poster ? 'film' : 'tv')}
      <span class="ip-name" dir="auto">${it.num && !poster ? `<small class="ltr">${it.num}</small> ` : ''}${esc(it.name)}</span>${meta ? `<small class="ip-meta">${esc(meta)}</small>` : ''}</button>
    <button class="icon-btn ip-fav ${fav ? 'on' : ''}" data-act="ip-fav" data-v="${esc(ipKey(it))}" aria-pressed="${fav}" aria-label="${t(fav ? 'Remove from favorites' : 'Add to favorites')}" data-tip="${t(fav ? 'Remove from favorites' : 'Add to favorites')}">${ic('star')}</button></div>`;
}
function ipPlayerCard() {
  const p = IP.playing;
  if (!p) return '';
  return `<section class="card ip-player ${IP.theater ? 'theater' : ''}"><div class="ip-player-head">${ic(p.section === 'live' ? 'tv' : 'film')}<b dir="auto">${esc(p.title || p.name)}</b>
      ${p.section === 'live' ? `<span class="tag live" style="font-size:12px">${t('LIVE')}</span>` : ''}<span class="sp"></span>
      <button class="icon-btn" data-act="tracks" aria-label="${t('Audio and subtitles')}" data-tip="${t('Audio and subtitles')}">${ic('cc')}</button>
      <button class="icon-btn" data-act="ip-theater" aria-label="${t('Full screen')}" data-tip="${t('Full screen')}">${ic(IP.theater ? 'collapse' : 'expand')}</button>
      <button class="icon-btn" data-act="ip-stop" aria-label="${t('Stop')}" data-tip="${t('Stop')}">${ic('stop')}</button></div>
    <div id="iptv-stage" class="ip-stage">${NATIVE ? '' : `<div class="empty">${ic('tv')}<span>${t('IPTV plays only in the Windows app.')}</span></div>`}</div></section>`;
}
SCREENS.iptv = () => {
  if (!IP.loaded && NATIVE) setTimeout(ipLoadSubs, 0);
  const s = ipSub(), st = ipSubState(s), secs = ipSections(s);
  const head = pageHead('globe', 'IPTV', 'Your own IPTV subscriptions: M3U lists and Xtream Codes. Passwords stay encrypted on this PC.',
    `<button class="btn primary" data-act="ip-add">${ic('plus')}${t('Add subscription')}</button>`);
  if (!NATIVE) return `<div class="page">${head}<div class="note">${ic('alert')}<div>${t('IPTV works only in the Windows app.')}</div></div></div>`;
  if (!IP.loaded) return `<div class="page">${head}<div class="empty"><div class="radar"></div><span>${t('Loading…')}</span></div></div>`;
  if (!IP.subs.length) return `<div class="page">${head}${IP.err ? `<div class="note bad">${ic('alert')}<div>${esc(IP.err)}</div></div>` : ''}
    <section class="card pane"><div class="empty">${ic('globe')}<b>${t('No IPTV subscription yet')}</b><span>${t('Add the M3U address or file, or the Xtream Codes server, user name and password your provider gave you.')}</span>
      <div class="row" style="justify-content:center"><button class="btn primary" data-act="ip-add" data-v="m3u">${ic('link')}${t('M3U address')}</button><button class="btn" data-act="ip-add" data-v="file">${ic('upload')}${t('M3U file')}</button><button class="btn" data-act="ip-add" data-v="xtream">${ic('server')}Xtream Codes</button></div></div></section></div>`;
  const tabs = [...secs.map(([v, i, l, n]) => [v, i, l, n]), ['fav', 'star', 'Favorites', ipFav().length], ['search', 'search', 'Search', '']];
  let body;
  if (IP.tab === 'fav') {
    const list = ipFav();
    body = list.length ? `<div class="ip-grid mixed">${list.map(ipCard).join('')}</div>` : `<div class="empty">${ic('star')}<b>${t('No favorites yet')}</b><span>${t('Press the star on a channel, movie or series to keep it here.')}</span></div>`;
  } else if (IP.tab === 'search') {
    const groups = ['live', 'movies', 'series'].map(sec => [sec, IP.search.filter(i => i.section === sec)]).filter(g => g[1].length);
    body = `<div class="row"><label class="search" style="flex:1 1 260px">${ic('search')}<input id="ip-sq" type="search" value="${esc(IP.searchQ)}" placeholder="${t('Search all subscriptions...')}" data-chg="ip-sq" aria-label="${t('Search all subscriptions...')}"></label></div>
      ${IP.searching ? `<div class="empty"><div class="radar"></div></div>` : IP.searchQ.trim().length < 2 ? `<div class="empty">${ic('search')}<span>${t('Type at least two letters.')}</span></div>`
        : groups.length ? groups.map(([sec, list]) => `<div class="set-h">${t({ live: 'Live TV', movies: 'Movies', series: 'Series' }[sec])} <small class="sub">${list.length}</small></div><div class="ip-grid ${sec === 'live' ? '' : 'posters'}">${list.map(ipCard).join('')}</div>`).join('')
        : `<div class="empty">${ic('search')}<span>${t('Nothing found')}</span></div>`}`;
  } else {
    const more = IP.items.length < IP.total;
    body = `<div class="panes ip-panes"><section class="card pane ip-cats"><div class="scroll" style="display:grid;gap:2px;align-content:start">
        <button class="list-item ${IP.cat === null ? 'on' : ''}" data-act="ip-cat" data-v="*">${ic('layers')}<div><b>${t('All')}</b></div><small>${s[IP.tab]}</small></button>
        ${IP.cats.map(c => `<button class="list-item ${IP.cat === c.id ? 'on' : ''}" data-act="ip-cat" data-v="${esc(c.id)}"><div><b dir="auto">${esc(c.name)}</b></div><small>${c.count}</small></button>`).join('')}</div></section>
      <section class="card pane"><div class="row"><label class="search" style="flex:1 1 220px">${ic('search')}<input id="ip-q" type="search" value="${esc(IP.q)}" placeholder="${t('Search in this list...')}" data-chg="ip-q" aria-label="${t('Search in this list...')}"></label><small class="sub">${IP.total} ${t('items')}</small></div>
        <div class="scroll">${IP.items.length ? `<div class="ip-grid ${IP.tab === 'live' ? '' : 'posters'}">${IP.items.map(ipCard).join('')}</div>` : IP.loading ? '' : `<div class="empty">${ic('search')}<span>${t('Nothing found')}</span></div>`}
        ${IP.loading ? `<div class="empty"><div class="radar"></div></div>` : more ? `<div class="row" style="justify-content:center;padding:10px"><button class="btn" data-act="ip-more">${t('Show more')} (${IP.total - IP.items.length})</button></div>` : ''}</div></section></div>`;
  }
  return `<div class="page ip-page ${IP.playing ? 'playing' : ''}">${head}
    <section class="card ip-bar"><div class="row nw" style="flex-wrap:wrap">
      ${IP.subs.length > 1 ? `<select class="sel" id="ip-sub" data-chg="ip-sub" aria-label="${t('Subscription')}" style="max-width:260px">${IP.subs.map(x => `<option value="${esc(x.id)}" ${x.id === IP.sub ? 'selected' : ''}>${esc(x.name)}</option>`).join('')}</select>` : `<b dir="auto">${esc(s?.name || '')}</b>`}
      <small class="sub">${s ? (s.kind === 'xtream' ? 'Xtream Codes' : s.fromFile ? t('M3U file') : t('M3U address')) + (s.host ? ` · <span class="ltr">${esc(s.host)}</span>` : '') : ''}</small>
      ${st ? `<span class="state ${st.tone}">${esc(st.text)}</span>` : ''}<span class="sp"></span>
      ${s?.updated ? `<small class="sub">${t('Updated')} ${new Date(s.updated * 1000).toLocaleString(locale(), { dateStyle: 'short', timeStyle: 'short' })}</small>` : ''}
      <button class="btn" data-act="ip-refresh" ${IP.busy ? 'disabled' : ''}>${ic('refresh')}${t(IP.busy === 'refresh' ? 'Updating…' : 'Update')}</button>
      <button class="icon-btn" data-act="ip-edit" aria-label="${t('Edit')}" data-tip="${t('Edit')}">${ic('edit')}</button>
      <button class="icon-btn" data-act="ip-del" aria-label="${t('Delete')}" data-tip="${t('Delete')}">${ic('trash')}</button></div>
      ${st?.tone === 'bad' ? `<div class="note bad">${ic('alert')}<div>${t('The provider reports that this subscription is not active. Channels may not play until it is renewed with the provider.')}</div></div>` : ''}
      ${IP.err ? `<div class="note bad">${ic('alert')}<div>${esc(IP.err)}</div></div>` : ''}
      <div class="seg ip-tabs" role="tablist">${tabs.map(([v, i, l, n]) => `<button role="tab" data-act="ip-tab" data-v="${v}" aria-pressed="${IP.tab === v}">${ic(i)}${t(l)}${n !== '' ? ` <small>${n}</small>` : ''}</button>`).join('')}</div></section>
    ${ipPlayerCard()}${body}</div>`;
};

/* where the native picture goes (native.js asks for this while the IPTV screen is open). The picture is a
   window above the page, so it is shown only while the whole stage is inside the screen area (not under the top bar). */
function iptvStageVisible(el) {
  if (IP.theater) return true;
  const r = el.getBoundingClientRect(), h = ($('#view-host .view') || $('#view-host'))?.getBoundingClientRect();
  return !!h && r.width > 40 && r.top >= h.top - 1 && r.bottom <= h.bottom + 1;
}
function iptvStage() {
  if (S.view !== 'iptv' || !IP.playing) return null;
  return $('#iptv-stage');
}

/* ---------- actions ---------- */
const ipFind = key => {
  const [sub, section, id] = key.split('|');
  return IP.items.find(i => ipKey(i) === key) || IP.search.find(i => ipKey(i) === key) || ipFav().find(i => ipKey(i) === key) || { sub, section, id, name: '' };
};
A['ip-tab'] = el => { IP.tab = el.dataset.v; IP.q = ''; if (['live', 'movies', 'series'].includes(IP.tab)) ipLoadCats(); else ipRender(); };
A['ip-cat'] = el => { IP.cat = el.dataset.v === '*' ? null : el.dataset.v; ipLoadItems(true); };
A['ip-more'] = () => ipLoadItems(false);
CHG['ip-sub'] = el => { IP.sub = el.value; IP.tab = ipSections(ipSub())[0]?.[0] || 'fav'; ipLoadCats(); };
{
  let qTimer = 0, sTimer = 0;
  const keepFocus = id => { const i = $('#' + id); if (i) { const pos = i.value.length; i.focus(); i.setSelectionRange(pos, pos); } };
  CHG['ip-q'] = el => { IP.q = el.value; clearTimeout(qTimer); qTimer = setTimeout(async () => { await ipLoadItems(true); keepFocus('ip-q'); }, 300); };
  CHG['ip-sq'] = el => {
    IP.searchQ = el.value; clearTimeout(sTimer);
    sTimer = setTimeout(async () => {
      if (IP.searchQ.trim().length < 2) { IP.search = []; ipRender(); keepFocus('ip-sq'); return; }
      IP.searching = true; ipRender(); keepFocus('ip-sq');
      const q = IP.searchQ, r = await ipAsk('iptvSearch', { q });
      if (q !== IP.searchQ) return;
      IP.searching = false; IP.search = r.ok ? r.items || [] : []; if (!r.ok) toast(ipErr(r), 'bad');
      ipRender(); keepFocus('ip-sq');
    }, 350);
  };
}
A['ip-fav'] = el => {
  const it = ipFind(el.dataset.v), list = ipFav(), k = ipKey(it), i = list.findIndex(f => ipKey(f) === k);
  if (i >= 0) list.splice(i, 1);
  else list.push({ sub: it.sub, section: it.section, id: it.id, name: it.name, logo: it.logo || '', year: it.year || '', rating: it.rating || '', num: it.num || 0 });
  save(); ipRender();
};

async function ipPlay(it, extra = {}) {
  if (!NATIVE) return;
  const r = await ipAsk('iptvPlay', { sub: it.sub, section: it.section, item: extra.episode || it.id, ext: extra.ext, opts: playOpts(null) }, 20000);
  if (!r.ok) { toast(ipErr(r), 'bad'); return; }
  IP.playing = { ...it, title: extra.title || it.name };
  if (it.section !== 'live' || extra.episode) { /* nothing else to keep */ }
  ipRender();
}
A['ip-play'] = el => ipPlay(ipFind(el.dataset.v));
A['ip-stop'] = () => { IP.playing = null; ipTheater(false); ipPost({ cmd: 'stop' }); ipRender(); };
function ipTheater(on) {
  IP.theater = on;
  document.documentElement.classList.toggle('ip-theater', on);
  if (NATIVE) ipPost({ cmd: 'fullscreen', on });
  ipRender();
}
A['ip-theater'] = () => ipTheater(!IP.theater);
document.addEventListener('keydown', e => { if (e.key === 'Escape' && IP.theater && !modals.length) ipTheater(false); });

/* a movie or a series: details, and for a series its seasons and episodes */
A['ip-open'] = async el => {
  const it = ipFind(el.dataset.v);
  const id = uid('ipd'), playId = uid('ipp');
  const box = openModal({ title: it.name || t('Details'), width: 760, id, body: `<div class="ip-detail"><div class="empty"><div class="radar"></div><span>${t('Loading…')}</span></div></div>` });
  const r = await ipAsk(it.section === 'series' ? 'iptvSeries' : 'iptvInfo', { sub: it.sub, item: it.id }, 60000);
  const body = box.querySelector('.ip-detail');
  if (!body) return;
  const info = r.ok ? r.info || {} : {};
  const facts = [[t('Year'), info.year || it.year], [t('Rating'), info.rating || it.rating], [t('Genre'), info.genre], [t('Duration'), info.duration], [t('Director'), info.director], [t('Cast'), info.cast]].filter(f => f[1] && f[1] !== '0');
  const top = `<div class="ip-detail-top">${ipImg(info.cover || it.logo, 'ip-cover', it.section === 'series' ? 'layers' : 'film')}<div style="min-width:0">
      ${facts.map(([k, v]) => `<p><span class="sub">${esc(k)}:</span> <span dir="auto">${esc(v)}</span></p>`).join('')}
      ${info.plot ? `<p class="ip-plot" dir="auto">${esc(info.plot)}</p>` : ''}${r.ok ? '' : `<p class="note bad">${esc(ipErr(r))}</p>`}
      ${it.section === 'movies' ? `<div class="row"><button class="btn primary" data-act="${playId}">${ic('play')}${t('Play')}</button></div>` : ''}</div></div>`;
  if (it.section === 'movies') {
    A[playId] = () => { closeModal(); ipPlay(it); };
    body.innerHTML = top;
    return;
  }
  const seasons = info.seasons || [];
  let cur = 0;
  const draw = () => {
    const s = seasons[cur];
    body.innerHTML = top + (seasons.length ? `<div class="seg ip-seasons">${seasons.map((x, i) => `<button data-act="${id}-s" data-v="${i}" aria-pressed="${i === cur}">${t('Season')} ${esc(x.season)}</button>`).join('')}</div>
      <div class="ip-eps">${(s?.episodes || []).map((e, i) => `<button class="list-item" data-act="${id}-e" data-v="${i}">${ic('play')}<div><b dir="auto">${esc(e.num ? `${e.num}. ` : '')}${esc(e.title || '')}</b>${e.plot ? `<small dir="auto">${esc(e.plot.slice(0, 160))}</small>` : ''}</div>${e.duration ? `<small class="ltr">${esc(e.duration)}</small>` : ''}</button>`).join('')}</div>`
      : `<div class="empty">${ic('layers')}<span>${t(it.sub && ipSubOf(it.sub)?.kind === 'm3u' ? 'This list has this series as one entry.' : 'No episodes found.')}</span>${ipSubOf(it.sub)?.kind === 'm3u' ? `<button class="btn primary" data-act="${playId}">${ic('play')}${t('Play')}</button>` : ''}</div>`);
  };
  A[playId] = () => { closeModal(); ipPlay(it); };
  A[id + '-s'] = b => { cur = Number(b.dataset.v); draw(); };
  A[id + '-e'] = b => {
    const s = seasons[cur], e = s?.episodes?.[Number(b.dataset.v)];
    if (!e) return;
    closeModal();
    ipPlay(it, { episode: e.id, ext: e.ext, title: `${it.name} · ${t('Season')} ${s.season} · ${e.num || ''} ${e.title || ''}`.trim() });
  };
  draw();
};
const ipSubOf = id => IP.subs.find(s => s.id === id);

/* ---------- subscriptions ---------- */
function ipSubModal(kind, edit) {
  const id = uid('ips');
  let mode = edit ? (edit.kind === 'xtream' ? 'xtream' : edit.fromFile ? 'file' : 'm3u') : kind || 'm3u';
  let fileText = null, fileName = '';
  const fields = () => mode === 'xtream'
    ? `<label class="field"><span>${t('Server address')}</span><input name="host" dir="ltr" placeholder="http://server.example:8080" value="${esc(edit?.kind === 'xtream' ? edit.host : '')}" autocomplete="off" spellcheck="false"></label>
       <div class="grid2"><label class="field"><span>${t('User name')}</span><input name="user" dir="ltr" value="${esc(edit?.user || '')}" autocomplete="off" spellcheck="false"></label>
       <label class="field"><span>${t('Password')}</span><input name="pass" type="password" dir="ltr" autocomplete="new-password" placeholder="${edit ? t('(unchanged)') : ''}"></label></div>`
    : mode === 'm3u'
      ? `<label class="field"><span>${t('List address (M3U / M3U8)')}</span><input name="url" dir="ltr" placeholder="${edit && !edit.fromFile ? t('(unchanged)') : 'https://…/get.php?…'}" autocomplete="off" spellcheck="false"></label>`
      : `<div class="row"><button class="btn" data-act="${id}-file">${ic('upload')}${t('Choose M3U file')}</button><small class="sub" id="${id}-fn">${esc(fileName || (edit?.fromFile ? t('(keeps the list already read)') : ''))}</small></div>`;
  const draw = box => {
    box.querySelector('.ip-form-fields').innerHTML = fields();
    box.querySelectorAll('[data-act="' + id + '-mode"]').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.v === mode)));
  };
  const box = openModal({ title: t(edit ? 'Edit subscription' : 'Add subscription'), width: 560,
    body: `<div class="ip-form">${edit ? '' : `<div class="seg">${[['m3u', 'M3U address'], ['file', 'M3U file'], ['xtream', 'Xtream Codes']].map(([v, l]) => `<button data-act="${id}-mode" data-v="${v}" aria-pressed="${mode === v}">${t(l)}</button>`).join('')}</div>`}
      <label class="field"><span>${t('Name')}</span><input name="name" value="${esc(edit?.name || '')}" placeholder="${t('For example: My IPTV')}" dir="auto"></label>
      <div class="ip-form-fields"></div>
      <p class="hint">${t('The password and the list address are encrypted for your Windows user and never written to the log. After restoring a backup on another PC, enter the password again.')}</p></div>`,
    foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}-save">${ic('check')}${t('Save')}</button>` });
  draw(box);
  A[id + '-mode'] = b => { mode = b.dataset.v; draw(box); };
  A[id + '-file'] = async () => {
    const [f] = await pickFiles('.m3u,.m3u8,audio/x-mpegurl,application/vnd.apple.mpegurl,text/plain'); if (!f) return;
    try { fileText = new TextDecoder('utf-8').decode(await f.arrayBuffer()); fileName = f.name; } catch (e) { toast(t('That file could not be read.'), 'bad'); return; }
    const fn = $('#' + id + '-fn'); if (fn) fn.textContent = fileName;
    const nm = box.querySelector('[name=name]'); if (nm && !nm.value) nm.value = f.name.replace(/\.m3u8?$/i, '');
  };
  A[id + '-save'] = async b => {
    const v = formVals(box.querySelector('.ip-form'));
    const data = { id: edit?.id, name: v.name, kind: mode === 'xtream' ? 'xtream' : 'm3u' };
    if (mode === 'xtream') Object.assign(data, { host: v.host, user: v.user, pass: v.pass });
    else if (mode === 'm3u') Object.assign(data, { url: v.url, fromFile: false });
    else if (!fileText && !edit) { toast(t('Choose the M3U file first.'), 'warn'); return; }
    else data.fromFile = true;
    b.disabled = true; b.textContent = t('Checking the subscription…');
    const r = mode === 'file' && fileText ? await ipAsk('iptvImport', { data, text: fileText }, 180000) : await ipAsk('iptvSave', { data }, 180000);
    if (!r.ok) { b.disabled = false; b.innerHTML = `${ic('check')}${t('Save')}`; toast(ipErr(r), 'bad'); return; }
    closeModal();
    const c = r.counts;
    toast(c ? `${t('Subscription ready')}: ${c.live} ${t('channels')} · ${c.movies} ${t('movies')} · ${c.series} ${t('series')}` : t('Saved'), 'good');
    if (r.sub && r.sub !== IP.sub) { IP.sub = r.sub; IP.tab = null; }   /* open the new subscription on its first section */
    await ipLoadSubs();
  };
}
A['ip-add'] = el => ipSubModal(el?.dataset?.v);
A['ip-edit'] = () => { const s = ipSub(); if (s) ipSubModal(null, s); };
A['ip-del'] = () => {
  const s = ipSub(); if (!s) return;
  confirmBox({ title: t('Delete subscription'), msg: `${t('Delete')} "${s.name}"? ${t('Its saved list and password are removed from this PC. Favorites from it are removed too.')}`, yes: t('Delete'), onYes: async () => {
    const r = await ipAsk('iptvDelete', { sub: s.id });
    if (!r.ok) { toast(ipErr(r), 'bad'); return; }
    S.iptvFav = ipFav().filter(f => f.sub !== s.id); save();
    if (IP.playing?.sub === s.id) A['ip-stop']();
    IP.sub = null; await ipLoadSubs();
  } });
};
A['ip-refresh'] = async () => {
  const s = ipSub(); if (!s || IP.busy) return;
  if (s.fromFile) { ipSubModal(null, s); return; }
  IP.busy = 'refresh'; ipRender();
  const r = await ipAsk('iptvRefresh', { sub: s.id }, 180000);
  IP.busy = '';
  if (!r.ok) { toast(ipErr(r), 'bad'); ipRender(); return; }
  toast(`${t('Updated')}: ${r.counts.live} ${t('channels')} · ${r.counts.movies} ${t('movies')} · ${r.counts.series} ${t('series')}`, 'good');
  await ipLoadSubs();
};

/* leaving the IPTV screen stops what it plays (the picture belongs to this screen) */
{
  const baseGo = go;
  go = (v, push) => {
    if (S.view === 'iptv' && v !== 'iptv' && IP.playing) { IP.playing = null; if (IP.theater) ipTheater(false); ipPost({ cmd: 'stop' }); if (v === 'live' && S.player?.ch && typeof tune === 'function' && S.mode !== 'nodevice') setTimeout(() => tune(S.player.ch), 50); }
    baseGo(v, push);
  };
}
/* after Recordings; mouad-ui.js then puts IP Audio right after Recordings, before IPTV */
NAV.splice(NAV.findIndex(x => x[0] === 'recordings') + 1, 0, ['iptv', 'globe', 'IPTV']);
VIEWS.push('iptv');
