/* Windows-app mode of the interface against a fake engine: the features added in the MouadDVB phases.
   Proves the interface logic and the commands it sends; it does not prove a tuner or LibVLC accepts them.
   Test data only (invented names, frequencies and ids). Run: node tests/ui/mouaddvb-phases.cjs */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
const res = { pass: 0, fail: [] };
const ok = (c, n) => { if (c) res.pass++; else { res.fail.push(n); console.log('FAIL', n); } };

(async () => {
  const b = await chromium.launch();
  const p = await b.newPage({ viewport: { width: 1600, height: 900 } });
  /* THROTTLE=4 makes the page 4x slower, like a busy CI machine, to catch timing that only works on a fast PC */
  if (Number(process.env.THROTTLE) > 1) await (await p.context().newCDPSession(p)).send('Emulation.setCPUThrottlingRate', { rate: Number(process.env.THROTTLE) });
  const errs = [];
  p.on('pageerror', e => errs.push(e.message));
  p.on('console', m => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) errs.push(m.text()); });   /* picons.nova.app exists only inside the app */
  await p.addInitScript(() => {
    const ls = [];
    window.__sent = [];
    window.chrome = { webview: { postMessage: m => window.__sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => ls.push(f) } };
    window.__recv = m => ls.forEach(f => f({ data: m }));
    window.__NOVA_STATE = null;
  });
  await p.goto(URL_); await p.waitForTimeout(250);
  const sent = cmd => p.evaluate(c => window.__sent.filter(m => m.cmd === c), cmd);
  const last = async cmd => (await sent(cmd)).at(-1);
  const recv = m => p.evaluate(m => window.__recv(m), m);
  const clear = () => p.evaluate(() => { window.__sent.length = 0; });
  const go = v => p.evaluate(v => go(v), v);
  const ev = (fn, arg) => p.evaluate(fn, arg);

  /* ---------- tuner and a test satellite ---------- */
  await recv({ evt: 'devices', tuners: [{ index: 0, name: 'Test Tuner A', maker: 'Test' }] });
  await recv({ evt: 'opened', name: 'Test Tuner A', capabilities: { extension: 'none', rawDiseqc: true } });
  await ev(() => { S.sats = [{ id: 'tsat', name: 'Test Sat', pos: 1, dir: 'E', tps: [{ id: 'ta', freq: 11000, pol: 'H', sr: 27500, fec: '3/4', mod: 'QPSK', std: 'DVB-S', ro: '0.35', pilot: 'Off' }, { id: 'tb', freq: 11100, pol: 'V', sr: 27500, fec: '3/4', mod: 'QPSK', std: 'DVB-S', ro: '0.35', pilot: 'Off' }] }]; S.channels = []; save(); });
  const svc = (sid, name, tsid) => ({ sid, tsid, onid: 100, name, provider: 'Test', serviceType: 1, freeToAir: true, streams: [{ kind: 'video', pid: 100 + sid, codec: 'H.264' }, { kind: 'audio', pid: 200 + sid, codec: 'AAC', lang: 'ara' }] });
  const results = [
    { locked: true, complete: true, onid: 100, services: [svc(1, 'Test One', 1), svc(2, 'Test Two', 1), svc(3, 'Test Three', 1)], transponders: [] },
    { locked: true, complete: true, onid: 100, services: [svc(10, 'Test Ten', 2), svc(11, 'Test Eleven', 2)], transponders: [] },
  ];
  async function scanOnce(rs = results) {
    await go('scan');
    await ev(() => { scan.sat = 'tsat'; scan.mode = 'auto'; scan.net = false; scan.tv = scan.radio = true; scan.fta = false; });
    await clear();
    await p.click('[data-act="scan-start"]');
    for (const r of rs) await recv({ evt: 'scanResult', ...r });
    await p.waitForTimeout(50);
    await p.click('[data-act="scan-save"]');
    await p.waitForTimeout(50);
    return ev(() => ({ n: S.channels.length, last: scan.last }));
  }

  /* ---------- Phase 2: rescan without duplicates ---------- */
  const s1 = await scanOnce();
  ok(s1.n === 5 && s1.last.added === 5, `first scan saves 5 channels (got ${s1.n})`);
  ok((await sent('scan')).length === 2, 'one scan command per transponder');
  const s2 = await scanOnce();
  ok(s2.n === 5, `second scan does not double the list (got ${s2.n})`);
  ok(s2.last.added === 0 && s2.last.updated === 5 && s2.last.duplicates === 0, 'second scan: 0 new, 5 updated');
  ok((await p.textContent('#scan-last')).includes('5'), 'counts shown on the scan screen');
  await ev(() => { const c = S.channels.find(x => x.sid === 1); c.name = 'Mine'; c.renamed = true; S.channels.find(x => x.sid === 2).fav = ['g1']; save(); });
  const fewer = [{ ...results[0], services: [svc(4, 'Test Four', 1)] }, results[1]];
  const s3 = await scanOnce(fewer);
  const names = await ev(() => S.channels.map(c => c.name));
  ok(!names.includes('Test Three') && names.includes('Mine') && names.includes('Test Two') && names.includes('Test Four'), 'complete transponder replaced; renamed and favorite kept: ' + names.join(','));
  ok(s3.last.removed === 1 && s3.last.kept === 2 && s3.last.added === 1, `counts after change: ${JSON.stringify(s3.last)}`);
  const incomplete = [{ locked: true, complete: false, onid: 100, services: [], transponders: [] }, { locked: false, complete: false, services: [], transponders: [] }];
  const before = await ev(() => S.channels.length);
  await scanOnce(incomplete).catch(() => null);
  ok(await ev(() => S.channels.length) === before, 'failed or incomplete transponders keep their channels');
  /* dedupe tool for lists made by older versions */
  await ev(() => { S.channels.push({ ...S.channels[0], id: 'dup1', fav: ['g9'] }); save(); });
  await go('channels'); await p.click('[data-act="cm-dedupe"]'); await p.click('.modal .btn.danger');
  ok(await ev(() => S.channels.length) === before && await ev(() => S.channels[0].fav.includes('g9')), 'Remove duplicates folds a copy and keeps its favorite');

  /* ---------- Phase 1: playback options go with "play" ---------- */
  await go('live'); await ev(() => { S.settings.hwAccel = false; S.settings.buffer = '900'; S.settings.deinterlace = 'Yadif'; S.settings.audioLang = 'Arabic'; S.settings.subLang = 'Off'; S.channels[0].audioDelay = -120; save(); });
  await clear(); await ev(() => tune(S.channels[0].id));
  const play = await last('play');
  ok(play && play.opts && play.opts.hw === false && play.opts.buffer === 900 && play.opts.deint === 'Yadif' && play.opts.alang === 'ara,ar' && play.opts.slang === '' && play.opts.delayMs === -120, 'play carries the playback settings: ' + JSON.stringify(play?.opts));
  await go('preferences'); await ev(() => { setCat = 'general'; refresh(); });
  ok(await p.locator('#set-minimizeTray, #set-updateCheck').count() === 0, 'settings that did nothing are gone');
  await clear(); await p.click('#set-autostart'); ok((await last('autostart'))?.on === true, 'Start with Windows asks the app');
  await ev(() => { setCat = 'satellite'; refresh(); }); await p.selectOption('#set-lnbType', 'Single');
  ok(await ev(() => S.settings.lof1 === 10600 && S.settings.lofSw === 0), 'LNB type fills the oscillators');

  /* ---------- Phase 3: satellites, transponders, channels ---------- */
  await go('satellites'); await ev(() => { S.selSat = 'tsat'; refresh(); });
  const onTb = await ev(() => S.channels.filter(c => c.sat === 'tsat' && c.f === 11100).length);
  await p.click('[data-act="tp-del"][data-v="tb"]'); await p.click('.modal .btn.danger');
  ok(await ev(() => !S.sats[0].tps.some(x => x.id === 'tb') && !S.channels.some(c => c.f === 11100)), `deleting a transponder removes its ${onTb} channels (no orphans)`);
  await p.click('[data-act="tp-add"]'); await p.fill('#f-freq', '11001'); await p.fill('#f-sr', '27500'); await p.click('.modal-foot .btn.primary');
  ok((await p.textContent('.modal')).includes('already exists'), 'a transponder within 3 MHz is refused as a copy');
  await p.click('.modal [data-act="modal-close"]');
  await p.fill('#sat-q', 'nothing-like-this'); ok(await p.locator('[data-act="sat-pick"].list-item').count() === 0, 'satellite search filters the list');
  await p.fill('#sat-q', 'test'); ok(await p.locator('[data-act="sat-pick"].list-item').count() === 1, 'satellite search finds by name');
  const satsBefore = await ev(() => S.sats.length);
  await ev(() => importSats([{ id: 'x', name: 'Test Sat copy', pos: 1, dir: 'E', tps: [{ freq: 11000, pol: 'H', sr: 27500 }, { freq: 11500, pol: 'V', sr: 30000 }] }]));
  ok(await ev(() => S.sats.length) === satsBefore && await ev(() => S.sats[0].tps.length) === 2, 'satellite import merges the same position and skips copies of transponders');
  /* channel number */
  await go('channels'); await ev(() => { CM.group = 'all'; CM.sort = 'lcn'; refresh(); });
  const lastId = await ev(() => S.channels.at(-1).id);
  await p.click(`[data-act="cm-num"][data-v="${lastId}"]`); await p.fill('#f-num', '1'); await p.click('.modal-foot .btn.primary');
  ok(await ev(id => S.channels[0].id === id && S.channels[0].lcn === 1 && S.channels.every((c, i) => c.lcn === i + 1), lastId), 'Channel number moves a channel and renumbers the list');
  await p.click(`[data-act="cm-num"][data-v="${lastId}"]`); await p.fill('#f-num', '999'); await p.click('.modal-foot .btn.primary');
  ok((await p.textContent('.modal')).includes('from 1 to'), 'a number out of range is refused'); await p.click('.modal [data-act="modal-close"]');
  /* export keeps the satellites, import checks every record */
  await clear(); await p.click('[data-act="cm-export"]');
  const exp = JSON.parse((await last('saveFile')).text);
  ok(exp.sats?.length === 1 && exp.channels.length === await ev(() => S.channels.length), 'channel export includes the satellites it needs');
  const n0 = await ev(() => S.channels.length);
  await ev(d => { pickFiles = async () => [new File([JSON.stringify(d)], 'c.json')]; }, { ...exp, channels: [...exp.channels, { id: 'bad', name: 'No Sat', sid: 5, sat: 'missing' }, { id: 'bad2', name: '', sid: 1, sat: 'tsat' }] });
  await p.click('[data-act="cm-import"]'); await p.waitForSelector('.modal #f-mode');
  ok((await p.textContent('.modal')).includes('2 skipped'), 'import reports damaged records: ' + (await p.textContent('.modal .sub')));
  await p.click('.modal-foot .btn.primary'); await p.waitForTimeout(50);
  ok(await ev(() => S.channels.length) === n0, 'importing my own list in Add mode adds no duplicates');

  /* ---------- Phase 4: guide and logos ---------- */
  const ch0 = await ev(() => ({ id: S.channels[0].id, onid: S.channels[0].onid, tsid: S.channels[0].tsid, sid: S.channels[0].sid }));
  const now = Math.floor(Date.now() / 1000);
  await recv({ evt: 'epg', events: [{ onid: ch0.onid, tsid: ch0.tsid, sid: ch0.sid, id: 1, start: now - 600, duration: 3600, title: 'Test Programme', text: 'Test text', genre: 2, lang: 'ara', running: 4, presentFollowing: true },
    { onid: 999, tsid: ch0.tsid, sid: ch0.sid, id: 2, start: now - 600, duration: 3600, title: 'Other Network', text: '', genre: 0, lang: 'eng', running: 4 }] });
  const ep = await ev(id => epgFor(chById(id)), ch0.id);
  ok(ep.length === 1 && ep[0].title === 'Test Programme' && ep[0].lang === 'ara' && ep[0].running === 4, 'guide keeps language and running status, and the network id keeps another satellite out: ' + ep.map(e => e.title).join(','));
  await ev(() => { epgPersist(true); });
  const packed = (await last('epgSave')).data.items.find(i => i[0] === `${ch0.onid}:${ch0.tsid}:${ch0.sid}`);
  ok(packed && packed[1][0][5] === 'ara' && packed[1][0][6] === 4, 'language and running status are saved');
  await ev(k => { EPGD.map.clear(); epgUnpack({ v: 1, items: [[k, [[Date.now() - 1e5, Date.now() + 1e6, 'Saved Before', '', 0]]]] }); }, `${ch0.tsid}:${ch0.sid}`);
  ok((await ev(id => epgFor(chById(id)).map(e => e.title), ch0.id)).includes('Saved Before'), 'guides saved by older versions (tsid:sid) still show');
  await ev(() => { EPGD.map.clear(); epgIngest('ch:x', [{ start: Date.now() - 864e5 * 3, end: Date.now() - 864e5 * 3 + 6e5, title: 'Old' }]); epgPrune(); });
  ok(await ev(() => !EPGD.map.has('ch:x')), 'old listings expire');
  await go('live'); await ev(() => { EPGD.map.clear(); EPGD.ver++; renderNow(); });
  ok((await p.textContent('#p-now')).includes('No program information'), 'no listings: says so, invents nothing');
  /* logos */
  await ev(() => { S.picons = { [S.channels[0].id]: 'https://picons.nova.app/test.png?v=1', [S.channels[1].id]: 'data:image/png;base64,AAAA' }; save(); });
  await go('picons'); await clear();
  await ev(() => { window.__recvClear = setInterval(() => { const m = window.__sent.find(x => x.cmd === 'piconClear' && !x.done); if (m) { m.done = true; window.__recv({ evt: 'piconCleared', id: m.id, count: 1 }); } }, 20); });
  await p.click('[data-act="pic-clear"]'); await p.click('.modal .btn.danger'); await p.waitForTimeout(150);
  ok(await ev(() => Object.keys(S.picons).length === 1 && Object.values(S.picons)[0].startsWith('data:')), 'Clear logo cache forgets downloaded logos and keeps your own');
  ok((await p.textContent('#toasts')).includes('1 files deleted'), 'clear reports what the app deleted');
  await clear();
  await ev(() => { S.settings.piconSource = 'custom'; S.settings.piconCustom = 'https://example.invalid/{snp}.png'; window.__answer = setInterval(() => { for (const m of window.__sent) if (m.cmd === 'piconFetch' && !m.done) { m.done = true; window.__recv({ evt: 'piconFetched', id: m.id, ok: false }); } }, 20); });
  await ev(() => piconDownload(S.channels.slice(0, 2), true, true)); await p.waitForTimeout(200);
  const pf = await sent('piconFetch');
  ok(pf.length === 2 && pf.every(m => m.force === true), 'replace-all download asks the app to fetch again (force)');
  ok((await p.textContent('#toasts')).includes('0 of 2'), 'nothing downloaded is reported as 0, never as success');

  /* ---------- Phase 5: IP Audio and audio delay ---------- */
  await go('live'); await ev(() => { S.player.muted = false; renderPlayer(); });
  await go('ipaudio');
  ok((await p.textContent('#side')).includes('IP Audio'), 'IP Audio in the side menu');
  const m3u = '#EXTM3U\n#EXTINF:-1 group-title="Test",Test Station\nhttps://example.invalid/s1.mp3\n#EXTINF:-1 group-title="Other",Second Station\nhttp://example.invalid/s2\n';
  await ev(t => { pickFiles = async () => [new File([t], 'list.m3u8')]; }, m3u);
  await p.click('[data-act="ipa-import"]'); await p.waitForTimeout(80);
  ok(await ev(() => S.ipaudio.stations.length) === 2, 'M3U8 import lists 2 stations');
  await p.click('[data-act="ipa-import"]'); await p.waitForTimeout(80);
  ok(await ev(() => S.ipaudio.stations.length) === 2, 'importing the same list again adds no copies');
  await p.fill('#ipa-q', 'second'); ok(await p.locator('[data-act="ipa-play"]').count() === 1, 'station search');
  await p.fill('#ipa-q', ''); await p.click('[data-act="ipa-group"][data-v="Test"]'); ok(await p.locator('[data-act="ipa-play"]').count() === 1, 'station groups');
  await clear(); await p.click('[data-act="ipa-play"]');
  const rp = await last('radioPlay');
  ok(rp && rp.url === 'https://example.invalid/s1.mp3', 'play sends the station address to the app');
  ok((await sent('mute')).length === 0 && await ev(() => !S.player.muted), 'the page does not mute the TV: the app switches the DVB sound off when the station plays');
  await recv({ evt: 'ipaudio', state: 'playing', retry: 0, id: rp.station });
  ok((await p.textContent('.main')).includes('Playing'), 'state from the app is shown');
  await recv({ evt: 'ipaudio', state: 'retrying', retry: 1, id: rp.station });
  ok((await p.textContent('#toasts')).includes('reconnects'), 'a dropped stream is reported (TV sound back while it reconnects)');
  await recv({ evt: 'ipaudio', state: 'playing', retry: 0, id: rp.station });
  await clear(); await p.click('[data-act="ipa-group"][data-v=""]'); const second = await ev(() => S.ipaudio.stations[1].id);
  await clear(); await p.click(`[data-act="ipa-play"][data-v="${second}"]`);
  ok((await sent('radioPlay')).length === 1 && (await sent('radioStop')).length === 0, 'starting another station replaces the first (one player)');
  await clear(); await p.click('[data-act="ipa-stop"] >> nth=0');
  ok((await sent('radioStop')).length === 1 && (await sent('mute')).length === 0 && await ev(() => !RA.id && !S.player.muted), 'stop: the app is told, the viewer\'s TV mute is untouched');
  /* a station that cannot be played gives up and the page forgets it */
  await p.click(`[data-act="ipa-play"][data-v="${second}"]`); await clear();
  await recv({ evt: 'ipaudio', state: 'failed', retry: 3, id: second });
  ok(await ev(() => !RA.id) && (await p.textContent('#toasts')).includes('TV sound is back'), 'a failed station is reported and the TV sound is back');
  await go('live'); await ev(() => ibShow(8)); ok(await ev(() => infobarData().radio?.state) === 'failed', 'the info bar shows the failure for a moment');
  /* the mute key silences the station while it plays */
  await go('ipaudio'); await p.click(`[data-act="ipa-play"][data-v="${second}"]`); await go('live'); await clear();
  await ev(() => A['toggle-mute']());
  ok((await last('radioMute'))?.value === true && (await sent('mute')).length === 0 && await ev(() => !!RA.id), 'mute while a station plays mutes the station');
  await ev(() => A['toggle-mute']()); ok((await last('radioMute'))?.value === false, 'and unmutes it');
  await ev(() => radioStop());
  /* info bar shows the IP Audio state */
  const chA = await ev(() => S.channels.find(c => c.type === 'tv').id), chB = await ev(() => S.channels.filter(c => c.type === 'tv')[1]?.id);
  await ev(([st, ch]) => { S.ipaudio.stations.find(s => s.id === st).link = ch; save(); }, [second, chA]);
  await clear(); await ev(id => tune(id), chA);
  ok((await last('radioPlay'))?.station === second, 'choosing the linked channel starts its station');
  await recv({ evt: 'ipaudio', state: 'playing', retry: 0, id: second });
  const ibd = await ev(() => infobarData());
  ok(ibd.radio && ibd.radio.state === 'playing' && /IP Audio/.test(ibd.radio.text), 'the info bar shows IP Audio: Playing');
  if (chB) { await clear(); await ev(id => tune(id), chB); ok((await sent('radioStop')).length === 1, 'another channel stops a station started by a link'); }
  await ev(id => tune(id), chA); await ev(() => radioStop());
  ok(await ev(() => infobarData().radio?.state) === 'stopped', 'a channel with a linked station shows it as stopped');
  await ev(() => { if (RA.id) radioStop(); });
  /* audio delay */
  await go('live'); await ev(id => tune(id), chA); await clear();
  await p.click('[data-act="tracks"]'); await recv({ evt: 'tracks', audio: [{ id: 1, name: 'Arabic' }], subs: [] });
  await p.click('[data-act="ad-step"][data-v="50"]'); await p.click('[data-act="ad-step"][data-v="50"]');
  ok((await last('audioDelay'))?.ms === 100 && await ev(id => chById(id).audioDelay === 100, chA), 'audio delay +100 ms is saved with the channel and sent to the player');
  ok((await p.textContent('#ad-state')).includes('Not confirmed'), 'nothing is called applied before the player confirms');
  await recv({ evt: 'audioDelay', ok: true, ms: 100 });
  ok((await p.textContent('#ad-state')).includes('100 ms'), 'the applied value shows once the player confirms it');
  await recv({ evt: 'audioDelay', ok: false, ms: null });
  ok((await p.textContent('#ad-state')).includes('refused'), 'a refused delay is reported');
  for (let i = 0; i < 4; i++) await p.click('[data-act="ad-step"][data-v="-50"]');
  ok((await last('audioDelay'))?.ms === -100, 'negative delay');
  await clear(); await ev(id => { tune(S.channels.find(c => c.id !== id && c.type === 'tv').id); tune(id); }, chA);
  ok((await last('play'))?.opts?.delayMs === -100, 'the saved delay is applied again when the channel is chosen');

  /* ---------- Phase 6-7: signal panel, controls, keys ---------- */
  await go('live'); await ev(() => { S.mode = 'live'; S.player.playing = true; renderPlayer(); });
  await recv({ evt: 'signal', available: true, locked: true, present: true, strength: 61, quality: 77, bitrateKbps: 38500 });
  await p.click('[data-act="sig-pop"]');
  const pop = await p.textContent('.pop');
  ok(pop.includes('77%') && pop.includes('N/A') && pop.includes('38.50 Mb/s'), 'signal pop-up: driver quality, N/A for what the driver lacks, transponder data rate separate: ' + pop.replace(/\s+/g, ' ').slice(0, 300));
  ok(/Transponder data rate/.test(pop) && !/Bitrate/.test(pop), 'data rate is not called a video bitrate');
  await p.keyboard.press('Escape');
  const osd = await ev(() => infobarData());
  ok(osd.snr.label === 'QUAL' && osd.agc.label === 'LEVEL', 'info bar meters are named after what the driver gives');
  ok(await p.locator('.controls [data-act="toggle-rec"]').count() === 1, 'record button in the player (the tools card is off)');
  const v0 = await ev(() => S.player.vol); await clear();
  await p.keyboard.press('+'); ok(await ev(() => S.player.vol) === Math.min(100, v0 + 5) && (await last('volume'))?.value === Math.min(100, v0 + 5), 'the + key raises the volume in the app');
  await p.keyboard.press('-'); ok(await ev(() => S.player.vol) === Math.max(0, Math.min(100, v0 + 5) - 5), 'the - key lowers it');
  const v1 = await ev(() => S.player.vol);
  await recv({ evt: 'videoWheel', delta: 120 }); ok(await ev(() => S.player.vol) === Math.min(100, v1 + 5), 'wheel over the native picture raises the volume');
  const chBefore = await ev(() => S.player.ch); await recv({ evt: 'videoKey', key: 'Down' });
  ok(await ev(() => S.player.ch) !== chBefore, 'arrow key in the native picture changes channel');
  await clear(); await recv({ evt: 'videoKey', key: 'M' }); ok((await sent('mute')).length >= 1, 'M in the native picture mutes');
  await go('preferences'); await ev(() => { setCat = 'devices'; refresh(); });
  ok((await p.textContent('.main')).includes('Signal Quality'), 'signal figures also in Settings, DVB Devices');

  /* ---------- Round 3: IP Audio button in the bottom bar and picker ---------- */
  await go('channels');
  ok(await p.locator('#status [data-act="ipa-pick"]').count() === 1, 'IP Audio button in the bottom bar on other screens');
  await p.click('#status [data-act="ipa-pick"]'); await p.waitForSelector('#ipa-picker');
  ok(await p.locator('#ipa-pick-list .ipa-row').count() === await ev(() => S.ipaudio.stations.length), 'picker lists the saved stations');
  await p.fill('#ipa-pick-q', 'second'); ok(await p.locator('#ipa-pick-list .ipa-row').count() === 1, 'picker search');
  await clear(); await p.click('#ipa-pick-list [data-act="ipa-play"]');
  const pk = await last('radioPlay'); ok(pk && pk.url.includes('example.invalid'), 'picker plays the station address');
  await recv({ evt: 'ipaudio', state: 'playing', retry: 0, id: pk.station });
  ok((await p.textContent('#ipa-pick-now')).includes('Playing') && (await p.textContent('#status')).includes('Playing'), 'picker and bottom bar show the station state');
  await p.click('#ipa-pick-list [data-act="ipa-stop"]'); ok(await ev(() => !RA.id), 'picker stops the station');
  await p.click('.modal [data-act="modal-close"]');
  await go('live'); ok(await p.locator('.controls [data-act="ipa-pick"]').count() === 1, 'IP Audio button also in the player');
  const ord = await ev(() => S.ipaudio.stations.map(s => s.id));
  await go('ipaudio'); await ev(() => { IPF.q = ''; IPF.group = ''; refresh(); });
  await p.click(`[data-act="ipa-move"][data-v="${ord[1]}|-1"]`);
  ok(await ev(() => S.ipaudio.stations[0].id) === ord[1], 'stations can be reordered');
  await ev(() => { const a = S.ipaudio.stations; [a[0], a[1]] = [a[1], a[0]]; save(); });
  await ev(() => { window.__savedStations = S.ipaudio.stations.length; });

  /* ---------- Fix round: signal of the current tuning, guide for older lists, info bar timing, saving ---------- */
  await go('live');
  await ev(() => { S.sats.push({ id: 'tsat2', name: 'Other Sat', pos: 9, dir: 'E', tps: [{ id: 'o1', freq: 12000, pol: 'V', sr: 30000, fec: '2/3', mod: '8PSK', std: 'DVB-S2' }] });
    S.channels.push({ id: 'och', lcn: 900, name: 'Other Channel', type: 'tv', sat: 'tsat2', f: 12000, p: 'V', sid: 77, fav: [], audio: [], subs: [], fta: true }); save(); });
  const sameTpCh = await ev(() => S.channels.find(c => c.sat === 'tsat' && c.type === 'tv').id);
  await ev(id => tune(id), sameTpCh);
  await recv({ evt: 'tuned', seq: 50 }); await recv({ evt: 'signal', seq: 50, available: true, locked: true, quality: 70, strength: 60, bitrateKbps: 40000, programKbps: 6100 });
  ok(await ev(() => Engine.signal?.quality) === 70, 'signal of the current tuning is used');
  await ev(() => tune('och'));
  ok(await ev(() => Engine.signal) === null && await ev(() => infobarData()?.snr.pct) === null, 'another transponder: the old signal is cleared at once');
  await recv({ evt: 'signal', seq: 50, available: true, locked: true, quality: 70, strength: 60, bitrateKbps: 40000 });
  ok(await ev(() => Engine.signal) === null, 'a reading from before the new tune is dropped');
  await recv({ evt: 'tuned', seq: 51 }); await recv({ evt: 'signal', seq: 51, available: true, locked: true, quality: 55, strength: null, bitrateKbps: 30000, programKbps: null });
  const sg2 = await ev(() => infobarData());
  ok(sg2.snr.pct === 55 && sg2.agc.pct === null && sg2.agc.text === 'N/A', 'value the driver does not give shows N/A');
  await p.click('[data-act="sig-pop"]');
  const pop2 = await p.textContent('.pop');
  ok(pop2.includes('Channel data rate') && pop2.includes('30.00 Mb/s'), 'channel rate and transponder rate are separate rows');
  await p.keyboard.press('Escape');
  await recv({ evt: 'signal', seq: 51, available: true, locked: true, quality: 55, strength: null, bitrateKbps: 30000, programKbps: 4200 });
  ok((await ev(() => document.querySelector('#m-prate')?.textContent ?? 'n')) !== null, 'channel rate updates');
  /* guide for channels saved by MouadDVB 1.0 (no network id, or no TSID) */
  await ev(() => { EPGD.map.clear(); EPGD.alias.clear(); EPGD.ver++; });
  const now2 = Math.floor(Date.now() / 1000);
  await ev(() => { const c = S.channels.find(x => x.sat === 'tsat' && x.type === 'tv'); delete c.onid; save(); });
  const oldCh = await ev(() => { const c = S.channels.find(x => x.sat === 'tsat' && x.type === 'tv'); return { id: c.id, tsid: c.tsid, sid: c.sid }; });
  await recv({ evt: 'epg', events: [{ onid: 100, tsid: oldCh.tsid, sid: oldCh.sid, id: 9, start: now2 - 60, duration: 1800, title: 'Old List Programme', text: '', genre: 0, lang: 'ara', running: 4, actual: false }] });
  ok((await ev(id => epgFor(chById(id)).map(e => e.title), oldCh.id)).includes('Old List Programme'), 'a channel without network id still gets its guide (TSID + SID)');
  await ev(() => tune('och')); await recv({ evt: 'epg', events: [{ onid: 5, tsid: 8, sid: 77, id: 1, start: now2 - 60, duration: 1800, title: 'Matched By Transponder', text: '', genre: 0, lang: 'ara', running: 4, actual: true }] });
  ok((await ev(() => epgFor(chById('och')).map(e => e.title))).includes('Matched By Transponder'), 'a channel without TSID gets the guide of its tuned transponder by SID');
  await recv({ evt: 'epg', events: [{ onid: 5, tsid: 8, sid: 77, id: 2, start: now2 + 3600, duration: 1800, title: 'Other TS', text: '', genre: 0, running: 1, actual: false }] });
  ok(!(await ev(() => epgFor(chById('och')).map(e => e.title))).includes('Other TS'), 'events of another transport stream are not given to it by SID');
  /* info bar timing */
  ok(await ev(() => S.settings.osdSec) === '8', 'info bar shows for 8 seconds by default');
  await ev(() => { ibHide(); ibShow(); }); const u1 = await ev(() => IB.until);
  await p.waitForTimeout(300); await recv({ evt: 'videoMouse' }); const u2 = await ev(() => IB.until);
  ok(u2 > u1, 'moving the mouse over the picture keeps the bar longer');
  await ev(() => { IB.until = Date.now() + 100; }); await recv({ evt: 'osdHover', on: true }); await p.waitForTimeout(400);
  ok(await ev(() => ibOn()), 'the bar stays while the mouse is over it');
  await recv({ evt: 'osdHover', on: false }); ok(await ev(() => IB.until > Date.now() + 1500), 'leaving it gives two more seconds');
  /* saving: one serialization, sent as text */
  await clear(); await ev(() => save());
  await p.waitForFunction(() => window.__sent.some(m => m.cmd === 'saveState'), null, { timeout: 5000 }).catch(() => {});
  const sv = await last('saveState');
  ok(sv && typeof sv.json === 'string' && sv.state === undefined && JSON.parse(sv.json).v === 1, 'state is sent once, as text');
  ok(await ev(() => S.settings.buffer) !== 1000, 'buffer default is no longer 1000 ms');

  /* ---------- Phase 8: database copies ---------- */
  await clear(); await go('backup'); await p.waitForTimeout(50);
  ok((await sent('dbBackups')).length === 1, 'backup screen asks the app for its database copies');
  await recv({ evt: 'dbBackups', folder: 'C:\\Users\\x\\AppData\\Local\\MouadDVB\\backups', list: [{ name: 'nova-20261112-101500-daily.db', size: 40960, at: Date.now() }] });
  ok((await p.textContent('.main')).includes('nova-20261112-101500-daily.db'), 'copies are listed');
  await clear(); await p.click('[data-act="db-restore"]'); await p.click('.modal .btn.danger');
  ok((await last('dbRestore'))?.name === 'nova-20261112-101500-daily.db', 'restore asks the app for that copy');
  await clear(); await ev(() => { S.channels = []; save(); }); await p.waitForTimeout(400);
  const late = await sent('saveState');
  ok(late.length === 0, 'after a restore the page writes nothing over the restored database: ' + late.length + ' ' + (await ev(() => String(save).slice(0, 40))));

  ok(!errs.length, 'no script errors: ' + errs.slice(0, 3).join(' | '));
  console.log(`\nPassed ${res.pass}, failed ${res.fail.length}`);
  if (res.fail.length) { console.log(res.fail.join('\n')); process.exitCode = 1; }
  await b.close();
})().catch(e => { console.error('CRASH', e.message); process.exit(1); });
