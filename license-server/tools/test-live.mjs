// End-to-end test against the DEPLOYED license server, using the same checks the Windows app does.
// Run:  node tools/test-live.mjs  [serverUrl]  [publicKeyBase64]
// Defaults read src/NOVA.UI/License/license.json. Exits non-zero on any failure.
import { webcrypto as crypto } from 'node:crypto';
import { readFileSync } from 'node:fs';

let serverUrl = process.argv[2];
let publicKey = process.argv[3];
if (!serverUrl || !publicKey) {
  const cfg = JSON.parse(readFileSync(new URL('../../src/NOVA.UI/License/license.json', import.meta.url)));
  serverUrl ||= cfg.serverUrl;
  publicKey ||= cfg.publicKey;
}
serverUrl = serverUrl.replace(/\/+$/, '');
if (!serverUrl || !publicKey) { console.error('Missing serverUrl/publicKey'); process.exit(2); }

const hex = n => [...crypto.getRandomValues(new Uint8Array(n))].map(b => b.toString(16).padStart(2, '0')).join('');
const key = await crypto.subtle.importKey('spki', Buffer.from(publicKey, 'base64'), { name: 'ECDSA', namedCurve: 'P-256' }, false, ['verify']);

let failed = 0;
const check = (ok, msg) => { console.log((ok ? 'PASS ' : 'FAIL ') + msg); if (!ok) failed++; };

async function call(path, body) {
  const r = await fetch(serverUrl + path, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) });
  const text = await r.text();
  let j; try { j = JSON.parse(text); } catch { j = { raw: text }; }
  return { status: r.status, j };
}
async function verify(payload, sigB64) {
  return crypto.subtle.verify({ name: 'ECDSA', hash: 'SHA-256' }, key, Buffer.from(sigB64, 'base64'), new TextEncoder().encode(payload));
}

console.log('Server:', serverUrl);

// 1) a fresh machine id -> a signed trial answer
const mid = hex(32), nonce = hex(16);
const { status, j } = await call('/api/check', { mid, nonce, app: '1.3.0' });
check(status === 200 && j.payload && j.sig, `/api/check returns a signed answer (http ${status})`);
if (j.payload && j.sig) {
  const sigOk = await verify(j.payload, j.sig);
  check(sigOk, 'signature verifies with the public key (ECDSA P-256 / SHA-256, r||s)');
  const p = JSON.parse(j.payload);
  check(p.mid === mid, 'the answer is bound to the machine id we sent');
  check(p.nonce === nonce, 'the answer echoes our nonce (anti-replay)');
  check(p.state === 'trial', `a brand-new machine starts in trial (state=${p.state})`);
  const days = Math.round((p.trialEnds - p.serverTime) / 86400);
  check(days >= 85 && days <= 95, `trial length is ~90 days (got ${days})`);
  // 2) a tampered signature must NOT verify
  const bad = Buffer.from(j.sig, 'base64'); bad[10] ^= 1;
  check(!(await verify(j.payload, bad.toString('base64'))), 'a tampered signature is rejected');
}

// 3) an invalid key is refused
const act = await call('/api/activate', { mid, nonce: hex(16), key: 'MDVB-11111-11111-11111-11111', app: '1.3.0' });
check(act.status === 404 && act.j.error === 'invalid_key', `an unknown key is refused (http ${act.status}, ${act.j.error})`);

console.log(failed ? `\n${failed} check(s) FAILED` : '\nAll checks passed. The app will talk to this server correctly.');
process.exit(failed ? 1 : 0);
