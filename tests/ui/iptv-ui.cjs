/* IPTV screen against a fake Windows app with invented data (no real subscription, no real server).
   Run: node tests/ui/iptv-ui.cjs */
const { chromium } = require('playwright');
const path = require('path');
const URL_ = 'file://' + path.join(__dirname, '..', '..', 'src/NOVA.UI/wwwroot/index.html');
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

async function page(b, opts = {}) {
  const p = await b.newPage({ viewport: { width: 1280, height: 820 } });
  const errs = []; p.on('pageerror', e => errs.push(e.message));
  await p.addInitScript(o => {
    const ls = []; window.__sent = [];
    const now = Math.floor(Date.now() / 1000);
    /* the fake app: one Xtream subscription (live + movies + series) unless told to start empty */
    const DB = { subs: o.empty ? [] : [{ id: 'sub1', name: 'Test IPTV', kind: 'xtream', host: 'tv.example.invalid', user: 'demo', status: 'active', expires: now + 5 * 86400, updated: now, live: 3, movies: 2, series: 1 }] };
    const items = {
      live: [{ id: '101', name: 'News One', cat: '1', num: 1 }, { id: '102', name: 'Sport Two', cat: '2', num: 2 }, { id: '103', name: 'Kids Three', cat: '2', num: 3 }],
      movies: [{ id: '5001', name: 'Film Alpha', cat: '7', year: '2020', rating: '7.1' }, { id: '5002', name: 'Film Beta', cat: '7', year: '2021' }],
      series: [{ id: '9', name: 'Show Gamma', cat: '8', year: '2019' }],
    };
    const answer = m => {
      const r = { reply: true, id: m.id, ok: true };
      const sec = items[m.section] || [];
      switch (m.cmd) {
        case 'iptvSubs': r.subs = DB.subs; break;
        case 'iptvCats': r.cats = m.section === 'live' ? [{ id: '1', name: 'News', count: 1 }, { id: '2', name: 'Other', count: 2 }] : [{ id: m.section === 'movies' ? '7' : '8', name: 'All', count: sec.length }]; break;
        case 'iptvItems': { let l = sec.filter(i => m.cat == null || i.cat === m.cat).filter(i => !m.q || i.name.toLowerCase().includes(m.q.toLowerCase())); r.total = l.length; r.items = l.slice(m.offset, m.offset + m.limit).map(i => ({ ...i, sub: m.sub, section: m.section, logo: '' })); break; }
        case 'iptvSearch': r.items = Object.entries(items).flatMap(([s, l]) => l.filter(i => i.name.toLowerCase().includes(m.q.toLowerCase())).map(i => ({ ...i, sub: 'sub1', section: s, logo: '' }))); break;
        case 'iptvSeries': r.info = { name: 'Show Gamma', plot: 'Invented plot.', seasons: [{ season: '1', episodes: [{ id: '91', num: '1', title: 'Pilot', ext: 'mkv' }, { id: '92', num: '2', title: 'Second', ext: 'mkv' }] }, { season: '2', episodes: [{ id: '93', num: '1', title: 'Back', ext: 'mp4' }] }] }; break;
        case 'iptvInfo': r.info = { plot: 'An invented film.', year: '2020', genre: 'Drama' }; break;
        case 'iptvPlay': if (m.item === 'bad') { r.ok = false; r.error = 'bad_item'; } break;
        case 'iptvSave': case 'iptvImport':
          if (m.data.kind === 'xtream' && m.data.pass === 'wrong') { r.ok = false; r.error = 'login'; break; }
          DB.subs.push({ id: 'sub2', name: m.data.name || 'IPTV', kind: m.data.kind, host: 'list.example.invalid', fromFile: !!m.text, live: 2, movies: 0, series: 0, status: '', expires: 0, updated: now });
          items.live.push({ id: '0', name: 'From List', cat: '1' }); r.sub = 'sub2'; r.counts = { live: 2, movies: 0, series: 0 }; break;
        case 'iptvDelete': DB.subs = DB.subs.filter(s => s.id !== m.sub); break;
        case 'iptvRefresh': r.counts = { live: 3, movies: 2, series: 1 }; break;
      }
      return r;
    };
    window.chrome = { webview: { postMessage: m => { const c = JSON.parse(JSON.stringify(m)); window.__sent.push(c); if (/^iptv/.test(c.cmd)) setTimeout(() => { const a = JSON.parse(JSON.stringify(answer(c))); ls.forEach(f => f({ data: a })); }, 15); }, addEventListener: (_, f) => ls.push(f) } };
    window.__recv = m => ls.forEach(f => f({ data: m })); window.__NOVA_STATE = null;
  }, opts);
  await p.goto(URL_); await p.waitForTimeout(250);
  return { p, errs, sent: c => p.evaluate(c => window.__sent.filter(m => m.cmd === c), c) };
}

(async () => {
  const b = await chromium.launch();
  let { p, errs, sent } = await page(b);
  ok(await p.locator('nav [data-v="iptv"]').count() === 1, 'IPTV is in the main navigation');
  await p.click('nav [data-v="iptv"]');
  await p.waitForSelector('.ip-card');
  const tabs = await p.$$eval('.ip-tabs button', bs => bs.map(b => b.dataset.v));
  ok(JSON.stringify(tabs) === JSON.stringify(['live', 'movies', 'series', 'fav', 'search']), 'tabs: only the sections the subscription has, plus Favorites and Search: ' + tabs);
  ok((await p.textContent('.ip-bar')).includes('5 days left'), 'end date of the subscription with days left');
  ok((await p.textContent('#toasts')).includes('days left'), 'warning when the subscription ends within a week');
  ok(await p.locator('.ip-card').count() === 3, 'live channels listed');
  await p.click('[data-act="ip-cat"][data-v="2"]'); await p.waitForTimeout(80);
  ok(await p.locator('.ip-card').count() === 2, 'category filter');
  await p.fill('#ip-q', 'kids'); await p.waitForTimeout(450);
  ok(await p.locator('.ip-card').count() === 1 && (await p.inputValue('#ip-q')) === 'kids', 'search inside the list keeps the typed text');
  /* play a channel: the app gets ids only and the picture goes to the IPTV stage */
  await p.click('.ip-card .ip-hit');
  await p.waitForSelector('#iptv-stage');
  const play = (await sent('iptvPlay')).at(-1);
  ok(play && play.sub === 'sub1' && play.section === 'live' && play.item === '103' && !('url' in play), 'play sends subscription, section and id (no address)');
  await p.waitForTimeout(300);
  const rect = await p.evaluate(() => window.__sent.filter(m => m.cmd === 'videoRect').at(-1));
  const st = await p.$eval('#iptv-stage', e => { const r = e.getBoundingClientRect(); return { x: r.left, w: r.width }; });
  ok(rect?.show === true && Math.abs(rect.x - st.x) < 1 && Math.abs(rect.w - st.w) < 1, 'the native picture is placed on the IPTV stage');
  await p.click('[data-act="ip-theater"]');
  ok(await p.evaluate(() => document.documentElement.classList.contains('ip-theater')) && (await sent('fullscreen')).at(-1)?.on === true, 'full screen');
  await p.keyboard.press('Escape');
  ok(!(await p.evaluate(() => document.documentElement.classList.contains('ip-theater'))), 'Escape leaves full screen');
  /* favorites */
  await p.click('.ip-card .ip-fav');
  ok(await p.evaluate(() => S.iptvFav.length === 1 && !JSON.stringify(S.iptvFav).includes('http')), 'favorite kept with id and name only');
  /* movies: poster cards and details */
  await p.click('[data-act="ip-tab"][data-v="movies"]'); await p.waitForSelector('.ip-card.ip-poster');
  ok(await p.locator('.ip-card.ip-poster').count() === 2, 'movies as poster cards');
  await p.click('.ip-card.ip-poster .ip-hit'); await p.waitForSelector('.ip-detail-top');
  ok((await p.textContent('.ip-detail')).includes('An invented film.'), 'movie details');
  await p.click('.ip-detail .btn.primary'); await p.waitForTimeout(80);
  ok((await sent('iptvPlay')).at(-1)?.item === '5001', 'movie plays from its details');
  /* series: seasons and episodes */
  await p.click('[data-act="ip-tab"][data-v="series"]'); await p.waitForSelector('.ip-card.ip-poster');
  await p.click('.ip-card.ip-poster .ip-hit'); await p.waitForSelector('.ip-eps');
  ok(await p.locator('.ip-eps .list-item').count() === 2, 'season 1 episodes');
  await p.click('.ip-seasons button:nth-child(2)');
  ok(await p.locator('.ip-eps .list-item').count() === 1, 'season 2 episodes');
  await p.click('.ip-eps .list-item'); await p.waitForTimeout(80);
  const ep = (await sent('iptvPlay')).at(-1);
  ok(ep?.section === 'series' && ep.item === '93' && ep.ext === 'mp4', 'episode plays with its id and container');
  ok((await p.textContent('.ip-player-head')).includes('Season 2'), 'player title names the season and episode');
  /* search across subscriptions */
  await p.click('[data-act="ip-tab"][data-v="search"]');
  await p.fill('#ip-sq', 'film'); await p.waitForTimeout(500);
  ok(await p.locator('.ip-card').count() === 2, 'search finds movies by name');
  /* favorites tab */
  await p.click('[data-act="ip-tab"][data-v="fav"]');
  ok(await p.locator('.ip-card').count() === 1, 'favorites tab');
  /* leaving the screen stops IPTV */
  const stops = (await sent('stop')).length;
  await p.click('nav [data-v="epg"]');
  ok((await sent('stop')).length === stops + 1, 'leaving the IPTV screen stops its playback');
  /* an error from the app is explained */
  await p.click('nav [data-v="iptv"]'); await p.waitForSelector('.ip-card');
  await p.evaluate(() => ipPlay({ sub: 'sub1', section: 'live', id: 'bad', name: 'x' }));
  ok((await p.textContent('#toasts')).includes('no longer in the list'), 'play error explained');
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await p.close();

  /* starting without a subscription; a wrong password; adding an M3U address */
  ({ p, errs, sent } = await page(b, { empty: true }));
  await p.evaluate(() => go('iptv')); await p.waitForTimeout(150);
  ok((await p.textContent('.main')).includes('No IPTV subscription yet'), 'empty state');
  await p.click('.empty [data-act="ip-add"][data-v="xtream"]');
  await p.fill('[name=host]', 'tv.example.invalid:8080'); await p.fill('[name=user]', 'demo'); await p.fill('[name=pass]', 'wrong');
  await p.click('.modal-foot .btn.primary'); await p.waitForTimeout(100);
  ok((await p.textContent('#toasts')).includes('refused the user name or password') && await p.locator('.modal').count() === 1, 'wrong password: explained, the form stays open');
  const save = (await sent('iptvSave')).at(-1);
  ok(save?.data?.host === 'tv.example.invalid:8080' && save.data.kind === 'xtream', 'Xtream form sends host, user and password to the app');
  await p.click('.modal [data-act$="-mode"][data-v="m3u"]');
  await p.fill('[name=name]', 'My list'); await p.fill('[name=url]', 'https://list.example.invalid/get.php?x=1');
  await p.click('.modal-foot .btn.primary'); await p.waitForSelector('.ip-card');
  ok((await p.textContent('#toasts')).includes('Subscription ready') && (await p.textContent('.ip-bar')).includes('My list'), 'M3U address added and opened');
  ok(!(await p.evaluate(() => JSON.stringify(S))).includes('list.example.invalid/get.php'), 'the list address is not kept in the page state');
  ok(!errs.length, 'no script errors: ' + errs.join(' | '));
  await b.close();
  console.log(`\nPassed ${pass}, failed ${fail.length}`);
  process.exit(fail.length ? 1 : 0);
})();
