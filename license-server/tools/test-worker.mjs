// Runs the license server against an in-memory SQLite (node:sqlite) in place of Cloudflare D1.
// Checks trial start, signatures, activation, device change, revoke, extend, renew and the owner token.
// Run: node tools/test-worker.mjs   (Node 22+)
import { DatabaseSync } from 'node:sqlite';
import { webcrypto as crypto, createPublicKey, verify } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
const here = path.dirname(fileURLToPath(import.meta.url));
globalThis.crypto ??= crypto;
const worker = (await import(path.join(here, '..', 'src', 'worker.js'))).default;

const db = new DatabaseSync(':memory:');
db.exec(readFileSync(path.join(here, '..', 'schema.sql'), 'utf8'));
const D1 = { prepare: sql => { const st = db.prepare(sql); let args = []; const o = {
  bind: (...a) => { args = a.map(v => (v === undefined ? null : v)); return o; },
  first: async () => st.get(...args) ?? null, run: async () => st.run(...args), all: async () => ({ results: st.all(...args) }) }; return o; } };

const pair = await crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign', 'verify']);
const env = { DB: D1, TRIAL_DAYS: '90', OWNER_NAME: 'Mouad', OWNER_TELEGRAM: 'https://t.me/Kingsharing1',
  SIGNING_KEY: JSON.stringify(await crypto.subtle.exportKey('jwk', pair.privateKey)), ADMIN_TOKEN: 'owner-test-token' };
const spki = Buffer.from(await crypto.subtle.exportKey('spki', pair.publicKey));
const pub = createPublicKey({ key: spki, format: 'der', type: 'spki' });

let pass = 0; const fail = [];
const ok = (c, n) => { if (c) pass++; else { fail.push(n); console.log('FAIL', n); } };
const call = async (p, body, token) => {
  const r = await worker.fetch(new Request('https://lic.example' + p, { method: body ? 'POST' : 'GET', body: body ? JSON.stringify(body) : undefined,
    headers: { 'content-type': 'application/json', ...(token ? { authorization: 'Bearer ' + token } : {}) } }), env);
  return { status: r.status, body: await r.json() };
};
const verifyRes = r => verify('sha256', Buffer.from(r.payload), { key: pub, dsaEncoding: 'ieee-p1363' }, Buffer.from(r.sig, 'base64'));
const A = 'a'.repeat(64), B = 'b'.repeat(64), nonce = 'n'.repeat(24);

const c1 = await call('/api/check', { mid: A, nonce, app: '1.3.0' });
const p1 = JSON.parse(c1.body.payload);
ok(c1.status === 200 && verifyRes(c1.body), 'check answer is signed (ECDSA P-256, IEEE P1363 like .NET)');
ok(p1.state === 'trial' && p1.mid === A && p1.nonce === nonce, 'first check starts the trial and echoes machine and nonce');
ok(Math.round((p1.trialEnds - p1.serverTime) / 86400) === 90, 'trial lasts 90 days from the server clock');
const tampered = { ...c1.body, payload: c1.body.payload.replace('"trial"', '"licensed"') };
ok(!verifyRes(tampered), 'a changed answer fails the signature');
db.prepare('UPDATE machines SET trial_start = trial_start - ? WHERE machine_id = ?').run(91 * 86400, A);
ok(JSON.parse((await call('/api/check', { mid: A, nonce, app: '1.3.0' })).body.payload).state === 'expired', 'after 90 days the trial is expired');
ok((await call('/api/check', { mid: 'xyz', nonce })).status === 400, 'bad machine id refused');
ok((await call('/admin/api/overview')).status === 401 && (await call('/admin/api/overview', null, 'wrong')).status === 401, 'owner API needs the token');
await call('/admin/api/extend-trial', { mid: A, days: 30 }, env.ADMIN_TOKEN);
const ext = JSON.parse((await call('/api/check', { mid: A, nonce })).body.payload);
ok(ext.state === 'trial', 'owner extends the trial without reinstalling');
const keys = (await call('/admin/api/keys', { days: 365, count: 2, note: 'test' }, env.ADMIN_TOKEN)).body.keys;
ok(keys.length === 2 && keys.every(k => /^MDVB(-[A-Z2-9]{5}){4}$/.test(k)), 'owner issues keys');
const act = await call('/api/activate', { mid: A, nonce, key: keys[0].toLowerCase() });
const pa = JSON.parse(act.body.payload);
ok(verifyRes(act.body) && pa.state === 'licensed' && Math.round((pa.licenseEnds - pa.serverTime) / 86400) === 365, 'activation binds the key for 365 days');
ok(!pa.key.includes(keys[0].slice(11, 20)), 'the full key is not sent back');
const other = await call('/api/activate', { mid: B, nonce, key: keys[0] });
ok(other.status === 409 && other.body.error === 'other_device', 'the same key on another PC is refused');
const ov = (await call('/admin/api/overview', null, env.ADMIN_TOKEN)).body;
const req = ov.requests.find(r => r.new_machine === B && r.status === 'pending');
ok(!!req, 'a device change request appears for the owner');
await call('/admin/api/device-request', { id: req.id, approve: true }, env.ADMIN_TOKEN);
ok(JSON.parse((await call('/api/check', { mid: B, nonce })).body.payload).state === 'licensed', 'approved: the key works on the new PC');
await call('/admin/api/revoke', { key: keys[0] }, env.ADMIN_TOKEN);
const rv = JSON.parse((await call('/api/check', { mid: B, nonce })).body.payload);
ok(rv.state === 'trial' || rv.state === 'revoked', 'revoked key no longer licenses (falls back to trial or revoked): ' + rv.state);
await call('/admin/api/revoke', { key: keys[0], revoked: false }, env.ADMIN_TOKEN);
await call('/admin/api/renew', { key: keys[0], days: 30 }, env.ADMIN_TOKEN);
const rn = JSON.parse((await call('/api/check', { mid: B, nonce })).body.payload);
ok(rn.state === 'licensed' && Math.round((rn.licenseEnds - rn.serverTime) / 86400) === 395, 'renew adds days');
ok((await call('/api/activate', { mid: A, nonce, key: 'MDVB-AAAAA-AAAAA-AAAAA-AAAAA' })).body.error === 'invalid_key', 'unknown key refused');
const life = (await call('/admin/api/keys', { days: 0, count: 1 }, env.ADMIN_TOKEN)).body.keys[0];
const pl = JSON.parse((await call('/api/activate', { mid: 'c'.repeat(64), nonce, key: life })).body.payload);
ok(pl.state === 'licensed' && pl.licenseEnds === null, 'a key without end date');
await call('/admin/api/block', { mid: A, blocked: true }, env.ADMIN_TOKEN);
ok(JSON.parse((await call('/api/check', { mid: A, nonce })).body.payload).state === 'blocked', 'owner can block a PC');
const panel = await worker.fetch(new Request('https://lic.example/admin'), env);
ok(panel.status === 200 && (await panel.text()).includes('© Mouad'), 'owner panel page with the copyright');
/* ---------- feed keys ---------- */
{
  const realFetch = globalThis.fetch; let asked = 0, upstream = { ok: true, now: 5, posts: [{ id: 1, ts: 5, text: 'Feed\n11554 H 7200\nKEY 1122334455667788', extra: 'dropped' }] };
  globalThis.fetch = async url => { asked++; if (!String(url).includes('k=read-secret')) return new Response('no', { status: 403 }); return upstream ? new Response(JSON.stringify(upstream)) : new Response('down', { status: 500 }); };
  const fenv = { ...env, FEED_URL: 'https://relay.example/keys.php', FEED_READ_KEY: 'read-secret' };
  const fcall = async (body, e = fenv) => { const r = await worker.fetch(new Request('https://lic.example/api/feeds', { method: 'POST', body: JSON.stringify(body) }), e); return { status: r.status, body: await r.json() }; };
  const nc = 'q'.repeat(24);
  ok((await fcall({ mid: 'd'.repeat(64), nonce: nc })).status === 403, 'feeds: a machine that never checked its license is refused');
  await call('/api/check', { mid: 'd'.repeat(64), nonce: nc, app: '1.3.0' });
  const f1 = await fcall({ mid: 'd'.repeat(64), nonce: nc });
  ok(f1.status === 200 && f1.body.ok && f1.body.posts.length === 1 && f1.body.posts[0].text.includes('11554') && !('extra' in f1.body.posts[0]), 'feeds: trial machine gets the posts (only id, ts, text)');
  ok(!JSON.stringify(f1.body).includes('read-secret'), 'feeds: the read key never reaches the app');
  ok((await fcall({ mid: A, nonce: nc })).status === 403, 'feeds: a blocked machine is refused');
  ok((await fcall({ mid: 'd'.repeat(64), nonce: nc }, { ...env })).status === 503, 'feeds: not configured -> 503');
  upstream = null;
  const f2 = await fcall({ mid: 'd'.repeat(64), nonce: nc });
  ok(f2.status === 200 && f2.body.posts.length === 1, 'feeds: relay down -> last good answer');
  ok((await fcall({ mid: 'bad' })).status === 400, 'feeds: bad machine id refused');
  globalThis.fetch = realFetch;
}
console.log(`\nPassed ${pass}, failed ${fail.length}`);
if (fail.length) process.exitCode = 1;
