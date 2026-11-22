/* Rescan without duplicates.
   A service is identified by its satellite and its DVB identity: ONID + TSID + SID. When a broadcaster
   sends no ONID/TSID, the SID on the same transponder (same polarization, frequency within 3 MHz) is used.
   Rules:
   - a service already in the list is updated in place: same id, number, favorites, lock and hide state;
     a name the user typed (renamed: true) is kept;
   - a transponder that was scanned completely replaces its old results: a channel that is no longer
     broadcast there is removed, unless it is a favorite or was renamed by hand (then it is kept);
   - transponders that failed or were not reached keep their channels untouched;
   - everything is computed on copies; the caller swaps the result in only when the merge finished.
   No DOM and no global state here, so tests can run it directly (tests/ui/scanmerge.test.cjs). */
const TP_TOLERANCE_MHZ = 3;
const sameFreq = (a, b) => Math.abs(Number(a) - Number(b)) <= TP_TOLERANCE_MHZ;
/* A multistream transponder (ISI) or a T2-MI feed (PLP) carries several transport streams on one frequency:
   the stream key keeps them apart. Ordinary transponders have an empty key, so older lists stay as they were. */
const isSet = v => v !== '' && v != null && !Number.isNaN(Number(v)) && Number(v) >= 0;
/* A T2-MI PID other than the usual 4096 is part of the key too: one frequency can carry several T2-MI feeds on
   different PIDs (one terrestrial multiplex each). Lists made before keep their keys. */
const t2miPidKey = tp => { const n = Number(tp.t2miPid); return tp.t2mi && n > 0 && n !== 4096 ? `p${n}` : ''; };
const streamKey = tp => (tp ? `${isSet(tp.isi) ? `i${Number(tp.isi)}` : ''}${tp.t2mi ? `t${isSet(tp.plp) ? Number(tp.plp) : ''}${t2miPidKey(tp)}` : ''}` : '');
const sameTpOf = (f, pol, sk = '') => p => p.pol === pol && sameFreq(p.freq, f) && streamKey(p) === sk;
const hasDvbId = (onid, tsid) => Number(onid) > 0 && Number(tsid) > 0;
const serviceKey = (satId, onid, tsid, sid) => (hasDvbId(onid, tsid) ? `${satId}|${Number(onid)}|${Number(tsid)}|${Number(sid)}` : null);
const channelKey = c => serviceKey(c.sat, c.onid, c.tsid, c.sid);

/* Technical fields a scan may refresh. Name, number, favorites, lock, hide, logo and audio delay belong to the user. */
/* HD/SD/4K from a real picture size (anamorphic 1440x1080 and 960x1080 are HD); '' when unknown. */
function qualityFromRes(w, h) {
  if (typeof w === 'string') { const m = w.split(/\s*[x\u00d7]\s*/).map(Number); w = m[0]; h = m[1]; }
  w = Number(w) || 0; h = Number(h) || 0;
  if (!w || !h) return '';
  return w >= 3000 || h >= 2000 ? '4K' : w >= 1200 || h >= 700 ? 'HD' : 'SD';
}
const SCAN_FIELDS = ['provider', 'tsid', 'onid', 'svcType', 'txt', 'fta', 'vcodec', 'acodec', 'vpid', 'apid', 'audio', 'subs', 'type', 'q', 'caids'];

/**
 * @param o.channels   current channel list (not modified)
 * @param o.sat        satellite record { id, tps } (not modified)
 * @param o.found      services kept by the scan filters: { name, provider, type, fta, tp, sid, tsid, onid, svcType, ... }
 * @param o.scanned    one entry per transponder tried: { tp, ok, sids: [all SIDs seen there] }; ok = locked and complete
 * @param o.build      (service, sat, tp, lcn) => new channel record
 * @param o.newId      prefix => unique id
 * @returns { channels, tps, added, updated, removed, kept, duplicates, newIds, removedIds }
 */
function mergeScan(o) {
  const sat = o.sat;
  const channels = o.channels.map(c => ({ ...c, fav: [...(c.fav || [])] }));
  const tps = (sat.tps || []).map(p => ({ ...p }));
  const r = { added: 0, updated: 0, removed: 0, kept: 0, duplicates: 0, newIds: [], removedIds: [] };
  /* channels of this satellite by SID, kept current as channels are added and removed */
  const bySid = new Map();
  const index = c => { const k = Number(c.sid); if (!bySid.has(k)) bySid.set(k, []); bySid.get(k).push(c); };
  const drop = c => { channels.splice(channels.indexOf(c), 1); const l = bySid.get(Number(c.sid)); if (l) l.splice(l.indexOf(c), 1); };
  channels.filter(c => c.sat === sat.id).forEach(index);
  let nextLcn = channels.reduce((m, c) => Math.max(m, Number(c.lcn) || 0), 0) + 1;

  /* 1. one entry per service in this scan (the same transponder can be listed twice, or come back from the NIT) */
  const seen = new Set(), loose = new Map(), services = [];
  for (const f of o.found || []) {
    const k = serviceKey(sat.id, f.onid, f.tsid, f.sid);
    if (k) {
      if (seen.has(k)) { r.duplicates++; continue; }
      seen.add(k);
    } else {
      const lk = `${f.sid}|${f.tp.pol}|${streamKey(f.tp)}`, near = loose.get(lk) || [];
      if (near.some(q => sameFreq(q, f.tp.freq))) { r.duplicates++; continue; }
      near.push(f.tp.freq); loose.set(lk, near);
    }
    services.push(f);
  }

  /* 2. transponders: reuse a stored one within the tolerance instead of adding a near copy */
  const tpFor = tp => {
    let p = tps.find(sameTpOf(tp.freq, tp.pol, streamKey(tp)));
    if (!p) { p = { id: o.newId('tp'), ...tp }; tps.push(p); tps.sort((a, b) => a.freq - b.freq); }
    return p;
  };

  /* 3. update or add */
  const matched = new Set();
  for (const f of services) {
    const tp = tpFor(f.tp), k = serviceKey(sat.id, f.onid, f.tsid, f.sid);
    const candidates = (bySid.get(Number(f.sid)) || []).filter(c => !matched.has(c.id)
      && ((k && channelKey(c) === k) || (!(k && channelKey(c)) && c.p === tp.pol && sameFreq(c.f, tp.freq) && (c.sk || '') === streamKey(tp))));
    if (candidates.length) {
      const keep = candidates[0];                        /* the oldest record keeps its id and number; copies fold into it */
      const fresh = o.build(f, sat, tp, keep.lcn);
      for (const field of SCAN_FIELDS) if (fresh[field] !== undefined) keep[field] = fresh[field];
      /* the size read in this scan, or the one confirmed by watching it, decides HD/SD - not the declared service type */
      if (fresh.res) { keep.res = fresh.res; keep.resSrc = fresh.resSrc || 'scan'; }
      else if (keep.res && keep.resSrc && keep.type !== 'radio') keep.q = qualityFromRes(keep.res) || keep.q;
      if (!keep.renamed) keep.name = fresh.name;
      keep.f = tp.freq; keep.p = tp.pol;
      if (streamKey(tp)) keep.sk = streamKey(tp); else delete keep.sk;
      matched.add(keep.id);
      r.updated++;
      /* copies made by older versions of the app: fold them into the one kept */
      for (const dup of candidates) {
        if (dup === keep) continue;
        for (const g of dup.fav) if (!keep.fav.includes(g)) keep.fav.push(g);
        keep.locked = keep.locked || dup.locked;
        if (!keep.renamed && dup.renamed) { keep.name = dup.name; keep.renamed = true; }
        drop(dup);
        r.removedIds.push(dup.id);
        r.duplicates++;
      }
    } else {
      const c = o.build(f, sat, tp, nextLcn++);
      if (streamKey(tp)) c.sk = streamKey(tp);
      channels.push(c); index(c); matched.add(c.id); r.newIds.push(c.id);
      r.added++;
    }
  }

  /* 4. transponders scanned completely: what is no longer broadcast there goes, unless the user marked it */
  for (const s of o.scanned || []) {
    if (!s.ok) continue;
    const sids = new Set((s.sids || []).map(Number));
    for (const c of channels.filter(x => x.sat === sat.id)) {
      if (matched.has(c.id) || c.p !== s.tp.pol || !sameFreq(c.f, s.tp.freq) || (c.sk || '') !== streamKey(s.tp) || sids.has(Number(c.sid))) continue;
      if (c.fav.length || c.renamed) { r.kept++; continue; }
      drop(c);
      r.removedIds.push(c.id);
      r.removed++;
    }
  }
  return { channels, tps, ...r };
}

/* Folds channels that are the same service into one, for lists saved by older versions.
   Returns { channels, removedIds, duplicates } and leaves the input as it was. */
function dedupeChannels(list) {
  const channels = list.map(c => ({ ...c, fav: [...(c.fav || [])] }));
  const out = [], byKey = new Map(), loose = new Map(), removedIds = [];
  for (const c of channels) {
    const k = channelKey(c);
    let keep = k ? byKey.get(k) : null;
    if (!k) {
      const lk = `${c.sat}|${c.sid}|${c.p}|${c.sk || ''}`;
      keep = (loose.get(lk) || []).find(x => sameFreq(x.f, c.f)) || null;
      if (!keep) { if (!loose.has(lk)) loose.set(lk, []); loose.get(lk).push(c); }
    } else if (!keep) byKey.set(k, c);
    if (!keep) { out.push(c); continue; }
    for (const g of c.fav) if (!keep.fav.includes(g)) keep.fav.push(g);
    keep.locked = keep.locked || c.locked;
    if (!keep.renamed && c.renamed) { keep.name = c.name; keep.renamed = true; }
    removedIds.push(c.id);
  }
  return { channels: out, removedIds, duplicates: removedIds.length };
}

if (typeof module !== 'undefined') module.exports = { mergeScan, dedupeChannels, serviceKey, channelKey, sameFreq, streamKey, qualityFromRes };
