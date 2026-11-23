/* Transponder lists in the ".ini" format used by many Windows DVB programs (ProgDVB, DVB Dream, TSReader and others):
     [SATTYPE]  1=<orbital position in tenths of a degree; west is written as 3600 minus the position>  2=<name>
     [DVB]      0=<count>  N=frequency,polarization,symbol rate,FEC[,DVB-S|S2[,modulation]]
   Example: 3300.ini is 30.0W, 0130.ini is 13.0E. Returns the same shape as parseSatXml() so the same merge is used.
   Loaded as globals in the browser and as a module in node (tests/ui/satini.test.cjs). */

const INI_FEC = { 12: '1/2', 23: '2/3', 34: '3/4', 56: '5/6', 78: '7/8', 89: '8/9', 35: '3/5', 45: '4/5', 910: '9/10', 67: '6/7' };
const INI_MOD = ['QPSK', '8PSK', '16APSK', '32APSK'];

/* Orbital position in degrees (west negative) from "3300", "0192", "19.2E" or "30W". */
function iniPosition(v) {
  const s = String(v == null ? '' : v).trim().toUpperCase().replace(/°/g, '');
  const m = s.match(/^(\d+(?:\.\d+)?)\s*([EW])$/);
  if (m) return Number(m[1]) * (m[2] === 'W' ? -1 : 1);
  if (!/^\d{1,4}$/.test(s)) return null;
  const n = Number(s);
  if (n > 3600) return null;
  return n > 1800 ? -(3600 - n) / 10 : n / 10;
}

function parseSatIni(text, fileName) {
  let section = '', posRaw = null, name = '';
  const tps = new Map();
  for (const raw of String(text || '').split(/\r?\n/)) {
    const line = raw.trim();
    if (!line || line.startsWith(';') || line.startsWith('#')) continue;
    const sec = line.match(/^\[(.+)\]$/);
    if (sec) { section = sec[1].trim().toUpperCase(); continue; }
    const kv = line.match(/^(\d+)\s*=\s*(.*)$/);
    if (!kv) continue;
    const k = Number(kv[1]), v = kv[2].trim();
    if (section === 'SATTYPE') { if (k === 1) posRaw = v; else if (k === 2) name = v; continue; }
    if (section !== 'DVB' || k === 0) continue;
    const f = v.split(',').map(x => x.trim());
    const freq = Math.round(Number(f[0])), pol = (f[1] || '').toUpperCase(), sr = Math.round(Number(f[2]));
    if (!(freq >= 10700 && freq <= 12750) || !['H', 'V', 'L', 'R'].includes(pol) || !(sr > 0)) continue;
    const fecRaw = (f[3] || '').replace(/\s/g, '');
    const fec = INI_FEC[fecRaw] || (/^\d+\/\d+$/.test(fecRaw) ? fecRaw : 'Auto');
    const sys = (f[4] || '').toUpperCase().replace(/[\s-]/g, '');
    const s2 = sys === 'S2' || sys === 'DVBS2';
    const modRaw = (f[5] || '').toUpperCase();
    const mod = INI_MOD.includes(modRaw) ? modRaw : 'QPSK';
    tps.set(`${freq}${pol}`, { freq, pol, sr, fec, mod, std: s2 ? 'DVB-S2' : 'DVB-S', ro: '0.35', pilot: s2 ? 'Auto' : 'Off' });
  }
  /* the position comes from [SATTYPE], or from the file name (3300.ini) when the file has none */
  const fromName = (String(fileName || '').match(/(\d{3,4})(?=\D*$)/) || [])[1];
  const lon = iniPosition(posRaw != null ? posRaw : fromName);
  if (lon == null) throw new Error('no position');
  if (!tps.size) throw new Error('no transponders');
  const dir = lon < 0 ? 'W' : 'E';
  const clean = name.replace(/\s*\(\s*[\d.]+\s*°?\s*[EW]\s*\)\s*$/i, '').trim();
  return [{ name: clean || `${Math.abs(lon).toFixed(1)}°${dir}`, lon, tps: [...tps.values()].sort((a, b) => a.freq - b.freq || a.pol.localeCompare(b.pol)) }];
}

/* One satellite (YOURINADVB shape: pos + dir, tps with fec '3/4', std, mod) as an .ini list that parseSatIni reads back.
   Multistream / T2-MI settings have no place in this format and are left out. */
function satToIni(sat) {
  const lon = (Number(sat.pos) || 0) * (sat.dir === 'W' ? -1 : 1);
  const code = String(Math.round(lon < 0 ? 3600 + lon * 10 : lon * 10)).padStart(4, '0');
  const fecCode = f => { const m = String(f || '').match(/^(\d+)\/(\d+)$/); return m ? m[1] + m[2] : '34'; };
  const seen = new Set(), rows = [];
  for (const p of [...(sat.tps || [])].sort((a, b) => a.freq - b.freq || String(a.pol).localeCompare(String(b.pol)))) {
    const key = `${Math.round(p.freq)}${p.pol}`;
    if (seen.has(key) || !(p.freq > 0) || !(p.sr > 0)) continue;
    seen.add(key);
    const s2 = p.std === 'DVB-S2';
    rows.push(`${Math.round(p.freq)},${p.pol},${Math.round(p.sr)},${fecCode(p.fec)}${s2 ? `,DVB-S2,${INI_MOD.includes(p.mod) ? p.mod : 'QPSK'}` : ''}`);
  }
  const name = `${sat.name || 'Satellite'} (${Math.abs(lon).toFixed(1)}${lon < 0 ? 'W' : 'E'})`;
  return ['[SATTYPE]', `1=${code}`, `2=${name}`, '', '[DVB]', `0=${rows.length}`, ...rows.map((r, i) => `${i + 1}=${r}`), ''].join('\r\n');
}

if (typeof module !== 'undefined') module.exports = { parseSatIni, iniPosition, satToIni };
