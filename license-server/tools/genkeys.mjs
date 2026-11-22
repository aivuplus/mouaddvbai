// Makes the signing key pair of the license server. Run once on your own PC:  node tools/genkeys.mjs
// - private key (JWK): paste into   wrangler secret put SIGNING_KEY   and keep a copy offline. Never commit it.
// - public key (SPKI, base64): goes into src/NOVA.UI/License/license.json ("publicKey") and is built into MouadDVB.
import { webcrypto as crypto } from 'node:crypto';
const pair = await crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign', 'verify']);
const priv = await crypto.subtle.exportKey('jwk', pair.privateKey);
const spki = Buffer.from(await crypto.subtle.exportKey('spki', pair.publicKey)).toString('base64');
const token = Buffer.from(crypto.getRandomValues(new Uint8Array(32))).toString('base64url');
console.log('SIGNING_KEY (secret, private):\n' + JSON.stringify(priv) + '\n');
console.log('ADMIN_TOKEN (secret, your password for the owner panel):\n' + token + '\n');
console.log('publicKey (for license.json in the app):\n' + spki);
