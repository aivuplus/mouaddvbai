/* OSCam Stream Relay helpers (design/src/screens/access.js). Test data only. */
const path = require('path');
Object.assign(global, { SCREENS: {}, AR: {}, CHG: {}, A: {}, NATIVE: false, S: { settings: {}, servers: [] }, ic: () => '', t: x => x, esc: x => x, pageHead: () => '', stateTag: () => '', document: { addEventListener() {} } });
const R = require(path.join(__dirname, '..', '..', 'design', 'src', 'screens', 'access.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

ok(JSON.stringify(R.relayCaids('098C, 098d;0x09C4 zz 0')) === JSON.stringify([0x098C, 0x098D, 0x09C4]), 'CAID list parsed (hex, 0x, separators, junk skipped)');
const conf = R.relayParseOscamConfig('[global]\nstream_relay_ctab = FFFF\n[streamrelay]\nstream_relay_enabled = 1\nstream_relay_port = 18000\nstream_relay_ctab = 098C, 098D\nstream_relay_ctab = 09C4');
ok(conf.enabled === true && conf.port === 18000 && JSON.stringify(conf.caids) === JSON.stringify([0x098C, 0x098D, 0x09C4]), 'OSCam Stream Relay section imports enabled, port, and merged CAIDs only');
const disabled = R.relayParseOscamConfig('[streamrelay]\nstream_relay_enabled = 0\nstream_relay_port = 70000');
ok(disabled.enabled === false && disabled.port === null && disabled.caids.length === 0, 'disabled relay imports safely and invalid ports are ignored');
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

const astra = () => ({ pos: 19.2, dir: 'E' });
const list = '1:0:19:EF10:421:85:C00000:0:0:0:\r\n# comment\n1:0:19:1:2:85:C00000:0:0:0:\n';
const w = R.relayWhitelist(list, [sky, { ...sky, sid: 5 }], astra);
ok(w.matched.length === 1 && w.matched[0] === sky && w.lines === 2 && w.missing === 1, 'whitelist_streamrelay: matching channel found, missing line counted');
ok(R.relayWhitelist(list, [sky], () => ({ pos: 13, dir: 'E' })).matched.length === 0, 'whitelist: same ids on another satellite do not match');

console.log(`Passed ${pass}, failed ${fail.length}`);
if (fail.length) process.exitCode = 1;
