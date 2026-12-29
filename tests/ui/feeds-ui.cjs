/* Feed Keys in the Windows-app mode of the interface, against a fake engine (like biss-ui.cjs).
   Proves what the page does: the list from the license server's answer, the newest key used with "play",
   your newer key winning, a new post reaching the channel that plays (programKey), Save to my keys, and
   Watch (play the channel, or scan the transponder with the posted rate, then the usual rates, then play).
   It does not prove descrambling: that needs FFDecsa.dll, a tuner and an authorized feed.
   Test data only: invented keys and frequencies. */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
const res = { pass: 0, fail: [] };
const ok = (c, n) => { if (c) res.pass++; else { res.fail.push(n); console.log('FAIL', n); } };

const tp = (id, freq, pol, sr) => ({ id, freq, pol, sr, fec: '3/4', mod: 'QPSK', std: 'DVB-S', ro: '0.35', pilot: 'Auto' });
const SATW = { id: 'satW', name: 'Test 30W', pos: 30, dir: 'W', port: 'None', uncommitted: 'None', motorPos: 0, tps: [tp('tp1', 11013, 'H', 7200)] };
const SATE = { id: 'satE', name: 'Test 7E', pos: 7, dir: 'E', port: 'None', uncommitted: 'None', motorPos: 0, tps: [] };
const ch = (id, name, sid, sat, f, p) => ({ id, lcn: sid, name, provider: 'T', code: 'T', num: '', kind: 'news', q: 'SD', p1: '#333', p2: '#222', type: 'tv', sat, f, p, tp: 0,
  sid, tsid: 7, onid: 100, vpid: 256, apid: 257, audio: [], subs: [], fta: false, fav: [], locked: false, hidden: false, svcType: 1 });
const STATE = { v: 1, sats: [SATW, SATE], channels: [ch('c1', 'Feed One', 1, 'satW', 11013, 'H')], biss: [] };
const now = Math.floor(Date.now() / 1000);
const POSTS = { ok: true, now, posts: [
  { id: 12, ts: now - 60, text: 'Match West\n30.0W 11013 H 7200\nKEY: 11 22 33 66 44 55 66 FF' },
  { id: 11, ts: now - 600, text: 'Match East 4:2:2\n7.0E 11554 V 7500\nBISS 1A2B3C4D5E6F7A8B' },
  { id: 10, ts: now - 900, text: 'Far away\n19.2E 12000 H 7200\nKEY AABBCCDDEEFF0011' },
  { id: 9, ts: now - 1200, text: 'No key yet\n30.0W 11100 V 7200' },
] };
const feedsEvt = (posts, extra = {}) => ({ evt: 'feeds', ok: true, text: JSON.stringify(posts), ...extra });

let b;
(async () => {
  b = await chromium.launch();
  const p = await b.newPage({ viewport: { width: 1600, height: 900 } });
  const errs = []; p.on('pageerror', e => errs.push(e.message));
  await p.addInitScript(st => {
    const ls = [];
    window.__sent = [];
    window.chrome = { webview: { postMessage: m => window.__sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => ls.push(f) } };
    window.__recv = m => ls.forEach(f => f({ data: m }));
    window.__NOVA_STATE = st;
  }, STATE);
  await p.goto(URL_); await p.waitForTimeout(250); p.setDefaultTimeout(5000);
  const sent = c => p.evaluate(c => window.__sent.filter(m => m.cmd === c), c);
  const last = async c => (await sent(c)).at(-1);
  const recv = m => p.evaluate(m => window.__recv(m), m);
  const go = v => p.evaluate(v => go(v), v);
  const clear = () => p.evaluate(() => { window.__sent.length = 0; });
  const text = () => p.textContent('.main');
  const toasts = () => p.textContent('#toasts');

  /* 1. the screen and the list */
  await go('feeds');
  ok((await text()).includes('No feeds yet'), 'empty list before the first update');
  await clear(); await p.click('[data-act="feed-refresh"]');
  ok((await sent('feedsFetch')).length === 1, 'Refresh asks the app for the posts (feedsFetch)');
  await recv(feedsEvt(POSTS));
  let rows = await p.locator('tbody tr').count();
  ok(rows === 4, 'four feeds listed');
  const t = await text();
  ok(t.includes('Match West') && t.includes('11013 H 7200 · 30.0°W') && t.includes('No key posted yet') && t.includes('4:2:2'), 'name, transponder, position, no-key state, format');
  ok(!t.includes('1122 3366') && t.includes('11•• ••••'), 'keys masked by default');
  await p.click('[data-act="feed-show"][data-v="feed:12:11013H"]');
  ok((await text()).includes('1122 3366 4455 66FF'), 'show key');
  await p.click('[data-act="feed-f"][data-v="mine"]');
  ok(await p.locator('tbody tr').count() === 3, 'My satellites hides 19.2E');
  await p.click('[data-act="feed-f"][data-v="all"]');

  /* 2. the key sent with play */
  await recv({ evt: 'opened', name: 'Tuner A', capabilities: {} });
  const play = async id => { await clear(); await p.evaluate(i => tune(i), id); return last('play'); };
  let pm = await play('c1');
  ok(pm && pm.biss === '11223366445566FF' && pm.bissId === 'feed:12:11013H' && pm.bissLabel === 'Match West', 'feed key sent with play');
  /* your older transponder key loses, a newer one wins */
  await p.evaluate(() => { S.biss.push({ id: 'u1', label: 'Mine', key: 'AABBCC00DDEEFF00', status: 'unverified', target: '', satpos: '30.0W', frequency: 11013, polarity: 'H', savedAt: new Date(Date.now() - 3600e3).toISOString() }); save(); });
  pm = await play('c1');
  ok(pm.bissId === 'feed:12:11013H', 'a newer post beats your older key');
  await p.evaluate(() => { S.biss[0].savedAt = new Date().toISOString(); save(); });
  pm = await play('c1');
  ok(pm.bissId === 'u1' && pm.biss === 'AABBCC00DDEEFF00', 'a key you saved after the post wins');
  await p.evaluate(() => { S.biss = []; save(); });
  /* switch off */
  await go('feeds'); await p.click('#feed-auto');
  pm = await play('c1');
  ok(pm.biss === '', 'switch off: no feed key');
  await go('feeds'); await p.click('#feed-auto');
  ok(await p.evaluate(() => S.settings.feedAuto === true), 'switch on again');

  /* 3. a new post while the channel plays */
  pm = await play('c1');
  await clear();
  const NEW = { ...POSTS, posts: [{ id: 13, ts: now, text: 'Match West\n30.0W 11013 H 7200\nKEY 0102030604050611' }, ...POSTS.posts] };
  await recv(feedsEvt(NEW));
  const pk = await last('programKey');
  ok(pk && pk.biss === '0102030604050611' && pk.bissId === 'feed:13:11013H', 'new key reaches the engine at once (programKey, no restart)');
  ok((await sent('play')).length === 0, 'the picture is not restarted');
  ok((await toasts()).includes('Key from your key channel applied'), 'toast says the key came from the channel');
  await clear(); await recv(feedsEvt(NEW));
  ok((await sent('programKey')).length === 0, 'same list again: nothing sent');
  /* engine status for a feed key */
  await recv({ evt: 'mdapi', plugins: [], csa: { loaded: true }, biss: { id: 'feed:13:11013H', label: 'Match West', state: 'verified', pesOk: 5, pesBad: 0 } });
  ok((await toasts()).includes('Feed key verified'), 'verified toast for a feed key');
  await go('feeds');
  ok((await text()).includes('Descrambling verified'), 'the row shows the engine state');

  /* 4. Save to my keys */
  await p.click('[data-act="feed-save"][data-v="feed:13:11013H"]');
  let k = await p.evaluate(() => S.biss.map(x => ({ ...x })));
  ok(k.length === 1 && k[0].key === '0102030604050611' && k[0].satpos === '30.0W' && k[0].frequency === 11013 && k[0].polarity === 'H' && k[0].savedAt, 'saved with satellite, frequency, polarization and date');
  await p.click('[data-act="feed-save"][data-v="feed:13:11013H"]');
  ok(await p.evaluate(() => S.biss.length) === 1, 'saved again: updated, not duplicated');
  await p.evaluate(() => { S.biss = []; save(); });

  /* 5. Watch a feed whose channel is in the list */
  await clear(); await p.click('[data-act="feed-watch"][data-v="feed:13:11013H"]');
  ok(await p.evaluate(() => S.view === 'live' && S.player.ch === 'c1') && (await last('play'))?.sid === 1, 'Watch plays the channel already in the list');

  /* 6. Watch a feed with no channel: scan with the posted rate (S2 then S), then play */
  await go('feeds'); await clear();
  await p.click('[data-act="feed-watch"][data-v="feed:11:11554V"]');
  await p.waitForTimeout(150);
  let sc = await last('scan');
  ok(sc && sc.tune.freqMHz === 11554 && sc.tune.pol === 'V' && sc.tune.symbolRate === 7500 && sc.tune.std === 'DVB-S2', 'scan of the feed transponder: 11554 V 7500 DVB-S2 on 7.0E');
  await clear();
  await recv({ evt: 'scanResult', id: 0, locked: false, complete: false, services: [] });
  await p.waitForTimeout(500);
  sc = await last('scan');
  ok(sc && sc.tune.symbolRate === 7500 && sc.tune.std === 'DVB-S', 'no lock: second try in DVB-S');
  await clear();
  await recv({ evt: 'scanResult', id: 0, locked: true, complete: true, services: [
    { sid: 21, tsid: 1, onid: 1, name: 'East Feed', provider: 'T', serviceType: 1, freeToAir: false, caSystems: [0x2600], streams: [{ pid: 256, kind: 'video', codec: 'H.264' }, { pid: 257, kind: 'audio', codec: 'MPA' }] }] });
  await p.waitForTimeout(200);
  const st = await p.evaluate(() => { const c = S.channels.find(x => x.sid === 21); return { c: !!c, sat: c?.sat, view: S.view, playing: S.player.ch === c?.id, scanSat: scan.sat, tv: scan.tv }; });
  ok(st.c && st.sat === 'satE', 'found channel saved on the feed satellite (7.0E)');
  ok(st.view === 'live' && st.playing, 'and played');
  pm = await last('play');
  ok(pm && pm.biss === '1A2B3C4D5E6F7A8B' && pm.bissHow === 'feed', 'with the feed key');
  ok(await p.evaluate(() => FW === null && scan.tv === true && scan.status !== 'running'), 'feed opener finished, scan form put back');

  /* 7. Watch a feed on a satellite that is not in the list: the satellite picker */
  await go('feeds');
  await p.click('[data-act="feed-watch"][data-v="feed:10:12000H"]');
  ok(await p.locator('.modal').count() === 1 && (await p.textContent('.modal')).includes('19.2°E is not in your satellite list'), 'picker: 19.2E not in the list');
  await p.click('.modal [data-act="modal-close"]');

  /* 8. errors */
  await p.evaluate(() => { FEEDS.list = []; FEEDS.at = 0; });
  await recv({ evt: 'feeds', ok: false, error: 'expired' });
  ok((await text()).includes('Feed keys need an active trial or license'), 'license expired: said plainly');
  await recv(feedsEvt(POSTS, { cached: true, error: 'offline' }));
  ok((await text()).includes('Offline: showing the last list') && await p.locator('tbody tr').count() === 4, 'offline: last list shown, marked');

  /* 9. Arabic */
  await p.evaluate(() => { S.lang = 'ar'; renderAll(); });
  ok((await text()).includes('شفرات الفيدات') && (await text()).includes('مشاهدة'), 'Arabic labels');
  ok((await p.textContent('#side')).includes('شفرات الفيدات'), 'sidebar entry');
  ok(errs.length === 0, 'no page errors (' + errs.join(' | ') + ')');
  await b.close();
  console.log(`\nPassed ${res.pass}, failed ${res.fail.length}`);
  process.exitCode = res.fail.length ? 1 : 0;
})().catch(async e => { console.log('CRASH', e.message); process.exitCode = 1; try { await b.close(); } catch (x) { /* already closed */ } });
