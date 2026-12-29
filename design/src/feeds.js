/* Feed keys: BISS keys posted in the owner's private Telegram channel (the same source as E2Smart Key on Enigma2).
   No DOM and no global state here, so tests run it directly in Node (tests/ui/feeds.test.cjs).

   Where the posts come from: the Windows app asks the license server (POST /api/feeds, same machine id as the
   license check); the server reads the owner's relay with a secret key and answers
   { ok, now, posts: [{ id, ts, text }] }, newest first. The relay key is never inside the app.

   A post is plain text, one or more feeds:
       Feed beIN                       <- name (optional, any short line)
       7.0°E 11554 H 7200              <- position (optional) frequency polarization symbol rate (optional)
       KEY: F0 67 C9 20 2E BB 16 FF    <- key (16 hex, or 12 = checksum bytes added); also "BISS", "CW", "شفرة"
   Rules are exactly the ones of E2Smart Key (core.parse_post), so both products read a post the same way.

   Positions here use YOURINADVB's convention: tenths of a degree, east positive, west negative (30.0W = -300).

   Which key is used for the channel that plays (feedChoice):
     - only a feed key fits          -> the feed key
     - only one of your keys fits    -> your key
     - both fit: the NEWEST wins. Your key's age is savedAt (set when you add or edit it). A key with no savedAt
       (older lists, imports) wins when it is linked to the channel itself (rank 55 and up) and loses to a feed
       when it only names the transponder (rank 45), because posted feed keys change from day to day. */

const FEED_TP_TOLERANCE_MHZ = 3;
const FEED_POS_TOLERANCE = 3;                       /* tenths of a degree: 0.3° */
const FEED_COMMON_SR = [7200, 7500, 5000, 6111, 3600, 3333, 4800, 9874, 13333, 6000, 8000, 3000];
const FEED_MAX = 300;

const FEED_HDR = /(?:(\d{1,3}(?:[.,]\d)?)\s*°?\s*([EWew])\b[\s,/|:-]*)?\b(\d{4,5})\s*[ /|,-]?\s*([HVLRhvlr])\b\s*[ /|,-]?\s*(\d{3,5})?/;
const FEED_KEY16 = /(?<![0-9A-Fa-f])((?:[0-9A-Fa-f]{2}[ :\-]?){7}[0-9A-Fa-f]{2})(?![0-9A-Fa-f])/;
const FEED_KEY12 = /(?<![0-9A-Fa-f])((?:[0-9A-Fa-f]{2}[ :\-]?){5}[0-9A-Fa-f]{2})(?![0-9A-Fa-f])/;
const FEED_KEYWORD = /KEY|CW|BISS|شفرة/;

const feedHexOnly = s => String(s).replace(/[^0-9A-Fa-f]/g, '').toUpperCase();
/* 16 hex: kept exactly; 12 hex: checksum bytes 4 and 8 added. null otherwise. */
function feedKeyNormalize(raw) {
  const k = feedHexOnly(raw);
  if (k.length === 16) return k;
  if (k.length !== 12) return null;
  const b = k.match(/../g).map(x => parseInt(x, 16));
  const hx = n => (n & 255).toString(16).toUpperCase().padStart(2, '0');
  return hx(b[0]) + hx(b[1]) + hx(b[2]) + hx(b[0] + b[1] + b[2]) + hx(b[3]) + hx(b[4]) + hx(b[5]) + hx(b[3] + b[4] + b[5]);
}
const feedLooksHex = ln => { const raw = String(ln).replace(/[\s:-]/g, ''); return (raw.length === 12 || raw.length === 16) && /^[0-9A-Fa-f]+$/.test(raw); };
const feedFmt = s => (s.includes('4:2:2') ? '4:2:2' : s.includes('4:2:0') ? '4:2:0' : '');

/* One post -> list of feeds { pos, freq, pol, sr, key, name, ts, id, fmt }. ts = Unix seconds. */
function feedParsePost(lines, ts, id) {
  const feeds = [];
  let cur = null, pending = '';
  for (const raw of lines) {
    const ln = String(raw).trim();
    if (!ln) continue;
    const up = ln.toUpperCase();
    if (FEED_KEYWORD.test(up) || feedLooksHex(ln)) {
      const km = ln.match(FEED_KEY16) || ln.match(FEED_KEY12);
      if (km) {
        if (cur && !cur.key) cur.key = feedKeyNormalize(km[1]) || '';
        continue;
      }
    }
    const m = ln.replace(/º/g, '°').match(FEED_HDR);
    if (m) {
      let pos = null;
      if (m[1]) { const p = Math.round(Number(m[1].replace(',', '.')) * 10); pos = m[2].toUpperCase() === 'W' ? -p : p; }
      /* "Feed 10801 H" as a name, then "13.0E 10801 H 7200": the same transponder told twice, one feed */
      if (cur && !cur.key && cur.freq === Number(m[3]) && cur.pol === m[4].toUpperCase()) {
        if (cur.pos == null) cur.pos = pos;
        if (!cur.sr && m[5]) cur.sr = Number(m[5]);
        if (!cur.name && cur.line !== ln) cur.name = cur.line;
        continue;
      }
      cur = { pos, freq: Number(m[3]), pol: m[4].toUpperCase(), sr: m[5] ? Number(m[5]) : 0, key: '', name: pending, ts: Number(ts) || 0, id: Number(id) || 0, fmt: feedFmt(ln) || feedFmt(pending), line: ln };
      feeds.push(cur);
      pending = '';
      continue;
    }
    if (ln.length <= 60 && !/^(http|@|#)/i.test(ln)) {
      if (cur && !cur.name && !cur.key) cur.name = ln; else pending = ln;
      if (cur && feedFmt(ln)) cur.fmt = feedFmt(ln);
    }
  }
  for (const f of feeds) { if (!f.name) f.name = `Feed ${f.freq} ${f.pol}`; delete f.line; }
  return feeds;
}

/* The server's answer -> feeds, newest first, one per transponder (frequency, polarization, position). */
function feedsFromRelay(data) {
  if (!data || data.ok !== true || !Array.isArray(data.posts)) throw new Error('shape');
  let all = [];
  for (const p of data.posts) {
    if (!p || typeof p.text !== 'string') continue;
    all = all.concat(feedParsePost(p.text.split('\n'), p.ts, p.id));
  }
  all.sort((a, b) => b.ts - a.ts || b.id - a.id);
  const seen = new Set(), out = [];
  for (const f of all) {
    const k = `${f.freq}|${f.pol}|${f.pos ?? ''}`;
    if (seen.has(k)) continue;
    seen.add(k); out.push(f);
    if (out.length >= FEED_MAX) break;
  }
  return out;
}

/* Is this feed on that transponder? sat = the app's satellite (pos in degrees + dir), may be null. */
const feedSatTenths = sat => (sat ? Math.round((Number(sat.pos) || 0) * 10) * (sat.dir === 'W' ? -1 : 1) : null);
function feedOnTp(f, freq, pol, satPos) {
  if (!f || Math.abs(Number(f.freq) - Number(freq)) > FEED_TP_TOLERANCE_MHZ) return false;
  if (pol && f.pol && f.pol !== pol) return false;
  if (f.pos != null && satPos != null) {
    let d = Math.abs(f.pos - satPos); if (d > 1800) d = 3600 - d;
    if (d > FEED_POS_TOLERANCE) return false;
  }
  return true;
}
/* Newest feed WITH a key for a channel (or transponder). sr breaks a tie between two posts of the same time. */
function feedFor(feeds, freq, pol, satPos, sr) {
  let best = null;
  for (const f of feeds || []) {
    if (!f.key || !feedOnTp(f, freq, pol, satPos)) continue;
    const srOk = f.sr && sr && Math.abs(f.sr - sr) < 10 ? 1 : 0;
    if (!best || f.ts > best.f.ts || (f.ts === best.f.ts && srOk > best.srOk)) best = { f, srOk };
  }
  return best ? best.f : null;
}
/* Any feed (with or without a key) on that transponder, newest first: for "no key posted yet". */
const feedAnyFor = (feeds, freq, pol, satPos) => (feeds || []).find(f => feedOnTp(f, freq, pol, satPos)) || null;

/* The key record sent to the engine for a feed (its id starts with "feed:" so the status can be told apart). */
const feedKeyId = f => `feed:${f.id}:${f.freq}${f.pol}`;
const feedRecord = f => ({ id: feedKeyId(f), label: f.name, key: f.key, ts: f.ts, feed: true });

/**
 * Which key to use: { use: 'user'|'feed'|null, why }.
 * @param user  result of bissFor(...) ({ key, score, how } or { key: null, ambiguous })
 * @param feed  result of feedFor(...) or null
 */
function feedChoice(user, feed) {
  const u = user && user.key ? user.key : null;
  if (!feed) return { use: u ? 'user' : null, why: u ? 'only your key' : user && user.ambiguous ? 'conflict' : 'none' };
  if (!u) return { use: 'feed', why: user && user.ambiguous ? 'your keys conflict, feed used' : 'only the feed' };
  if (String(u.key).toUpperCase().replace(/[^0-9A-F]/g, '') === feed.key) return { use: 'user', why: 'same key' };
  const saved = Date.parse(u.savedAt || '') || 0;
  if (saved) return saved >= feed.ts * 1000 ? { use: 'user', why: 'your key is newer' } : { use: 'feed', why: 'the post is newer' };
  return (user.score || 0) >= 55 ? { use: 'user', why: 'linked to this channel' } : { use: 'feed', why: 'the post is newer' };
}

/* Symbol rates and modes tried when a feed is opened by a scan: the posted rate first, else the usual feed rates. */
function feedScanTries(f) {
  if (f.sr) return [{ sr: f.sr, std: 'DVB-S2' }, { sr: f.sr, std: 'DVB-S' }];
  return [...FEED_COMMON_SR.map(sr => ({ sr, std: 'DVB-S2' })), { sr: 7200, std: 'DVB-S' }];
}

/* Satellite of a feed in the user's list: within 0.3°. null when the post has no position or no satellite fits. */
function feedSatFor(f, sats) {
  if (!f || f.pos == null) return null;
  let best = null;
  for (const s of sats || []) {
    const p = feedSatTenths(s);
    let d = Math.abs(p - f.pos); if (d > 1800) d = 3600 - d;
    if (d <= FEED_POS_TOLERANCE && (!best || d < best.d)) best = { s, d };
  }
  return best ? best.s : null;
}
const feedPosText = pos => (pos == null ? '' : `${(Math.abs(pos) / 10).toFixed(1)}°${pos < 0 ? 'W' : 'E'}`);

if (typeof module !== 'undefined') module.exports = { feedKeyNormalize, feedParsePost, feedsFromRelay, feedOnTp, feedFor, feedAnyFor, feedChoice, feedScanTries, feedSatFor, feedSatTenths, feedPosText, feedKeyId, feedRecord, FEED_COMMON_SR };
