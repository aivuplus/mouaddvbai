/* BISS key rules (design/src/biss.js). Run: node tests/ui/biss.test.cjs
   Test data only: invented keys, frequencies and service ids. No real feed key is used. */
const path = require('path');
const B = require(path.join(__dirname, '..', '..', 'design', 'src', 'biss.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };
let seq = 0;
const newId = p => `${p}${++seq}`;

/* ---------- 1. key format ---------- */
const T1 = '112233445566', T1FULL = '11223366445566FF';
ok(B.bissCheck(T1).ok && B.bissCheck(T1).key === T1FULL, '12 digits get checksum bytes');
ok(B.bissCheck('aabbcc 112233').key === 'AABB CC11 2233'.replace(/ /g, '').slice(0, 6) + '31' + '112233' + '66', 'lower case accepted and normalized');
ok(B.bissCheck('11-22-33-44-55-66').ok, 'dashes accepted');
ok(B.bissCheck(T1FULL).ok && !B.bissCheck(T1FULL).warn, '16 digits with valid checksum');
ok(B.bissCheck('1122334455667788').ok && B.bissCheck('1122334455667788').warn, '16 digits with wrong checksum: usable, flagged');
ok(!B.bissCheck('11223344556').ok && B.bissCheck('11223344556').code === 'length', '11 digits refused');
ok(!B.bissCheck('11223344556G').ok && B.bissCheck('11223344556G').code === 'chars', 'non-hex refused (not silently dropped)');
ok(!B.bissCheck('').ok && B.bissCheck(null).code === 'empty', 'empty refused');
const b2 = B.bissCheck('00112233445566778899AABBCCDDEEFF');
ok(!b2.ok && b2.unsupported && b2.code === 'biss2', '32 digits = BISS2 (AES), reported as unsupported');

/* ---------- 2. identity readings ---------- */
ok(B.satposReadings('19.2E')[0] === 192 && B.satposReadings('30.0W')[0] === -300, 'satpos with E/W is exact');
const r3300 = B.satposReadings(3300);
ok(r3300.includes(-300) && r3300.includes(330), '3300 kept ambiguous: 30.0W (tenths, Enigma2) and 33.0E (hundredths)');
ok(B.satposReadings('-300').includes(-300), 'negative tenths = west');
ok(B.satposReadings('abc').length === 0, 'unreadable satpos ignored');
ok(B.freqMHz(11013) === 11013 && B.freqMHz(11013000) === 11013 && B.freqMHz('11.013') === 11013, 'frequency in MHz, kHz or GHz');
ok(B.polOf('h') === 'H' && B.polOf('Vertical') === 'V' && B.polOf(1) === 'V' && B.polOf('x') === null, 'polarization readings');
ok(B.idReadings('0x0100')[0] === 256 && B.idReadings(256)[0] === 256 && B.idReadings('1FF').includes(511), 'hex and decimal PIDs');
ok(B.idReadings('0100').includes(100) && B.idReadings('0100').includes(256), '"0100" may be decimal or hex: both kept');

/* ---------- 3. matching ---------- */
const sats = [
  { id: 'sA', name: 'Sat A', pos: 30, dir: 'W', tps: [{ id: 'tA1', freq: 11013, pol: 'H', sr: 7200 }, { id: 'tA2', freq: 11100, pol: 'V', sr: 27500 }] },
  { id: 'sB', name: 'Sat B', pos: 7, dir: 'E', tps: [{ id: 'tB1', freq: 11013, pol: 'H', sr: 7200 }] },
];
const chans = [
  { id: 'c1', name: 'Feed One', sat: 'sA', f: 11013, p: 'H', sid: 1, onid: 100, tsid: 7, vpid: 256, apid: 257 },
  { id: 'c2', name: 'Feed Two', sat: 'sA', f: 11013, p: 'H', sid: 2, onid: 100, tsid: 7, vpid: 512, apid: 513 },
  { id: 'c3', name: 'Other Sat', sat: 'sB', f: 11013, p: 'H', sid: 1, onid: 200, tsid: 9, vpid: 256, apid: 257 },
  { id: 'c4', name: 'Feed Four', sat: 'sA', f: 11100, p: 'V', sid: 4, onid: 0, tsid: 0, vpid: 256, apid: 0 },
];
const known = B.knownIds(chans, sats);
const ctx = id => { const ch = chans.find(c => c.id === id), sat = sats.find(s => s.id === ch.sat); return [ch, B.tpOfChannel(ch, sat), sat]; };
const score = (b, id) => B.bissScore(b, ...ctx(id), known);

ok(score({ key: T1, target: 'c1' }, 'c1').score === 100, 'hand link to the channel');
ok(score({ key: T1, target: 'c1' }, 'c2') === null, 'a key linked to another existing channel is not applied here');
ok(score({ key: T1, target: 'tA1' }, 'c2').how === 'target-tp', 'hand link to the transponder applies to its channels');
ok(score({ key: T1, target: 'tA1' }, 'c3') === null, 'transponder link does not leak to the same frequency on another satellite');
ok(score({ key: T1, pid: 256 }, 'c1') === null, 'PID alone never matches');
ok(score({ key: T1, pid: 256 }, 'c3') === null && score({ key: T1, pid: 256 }, 'c4') === null, 'PID alone never matches (any channel)');
ok(score({ key: T1, satpos: 3300 }, 'c1') === null, 'satpos alone never matches');
ok(score({ key: T1, sid: 1 }, 'c1') === null, 'SID alone never matches');
ok(score({ key: T1, frequency: 11013, polarity: 'H', pid: 256 }, 'c1').score === 70, 'PID + frequency + polarization');
ok(score({ key: T1, frequency: 11013, polarity: 'H', pid: 256, satpos: 3300 }, 'c3') === null, 'satpos 3300 fits 30W or 33E, not 7E: other satellite excluded');
ok(score({ key: T1, frequency: 11013, polarity: 'H', pid: 256, satpos: 3300 }, 'c1').score === 70, 'satpos 3300 consistent with the 30.0W satellite in the list');
ok(score({ key: T1, frequency: 11013, polarity: 'V', pid: 256 }, 'c1') === null, 'wrong polarization rules the key out');
ok(score({ key: T1, frequency: 11013, polarity: 'H', sid: 2 }, 'c2').score === 80, 'SID + frequency + polarization');
ok(score({ key: T1, frequency: 11013, polarity: 'H', sid: 2 }, 'c1') === null, 'other SID on the same transponder excluded');
ok(score({ key: T1, sid: 1, onid: 100, tsid: 7 }, 'c1').score === 85 && score({ key: T1, sid: 1, onid: 100, tsid: 7 }, 'c3') === null, 'DVB triplet');
ok(score({ key: T1, frequency: 11013, polarity: 'H', satpos: '30.0W' }, 'c1').how === 'transponder', 'frequency + polarization + satpos = whole transponder');
ok(score({ key: T1, frequency: 11013, polarity: 'H' }, 'c1') === null, 'frequency + polarization without satpos is not enough');
ok(score({ key: T1, target: 'gone-id', frequency: 11013, polarity: 'H', sid: 2 }, 'c2').score === 80, 'target that no longer exists: identity is used');
ok(score({ key: 'XYZ', target: 'c1' }, 'c1') === null, 'invalid key never applied');
ok(score({ key: T1, target: 'c1', status: 'disabled' }, 'c1') === null, 'disabled key never applied');
ok(score({ key: '00112233445566778899AABBCCDDEEFF', target: 'c1' }, 'c1') === null, 'BISS2 key never applied');

/* link survives a re-import with new ids */
const link = B.bissLinkFor('c2', chans, sats);
ok(link && link.kind === 'channel' && link.sid === 2 && link.pos === -300 && link.freq === 11013, 'link identity captured');
const reimported = chans.map(c => ({ ...c, id: c.id + '-new' }));
const known2 = B.knownIds(reimported, sats);
const c2n = reimported[1];
ok(B.bissScore({ key: T1, target: 'c2', link }, c2n, B.tpOfChannel(c2n, sats[0]), sats[0], known2)?.score === 90, 'after re-import (new ids) the key still finds its channel');
ok(B.bissScore({ key: T1, target: 'c2', link }, reimported[0], B.tpOfChannel(reimported[0], sats[0]), sats[0], known2) === null, '... and not its neighbour');

/* bissFor: best match, conflicts */
const [ch1, tp1, sat1] = ctx('c1');
let r = B.bissFor([{ id: 'k1', key: T1, target: 'tA1' }, { id: 'k2', key: 'AABBCCDDEEFF', target: 'c1' }], ch1, tp1, sat1, known);
ok(r.key && r.key.id === 'k2', 'channel link beats transponder link');
r = B.bissFor([{ id: 'k1', key: T1, target: 'c1' }, { id: 'k2', key: 'AABBCCDDEEFF', target: 'c1' }], ch1, tp1, sat1, known);
ok(!r.key && r.ambiguous.length === 2, 'two different keys with the same rank: none applied (conflict reported)');
r = B.bissFor([{ id: 'k1', key: T1, target: 'c1' }, { id: 'k2', key: T1FULL, target: 'c1' }], ch1, tp1, sat1, known);
ok(r.key, 'same key twice is not a conflict');
ok(!B.bissFor([], ch1, tp1, sat1, known).key, 'no keys: nothing applied');

/* bissResolve */
ok(B.bissResolve({ key: T1 }, chans, sats).state === 'unlinked', 'stored, not linked');
ok(B.bissResolve({ key: T1, target: 'nothing' }, chans, sats).state === 'unmatched', 'target missing from list: unmatched');
ok(B.bissResolve({ key: T1, target: 'c2' }, chans, sats).label === 'Feed Two', 'resolved to the channel');
ok(B.bissResolve({ key: 'zz' }, chans, sats).state === 'invalid', 'invalid');
ok(B.bissResolve({ key: '00112233445566778899AABBCCDDEEFF' }, chans, sats).state === 'unsupported', 'unsupported');
const rt = B.bissResolve({ key: T1, frequency: 11013, polarity: 'H', satpos: '30.0W' }, chans, sats);
ok(rt.state === 'matched' && rt.channels.length === 2, 'transponder key resolves to both channels of that transponder');

/* ---------- 3b. key of a scrambled T2-MI PID ---------- */
const T2SAT = { id: 'sW', name: 'Sat W', pos: 30, dir: 'W', tps: [
  { id: 'q1', freq: 11382, pol: 'H', t2mi: true, t2miPid: 2520 }, { id: 'q2', freq: 11382, pol: 'H', t2mi: true, t2miPid: 2521 }, { id: 'q3', freq: 11382, pol: 'H' }] };
const knownT = B.knownIds([], [T2SAT]);
const T2K = { id: 't1', key: T1, scope: 't2mi', target: 'q1' };
ok(B.bissForT2mi([T2K], T2SAT.tps[0], T2SAT, knownT).key?.id === 't1', 'T2-MI PID key linked to its transponder');
ok(!B.bissForT2mi([T2K], T2SAT.tps[1], T2SAT, knownT).key, 'not used for another T2-MI PID on the same frequency');
ok(!B.bissForT2mi([T2K], T2SAT.tps[2], T2SAT, knownT).key, 'not used without T2-MI');
const filePid = { id: 'f', key: T1, pid: 2521, frequency: 11382, polarity: 'H', satpos: 3300 };
ok(B.bissForT2mi([filePid], T2SAT.tps[1], T2SAT, knownT).key?.id === 'f', 'key file: PID = T2-MI PID + frequency + polarization + satpos');
ok(!B.bissForT2mi([{ ...filePid, satpos: '7.0E' }], T2SAT.tps[1], T2SAT, knownT).key, 'satpos of another satellite rules it out');
ok(!B.bissForT2mi([{ id: 'g', key: T1, pid: 2521 }], T2SAT.tps[1], T2SAT, knownT).key, 'PID alone is not enough');
ok(!B.bissForT2mi([T2K, { ...T2K, id: 't2', key: 'AABBCCDDEEFF' }], T2SAT.tps[0], T2SAT, knownT).key, 'two different T2-MI keys: none');
const chT = { id: 'x', name: 'Inner', sat: 'sW', f: 11382, p: 'H', sid: 414, onid: 8916, tsid: 1000, vpid: 301, apid: 302 };
ok(!B.bissFor([T2K], chT, T2SAT.tps[0], T2SAT, knownT).key, 'a T2-MI PID key is never sent as a program key');
ok(B.bissResolve(T2K, [], [T2SAT]).how === 't2mi' && B.bissResolve(T2K, [], [T2SAT]).label.includes('PID 2520'), 'resolved to the T2-MI transponder');
ok(B.bissBinding(T2K) !== B.bissBinding({ key: T1, target: 'q1' }), 'T2-MI key and program key on one transponder do not clash');
const SM = require(path.join(__dirname, '..', '..', 'design', 'src', 'scanmerge.js'));
ok(SM.streamKey(T2SAT.tps[0]) === 'tp2520' && SM.streamKey(T2SAT.tps[1]) === 'tp2521' && SM.streamKey({ t2mi: true, t2miPid: 4096 }) === 't', 'T2-MI PID is part of the stream key (4096 stays as before)');

/* ---------- 3c. SoftCam-style fixed-key text file (keys before T2-MI) ---------- */
let kf = 0; const kid = () => 'kf' + (++kf);
const KEYTXT = `; Fixed keys used to decrypt stream before TS-TS decapsulation
; SatPos Frequency Polarity PID KEY
3300 11382 H 2520 A1B2C316D4E5F6AF
3300 11382 H 2521 A1B2C316D4E5F6AF
3300 11653 H 301 10203060405060F0   # laSexta
3300 11502 V 801 1A2B3C814D5E6F1A
* * * 999 0A0B0C210D0E0F2A
3300 11382 H 2520 A1B2C316D4E5F6AF
bad line here
3300 11382 H 2524 00112233445566778899AABBCCDDEEFF`;
const kfr = B.bissImportKeyFile(KEYTXT, [], kid);
ok(kfr.added.length === 5, 'key file: 5 keys imported (got ' + kfr.added.length + ')');
ok(kfr.duplicates === 1, 'key file: repeated line skipped');
ok(kfr.invalid.length === 1, 'key file: malformed line reported');
ok(kfr.unsupported.length === 1, 'key file: 32-digit BISS2 line reported as unsupported');
const kA = kfr.added[0];
ok(kA.scope === 't2mi' && kA.pid === 2520 && kA.satpos === 3300 && kA.frequency === 11382 && kA.polarity === 'H' && kA.key === 'A1B2C316D4E5F6AF', 'key file record fields');
const kStar = kfr.added.find(x => x.pid === 999);
ok(kStar && kStar.satpos === undefined && kStar.frequency === undefined && kStar.polarity === undefined, 'key file: "*" fields left out');
/* the imported key matches a scanned T2-MI transponder with that PID */
const kfSat = { id: 'sW', name: 'W', pos: 30, dir: 'W', tps: [{ id: 'p0', freq: 11382, pol: 'H', t2mi: true, t2miPid: 2520 }, { id: 'p1', freq: 11382, pol: 'H', t2mi: true, t2miPid: 2524 }] };
ok(B.bissForT2mi(kfr.added, kfSat.tps[0], kfSat, B.knownIds([], [kfSat])).key?.pid === 2520, 'imported key file key matches its T2-MI PID transponder');
ok(!B.bissForT2mi(kfr.added, kfSat.tps[1], kfSat, B.knownIds([], [kfSat])).key, 'no imported key for a PID that is not in the file (2524 was unsupported)');
ok(B.bissResolve(kA, [], [kfSat]).state === 'matched', 'resolves against a T2-MI transponder');
let threwK = false; try { B.bissImportKeyFile('; only comments\n\n', [], kid); } catch (e) { threwK = e.message === 'shape'; }
ok(threwK, 'a file with no key lines is refused');

/* ---------- 4. import / export ---------- */
const file = { biss: [
  { id: 'x1', status: 'active', label: 'Feed A', key: '1122 3344 5566', target: '', satpos: 3300, frequency: 11013, polarity: 'H', pid: '0x0100', extra: { note: 'kept' }, provider: 'Test' },
  { id: 'x2', label: 'Bad', key: '12345' },
  { label: 'Aes', key: '00112233445566778899AABBCCDDEEFF' },
  { id: 'x3', label: 'Feed A again', key: '112233445566', satpos: 3300, frequency: 11013, polarity: 'H', pid: '0x0100' },
  'garbage',
  { id: 'x5', label: 'Clash', key: 'AABBCCDDEEFF', satpos: 3300, frequency: 11013, polarity: 'H', pid: '0x0100' },
  { label: '', key: 'a1b2c3d4e5f6', target: 'c4' },
] };
const imp = B.bissImport(file, [], newId);
ok(imp.added.length === 2, 'two keys imported (got ' + imp.added.length + ')');
ok(imp.duplicates === 1, 'exact duplicate skipped');
ok(imp.clashes.length === 1 && imp.clashes[0] === 'Clash', 'same channel with a different key reported as clash');
ok(imp.invalid.length === 2, 'invalid key and non-object record reported');
ok(imp.unsupported.length === 1, 'BISS2 key reported as unsupported');
const a = imp.added[0];
ok(a.id === 'x1' && a.status === 'active' && a.satpos === 3300 && a.frequency === 11013 && a.polarity === 'H' && a.pid === '0x0100', 'file fields kept as they were');
ok(a.extra && a.extra.note === 'kept' && a.provider === 'Test', 'unknown fields kept');
ok(a.key === T1FULL, 'key normalized');
ok(imp.added[1].label === 'Imported key' && imp.added[1].target === 'c4' && imp.added[1].status === 'unverified', 'missing label and status filled');
const again = B.bissImport(file, imp.added, newId);
ok(again.added.length === 0 && again.duplicates >= 2, 're-importing the same file adds nothing');
ok(B.bissImport([{ id: 'x1', key: 'ABCDEF123456', target: 'c2' }], imp.added, newId).added[0].id !== 'x1', 'colliding id replaced, record kept');
ok(B.bissImport({ keys: [{ key: T1 }] }, [], newId).added.length === 1 && B.bissImport([{ key: T1 }], [], newId).added.length === 1, 'other list shapes accepted');
let threw = false; try { B.bissImport({ nope: 1 }, [], newId); } catch (e) { threw = e.message === 'shape'; }
ok(threw, 'file without a key list refused');
const ex = B.bissExport(imp.added);
ok(ex.app === 'YOURINADVB' && ex.kind === 'biss' && Array.isArray(ex.biss), 'export keeps the same shape under the new name (old versions can import it)');
ok(Object.keys(ex.biss[0]).slice(0, 9).join(',') === 'id,status,label,key,target,satpos,frequency,polarity,pid', 'export field order');
ok(ex.biss[0].extra.note === 'kept' && ex.biss[0].provider === 'Test', 'export keeps unknown fields');
const round = B.bissImport(JSON.parse(JSON.stringify(ex)), [], newId);
ok(round.added.length === 2 && round.added[0].id === 'x1' && round.added[0].pid === '0x0100', 'export -> import round trip');

/* Abertis-style key lists: several T2-MI PIDs on one frequency, the place written only in the key's name */
{
  const K = 'A1B2C316D4E5F6AF', K2 = '10203060405060F0';
  const keys = [
    { id: 'k1', label: 'PID 2025 - 11222 H (SatPos 3300)', key: K },
    { id: 'k2', label: 'PID 2026 - 11222 H (SatPos 3300)', key: K },
    { id: 'k3', label: 'PID 2060 - 11222 H (SatPos 3300)', key: K2 },
    { id: 'k4', label: 'PID 2270 - 11302 H (SatPos 3300)', key: K2 },
    { id: 'k5', label: 'PID 2025 · 11222 H', key: K, sid: 77 },                       /* a program key: never a T2-MI key */
  ];
  const sat = { id: 'his', pos: -30 }, other = { id: 'ast', pos: 19.2 };
  const tp = { id: 't1', freq: 11223, pol: 'H' };
  const got = B.t2miKeysForTp(keys, tp, sat);
  ok(got.map(x => x.pid).join(',') === '2025,2026,2060', 'every T2-MI PID with a key on 11222 H is found (from the key names)');
  ok(B.t2miKeysForTp(keys, { id: 't2', freq: 11222, pol: 'V' }, sat).length === 0, 'other polarization: none');
  ok(B.t2miKeysForTp(keys, tp, other).length === 0, 'another satellite (SatPos 3300 = 30.0W): none');
  ok(B.t2miKeysForTp(keys, { ...tp, t2mi: true, t2miPid: 2025 }, sat).length === 0, 'an inner T2-MI transponder is not expanded again');
  const m = B.bissForT2mi(keys, { id: 'i1', freq: 11222, pol: 'H', t2mi: true, t2miPid: 2060 }, sat, new Set());
  ok(m.key && m.key.id === 'k3' && m.score === 80, 'the scan of PID 2060 gets the key named for PID 2060');
  ok(B.t2miLabelIdentity('PID 2522 - 11382 H (SatPos 3300)').freq === 11382 && !B.t2miLabelIdentity('Al Jazeera HD'), 'name parsing');
}

console.log(`Passed ${pass}, failed ${fail.length}`);
process.exitCode = fail.length ? 1 : 0;
