/* Rescan rules (design/src/scanmerge.js). Run: node tests/ui/scanmerge.test.cjs
   Test data only: invented frequencies and service ids, no real subscription or private address. */
const path = require('path');
const { mergeScan, dedupeChannels, streamKey, qualityFromRes } = require(path.join(__dirname, '..', '..', 'design', 'src', 'scanmerge.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

let seq = 0;
const newId = p => `${p}${++seq}`;
const build = (f, sat, tp, lcn) => ({ id: newId('ch'), lcn, name: f.name, provider: f.provider || '', type: f.type, sat: sat.id, f: tp.freq, p: tp.pol,
  sid: f.sid, tsid: f.tsid, onid: f.onid, svcType: f.svcType || 1, fta: f.fta, fav: [], locked: false, hidden: false, audio: [], subs: [] });
const TP1 = { freq: 11000, pol: 'H', sr: 27500 }, TP2 = { freq: 11100, pol: 'V', sr: 27500 };
const svc = (tp, sid, name, extra = {}) => ({ tp, sid, name, type: 'tv', fta: true, onid: 100, tsid: tp === TP1 ? 1 : 2, svcType: 1, ...extra });
const foundA = () => [svc(TP1, 1, 'Test One'), svc(TP1, 2, 'Test Two'), svc(TP1, 3, 'Test Three'), svc(TP2, 10, 'Test Ten'), svc(TP2, 11, 'Test Eleven')];
const done = (list, ok = true) => [TP1, TP2].map(tp => ({ tp, ok, sids: list.filter(f => f.tp === tp).map(f => f.sid) }));
const sat0 = () => ({ id: 'sat1', name: 'Test Sat', pos: 1, dir: 'E', tps: [{ id: 'tpa', ...TP1 }, { id: 'tpb', ...TP2 }] });
const run = (channels, sat, found, scanned) => mergeScan({ channels, sat, found, scanned, build, newId });

/* 1. two identical scans do not double the list */
let sat = sat0(), f = foundA();
let r1 = run([], sat, f, done(f));
ok(r1.channels.length === 5 && r1.added === 5, 'first scan adds 5 channels');
sat.tps = r1.tps;
let r2 = run(r1.channels, sat, foundA(), done(f));
ok(r2.channels.length === 5, 'second identical scan keeps 5 channels (got ' + r2.channels.length + ')');
ok(r2.added === 0 && r2.updated === 5 && r2.removed === 0, 'second scan: 0 new, 5 updated, 0 removed');
ok(r2.channels.every((c, i) => c.id === r1.channels[i].id && c.lcn === r1.channels[i].lcn), 'ids and numbers survive a rescan');
ok(r2.tps.length === 2, 'no transponder copies');

/* 2. three scans in a row, still no copies */
let r3 = run(r2.channels, sat, foundA(), done(f));
ok(r3.channels.length === 5, 'third scan keeps 5 channels');

/* 3. frequency off by 1 MHz (updated satellite list or NIT) */
const shifted = { freq: 11001, pol: 'H', sr: 27500 };
const fShift = [svc(shifted, 1, 'Test One', { tsid: 1 }), svc(shifted, 2, 'Test Two', { tsid: 1 }), svc(shifted, 3, 'Test Three', { tsid: 1 })];
let r4 = run(r3.channels, sat, fShift, [{ tp: shifted, ok: true, sids: [1, 2, 3] }]);
ok(r4.channels.length === 5 && r4.added === 0, 'a 1 MHz shift does not add copies');
ok(r4.tps.length === 2, 'a 1 MHz shift reuses the stored transponder');

/* 4. favorites, rename, lock and number belong to the user */
const user = r3.channels.map(c => ({ ...c, fav: [...c.fav] }));
user[0].fav = ['g1']; user[1].name = 'My Name'; user[1].renamed = true; user[2].locked = true; user[2].lcn = 77;
let r5 = run(user, sat, foundA().map(x => ({ ...x, name: x.name + ' HD' })), done(f));
ok(r5.channels[0].fav.includes('g1'), 'favorite kept after rescan');
ok(r5.channels[1].name === 'My Name', 'manual name kept after rescan');
ok(r5.channels[0].name === 'Test One HD', 'broadcast name updated when not renamed');
ok(r5.channels[2].locked && r5.channels[2].lcn === 77, 'lock and channel number kept');

/* 5. a complete transponder replaces its results: gone services are removed, marked ones stay */
const fewer = foundA().filter(x => x.sid !== 3 && x.sid !== 1 && x.sid !== 2);   /* TP1 now broadcasts nothing we know */
const fewerDone = [{ tp: TP1, ok: true, sids: [5] }, { tp: TP2, ok: true, sids: [10, 11] }];
let r6 = run(user, sat, fewer, fewerDone);
ok(!r6.channels.some(c => c.sid === 3), 'service no longer broadcast is removed');
ok(r6.channels.some(c => c.sid === 1) && r6.channels.some(c => c.sid === 2), 'favorite and renamed channels are kept');
ok(r6.removed === 1 && r6.kept === 2, `counts: removed 1, kept 2 (got ${r6.removed}, ${r6.kept})`);
ok(r6.removedIds.length === 1, 'removed ids reported (for logos)');

/* 6. failed or incomplete transponder: nothing removed */
let r7 = run(user, sat, [], [{ tp: TP1, ok: false, sids: [] }, { tp: TP2, ok: false, sids: [] }]);
ok(r7.channels.length === user.length && r7.removed === 0, 'failed transponders keep their channels');

/* 7. a filtered-out service (for example free-to-air only) is not removed */
let r8 = run(user, sat, foundA().filter(x => x.sid !== 3), done(foundA()));
ok(r8.channels.some(c => c.sid === 3), 'service hidden by a scan filter stays');

/* 8. the same service twice in one scan */
const twice = [...foundA(), svc(TP1, 1, 'Test One'), svc({ freq: 11002, pol: 'H', sr: 27500 }, 2, 'Test Two', { tsid: 1 })];
let r9 = run([], sat0(), twice, done(foundA()));
ok(r9.channels.length === 5 && r9.duplicates === 2, `duplicates inside one scan are prevented (got ${r9.channels.length}, ${r9.duplicates})`);

/* 9. copies saved by older versions are folded into one */
const old = [...r1.channels, { ...r1.channels[0], id: 'old-copy', fav: ['g2'] }];
let r10 = run(old, sat, foundA(), done(f));
ok(r10.channels.length === 5 && r10.channels[0].fav.includes('g2'), 'older copy folded, its favorite kept');
ok(r10.removedIds.includes('old-copy') && r10.duplicates === 1, 'older copy reported as duplicate');

/* 10. no ONID/TSID: SID on the same transponder identifies the service */
const noIds = [svc(TP1, 7, 'No Ids', { onid: 0, tsid: 0 })];
let r11 = run([], sat0(), noIds, [{ tp: TP1, ok: true, sids: [7] }]);
let r12 = run(r11.channels, sat0(), [svc({ freq: 11002, pol: 'H', sr: 27500 }, 7, 'No Ids', { onid: 0, tsid: 0 })], [{ tp: TP1, ok: true, sids: [7] }]);
ok(r12.channels.length === 1 && r12.added === 0, 'service without ONID/TSID is matched by SID and transponder');

/* 11. the input lists are never modified (a failed merge leaves the saved list as it was) */
const before = JSON.stringify(user), satBefore = JSON.stringify(sat);
run(user, sat, fewer, fewerDone);
ok(JSON.stringify(user) === before && JSON.stringify(sat) === satBefore, 'merge does not modify its input');

/* 12. other satellites are never touched */
const other = { ...r1.channels[0], id: 'other-sat', sat: 'sat2' };
let r13 = run([...r1.channels, other], sat, [], [{ tp: TP1, ok: true, sids: [] }]);
ok(r13.channels.some(c => c.id === 'other-sat'), 'channels of another satellite stay');

/* 13. dedupe tool for an existing list */
const messy = [...r1.channels, { ...r1.channels[0], id: 'x1', fav: ['g3'] }, { ...r1.channels[1], id: 'x2', renamed: true, name: 'Mine' }];
const d = dedupeChannels(messy);
ok(d.channels.length === 5 && d.duplicates === 2, 'dedupe folds 2 copies');
ok(d.channels[0].fav.includes('g3') && d.channels[1].name === 'Mine', 'dedupe keeps favorites and manual names');
ok(messy.length === 7, 'dedupe does not modify its input');

/* 14. a large list stays quick */
const big = [];
for (let tpi = 0; tpi < 60; tpi++) for (let sid = 1; sid <= 50; sid++) big.push(svc({ freq: 10700 + tpi * 30, pol: tpi % 2 ? 'V' : 'H', sr: 27500 }, sid, `S${tpi}-${sid}`, { tsid: tpi + 1 }));
const bigSat = { id: 'sat1', tps: [] };
let t0 = Date.now(), b1 = run([], bigSat, big, []);
bigSat.tps = b1.tps;
const b2 = run(b1.channels, bigSat, big, []);
ok(b2.channels.length === 3000 && Date.now() - t0 < 3000, `3000 services merged twice without copies in ${Date.now() - t0} ms`);

/* 15. multistream / T2-MI: several transport streams on one frequency stay apart */
{
  const MS3 = { freq: 12671, pol: 'V', sr: 30000, isi: 3, t2mi: true, plp: 0 }, MS4 = { freq: 12671, pol: 'V', sr: 30000, isi: 3, t2mi: true, plp: 1 };
  ok(streamKey(MS3) === 'i3t0' && streamKey(MS4) === 'i3t1' && streamKey(TP1) === '' && streamKey({ ...TP1, isi: '' }) === '', 'stream keys: ' + streamKey(MS3));
  const s15 = { id: 'sat1', tps: [] };
  /* the same SID in two PLPs without DVB identity: two channels, not one */
  const f15 = [{ tp: MS3, sid: 1, name: 'PLP0 One', type: 'tv', fta: true, onid: 0, tsid: 0 }, { tp: MS4, sid: 1, name: 'PLP1 One', type: 'tv', fta: true, onid: 0, tsid: 0 }];
  const m1 = run([], s15, f15, []);
  ok(m1.channels.length === 2 && m1.tps.length === 2, 'two PLPs on one frequency: two transponders, two channels');
  ok(m1.channels.find(c => c.name === 'PLP1 One').sk === 'i3t1', 'the channel remembers its stream');
  s15.tps = m1.tps;
  const m2 = run(m1.channels, s15, f15, []);
  ok(m2.channels.length === 2 && m2.added === 0, 'rescan of both streams adds nothing');
  /* a complete scan of PLP 0 must not remove the channel of PLP 1 */
  const m3 = run(m2.channels, s15, [f15[0]], [{ tp: MS3, ok: true, sids: [1] }]);
  ok(m3.channels.length === 2 && m3.removed === 0, 'a complete scan of one stream keeps the channels of the other');
}

/* HD/SD from the picture size, and a rescan does not undo a size confirmed by watching */
{
  ok(qualityFromRes(1920, 1080) === 'HD' && qualityFromRes(1440, 1080) === 'HD' && qualityFromRes(960, 1080) === 'HD' && qualityFromRes(1280, 720) === 'HD', 'HD sizes, anamorphic included');
  ok(qualityFromRes(720, 576) === 'SD' && qualityFromRes(544, 576) === 'SD' && qualityFromRes('720 x 576') === 'SD', 'SD sizes (also as "w x h" text)');
  ok(qualityFromRes(3840, 2160) === '4K' && qualityFromRes(0, 0) === '' && qualityFromRes('') === '', '4K, and unknown stays empty');
  const sat = { id: 's1', tps: [] };
  const qb = (f, s2, tp, lcn) => ({ ...build(f, s2, tp, lcn), q: f.q || 'SD', res: f.res || '' });
  const m1 = mergeScan({ channels: [], sat, found: [svc(TP1, 1, 'Wide')], scanned: [], build: qb, newId });
  m1.channels[0].res = '1920 x 1080'; m1.channels[0].resSrc = 'decode'; m1.channels[0].q = 'HD';   /* confirmed by watching */
  const m2 = mergeScan({ channels: m1.channels, sat, found: [svc(TP1, 1, 'Wide', { q: 'SD' })], scanned: [], build: qb, newId });
  ok(m2.channels[0].q === 'HD', 'a rescan that only knows the declared service type keeps the HD seen when watching');
  const m3 = mergeScan({ channels: m2.channels, sat, found: [svc(TP1, 1, 'Wide', { q: 'SD', res: '720 x 576' })], scanned: [], build: qb, newId });
  ok(m3.channels[0].q === 'SD' && m3.channels[0].res === '720 x 576', 'a size read in the scan itself replaces the old one');
  const old = { ...m3.channels[0], res: '720 x 576', q: 'SD' }; delete old.resSrc;                 /* a made-up size of an old list */
  const m4 = mergeScan({ channels: [old], sat, found: [svc(TP1, 1, 'Wide', { q: 'HD' })], scanned: [], build: qb, newId });
  ok(m4.channels[0].q === 'HD', 'a size nobody read or decoded does not hold a channel at SD');
}

console.log(`\nPassed ${pass}, failed ${fail.length}`);
if (fail.length) process.exitCode = 1;
