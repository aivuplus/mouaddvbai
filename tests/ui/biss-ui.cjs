/* BISS Manager in the Windows-app mode of the interface, against a fake engine (like mouaddvb-native.cjs).
   Proves what the page does: validation, add/edit/delete, duplicates, JSON import/export, saving, matching and the
   key sent with "play", and that "verified" is shown only when the engine reports it.
   It does not prove descrambling: that needs FFDecsa.dll, a tuner and an authorized scrambled feed.
   Test data only: invented keys, frequencies and service ids. */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
const res = { pass: 0, fail: [] };
const ok = (c, n) => { if (c) res.pass++; else { res.fail.push(n); console.log('FAIL', n); } };

const SAT = { id: 'satW', name: 'Test 30W', pos: 30, dir: 'W', port: 'None', uncommitted: 'None', motorPos: 0,
  tps: [{ id: 'tp1', freq: 11013, pol: 'H', sr: 7200, fec: '3/4', mod: 'QPSK', std: 'DVB-S', ro: '0.35', pilot: 'Auto' },
        { id: 'tp2', freq: 11100, pol: 'V', sr: 27500, fec: '3/4', mod: 'QPSK', std: 'DVB-S', ro: '0.35', pilot: 'Auto' }] };
const ch = (id, name, sid, f, p, vpid, extra = {}) => ({ id, lcn: sid, name, provider: 'Test', code: 'T', num: '', kind: 'news', q: 'SD', p1: '#333', p2: '#222', type: 'tv', sat: 'satW', f, p, tp: 0,
  sid, tsid: 7, onid: 100, vpid, apid: vpid + 1, audio: [], subs: [], fta: false, fav: [], locked: false, hidden: false, svcType: 1, ...extra });
const STATE = { v: 1, sats: [SAT], channels: [ch('c1', 'Feed One', 1, 11013, 'H', 256), ch('c2', 'Feed Two', 2, 11013, 'H', 512), ch('c3', 'Feed Three', 3, 11100, 'V', 768)], biss: [] };

let b;
(async () => {
  b = await chromium.launch();
  const page = async state => {
    const p = await b.newPage({ viewport: { width: 1600, height: 900 } });
    const errs = [];
    p.on('pageerror', e => errs.push(e.message));
    await p.addInitScript(st => {
      const ls = [];
      window.__sent = [];
      window.chrome = { webview: { postMessage: m => window.__sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => ls.push(f) } };
      window.__recv = m => ls.forEach(f => f({ data: m }));
      window.__NOVA_STATE = st;
    }, state);
    await p.goto(URL_); await p.waitForTimeout(250);
    p.errs = errs; p.setDefaultTimeout(5000);
    return p;
  };
  let p = await page(STATE);
  const sent = cmd => p.evaluate(c => window.__sent.filter(m => m.cmd === c), cmd);
  const last = async cmd => (await sent(cmd)).at(-1);
  const recv = m => p.evaluate(m => window.__recv(m), m);
  const go = v => p.evaluate(v => go(v), v);
  const save = () => p.click('.modal-foot .btn.primary');
  const keyErr = () => p.textContent('[data-err="key"]');
  const pickJson = async (obj, name = 'keys.json') => {
    const [fc] = await Promise.all([p.waitForEvent('filechooser'), p.click('[data-act="biss-import"]')]);
    await fc.setFiles({ name, mimeType: 'application/json', buffer: Buffer.from(typeof obj === 'string' ? obj : JSON.stringify(obj)) });
    await p.waitForTimeout(150);
  };

  /* 1. validation */
  await go('biss');
  ok((await p.textContent('.main')).includes('No keys yet'), 'empty list');
  await p.click('[data-act="biss-add"]'); await p.fill('#f-label', 'Bad'); await p.fill('#f-key', 'XYZ123'); await save();
  ok((await keyErr()).includes('0-9'), 'non-hex refused');
  await p.fill('#f-key', '1122334455'); await save();
  ok((await keyErr()).includes('12 or 16'), 'wrong length refused');
  await p.fill('#f-key', '00112233445566778899aabbccddeeff'); await save();
  ok((await keyErr()).includes('BISS2'), '32-digit key refused as BISS2 / AES (unsupported)');
  ok(await p.evaluate(() => S.biss.length === 0), 'nothing saved from refused input');

  /* 2. add with a hand link */
  await p.fill('#f-label', 'One'); await p.fill('#f-key', 'aa bb cc 11 22 33'); await p.selectOption('#f-target', 'c1'); await save();
  let k = await p.evaluate(() => S.biss[0]);
  ok(k && k.key === 'AABBCC3111223366' && k.target === 'c1', 'lower case with spaces normalized, checksum added');
  ok(k.link && k.link.kind === 'channel' && k.link.sid === 1 && k.link.freq === 11013 && k.link.pol === 'H' && k.link.pos === -300, 'channel identity saved with the link');
  ok((await p.textContent('.main')).includes('Stored, matched') && (await p.textContent('.main')).includes('linked by hand'), 'status: stored and matched (not "decrypted")');
  ok(!/Decrypted|Descrambling verified|Verified on air/.test(await p.textContent('tbody')), 'no verified/decrypted claim for a stored key');

  /* 3. duplicates and clashes */
  await p.click('[data-act="biss-add"]'); await p.fill('#f-label', 'Dup'); await p.fill('#f-key', 'AABBCC112233'); await p.selectOption('#f-target', 'c1'); await save();
  ok((await keyErr()).includes('already stored'), 'exact duplicate refused');
  await p.fill('#f-key', '445566778899'); await save();
  ok((await p.textContent('[data-err="target"]')).includes('Another key is already linked here'), 'second, different key for the same channel refused');
  await p.click('[data-act="modal-close"]');
  ok(await p.evaluate(() => S.biss.length === 1), 'still one key');

  /* 4. import (MouadDVB JSON with file fields) */
  await pickJson({ biss: [
    { id: 'f1', status: 'active', label: 'Two by SID', key: '1234 5678 9ABC', target: '', satpos: 3300, frequency: 11013, polarity: 'H', sid: 2, note: 'kept' },
    { id: 'f2', status: 'active', label: 'PID only', key: 'ABCDEF123456', pid: 768 },
    { id: 'f3', label: 'Three by PID', key: '0F0E0D0C0B0A', satpos: 3300, frequency: 11100000, polarity: 'V', pid: '0x0300' },
    { id: 'f4', label: 'Broken', key: '12' },
    { id: 'f5', label: 'Aes', key: '00112233445566778899AABBCCDDEEFF' },
    { id: 'f1', label: 'Two by SID', key: '123456789ABC', satpos: 3300, frequency: 11013, polarity: 'H', sid: 2 },
  ] });
  ok((await p.textContent('.modal')).includes('3 imported') && (await p.textContent('.modal')).includes('1 duplicates skipped'), 'import summary');
  ok((await p.textContent('.modal')).includes('Broken') && (await p.textContent('.modal')).includes('Aes'), 'invalid and unsupported records listed by name');
  await p.click('.modal-foot .btn.primary');
  k = await p.evaluate(() => S.biss.find(x => x.id === 'f1'));
  ok(k && k.satpos === 3300 && k.frequency === 11013 && k.polarity === 'H' && k.sid === 2 && k.status === 'active' && k.note === 'kept', 'file fields and unknown fields kept');
  const txt = await p.textContent('.main');
  ok(txt.includes('Feed Two') && txt.includes('by SID and frequency'), 'imported key matched to its channel by SID + frequency');
  ok(/PID only[\s\S]*Unmatched/.test(txt), 'PID-only key is not matched to any channel');
  ok(txt.includes('Feed Three') && txt.includes('by PID and frequency'), 'PID + frequency + polarization match (kHz frequency read)');
  await pickJson('{ not json');
  ok((await p.textContent('#toasts')).includes('could not be read as JSON'), 'broken JSON reported, no crash');
  await pickJson({ hello: 1 });
  ok((await p.textContent('#toasts')).includes('not a key list'), 'JSON without keys reported');
  ok(await p.evaluate(() => S.biss.length === 4), 'four keys after imports');

  /* 5. search and filters */
  await p.fill('#biss-q', 'three'); await p.waitForTimeout(50);
  ok(await p.locator('tr[data-biss]').count() === 1, 'search by name');
  await p.fill('#biss-q', ''); await p.click('[data-act="biss-f"][data-v="unmatched"]');
  ok(await p.locator('tr[data-biss]').count() === 1 && (await p.textContent('tbody')).includes('PID only'), 'filter: unmatched');
  await p.click('[data-act="biss-f"][data-v="all"]');

  /* 6. export keeps everything */
  await p.evaluate(() => { window.__sent.length = 0; });
  await p.click('[data-act="biss-export"]');
  const ex = JSON.parse((await last('saveFile')).text);
  const e1 = ex.biss.find(x => x.id === 'f1');
  ok(ex.app === 'YOURINADVB' && ex.kind === 'biss' && ex.biss.length === 4, 'export shape (readable by older versions)');
  ok(e1 && e1.satpos === 3300 && e1.pid === undefined && e1.sid === 2 && e1.note === 'kept' && Object.keys(e1)[0] === 'id', 'export keeps file fields, unknown fields and order');

  /* 7. saved state survives a restart */
  await p.evaluate(() => save()); await p.waitForTimeout(900);
  const st = JSON.parse((await last('saveState')).json);
  ok(st.biss.length === 4 && st.biss.find(x => x.id === 'f1').note === 'kept', 'keys written with the saved state');
  ok(p.errs.length === 0, 'no page errors (' + p.errs.join(' | ') + ')');
  await p.close();
  p = await page(st);
  await go('biss');
  ok(await p.evaluate(() => S.biss.length === 4 && S.biss[0].link?.sid === 1), 'keys and links back after restart');

  /* 8. the key sent with "play" */
  await recv({ evt: 'devices', tuners: [{ index: 0, name: 'Tuner A', maker: 'Test' }] });
  await recv({ evt: 'opened', name: 'Tuner A', capabilities: {} });
  const play = async id => { await p.evaluate(() => { window.__sent.length = 0; }); await p.evaluate(i => tune(i), id); return last('play'); };
  let pm = await play('c1');
  ok(pm.biss === 'AABBCC3111223366' && pm.bissHow === 'target' && pm.bissId, 'channel 1: hand-linked key sent');
  pm = await play('c2');
  ok(pm.biss === '1234569C789ABCCE' && pm.bissId === 'f1' && pm.bissHow === 'sid', 'channel 2: imported key (SID + frequency) sent');
  pm = await play('c3');
  ok(pm.bissId === 'f3' && pm.bissHow === 'pid', 'channel 3: PID + frequency key, not the PID-only one');
  ok(!(await p.textContent('#toasts')).includes('needs a decryption plugin'), 'no "needs a plugin" warning when a BISS key is linked');

  /* channels re-imported with new ids: the saved identity still finds the key */
  await p.evaluate(() => { S.channels = S.channels.map(c => ({ ...c, id: c.id + 'n' })); });
  pm = await play('c1n');
  ok(pm.biss === 'AABBCC3111223366' && pm.bissHow === 'link', 'after channel ids changed the key is found by its saved identity');
  pm = await play('c2n');
  ok(pm.bissId === 'f1', 'neighbour channel keeps its own key');

  /* conflict: two keys for one channel -> none sent */
  await p.evaluate(() => { S.biss.push({ id: 'zz', label: 'Twin', key: '9988776655AA', satpos: 3300, frequency: 11013, polarity: 'H', sid: 2 }); });
  pm = await play('c2n');
  ok(pm.biss === '' && pm.bissHow === 'conflict', 'two different keys at the same rank: no key sent');
  ok((await p.textContent('#toasts')).includes('Two different BISS keys'), 'conflict reported');
  await p.evaluate(() => { S.biss = S.biss.filter(x => x.id !== 'zz'); });

  /* 9. status from the engine: applied, verified, failed */
  pm = await play('c2n');
  await go('biss');
  await recv({ evt: 'mdapi', plugins: [], csa: { loaded: true }, program: { sid: 2, name: 'Feed Two', state: 'checking', active: true }, biss: { id: 'f1', label: 'Two by SID', state: 'checking', pesOk: 0, pesBad: 0 } });
  ok(/Two by SID[\s\S]*Applied, checking/.test(await p.textContent('tbody')), 'applied but not yet verified');
  ok(await p.evaluate(() => !S.biss.find(x => x.id === 'f1').verifiedAt), 'not marked verified yet');
  await recv({ evt: 'mdapi', plugins: [], csa: { loaded: true }, program: { sid: 2, name: 'Feed Two', state: 'descrambled', active: true }, biss: { id: 'f1', label: 'Two by SID', state: 'verified', pesOk: 12, pesBad: 0, channel: 'Feed Two' } });
  ok(/Two by SID[\s\S]*Descrambling verified/.test(await p.textContent('tbody')), 'verified only after the engine reports it');
  ok(await p.evaluate(() => { const b = S.biss.find(x => x.id === 'f1'); return !!b.verifiedAt && b.verifiedOn === 'Feed Two'; }), 'verification time and channel stored');
  await go('cam');
  ok((await p.textContent('#plug-box')).includes('Descrambled (verified)') && (await p.textContent('#plug-box')).includes('PES 12 / 12'), 'CAM page shows the measured state');
  await recv({ evt: 'mdapi', plugins: [], csa: { loaded: true }, program: { sid: 2, name: 'Feed Two', state: 'badkey', active: true }, biss: { id: 'f1', label: 'Two by SID', state: 'failed', pesOk: 0, pesBad: 9 } });
  ok((await p.textContent('#plug-box')).includes('Descrambling fails'), 'wrong key reported on the CAM page');
  ok((await p.textContent('#toasts')).includes('not descrambling'), 'wrong key reported');

  /* 10. editing a key while playing updates the engine without restarting the picture */
  await go('biss'); await p.evaluate(() => { window.__sent.length = 0; });
  await p.click('[data-act="biss-edit"][data-v="f1"]'); await p.fill('#f-key', '1111 2222 3333'); await save();
  const pk = await last('programKey');
  ok(pk && pk.to === 'engine' && pk.biss === '1111224422333388' && pk.bissId === 'f1', 'programKey sent with the new key');
  ok((await sent('play')).length === 0, 'no new "play" (picture not restarted)');
  ok(await p.evaluate(() => !S.biss.find(x => x.id === 'f1').verifiedAt), 'a changed key loses its old verification');
  ok(await p.evaluate(() => S.biss.find(x => x.id === 'f1').satpos === 3300), 'editing keeps the file fields');

  /* 11. delete */
  await p.click('[data-act="biss-del"][data-v="f2"]'); await p.click('.modal-foot .btn.danger, .modal-foot .btn.primary');
  ok(await p.evaluate(() => !S.biss.some(x => x.id === 'f2') && S.biss.length === 3), 'key deleted');
  ok(p.errs.length === 0, 'no page errors after restart (' + p.errs.join(' | ') + ')');

  /* 12. T2-MI whose PID is scrambled with BISS (analysis -> key -> scan -> save -> play) */
  await go('scan');
  await p.selectOption('#f-scan-mode', 'manual');
  await p.fill('#f-mf', '11382'); await p.fill('#f-ms', '30000'); await p.selectOption('#f-mstd', 'DVB-S2');
  await p.evaluate(() => { window.__sent.length = 0; });
  await p.click('[data-act="scan-analyze"]');
  await recv({ evt: 'analyzeResult', id: 'an', locked: true, seconds: 8, bytes: 65e6, packets: 347135, pat: true, sdt: true, nullPackets: 0, t2mi: [],
    pids: [{ pid: 2520, name: '', packets: 56488, scrambled: 56488 }, { pid: 2521, name: '', packets: 53231, scrambled: 53231 }, { pid: 92, name: '', packets: 4047, scrambled: 0 }] });
  let an = await p.textContent('#an-box');
  ok(an.includes('may be T2-MI feeds scrambled with BISS') && await p.locator('[data-act="scan-t2pid"]').count() === 2, 'analysis offers the big scrambled PIDs as possible scrambled T2-MI');
  await p.click('[data-act="scan-t2pid"][data-pid="2520"]');
  ok(await p.evaluate(() => scan.mt2 === '1' && scan.mt2pid === 2520) && await p.locator('#f-mt2key').count() === 1, 'T2-MI on with PID 2520, key field shown');
  await p.fill('#f-mt2key', 'a1b2c3 d4e5f6');
  await p.evaluate(() => { window.__sent.length = 0; });
  await p.click('[data-act="scan-start"]');
  const sm = await last('scan');
  ok(sm && sm.tune.t2mi === true && sm.tune.t2miPid === 2520 && sm.tune.t2miBiss === 'A1B2C316D4E5F6AF', 'scan asks the engine to descramble PID 2520 with the key before T2-MI');
  await recv({ evt: 'scanResult', id: 0, locked: true, complete: true, services: [
    { sid: 414, tsid: 1000, onid: 8916, name: 'Inner One', provider: 'T', serviceType: 0x19, freeToAir: true, streams: [{ pid: 301, kind: 'video', codec: 'H.264' }, { pid: 302, kind: 'audio', codec: 'AAC' }] }] });
  await p.click('[data-act="scan-save"]');
  const saved = await p.evaluate(() => {
    const ch = S.channels.find(c => c.sid === 414 && c.f === 11382), sat = S.sats[0], tp = sat.tps.find(x => x.t2mi && x.t2miPid === 2520);
    const key = S.biss.find(b => b.scope === 't2mi');
    return { ch: !!ch, sk: ch?.sk, tp: !!tp, keyOk: key && key.target === tp?.id && key.key === 'A1B2C316D4E5F6AF' && key.link?.t2miPid === 2520 };
  });
  ok(saved.ch && saved.tp && saved.sk === 'tp2520', 'inner channel and its T2-MI transponder (PID 2520) saved');
  ok(saved.keyOk, 'the key is saved in BISS Manager, linked to that transponder as a T2-MI PID key');
  pm = await play(await p.evaluate(() => S.channels.find(c => c.sid === 414 && c.f === 11382).id));
  const tq = await last('tune');
  ok(tq && tq.t2mi && tq.t2miPid === 2520 && tq.t2miBiss === 'A1B2C316D4E5F6AF' && tq.t2miBissId, 'playing the channel tunes with the T2-MI PID key');
  ok(pm.biss === '', 'the T2-MI PID key is not sent as the program key');
  const kid = await p.evaluate(() => S.biss.find(b => b.scope === 't2mi').id);
  await go('biss');
  await recv({ evt: 'signal', locked: true, t2mi: { pid: 2520, plp: 0, plps: [0], packets: 0, frames: 0, ts: 0, crcErrors: 0, key: { id: kid, label: 'k', pid: 2520, state: 'checking', packets: 900 } } });
  ok(/T2-MI PID 2520[\s\S]*Applied, checking/.test(await p.textContent('tbody')), 'T2-MI key: applied, checking');
  await recv({ evt: 'signal', locked: true, t2mi: { pid: 2520, plp: 0, plps: [0], packets: 4100, frames: 3000, ts: 90000, crcErrors: 0, key: { id: kid, label: 'k', pid: 2520, state: 'verified', packets: 9000, t2miPackets: 4100 } } });
  ok(await p.evaluate(id => !!S.biss.find(b => b.id === id).verifiedAt, kid), 'T2-MI key verified only when the engine reports CRC-valid T2-MI packets');
  ok(/T2-MI PID 2520[\s\S]*Descrambling verified/.test(await p.textContent('tbody')), 'status: descrambling verified');
  ok(p.errs.length === 0, 'no page errors in the T2-MI flow (' + p.errs.join(' | ') + ')');

  /* 12b. import a SoftCam-style fixed-key text file and use it for a T2-MI scan without retyping */
  await go('biss');
  await pickJson('; keys before T2-MI\n3300 11382 H 2520 A1B2C316D4E5F6AF\n3300 11382 H 2524 A1B2C316D4E5F6AF\n3300 11653 H 301 10203060405060F0\n', 'softcam.key');
  ok((await p.textContent('.modal, #toasts')).includes('3 imported') || await p.evaluate(() => S.biss.filter(b => b.scope === 't2mi').length >= 3), 'text key file imported as T2-MI keys');
  if (await p.locator('.modal').count()) await p.click('.modal-foot .btn.primary, .modal .btn');
  ok(await p.evaluate(() => S.biss.some(b => b.scope === 't2mi' && b.pid === 2520 && b.key === 'A1B2C316D4E5F6AF')), 'PID 2520 key stored as a T2-MI key');
  const row = await p.textContent('tbody');
  ok(row.includes('PID 2520'), 'key file keys shown in the manager');
  /* scanning a T2-MI transponder with that PID uses the imported key automatically */
  await p.evaluate(() => { const s = S.sats[0]; s.tps.push({ id: 'tp2520', freq: 11382, pol: 'H', sr: 30000, std: 'DVB-S2', mod: '8PSK', t2mi: true, t2miPid: 2520 }); scan.sat = s.id; });
  await go('scan');
  await p.selectOption('#f-scan-mode', 'manual');
  await p.fill('#f-mf', '11382'); await p.fill('#f-ms', '30000'); await p.selectOption('#f-mstd', 'DVB-S2'); await p.selectOption('#f-mmod', '8PSK');
  await p.selectOption('#f-mt2', '1'); await p.fill('#f-mt2pid', '2520');
  await p.evaluate(() => { scan.mt2key = ''; window.__sent.length = 0; });    /* nothing typed: the imported key must be found on its own */
  await p.click('[data-act="scan-start"]');
  const sm2 = await last('scan');
  ok(sm2 && sm2.tune.t2miBiss === 'A1B2C316D4E5F6AF' && sm2.tune.t2miBissId, 'scan used the imported key for PID 2520 without retyping it');

  /* 12c. late descrambling restarts the player once (VLC re-inits on clean data); fast descrambling does not */
  await recv({ evt: 'devices', tuners: [{ index: 0, name: 'Tuner A', maker: 'Test' }] });
  await recv({ evt: 'opened', name: 'Tuner A', capabilities: {} });
  // fast case: verified within 2.5s -> no restart
  await p.evaluate(() => { S.channels.push({ id: 'cf', name: 'Fast', sat: 'satW', f: 11013, p: 'H', sid: 77, tsid: 7, onid: 100, vpid: 200, apid: 201, type: 'tv', code: 'T', fav: [], audio: [], subs: [], fta: false }); });
  await p.evaluate(() => { window.__sent.length = 0; tune('cf'); });
  await p.waitForTimeout(50);
  let plays = await sent('play'); ok(plays.length === 1, 'one play on tune');
  await recv({ evt: 'mdapi', plugins: [], csa: { loaded: true }, program: { sid: 77, name: 'Fast', state: 'descrambled', active: true } });
  await p.waitForTimeout(50);
  ok((await sent('play')).length === 1, 'fast descramble: no extra restart');
  // late case: verified after >2.5s -> one restart
  await p.evaluate(() => { window.__sent.length = 0; tune('cf'); });
  await p.evaluate(() => { Engine.playStartedAt = Date.now() - 6000; });     // pretend 6s passed before the key arrived
  await recv({ evt: 'mdapi', plugins: [], csa: { loaded: true }, program: { sid: 77, name: 'Fast', state: 'scrambled', active: true } });
  await p.waitForTimeout(30);
  ok((await sent('play')).length === 1, 'still one play while scrambled');
  await recv({ evt: 'mdapi', plugins: [], csa: { loaded: true }, program: { sid: 77, name: 'Fast', state: 'descrambled', active: true } });
  await p.waitForTimeout(50);
  ok((await sent('play')).length === 2, 'late descramble: player restarted once');
  await recv({ evt: 'mdapi', plugins: [], csa: { loaded: true }, program: { sid: 77, name: 'Fast', state: 'descrambled', active: true } });
  await p.waitForTimeout(50);
  ok((await sent('play')).length === 2, 'restart happens only once per tune');
  ok(p.errs.length === 0, 'no page errors in clean-restart (' + p.errs.join(' | ') + ')');

  /* 13. Arabic */  /* 13. Arabic */
  await p.evaluate(() => { S.lang = 'ar'; refresh(); });
  ok((await p.textContent('.main')).includes('مفتاح') || (await p.textContent('.main')).includes('إدارة BISS'), 'Arabic labels');
  await b.close();
  console.log(`\nPassed ${res.pass}, failed ${res.fail.length}`);
  process.exitCode = res.fail.length ? 1 : 0;
})().catch(async e => { console.log('CRASH', e.message); process.exitCode = 1; try { await b.close(); } catch (x) { /* already closed */ } });
