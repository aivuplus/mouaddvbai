/* Weather for a city the user chooses (Settings > Weather). Forecast from MET Norway, city search from
   OpenStreetMap Nominatim; both are asked by the Windows app (WeatherService), which keeps the last forecast so
   it can still be shown offline, marked as old. Nothing is shown before a real answer arrives. */
const WXS = () => (S.weather ||= { city: null, show: true, unit: 'C' });
const WX = { data: null, err: '', busy: false, at: 0, places: [], searching: false, q: '' };

Object.assign(ICONS, {
  'wx-sun': '<circle cx="12" cy="12" r="4"></circle><path d="M12 2v2M12 20v2M4.93 4.93l1.41 1.41M17.66 17.66l1.41 1.41M2 12h2M20 12h2M6.34 17.66l-1.41 1.41M19.07 4.93l-1.41 1.41"></path>',
  'wx-moon': '<path d="M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z"></path>',
  'wx-cloud': '<path d="M17.5 19H9a7 7 0 1 1 6.71-9h1.79a4.5 4.5 0 1 1 0 9Z"></path>',
  'wx-partly': '<path d="M12 2v2"></path><path d="m4.93 4.93 1.41 1.41"></path><path d="M20 12h2"></path><path d="m19.07 4.93-1.41 1.41"></path><path d="M15.947 12.65a4 4 0 0 0-5.925-4.128"></path><path d="M13 22H7a5 5 0 1 1 4.9-6H13a3 3 0 0 1 0 6Z"></path>',
  'wx-rain': '<path d="M4 14.899A7 7 0 1 1 15.71 8h1.79a4.5 4.5 0 0 1 2.5 8.242"></path><path d="M16 14v6"></path><path d="M8 14v6"></path><path d="M12 16v6"></path>',
  'wx-snow': '<path d="M4 14.899A7 7 0 1 1 15.71 8h1.79a4.5 4.5 0 0 1 2.5 8.242"></path><path d="M8 15h.01M8 19h.01M12 17h.01M12 21h.01M16 15h.01M16 19h.01"></path>',
  'wx-thunder': '<path d="M6 16.326A7 7 0 1 1 15.71 8h1.79a4.5 4.5 0 0 1 .5 8.973"></path><path d="m13 12-3 5h4l-3 5"></path>',
  'wx-fog': '<path d="M4 14.899A7 7 0 1 1 15.71 8h1.79a4.5 4.5 0 0 1 2.5 8.242"></path><path d="M16 17H7"></path><path d="M17 21H9"></path>',
  'wx-wind': '<path d="M12.8 19.6A2 2 0 1 0 14 16H2"></path><path d="M17.5 8a2.5 2.5 0 1 1 2 4H2"></path><path d="M9.8 4.4A2 2 0 1 1 11 8H2"></path>',
  'wx-drop': '<path d="M12 22a7 7 0 0 0 7-7c0-2-1-3.9-3-5.5s-3.5-4-4-6.5c-.5 2.5-2 4.9-4 6.5C6 11.1 5 13 5 15a7 7 0 0 0 7 7z"></path>',
});

/* MET symbol codes: https://api.met.no/weatherapi/weathericon/2.0/documentation */
function wxKind(code = '') {
  const night = /_night$/.test(code), base = code.replace(/_(day|night|polartwilight)$/, '');
  if (!base) return null;
  if (base.includes('thunder')) return { icon: 'wx-thunder', label: 'Thunderstorm' };
  if (base.includes('snow')) return { icon: 'wx-snow', label: base.includes('showers') ? 'Snow showers' : 'Snow' };
  if (base.includes('sleet')) return { icon: 'wx-snow', label: 'Sleet' };
  if (base.includes('rain')) return { icon: 'wx-rain', label: base.includes('showers') ? 'Rain showers' : base.startsWith('light') ? 'Light rain' : base.startsWith('heavy') ? 'Heavy rain' : 'Rain' };
  if (base === 'fog') return { icon: 'wx-fog', label: 'Fog' };
  if (base === 'cloudy') return { icon: 'wx-cloud', label: 'Cloudy' };
  if (base === 'partlycloudy') return { icon: 'wx-partly', label: 'Partly cloudy' };
  if (base === 'fair') return { icon: night ? 'wx-moon' : 'wx-partly', label: 'Fair' };
  if (base === 'clearsky') return { icon: night ? 'wx-moon' : 'wx-sun', label: 'Clear sky' };
  return { icon: 'wx-cloud', label: base };
}
const wxTemp = c => (c == null ? 'N/A' : `${Math.round(WXS().unit === 'F' ? c * 9 / 5 + 32 : c)}°`);
const WX_ERR = { network: 'No internet connection, or the weather service cannot be reached.', timeout: 'The weather service took too long to answer.', http: 'The weather service answered with an error.', busy: 'The weather service is busy. Try again later.', format: 'The weather answer could not be read.' };
const wxErr = e => t(WX_ERR[e] || 'The weather could not be loaded.');

async function wxLoad(force = false) {
  const c = WXS().city;
  if (!NATIVE || !c || WX.busy) return;
  if (!force && WX.data && Date.now() - WX.at < 30 * 60000) return;
  WX.busy = true;
  const r = await hostAsk({ cmd: 'weather', lat: c.lat, lon: c.lon }, 40000);
  WX.busy = false; WX.at = Date.now();
  if (r.ok && r.data?.now) { WX.data = r.data; WX.err = r.data.stale ? wxErr(r.data.error) : ''; }
  else if (r.ok) { WX.err = t('The weather service sent no forecast for this place.'); }
  else WX.err = wxErr(r.error || (r.timeout ? 'timeout' : ''));
  wxRefreshViews();
}
function wxRefreshViews() {
  wxChip();
  const box = $('#wx-modal-body'); if (box) box.innerHTML = wxDetails();
  const set = $('#wx-set'); if (set) set.innerHTML = wxSettingsBody();
}

/* the top bar: temperature and sky under the clock */
function wxChip() {
  $('#wx-chip')?.remove();
  const s = WXS(), end = $('.top-end');
  if (!NATIVE || !s.show || !end) return;
  const now = WX.data?.now, k = wxKind(now?.symbol);
  const html = !s.city ? `${ic('wx-partly')}<span>${t('Weather')}</span>`
    : now ? `${ic(k?.icon || 'wx-cloud')}<b class="ltr">${wxTemp(now.temp)}</b><span class="wx-city">${esc(s.city.name)}</span>${WX.data.stale ? `<i class="wx-old" title="${esc(t('Old data (offline)'))}"></i>` : ''}`
      : `${ic('wx-cloud')}<span>${esc(s.city.name)}</span><small>${WX.err ? t('N/A') : '…'}</small>`;
  /* same line as the date, so the top bar keeps its height */
  let line = end.querySelector('.wx-line');
  if (!line) { line = document.createElement('div'); line.className = 'wx-line'; const date = $('#date'); end.insertBefore(line, date); if (date) line.append(date); }
  line.insertAdjacentHTML('afterbegin', `<button id="wx-chip" class="wx-chip" data-act="wx-open" aria-label="${esc(t('Weather'))}" data-tip="${esc(now && k ? `${t(k.label)} · ${s.city.label || s.city.name}` : t('Weather'))}">${html}</button>`);
}

function wxDetails() {
  const s = WXS(), d = WX.data, now = d?.now;
  if (!s.city) return `<div class="empty">${ic('wx-partly')}<b>${t('No city chosen')}</b><span>${t('Choose your city in Settings > Weather.')}</span><button class="btn primary" data-act="wx-settings">${t('Choose city')}</button></div>`;
  if (!now) return `<div class="empty">${WX.err ? `${ic('alert')}<span>${esc(WX.err)}</span>` : `<div class="radar"></div><span>${t('Loading…')}</span>`}<button class="btn" data-act="wx-reload">${ic('refresh')}${t('Try again')}</button></div>`;
  const k = wxKind(now.symbol) || { icon: 'wx-cloud', label: '' };
  const tm = x => new Date(x * 1000).toLocaleTimeString(locale(), { hour: '2-digit', minute: '2-digit' });
  const day = x => new Date(x + 'T12:00:00').toLocaleDateString(locale(), { weekday: 'long', day: 'numeric', month: 'short' });
  return `${WX.err ? `<div class="note warn">${ic('alert')}<div>${esc(WX.err)} ${d.fetched ? `${t('Showing the forecast from')} ${new Date(d.fetched * 1000).toLocaleString(locale(), { dateStyle: 'short', timeStyle: 'short' })}.` : ''}</div></div>` : ''}
    <div class="wx-now">${ic(k.icon, 'wx-big')}<div><div class="wx-t ltr">${wxTemp(now.temp)}</div><div class="wx-l">${esc(t(k.label))}</div></div>
      <div class="wx-facts">${now.wind != null ? `<span>${ic('wx-wind')}${t('Wind')} <b class="ltr">${Math.round(now.wind * 3.6)} km/h</b></span>` : ''}${now.humidity != null ? `<span>${ic('wx-drop')}${t('Humidity')} <b class="ltr">${Math.round(now.humidity)}%</b></span>` : ''}${now.precip != null ? `<span>${ic('wx-rain')}${t('Precipitation')} <b class="ltr">${now.precip} mm</b></span>` : ''}</div></div>
    ${d.hours?.length ? `<div class="wx-hours">${d.hours.map(h => { const hk = wxKind(h.symbol); return `<div><small class="ltr">${tm(h.time)}</small>${ic(hk?.icon || 'wx-cloud')}<b class="ltr">${wxTemp(h.temp)}</b></div>`; }).join('')}</div>` : ''}
    <div class="wx-days">${(d.days || []).map(x => { const dk = wxKind(x.symbol); return `<div class="wx-day"><span>${esc(day(x.date))}</span>${ic(dk?.icon || 'wx-cloud')}<small>${esc(t(dk?.label || ''))}</small><span class="ltr wx-mm">${wxTemp(x.min)} / <b>${wxTemp(x.max)}</b></span>${x.precip ? `<small class="ltr">${x.precip} mm</small>` : '<small></small>'}</div>`; }).join('')}</div>
    <p class="hint wx-src">${t('Forecast')}: MET Norway (api.met.no), CC BY 4.0 · ${t('Places')}: © OpenStreetMap contributors</p>`;
}
A['wx-open'] = () => {
  const s = WXS();
  if (!s.city) { A['wx-settings'](); return; }
  openModal({ title: `${t('Weather')} · ${s.city.name}`, width: 640, body: `<div id="wx-modal-body">${wxDetails()}</div>`,
    foot: `<button class="btn" data-act="wx-settings">${ic('gear')}${t('Change city')}</button><button class="btn" data-act="wx-reload">${ic('refresh')}${t('Update')}</button><button class="btn primary" data-act="modal-close">${t('Close')}</button>` });
  wxLoad();
};
A['wx-reload'] = () => { WX.err = ''; wxRefreshViews(); wxLoad(true); };
A['wx-settings'] = () => { while (modals.length) closeModal(); go('preferences'); setCat = 'weather'; refresh(); };

/* Settings > Weather */
function wxSettingsBody() {
  const s = WXS();
  return `<div class="set-row"><div><b>${t('Show the weather in the top bar')}</b></div><label class="switch"><input type="checkbox" data-chg="wx-show" ${s.show ? 'checked' : ''} aria-label="${t('Show the weather in the top bar')}"><i></i></label></div>
    <div class="set-row"><div><b>${t('Temperature unit')}</b></div><div class="seg" style="width:160px">${['C', 'F'].map(u => `<button data-act="wx-unit" data-v="${u}" aria-pressed="${s.unit === u}">°${u}</button>`).join('')}</div></div>
    <div class="set-row"><div><b>${t('City')}</b><small class="sub" style="display:block">${s.city ? esc(s.city.label || s.city.name) : t('No city chosen')}</small></div>${s.city ? `<button class="btn" data-act="wx-clear">${t('Remove')}</button>` : ''}</div>
    <div class="row"><label class="search" style="flex:1 1 240px">${ic('search')}<input id="wx-q" type="search" value="${esc(WX.q)}" placeholder="${t('City name, e.g. Casablanca')}" aria-label="${t('City name, e.g. Casablanca')}" data-chg="wx-q"></label>
      <button class="btn primary" data-act="wx-find" ${WX.searching ? 'disabled' : ''}>${ic('search')}${t(WX.searching ? 'Searching…' : 'Search')}</button></div>
    ${WX.places.length ? `<div class="wx-places">${WX.places.map((p, i) => `<button class="list-item" data-act="wx-pick" data-v="${i}">${ic('compass')}<div><b dir="auto">${esc(p.name)}</b><small dir="auto">${esc(p.label)}</small></div><small class="ltr">${p.lat}, ${p.lon}</small></button>`).join('')}</div>` : ''}
    ${s.city && WX.data?.now ? `<p class="hint">${t('Now')}: ${wxTemp(WX.data.now.temp)} · ${esc(t(wxKind(WX.data.now.symbol)?.label || ''))}</p>` : WX.err && s.city ? `<p class="hint">${esc(WX.err)}</p>` : ''}
    <p class="hint">${t('The forecast comes from MET Norway and the city search from OpenStreetMap; both are free. Only the city coordinates are sent.')}</p>`;
}
CATS.splice(CATS.findIndex(c => c[0] === 'language') + 1, 0, ['weather', 'wx-partly', 'Weather']);
CAT_BODY.weather = () => `<div class="card" style="padding:14px;display:grid;gap:10px" id="wx-set">${wxSettingsBody()}</div>`;
CHG['wx-show'] = el => { WXS().show = el.checked; save(); wxChip(); };
CHG['wx-q'] = el => { WX.q = el.value; };
A['wx-unit'] = el => { WXS().unit = el.dataset.v; save(); wxRefreshViews(); };
A['wx-clear'] = () => { WXS().city = null; WX.data = null; WX.err = ''; save(); wxRefreshViews(); };
A['wx-find'] = async () => {
  const q = ($('#wx-q')?.value || WX.q).trim(); WX.q = q;
  if (q.length < 2) { toast(t('Type at least two letters.'), 'warn'); return; }
  if (!NATIVE) { toast(t('The weather works only in the Windows app.'), 'warn'); return; }
  WX.searching = true; wxRefreshViews();
  const r = await hostAsk({ cmd: 'weatherFind', q, lang: S.lang }, 30000);
  WX.searching = false; WX.places = r.ok ? r.places || [] : [];
  if (!r.ok) toast(wxErr(r.error), 'bad'); else if (!WX.places.length) toast(t('No place found with that name.'), 'warn');
  wxRefreshViews();
};
A['wx-pick'] = el => {
  const p = WX.places[Number(el.dataset.v)]; if (!p) return;
  WXS().city = { name: p.name, label: p.label, lat: p.lat, lon: p.lon };
  WX.places = []; WX.data = null; WX.err = ''; save(); wxRefreshViews();
  toast(`${t('City')}: ${p.name}`, 'good');
  wxLoad(true);
};
document.addEventListener('keydown', e => { if (e.key === 'Enter' && e.target?.id === 'wx-q') { e.preventDefault(); A['wx-find'](); } });

/* the chip is drawn again whenever the top bar is */
{
  const baseChrome = renderChrome;
  renderChrome = () => { baseChrome(); wxChip(); };
}
if (NATIVE) { setTimeout(() => wxLoad(), 2500); setInterval(() => wxLoad(), 5 * 60000); }
