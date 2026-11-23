/* IP Audio: internet audio stations from M3U / M3U8 lists, played by a second, sound-only LibVLC player
   in the Windows app. One sound at a time, decided by the app itself (MainWindow.OnRadioState): when the
   station really plays, the DVB audio track is switched off; when it stops, fails or drops, the DVB sound
   comes back at once. The viewer's own TV mute and volume are not touched. A station can be linked to a TV
   channel, so it starts when that channel is chosen (for example another commentary language). */
const IPA = () => (S.ipaudio ||= { stations: [], vol: 70 });
const RA = { id: null, state: 'stopped', retry: 0, byLink: false, muted: false };
const IPF = { q: '', group: '' };
const stationById = id => IPA().stations.find(s => s.id === id);

function radioPlay(st, byLink = false) {
  if (!NATIVE || !st) return;
  Object.assign(RA, { id: st.id, state: 'connecting', retry: 0, byLink, muted: false, failedId: null });
  window.chrome.webview.postMessage({ cmd: 'radioPlay', station: st.id, url: st.url, volume: IPA().vol });
  ipaRefresh();
}
function radioStop() {
  if (!RA.id) return;
  if (NATIVE) window.chrome.webview.postMessage({ cmd: 'radioStop' });
  Object.assign(RA, { id: null, state: 'stopped', retry: 0, byLink: false, muted: false });
  ipaRefresh();
}
function ipaRefresh() {
  if (S.view === 'ipaudio') refresh();
  else if (S.view === 'live') renderPlayer();
  renderStatus();
  ipaPickRender();
  if (typeof ibRender === 'function' && ibOn()) ibRender();      /* the info bar shows the IP Audio state */
}

const IPA_STATE = { connecting: 'Connecting', playing: 'Playing', retrying: 'Reconnecting', failed: 'Could not play', stopped: 'Stopped' };
const ipaState = () => IPA_STATE[RA.state] || RA.state;
/* For the info bar: the state of the station playing, or of the station linked to this channel. */
function ipaBarState(ch) {
  if (RA.id) return { state: RA.state, text: `${t('IP Audio')}: ${t(ipaState())}${RA.state === 'retrying' ? ` ${RA.retry}/3` : ''}${RA.muted ? ` (${t('Muted')})` : ''}` };
  if (RA.failedId && Date.now() < RA.failedUntil) return { state: 'failed', text: `${t('IP Audio')}: ${t('Could not play')}` };
  if (ch && IPA().stations.some(s => s.link === ch.id)) return { state: 'stopped', text: `${t('IP Audio')}: ${t('Stopped')}` };
  return null;
}
SCREENS.ipaudio = () => {
  const A_ = IPA(), q = IPF.q.trim().toLowerCase();
  const groups = [...new Set(A_.stations.map(s => s.group).filter(Boolean))].sort((a, b) => a.localeCompare(b));
  const list = A_.stations.filter(s => (!IPF.group || s.group === IPF.group) && (!q || s.name.toLowerCase().includes(q) || s.group.toLowerCase().includes(q)));
  const cur = stationById(RA.id);
  const chName = id => chById(id)?.name || '';
  return `<div class="page">${pageHead('radio', 'IP Audio', 'Internet audio stations from M3U or M3U8 lists. While a station plays, the TV sound is muted.',
    `<button class="btn" data-act="ipa-add">${ic('plus')}${t('Add station')}</button><button class="btn primary" data-act="ipa-import">${ic('upload')}${t('Import M3U / M3U8')}</button>`)}
    ${NATIVE ? '' : `<div class="note">${ic('alert')}<div>${t('Stations play only in the Windows app.')}</div></div>`}
    <section class="card pane" style="flex:none"><div class="row nw">${ic('music')}<div class="sp" style="min-width:0"><b>${cur ? esc(cur.name) : t('No station playing')}</b>
      <small class="sub" style="display:block">${cur ? `${t(ipaState())}${RA.state === 'retrying' ? ` (${RA.retry})` : ''}${cur.link ? ` · ${t('Linked to')} ${esc(chName(cur.link))}` : ''}` : t('TV sound is used.')}</small></div>
      <label class="row nw"><span class="lbl">${t('Volume')}</span><input id="ipa-vol" type="range" min="0" max="100" value="${A_.vol}" data-chg="ipa-vol" style="width:140px;--val:${A_.vol}%" aria-label="${t('Volume')}"></label>
      <button class="btn danger" data-act="ipa-stop" ${cur ? '' : 'disabled'}>${ic('stop')}${t('Stop')}</button></div></section>
    <div class="panes" style="grid-template-columns:220px minmax(0,1fr)">
      <section class="card pane"><div class="scroll" style="display:grid;gap:2px;align-content:start">
        <button class="list-item ${!IPF.group ? 'on' : ''}" data-act="ipa-group" data-v="">${ic('layers')}<div><b>${t('All stations')}</b></div><small>${A_.stations.length}</small></button>
        ${groups.map(g => `<button class="list-item ${IPF.group === g ? 'on' : ''}" data-act="ipa-group" data-v="${esc(g)}">${ic('folder')}<div><b dir="auto">${esc(g)}</b></div><small>${A_.stations.filter(s => s.group === g).length}</small></button>`).join('')}
      </div></section>
      <section class="card pane"><div class="row"><label class="search" style="flex:1 1 220px">${ic('search')}<input id="ipa-q" type="search" value="${esc(IPF.q)}" placeholder="${t('Search stations...')}" data-chg="ipa-q" aria-label="${t('Search stations...')}"></label></div>
        <div class="tbl-wrap">${A_.stations.length ? `<table class="tbl"><thead><tr><th></th><th>${t('Name')}</th><th>${t('Group')}</th><th>${t('Address')}</th><th>${t('Linked channel')}</th><th></th></tr></thead><tbody>
        ${list.map(s => `<tr class="${s.id === RA.id ? 'sel' : ''}"><td>${s.logo ? `<img src="${esc(s.logo)}" alt="" style="width:34px;height:22px;object-fit:contain" loading="lazy" onerror="this.remove()">` : ic('radio')}</td><td dir="auto">${esc(s.name)}</td><td dir="auto">${esc(s.group || '—')}</td><td class="ltr" style="max-width:220px;overflow:hidden;text-overflow:ellipsis">${esc(stationHost(s.url))}</td><td>${esc(chName(s.link) || '—')}</td>
          <td><div class="acts">${s.id === RA.id ? `<button class="icon-btn" data-act="ipa-stop" aria-label="${t('Stop')}" data-tip="${t('Stop')}">${ic('stop')}</button>` : `<button class="icon-btn" data-act="ipa-play" data-v="${s.id}" ${NATIVE ? '' : 'disabled'} aria-label="${t('Play')}" data-tip="${t('Play')}">${ic('play')}</button>`}
          ${!q && !IPF.group ? `<button class="icon-btn" data-act="ipa-move" data-v="${s.id}|-1" aria-label="${t('Move up')}" data-tip="${t('Move up')}">${ic('up')}</button><button class="icon-btn" data-act="ipa-move" data-v="${s.id}|1" aria-label="${t('Move down')}" data-tip="${t('Move down')}">${ic('down')}</button>` : ''}<button class="icon-btn" data-act="ipa-link" data-v="${s.id}" aria-label="${t('Link to a TV channel')}" data-tip="${t('Link to a TV channel')}">${ic('link')}</button><button class="icon-btn" data-act="ipa-edit" data-v="${s.id}" aria-label="${t('Edit')}" data-tip="${t('Edit')}">${ic('edit')}</button><button class="icon-btn" data-act="ipa-del" data-v="${s.id}" aria-label="${t('Delete')}" data-tip="${t('Delete')}">${ic('trash')}</button></div></td></tr>`).join('')}</tbody></table>
          ${list.length ? '' : `<div class="empty">${ic('search')}<span>${t('No stations match')}</span></div>`}`
          : `<div class="empty">${ic('radio')}<b>${t('No stations yet')}</b><span>${t('Import an M3U or M3U8 list, or add a station address.')}</span></div>`}</div></section></div></div>`;
};

A['ipa-import'] = async () => {
  const [f] = await pickFiles('.m3u,.m3u8,audio/x-mpegurl,application/vnd.apple.mpegurl,audio/mpegurl,text/plain'); if (!f) return;
  let r;
  try { r = parseM3U(new TextDecoder('utf-8').decode(await f.arrayBuffer())); }
  catch (e) { toast(t('That file could not be read.'), 'bad'); return; }
  if (r.hls) { toast(t('That file is a stream, not a list of stations. Add it with Add station instead.'), 'warn'); return; }
  if (!r.stations.length) { toast(t('No station address found in that file.'), 'bad'); return; }
  const m = mergeStations(IPA().stations, r.stations, uid);
  IPA().stations = m.list; save(); refresh();
  toast(`${t('New')}: ${m.added} · ${t('Updated')}: ${m.updated}${r.skipped ? ` · ${t('skipped')}: ${r.skipped}` : ''}`, m.added || m.updated ? 'good' : 'warn');
};
function stationModal(st) {
  const id = uid('sm');
  A[id] = () => {
    const mo = modals[modals.length - 1], v = formVals(mo), name = v.name.trim(), url = v.url.trim();
    setErr(mo, 'name', name ? '' : t('Enter a name.'));
    const okUrl = STATION_SCHEMES.test(url);
    setErr(mo, 'url', okUrl ? '' : t('Use an address that starts with http://, https://, rtsp://, rtmp://, mms:// or udp://'));
    if (!name || !okUrl) return;
    if (!st && IPA().stations.some(s => s.url === url)) { setErr(mo, 'url', t('This address is already in the list.')); return; }
    const data = { name, url, group: v.group.trim(), logo: /^(https?:\/\/|data:image\/)/i.test(v.logo.trim()) ? v.logo.trim() : '' };
    if (st) Object.assign(st, data); else IPA().stations.push({ id: uid('st'), link: '', ...data });
    save(); closeModal(); refresh(); toast(t('Station saved'), 'good');
  };
  openModal({ title: t(st ? 'Edit station' : 'Add station'), width: 480,
    body: `${field('Name', 'name', st?.name)}${field('Address', 'url', st?.url, 'dir="ltr" placeholder="https://"')}<div class="grid2">${field('Group', 'group', st?.group)}${field('Logo address (optional)', 'logo', st?.logo, 'dir="ltr"')}</div>`,
    foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}">${t('Save')}</button>` });
}
A['ipa-add'] = () => stationModal();
A['ipa-edit'] = el => stationModal(stationById(el.dataset.v));
A['ipa-del'] = el => {
  const st = stationById(el.dataset.v);
  confirmBox({ title: `${t('Delete')} ${st.name}?`, msg: t('The station is removed from the list.'), yes: t('Delete'), onYes: () => {
    if (RA.id === st.id) radioStop();
    IPA().stations = IPA().stations.filter(s => s !== st); save(); refresh();
  } });
};
A['ipa-move'] = el => {
  const [id, d] = el.dataset.v.split('|'), list = IPA().stations, i = list.findIndex(s => s.id === id), j = i + Number(d);
  if (i < 0 || j < 0 || j >= list.length) return;
  [list[i], list[j]] = [list[j], list[i]];
  save(); refresh();
};
A['ipa-play'] = el => radioPlay(stationById(el.dataset.v));

/* ---------- The IP Audio button (bottom bar and player) and its station picker ---------- */
const IPP = { q: '' };
function ipaPickList() {
  const q = IPP.q.trim().toLowerCase();
  const all = IPA().stations, list = all.filter(s => !q || s.name.toLowerCase().includes(q) || (s.group || '').toLowerCase().includes(q));
  if (!all.length) return `<div class="empty">${ic('radio')}<b>${t('No stations yet')}</b><span>${t('Import an M3U or M3U8 list, or add a station address.')}</span>
    <div class="row" style="justify-content:center"><button class="btn primary" data-act="ipa-import">${ic('upload')}${t('Import M3U / M3U8')}</button><button class="btn" data-act="ipa-add">${ic('plus')}${t('Add station')}</button></div></div>`;
  if (!list.length) return `<div class="empty">${ic('search')}<span>${t('No stations match')}</span></div>`;
  return list.map(s => {
    const on = s.id === RA.id;
    const st = on ? `<span class="state ${RA.state === 'playing' ? 'good' : RA.state === 'failed' ? 'bad' : 'warn'}">${t(ipaState())}${RA.state === 'retrying' ? ` ${RA.retry}/3` : ''}</span>` : '';
    return `<div class="list-item ipa-row ${on ? 'on' : ''}">${s.logo ? `<img src="${esc(s.logo)}" alt="" class="ipa-logo" loading="lazy" onerror="this.style.visibility='hidden'">` : `<span class="ipa-logo ph">${ic('radio')}</span>`}
      <div style="min-width:0"><b dir="auto">${esc(s.name)}</b><small dir="auto">${esc(s.group || stationHost(s.url))}</small></div>${st}
      ${on ? `<button class="btn sm danger" data-act="ipa-stop">${ic('stop')}${t('Stop')}</button>` : `<button class="btn sm primary" data-act="ipa-play" data-v="${s.id}" ${NATIVE ? '' : 'disabled'}>${ic('play')}${t('Play')}</button>`}</div>`;
  }).join('');
}
function ipaPickRender() {
  const box = $('#ipa-pick-list');
  if (box) box.innerHTML = ipaPickList();
  const head = $('#ipa-pick-now');
  if (head) head.innerHTML = ipaPickNow();
}
function ipaPickNow() {
  const cur = stationById(RA.id);
  return cur ? `${ic('music')}<b dir="auto">${esc(cur.name)}</b><span class="sub">${t(ipaState())}${RA.muted ? ` · ${t('Muted')}` : ''}</span>` : `${ic('vol')}<span class="sub">${t('TV sound is used.')}</span>`;
}
A['ipa-pick'] = () => {
  IPP.q = '';
  openModal({ title: t('IP Audio'), width: 560, id: 'ipa-picker',
    body: `<div class="row nw ipa-now" id="ipa-pick-now">${ipaPickNow()}</div>
      ${IPA().stations.length ? `<label class="search">${ic('search')}<input id="ipa-pick-q" type="search" placeholder="${t('Search stations...')}" data-chg="ipa-pick-q" aria-label="${t('Search stations...')}"></label>` : ''}
      <div id="ipa-pick-list" class="ipa-pick-list">${ipaPickList()}</div>
      ${NATIVE ? '' : `<p class="hint">${t('Stations play only in the Windows app.')}</p>`}`,
    foot: `<button class="btn" data-act="ipa-manage">${ic('list')}${t('Manage stations')}</button><span class="sp"></span><button class="btn" data-act="modal-close">${t('Close')}</button>` });
};
CHG['ipa-pick-q'] = el => { IPP.q = el.value; const b = $('#ipa-pick-list'); if (b) b.innerHTML = ipaPickList(); };
A['ipa-manage'] = () => { closeModal(); go('ipaudio'); };

/* the bottom bar always shows the IP Audio button, with the station and its state while one plays */
{
  const baseStatus = renderStatus;
  renderStatus = () => {
    baseStatus();
    const el = $('#status'), cur = stationById(RA.id);
    if (!el) return;
    el.insertAdjacentHTML('afterbegin', `<button class="st-ipa ${cur ? RA.state : ''}" data-act="ipa-pick" data-tip="${t('IP Audio')}" aria-label="${t('IP Audio')}">${ic('radio')}<span dir="auto">${cur ? `${esc(cur.name)} · ${t(ipaState())}` : t('IP Audio')}</span></button>`);
  };
}
A['ipa-stop'] = () => radioStop();
A['ipa-group'] = el => { IPF.group = el.dataset.v; refresh(); };
CHG['ipa-q'] = el => { IPF.q = el.value; const pos = el.selectionStart; refresh(); const i = $('#ipa-q'); i.focus(); i.setSelectionRange(pos, pos); };
CHG['ipa-vol'] = el => { IPA().vol = clamp(Number(el.value), 0, 100); el.style.setProperty('--val', el.value + '%'); save(); if (NATIVE && RA.id) window.chrome.webview.postMessage({ cmd: 'radioVolume', value: IPA().vol }); };
A['ipa-link'] = el => {
  const st = stationById(el.dataset.v), id = uid('sl');
  A[id] = () => {
    const ch = formVals(modals[modals.length - 1]).ch;
    IPA().stations.forEach(s => { if (ch && s.link === ch && s !== st) s.link = ''; });   /* one station per channel */
    st.link = ch; save(); closeModal(); refresh(); toast(t(ch ? 'Station linked' : 'Link removed'), 'good');
  };
  openModal({ title: `${t('Link to a TV channel')}: ${st.name}`, width: 440,
    body: `${selectF('Channel', 'ch', [['', 'No link'], ...S.channels.filter(c => c.type === 'tv').map(c => [c.id, c.name])], st.link || '')}<p class="hint">${t('When this channel is chosen, the station starts and the TV sound is muted. Another channel stops it.')}</p>`,
    foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}">${t('Save')}</button>` });
};

SIDE.splice(SIDE.findIndex(x => x[0] === 'recordings'), 0, ['ipaudio', 'radio', 'IP Audio']);
VIEWS.push('ipaudio');

if (NATIVE) {
  /* YOURINADVB 1.1 muted the TV while a station played: a mute left from then is undone once */
  if (IPA().restoreMute != null) { S.player.muted = !!IPA().restoreMute; delete IPA().restoreMute; }
  /* channel change: a linked station starts; one started by a link stops on another channel. A station the
     viewer started keeps playing over the new channel, whose sound stays off (the app keeps one sound). */
  const baseTune = tune;
  tune = id => {
    baseTune(id);
    const st = IPA().stations.find(s => s.link === id);
    if (st && st.id !== RA.id) radioPlay(st, true);
    else if (!st && RA.id && RA.byLink) radioStop();
  };
  /* the mute key silences what is heard: the station while it plays, otherwise the TV */
  const baseMute = A['toggle-mute'];
  A['toggle-mute'] = () => {
    if (RA.id) {
      RA.muted = !RA.muted;
      window.chrome.webview.postMessage({ cmd: 'radioMute', value: RA.muted });
      toast(t(RA.muted ? 'IP Audio muted' : 'IP Audio sound on'));
      ipaRefresh();
      return;
    }
    baseMute();
  };
  window.chrome.webview.addEventListener('message', e => {
    const m = e.data;
    if (m.evt !== 'ipaudio' || !RA.id || (m.id && m.id !== RA.id)) return;
    RA.state = m.state; RA.retry = m.retry || 0;
    if (m.state === 'failed') {
      toast(t(m.message === 'address' ? 'That station address cannot be played.' : 'The station could not be played. The TV sound is back.'), 'bad');
      Object.assign(RA, { failedId: RA.id, failedUntil: Date.now() + 15000 });
      radioStop();
      return;
    }
    if (m.state === 'retrying' && RA.retry === 1) toast(t('The station stopped. The TV sound is back while it reconnects.'), 'warn');
    ipaRefresh();
  });
}
