/* M3U / M3U8 reading (design/src/m3u.js). Run: node tests/ui/m3u.test.cjs. Invented stations only. */
const path = require('path');
const { parseM3U, mergeStations } = require(path.join(__dirname, '..', '..', 'design', 'src', 'm3u.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };
let seq = 0; const newId = p => `${p}${++seq}`;

const list = '﻿#EXTM3U\r\n#EXTINF:-1 tvg-logo="https://example.invalid/a.png" group-title="أخبار",إذاعة الاختبار\r\nhttps://example.invalid/a.mp3\r\n'
  + '#EXTINF:-1 group-title="Music, Pop" tvg-name="Alt",Station, With Comma\nhttp://example.invalid:8000/b\n'
  + '#EXTGRP:Sport\n#EXTINF:0,Third\nrtsp://example.invalid/c\n'
  + '#EXTINF:-1,Bad\nftp://example.invalid/x\n'
  + 'http://example.invalid/no-extinf\n'
  + '#EXTINF:-1 tvg-logo="javascript:alert(1)",Logo Check\nhttps://example.invalid/d\n';
const r = parseM3U(list);
ok(!r.hls, 'a station list is not taken for a stream');
ok(r.stations.length === 5, `5 stations read (got ${r.stations.length})`);
ok(r.stations[0].name === 'إذاعة الاختبار' && r.stations[0].group === 'أخبار', 'UTF-8 Arabic name and group, BOM and CRLF handled');
ok(r.stations[0].logo === 'https://example.invalid/a.png', 'logo read');
ok(r.stations[1].name === 'Station, With Comma' && r.stations[1].group === 'Music, Pop', 'comma inside quotes and in the title');
ok(r.stations[2].group === 'Sport' && r.stations[2].url.startsWith('rtsp://'), '#EXTGRP group and rtsp address');
ok(r.skipped === 1, 'unsupported address skipped and counted');
ok(r.stations[3].name === 'example.invalid' && r.stations[3].group === 'Sport', 'entry without #EXTINF named after its host');
ok(r.stations[4].logo === '', 'unsafe logo address dropped');
ok(parseM3U('#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXTINF:10,\nseg1.aac\n').hls === true, 'an HLS media playlist is reported as a stream');
ok(parseM3U('#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=64000\nlow.m3u8\n').hls === true, 'an HLS master playlist is reported as a stream');
ok(parseM3U('').stations.length === 0 && parseM3U(null).stations.length === 0, 'empty input gives no station');

const m1 = mergeStations([], r.stations, newId);
ok(m1.added === 5 && m1.list.length === 5, 'first import adds 5');
m1.list[0].link = 'ch1';
const m2 = mergeStations(m1.list, parseM3U(list.replace('إذاعة الاختبار', 'اسم جديد')).stations, newId);
ok(m2.added === 0 && m2.updated === 5 && m2.list.length === 5, 'importing again adds no copies');
ok(m2.list[0].name === 'اسم جديد' && m2.list[0].link === 'ch1' && m2.list[0].id === m1.list[0].id, 'same address: name updated, id and channel link kept');
ok(m1.list[0].name === 'إذاعة الاختبار', 'merge does not modify its input');

console.log(`\nPassed ${pass}, failed ${fail.length}`);
if (fail.length) process.exitCode = 1;
