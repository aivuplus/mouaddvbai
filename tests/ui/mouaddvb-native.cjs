/* Runs the Windows-app mode of the interface in Chromium against a fake engine.
   It proves the interface sends the right commands. It does not prove a real tuner accepts them. */
const { chromium } = require('playwright');
const URL_ = 'file://' + require('path').join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
const res = { pass: 0, fail: [] };
const ok = (c, n) => { if (c) res.pass++; else { res.fail.push(n); console.log('FAIL', n); } };

(async () => {
  const b = await chromium.launch();
  const p = await b.newPage({ viewport: { width: 1600, height: 900 } });
  /* THROTTLE=4 makes the page 4x slower, like a busy CI machine, to catch timing that only works on a fast PC */
  if (Number(process.env.THROTTLE) > 1) await (await p.context().newCDPSession(p)).send('Emulation.setCPUThrottlingRate', { rate: Number(process.env.THROTTLE) });
  const errs = [];
  p.on('pageerror', e => errs.push(e.message));
  p.on('console', m => { if (m.type() === 'error') errs.push(m.text()); });
  await p.addInitScript(() => {
    const ls = [];
    window.__sent = [];
    window.chrome = { webview: { postMessage: m => window.__sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => ls.push(f) } };
    window.__recv = m => ls.forEach(f => f({ data: m }));
    window.__NOVA_STATE = null;
    const AC = window.AudioContext; window.AudioContext = function (...a) { window.__audioStarted = true; return new AC(...a); };
  });
  await p.goto(URL_); await p.waitForTimeout(250);
  const sent = (cmd) => p.evaluate(c => window.__sent.filter(m => m.cmd === c), cmd);
  const last = async cmd => (await sent(cmd)).at(-1);
  const recv = m => p.evaluate(m => window.__recv(m), m);
  const clear = () => p.evaluate(() => { window.__sent.length = 0; });
  const go = v => p.evaluate(v => go(v), v);

  ok((await sent('uiReady')).length === 1, 'tells the app it is ready, once');
  ok(await p.locator('#c-signal').count() === 0 && await p.locator('[data-act="sig-pop"]').count() === 1, 'cards beside the picture are off by default; Signal button in the player');
  await p.evaluate(() => { S.layout.signal = true; renderLive(); });   /* the checks below read the Signal card */
  const start = await p.textContent('#app');
  ok(start.includes('No satellite tuner found'), 'starts honest: no tuner');
  ok(!/Aurora|Falcon|DEMO|Demo data|Simulated/.test(start), 'no demo data or labels in the app');
  ok(await p.locator('#ch-list .ch').count() === 0, 'no channels at first start');
  ok(await p.locator('.state-btn').count() === 0, 'review state switch removed');
  ok(!(await p.textContent('#c-signal')).match(/\d+%|dB/), 'no invented signal values');

  await recv({ evt: 'devices', tuners: [] });
  ok((await p.textContent('#toasts')).includes('No DVB tuner'), 'empty device list is reported');
  await clear();
  await recv({ evt: 'devices', tuners: [{ index: 0, name: 'TBS 6902 DVBS/S2 Tuner A', maker: 'TurboSight (TBS)' }, { index: 1, name: 'TBS 6902 DVBS/S2 Tuner B', maker: 'TurboSight (TBS)' }] });
  ok((await last('open')).index === 0, 'opens the first tuner');
  await recv({ evt: 'opened', name: 'TBS 6902 DVBS/S2 Tuner A', capabilities: { rawDiseqc: true, lnbPowerControl: true, toneControl: true, dvbs2Params: true, extension: 'tbs' } });
  ok((await p.textContent('#stage-over')).includes('Tuner ready'), 'ready overlay after opening');
  await go('preferences'); await p.click('[data-act="set-cat"][data-v="devices"]');
  const dev = await p.textContent('.main'); ok(dev.includes('Tuner A') && dev.includes('Tuner B') && dev.includes('Reported'), 'real tuners and capabilities are listed');
  await p.click('[data-act="set-cat"][data-v="diseqc"]'); await p.selectOption('#set-diseqc', '1.2');

  await go('satellites'); await p.click('[data-act="sat-edit"]');
  await p.selectOption('#f-port', 'B'); await p.selectOption('#f-uncommitted', '3'); await p.fill('#f-motorPos', '5'); await p.click('.modal-foot .btn.primary');
  await go('scan'); await clear(); await p.click('[data-act="scan-start"]');
  let sc = await last('scan');
  ok(sc.tune.freqMHz === 12245 && sc.tune.std === 'DVB-S2' && sc.tune.mod === '8PSK', 'scan asks for the first transponder');
  ok(sc.tune.diseqc === '1.2' && sc.tune.port === 1 && sc.tune.uncommitted === 2 && sc.tune.motorPosition === 5, 'scan sends DiSEqC 1.0 port, 1.1 port and motor position');
  ok(sc.tune.lnb.lowMHz === 9750 && sc.tune.lnb.highMHz === 10600 && sc.tune.lnb.switchMHz === 11700, 'scan sends Universal LNB values');
  await recv({ evt: 'scanResult', id: 0, locked: true, complete: true, services: [
    { sid: 101, tsid: 1, name: 'Real One HD', provider: 'P', serviceType: 0x19, freeToAir: true, streams: [{ pid: 201, kind: 'video', codec: 'H.264' }, { pid: 202, kind: 'audio', codec: 'AAC', lang: 'ara' }] },
    { sid: 102, tsid: 1, name: 'Pay Two', provider: 'P', serviceType: 1, freeToAir: false, streams: [{ pid: 301, kind: 'video', codec: 'MPEG-2' }, { pid: 302, kind: 'audio', codec: 'AC3' }] },
    { sid: 103, tsid: 1, name: 'Wave FM', provider: 'P', serviceType: 2, freeToAir: true, streams: [{ pid: 401, kind: 'audio', codec: 'MPEG Audio' }] },
    { sid: 104, tsid: 1, name: 'Data', provider: 'P', serviceType: 12, freeToAir: true, streams: [] }] });
  ok((await p.evaluate(() => scan.found.length)) === 3, 'data-only services are skipped');
  const n = await p.evaluate(() => scan.tps.length);
  for (let i = 1; i < n; i++) await recv({ evt: 'scanResult', id: i, locked: false, complete: false, services: [] });
  ok(await p.evaluate(() => scan.status === 'done'), 'scan walks every transponder');
  await p.click('[data-act="scan-save"]');
  ok(await p.evaluate(() => S.channels.length === 3), 'found channels saved');
  await p.click('[data-act="scan-start"]');
  await recv({ evt: 'scanResult', id: 0, locked: true, complete: true, services: [
    { sid: 101, tsid: 1, name: 'Real One HD', provider: 'P', serviceType: 0x19, freeToAir: true, streams: [{ pid: 201, kind: 'video', codec: 'H.264' }] },
    { sid: 102, tsid: 1, name: 'Pay Two', provider: 'P', serviceType: 1, freeToAir: false, streams: [{ pid: 301, kind: 'video', codec: 'MPEG-2' }] },
    { sid: 103, tsid: 1, name: 'Wave FM', provider: 'P', serviceType: 2, freeToAir: true, streams: [{ pid: 401, kind: 'audio', codec: 'MPEG Audio' }] }] });
  await p.click('[data-act="scan-stop"]'); await p.click('[data-act="scan-save"]');
  ok(await p.evaluate(() => S.channels.length === 3), 'rescanning does not duplicate channels');

  await go('live'); await clear();
  await p.locator('#ch-list .ch').first().click();
  const tn = await last('tune');
  ok(tn && tn.freqMHz === 12245 && tn.port === 1, 'clicking a channel tunes its transponder');
  ok((await last('play')).sid === 101, 'clicking a channel plays its service');
  ok((await p.textContent('#c-signal')).includes('12245'), 'tuning details shown');
  await recv({ evt: 'signal', available: true, locked: true, present: true, strength: 73, quality: 88, bitrateKbps: 41000 });
  await p.waitForTimeout(800);
  ok(await p.evaluate(() => S.mode === 'live'), 'driver lock turns the app live');
  ok(await p.textContent('#m-qv') === '88%', 'quality comes from the driver');
  ok(await p.textContent('#m-sv') === '73', 'strength comes from the driver');
  ok(await p.textContent('#m-snr') === 'N/A', 'SNR shows N/A when the driver gives none');
  ok((await p.textContent('#st-down')).includes('41.00'), 'real bitrate in the status bar');
  ok((await last('videoRect')).show === true, 'video window shown when live');
  const r = await last('videoRect'), stage = await p.locator('#stage').boundingBox();
  ok(Math.abs(r.x - stage.x) < 1 && r.h < stage.height && r.w > 300, 'video rectangle leaves room for the control bar');
  await clear(); await p.click('[data-act="customize"]'); await p.waitForTimeout(250);
  ok((await last('videoRect')).show === false, 'video window hides behind dialogs');
  await p.keyboard.press('Escape'); await p.waitForTimeout(250); ok((await last('videoRect')).show === true, 'video returns after a dialog');

  await clear(); await p.locator('#ch-list .ch').nth(1).click();
  ok((await sent('tune')).length === 0 && (await last('play')).sid === 102, 'same transponder: no retune, only a new service');
  ok((await p.textContent('#toasts')).includes('scrambled'), 'scrambled channel is explained');
  await clear(); await p.click('[data-act="toggle-mute"]'); ok((await last('mute')).value === false, 'mute reaches the player');
  await p.click('[data-act="stop"]'); ok(await last('stop'), 'stop reaches the player');
  await p.click('#stage-over [data-act="toggle-play"]'); ok((await last('play')).sid === 102, 'play resumes');

  await clear(); await p.evaluate(() => { Engine.lockWait = 0; Engine.retryAt = 0; });
  await recv({ evt: 'signal', available: true, locked: false, present: false, strength: 0, quality: 0, bitrateKbps: 0 });
  ok((await p.textContent('#stage-over')).includes('Signal lost'), 'lost lock shows the overlay');
  ok((await sent('tune')).length === 1, 'lost lock retries tuning');
  await recv({ evt: 'signal', available: true, locked: true, present: true, strength: 70, quality: 80, bitrateKbps: 40000 });
  ok(await p.evaluate(() => S.mode === 'live'), 'signal back resumes');

  await clear(); await p.click('.controls [data-act="toggle-rec"]'); ok((await last('recPath')).title === 'Pay Two', 'recording asks for a file path');
  await recv({ evt: 'recPath', path: 'C:\\NOVA Recordings\\a.ts' }); ok((await last('recStart')).path.endsWith('a.ts'), 'recording starts in the engine');
  await p.click('.controls [data-act="toggle-rec"]'); ok(await last('recStop'), 'recording stops'); ok(await p.evaluate(() => S.recordings[0].path.endsWith('a.ts')), 'recording listed with its file');

  await go('preferences'); await p.click('[data-act="set-cat"][data-v="diseqc"]'); await clear();
  await p.click('[data-act="motor"][data-v="Move west"]'); ok((await last('diseqc')).hex === 'E0316900', 'motor west command');
  await p.click('[data-act="motor"][data-v="Move east"]'); ok((await last('diseqc')).hex === 'E0316800', 'motor east command');
  await p.click('[data-act="motor"][data-v="Stop motor"]'); ok((await last('diseqc')).hex === 'E03160', 'motor stop command');
  await p.click('[data-act="motor"][data-v="Store position"]'); await p.fill('#f-pos', '12'); await p.click('.modal-foot .btn.primary'); ok((await last('diseqc')).hex === 'E0316A0C', 'motor store command');

  await go('cam'); await p.click('[data-act="srv-add"]'); await p.fill('#f-label', 'x'); await p.fill('#f-host', 'a.example'); await p.fill('#f-pass', 'secret-xyz'); await p.click('.modal-foot .btn.primary');
  await p.waitForTimeout(300);
  const st = await last('saveState'); ok(st && !JSON.stringify(st).includes('secret-xyz'), 'state saved to the app without passwords');
  await clear(); await recv({ evt: 'engineExit' }); await p.waitForTimeout(1700);
  ok((await sent('list')).length === 1, 'engine crash is detected and the tuner is looked for again');
  await p.click('.top [data-act="win-close"]'); await p.click('.modal-foot .btn.danger'); ok(await last('windowClose'), 'close goes through the app');
  await p.evaluate(() => { const a = S.channels[0]; S.channels.push({ ...a, id: 'x1', lcn: 90, name: 'Alpha TV', sat: 'sat3', f: 11362, p: 'H', q: 'SD', res: '' }, { ...a, id: 'x2', lcn: 91, name: 'Zed HD', sat: 'sat2', f: 10971, p: 'H', q: 'SD', res: '' }); });
  await recv({ evt: 'opened', name: 'TBS 6902 DVBS/S2 Tuner A', capabilities: {} }); await p.evaluate(() => { S.mode = 'live'; }); await go('live');
  const order = () => p.$$eval('#ch-list .nm', n => n.map(x => x.textContent));
  await p.selectOption('#ch-sort', 'name'); ok((await order())[0] === 'Alpha TV', 'list sorts by name');
  await p.selectOption('#ch-sort', 'sat'); let o = await order(); ok(o.at(-1) === 'Alpha TV' && o.at(-2) === 'Zed HD', 'list sorts by satellite west to east: ' + o);
  ok(await p.locator('.ch-group').count() === 3, 'satellite headings shown: ' + JSON.stringify(await p.evaluate(() => ({ h: [...document.querySelectorAll('.ch-group')].map(x => x.textContent), list: visibleChannels().map(c => [c.name, c.sat]), filter: S.filter }))));
  await p.selectOption('#ch-sat', 'sat2'); ok((await order()).join() === 'Zed HD', 'one satellite can be chosen: ' + await order());
  await p.selectOption('#ch-sat', ''); ok((await order()).length === 5, 'all satellites can be chosen');
  await p.selectOption('#ch-sort', 'lcn');
  await p.locator('#ch-list .ch[data-v="x2"]').click(); await recv({ evt: 'videoInfo', width: 1920, height: 1080 });
  ok(await p.evaluate(() => chById('x2').q === 'HD'), 'decoded size corrects the HD label');
  await recv({ evt: 'videoInfo', width: 720, height: 576 }); ok(await p.evaluate(() => chById('x2').q === 'SD'), 'decoded size corrects the SD label');
  await go('channels'); await p.selectOption('#cm-sat', 'sat3'); ok(await p.locator('#cm-body tr').count() === 1, 'Channel Manager filters by satellite');
  await p.selectOption('#cm-sat', ''); await p.selectOption('#cm-sort', 'name'); ok((await p.textContent('#cm-body tr')).includes('Alpha TV'), 'Channel Manager sorts by name'); await p.selectOption('#cm-sort', 'lcn');
  await go('cam'); ok(await p.locator('[data-act="srv-test"]').count() === 0, 'no connection test button in the app');
  await go('epg'); ok((await p.textContent('.main')).includes('No program data'), 'guide is empty, not invented');
  // ---- MouadDVB additions: program info for the engine, plugin pane ----
  await clear(); await p.evaluate(() => tune(S.channels[0].id)); await p.waitForTimeout(100);
  const pm = await last('play'); ok(pm && pm.sid && pm.name && pm.freqMHz > 0 && 'satPosition' in pm && 'biss' in pm, 'play carries the program for the engine: ' + JSON.stringify(pm));
  await go('cam'); ok((await p.textContent('#plug-box')).length > 0, 'plugin pane shown');
  await recv({ evt: 'mdapi', pluginsFolder: 'C:\\Users\\x\\AppData\\Local\\MouadDVB\\Plugins', csaFolder: 'C:\\Csa', loading: false, crashed: null,
    plugins: [{ file: 'Hadu.dll', name: 'Hadu', state: 'Running', status: 'Running', enabled: true, arch: 'x86 (32-bit)', filters: 3, sections: 957, packets: 0, cbAvgUs: 11, cbMaxMs: 0.2, canOpen: true }],
    csa: { loaded: true, path: 'C:\\Csa\\FFDecsa.dll', even: '95 01 78 0E F4 FB 47 36', odd: '--', source: 'MD-API plugin', count: 20, last: '23:25:11' },
    program: { sid: 1004, name: 'SS-1 HD', pmt: 1100, ca: '0B00/0x1BC1', active: true, state: 'descrambled' } });
  const pane = await p.textContent('#plug-box');
  ok(pane.includes('Hadu') && pane.includes('957') && pane.includes('95 01 78 0E') && pane.includes('0B00/0x1BC1') && pane.includes('Descrambled'), 'plugin pane shows the engine status');
  await clear(); await p.click('[data-chg="md-on"]'); ok((await last('pluginEnable'))?.on === false && (await last('pluginEnable'))?.file === 'Hadu.dll', 'switch disables the plugin in the engine');
  await p.click('[data-act="md-open"]'); ok((await last('pluginOpen'))?.file === 'Hadu.dll', 'open button asks the engine');
  await p.click('[data-act="md-folder"][data-v="plugins"]'); ok((await last('openFolder'))?.path.endsWith('Plugins'), 'plugins folder button');
  await p.evaluate(() => { S.lang = 'ar'; refresh(); }); ok((await p.textContent('#plug-box')).includes('إضافات MD-API'), 'Arabic text in the plugin pane'); await p.evaluate(() => { S.lang = 'en'; refresh(); });
  await go('live'); await clear(); await p.evaluate(() => { document.documentElement.classList.remove('fs'); }); await p.click('[data-act="fullscreen"]');
  ok((await last('fullscreen')).on === true, 'full screen asks the app');
  await p.waitForTimeout(500); const fs = await last('videoRect'); ok(!fs || (fs.x === 0 && fs.y === 0 && fs.w === 1600 && fs.h === 900), 'picture covers the whole window: ' + JSON.stringify(fs));
  await p.keyboard.press('Escape'); ok((await last('fullscreen')).on === false, 'Esc leaves full screen');
  await p.evaluate(() => { S.player.muted = false; S.mode = 'live'; S.player.playing = true; renderPlayer(); }); await p.waitForTimeout(100);
  ok(await p.evaluate(() => typeof AudioContext === 'undefined' || !window.__audioStarted), 'demo sound stays off in the app');

  ok(!errs.length, 'no script errors: ' + errs.slice(0, 3).join(' | '));
  await go('cam'); await p.screenshot({ path: require('path').join(require('os').tmpdir(), 'mouaddvb-cam.png') });
  console.log(`\nPassed ${res.pass}, failed ${res.fail.length}`);
  if (res.fail.length) console.log(res.fail.join('\n'));
  await b.close();
  if (res.fail.length) process.exitCode = 1;
})().catch(e => { console.error('CRASH', e.message); process.exit(1); });
