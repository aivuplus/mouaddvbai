/* IP Audio stations come back from the saved state (the app's database, injected as window.__NOVA_STATE)
   and show in the picker of the bottom bar. Invented stations only. Run: node tests/ui/ipaudio-db.cjs */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };
(async () => {
  const b = await chromium.launch();
  const p = await b.newPage({ viewport: { width: 1280, height: 800 } });
  const errs = [];
  p.on('pageerror', e => errs.push(e.message));
  await p.addInitScript(() => {
    const ls = [];
    window.__sent = [];
    window.chrome = { webview: { postMessage: m => window.__sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => ls.push(f) } };
    window.__recv = m => ls.forEach(f => f({ data: m }));
    window.__NOVA_STATE = { v: 1, ipaudio: { vol: 55, stations: [
      { id: 'st1', name: 'محطة الاختبار', group: 'أخبار', url: 'https://example.invalid/a.mp3', logo: '', link: '' },
      { id: 'st2', name: 'Saved Station Two', group: 'Music', url: 'http://example.invalid/b', logo: '', link: '' }] } };
  });
  await p.goto(URL_); await p.waitForTimeout(300);
  ok(await p.evaluate(() => S.ipaudio.stations.length) === 2 && await p.evaluate(() => S.ipaudio.vol) === 55, 'stations and volume restored from the saved state');
  await p.click('#status [data-act="ipa-pick"]'); await p.waitForSelector('#ipa-picker');
  const txt = await p.textContent('#ipa-pick-list');
  ok(txt.includes('محطة الاختبار') && txt.includes('Saved Station Two'), 'picker shows the saved stations (Arabic name intact)');
  await p.click('#ipa-pick-list [data-act="ipa-play"] >> nth=1');
  const m = (await p.evaluate(() => window.__sent.filter(x => x.cmd === 'radioPlay'))).at(-1);
  ok(m && m.url === 'http://example.invalid/b' && m.volume === 55, 'a saved station plays with its saved volume');
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  console.log(`\nPassed ${pass}, failed ${fail.length}`);
  if (fail.length) process.exitCode = 1;
  await b.close();
})().catch(e => { console.error('CRASH', e.message); process.exit(1); });
