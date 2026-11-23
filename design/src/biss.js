/* BISS keys: format checks, JSON import/export and matching a key to the channel being played.
   No DOM and no global state here, so tests run it directly in Node (tests/ui/biss.test.cjs).

   What a key record holds (YOURINADVB JSON, older files stay readable):
     id, label, key, status, target          stored as before; target = a channel id or transponder id of this list
     satpos, frequency, polarity, pid, sid,  identity fields a key file may carry; kept exactly as they came
     onid, tsid
     link                                    identity copied from the channel or transponder when the key is linked
                                             here ({ kind, sat, pos, freq, pol, sid, onid, tsid, vpid, name }),
                                             so the link survives a rescan or a channel re-import that changes ids
     verifiedAt, verifiedOn                  set only when the engine measured that this key descrambles
   Any other field in a file is kept as it is and written back on export.

   Matching rules (a key is applied only when one of these holds; the highest wins):
     100 target = this channel's id                     (linked by hand)
      90 link = this channel (SID + frequency + polarization, position and ONID/TSID when known)
      85 SID + ONID + TSID from the file all equal       (the DVB triplet identifies a service)
      80 SID + frequency + polarization from the file    (satpos must fit when present)
      70 PID + frequency + polarization from the file    (a PID is never used on its own)
      55 target or link = this channel's transponder     (one key for the whole feed, linked by hand)
      45 frequency + polarization + satpos from the file (whole transponder; satpos is required here)
   A field present in the file that contradicts the channel rules the key out (except a hand link, which wins).
   A key whose target is another channel that exists in the list is never applied elsewhere.

   Keys for a scrambled T2-MI PID (scope: 't2mi') are not program keys: the engine descrambles that PID before T2-MI
   decapsulation (bissForT2mi). They are linked to a transponder with T2-MI on, or found by PID = the T2-MI PID plus
   frequency and polarization from the key file. */

const BISS_TP_TOLERANCE_MHZ = 3;
const BISS_FILE_FIELDS = ['id', 'status', 'label', 'key', 'target', 'satpos', 'frequency', 'polarity', 'pid'];

const bissHex = raw => String(raw ?? '').replace(/[\s:-]/g, '').toUpperCase();

/* Checks one key. ok = usable with DVB-CSA; key = the 16 digits that are used (12 digits get their checksum bytes). */
function bissCheck(raw) {
  const k = bissHex(raw);
  if (!k) return { ok: false, code: 'empty', msg: 'Enter a key.' };
  if (!/^[0-9A-F]+$/.test(k)) return { ok: false, code: 'chars', msg: 'Use only 0-9 and A-F.' };
  if (k.length === 32) return { ok: false, unsupported: true, code: 'biss2', msg: 'This is a 32-digit BISS2 (AES-128) key. YOURINADVB descrambles DVB-CSA only (FFDecsa.dll), so it cannot use this key.' };
  if (k.length !== 12 && k.length !== 16) return { ok: false, code: 'length', msg: 'A BISS key has 12 or 16 hex digits.' };
  const b = k.match(/../g).map(x => parseInt(x, 16));
  const sum = a => (a[0] + a[1] + a[2]) & 255, hx = n => n.toString(16).toUpperCase().padStart(2, '0');
  if (k.length === 12) return { ok: true, kind: 12, key: hx(b[0]) + hx(b[1]) + hx(b[2]) + hx(sum(b)) + hx(b[3]) + hx(b[4]) + hx(b[5]) + hx(sum(b.slice(3))), msg: 'Checksum bytes added.' };
  const good = b[3] === sum(b) && b[7] === sum(b.slice(4));
  return { ok: true, kind: 16, key: k, warn: !good, msg: good ? 'Format and checksum are valid.' : 'Format is valid, but the checksum bytes do not match. Check the key.' };
}

/* status from a file: "disabled", "off", "inactive", false or 0 switch a key off; anything else leaves it on. */
const bissEnabled = b => !/^(disabled|off|inactive|false|0)$/i.test(String(b?.status ?? '').trim());

/* ---------- reading identity fields written in different ways ---------- */
const bissNum = v => (v === '' || v == null || Number.isNaN(Number(v)) ? null : Number(v));
const wrapTenths = t => (t > 1800 ? t - 3600 : t < -1800 ? t + 3600 : t);
/* YOURINADVB's own position: tenths of a degree, east positive. */
const satTenths = sat => (sat ? Math.round((Number(sat.pos) || 0) * 10) * (sat.dir === 'W' ? -1 : 1) : null);

/* Every position a satpos value could mean. "19.2E" and "30.0W" are exact. A bare number is not: "3300" can be
   tenths written Enigma2 style (330.0°E = 30.0°W) or hundredths (33.00°E), so both readings are returned and a
   key fits a satellite only when one of them equals that satellite's position in the user's own list.
   The number is never turned into a satellite name. */
function satposReadings(v) {
  if (v == null || v === '') return [];
  const s = String(v).trim().toUpperCase().replace(/°/g, '');
  const m = s.match(/^(\d+(?:\.\d+)?)\s*([EW])$/);
  if (m) { const t = Math.round(Number(m[1]) * 10); return [m[2] === 'W' ? -t : t]; }
  if (!/^-?\d+(\.\d+)?$/.test(s)) return [];
  const n = Number(s), out = new Set();
  if (s.includes('.')) { if (Math.abs(n) <= 360) out.add(wrapTenths(Math.round(n * 10))); return [...out]; }
  if (Math.abs(n) <= 3600) out.add(wrapTenths(n));                          /* tenths: 192, -300, 3300 */
  if (n % 10 === 0 && Math.abs(n) <= 36000) out.add(wrapTenths(n / 10));    /* hundredths: 1920, 3300 */
  if (Math.abs(n) <= 180) out.add(n * 10);                                  /* whole degrees: 19, -30 */
  return [...out];
}
/* Frequency in MHz from MHz, kHz or GHz. */
function freqMHz(v) {
  const n = bissNum(typeof v === 'string' ? v.replace(/[^\d.]/g, '') : v);
  if (!n) return null;
  if (n > 1e6) return n / 1000;          /* kHz */
  if (n < 100) return n * 1000;          /* GHz */
  return n;
}
function polOf(v) {
  if (v == null || v === '') return null;
  const s = String(v).trim().toUpperCase();
  const n = { 0: 'H', 1: 'V', 2: 'L', 3: 'R' }[s];
  if (n) return n;
  return ['H', 'V', 'L', 'R'].includes(s[0]) ? s[0] : null;
}
/* PIDs and service ids: a number is decimal; "0x..." or a value with A-F is hex; a 4-digit value with a leading
   zero ("0100") may be either, so both readings are kept. */
function idReadings(v) {
  if (v == null || v === '') return [];
  if (typeof v === 'number') return Number.isInteger(v) && v >= 0 ? [v] : [];
  const s = String(v).trim();
  let out = [];
  if (/^0x[0-9a-f]+$/i.test(s)) out = [parseInt(s, 16)];
  else if (/^[0-9a-f]+$/i.test(s) && /[a-f]/i.test(s)) out = [parseInt(s, 16)];
  else if (/^\d+$/.test(s)) { out = [parseInt(s, 10)]; if (s.length === 4 && s[0] === '0') out.push(parseInt(s, 16)); }
  return [...new Set(out)].filter(n => n >= 0 && n <= 0xFFFF);
}
const firstOf = (o, names) => { for (const n of names) if (o[n] != null && o[n] !== '') return o[n]; return null; };

/* Identity written in the key record by a file (not by YOURINADVB's own link). */
function fileIdentity(b) {
  return {
    sat: satposReadings(firstOf(b, ['satpos', 'orbital', 'position'])),
    freq: freqMHz(firstOf(b, ['frequency', 'freq'])),
    pol: polOf(firstOf(b, ['polarity', 'pol', 'polarization'])),
    sids: idReadings(firstOf(b, ['sid', 'serviceId', 'service_id'])),
    onids: idReadings(b.onid), tsids: idReadings(b.tsid),
    pids: idReadings(firstOf(b, ['pid', 'vpid'])),
  };
}
const hasFileIdentity = id => id.sat.length || id.freq != null || id.pol || id.sids.length || id.onids.length || id.tsids.length || id.pids.length;

/* The channel side. */
function channelIdentity(ch, tp, sat) {
  return {
    sat: satTenths(sat), freq: Number(tp?.freq ?? ch.f) || null, pol: tp?.pol ?? ch.p ?? null,
    sid: Number(ch.sid), onid: Number(ch.onid) || 0, tsid: Number(ch.tsid) || 0,
    pids: [ch.vpid, ch.apid].map(Number).filter(n => n > 0),
  };
}
const nearFreq = (a, b) => a != null && b != null && Math.abs(a - b) <= BISS_TP_TOLERANCE_MHZ;
const nearPos = (a, b) => a != null && b != null && Math.abs(a - b) <= 1;

/* Identity of a channel or transponder of this list, stored with the key when it is linked. */
function bissLinkFor(target, channels, sats) {
  if (!target) return null;
  const ch = channels.find(c => c.id === target);
  if (ch) {
    const sat = sats.find(s => s.id === ch.sat);
    const tp = sat ? (ch.f ? sat.tps.find(p => nearFreq(p.freq, ch.f) && p.pol === ch.p) : sat.tps[ch.tp]) : null;
    return { kind: 'channel', sat: ch.sat, pos: satTenths(sat), freq: Number(tp?.freq ?? ch.f) || 0, pol: tp?.pol ?? ch.p ?? '', sid: Number(ch.sid) || 0,
      onid: Number(ch.onid) || 0, tsid: Number(ch.tsid) || 0, vpid: Number(ch.vpid) || 0, name: ch.name || '' };
  }
  for (const s of sats) {
    const p = s.tps.find(x => x.id === target);
    if (p) return { kind: 'tp', sat: s.id, pos: satTenths(s), freq: Number(p.freq) || 0, pol: p.pol || '', name: `${s.name} ${p.freq} ${p.pol}`,
      ...(p.t2mi ? { t2miPid: Number(p.t2miPid) || 4096 } : {}) };
  }
  return null;
}

/**
 * How well one key fits one channel. Returns { score, how } or null.
 * @param known  Set of channel and transponder ids in the list: a target that points to something that no longer
 *               exists is ignored (the key's identity is used instead); a target to another existing item is binding.
 */
function bissScore(b, ch, tp, sat, known, fid) {
  if (!b || !bissEnabled(b) || !bissCheck(b.key).ok) return null;
  return scoreWith(b, ch, tp, channelIdentity(ch, tp, sat), known, fid || fileIdentity(b));
}
/* bissScore for a key already checked (valid, enabled) and a channel identity already built. */
function scoreWith(b, ch, tp, c, known, k) {
  if (b.target && b.target === ch.id) return { score: 100, how: 'target' };
  if (b.target && known && known.has(b.target) && b.target !== tp?.id) return null;     /* linked by hand to something else */
  const L = b.link;
  if (L && L.kind === 'channel' && Number(L.sid) === c.sid && nearFreq(Number(L.freq), c.freq) && L.pol === c.pol
      && (L.pos == null || c.sat == null || nearPos(Number(L.pos), c.sat))
      && (!L.onid || !c.onid || Number(L.onid) === c.onid) && (!L.tsid || !c.tsid || Number(L.tsid) === c.tsid)) return { score: 90, how: 'link' };

  const res = [];
  if (hasFileIdentity(k)) {
    const satOk = k.sat.length ? c.sat != null && k.sat.some(x => nearPos(x, c.sat)) : null;
    const freqOk = k.freq != null ? nearFreq(k.freq, c.freq) : null;
    const polOk = k.pol ? k.pol === c.pol : null;
    const sidOk = k.sids.length ? k.sids.includes(c.sid) : null;
    const onidOk = k.onids.length && c.onid ? k.onids.includes(c.onid) : null;
    const tsidOk = k.tsids.length && c.tsid ? k.tsids.includes(c.tsid) : null;
    const pidOk = k.pids.length && c.pids.length ? k.pids.some(p => c.pids.includes(p)) : null;
    if (![satOk, freqOk, polOk, sidOk, onidOk, tsidOk, pidOk].includes(false)) {
      if (sidOk && onidOk && tsidOk) res.push({ score: 85, how: 'dvb-id' });
      if (freqOk && polOk) {
        if (sidOk) res.push({ score: 80, how: 'sid' });
        else if (pidOk) res.push({ score: 70, how: 'pid' });
        else if (satOk && !k.sids.length && !k.pids.length) res.push({ score: 45, how: 'transponder' });
      }
    }
  }
  if (tp && b.target && b.target === tp.id) res.push({ score: 55, how: 'target-tp' });
  else if (L && L.kind === 'tp' && nearFreq(Number(L.freq), c.freq) && L.pol === c.pol && (L.pos == null || c.sat == null || nearPos(Number(L.pos), c.sat))) res.push({ score: 55, how: 'link-tp' });
  return res.length ? res.sort((x, y) => y.score - x.score)[0] : null;
}

/**
 * The key to apply when a channel plays. { key: record, score, how } or { key: null, ambiguous: [records] }.
 * Two different keys with the same best score are a conflict: neither is applied, so a wrong key is never guessed.
 */
function bissFor(keys, ch, tp, sat, known) {
  let best = null, tie = [];
  for (const b of keys || []) {
    if (b && b.scope === 't2mi') continue;                 /* keys of a T2-MI PID are not program keys */
    const s = bissScore(b, ch, tp, sat, known);
    if (!s) continue;
    if (!best || s.score > best.score) { best = { key: b, ...s }; tie = [b]; }
    else if (s.score === best.score && bissCheck(b.key).key !== bissCheck(best.key.key).key) tie.push(b);
  }
  if (!best) return { key: null };
  if (tie.length > 1) return { key: null, ambiguous: tie, score: best.score };
  return best;
}

/**
 * The key for a scrambled T2-MI PID of a transponder (T2-MI on), or { key: null }. Rules, highest wins:
 *   100 scope t2mi + target = this transponder;  90 scope t2mi + saved link = this transponder (same T2-MI PID);
 *    80 file fields: PID = the T2-MI PID + frequency + polarization (satpos must fit when given).
 * Two different keys at the same rank: none (a conflict is reported, nothing is guessed).
 */
function bissForT2mi(keys, tp, sat, known) {
  if (!tp || !tp.t2mi) return { key: null };
  const pid = Number(tp.t2miPid) || 4096, pos = satTenths(sat);
  let best = null, tie = [];
  for (const b of keys || []) {
    if (!b || !bissEnabled(b) || !bissCheck(b.key).ok) continue;
    let score = 0;
    const L = b.link;
    if (b.scope === 't2mi' && b.target && b.target === tp.id) score = 100;
    else if (b.target && known && known.has(b.target)) score = 0;              /* linked by hand to something else */
    else if (b.scope === 't2mi' && L && L.kind === 'tp' && nearFreq(Number(L.freq), Number(tp.freq)) && L.pol === tp.pol
      && (L.pos == null || pos == null || nearPos(Number(L.pos), pos)) && (L.t2miPid == null || Number(L.t2miPid) === pid)) score = 90;
    else {
      const k = t2miKeyIdentity(b);                                               /* its fields, else its name */
      const satOk = k && k.sat.length ? pos != null && k.sat.some(x => nearPos(x, pos)) : true;
      if (k && k.pids.includes(pid) && nearFreq(k.freq, Number(tp.freq)) && k.pol === tp.pol && satOk) score = 80;
    }
    if (!score) continue;
    if (!best || score > best.score) { best = { key: b, score, how: 't2mi' }; tie = [b]; }
    else if (score === best.score && bissCheck(b.key).key !== bissCheck(best.key.key).key) tie.push(b);
  }
  if (!best) return { key: null };
  if (tie.length > 1) return { key: null, ambiguous: tie, score: best.score };
  return best;
}

/* Names of conditional-access systems by CA_system_ID (from the PMT's CA descriptors). Exact IDs first, then ranges. */
const CA_SYSTEMS = [
  [0x2610, 0x2610, 'BISS-E'], [0x2600, 0x26FF, 'BISS'], [0x4AE0, 0x4AE1, 'DRE-Crypt'],
  [0x0100, 0x01FF, 'Seca'], [0x0500, 0x05FF, 'Viaccess'], [0x0600, 0x06FF, 'Irdeto'], [0x0900, 0x09FF, 'Videoguard'],
  [0x0B00, 0x0BFF, 'Conax'], [0x0D00, 0x0DFF, 'Cryptoworks'], [0x0E00, 0x0EFF, 'PowerVu'], [0x1000, 0x10FF, 'Tandberg'],
  [0x1700, 0x17FF, 'BetaCrypt'], [0x1800, 0x18FF, 'Nagravision'],
];
function caSystemName(id) {
  const n = Number(id);
  if (!Number.isFinite(n)) return '';
  const hit = CA_SYSTEMS.find(([lo, hi]) => n >= lo && n <= hi);
  return hit ? hit[2] : `0x${n.toString(16).toUpperCase().padStart(4, '0')}`;
}
/* "Viaccess / Nagravision" for a channel's CA systems (each name once, at most three). */
function caSystemsLabel(ids) {
  const names = [];
  for (const id of ids || []) { const nm = caSystemName(id); if (nm && !names.includes(nm)) names.push(nm); }
  return names.slice(0, 3).join(' / ');
}

/* Auto T2-MI during scan: before scanning a transponder, does an imported decap key (scope 't2mi') point at it
   by satellite position + frequency + polarity (the same file-identity test bissForT2mi uses)? If so, return the
   key's PID so the scan can flag the transponder as T2-MI and read its inner (e.g. Abertis) channels with the
   correct PID from the key file - never a guessed PID. Only transponders the user actually has a key for are
   ever flagged, so no other satellite or transponder can be affected. */
function decapPidForTp(keys, tp, sat) {
  if (!tp || tp.t2mi) return null;
  const pos = satTenths(sat);
  for (const b of keys || []) {
    if (!b || b.scope !== 't2mi' || !bissEnabled(b) || !bissCheck(b.key).ok) continue;
    const k = fileIdentity(b);
    if (k.freq == null || k.pol == null || !k.pids.length) continue;          // need frequency + polarity + PID to be sure
    const satOk = k.sat.length ? (pos != null && k.sat.some(x => nearPos(x, pos))) : true;
    if (nearFreq(k.freq, Number(tp.freq)) && k.pol === tp.pol && satOk) return k.pids[0];
  }
  return null;
}

/* The identity a T2-MI PID key gives in its name when the record has no fields of its own, as key lists for
   Abertis are often written: "PID 2025 - 11222 H (SatPos 3300)", "PID 2025 · 11222 H". */
function t2miLabelIdentity(label) {
  const m = /PID\s*(\d{1,4})\D{1,6}?(\d{4,5})(?:[.,]\d+)?\s*([HVLR])\b(?:.*?(?:SatPos|Pos)\s*:?\s*(-?\d+(?:\.\d+)?\s*[EW]?))?/i.exec(String(label || ''));
  if (!m) return null;
  const pid = Number(m[1]), freq = Number(m[2]);
  if (!(pid > 0 && pid < 0x1FFF) || freq < 2000) return null;
  return { pid, freq, pol: m[3].toUpperCase(), sat: m[4] ? satposReadings(m[4].replace(/\s+/g, '')) : [] };
}
/* Where a key says it belongs as a T2-MI PID key: its fields, else its name. null when it names no PID +
   frequency + polarization, or when it is a program key (it names a service). */
function t2miKeyIdentity(b) {
  const k = fileIdentity(b);
  if (b.scope !== 't2mi' && k.sids.length) return null;
  if (k.pids.length && k.freq != null && k.pol) return { pids: k.pids, freq: k.freq, pol: k.pol, sat: k.sat };
  const l = t2miLabelIdentity(b.label || b.name);
  if (!l) return null;
  return { pids: k.pids.length ? k.pids : [l.pid], freq: k.freq ?? l.freq, pol: k.pol || l.pol, sat: k.sat.length ? k.sat : l.sat };
}
/* Every T2-MI PID of a transponder the key list has a key for (Abertis: several PIDs on one frequency, each its own
   key). Used to scan inside each of them automatically. Only transponders with a key are ever touched. */
function t2miKeysForTp(keys, tp, sat) {
  if (!tp || tp.t2mi) return [];
  const pos = satTenths(sat), out = [];
  for (const b of keys || []) {
    if (!b || !bissEnabled(b) || !bissCheck(b.key).ok) continue;
    const k = t2miKeyIdentity(b);
    if (!k || !nearFreq(k.freq, Number(tp.freq)) || k.pol !== tp.pol) continue;
    if (k.sat.length && !(pos != null && k.sat.some(x => nearPos(x, pos)))) continue;
    for (const pid of k.pids) if (!out.some(x => x.pid === pid)) out.push({ pid, key: b });
  }
  return out.sort((a, b) => a.pid - b.pid);
}

const knownIds = (channels, sats) => new Set([...channels.map(c => c.id), ...sats.flatMap(s => s.tps.map(p => p.id))]);
/* The channel's transponder; with several streams on one frequency (ISI, T2-MI PLP or PID) the stream key decides
   (streamKey comes from scanmerge.js in the app; in Node tests the first transponder on the frequency is used). */
const tpOfChannel = (ch, sat) => {
  if (!sat) return null;
  if (!ch.f) return sat.tps[ch.tp % Math.max(1, sat.tps.length)] || null;
  const same = sat.tps.filter(p => nearFreq(p.freq, ch.f) && p.pol === ch.p);
  if (same.length > 1 && typeof streamKey === 'function') return same.find(p => streamKey(p) === (ch.sk || '')) || same[0];
  return same[0] || null;
};

/**
 * Where each key applies in the current list (for the BISS Manager), as a Map key id -> result.
 * state: invalid | unsupported | disabled | unlinked (stored, nothing says where) | unmatched | matched
 * Channels are indexed once (by id, SID and frequency), so a long key list against thousands of channels stays fast.
 */
function bissResolveAll(keys, channels, sats) {
  const out = new Map();
  const satMap = new Map(sats.map(s => [s.id, s]));
  const tpSat = new Map(sats.flatMap(s => s.tps.map(p => [p.id, { s, p }])));
  const known = knownIds(channels, sats);
  const ctx = channels.map(ch => { const sat = satMap.get(ch.sat), tp = tpOfChannel(ch, sat); return { ch, tp, c: channelIdentity(ch, tp, sat) }; });
  const byId = new Map(ctx.map(x => [x.ch.id, x]));
  const bySid = new Map();
  for (const x of ctx) { const l = bySid.get(x.c.sid); if (l) l.push(x); else bySid.set(x.c.sid, [x]); }
  const byFreq = f => ctx.filter(x => nearFreq(f, x.c.freq));
  for (const b of keys || []) {
    const chk = bissCheck(b.key);
    if (!chk.ok) { out.set(b.id, { state: chk.unsupported ? 'unsupported' : 'invalid', msg: chk.msg }); continue; }
    if (!bissEnabled(b)) { out.set(b.id, { state: 'disabled' }); continue; }
    const fid = fileIdentity(b), L = b.link;
    if (!b.target && !L && !hasFileIdentity(fid)) { out.set(b.id, { state: 'unlinked', warn: chk.warn }); continue; }
    if (b.scope === 't2mi') {
      /* key of a T2-MI PID: it belongs to a transponder, not to a channel */
      const hit = [...tpSat.values()].find(({ s, p }) => p.t2mi && bissForT2mi([b], p, s, known).key);
      out.set(b.id, hit ? { state: 'matched', how: 't2mi', channels: [], label: `${hit.s.name} ${hit.p.freq} ${hit.p.pol} · T2-MI PID ${Number(hit.p.t2miPid) || 4096}`, warn: chk.warn }
        : { state: 'unmatched', warn: chk.warn });
      continue;
    }
    /* the channels this key could fit at all; every other channel would score nothing */
    let cand;
    if (b.target && byId.has(b.target)) cand = [byId.get(b.target)];
    else if (b.target && tpSat.has(b.target)) { const { p } = tpSat.get(b.target); cand = byFreq(Number(p.freq)); }
    else {
      const set = new Set();
      if (L && L.kind === 'channel') (bySid.get(Number(L.sid)) || []).forEach(x => set.add(x));
      fid.sids.forEach(sid => (bySid.get(sid) || []).forEach(x => set.add(x)));
      if (fid.freq != null) byFreq(fid.freq).forEach(x => set.add(x));
      if (L && L.kind === 'tp') byFreq(Number(L.freq)).forEach(x => set.add(x));
      cand = [...set];
    }
    let top = 0, hits = [], how = '';
    for (const x of cand) {
      const r = scoreWith(b, x.ch, x.tp, x.c, known, fid);
      if (!r) continue;
      if (r.score > top) { top = r.score; hits = [x.ch]; how = r.how; } else if (r.score === top) hits.push(x.ch);
    }
    if (!hits.length) {
      /* a transponder linked by hand with no channel scanned on it yet still counts as a place */
      const tl = b.target && tpSat.get(b.target);
      out.set(b.id, tl ? { state: 'matched', how: 'target-tp', channels: [], label: `${tl.s.name} ${tl.p.freq} ${tl.p.pol}`, warn: chk.warn } : { state: 'unmatched', warn: chk.warn });
      continue;
    }
    out.set(b.id, { state: 'matched', how, channels: hits, label: hits.length === 1 ? hits[0].name : `${hits[0].name} +${hits.length - 1}`, warn: chk.warn });
  }
  return out;
}
/* One key (see bissResolveAll). */
const bissResolve = (b, channels, sats) => bissResolveAll([{ ...b, id: '__one' }], channels, sats).get('__one');

/* Two records bind the same way: same target, or (without a target) the same identity fields and link. */
function bissBinding(b) {
  if (b.target) return 't:' + b.target + (b.scope === 't2mi' ? '|t2mi' : '');     /* a T2-MI PID key and a program key may share a transponder */
  const L = b.link;
  if (L) return `l:${L.kind}|${L.pos}|${L.freq}|${L.pol}|${L.sid || ''}|${L.onid || ''}|${L.tsid || ''}`;
  const k = fileIdentity(b);
  if (!hasFileIdentity(k)) return 'none';
  return `f:${k.sat.join(',')}|${k.freq ?? ''}|${k.pol ?? ''}|${k.sids.join(',')}|${k.onids.join(',')}|${k.tsids.join(',')}|${k.pids.join(',')}`;
}
/* Same key value and same binding: a true duplicate. */
const bissSame = (a, b) => bissCheck(a.key).key === bissCheck(b.key).key && bissBinding(a) === bissBinding(b);
/* Same binding (not "none") but a different key: two keys would compete for the same channel. */
const bissClash = (a, b) => bissBinding(a) !== 'none' && bissBinding(a) === bissBinding(b) && bissCheck(a.key).key !== bissCheck(b.key).key;

/**
 * Reads a key file. Accepts { biss: [...] } (YOURINADVB export), { keys: [...] } or a plain array.
 * Records are kept whole (every field), the key is normalized to 16 upper-case digits.
 * Returns { added: [records], duplicates, clashes: [labels], invalid: [{ label, reason }], unsupported: [labels] }.
 * Throws Error('shape') when the file holds no key list at all.
 */
function bissImport(data, existing, newId) {
  const list = Array.isArray(data) ? data : Array.isArray(data?.biss) ? data.biss : Array.isArray(data?.keys) ? data.keys : null;
  if (!list) throw new Error('shape');
  const out = { added: [], duplicates: 0, clashes: [], invalid: [], unsupported: [] };
  const ids = new Set((existing || []).map(b => String(b.id)));
  const all = [...(existing || [])];
  list.forEach((r, i) => {
    if (!r || typeof r !== 'object' || Array.isArray(r)) { out.invalid.push({ label: `#${i + 1}`, reason: 'Not a key record.' }); return; }
    const label = String(r.label ?? r.name ?? '').trim();
    const c = bissCheck(r.key);
    if (!c.ok) {
      if (c.unsupported) out.unsupported.push(label || `#${i + 1}`);
      else out.invalid.push({ label: label || `#${i + 1}`, reason: c.msg });
      return;
    }
    const rec = { ...r, label: label || 'Imported key', key: c.key, target: r.target == null ? '' : String(r.target), status: r.status ?? 'unverified' };
    rec.id = r.id != null && String(r.id) && !ids.has(String(r.id)) ? String(r.id) : newId('b');
    if (all.some(x => bissSame(x, rec))) { out.duplicates++; return; }
    if (all.some(x => bissClash(x, rec))) { out.clashes.push(rec.label); return; }
    ids.add(rec.id); all.push(rec); out.added.push(rec);
  });
  return out;
}

/**
 * Reads a "fixed keys before T2-MI decapsulation" text file (SoftCam-style), one key per line:
 *   SatPos  Frequency(MHz)  Polarity(H/V/*)  PID(decimal)  KEY(16 hex)      columns split by space or tab
 * ';' or '#' starts a comment. '*' in SatPos/Frequency/Polarity means "any" (that field is left out).
 * Every key becomes a T2-MI PID key (scope 't2mi'): the engine descrambles that PID before T2-MI.
 * Returns the same shape as bissImport.
 */
function bissImportKeyFile(text, existing, newId) {
  const lines = String(text).split(/\r?\n/);
  const out = { added: [], duplicates: 0, clashes: [], invalid: [], unsupported: [] };
  const all = [...(existing || [])];
  let n = 0;
  for (let i = 0; i < lines.length; i++) {
    let line = lines[i];
    const cut = line.search(/[;#]/); if (cut >= 0) line = line.slice(0, cut);
    line = line.trim();
    if (!line) continue;
    const col = line.split(/[\s\t]+/);
    if (col.length < 5) { out.invalid.push({ label: `#${i + 1}`, reason: 'A line needs SatPos, Frequency, Polarity, PID and KEY.' }); continue; }
    n++;
    const [satpos, freq, pol, pidStr, keyStr] = col;
    const c = bissCheck(keyStr);
    const pid = Number(pidStr);
    const label = `PID ${pidStr}${freq !== '*' ? ` · ${freq} ${pol}` : ''}`;
    if (!Number.isInteger(pid) || pid <= 0 || pid > 0x1FFF) { out.invalid.push({ label, reason: 'PID is not a number.' }); continue; }
    if (!c.ok) { if (c.unsupported) out.unsupported.push(label); else out.invalid.push({ label, reason: c.msg }); continue; }
    const rec = { id: newId('b'), label, key: c.key, target: '', scope: 't2mi', status: 'unverified', pid };
    if (satpos && satpos !== '*') rec.satpos = /^\d+$/.test(satpos) ? Number(satpos) : satpos;
    if (freq && freq !== '*') rec.frequency = Number(freq) || freq;
    if (pol && pol !== '*') rec.polarity = pol.toUpperCase();
    if (all.some(x => bissSame(x, rec))) { out.duplicates++; continue; }
    if (all.some(x => bissClash(x, rec))) { out.clashes.push(rec.label); continue; }
    all.push(rec); out.added.push(rec);
  }
  if (n === 0) throw new Error('shape');
  return out;
}

/* Export: the file fields first, in the usual order, then everything else the record holds. */
function bissExport(keys) {
  const biss = (keys || []).map(b => {
    const o = {};
    for (const f of BISS_FILE_FIELDS) if (b[f] !== undefined) o[f] = b[f];
    for (const [f, v] of Object.entries(b)) if (!(f in o)) o[f] = v;
    return o;
  });
  return { app: 'YOURINADVB', kind: 'biss', version: 2, biss };
}

if (typeof module !== 'undefined') module.exports = { bissCheck, bissEnabled, satposReadings, freqMHz, polOf, idReadings, fileIdentity, satTenths, bissLinkFor, bissScore, bissFor, bissForT2mi, decapPidForTp, t2miLabelIdentity, t2miKeyIdentity, t2miKeysForTp, caSystemName, caSystemsLabel, bissResolve, bissResolveAll, bissBinding, bissSame, bissClash, bissImport, bissImportKeyFile, bissExport, knownIds, tpOfChannel };
