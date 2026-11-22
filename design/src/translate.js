/* EPG translation. Programme titles and descriptions are translated into the language chosen in Settings, EPG,
   through Google's public translate address, fetched by the Windows app (getText). Each text is translated once
   and remembered on this PC. Until a translation arrives, or when translation is off or the internet is not
   reachable, the original text is shown. Only what is on screen is translated, one text at a time. */

const TR_LANGS = [['', 'Original language'], ['ar', 'Arabic'], ['en', 'English'], ['fr', 'French'], ['es', 'Spanish'], ['de', 'German'], ['it', 'Italian'], ['pt', 'Portuguese'], ['tr', 'Turkish']];
const TR_KEY = 'mouaddvb.translations.v1', TR_MAX = 3000;

/* The translate address for one text. */
const trUrl = (text, to) => `https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=${encodeURIComponent(to)}&dt=t&q=${encodeURIComponent(text)}`;

/* The translated text from the answer ([[["translated","original",...],...],...]), or null when it is not that shape. */
function trParseGoogle(text) {
  let d;
  try { d = JSON.parse(text); } catch (e) { return null; }
  if (!Array.isArray(d) || !Array.isArray(d[0])) return null;
  const out = d[0].map(seg => (Array.isArray(seg) && typeof seg[0] === 'string' ? seg[0] : '')).join('').trim();
  return out || null;
}

const TR = { cache: null, queue: [], busy: false, timer: 0, fails: 0 };

function trLoad() {
  if (TR.cache) return;
  try { TR.cache = JSON.parse(localStorage.getItem(TR_KEY) || '{}') || {}; } catch (e) { TR.cache = {}; }
}
function trSave() {
  try {
    const keys = Object.keys(TR.cache);
    if (keys.length > TR_MAX) for (const k of keys.slice(0, keys.length - TR_MAX)) delete TR.cache[k];
    localStorage.setItem(TR_KEY, JSON.stringify(TR.cache));
  } catch (e) { /* storage full or blocked: translations simply are not kept */ }
}

/* One text, now: the translation (from the cache or the internet), or null. */
async function trTranslate(text, to) {
  if (!text || !to || typeof getText !== 'function') return null;
  trLoad();
  const k = `${to}|${text}`;
  if (k in TR.cache) return TR.cache[k] || null;
  const r = await getText(trUrl(text, to));
  if (!r || !r.ok) { TR.fails++; return null; }
  const out = trParseGoogle(r.text);
  TR.cache[k] = out && out !== text ? out : '';               /* '' = same as the original, do not ask again */
  TR.fails = 0;
  return TR.cache[k] || null;
}

/* The text to show for an EPG title or description: its translation when known, otherwise the original
   (the translation is then asked for in the background and the views refresh when it arrives). */
function trEpg(text) {
  const to = (typeof S !== 'undefined' && S.settings && S.settings.epgTr) || '';
  if (!to || !text || typeof NATIVE === 'undefined' || !NATIVE) return text;
  trLoad();
  const k = `${to}|${text}`;
  if (k in TR.cache) return TR.cache[k] || text;
  if (TR.fails < 5 && !TR.queue.includes(text) && TR.queue.length < 400) TR.queue.push(text);
  if (!TR.timer && !TR.busy) TR.timer = setTimeout(trRun, 300);
  return text;
}

async function trRun() {
  TR.timer = 0;
  if (TR.busy) return;
  TR.busy = true;
  let done = 0;
  try {
    while (TR.queue.length && TR.fails < 5) {
      const to = (S.settings && S.settings.epgTr) || '';
      if (!to) { TR.queue.length = 0; break; }
      const text = TR.queue.shift();
      if (await trTranslate(text, to)) done++;
      if (done && done % 15 === 0) { trSave(); trRefresh(); }
      await new Promise(r => setTimeout(r, 120));          /* gentle on the service */
    }
  } finally { TR.busy = false; }
  if (done) { trSave(); trRefresh(); }
}

function trRefresh() {
  try { if (typeof epgRefreshViews === 'function') epgRefreshViews(); } catch (e) { /* view not open */ }
  try { if (typeof ibOn === 'function' && ibOn() && typeof ibRender === 'function') ibRender(); } catch (e) { /* info bar not shown */ }
}

if (typeof module !== 'undefined') module.exports = { trParseGoogle, trUrl, TR_LANGS };
