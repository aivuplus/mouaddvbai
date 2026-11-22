/* decapPidForTp: auto-detect a T2-MI (Abertis) transponder from an imported decap-key file. Test data only. */
const path = require('path');
const B = require(path.join(__dirname, '..', '..', 'design', 'src', 'biss.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

// A 30W satellite (Hispasat) and a 16E satellite, as the app stores them.
const sat30w = { id: 's1', pos: 30, dir: 'W', tps: [] };
const sat16e = { id: 's2', pos: 16, dir: 'E', tps: [] };
// One line imported from a DecapKeys file: "3300 11382 H 2520 <key>"
const keys = [{ id: 'k1', scope: 't2mi', key: 'A1B2C316D4E5F6AF', satpos: 3300, frequency: 11382, polarity: 'H', pid: 2520 }];

ok(B.decapPidForTp(keys, { freq: 11382, pol: 'H' }, sat30w) === 2520, '30W 11382 H -> PID 2520 from the key file');
ok(B.decapPidForTp(keys, { freq: 11383, pol: 'H' }, sat30w) === 2520, 'within frequency tolerance still matches');
ok(B.decapPidForTp(keys, { freq: 11382, pol: 'V' }, sat30w) === null, 'wrong polarity -> no match');
ok(B.decapPidForTp(keys, { freq: 11222, pol: 'H' }, sat30w) === null, 'different frequency -> no match');
ok(B.decapPidForTp(keys, { freq: 11382, pol: 'H' }, sat16e) === null, 'same freq+pol on another satellite (16E) -> no match');
ok(B.decapPidForTp(keys, { freq: 11382, pol: 'H', t2mi: true }, sat30w) === null, 'already-flagged transponder -> left alone');
ok(B.decapPidForTp([], { freq: 11382, pol: 'H' }, sat30w) === null, 'no keys -> no flagging');
ok(B.decapPidForTp([{ id: 'k2', scope: 't2mi', key: 'A1B2C316D4E5F6AF', frequency: 11382, polarity: 'H' }], { freq: 11382, pol: 'H' }, sat30w) === null, 'key without a PID -> no match (never guess)');

// Encryption system names (from the PMT CA descriptors).
ok(B.caSystemName(0x0500) === 'Viaccess' && B.caSystemName(0x0B01) === 'Conax' && B.caSystemName(0x1802) === 'Nagravision', 'common CA systems are named');
ok(B.caSystemName(0x2600) === 'BISS' && B.caSystemName(0x2610) === 'BISS-E', 'BISS and BISS-E');
ok(B.caSystemName(0x4AE1) === 'DRE-Crypt', 'DRE-Crypt');
ok(B.caSystemName(0x7777) === '0x7777', 'unknown system shown as its ID, never guessed');
ok(B.caSystemsLabel([0x0500, 0x0501, 0x1800]) === 'Viaccess / Nagravision', 'each name once');
ok(B.caSystemsLabel([]) === '' && B.caSystemsLabel(undefined) === '', 'no systems -> empty');

if (fail.length) { console.log('\nFAIL ' + fail.length + ' / ' + (pass + fail.length)); process.exitCode = 1; }
console.log('Passed ' + pass);
