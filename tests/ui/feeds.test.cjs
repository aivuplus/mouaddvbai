/* Feed keys (design/src/feeds.js). Run: node tests/ui/feeds.test.cjs
   Test data only: invented keys and frequencies. No real feed key is used. */
const path = require('path');
const F = require(path.join(__dirname, '..', '..', 'design', 'src', 'feeds.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

/* ---------- 1. keys ---------- */
ok(F.feedKeyNormalize('112233445566') === '11223366445566FF', '12 digits get checksum bytes');
ok(F.feedKeyNormalize('11 22 33 44 55 66 77 88') === '1122334455667788', '16 digits kept exactly (no checksum rewrite)');
ok(F.feedKeyNormalize('11:22:33') === null, 'too short refused');

/* ---------- 2. one post, several layouts ---------- */
let f = F.feedParsePost(['Feed Test One', '7.0°E 11554 H 7200', 'KEY: 11 22 33 66 44 55 66 FF'], 1000, 5);
ok(f.length === 1 && f[0].pos === 70 && f[0].freq === 11554 && f[0].pol === 'H' && f[0].sr === 7200 && f[0].key === '11223366445566FF' && f[0].name === 'Feed Test One', 'name, position, tp, key');
f = F.feedParsePost(['11554 H 7200', 'BISS: 112233445566'], 1000, 5);
ok(f.length === 1 && f[0].pos === null && f[0].key === '11223366445566FF' && f[0].name === 'Feed 11554 H', 'no position, 12-digit key, default name');
f = F.feedParsePost(['30.0W 10845 V 30000', '1122334455667788'], 1, 1);
ok(f[0].pos === -300 && f[0].pol === 'V' && f[0].key === '1122334455667788', 'west is negative; bare hex line is a key');
f = F.feedParsePost(['Match A', '13.0E 10801 H 7200', 'Key 1122334455667788', 'Match B 4:2:2', '13.0E 10811 V 7200', 'Key AABBCCDDEEFF0011'], 1, 1);
ok(f.length === 2 && f[0].key === '1122334455667788' && f[1].key === 'AABBCCDDEEFF0011' && f[1].name === 'Match B 4:2:2' && f[1].fmt === '4:2:2', 'two feeds in one post, each its own key');
f = F.feedParsePost(['11554 H'], 1, 1);
ok(f.length === 1 && f[0].sr === 0 && f[0].key === '', 'feed without symbol rate and without key');
f = F.feedParsePost(['شفرة 11 22 33 44 55 66 77 88'], 1, 1);
ok(f.length === 0, 'a key line with no transponder before it adds nothing');
f = F.feedParsePost(['7,0°E 11554 H 7200', 'KEY 1122334455667788'], 1, 1);
ok(f[0].pos === 70, 'decimal comma');

f = F.feedParsePost(['Feed 10801 H', '13.0E 10801 H 7200', 'KEY AABBCCDDEEFF0011'], 1, 1);
ok(f.length === 1 && f[0].pos === 130 && f[0].sr === 7200 && f[0].key === 'AABBCCDDEEFF0011' && f[0].name === 'Feed 10801 H', 'a name line that looks like a transponder is not a second feed');
f = F.feedParsePost(['11554 H 7200', 'KEY 1122334455667788', '11554 H 7200', 'KEY AABBCCDDEEFF0011'], 1, 1);
ok(f.length === 2 && f[1].key === 'AABBCCDDEEFF0011', 'same transponder twice with two keys: two feeds');

/* ---------- 3. relay answer: newest first, one per transponder ---------- */
const relay = { ok: true, now: 3000, posts: [
  { id: 3, ts: 3000, text: 'New\n7.0E 11554 H 7200\nKEY AABBCCDDEEFF0011' },
  { id: 2, ts: 2000, text: 'Old\n7.0E 11554 H 7200\nKEY 1122334455667788' },
  { id: 1, ts: 1000, text: 'Other\n13.0E 10801 H 7200\nKEY 0011223344556677' },
] };
const list = F.feedsFromRelay(relay);
ok(list.length === 2 && list[0].key === 'AABBCCDDEEFF0011' && list[1].freq === 10801, 'newest post of a transponder wins, others kept');
let threw = false; try { F.feedsFromRelay({ ok: false }); } catch (e) { threw = true; }
ok(threw, 'refused answer throws');

/* ---------- 4. matching ---------- */
ok(F.feedFor(list, 11556, 'H', 70)?.key === 'AABBCCDDEEFF0011', '±3 MHz');
ok(F.feedFor(list, 11558, 'H', 70) === null, 'outside 3 MHz');
ok(F.feedFor(list, 11554, 'V', 70) === null, 'other polarization');
ok(F.feedFor(list, 11554, 'H', 192) === null, 'other satellite');
ok(F.feedFor(list, 11554, 'H', 72) !== null, 'position within 0.3°');
const noPos = F.feedsFromRelay({ ok: true, posts: [{ id: 9, ts: 9, text: '11554 H 7200\nKEY 1122334455667788' }] });
ok(F.feedFor(noPos, 11554, 'H', 192) !== null && F.feedFor(noPos, 11554, 'H', -300) !== null, 'post without position fits any satellite');
ok(F.feedAnyFor(F.feedsFromRelay({ ok: true, posts: [{ id: 1, ts: 1, text: '11554 H' }] }), 11554, 'H', 70) !== null && F.feedFor(F.feedsFromRelay({ ok: true, posts: [{ id: 1, ts: 1, text: '11554 H' }] }), 11554, 'H', 70) === null, 'feed without key is listed, not used');

/* ---------- 5. which key wins ---------- */
const feed = { key: 'AABBCCDDEEFF0011', ts: 2000 };
ok(F.feedChoice({ key: null }, feed).use === 'feed', 'only the feed');
ok(F.feedChoice({ key: { key: '1122334455667788' }, score: 45 }, null).use === 'user', 'only your key');
ok(F.feedChoice({ key: null }, null).use === null, 'none');
ok(F.feedChoice({ key: { key: '1122334455667788', savedAt: new Date(3000e3).toISOString() }, score: 45 }, feed).use === 'user', 'your key typed after the post wins');
ok(F.feedChoice({ key: { key: '1122334455667788', savedAt: new Date(1000e3).toISOString() }, score: 100 }, feed).use === 'feed', 'a newer post beats an older key, even a hand-linked one');
ok(F.feedChoice({ key: { key: '1122334455667788' }, score: 100 }, feed).use === 'user', 'old hand-linked key without date: kept');
ok(F.feedChoice({ key: { key: '1122334455667788' }, score: 45 }, feed).use === 'feed', 'old transponder key without date: the post wins');
ok(F.feedChoice({ key: { key: 'aabb ccdd eeff 0011' }, score: 45 }, feed).use === 'user', 'same key: yours is shown');
ok(F.feedChoice({ key: null, ambiguous: [1, 2] }, feed).use === 'feed', 'your keys conflict: the feed is used');

/* ---------- 6. scanning a feed ---------- */
ok(F.feedScanTries({ sr: 7500 }).length === 2 && F.feedScanTries({ sr: 7500 })[0].sr === 7500, 'posted rate: S2 then S');
ok(F.feedScanTries({ sr: 0 })[0].sr === 7200 && F.feedScanTries({ sr: 0 }).length === F.FEED_COMMON_SR.length + 1, 'no rate: the usual feed rates');
const sats = [{ id: 's1', pos: 7, dir: 'E' }, { id: 's2', pos: 30, dir: 'W' }];
ok(F.feedSatFor({ pos: 70 }, sats)?.id === 's1' && F.feedSatFor({ pos: -300 }, sats)?.id === 's2' && F.feedSatFor({ pos: 192 }, sats) === null && F.feedSatFor({ pos: null }, sats) === null, 'satellite of a feed');
ok(F.feedPosText(-300) === '30.0°W' && F.feedPosText(70) === '7.0°E', 'position text');
ok(F.feedKeyId({ id: 7, freq: 11554, pol: 'H' }) === 'feed:7:11554H', 'engine key id');

console.log(`Passed ${pass}, failed ${fail.length}`);
process.exitCode = fail.length ? 1 : 0;
