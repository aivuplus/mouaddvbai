/* Weather (top bar, details, Settings) against a fake Windows app with an invented forecast.
   Run: node tests/ui/weather-ui.cjs */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

async function page(b, mode = 'ok') {
  const p = await b.newPage({ viewport: { width: 1366, height: 800 } });
  const errs = []; p.on('pageerror', e => errs.push(e.message));
  await p.addInitScript(mode => {
    const ls = []; window.__sent = [];
    const now = Math.floor(Date.now() / 1000), day = d => new Date(Date.now() + d * 86400000).toISOString().slice(0, 10);
    const data = { fetched: now, stale: mode === 'stale', error: mode === 'stale' ? 'network' : undefined,
      now: { time: now, temp: 18.4, symbol: 'partlycloudy_day', wind: 4, humidity: 63, precip: 0 },
      hours: [{ time: now + 3600, temp: 19, symbol: 'clearsky_day' }, { time: now + 7200, temp: 17.2, symbol: 'rain' }],
      days: [{ date: day(0), min: 12.1, max: 19.6, symbol: 'clearsky_day', precip: null }, { date: day(1), min: 10, max: 15, symbol: 'rainandthunder', precip: 4.2 }] };
    const answer = m => {
      const r = { reply: true, id: m.id, ok: true };
      if (m.cmd === 'weatherFind') r.places = [{ name: 'Testville', label: 'Testville, Invented Land', lat: 33.5731, lon: -7.5898 }];
      if (m.cmd === 'weather') { if (mode === 'down') { r.ok = false; r.error = 'network'; } else r.data = data; }
      return r;
    };
    window.chrome = { webview: { postMessage: m => { const c = JSON.parse(JSON.stringify(m)); window.__sent.push(c); if (/^weather/.test(c.cmd)) setTimeout(() => { const a = answer(c); ls.forEach(f => f({ data: a })); }, 15); }, addEventListener: (_, f) => ls.push(f) } };
    window.__NOVA_STATE = null;
  }, mode);
  await p.goto(URL_); await p.waitForTimeout(250);
  return { p, errs, sent: c => p.evaluate(c => window.__sent.filter(m => m.cmd === c), c) };
}

(async () => {
  const b = await chromium.launch();
  let { p, errs, sent } = await page(b);
  ok((await p.textContent('#wx-chip')).includes('Weather'), 'without a city the top bar invites to choose one');
  ok((await sent('weather')).length === 0, 'no forecast is asked before a city is chosen');
  await p.click('#wx-chip');
  ok(await p.locator('#wx-set').count() === 1, 'the chip opens Settings > Weather');
  await p.fill('#wx-q', 'Testville'); await p.press('#wx-q', 'Enter');
  await p.waitForSelector('[data-act="wx-pick"]');
  ok((await sent('weatherFind')).at(-1)?.q === 'Testville', 'city search goes to the app');
  await p.click('[data-act="wx-pick"]'); await p.waitForTimeout(150);
  const w = (await sent('weather')).at(-1);
  ok(w?.lat === 33.5731 && w?.lon === -7.5898, 'forecast asked for the chosen coordinates');
  ok(await p.evaluate(() => S.weather.city?.name === 'Testville'), 'city saved');
  ok((await p.textContent('#wx-chip')).includes('18°') && (await p.getAttribute('#wx-chip', 'data-tip')).includes('Testville'), 'top bar shows the real temperature from the answer');
  await p.click('#wx-chip');
  const m = await p.textContent('#wx-modal-body');
  ok(m.includes('Partly cloudy') && m.includes('63%') && m.includes('14 km/h'), 'details: condition, humidity, wind');
  ok(m.includes('20°') && m.includes('Thunderstorm') && m.includes('4.2 mm'), 'daily forecast with min/max, condition and rain');
  ok(m.includes('MET Norway') && m.includes('OpenStreetMap'), 'sources named');
  await p.click('.modal-foot [data-act="wx-settings"]');
  await p.click('[data-act="wx-unit"][data-v="F"]');
  ok((await p.textContent('#wx-chip')).includes('65°'), 'Fahrenheit');
  await p.click('#wx-set input[data-chg="wx-show"]');
  ok(await p.locator('#wx-chip').count() === 0, 'the top bar weather can be hidden');
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await p.close();

  /* offline with an old forecast, and offline without any */
  ({ p, errs } = await page(b, 'stale'));
  await p.evaluate(() => { S.weather = { city: { name: 'Testville', label: 'Testville', lat: 1, lon: 2 }, show: true, unit: 'C' }; renderChrome(); wxLoad(true); });
  await p.waitForTimeout(200);
  ok(await p.locator('#wx-chip .wx-old').count() === 1, 'old forecast marked in the top bar');
  await p.click('#wx-chip');
  ok((await p.textContent('#wx-modal-body')).includes('Showing the forecast from'), 'old forecast explained');
  await p.close();
  ({ p, errs } = await page(b, 'down'));
  await p.evaluate(() => { S.weather = { city: { name: 'Testville', label: 'Testville', lat: 1, lon: 2 }, show: true, unit: 'C' }; renderChrome(); wxLoad(true); });
  await p.waitForTimeout(200);
  ok((await p.textContent('#wx-chip')).includes('N/A') && !/\d°/.test(await p.textContent('#wx-chip')), 'no internet and no saved forecast: N/A, no number');
  await p.click('#wx-chip');
  ok((await p.textContent('#wx-modal-body')).includes('No internet connection'), 'error explained');
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await b.close();
  console.log(`\nPassed ${pass}, failed ${fail.length}`);
  process.exit(fail.length ? 1 : 0);
})();
