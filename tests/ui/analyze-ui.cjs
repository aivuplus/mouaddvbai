/* "Abertis preset" and "Analyze stream" in the scan screen. Fake app, invented values. Run: node tests/ui/analyze-ui.cjs */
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
  await p.evaluate(() => { go('scan'); scan.mode = 'manual'; refresh(); });
  await p.click('[data-act="scan-abertis"]');
  const v = await p.evaluate(() => ({ f: scan.mf, p: scan.mp, s: scan.ms, std: scan.mstd, mod: scan.mmod, fec: scan.mfec, t2: scan.mt2 }));
  ok(v.f === '11342' && v.p === 'H' && v.s === '30000' && v.std === 'DVB-S2' && v.mod === '8PSK' && v.fec === '3/4', 'preset fills the tuning values: ' + JSON.stringify(v));
  ok(v.t2 === '', 'the preset does not assume T2-MI');
  await p.evaluate(() => { window.__sent.length = 0; });
  await p.click('[data-act="scan-analyze"]');
  const an = await last('analyze');
  ok(an && an.tune.freqMHz === 11342 && an.tune.fec === '3/4' && an.tune.mod === '8PSK' && an.tune.t2mi !== true, 'analyze asks for the plain transponder: ' + JSON.stringify(an?.tune));
  ok((await p.textContent('#an-box')).includes('Analyzing'), 'running state shown');
  await recv({ evt: 'analyzeResult', id: 'an', locked: false, seconds: 4, bytes: 0, packets: 0, pat: false, sdt: false, pids: [], t2mi: [] });
  ok((await p.textContent('#an-box')).includes('did not lock'), 'no lock is reported plainly');
  await p.click('[data-act="scan-analyze"]');
  await recv({ evt: 'analyzeResult', id: 'an', locked: true, seconds: 8, bytes: 8000000, packets: 42553, pat: false, sdt: false,
    pids: [{ pid: 4096, name: '', packets: 40000, scrambled: 0 }, { pid: 500, name: '', packets: 100, scrambled: 100 }],
    t2mi: [{ pid: 4096, packets: 900, frames: 800, crcErrors: 0, plp: 0, plps: [0, 1], innerPackets: 30000, pat: true, sdt: true, innerPids: [{ pid: 0x100, name: '', packets: 20000, scrambled: 20000 }, { pid: 0, name: 'PAT', packets: 50, scrambled: 0 }] }] });
  const txt = await p.textContent('#an-box');
  ok(txt.includes('T2-MI') && txt.includes('4096') && txt.includes('0, 1'), 'T2-MI finding with PLPs shown');
  ok(txt.includes('Scrambled 100%') && txt.includes('Clear'), 'encryption shown per PID from counted flags');
  ok(txt.includes('8,000') || txt.includes('8000'), 'bitrate computed from measured bytes');
  await p.evaluate(() => { window.__sent.length = 0; });
  await p.click('[data-act="scan-inner"]');
  const sc = await last('scan');
  ok(sc && sc.tune.t2mi === true && sc.tune.t2miPid === 4096 && sc.tune.t2miPlp === 0 && sc.tune.freqMHz === 11342, 'scan inner stream uses the confirmed PID and PLP: ' + JSON.stringify(sc?.tune));
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await b.close();
  console.log(`\nPassed ${pass}, failed ${fail.length}`);
  process.exit(fail.length ? 1 : 0);
})();
