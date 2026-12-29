/* Feed Keys screen: BISS keys posted in the owner's private Telegram channel (the E2Smart Key source).
   The rules are in feeds.js; native.js fetches the posts (cmd feedsFetch) and uses a feed key when it is the
   newest key for the channel that plays. Here: the list, the switch and interval, "Watch" (finds the channel on
   that transponder, or scans the transponder first) and "Save to my keys" (copies the key into the BISS Manager). */
Object.assign(AR, {
  'Feed Keys': 'شفرات الفيدات', 'Keys posted in your key channel, applied by themselves to the channel that plays.': 'الشفرات المنشورة في قناة الشفرات، تُطبَّق وحدها على القناة التي تشاهدها.',
  'Use feed keys by themselves': 'استعمال شفرات الفيدات تلقائياً', 'The newest key for the transponder that plays is used; a key you typed later wins.': 'تُستعمل أحدث شفرة للتردد الذي يُشاهَد، والشفرة التي تكتبها أنت بعدها تفوز.',
  'Check for new keys every': 'البحث عن شفرات جديدة كل', 'minutes': 'دقائق', 'Refresh now': 'تحديث الآن', 'Updating…': 'جارٍ التحديث…',
  'Feed': 'الفيد', 'Transponder': 'التردد', 'Posted': 'نُشر', 'Watch': 'مشاهدة', 'Save to my keys': 'حفظ في مفاتيحي',
  'No key posted yet': 'لم تُنشر شفرة بعد', 'Has key': 'فيه شفرة', 'In use now': 'مستعملة الآن', 'Your key is used': 'تُستعمل شفرتك',
  'With key': 'فيها شفرة', 'My satellites': 'أقماري', 'Search feeds...': 'ابحث في الفيدات...', 'No feed matches this filter.': 'لا يوجد فيد يطابق هذا الفلتر.',
  'No feeds yet. They appear here after the first update.': 'لا توجد فيدات بعد. تظهر هنا بعد أول تحديث.',
  'Feed keys come from your license server. Available in the Windows app.': 'شفرات الفيدات تأتي من سيرفر الترخيص. متاحة في برنامج Windows.',
  'Last update': 'آخر تحديث', 'feeds': 'فيدات', 'with key': 'فيها شفرة', 'Offline: showing the last list': 'بدون اتصال: تُعرض آخر قائمة',
  'just now': 'الآن',
  'Which satellite is this feed on?': 'على أي قمر هذا الفيد؟', 'The post does not say the satellite.': 'المنشور لا يذكر القمر.',
  'is not in your satellite list.': 'ليس في قائمة أقمارك.', 'Scan here': 'بحث هنا',
  'Opening feed': 'فتح الفيد', 'try': 'محاولة', 'Feed opened': 'تم فتح الفيد', 'No signal on this feed. Frequency, satellite or symbol rate may be wrong, or the feed is off air.': 'لا توجد إشارة على هذا الفيد. قد يكون التردد أو القمر أو معدل الترميز خطأ، أو أن الفيد متوقف.',
  'A scan is already running.': 'يوجد بحث قيد التشغيل.', 'Add a satellite first.': 'أضف قمراً أولاً.',
  'Key from your key channel applied': 'تم تطبيق شفرة من قناة الشفرات', 'Feed key verified': 'تم التحقق من شفرة الفيد',
  'Feed key saved to your keys': 'تم حفظ شفرة الفيد في مفاتيحك', 'Feed key updated in your keys': 'تم تحديث شفرة الفيد في مفاتيحك',
  'The post has no satellite: open the key in the BISS Manager and link it to the transponder.': 'المنشور بدون قمر: افتح المفتاح في إدارة BISS واربطه بالتردد.',
  'Feed keys could not be updated': 'تعذر تحديث شفرات الفيدات', 'from your key channel': 'من قناة الشفرات',
  'The license server has no feed source set (FEED_URL / FEED_READ_KEY).': 'سيرفر الترخيص بدون مصدر للفيدات (FEED_URL / FEED_READ_KEY).',
  'Feed keys need an active trial or license.': 'شفرات الفيدات تحتاج تجربة أو ترخيصاً فعالاً.',
  'Use only keys for feeds you are authorized to receive.': 'استعمل فقط شفرات الفيدات المصرح لك باستقبالها.',
});

/* a button in the top bar too (the sidebar can be hidden): right after BISS */
if (typeof NAV !== 'undefined' && !NAV.some(x => x[0] === 'feeds')) NAV.splice(NAV.findIndex(x => x[0] === 'biss') + 1, 0, ['feeds', 'zap', 'Feeds']);
AR['Feeds'] = 'الفيدات';

/* State of the list (filled by feedsOnData from native.js). */
const FEEDS = { list: [], at: 0, tried: 0, loading: false, cached: false, error: '', f: 'all', q: '', shown: new Set(), lastSat: '' };
const feedAgo = ts => {
  const s = Math.max(0, Date.now() / 1000 - ts);
  if (s < 90) return t('just now');
  const [n, u] = s < 3600 ? [Math.round(s / 60), 'min ago'] : s < 86400 ? [Math.round(s / 3600), 'h ago'] : [Math.round(s / 86400), 'd ago'];
  return S.lang === 'ar' ? `منذ ${n} ${{ 'min ago': 'د', 'h ago': 'س', 'd ago': 'يوم' }[u]}` : `${n} ${u}`;
};
const feedTpText = f => `${f.freq} ${f.pol}${f.sr ? ' ' + f.sr : ''}${f.pos != null ? ' · ' + feedPosText(f.pos) : ''}`;
const FEED_ERR = { unconfigured: 'The license server has no feed source set (FEED_URL / FEED_READ_KEY).', not_configured: 'The license server has no feed source set (FEED_URL / FEED_READ_KEY).', expired: 'Feed keys need an active trial or license.', revoked: 'Feed keys need an active trial or license.', blocked: 'Feed keys need an active trial or license.' };

/* The answer of the Windows app (evt "feeds"): { ok, text, cached, error }. Returns true when the list changed. */
function feedsOnData(m) {
  FEEDS.loading = false;
  FEEDS.tried = Date.now();
  FEEDS.error = m && m.error ? String(m.error) : '';
  if (!m || !m.ok || !m.text) { if (S.view === 'feeds') refresh(); return false; }
  let list;
  try { list = feedsFromRelay(JSON.parse(m.text)); } catch (e) { FEEDS.error = 'shape'; if (S.view === 'feeds') refresh(); return false; }
  const before = FEEDS.list.map(f => `${f.id}|${f.freq}${f.pol}|${f.key}`).join(',');
  FEEDS.list = list; FEEDS.cached = !!m.cached;
  if (!m.cached) FEEDS.at = Date.now();
  if (S.view === 'feeds') refresh();
  return before !== list.map(f => `${f.id}|${f.freq}${f.pol}|${f.key}`).join(',');
}
/* Set in native.js: asks the Windows app for the posts. */
let feedsFetch = () => {};

/* A channel of the list on the feed's transponder (TV first). */
function feedChannelOn(f, sat) {
  const pos = sat ? feedSatTenths(sat) : null;
  const on = S.channels.filter(c => (!sat || c.sat === sat.id) && !c.hidden && (() => {
    const s2 = satById(c.sat), tp = typeof tpOfChannel === 'function' ? tpOfChannel(c, s2) : null;
    return feedOnTp(f, tp?.freq ?? c.f, tp?.pol ?? c.p, pos ?? (s2 ? feedSatTenths(s2) : null));
  })());
  return on.find(c => c.type !== 'radio') || on[0] || null;
}

/* ---------- Watch: the channel if it is in the list, else scan the transponder first ---------- */
let FW = null;   /* the feed being opened by a scan: { feed, satId, tries, i, prev } */
function feedWatch(f, satId) {
  const sat = satId ? satById(satId) : feedSatFor(f, S.sats);
  if (!sat) {
    if (!S.sats.length) { toast(t('Add a satellite first.'), 'warn'); return; }
    if (S.sats.length === 1 && f.pos == null) { feedWatch(f, S.sats[0].id); return; }
    feedPickSat(f, f.pos != null ? `${feedPosText(f.pos)} ${t('is not in your satellite list.')}` : t('The post does not say the satellite.'));
    return;
  }
  FEEDS.lastSat = sat.id;
  const ch = feedChannelOn(f, sat);
  if (ch) { go('live'); tune(ch.id); return; }
  if (!NATIVE) { toast(t('Feed keys come from your license server. Available in the Windows app.'), 'warn'); return; }
  if (typeof Engine !== 'undefined' && !Engine.opened) { toast(t('No satellite tuner found'), 'warn'); return; }
  if (FW && scan.status !== 'running') feedScanEnd();                     /* stopped by hand on the scan screen */
  if (scan.status === 'running' || FW) { toast(t('A scan is already running.'), 'warn'); return; }
  FW = { feed: f, satId: sat.id, tries: feedScanTries(f), i: 0, prev: { tv: scan.tv, radio: scan.radio, fta: scan.fta, net: scan.net, sat: scan.sat, mode: scan.mode } };
  Object.assign(scan, { tv: true, radio: true, fta: false, net: false });
  feedScanTry();
}
function feedScanTry() {
  const w = FW, tr = w.tries[w.i];
  Object.assign(scan, { sat: w.satId, mode: 'manual', mf: String(w.feed.freq), mp: w.feed.pol, ms: String(tr.sr), mstd: tr.std, mmod: tr.std === 'DVB-S2' ? '8PSK' : 'QPSK', mfec: 'Auto',
    misi: '', mpls: 'Root', mplsc: '', mt2: '', mt2pid: 4096, mplp: '', mt2key: '', an: null });
  toast(`${t('Opening feed')}: ${w.feed.freq} ${w.feed.pol} ${tr.sr} ${tr.std} · ${t('try')} ${w.i + 1}/${w.tries.length}`);
  if (S.view === 'feeds') refresh();
  setTimeout(() => {
    A['scan-start']();
    if (scan.status !== 'running' && FW) { feedScanEnd(); if (S.view === 'feeds') refresh(); }   /* the scan could not start (it said why) */
  }, 50);
}
function feedScanEnd() { const w = FW; FW = null; if (w) Object.assign(scan, w.prev); }
/* Called by native.js when a scan ends. true = the feed opener took care of it. */
function feedScanDone() {
  if (!FW) return false;
  const w = FW;
  if (scan.found.length) {
    A['scan-save']();                                 /* saved to the feed's satellite (scan.sat), then the scan form is put back */
    feedScanEnd();
    const ch = feedChannelOn(w.feed, satById(w.satId));
    if (ch) { go('live'); tune(ch.id); toast(`${t('Feed opened')}: ${ch.name}`, 'good'); }
    return true;
  }
  w.i++;
  if (w.i >= w.tries.length) { feedScanEnd(); toast(t('No signal on this feed. Frequency, satellite or symbol rate may be wrong, or the feed is off air.'), 'bad'); if (S.view === 'feeds') refresh(); return true; }
  setTimeout(feedScanTry, 300);
  return true;
}
function feedPickSat(f, why) {
  const id = uid('fs');
  A[id] = () => { const v = formVals(modals[modals.length - 1]); closeModal(); feedWatch(f, v.sat); };
  const cur = curCh(), def = FEEDS.lastSat && satById(FEEDS.lastSat) ? FEEDS.lastSat : cur?.sat || S.sats[0]?.id;
  openModal({ title: t('Which satellite is this feed on?'), width: 420,
    body: `<p class="hint">${esc(why)}</p><p class="ltr mono">${esc(f.name)} · ${esc(feedTpText(f))}</p>${selectF('Satellite', 'sat', S.sats.map(s => [s.id, s.name]), def)}`,
    foot: `<button class="btn" data-act="modal-close">${t('Cancel')}</button><button class="btn primary" data-act="${id}">${t('Scan here')}</button>` });
}

/* ---------- Save to my keys (BISS Manager) ---------- */
function feedSave(f) {
  const sat = feedSatFor(f, S.sats) || (f.pos == null ? (() => { const c = feedChannelOn(f, null); return c ? satById(c.sat) : null; })() : null);
  const rec = { label: f.name, key: f.key, target: '', frequency: f.freq, polarity: f.pol, savedAt: new Date().toISOString(), source: 'feed' };
  if (sat) rec.satpos = feedPosText(feedSatTenths(sat)).replace('°', '');
  const old = (S.biss ||= []).find(x => bissBinding(x) !== 'none' && bissBinding(x) === bissBinding(rec));
  if (old) {
    if (bissCheck(old.key).key !== f.key) { delete old.verifiedAt; delete old.verifiedOn; }
    Object.assign(old, { key: f.key, label: f.name, savedAt: rec.savedAt });
    toast(t('Feed key updated in your keys'), 'good');
  } else {
    S.biss.push({ id: uid('b'), status: 'unverified', ...rec });
    toast(sat ? t('Feed key saved to your keys') : t('The post has no satellite: open the key in the BISS Manager and link it to the transponder.'), sat ? 'good' : 'warn');
  }
  save(); bissApplyNow(); if (S.view === 'feeds') refresh();
}

/* ---------- the screen ---------- */
const feedById = id => FEEDS.list.find(f => feedKeyId(f) === id);
function feedStatus(f) {
  if (FW && FW.feed === f) return ['warn', `${t('Scanning')} · ${t('try')} ${FW.i + 1}/${FW.tries.length}`];
  if (!f.key) return ['idle', 'No key posted yet'];
  const L = typeof Engine !== 'undefined' ? Engine.plugins?.biss : null;
  if (L && L.id === feedKeyId(f) && S.player.playing) return BISS_ENGINE[L.state] || ['good', 'In use now'];
  return ['good', 'Has key'];
}
SCREENS.feeds = () => {
  const mySat = f => f.pos == null || !!feedSatFor(f, S.sats);
  const q = FEEDS.q.trim().toLowerCase();
  const rows = FEEDS.list.filter(f => (FEEDS.f === 'all' || (FEEDS.f === 'key' && f.key) || (FEEDS.f === 'mine' && mySat(f))) && (!q || `${f.name} ${feedTpText(f)}`.toLowerCase().includes(q)));
  const n = k => FEEDS.list.filter(f => k === 'all' || (k === 'key' && f.key) || (k === 'mine' && mySat(f))).length;
  const every = Number(S.settings.feedEvery) || 2;
  const err = FEEDS.error && !FEEDS.list.length ? (FEED_ERR[FEEDS.error] || `${t('Feed keys could not be updated')}: ${FEEDS.error}`) : '';
  const info = FEEDS.at || FEEDS.list.length ? `${t('Last update')}: <span class="ltr">${FEEDS.at ? fmtTime(FEEDS.at) : '—'}</span> · ${FEEDS.list.length} ${t('feeds')} · ${n('key')} ${t('with key')}${FEEDS.cached ? ` · ${stateTag('warn', 'Offline: showing the last list')}` : ''}` : '';
  return `<div class="page">${pageHead('zap', 'Feed Keys', 'Keys posted in your key channel, applied by themselves to the channel that plays.', `<button class="btn primary" data-act="feed-refresh" ${FEEDS.loading ? 'disabled' : ''}>${ic('refresh')}${t(FEEDS.loading ? 'Updating…' : 'Refresh now')}</button>`)}
  <section class="card pane">
    <div class="set-row"><div><b>${t('Use feed keys by themselves')}</b><small>${t('The newest key for the transponder that plays is used; a key you typed later wins.')}</small></div><label class="switch"><input id="feed-auto" type="checkbox" data-chg="feed-auto" ${S.settings.feedAuto !== false ? 'checked' : ''} aria-label="${t('Use feed keys by themselves')}"><i></i></label></div>
    <div class="set-row"><div><b>${t('Check for new keys every')}</b><small>${info || (NATIVE ? '' : t('Feed keys come from your license server. Available in the Windows app.'))}</small></div><select id="feed-every" data-chg="feed-every" aria-label="${t('Check for new keys every')}">${[1, 2, 5, 10, 30].map(v => `<option value="${v}" ${v === every ? 'selected' : ''}>${v} ${t('minutes')}</option>`).join('')}</select></div>
    ${err ? `<div class="note">${ic('alert')}<div>${esc(t(err))}</div></div>` : ''}
  </section>
  <section class="card pane" style="flex:1">
    ${FEEDS.list.length ? `<div class="row"><div class="seg" style="width:min(100%,420px)">${['all', 'key', 'mine'].map(k => `<button data-act="feed-f" data-v="${k}" aria-pressed="${FEEDS.f === k}">${t({ all: 'All', key: 'With key', mine: 'My satellites' }[k])} (${n(k)})</button>`).join('')}</div>
      <label class="search" style="flex:1 1 180px">${ic('search')}<input id="feed-q" type="search" value="${esc(FEEDS.q)}" placeholder="${t('Search feeds...')}" data-chg="feed-q" aria-label="${t('Search feeds...')}"></label></div>` : ''}
    <div class="tbl-wrap"><table class="tbl"><thead><tr><th>${t('Feed')}</th><th>${t('Transponder')}</th><th>${t('Posted')}</th><th>${t('Key')}</th><th>${t('Status')}</th><th></th></tr></thead><tbody>
    ${rows.map(f => { const id = feedKeyId(f), st = feedStatus(f); return `<tr data-feed="${esc(id)}"><td>${esc(f.name)}${f.fmt ? ` <span class="badge">${esc(f.fmt)}</span>` : ''}</td><td class="ltr mono">${esc(feedTpText(f))}</td><td>${esc(feedAgo(f.ts))}</td>
      <td class="mono ltr">${f.key ? esc(FEEDS.shown.has(id) ? fmtKey(f.key) : maskKey(f.key)) : '—'}</td><td>${stateTag(st[0], st[1])}</td>
      <td><div class="acts">${f.key ? `<button class="icon-btn" data-act="feed-show" data-v="${esc(id)}" aria-label="${t(FEEDS.shown.has(id) ? 'Hide key' : 'Show key')}" data-tip="${t(FEEDS.shown.has(id) ? 'Hide key' : 'Show key')}">${ic(FEEDS.shown.has(id) ? 'eyeoff' : 'eye')}</button><button class="icon-btn" data-act="feed-save" data-v="${esc(id)}" aria-label="${t('Save to my keys')}" data-tip="${t('Save to my keys')}">${ic('key')}</button>` : ''}<button class="btn sm" data-act="feed-watch" data-v="${esc(id)}">${ic('play')}${t('Watch')}</button></div></td></tr>`; }).join('')}</tbody></table>
    ${FEEDS.list.length ? (rows.length ? '' : `<div class="empty">${ic('search')}<span>${t('No feed matches this filter.')}</span></div>`) : `<div class="empty">${ic('zap')}<span>${t(NATIVE ? 'No feeds yet. They appear here after the first update.' : 'Feed keys come from your license server. Available in the Windows app.')}</span></div>`}</div>
    <div class="note">${ic('shield')}<div>${t('Use only keys for feeds you are authorized to receive.')}</div></div></section></div>`;
};
A['feed-refresh'] = () => { if (!NATIVE) { toast(t('Feed keys come from your license server. Available in the Windows app.'), 'warn'); return; } feedsFetch(true); refresh(); };
A['feed-f'] = el => { FEEDS.f = el.dataset.v; refresh(); };
A['feed-show'] = el => { const i = el.dataset.v; FEEDS.shown.has(i) ? FEEDS.shown.delete(i) : FEEDS.shown.add(i); refresh(); };
A['feed-watch'] = el => { const f = feedById(el.dataset.v); if (f) feedWatch(f); };
A['feed-save'] = el => { const f = feedById(el.dataset.v); if (f && f.key) feedSave(f); };
CHG['feed-auto'] = el => { S.settings.feedAuto = el.checked; save(); bissApplyNow(); };
CHG['feed-every'] = el => { S.settings.feedEvery = Number(el.value) || 2; save(); };
CHG['feed-q'] = el => { FEEDS.q = el.value; const p = el.selectionStart; refresh(); const i = $('#feed-q'); if (i) { i.focus(); i.setSelectionRange(p, p); } };
