/* Enigma2 receiver helpers (design/src/enigma2.js). Test data only, no receiver. */
const path = require('path');
global.ICONS = {}; global.SIDE = [['recordings']]; global.VIEWS = []; global.SCREENS = {}; global.A = {}; global.CHG = {}; global.NATIVE = false; global.document = { addEventListener() {} };
const E = require(path.join(__dirname, '..', '..', 'design', 'src', 'enigma2.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

ok(E.e2Sid('1:0:19:3EC:50DC:16E:A00000:0:0:0:') === 1004, 'SID from a DVB service reference (hex 4th field)');
ok(E.e2Sid('1:0:1:1F4:7E4:2:11A0000:0:0:0:') === 500, 'SID 1F4 = 500');
ok(E.e2Sid('garbage') === 0, 'no SID in a bad reference');
ok(E.e2StreamOf('4097:0:1:0:0:0:0:0:0:0:http%3a//example.com/live.ts:My IPTV') === 'http://example.com/live.ts', 'IPTV service URL decoded');
ok(E.e2StreamOf('1:0:19:3EC:50DC:16E:A00000:0:0:0:') === '', 'a DVB service is not an IPTV link');
ok(E.e2StreamOf('5002:0:1:0:0:0:0:0:0:0:file%3a//etc/passwd:x') === '', 'only network schemes are accepted');
ok(E.e2StreamUrl({ host: '192.168.1.20', stream: 8001 }, '1:0:19:3EC:50DC:16E:A00000:0:0:0:') === 'http://192.168.1.20:8001/1:0:19:3EC:50DC:16E:A00000:0:0:0:', 'stream address without login');
ok(E.e2StreamUrl({ host: '10.0.0.5', stream: 8002, user: 'root', pass: 'p@ss:1' }, '1:0:1:1:1:1:1:0:0:0:') === 'http://root:p%40ss%3A1@10.0.0.5:8002/1:0:1:1:1:1:1:0:0:0:', 'login escaped in the address');
const bq = E.e2ParseBouquets(JSON.stringify({ bouquets: [['1:7:1:0:0:0:0:0:0:0:FROM BOUQUET "userbouquet.fav.tv" ORDER BY bouquet', 'Favourites'], ['', 'empty'], 'bad'] }));
ok(bq.length === 1 && bq[0].name === 'Favourites', 'bouquets parsed, bad entries skipped');
const sv = E.e2ParseServices(JSON.stringify({ services: [
  { servicename: 'A', servicereference: '1:0:19:1:1:1:1:0:0:0:' }, { servicename: '--- Sport ---', servicereference: '1:64:1:0:0:0:0:0:0:0:' },
  { servicename: 'IP', servicereference: '4097:0:1:0:0:0:0:0:0:0:http%3a//x/y.ts:IP' }, { servicename: 'no ref' }] }));
ok(sv.length === 2 && sv[0].name === 'A' && sv[1].iptv === true, 'services parsed: markers and empty refs skipped, IPTV marked');
ok(E.e2ParseBouquets('not json').length === 0 && E.e2ParseServices('<xml/>').length === 0, 'bad answers give empty lists');
ok(E.E2_KEYS.ok === 352 && E.E2_KEYS[0] === 11 && E.E2_KEYS[1] === 2 && E.E2_KEYS.power === 116 && E.E2_KEYS.red === 398, 'remote key codes match Enigma2 (KEY_*)');

/* the receiver's lists: all channels, satellites, providers; entries that open another list */
ok(E.e2IsDir('1:7:1:0:0:0:0:0:0:0:(type == 1) FROM SATELLITES ORDER BY satellitePosition') && !E.e2IsDir('1:0:19:3EC:50DC:16E:A00000:0:0:0:') && !E.e2IsDir('1:64:1:0:0:0:0:0:0:0:'), 'a satellite/provider entry opens a list, a channel or a marker does not');
ok(/FROM SATELLITES/.test(E.e2RootRef('sat', 'tv')) && /^1:7:1:/.test(E.e2RootRef('all', 'tv')) && /^1:7:2:.*type == 2/.test(E.e2RootRef('prov', 'radio')) && /FROM PROVIDERS/.test(E.e2RootRef('prov', 'radio')), 'root lists for all channels, satellites and providers, TV and radio');
const dirs = E.e2ParseServices(JSON.stringify({ services: [{ servicename: 'Astra 19.2E', servicereference: '1:7:1:0:0:0:0:0:0:0:(type == 1) FROM SATELLITES WHERE satellitePosition == 192' }] }));
ok(dirs.length === 1 && dirs[0].dir === true, 'a satellite in the list is marked as a folder');
ok(E.e2MovieUrl({ host: '192.168.1.20', port: 80, user: 'root', pass: 'x y' }, '/media/hdd/movie/a b.ts') === 'http://root:x%20y@192.168.1.20:80/file?file=%2Fmedia%2Fhdd%2Fmovie%2Fa%20b.ts', 'a recording is played over the web interface, login and path escaped');

const sats = E.e2ParseSatellites(JSON.stringify({ satellites: [{ service: '1:7:1:0:0:0:0:0:0:0:(type == 1) FROM SATELLITES WHERE satellitePosition == 3300', name: 'Hispasat (30.0W)' }] }));
ok(sats.length === 1 && sats[0].dir && /3300/.test(sats[0].ref) && E.e2ParseSatellites('x').length === 0, '/api/getsatellites as folders; bad answer gives nothing');

ok(E.e2Name('<n/a>', '1:7:1:0:0:0:0:0:0:0:(type == 1) FROM SATELLITES WHERE satellitePosition == 3300 ORDER BY name') === '30.0°W'
  && E.e2Name('<n/a>', '1:7:1:0:0:0:0:0:0:0:(type == 1) FROM SATELLITES WHERE satellitePosition == 130') === '13.0°E'
  && E.e2Name('<n/a>', '1:7:1:0:0:0:0:0:0:0:(type == 1) FROM PROVIDERS WHERE provider_name == "Abertis" ORDER BY name') === 'Abertis'
  && E.e2Name('SIC', '1:0:1:1:1:1:1:0:0:0:') === 'SIC', 'unnamed folders named from their reference');

console.log(`Passed ${pass}, failed ${fail.length}`);
if (fail.length) process.exitCode = 1;
