/* Subtitles: the external file button, the answer of the app, and the subtitle settings. Run: node tests/ui/subtitles-ui.cjs */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };
(async () => {
  const b = await chromium.launch();
  const p = await b.newPage({ viewport: { width: 1366, height: 800 } });
  const errs = []; p.on('pageerror', e => errs.push(e.message));
  await p.addInitScript(() => {
    const ls = []; window.__sent = [];
    window.chrome = { webview: { postMessage: m => window.__sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => ls.push(f) } };
    window.__recv = m => ls.forEach(f => f({ data: m })); window.__NOVA_STATE = null;
  });
  await p.goto(URL_); await p.waitForTimeout(250);
  const recv = m => p.evaluate(m => window.__recv(m), m);
  /* the tracks list from the app, with the button for a subtitle file */
  await p.evaluate(() => { const b = document.createElement('button'); b.id = 'anchor'; b.dataset.act = 'tracks'; b.textContent = 'CC'; b.style.cssText = 'position:fixed;top:300px;left:300px;z-index:99999;width:40px;height:30px'; document.body.append(b); });
  await p.click('#anchor');
  await recv({ evt: 'tracks', audio: [{ id: 1, name: 'Arabic' }], subs: [{ id: -1, name: 'Disable' }, { id: 3, name: 'Track 1 - [Arabic]' }] });
  ok(await p.locator('[data-act="sub-file"]').count() === 1, 'Audio and subtitles list has "Load subtitle file"');
  ok((await p.textContent('.pop')).includes('Track 1 - [Arabic]'), 'embedded subtitle tracks listed');
  await p.click('[data-act="sub-file"]');
  ok(await p.evaluate(() => window.__sent.some(m => m.cmd === 'subFile')), 'the button asks the app to open the file dialog');
  await recv({ evt: 'subFileLoaded', ok: true, name: 'film.ar.srt' });
  ok((await p.textContent('#toasts')).includes('film.ar.srt'), 'loaded file confirmed');
  await recv({ evt: 'subFileLoaded', ok: false, name: 'x.srt' });
  ok((await p.textContent('#toasts')).includes('could not use that subtitle file'), 'refused file explained');
  /* settings */
  await p.evaluate(() => { go('preferences'); setCat = 'video'; refresh(); });
  ok(await p.locator('#set-subSize').count() === 1 && await p.locator('#set-subMargin').count() === 1 && await p.locator('#set-subEnc').count() === 1, 'size, position and encoding settings');
  await p.selectOption('#set-subEnc', 'Windows-1256');
  ok(await p.evaluate(() => S.settings.subEnc === 'Windows-1256'), 'encoding saved for the app to read at start');
  ok((await p.textContent('.main')).includes('next start of YOURINADVB'), 'the page says when these settings apply');
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await b.close();
  console.log(`\nPassed ${pass}, failed ${fail.length}`);
  process.exit(fail.length ? 1 : 0);
})();
