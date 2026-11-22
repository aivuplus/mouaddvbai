/* .ini transponder lists from other Windows DVB programs (design/src/satini.js). Test data only. */
const path = require('path');
const { parseSatIni, iniPosition, satToIni } = require(path.join(__dirname, '..', '..', 'design', 'src', 'satini.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

ok(iniPosition('3300') === -30 && iniPosition('0130') === 13 && iniPosition('0192') === 19.2, 'positions: 3300=30W, 0130=13E, 0192=19.2E');
ok(iniPosition('30W') === -30 && iniPosition('7.0E') === 7, 'positions written with E/W');
ok(iniPosition('abc') === null && iniPosition('9999') === null, 'bad positions refused');

const hispasat = `[SATTYPE]
1=3300
2=Hispasat 30W-5/30W-6 (30.0W)

[DVB]
0=4
1=10730,V,27500,34
2=11222,H,30000,34,DVB-S2,8PSK
3=11382,H,30000,56,S2,8PSK
; a comment line
4=12000,X,27500,34
`;
const [s] = parseSatIni(hispasat, 'Hispasat.ini');
ok(s.lon === -30, '30W read from [SATTYPE]');
ok(s.name === 'Hispasat 30W-5/30W-6', 'name without the trailing (30.0W)');
ok(s.tps.length === 3, 'three valid transponders (bad polarization skipped)');
const t1 = s.tps.find(p => p.freq === 10730), t2 = s.tps.find(p => p.freq === 11222), t3 = s.tps.find(p => p.freq === 11382);
ok(t1 && t1.pol === 'V' && t1.sr === 27500 && t1.fec === '3/4' && t1.std === 'DVB-S' && t1.mod === 'QPSK', 'DVB-S line: 10730 V 27500 3/4 QPSK');
ok(t2 && t2.std === 'DVB-S2' && t2.mod === '8PSK' && t2.fec === '3/4', 'DVB-S2 line with 8PSK');
ok(t3 && t3.std === 'DVB-S2' && t3.fec === '5/6', '"S2" also means DVB-S2');

// No [SATTYPE]: the position comes from the file name (ProgDVB names files by position).
const [n] = parseSatIni('[DVB]\n0=1\n1=11727,V,27500,56\n', '0130.ini');
ok(n.lon === 13 && n.tps.length === 1 && n.name === '13.0°E', 'position from file name 0130.ini');

let threw = false; try { parseSatIni('[DVB]\n1=11727,V,27500,56\n', 'list.ini'); } catch (e) { threw = true; }
ok(threw, 'no position anywhere -> refused, never guessed');


/* export, then import again: same satellite and transponders */
const mine = { name: 'Hispasat', pos: 30, dir: 'W', tps: [
  { freq: 11222, pol: 'H', sr: 30000, fec: '3/4', std: 'DVB-S2', mod: '8PSK' },
  { freq: 10730, pol: 'V', sr: 27500, fec: '3/4', std: 'DVB-S', mod: 'QPSK' },
  { freq: 10730, pol: 'V', sr: 27500, fec: '3/4', std: 'DVB-S', mod: 'QPSK' },
  { freq: 12000, pol: 'H', sr: 27500, fec: 'Auto', std: 'DVB-S', mod: 'QPSK' }] };
const ini = satToIni(mine);
ok(/\[SATTYPE\]\r\n1=3300\r\n2=Hispasat \(30.0W\)/.test(ini) && ini.includes('0=3'), 'export: 30W written as 3300, duplicate left out');
const [back] = parseSatIni(ini, 'x.ini');
ok(back.lon === -30 && back.name === 'Hispasat' && back.tps.length === 3, 'export reads back: position, name, 3 transponders');
const b2 = back.tps.find(p => p.freq === 11222);
ok(b2 && b2.std === 'DVB-S2' && b2.mod === '8PSK' && b2.fec === '3/4', 'export reads back: DVB-S2 8PSK 3/4');
ok(satToIni({ name: 'Astra', pos: 19.2, dir: 'E', tps: [{ freq: 11494, pol: 'H', sr: 22000, fec: '2/3', std: 'DVB-S', mod: 'QPSK' }] }).includes('1=0192'), 'export: 19.2E written as 0192');
if (fail.length) { console.log('\nFAIL ' + fail.length + ' / ' + (pass + fail.length)); process.exitCode = 1; }
console.log('Passed ' + pass);
