/* Multistream (ISI / PLS) and T2-MI from the interface: transponder editor, manual scan, scan log, saved
   channels and the tune request. Fake app, invented values. Run: node tests/ui/multistream-ui.cjs */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

(async () => {
  const b = await chromium.launch();
  const p = await b.newPage({ viewport: { width: 1366, height: 860 } });
  const errs = []; p.on('pageerror', e => errs.push(e.message));
  await p.addInitScript(() => {
    const ls = []; window.__sent = [];
    window.chrome = { webview: { postMessage: m => window.__sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => ls.push(f) } };
    window.__recv = m => ls.forEach(f => f({ data: m })); window.__NOVA_STATE = null;
  });
  await p.goto(URL_); await p.waitForTimeout(250);
  const recv = m => p.evaluate(m => window.__recv(m), m);
  const last = cmd => p.evaluate(c => window.__sent.filter(m => m.cmd === c).at(-1), cmd);
  await recv({ evt: 'devices', tuners: [{ index: 0, name: 'TBS 6902 DVBS/S2 Tuner A', maker: 'TurboSight (TBS)' }] });
  await recv({ evt: 'opened', name: 'TBS 6902 DVBS/S2 Tuner A', capabilities: { rawDiseqc: true, dvbs2Params: true, extension: 'tbs' } });

  /* transponder editor */
  await p.evaluate(() => { const s = S.sats[0]; S.selSat = s.id; go('satellites'); });
  await p.click('[data-act="tp-add"]');
  await p.fill('#f-freq', '12671'); await p.selectOption('#f-pol', 'V'); await p.fill('#f-sr', '30000');
  await p.selectOption('#f-std', 'DVB-S2'); await p.selectOption('#f-mod', '8PSK');
  await p.fill('#f-isi', '300'); await p.click('.modal-foot .btn.primary');
  ok((await p.textContent('.modal')).includes('Stream ID is a number from 0 to 255'), 'a wrong stream ID is refused with a reason');
  await p.fill('#f-isi', '3'); await p.selectOption('#f-t2mi', '1'); await p.fill('#f-plp', '0');
  await p.click('.modal-foot .btn.primary');
  const tp = await p.evaluate(() => S.sats[0].tps.find(x => x.freq === 12671));
  ok(tp && tp.isi === 3 && tp.t2mi === true && tp.plp === 0 && tp.t2miPid === 4096, 'transponder saved with stream ID, T2-MI, PID and PLP: ' + JSON.stringify(tp));
  ok((await p.textContent('.tbl')).includes('MIS 3 · T2-MI PLP 0'), 'the table shows the stream');
  /* a second PLP on the same frequency is another transponder, not a duplicate */
  await p.click('[data-act="tp-add"]');
  await p.fill('#f-freq', '12671'); await p.selectOption('#f-pol', 'V'); await p.fill('#f-sr', '30000');
  await p.selectOption('#f-std', 'DVB-S2'); await p.fill('#f-isi', '3'); await p.selectOption('#f-t2mi', '1'); await p.fill('#f-plp', '1');
  await p.click('.modal-foot .btn.primary');
  ok(await p.evaluate(() => S.sats[0].tps.filter(x => x.freq === 12671).length === 2), 'PLP 1 on the same frequency is accepted');

  /* manual scan with T2-MI */
  await p.evaluate(() => { go('scan'); scan.mode = 'manual'; scan.sat = S.sats[0].id; refresh(); });
  await p.fill('#f-mf', '12671'); await p.selectOption('#f-mp', 'V'); await p.fill('#f-ms', '30000');
  await p.selectOption('#f-mstd', 'DVB-S2'); await p.selectOption('#f-mmod', '8PSK');
  await p.fill('#f-misi', '3'); await p.selectOption('#f-mt2', '1'); await p.fill('#f-mplp', '0');
  await p.evaluate(() => { window.__sent.length = 0; });
  await p.click('[data-act="scan-start"]');
  const sc = await last('scan');
  ok(sc && sc.tune.std === 'DVB-S2' && sc.tune.mod === '8PSK' && sc.tune.isi === 3 && sc.tune.t2mi === true && sc.tune.t2miPid === 4096 && sc.tune.t2miPlp === 0, 'scan asks the engine for stream 3 with T2-MI PLP 0: ' + JSON.stringify(sc?.tune));
  await recv({ evt: 'scanResult', id: 0, locked: true, complete: true, stream: 'ok', t2mi: { pid: 4096, plp: 0, plps: [0, 1], frames: 900, ts: 50000, crcErrors: 0 }, services: [
    { sid: 1001, tsid: 1, onid: 8916, name: 'Test Uno', serviceType: 1, freeToAir: true, streams: [{ pid: 101, kind: 'video', codec: 'H.264' }, { pid: 102, kind: 'audio', codec: 'AAC' }] }] });
  const log = await p.textContent('.main');
  ok(log.includes('[MIS 3 · T2-MI PLP 0]') && log.includes('T2-MI: PLP 0') && log.includes('0, 1'), 'scan log shows the stream and the PLPs found');
  await p.click('[data-act="scan-save"]');
  const ch = await p.evaluate(() => S.channels.find(c => c.name === 'Test Uno'));
  ok(ch && ch.sk === 'i3t0', 'the channel keeps its stream');
  ok(await p.evaluate(() => { const c = S.channels.find(x => x.name === 'Test Uno'); const t = tpOf(c); return t && t.plp === 0 && t.t2mi; }), 'the channel finds its own PLP transponder, not the other one');

  /* playing it sends the same stream settings */
  await p.evaluate(() => { window.__sent.length = 0; go('live'); tune(S.channels.find(c => c.name === 'Test Uno').id); });
  await p.waitForTimeout(150);
  const tu = await last('tune');
  ok(tu && tu.isi === 3 && tu.t2mi === true && tu.t2miPlp === 0, 'tuning the channel sends stream ID and T2-MI: ' + JSON.stringify(tu && { isi: tu.isi, t2mi: tu.t2mi, plp: tu.t2miPlp }));
  /* driver without the setting: said plainly */
  await p.evaluate(() => { go('scan'); scan.mode = 'manual'; refresh(); });
  await p.click('[data-act="scan-start"]');
  await recv({ evt: 'scanResult', id: 0, locked: false, complete: false, stream: 'unsupported', services: [] });
  ok((await p.textContent('.main')).includes('the driver has no stream ID setting'), 'a driver without stream ID support is reported in the scan log');
  /* Enigma2 satellites.xml: multistream and T2-MI transponders are read, not skipped */
  const xt = await p.evaluate(() => parseSatXml(`<satellites><sat name="30.0W Test" flags="0" position="-300">
    <transponder frequency="12671000" symbol_rate="30000000" polarization="1" fec_inner="3" system="1" modulation="2" is_id="3" pls_mode="1" pls_code="8192" t2mi_plp_id="0" t2mi_pid="4096"/>
    <transponder frequency="12671000" symbol_rate="30000000" polarization="1" fec_inner="3" system="1" modulation="2" is_id="3" pls_mode="1" pls_code="8192" t2mi_plp_id="1"/></sat></satellites>`)[0].tps);
  ok(xt.length === 2 && xt[0].isi === 3 && xt[0].pls === 'Gold' && xt[0].plsCode === 8192 && xt[0].t2mi && xt[1].plp === 1, 'satellites.xml: stream ID, PLS and T2-MI PLP read: ' + JSON.stringify(xt[0]));
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await b.close();
  console.log(`\nPassed ${pass}, failed ${fail.length}`);
  process.exit(fail.length ? 1 : 0);
})();
