/* OSCam Stream Relay helpers (design/src/screens/access.js). Test data only. */
const path = require('path');
Object.assign(global, { SCREENS: {}, AR: {}, CHG: {}, A: {}, NATIVE: false, S: { settings: {}, servers: [] }, ic: () => '', t: x => x, esc: x => x, pageHead: () => '', stateTag: () => '', document: { addEventListener() {} } });
const R = require(path.join(__dirname, '..', '..', 'design', 'src', 'screens', 'access.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

ok(JSON.stringify(R.relayCaids('098C, 098d;0x09C4 zz 0')) === JSON.stringify([0x098C, 0x098D, 0x09C4]), 'CAID list parsed (hex, 0x, separators, junk skipped)');
const cfg = { ...R.RELAY_DEF, on: true };
const sky = { sid: 0xEF10, tsid: 0x421, onid: 0x85, svcType: 0x19, caids: [0x098C, 0x1833] };
ok(R.relayFor(sky, cfg) === true, 'a Sky ICAM channel (098C) goes through Stream Relay');
ok(R.relayFor({ ...sky, caids: [0x0500] }, cfg) === false, 'another CA system plays directly');
ok(R.relayFor({ ...sky, relay: false }, cfg) === false && R.relayFor({ caids: [], relay: true }, cfg) === true, 'the channel choice wins (never / always)');
ok(R.relayFor(sky, { ...cfg, on: false }) === false, 'off: nothing goes through Stream Relay');
ok(R.relayRef(sky, { pos: 19.2, dir: 'E' }) === '1:0:19:EF10:421:85:C00000:0:0:0:', 'Enigma2 reference: Astra 19.2E namespace C00000');
ok(R.relayRef({ sid: 1, tsid: 1, onid: 1 }, { pos: 5, dir: 'W' }) === '1:0:1:1:1:1:DDE0000:0:0:0:', '5W namespace DDE0000, type 1 by default');
global.S.settings.relay = { on: true, host: ' 192.168.1.5 ', port: 18000, src: 8002, caids: '098C' };
const f = R.relayField(sky, { pos: 19.2, dir: 'E' });
ok(f && f.host === '192.168.1.5' && f.port === 18000 && f.sourcePort === 8002 && f.ref.startsWith('1:0:19:EF10:'), 'play message field from the settings');
ok(R.relayField({ ...sky, caids: [0x0500] }, null) === null, 'no field for a direct channel');

console.log(`Passed ${pass}, failed ${fail.length}`);
if (fail.length) process.exitCode = 1;
