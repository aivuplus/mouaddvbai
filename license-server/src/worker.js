/* MouadDVB license server (Cloudflare Worker + D1).
   The app asks /api/check at start and every few hours; the answer is signed with ECDSA P-256, so the app
   can keep it as proof for a few offline days and nobody can write one by hand. The server clock decides the
   trial and the license dates: changing the Windows date or deleting local files does not extend anything.
   /admin is the owner panel (Bearer ADMIN_TOKEN). No payment, no personal data: only a hashed machine id. */

const json = (obj, status = 200, extra = {}) => new Response(JSON.stringify(obj), {
  status, headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store', ...extra },
});
const now = () => Math.floor(Date.now() / 1000);
const DAY = 86400;
const MID = /^[a-f0-9]{32,64}$/;
const KEY = /^MDVB(-[A-Z2-9]{5}){4}$/;

/* ---------- signing ---------- */
let signKey = null;
async function signer(env) {
  if (!signKey) signKey = await crypto.subtle.importKey('jwk', JSON.parse(env.SIGNING_KEY), { name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign']);
  return signKey;
}
async function signed(env, payload) {
  const text = JSON.stringify(payload);
  const sig = await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, await signer(env), new TextEncoder().encode(text));
  return json({ payload: text, sig: btoa(String.fromCharCode(...new Uint8Array(sig))) });
}

/* ---------- state of one machine ---------- */
async function machineRow(env, mid, app) {
  const t = now();
  let m = await env.DB.prepare('SELECT * FROM machines WHERE machine_id = ?').bind(mid).first();
  if (!m) {
    const days = Number(env.TRIAL_DAYS || 90);
    await env.DB.prepare('INSERT OR IGNORE INTO machines (machine_id, first_seen, trial_start, trial_days, last_seen, app_version) VALUES (?, ?, ?, ?, ?, ?)')
      .bind(mid, t, t, days, t, app).run();
    m = await env.DB.prepare('SELECT * FROM machines WHERE machine_id = ?').bind(mid).first();
  } else {
    await env.DB.prepare('UPDATE machines SET last_seen = ?, app_version = ? WHERE machine_id = ?').bind(t, app, mid).run();
  }
  return m;
}
async function stateOf(env, m) {
  const t = now();
  const trialEnds = m.trial_start + m.trial_days * DAY;
  const lic = await env.DB.prepare('SELECT * FROM licenses WHERE machine_id = ? ORDER BY revoked ASC, (days = 0) DESC, COALESCE(expires_at, 0) DESC LIMIT 1').bind(m.machine_id).first();
  let state, licenseEnds = null, key = '';
  if (m.blocked) state = 'blocked';
  else if (lic && !lic.revoked && (lic.days === 0 || lic.expires_at > t)) { state = 'licensed'; licenseEnds = lic.days === 0 ? null : lic.expires_at; key = lic.license_key; }
  else if (trialEnds > t) state = 'trial';
  else if (lic && lic.revoked) { state = 'revoked'; key = lic.license_key; }
  else { state = 'expired'; if (lic) { licenseEnds = lic.expires_at; key = lic.license_key; } }
  return { state, trialEnds, licenseEnds, key: key ? key.slice(0, 10) + '…' + key.slice(-5) : '' };
}
async function status(env, mid, nonce, app) {
  const m = await machineRow(env, mid, app);
  const st = await stateOf(env, m);
  return signed(env, { mid, nonce, serverTime: now(), ...st, owner: env.OWNER_NAME || 'Mouad', telegram: env.OWNER_TELEGRAM || '' });
}

/* ---------- feed keys (BISS keys posted in the owner's private Telegram channel) ----------
   The relay that holds the channel's posts (keys.php on the owner's hosting) needs a secret read key. That key
   lives only here, as the Worker secret FEED_READ_KEY, never in the app or in GitHub. The app asks
   POST /api/feeds with the same machine id as the license check; only a machine in trial or licensed gets the
   posts. The answer is kept 45 s in Cloudflare's cache, so the relay is asked at most about once a minute
   however many PCs ask. Settings: FEED_URL (var, e.g. https://feed.sft.ma/e2sk/keys.php), FEED_READ_KEY (secret). */
const FEED_TTL = 45;
let feedMem = null;                          /* last good answer in this isolate, used if the relay is down */
async function feeds(env, mid) {
  const m = await env.DB.prepare('SELECT * FROM machines WHERE machine_id = ?').bind(mid).first();
  if (!m) return json({ ok: false, error: 'unknown_machine' }, 403);           /* the app checks its license first */
  const st = await stateOf(env, m);
  if (st.state !== 'trial' && st.state !== 'licensed') return json({ ok: false, error: st.state }, 403);
  if (!env.FEED_URL || !env.FEED_READ_KEY) return json({ ok: false, error: 'not_configured' }, 503);
  const cache = typeof caches !== 'undefined' ? caches.default : null;
  const cacheKey = new Request('https://feeds.cache.local/v1');
  if (cache) { const hit = await cache.match(cacheKey); if (hit) return new Response(hit.body, { headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store', 'x-feeds': 'cache' } }); }
  let text = null;
  try {
    const url = env.FEED_URL + (env.FEED_URL.includes('?') ? '&' : '?') + 'k=' + encodeURIComponent(env.FEED_READ_KEY);
    const up = await fetch(url, { headers: { 'cache-control': 'no-cache', 'user-agent': 'MouadDVB-License/feeds' } });
    const body = up.ok ? await up.text() : '';
    const data = body ? JSON.parse(body) : null;
    if (data && data.ok === true && Array.isArray(data.posts)) {
      /* only what the app reads: id, time and text of each post */
      text = JSON.stringify({ ok: true, now: Number(data.now) || now(), posts: data.posts.slice(0, 300).map(p => ({ id: Number(p.id) || 0, ts: Number(p.ts) || 0, text: String(p.text || '').slice(0, 4000) })) });
      feedMem = text;
    }
  } catch { /* relay down or not JSON: fall back below */ }
  if (!text) {
    if (!feedMem) return json({ ok: false, error: 'relay' }, 502);
    return new Response(feedMem, { headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store', 'x-feeds': 'stale' } });
  }
  if (cache) await cache.put(cacheKey, new Response(text, { headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': `max-age=${FEED_TTL}` } }));
  return new Response(text, { headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store', 'x-feeds': 'fresh' } });
}

/* ---------- app API ---------- */
async function readBody(req) {
  const text = await req.text();
  if (text.length > 4096) throw new Error('too large');
  return JSON.parse(text || '{}');
}
async function api(req, env, path) {
  if (req.method !== 'POST') return json({ error: 'method' }, 405);
  let b;
  try { b = await readBody(req); } catch { return json({ error: 'bad request' }, 400); }
  const mid = String(b.mid || ''), nonce = String(b.nonce || '').slice(0, 64), app = String(b.app || '').slice(0, 32);
  if (!MID.test(mid) || nonce.length < 16) return json({ error: 'bad request' }, 400);
  if (path === '/api/check') return status(env, mid, nonce, app);
  if (path === '/api/feeds') return feeds(env, mid);
  if (path === '/api/activate') {
    const key = String(b.key || '').trim().toUpperCase();
    if (!KEY.test(key)) return json({ error: 'invalid_key' }, 400);
    const lic = await env.DB.prepare('SELECT * FROM licenses WHERE license_key = ?').bind(key).first();
    if (!lic) return json({ error: 'invalid_key' }, 404);
    if (lic.revoked) return json({ error: 'revoked' }, 403);
    await machineRow(env, mid, app);
    const t = now();
    if (!lic.machine_id) {
      const expires = lic.days === 0 ? null : t + lic.days * DAY;
      await env.DB.prepare('UPDATE licenses SET machine_id = ?, activated_at = ?, expires_at = ? WHERE license_key = ? AND machine_id IS NULL').bind(mid, t, expires, key).run();
      const again = await env.DB.prepare('SELECT machine_id FROM licenses WHERE license_key = ?').bind(key).first();
      if (again.machine_id !== mid) return json({ error: 'other_device' }, 409);
    } else if (lic.machine_id !== mid) {
      // bound to another PC: the owner decides (device change request in the panel)
      await env.DB.prepare('INSERT OR IGNORE INTO device_requests (license_key, old_machine, new_machine, created, status) VALUES (?, ?, ?, ?, ?)')
        .bind(key, lic.machine_id, mid, t, 'pending').run();
      return json({ error: 'other_device' }, 409);
    }
    return status(env, mid, nonce, app);
  }
  return json({ error: 'not found' }, 404);
}

/* ---------- owner API ---------- */
function sameText(a, b) {
  if (typeof a !== 'string' || typeof b !== 'string' || a.length !== b.length) return false;
  let d = 0;
  for (let i = 0; i < a.length; i++) d |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return d === 0;
}
function newKey() {
  const abc = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';
  const bytes = crypto.getRandomValues(new Uint8Array(20));
  const chars = [...bytes].map(x => abc[x % abc.length]).join('');
  return 'MDVB-' + chars.match(/.{5}/g).join('-');
}
async function admin(req, env, path) {
  const auth = req.headers.get('authorization') || '';
  if (!env.ADMIN_TOKEN || !sameText(auth, 'Bearer ' + env.ADMIN_TOKEN)) return json({ error: 'unauthorized' }, 401);
  const t = now();
  if (path === '/admin/api/overview' && req.method === 'GET') {
    const machines = (await env.DB.prepare('SELECT * FROM machines ORDER BY last_seen DESC LIMIT 1000').all()).results;
    for (const m of machines) Object.assign(m, await stateOf(env, m));
    const licenses = (await env.DB.prepare('SELECT * FROM licenses ORDER BY created DESC LIMIT 2000').all()).results;
    const requests = (await env.DB.prepare("SELECT * FROM device_requests ORDER BY status = 'pending' DESC, created DESC LIMIT 500").all()).results;
    return json({ serverTime: t, machines, licenses, requests });
  }
  if (req.method !== 'POST') return json({ error: 'method' }, 405);
  let b;
  try { b = await readBody(req); } catch { return json({ error: 'bad request' }, 400); }
  const days = Math.max(0, Math.min(36500, Math.floor(Number(b.days) || 0)));
  switch (path) {
    case '/admin/api/keys': {
      const count = Math.max(1, Math.min(100, Math.floor(Number(b.count) || 1)));
      const keys = [];
      for (let i = 0; i < count; i++) {
        const k = newKey();
        await env.DB.prepare('INSERT INTO licenses (license_key, days, created, note) VALUES (?, ?, ?, ?)').bind(k, days, t, String(b.note || '').slice(0, 200)).run();
        keys.push(k);
      }
      return json({ keys });
    }
    case '/admin/api/extend-trial':
      if (!MID.test(String(b.mid || ''))) return json({ error: 'machine' }, 400);
      await env.DB.prepare('UPDATE machines SET trial_days = trial_days + ? WHERE machine_id = ?').bind(Math.floor(Number(b.days) || 0), b.mid).run();
      return json({ ok: true });
    case '/admin/api/renew':
      await env.DB.prepare('UPDATE licenses SET expires_at = MAX(COALESCE(expires_at, ?), ?) + ?, days = CASE WHEN days = 0 THEN 0 ELSE days + ? END, revoked = 0 WHERE license_key = ?')
        .bind(t, t, days * DAY, days, String(b.key || '')).run();
      return json({ ok: true });
    case '/admin/api/revoke':
      await env.DB.prepare('UPDATE licenses SET revoked = ? WHERE license_key = ?').bind(b.revoked === false ? 0 : 1, String(b.key || '')).run();
      return json({ ok: true });
    case '/admin/api/unbind':
      await env.DB.prepare('UPDATE licenses SET machine_id = NULL WHERE license_key = ?').bind(String(b.key || '')).run();
      return json({ ok: true });
    case '/admin/api/block':
      await env.DB.prepare('UPDATE machines SET blocked = ? WHERE machine_id = ?').bind(b.blocked ? 1 : 0, String(b.mid || '')).run();
      return json({ ok: true });
    case '/admin/api/note':
      await env.DB.prepare('UPDATE machines SET note = ? WHERE machine_id = ?').bind(String(b.note || '').slice(0, 200), String(b.mid || '')).run();
      return json({ ok: true });
    case '/admin/api/device-request': {
      const r = await env.DB.prepare('SELECT * FROM device_requests WHERE id = ?').bind(Number(b.id)).first();
      if (!r || r.status !== 'pending') return json({ error: 'request' }, 404);
      if (b.approve) await env.DB.prepare('UPDATE licenses SET machine_id = ? WHERE license_key = ?').bind(r.new_machine, r.license_key).run();
      await env.DB.prepare('UPDATE device_requests SET status = ? WHERE id = ?').bind(b.approve ? 'approved' : 'denied', r.id).run();
      return json({ ok: true });
    }
  }
  return json({ error: 'not found' }, 404);
}

export default {
  async fetch(req, env) {
    const path = new URL(req.url).pathname.replace(/\/+$/, '') || '/';
    try {
      if (path.startsWith('/api/')) return await api(req, env, path);
      if (path.startsWith('/admin/api/')) return await admin(req, env, path);
      if (path === '/admin') return new Response(ADMIN_HTML, { headers: { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store', 'x-frame-options': 'DENY', 'content-security-policy': "default-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'" } });
      return json({ name: 'MouadDVB license server' });
    } catch (e) {
      return json({ error: 'server' }, 500);
    }
  },
};

/* ---------- owner panel (Arabic, right to left) ---------- */
const ADMIN_HTML = `<!doctype html><html lang="ar" dir="rtl"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>MouadDVB — لوحة التراخيص</title>
<style>
:root{--bg:#0b1020;--card:#141c34;--line:#26304f;--tx:#e8ebf6;--sub:#9aa3bd;--ac:#7868f0;--ok:#3ddc84;--bad:#ff6b78;--warn:#ffc531}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--tx);font:14px/1.5 "Segoe UI",Tahoma,sans-serif}
header{display:flex;gap:12px;align-items:center;padding:14px 18px;border-bottom:1px solid var(--line);flex-wrap:wrap}header b{font-size:18px}
main{padding:16px;display:grid;gap:16px;max-width:1300px;margin:auto}section{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:14px;overflow:auto}
h2{margin:0 0 10px;font-size:16px}table{width:100%;border-collapse:collapse;font-size:13px}th,td{padding:6px 8px;border-bottom:1px solid var(--line);text-align:start;white-space:nowrap}
input,select,button{font:inherit;border-radius:8px;border:1px solid var(--line);background:#0e1529;color:var(--tx);padding:6px 10px}button{cursor:pointer;background:var(--ac);border-color:var(--ac)}
button.sm{padding:3px 8px;font-size:12px;background:#22305a}button.bad{background:#5a2230;border-color:#7a2a3a}.row{display:flex;gap:8px;flex-wrap:wrap;align-items:center}
.s{padding:2px 8px;border-radius:10px;font-size:12px;border:1px solid}.trial{color:var(--warn);border-color:var(--warn)}.licensed{color:var(--ok);border-color:var(--ok)}.expired,.revoked,.blocked{color:var(--bad);border-color:var(--bad)}
.mono{font-family:Consolas,monospace;direction:ltr;unicode-bidi:embed}#keys{white-space:pre;direction:ltr;font-family:Consolas,monospace}.sub{color:var(--sub)}footer{text-align:center;color:var(--sub);padding:16px}
</style></head><body>
<header><b>MouadDVB — لوحة التراخيص</b><span class="sub">للمالك فقط</span><span style="flex:1"></span><input id="tok" type="password" placeholder="رمز المالك (ADMIN_TOKEN)" style="min-width:260px"><button id="login">دخول</button></header>
<main id="app" hidden>
<section><h2>إصدار مفاتيح</h2><div class="row"><label>المدة بالأيام (0 = بدون نهاية) <input id="kd" type="number" value="365" min="0" style="width:90px"></label><label>العدد <input id="kc" type="number" value="1" min="1" max="100" style="width:70px"></label><input id="kn" placeholder="ملاحظة (اسم العميل)"><button id="mk">إصدار</button></div><div id="keys" class="sub"></div></section>
<section><h2>طلبات تغيير الجهاز</h2><div id="reqs"></div></section>
<section><h2>الأجهزة (التجربة والحالة)</h2><div class="row"><input id="q" placeholder="بحث بمعرّف الجهاز أو الملاحظة"></div><div id="machines"></div></section>
<section><h2>المفاتيح</h2><div id="lics"></div></section>
</main>
<footer>© Mouad — All Rights Reserved · <a href="https://t.me/Kingsharing1" style="color:#9eb0ff">t.me/Kingsharing1</a></footer>
<script>
const $=s=>document.querySelector(s);let T=sessionStorage.getItem('t')||'';let D=null;
const d=s=>s?new Date(s*1000).toLocaleString('ar'):'—';const esc=s=>String(s??'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
async function call(p,b){const r=await fetch(p,{method:b?'POST':'GET',headers:{authorization:'Bearer '+T,'content-type':'application/json'},body:b?JSON.stringify(b):undefined});if(r.status===401){$('#app').hidden=true;alert('رمز غير صحيح');throw 0}return r.json()}
async function load(){D=await call('/admin/api/overview');$('#app').hidden=false;draw()}
function draw(){const q=$('#q').value.trim().toLowerCase(),st={trial:'تجربة',licensed:'مرخّص',expired:'منتهي',revoked:'ملغى',blocked:'محظور'};
$('#machines').innerHTML='<table><tr><th>الجهاز</th><th>الحالة</th><th>نهاية التجربة</th><th>نهاية الترخيص</th><th>آخر ظهور</th><th>الإصدار</th><th>ملاحظة</th><th></th></tr>'+D.machines.filter(m=>!q||m.machine_id.includes(q)||(m.note||'').toLowerCase().includes(q)).map(m=>'<tr><td class="mono">'+m.machine_id.slice(0,16)+'…</td><td><span class="s '+m.state+'">'+st[m.state]+'</span></td><td>'+d(m.trialEnds)+'</td><td>'+(m.state==='licensed'&&!m.licenseEnds?'بدون نهاية':d(m.licenseEnds))+'</td><td>'+d(m.last_seen)+'</td><td>'+esc(m.app_version)+'</td><td>'+esc(m.note)+'</td><td class="row"><button class="sm" data-a="ext" data-m="'+m.machine_id+'">تمديد التجربة</button><button class="sm" data-a="note" data-m="'+m.machine_id+'">ملاحظة</button><button class="sm bad" data-a="block" data-m="'+m.machine_id+'" data-v="'+(m.blocked?0:1)+'">'+(m.blocked?'رفع الحظر':'حظر')+'</button></td></tr>').join('')+'</table>';
$('#lics').innerHTML='<table><tr><th>المفتاح</th><th>المدة</th><th>تفعيل</th><th>ينتهي</th><th>الجهاز</th><th>الحالة</th><th>ملاحظة</th><th></th></tr>'+D.licenses.map(l=>'<tr><td class="mono">'+l.license_key+'</td><td>'+(l.days?l.days+' يوم':'بدون نهاية')+'</td><td>'+d(l.activated_at)+'</td><td>'+(l.days?d(l.expires_at):'—')+'</td><td class="mono">'+(l.machine_id?l.machine_id.slice(0,12)+'…':'غير مفعّل')+'</td><td>'+(l.revoked?'<span class="s revoked">ملغى</span>':'<span class="s licensed">فعّال</span>')+'</td><td>'+esc(l.note)+'</td><td class="row"><button class="sm" data-a="renew" data-k="'+l.license_key+'">تجديد</button><button class="sm" data-a="unbind" data-k="'+l.license_key+'">فك الربط</button><button class="sm bad" data-a="revoke" data-k="'+l.license_key+'" data-v="'+(l.revoked?0:1)+'">'+(l.revoked?'إعادة التفعيل':'إلغاء')+'</button></td></tr>').join('')+'</table>';
$('#reqs').innerHTML=D.requests.length?'<table><tr><th>المفتاح</th><th>الجهاز القديم</th><th>الجهاز الجديد</th><th>التاريخ</th><th>الحالة</th><th></th></tr>'+D.requests.map(r=>'<tr><td class="mono">'+r.license_key+'</td><td class="mono">'+(r.old_machine||'').slice(0,12)+'…</td><td class="mono">'+r.new_machine.slice(0,12)+'…</td><td>'+d(r.created)+'</td><td>'+r.status+'</td><td>'+(r.status==='pending'?'<button class="sm" data-a="req" data-i="'+r.id+'" data-v="1">موافقة</button> <button class="sm bad" data-a="req" data-i="'+r.id+'" data-v="0">رفض</button>':'')+'</td></tr>').join('')+'</table>':'<span class="sub">لا توجد طلبات.</span>'}
document.addEventListener('click',async e=>{const b=e.target.closest('button[data-a]');if(!b)return;const a=b.dataset.a;
if(a==='ext'){const n=prompt('كم يوماً تضيف للتجربة؟','30');if(!n)return;await call('/admin/api/extend-trial',{mid:b.dataset.m,days:Number(n)})}
if(a==='note'){const n=prompt('ملاحظة');if(n==null)return;await call('/admin/api/note',{mid:b.dataset.m,note:n})}
if(a==='block'){if(!confirm('تأكيد؟'))return;await call('/admin/api/block',{mid:b.dataset.m,blocked:b.dataset.v==='1'})}
if(a==='renew'){const n=prompt('كم يوماً تضيف للترخيص؟','365');if(!n)return;await call('/admin/api/renew',{key:b.dataset.k,days:Number(n)})}
if(a==='unbind'){if(!confirm('فك ربط المفتاح من جهازه؟ يمكن تفعيله بعدها على جهاز آخر.'))return;await call('/admin/api/unbind',{key:b.dataset.k})}
if(a==='revoke'){if(!confirm('تأكيد؟'))return;await call('/admin/api/revoke',{key:b.dataset.k,revoked:b.dataset.v==='1'})}
if(a==='req'){await call('/admin/api/device-request',{id:Number(b.dataset.i),approve:b.dataset.v==='1'})}
load()});
$('#mk').onclick=async()=>{const r=await call('/admin/api/keys',{days:Number($('#kd').value),count:Number($('#kc').value),note:$('#kn').value});$('#keys').textContent=r.keys.join('\\n');load()};
$('#q').oninput=draw;$('#login').onclick=()=>{T=$('#tok').value.trim();sessionStorage.setItem('t',T);load()};if(T)load().catch(()=>{});
</script></body></html>`;
