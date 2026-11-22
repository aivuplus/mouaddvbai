/* Trial and license screens of the Windows app against a fake app. Run: node tests/ui/license-ui.cjs */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };
async function page(b) {
  const p = await b.newPage({ viewport: { width: 1280, height: 800 } });
  const errs = []; p.on('pageerror', e => errs.push(e.message));
  await p.addInitScript(() => {
    const ls = []; window.__sent = [];
    window.chrome = { webview: { postMessage: m => window.__sent.push(JSON.parse(JSON.stringify(m))), addEventListener: (_, f) => ls.push(f) } };
    window.__recv = m => ls.forEach(f => f({ data: m })); window.__NOVA_STATE = null;
  });
  await p.goto(URL_); await p.waitForTimeout(250);
  return { p, errs, recv: m => p.evaluate(m => window.__recv(m), m), sent: c => p.evaluate(c => window.__sent.filter(m => m.cmd === c), c) };
}
const lic = (o = {}) => ({ evt: 'license', configured: true, allowed: true, state: 'trial', ends: Math.floor(Date.now() / 1000) + 5 * 86400, daysLeft: 5, offline: false, key: '', machine: 'ABCDEF0123456789', machineFull: 'abcdef0123456789'.repeat(4), ...o });
(async () => {
  const b = await chromium.launch();
  /* trial with 5 days left */
  let { p, errs, recv, sent } = await page(b);
  await recv(lic());
  ok(await p.locator('#lic-gate').count() === 0, 'trial: no blocking screen');
  ok((await p.textContent('#status')).includes('5 days left'), 'trial days in the bottom bar');
  ok((await p.textContent('#toasts')).includes('5 days left'), 'warning a week before the end');
  await p.evaluate(() => { go('preferences'); setCat = 'license'; refresh(); });
  const body = await p.textContent('.main');
  ok(body.includes('ABCDEF0123456789') && body.includes('© Mouad — All Rights Reserved') && body.includes('t.me/Kingsharing1'), 'Settings, License: PC id, copyright, Telegram');
  /* expiry during the session: never interrupts */
  await recv(lic({ allowed: false, state: 'expired', ends: null, daysLeft: null }));
  ok(await p.locator('#lic-gate').count() === 0, 'expiry in the middle of a session does not block what is playing');
  await p.close();

  /* expired at start */
  ({ p, errs, recv, sent } = await page(b));
  await recv(lic({ allowed: false, state: 'expired', ends: null, daysLeft: null }));
  ok(await p.locator('#lic-gate').count() === 1, 'expired at start: license screen');
  const gate = await p.textContent('#lic-gate');
  ok(gate.includes('The free trial has ended') && gate.includes('Telegram') && gate.includes('© Mouad'), 'screen has the title, Telegram and the copyright');
  ok(await p.evaluate(() => { const r = window.__sent.filter(m => m.cmd === 'videoRect').at(-1); return !r || r.show === false; }), 'the native picture is hidden under the license screen');
  await p.fill('#lic-key', 'not a key'); await p.click('[data-act="lic-activate"]');
  ok((await sent('licenseActivate')).length === 0 && (await p.textContent('#toasts')).includes('not valid'), 'a malformed key is refused before asking the server');
  await p.fill('#lic-key', 'mdvb-abcde-fghjk-mnpqr-stuvw'); await p.click('[data-act="lic-activate"]');
  ok((await sent('licenseActivate')).at(-1)?.key === 'MDVB-ABCDE-FGHJK-MNPQR-STUVW', 'the key goes to the app (upper case)');
  await recv({ evt: 'licenseResult', ok: false, error: 'other_device' });
  ok((await p.textContent('#toasts')).includes('another PC'), 'key of another PC: explained');
  await recv({ evt: 'licenseResult', ok: true }); await recv(lic({ state: 'licensed', ends: null, daysLeft: null }));
  ok(await p.locator('#lic-gate').count() === 0, 'after activation the screen closes');
  ok(!(await p.textContent('#status')).includes('days left'), 'licensed: no chip in the bottom bar');
  await p.close();

  /* the app refused to play */
  ({ p, errs, recv, sent } = await page(b));
  await recv(lic({ allowed: true, state: 'checking', ends: null, daysLeft: null }));
  await recv({ evt: 'licenseRequired' });
  ok(await p.locator('#lic-gate').count() === 1, 'when the app refuses to play, the license screen shows');
  await p.click('[data-act="lic-check"]'); ok((await sent('licenseCheck')).length === 1, 'Check again asks the app');
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await b.close();
  console.log(`\nPassed ${pass}, failed ${fail.length}`);
  if (fail.length) process.exitCode = 1;
})().catch(e => { console.error('CRASH', e.message); process.exit(1); });
