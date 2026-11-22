/* EPG translation helpers (design/src/translate.js). Test data only, no network. */
const path = require('path');
const { trParseGoogle, trUrl, TR_LANGS } = require(path.join(__dirname, '..', '..', 'design', 'src', 'translate.js'));
let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };

ok(trParseGoogle('[[["الأخبار","News",null,null,1]],null,"en"]') === 'الأخبار', 'one segment');
ok(trParseGoogle('[[["Match en direct. ","Live match. ",null],["Football","Football",null]],null,"en"]') === 'Match en direct. Football', 'segments joined');
ok(trParseGoogle('not json') === null, 'bad answer gives null');
ok(trParseGoogle('{"error":1}') === null && trParseGoogle('[]') === null, 'wrong shape gives null');
ok(trParseGoogle('[[["","x"]]]') === null, 'empty translation gives null');
const u = trUrl('Live & now', 'ar');
ok(u.startsWith('https://translate.googleapis.com/') && u.includes('tl=ar') && u.includes('q=Live%20%26%20now'), 'address escapes the text');
ok(TR_LANGS[0][0] === '' && TR_LANGS.some(l => l[0] === 'ar') && TR_LANGS.some(l => l[0] === 'en'), 'off, Arabic and English offered');

console.log(`Passed ${pass}, failed ${fail.length}`);
if (fail.length) process.exitCode = 1;
