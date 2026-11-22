/* M3U and M3U8 station lists (IP Audio). UTF-8 text; #EXTINF gives the name and the tvg-logo and group-title
   attributes, #EXTGRP gives a group for the next entry. A file that is itself an HLS stream (it has #EXT-X-
   tags) is reported as such instead of being read as a list. No DOM here, so tests run it directly. */
const STATION_SCHEMES = /^(https?|rtsp|rtmp|mms|udp|rtp):\/\//i;

function m3uAttrs(s) {
  const out = {};
  for (const m of s.matchAll(/([\w-]+)\s*=\s*"([^"]*)"/g)) out[m[1].toLowerCase()] = m[2].trim();
  return out;
}
/* The title is what follows the first comma that is not inside quotes. */
function m3uTitle(line) {
  let q = false;
  for (let i = 0; i < line.length; i++) {
    const c = line[i];
    if (c === '"') q = !q;
    else if (c === ',' && !q) return { head: line.slice(0, i), title: line.slice(i + 1).trim() };
  }
  return { head: line, title: '' };
}
const stationHost = url => { try { return new URL(url).host; } catch (e) { return url; } };

function parseM3U(text) {
  const lines = String(text || '').replace(/^﻿/, '').split(/\r\n|\r|\n/).map(l => l.trim());
  if (lines.some(l => /^#EXT-X-(TARGETDURATION|MEDIA-SEQUENCE|STREAM-INF|VERSION|PLAYLIST-TYPE)/i.test(l))) return { hls: true, stations: [], skipped: 0 };
  const stations = [];
  let cur = null, group = '', skipped = 0;
  for (const l of lines) {
    if (!l || /^#EXTM3U/i.test(l)) continue;
    if (/^#EXTINF:/i.test(l)) {
      const { head, title } = m3uTitle(l.slice(8));
      const a = m3uAttrs(head);
      cur = { name: title || a['tvg-name'] || '', logo: a['tvg-logo'] || '', group: a['group-title'] || '' };
      continue;
    }
    if (/^#EXTGRP:/i.test(l)) { group = l.slice(8).trim(); continue; }
    if (l.startsWith('#')) continue;
    if (!STATION_SCHEMES.test(l)) { skipped++; cur = null; continue; }
    const logo = cur && /^(https?:\/\/|data:image\/)/i.test(cur.logo) ? cur.logo : '';
    stations.push({ name: (cur && cur.name) || stationHost(l), group: (cur && cur.group) || group || '', logo, url: l });
    cur = null;
  }
  return { hls: false, stations, skipped };
}

/* Adds stations to a list without copies: the same address updates the stored entry (name, group, logo)
   and keeps its id, its link to a TV channel and its place. Returns a new list and the counts. */
function mergeStations(list, incoming, newId) {
  const out = list.map(s => ({ ...s }));
  const byUrl = new Map(out.map(s => [s.url, s]));
  let added = 0, updated = 0;
  for (const n of incoming) {
    const have = byUrl.get(n.url);
    if (have) { Object.assign(have, { name: n.name, group: n.group, logo: n.logo || have.logo }); updated++; continue; }
    const s = { id: newId('st'), name: n.name, group: n.group, logo: n.logo, url: n.url, link: '' };
    out.push(s); byUrl.set(s.url, s); added++;
  }
  return { list: out, added, updated };
}

if (typeof module !== 'undefined') module.exports = { parseM3U, mergeStations };
