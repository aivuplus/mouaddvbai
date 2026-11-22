/* Info bar designs: the setting, the HTML bar in the preview and the data the Windows bar gets.
   Run: node tests/ui/infobar-styles.cjs */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };
(async () => {
  const b = await chromium.launch();
  /* preview page: the HTML bar */
  let p = await b.newPage({ viewport: { width: 1366, height: 800 } });
  const errs = []; p.on('pageerror', e => errs.push(e.message));
  await p.addInitScript(() => { window.__NOVA_STATE = null; });
  await p.goto(URL_); await p.waitForTimeout(300);
  await p.evaluate(() => { go('preferences'); setCat = 'osd'; refresh(); });
  const opts = await p.$$eval('#set-osdStyle option', o => o.map(x => x.value));
  ok(JSON.stringify(opts) === JSON.stringify(['nova', 'glass', 'classic', 'light', 'minimal', 'enigma2']), 'six designs in Settings > Info bar (Enigma2 included)');
  for (const st of ['glass', 'classic', 'light', 'minimal', 'nova']) {
    await p.selectOption('#set-osdStyle', st);
    await p.evaluate(() => { go('live'); ibShow(0); });
    await p.waitForTimeout(150);
    ok(await p.evaluate(st => document.getElementById('ib')?.dataset.style === st, st), `HTML bar uses the ${st} design`);
    if (st === 'minimal') ok(await p.evaluate(() => !document.querySelector('#ib .ib > .ib-btns') && document.querySelector('#ib .ib-top > .ib-btns') && !document.querySelector('#ib .ib-btn span')), 'slim keeps one line: buttons as icons, no second line');
    /* edge to edge: the bar is as wide as the picture (no empty sides) */
    ok(await p.evaluate(() => { const s = document.getElementById('stage').getBoundingClientRect(), b = document.querySelector('#ib .ib').getBoundingClientRect(); return b.width > s.width * 0.95; }), `${st}: the bar fills the picture width`);
    await p.evaluate(() => { go('preferences'); setCat = 'osd'; refresh(); });
  }
  /* the buttons do what they say */
  await p.evaluate(() => { go('live'); ibShow(0); });
  await p.waitForTimeout(150);
  const ids = await p.$$eval('#ib .ib-btn', b => b.map(x => x.dataset.v));
  ok(['epg', 'fav', 'ipa', 'audio', 'sub', 'txt', 'set'].every(x => ids.includes(x)), 'buttons: guide, favorite, IP Audio, audio, subtitles, teletext, settings: ' + ids);
  const fav0 = await p.evaluate(() => curCh().fav.length);
  await p.click('#ib .ib-btn[data-v="fav"]');
  ok(await p.evaluate(f => curCh().fav.length !== f, fav0), 'the favorite button changes the favorite');
  await p.evaluate(() => { ibShow(0); }); await p.waitForTimeout(100);
  await p.click('#ib .ib-btn[data-v="epg"]');
  ok(await p.evaluate(() => S.view === 'epg'), 'the guide button opens the guide');
  await p.evaluate(() => go('live'));
  ok(await p.evaluate(() => { const d = infobarData(); return d.ch === 'CH 001' && 'rate' in d && d.sLabel === 'S' && d.qLabel === 'Q'; }), 'channel line, bit rate and S / Q labels for the Windows bar');
  /* the same data object goes to the Windows bar (cmd 'osd'); it carries the design */
  ok(await p.evaluate(() => { S.settings.osdStyle = 'classic'; return infobarData()?.style === 'classic'; }), 'the info bar data carries the design for the Windows bar');
  await p.close();
  /* Windows app: a button pressed on the bar over the picture comes back as osdAction */
  p = await b.newPage({ viewport: { width: 1366, height: 800 } });
  await p.addInitScript(() => { const ls = []; window.chrome = { webview: { postMessage: () => {}, addEventListener: (_, f) => ls.push(f) } }; window.__recv = m => ls.forEach(f => f({ data: m })); window.__NOVA_STATE = null; });
  await p.goto(URL_); await p.waitForTimeout(300);
  await p.evaluate(() => window.__recv({ evt: 'osdAction', act: 'epg' }));
  ok(await p.evaluate(() => S.view === 'epg'), 'Windows bar: the guide button opens the guide');
  await p.evaluate(() => window.__recv({ evt: 'osdAction', act: 'set' }));
  ok(await p.evaluate(() => S.view === 'preferences' && setCat === 'osd'), 'Windows bar: the settings button opens Settings > Info bar');
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await b.close();
  console.log(`\nPassed ${pass}, failed ${fail.length}`);
  process.exit(fail.length ? 1 : 0);
})();
