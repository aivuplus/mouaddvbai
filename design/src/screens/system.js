/* Skins and Themes, Settings, Backup and Restore */
const THEMES = [
  ['dark', 'YOURINADVB Dark', '#0b1020', '#16203d', '#7868f0', '#28b8ff', 'Default. Navy glass with purple and blue light.'],
  ['purple', 'YOURINADVB Purple', '#130b22', '#27173f', '#a56bff', '#e879f9', 'Violet ground with warm magenta edges.'],
  ['blue', 'YOURINADVB Blue', '#081426', '#12284a', '#2f9bff', '#25d9d0', 'Control-room blue with cyan meters.'],
  ['neon', 'YOURINADVB Neon', '#070814', '#12142c', '#00e5d8', '#ff3cc8', 'The boldest look. Cyan and magenta on black.'],
  ['light', 'YOURINADVB Light', '#eef0f9', '#ffffff', '#5a45e0', '#0b7fc4', 'Daylight rooms. Same layout on cool paper.'],
  ['midnight', 'YOURINADVB Midnight', '#080b14', '#141928', '#8d9dd6', '#7fa8d9', 'Dark rooms. Almost no glow.'],
  ['modern', 'YOURINADVB Modern', '#101317', '#1a1e24', '#1cc896', '#5aaaff', 'Graphite with an emerald accent. Flat and sharp.'],
  ['cinema', 'YOURINADVB Cinema', '#050505', '#12100d', '#e5b24c', '#e04452', 'Black like a cinema hall, with gold light.'],
  ['classic', 'YOURINADVB Classic', '#10233a', '#173556', '#f0b429', '#8fc7ff', 'Steel blue and gold, like a receiver menu.'],
];
const ACCENTS = ['', '#7868f0', '#28b8ff', '#25d9d0', '#2fdc9a', '#ffb648', '#ff5f8f', '#e879f9'];
const draft = () => preview || S.theme;
function setPreview(patch) { preview = { ...draft(), ...patch }; applyTheme(preview); renderSkinBar(); if (S.view === 'skins') refresh(); }
function renderSkinBar() {
  $('#preview-bar')?.remove();
  if (!preview) return;
  const name = allThemes().find(x => x[0] === preview.sid || x[0] === preview.id)?.[1] || '';
  const el = document.createElement('div'); el.className = 'preview-bar'; el.id = 'preview-bar';
  el.innerHTML = `<span>${t('Previewing')}: <b>${esc(name)}</b></span><button class="btn sm" data-act="skin-cancel">${t('Cancel')}</button><button class="btn sm primary" data-act="skin-apply">${t('Apply theme')}</button>`;
  document.body.append(el);
}
const allThemes = () => [...THEMES, ...(S.customThemes || []).map(c => [c.sid, c.name, c.c1, c.c2, c.accent || '#7868f0', c.c3 || '#28b8ff', 'Installed theme'])];
SCREENS.skins = () => {
  const d = draft(), cur = d.sid || d.id;
  const opt = (k, v, l) => `<button data-act="skin-opt" data-v="${k}|${v}" aria-pressed="${String(d[k]) === String(v)}">${t(l)}</button>`;
  return `<div class="page">${pageHead('skin', 'Skins & Themes', 'Click a theme to try it on the whole app, then apply it or cancel.', `<button class="btn" data-act="skin-install">${ic('upload')}${t('Install theme')}</button><button class="btn" data-act="skin-export">${ic('download')}${t('Export current')}</button>`)}
    <div class="panes" style="grid-template-columns:minmax(0,1fr) 330px">
      <section class="card pane"><div class="scroll"><div class="skin-grid">${allThemes().map(([id, name, a, b, c, e, desc]) => `<button class="skin ${cur === id ? 'on' : ''}" data-act="skin-pick" data-v="${id}" aria-pressed="${cur === id}">
        <span class="mini" style="background:${a}"><i class="t" style="background:${b}"></i><i style="background:${b}"></i><i style="background:linear-gradient(120deg,${c},${e})"></i><i style="background:${b}"></i><i class="b" style="background:${b};box-shadow:inset 0 0 0 1px ${c}55"></i></span>
        <span class="lbl2"><b>${esc(name)}</b>${(S.theme.sid || S.theme.id) === id && !preview ? `<span class="state good">${t('In use')}</span>` : ''}${String(id).startsWith('th') && (S.customThemes || []).some(c => c.sid === id) ? `<span class="icon-btn" role="button" tabindex="0" data-act="skin-del" data-v="${id}" aria-label="${t('Delete')}" data-tip="${t('Delete')}" style="margin-inline-start:auto">${ic('trash')}</span>` : ''}</span><span class="hint" style="padding-inline:4px">${t(desc)}</span></button>`).join('')}</div></div></section>
      <section class="card pane scroll"><div class="card-head">${ic('sliders')}<h2>${t('Customize')}</h2></div>
        <div class="lbl">${t('Accent color')}</div><div class="swatch-row">${ACCENTS.map(c => `<button class="swatch ${(d.accent || '') === c ? 'on' : ''}" data-act="skin-accent" data-v="${c}" aria-label="${c || t('Theme default')}" data-tip="${c || t('Theme default')}" style="background:${c || 'var(--grad)'}"></button>`).join('')}</div>
        <div class="lbl">${t('Background')}</div><div class="seg">${opt('bg', 'aurora', 'Aurora')}${opt('bg', 'plain', 'Plain')}${opt('bg', 'grid', 'Grid')}</div>
        <div class="lbl">${t('Card shape')}</div><div class="seg">${opt('cards', 'sharp', 'Sharp')}${opt('cards', 'soft', 'Soft')}${opt('cards', 'round', 'Round')}</div>
        <div class="lbl">${t('Icon weight')}</div><div class="seg">${opt('icons', 'fine', 'Fine')}${opt('icons', 'line', 'Regular')}${opt('icons', 'bold', 'Bold')}</div>
        <div class="lbl">${t('Density')}</div><div class="seg">${opt('density', 'compact', 'Compact')}${opt('density', 'normal', 'Normal')}${opt('density', 'comfy', 'Comfortable')}</div>
        <label class="field"><span>${t('Text size')}: ${d.font}%</span><input id="skin-font" type="range" min="90" max="150" step="5" value="${d.font}" data-chg="skin-font" style="--val:${(d.font - 90) / 60 * 100}%;padding:0;border:0;background:none" aria-label="${t('Text size')}"></label>
        ${themeMaker(d)}
      </section></div></div>`;
};
/* Theme maker: five colors make a whole theme (panels, fields, lines and glows are derived from them).
   Save keeps it in the theme list; Export current writes it to a file the client installs with Install theme. */
const MAKER = [['bg', 'Background'], ['panel', 'Panels'], ['text', 'Text'], ['accent', 'Accent'], ['accent2', 'Second accent']];
function makerColors(d) {
  const base = THEMES.find(x => x[0] === d.id) || THEMES[0], c = d.colors || {};
  const def = { bg: base[2], panel: base[3], text: d.id === 'light' ? '#1b2033' : '#f3f5fa', accent: d.accent || base[4], accent2: base[5] };
  const out = {};
  for (const [k] of MAKER) out[k] = HEX6.test(c[k] || '') ? c[k] : def[k];
  return out;
}
function themeMaker(d) {
  const c = makerColors(d);
  return `<div class="lbl">${t('Theme maker')}</div><div style="display:grid;grid-template-columns:repeat(5,1fr);gap:6px">${MAKER.map(([k, l]) => `<label class="field" style="gap:3px;text-align:center"><span style="font-size:11px">${t(l)}</span><input type="color" value="${c[k]}" data-chg="skin-color" data-k="${k}" aria-label="${t(l)}" style="height:34px;padding:2px"></label>`).join('')}</div>
    <div class="row" style="flex-wrap:wrap">${d.colors ? `<button class="btn sm" data-act="skin-colors-off">${ic('undo')}${t('Back to the theme colors')}</button>` : ''}<button class="btn sm primary" data-act="skin-save-mine">${ic('check')}${t('Save as my theme')}</button></div>
    <p class="hint">${t('Pick five colors and the whole app follows. Save keeps the theme in the list; Export current makes a file for other PCs (Install theme).')}</p>`;
}
CHG['skin-color'] = el => { const d = draft(); setPreview({ colors: { ...makerColors(d), [el.dataset.k]: el.value }, accent: el.dataset.k === 'accent' ? el.value : d.accent }); };
A['skin-del'] = (el, ev) => {
  ev?.stopPropagation?.();
  const id = el.dataset.v;
  S.customThemes = (S.customThemes || []).filter(c => c.sid !== id);
  if (S.theme.sid === id) S.theme = { ...S.theme, sid: undefined, colors: undefined, accent: '' };
  if (preview && preview.sid === id) preview = null;
  save(); renderSkinBar(); renderAll(); toast(t('Theme deleted'), 'good');
};
A['skin-colors-off'] = () => setPreview({ colors: undefined });
A['skin-save-mine'] = () => {
  const d = draft(), c = makerColors(d);
  const name = `${t('My theme')} ${(S.customThemes || []).length + 1}`;
  const th = { sid: uid('th'), name, base: d.id, accent: c.accent, colors: c, c1: c.bg, c2: c.panel, c3: c.accent2 };
  S.customThemes = [...(S.customThemes || []), th];
  S.theme = { ...d, sid: th.sid, colors: c, accent: c.accent }; preview = null;
  save(); renderSkinBar(); renderAll(); toast(`${t('Theme saved')}: ${name}`, 'good');
};
A['skin-pick'] = el => { const v = el.dataset.v, c = (S.customThemes || []).find(x => x.sid === v); setPreview(c ? { id: c.base, sid: c.sid, accent: c.accent || '', colors: c.colors } : { id: v, sid: undefined, accent: '', colors: undefined }); };
A['skin-opt'] = el => { const [k, v] = el.dataset.v.split('|'); setPreview({ [k]: v }); };
A['skin-accent'] = el => setPreview({ accent: el.dataset.v });
CHG['skin-font'] = el => { preview = { ...draft(), font: Number(el.value) }; applyTheme(preview); renderSkinBar(); el.style.setProperty('--val', (el.value - 90) / 60 * 100 + '%'); el.closest('.field').querySelector('span').textContent = `${t('Text size')}: ${el.value}%`; };
A['skin-apply'] = () => { S.theme = preview; preview = null; save(); renderSkinBar(); renderAll(); toast(t('Theme applied'), 'good'); };
A['skin-cancel'] = () => { preview = null; renderSkinBar(); renderAll(); };
A['skin-export'] = () => { const d = draft(), name = allThemes().find(x => x[0] === (d.sid || d.id))?.[1] || 'My YOURINADVB theme'; saveFile('mouaddvb-theme.json', JSON.stringify({ app: 'YOURINADVB', kind: 'theme', name, base: d.id, accent: d.accent || '', colors: d.colors || undefined, bg: d.bg, cards: d.cards, icons: d.icons, density: d.density, font: d.font }, null, 2)); };
A['skin-install'] = async () => {
  const [f] = await pickFiles('.json,application/json'); if (!f) return;
  try {
    const d = JSON.parse(await readText(f));
    const okColors = d.colors && typeof d.colors === 'object' && HEX6.test(d.colors.bg || '') && HEX6.test(d.colors.panel || '');
    if (d.kind !== 'theme' || !(THEMES.some(x => x[0] === d.base) || okColors)) throw new Error('shape');
    const b = THEMES.find(x => x[0] === d.base) || THEMES[0];
    const colors = okColors ? Object.fromEntries(MAKER.map(([k]) => [k, HEX6.test(d.colors[k] || '') ? d.colors[k] : undefined]).filter(([, v]) => v)) : undefined;
    S.customThemes = [...(S.customThemes || []), { sid: uid('th'), name: String(d.name || 'Custom theme').slice(0, 40), base: b[0], accent: HEX6.test(d.accent || '') ? d.accent : (colors?.accent || ''), colors, c1: colors?.bg || b[2], c2: colors?.panel || b[3], c3: colors?.accent2 || b[5] }];
    save(); refresh(); toast(t('Theme installed'), 'good');
  } catch (e) { toast(t('That file is not a YOURINADVB theme.'), 'bad'); }
};

/* ---------- Settings ---------- */
let setCat = 'general';
const CATS = [['general', 'tune', 'General'], ['devices', 'cpu', 'DVB Devices'], ['satellite', 'sat', 'Satellite Settings'], ['diseqc', 'compass', 'DiSEqC & Motor'], ['playback', 'play', 'Playback'], ['osd', 'info', 'Info bar'], ['audio', 'vol', 'Audio'], ['video', 'film', 'Video'],
  ['cam', 'card', 'CAM'], ['biss', 'key', 'BISS'], ['recording', 'rec', 'Recording'], ['epg', 'cal', 'EPG'], ['picons', 'pic', 'Picons'], ['themes', 'skin', 'Themes'], ['storage', 'drive', 'Storage'], ['backup', 'archive', 'Backup & Restore'], ['language', 'globe', 'Language']];
/* External player (MPC-HC, MPC-BE, PotPlayer, VLC): the installed ones are found by the Windows app (Engine.extPlayers). */
const extPlayerSettings = () => {
  const list = (typeof Engine !== 'undefined' && Array.isArray(Engine.extPlayers)) ? Engine.extPlayers : [];
  const cur = S.settings.extPlayer || '';
  const opts = list.map(p => [p.path, p.name]);
  if (cur && !list.some(p => p.path === cur)) opts.push([cur, cur.split(/[\\/]/).pop()]);
  return `<div class="set-h">${t('External player')}</div>`
    + sRow('Player for heavy streams', 'Some feeds (for example H.264 4:2:2) play more smoothly in MPC-HC or MPC-BE. Open the channel on screen there with the film button on the player bar; the built-in player stops while it plays.',
      `<select class="sel" id="set-extPlayer" data-chg="set" data-k="extPlayer" aria-label="${t('External player')}"><option value="">${t(opts.length ? 'Choose a player' : 'No player found')}</option>${opts.map(([v, l]) => `<option value="${esc(v)}" ${v === cur ? 'selected' : ''}>${esc(l)}</option>`).join('')}</select>`)
    + `<div class="row"><button class="btn sm" data-act="ext-browse">${ic('folder')}${t('Browse for a player')}</button><button class="btn sm" data-act="ext-detect">${ic('refresh')}${t('Find installed players')}</button></div>`
    + udpSettings();
};
/* Playback engine: LibVLC (default) or DirectShow with LAV Filters, the decoders MPC-HC uses. */
const engineSettings = () => {
  const src = typeof Engine !== 'undefined' ? Engine.lavSource : undefined;
  const state = src === 'portable' ? t('LAV Filters found beside YOURINADVB.') : src === 'installed' ? t('Installed LAV Filters found.') : src === '' ? t('LAV Filters not found: LibVLC is used.') : '';
  return sSel('engine', 'Playback engine', [['vlc', 'LibVLC (default)'], ['lav', 'DirectShow + LAV Filters (like MPC-HC)']],
    'LAV often plays H.264 4:2:2 feeds more smoothly. If LAV cannot open a channel, LibVLC plays it. Picture adjustment, audio and subtitle track choice work with LibVLC only. Applies from the next channel change.')
    + (state ? `<p class="hint">${state}</p>` : '');
};
/* UDP output: MPEG-TS sent to an address, as other DVB programs do for VLC, a restreamer or a recorder. */
const udpSettings = () => {
  const on = typeof Engine !== 'undefined' && Engine.udp && Engine.udp.on;
  const target = on ? Engine.udp.target : `${S.settings.udpHost || '127.0.0.1'}:${S.settings.udpPort || 1234}`;
  return `<div class="set-h">${t('UDP output')}</div>`
    + sTxt('udpHost', 'Address', '127.0.0.1 = this PC only. A multicast address such as 239.1.1.1 reaches every device on the network.', 'dir="ltr" inputmode="decimal" placeholder="127.0.0.1"')
    + sTxt('udpPort', 'Port', '', 'dir="ltr" inputmode="numeric" placeholder="1234"')
    + sSw('udpWhole', 'Send the whole transponder', 'Off sends only the channel on screen.')
    + `<div class="row"><button class="btn sm ${on ? 'danger' : 'primary'}" data-act="udp-toggle">${ic(on ? 'stop' : 'play')}${t(on ? 'Stop UDP output' : 'Start UDP output')}</button>`
    + `<span class="hint ltr" id="udp-state">${on ? `${t('Sending to')} udp://@${esc(target)}` : t('Off')}</span></div>`
    + `<p class="hint">${t('In VLC: Media, Open Network Stream, then udp://@ followed by the address and port.')}</p>`;
};
const sRow = (label, sub, ctl, free) => `<div class="set-row"><div><b>${t(label)}</b>${sub ? `<small>${t(sub)}</small>` : ''}</div><div class="ctl ${free ? 'free' : ''}">${ctl}</div></div>`;
const sSw = (k, label, sub, dis) => sRow(label, sub, `<label class="switch"><input id="set-${k}" type="checkbox" data-chg="set" data-k="${k}" ${S.settings[k] ? 'checked' : ''} ${dis ? 'disabled' : ''} aria-label="${t(label)}"><i></i></label>`, true);
/* Picture sliders: brightness, contrast, saturation, gamma (100 = unchanged) and hue (0 = unchanged). They apply at once. */
const PICADJ = [['picBri', 'Brightness', 0, 200], ['picCon', 'Contrast', 0, 200], ['picSat', 'Saturation', 0, 300], ['picGam', 'Gamma', 10, 300], ['picHue', 'Hue', -180, 180]];
const picVal = (k, def) => { const v = Number(S.settings[k]); return Number.isFinite(v) ? v : def; };
function pictureSettings() {
  return `<div class="set-h">${t('Picture')}</div>` + PICADJ.map(([k, label, min, max]) => {
    const def = k === 'picHue' ? 0 : 100, v = picVal(k, def);
    return sRow(label, '', `<label class="field" style="width:100%"><span id="pv-${k}">${v}${k === 'picHue' ? '°' : '%'}</span><input id="set-${k}" type="range" min="${min}" max="${max}" step="${k === 'picHue' ? 5 : 2}" value="${v}" data-chg="pic" data-k="${k}" style="--val:${(v - min) / (max - min) * 100}%;padding:0;border:0;background:none" aria-label="${t(label)}"></label>`);
  }).join('') + `<div class="row"><button class="btn sm" data-act="pic-reset">${ic('undo')}${t('Reset picture')}</button></div>`;
}
const picMsg = () => ({ cmd: 'picture', brightness: picVal('picBri', 100) / 100, contrast: picVal('picCon', 100) / 100, saturation: picVal('picSat', 100) / 100, gamma: picVal('picGam', 100) / 100, hue: picVal('picHue', 0) });
CHG.pic = el => {
  const k = el.dataset.k, [, , min, max] = PICADJ.find(p => p[0] === k);
  S.settings[k] = Number(el.value); save();
  el.style.setProperty('--val', (el.value - min) / (max - min) * 100 + '%');
  const lab = document.getElementById('pv-' + k); if (lab) lab.textContent = el.value + (k === 'picHue' ? '°' : '%');
  if (NATIVE) window.chrome.webview.postMessage(picMsg());
};
A['pic-reset'] = () => { for (const [k] of PICADJ) S.settings[k] = k === 'picHue' ? 0 : 100; save(); if (NATIVE) window.chrome.webview.postMessage(picMsg()); refresh(); };
const sSel = (k, label, opts, sub, dis) => sRow(label, sub, `<select class="sel" id="set-${k}" data-chg="set" data-k="${k}" aria-label="${t(label)}" ${dis ? 'disabled' : ''}>${opts.map(o => { const [v, l] = Array.isArray(o) ? o : [o, o]; return `<option value="${esc(v)}" ${String(S.settings[k]) === String(v) ? 'selected' : ''}>${esc(t(l))}</option>`; }).join('')}</select>`);
const sTxt = (k, label, sub, extra = '') => sRow(label, sub, `<span class="field" style="width:100%"><input id="set-${k}" data-chg="set" data-k="${k}" value="${esc(S.settings[k])}" aria-label="${t(label)}" ${extra}></span>`);
const CAT_BODY = {
  general: () => sSel('startup', 'When YOURINADVB starts', [['last', 'Play the last channel'], ['list', 'Open the channel list'], ['none', 'Do nothing']]) + (NATIVE ? sSw('autostart', 'Start with Windows') : '') + sSw('confirmExit', 'Ask before closing') + sTxt('parentalPin', 'Parental PIN', 'Used for locked channels.', 'type="password" inputmode="numeric" maxlength="8"'),
  devices: () => `${hasDevice() ? `<div class="stat" style="gap:6px"><div class="row nw"><b class="sp">${t('Simulated tuner (design preview)')}</b>${stateTag('warn', 'Simulated')}</div><span class="sub">${t('This entry is not hardware. Real cards appear here with the name and maker reported by the driver.')}</span></div>` : `<div class="empty">${ic('unplug')}<b>${t('No DVB devices found')}</b><span>${t('Connect a card and install its BDA driver, then detect again.')}</span><button class="btn sm" data-act="detect2">${ic('refresh')}${t('Detect again')}</button></div>`}
    <div class="set-h">${t('What a real card must report')}</div>
    <div class="tbl-wrap"><table class="tbl"><thead><tr><th>${t('Capability')}</th><th>${t('How YOURINADVB reads it')}</th><th>${t('Status')}</th></tr></thead><tbody>${[['DVB-S', 'Standard BDA tuning'], ['DVB-S2', 'Standard BDA tuning, plus maker extensions on some cards'], ['DVB-S2X', 'Only if the driver supports it'], ['DiSEqC 1.0 and 1.1', 'BDA or maker extension'], ['DiSEqC 1.2 and USALS', 'Maker extension on most cards'], ['Blind scan', 'Maker SDK on most cards'], ['Signal, SNR, BER', 'Whatever the driver reports']].map(([a, b]) => `<tr><td>${t(a)}</td><td style="white-space:normal">${t(b)}</td><td>${stateTag('idle', 'Not tested')}</td></tr>`).join('')}</tbody></table></div>`,
  satellite: () => sSel('lnbType', 'LNB type', ['Universal', 'Single', 'C-Band', 'Custom'], 'Choosing a type fills in its oscillator values. Polarization voltage and the 22 kHz tone follow the transponder and the switch frequency.') + sTxt('lof1', 'Low oscillator (MHz)', '', 'inputmode="numeric"') + sTxt('lof2', 'High oscillator (MHz)', '', 'inputmode="numeric"') + sTxt('lofSw', 'Switch frequency (MHz)', 'Use 0 for an LNB with one oscillator.', 'inputmode="numeric"'),
  diseqc: () => `${sSel('diseqc', 'DiSEqC mode', ['None', '1.0', '1.1', '1.2'], 'Ports and motor positions are set per satellite in Satellite Manager.')}
    <div class="set-h">${t('Move dish')}</div><div class="row">${[['West', 'Move west'], ['Stop', 'Stop motor'], ['East', 'Move east'], ['Reference', 'Go to reference'], ['Store', 'Store position']].map(([k, l]) => `<button class="btn sm" data-act="motor" data-v="${l}" ${hasDevice() ? '' : 'disabled'}>${t(l)}</button>`).join('')}</div>${hasDevice() ? '' : `<p class="hint">${t('Motor commands need a connected tuner.')}</p>`}`,
  playback: () => (NATIVE ? engineSettings() + sTxt('snapFolder', 'Screenshot folder', 'Empty: Pictures\\YOURINADVB. Press S or the camera button on the player bar.', 'dir="ltr" placeholder="Pictures\\YOURINADVB"') : '') + sSw('hwAccel', 'Hardware decoding when available', 'Applies from the next channel change.') + sTxt('buffer', 'Stream buffer (ms)', 'From 100 to 5000. Higher is steadier, lower changes channel faster. Applies from the next channel change.', 'inputmode="numeric"') + sSw('reconnect', 'Reconnect after signal loss') + sTxt('reconnectSec', 'Retry every (seconds)', '', 'inputmode="numeric"') + (NATIVE ? sSw('streamWatch', 'Restart the tuner when data stops', 'Some drivers stay locked but stop sending the stream. After 10 seconds without data the transponder is tuned again, at most 3 times in 10 minutes.') : '') + (NATIVE ? extPlayerSettings() : ''),
  osd: () => sTxt('copyTpl', 'Channel info pattern', 'Used by Copy channel info in Stream information. Fields: {name} {provider} {sat} {freq} {pol} {sr} {std} {mod} {fec} {sid} {vpid} {apid} {tsid} {onid} {crypt} {lcn}', `dir="ltr" placeholder="${esc(COPY_TPL_DEFAULT)}"`) + `<div class="ib-sample">${ic('info')}<span>${t('The info bar appears over the picture when you change channel. Press I to show or hide it.')}</span></div>`
    + sSw('osdZap', 'Show on channel change') + sSel('osdSec', 'Show for', [['3', '3 seconds'], ['5', '5 seconds'], ['8', '8 seconds'], ['12', '12 seconds'], ['0', 'Until I hide it']])
    + sSel('osdStyle', 'Design', [['nova', 'Neon (purple glow)'], ['glass', 'Glass (see-through)'], ['classic', 'Gold (black and gold)'], ['light', 'Light (white and blue)'], ['minimal', 'Slim (one line)'], ['enigma2', 'Enigma2 (like a receiver skin)']], 'Applies to the info bar over the picture at once.')
    + sSel('osdSize', 'Size', [['compact', 'Small'], ['normal', 'Medium'], ['large', 'Large']], 'The bar always goes from edge to edge of the picture; the size sets how tall it is.') + sSw('osdMouse', 'Show when the mouse moves over the picture')
    + `<div class="row"><button class="btn sm" data-act="osd-test" ${hasDevice() && S.channels.length ? '' : 'disabled'}>${ic('eye')}${t('Show it now')}</button></div>`,
  audio: () => (NATIVE ? sSel('stereo', 'Audio channels', [['stereo', 'Stereo'], ['left', 'Left channel only'], ['right', 'Right channel only'], ['reverse', 'Left and right swapped']], 'Some feeds carry a different language or commentary on each side. Applies at once.') : '') + sSel('audioLang', 'Preferred audio language', [['Default', 'As the channel sends it'], 'Arabic', 'English', 'French'], 'LibVLC picks this language when the channel has it. Applies from the next channel change.') + `<p class="hint">${t('Audio delay is set per channel from the player (Audio and subtitles button) and saved with the channel.')}</p>`,
  video: () => sSel('deinterlace', 'Deinterlacing', ['Auto', 'Off', 'Bob', 'Yadif', ['Yadif2x', 'Yadif 2x (double frame rate, for sports)']], 'Applies from the next channel change.') + (NATIVE ? pictureSettings() : '') + sSel('aspect', 'Default aspect ratio', ['Fill', '16:9', '4:3', '21:9']) + sSel('subLang', 'Preferred subtitles', ['Off', 'Arabic', 'English', 'French'], 'LibVLC picks this subtitle language when the channel has it.')
    + (NATIVE ? `<div class="set-h">${t('Subtitle text')}</div>` + sSel('subSize', 'Subtitle size (%)', ['75', '100', '125', '150', '200'])
      + sSel('subMargin', 'Subtitle position', [['0', 'At the bottom'], ['40', 'A little higher'], ['90', 'Higher']])
      + sSel('subEnc', 'Subtitle file encoding', [['', 'Automatic (UTF-8)'], ['Windows-1256', 'Arabic (Windows-1256)'], ['Windows-1252', 'Western (Windows-1252)']], 'For SRT files that show wrong letters. Size, position and encoding apply from the next start of YOURINADVB, for text subtitles (SRT and similar); picture subtitles from the broadcast keep their own size.') : ''),
  cam: () => `<p class="hint">${t('Descrambling works through MD-API plugins and FFDecsa.dll (CAM page). YOURINADVB itself does not connect to card-sharing servers.')}</p><div class="row"><button class="btn sm" data-act="go" data-v="cam">${t('Open CAM Manager')}</button></div>`,
  biss: () => `<div class="row"><button class="btn sm" data-act="go" data-v="biss">${t('Open BISS Manager')}</button></div>`,
  recording: () => (NATIVE ? sRow('Recording folder', S.settings.recFolder, `<button class="btn sm" data-act="pick-folder" data-v="recFolder">${ic('folder')}${t('Choose')}</button>`, true) : sTxt('recFolder', 'Recording folder', 'The desktop app opens a folder picker here.', 'dir="ltr"')) + sRow('File format', 'The transport stream is saved as received.', '<b class="ltr">TS</b>', true) + sTxt('recPad', 'Start early (minutes)', '', 'inputmode="numeric"') + sTxt('recPost', 'End late (minutes)', '', 'inputmode="numeric"') + sSw('recEpgName', 'Name files from the program guide'),
  epg: () => sSel('epgSource', 'Listings source', ['Broadcast (EIT)', 'XMLTV file', 'XMLTV address'], 'Broadcast listings are read from the tuned transponder. Many satellites also carry the guide for other transponders.')
    + sSel('epgLang', 'Preferred listing language', [['ara,eng,fre,fra', 'Arabic'], ['eng,ara,fre,fra', 'English'], ['fre,fra,ara,eng', 'French']])
    + (typeof TR_LANGS !== 'undefined' ? sSel('epgTr', 'Translate the guide into', TR_LANGS, 'Titles in the guide and the info bar are translated into this language. The original shows until the translation arrives. Needs internet, Windows app only.') : '')
    + sTxt('epgUrl', 'XMLTV address', 'Use a source you are allowed to use. Gzip files work too.', 'dir="ltr" placeholder="https://"') + sTxt('epgDays', 'Days to keep', '', 'inputmode="numeric"') + sSel('epgUpdate', 'Update listings', ['While tuned', 'On a schedule', 'Manually'])
    + `<div class="row"><button class="btn sm" data-act="epg-xmltv-url">${ic('download')}${t('Load from address')}</button><button class="btn sm" data-act="epg-xmltv-file">${ic('upload')}${t('Load XMLTV file')}</button><button class="btn sm danger" data-act="epg-clear">${ic('trash')}${t('Clear listings')}</button></div>`,
  picons: () => `<div class="set-h">${t('Download logos from the internet')}</div>`
    + sSel('piconSource', 'Logo source', [['picons', 'picons project (GitHub)'], ['custom', 'My own server']], 'YOURINADVB matches each channel by its service reference, then by its name.')
    + (S.settings.piconSource === 'custom' ? sTxt('piconCustom', 'Address pattern', 'Use {srp} for the Enigma2 picon name (1_0_19_...), {snp} for the simplified name, {name} for the channel name.', 'dir="ltr" placeholder="https://example.com/picon/{srp}.png"')
      : sTxt('piconBase', 'Project address', 'Change only if you use a copy of the picons project.', 'dir="ltr"') + sSel('piconStyle', 'Logo style', [['default', 'Default'], ['light', 'Light (for dark backgrounds)'], ['dark', 'Dark (for light backgrounds)']]))
    + sSw('piconAuto', 'Download logos for new channels after a scan')
    + `<div class="row"><button class="btn sm primary" data-act="pic-online" ${chans().length ? '' : 'disabled'}>${ic('download')}${t('Download missing logos')}</button><button class="btn sm" data-act="pic-index">${ic('refresh')}${t('Refresh logo index')}</button><button class="btn sm" data-act="pic-site">${ic('globe')}${t('Open the picons website')}</button></div>`
    + `<div class="set-h">${t('Logo files')}</div>`
    + (NATIVE ? sRow('Logo folder', 'Downloaded logos are kept here and reused, so a logo is downloaded once.', `<button class="btn sm" data-act="pic-folder">${ic('folder')}${t('Open folder')}</button><button class="btn sm danger" data-act="pic-clear">${ic('trash')}${t('Clear logo cache')}</button>`, true) : '')
    + `<div class="row"><button class="btn sm" data-act="go" data-v="picons">${t('Open Picon Manager')}</button></div>`,
  themes: () => `<p class="sub">${t('Themes live in their own screen so you can preview them across the app.')}</p><div class="row"><button class="btn sm" data-act="go" data-v="skins">${t('Open Skins & Themes')}</button></div>`,
  storage: () => sRow('Database file', 'Channels, satellites and settings. A copy is made before each schema upgrade.', `<span class="ltr mono" style="font-size:12px">%LOCALAPPDATA%\\YOURINADVB\\nova.db</span>${NATIVE ? `<button class="btn sm" data-act="open-data">${ic('folder')}${t('Open folder')}</button>` : ''}`, true) + sTxt('logDays', 'Keep logs for (days)', 'Older log files are deleted.', 'inputmode="numeric"'),
  backup: () => `<p class="sub">${t('Create and restore backups from the Backup & Restore screen.')}</p><div class="row"><button class="btn sm" data-act="go" data-v="backup">${t('Open Backup & Restore')}</button></div>`,
  language: () => sRow('Language', 'Arabic switches the app to right-to-left.', `<select class="sel" id="set-lang" data-chg="lang" aria-label="${t('Language')}"><option value="en" ${S.lang === 'en' ? 'selected' : ''}>English</option><option value="ar" ${S.lang === 'ar' ? 'selected' : ''}>العربية</option></select>`),
};
SCREENS.preferences = () => `<div class="page">${pageHead('gear', 'Settings', 'Changes save as you make them.', `<button class="btn" data-act="set-reset">${ic('undo')}${t('Reset this section')}</button>`)}
  <div class="panes" style="grid-template-columns:232px minmax(0,1fr)"><section class="card pane"><nav class="set-nav scroll" aria-label="${t('Settings')}">${CATS.map(([k, i, l]) => `<button data-act="set-cat" data-v="${k}" aria-current="${setCat === k}">${ic(i)}<span>${t(l)}</span></button>`).join('')}</nav></section>
    <section class="card pane scroll"><div class="card-head"><h2>${t(CATS.find(c => c[0] === setCat)[2])}</h2></div>${CAT_BODY[setCat]()}</section></div></div>`;
A['set-cat'] = el => { setCat = el.dataset.v; refresh(); };
const LNB_PRESET = { Universal: [9750, 10600, 11700], Single: [10600, 10600, 0], 'C-Band': [5150, 5150, 0] };
CHG.set = el => {
  const k = el.dataset.k; S.settings[k] = el.type === 'checkbox' ? el.checked : el.value;
  if (k === 'aspect') S.player.aspect = el.value;
  if (k === 'lnbType' && LNB_PRESET[el.value]) { [S.settings.lof1, S.settings.lof2, S.settings.lofSw] = LNB_PRESET[el.value]; refresh(); }
  if (k === 'lof1' || k === 'lof2' || k === 'lofSw') S.settings.lnbType = 'Custom';
  if (NATIVE && k === 'stereo') window.chrome.webview.postMessage({ cmd: 'stereo', mode: el.value });
  if (NATIVE && k === 'autostart') window.chrome.webview.postMessage({ cmd: 'autostart', on: el.checked });
  if (NATIVE && k === 'logDays' && Number(el.value) >= 1) window.chrome.webview.postMessage({ cmd: 'logDays', days: Math.round(Number(el.value)) });
  save();
  if (k === 'piconSource' || k === 'epgSource') refresh();
  if (k === 'epgSource' || k === 'epgLang') settingsChanged?.(k);
  if (k.startsWith('osd') && typeof ibOn === 'function' && ibOn()) ibRender();
};
/* Hook for the Windows app: some settings go to the engine at once. */
let settingsChanged = null;
A['osd-test'] = () => { go('live'); setTimeout(() => ibShow(), 60); };
CHG.lang = el => { S.lang = el.value; save(); renderAll(); };
A['open-data'] = () => window.chrome?.webview?.postMessage({ cmd: 'openFolder', key: 'data' });
A.motor = el => toast(`${t(el.dataset.v)}: ${t('simulated, no motor is connected')}`, 'warn');
A.detect2 = async () => { toast(t('No tuner found. This preview cannot reach hardware.'), 'warn'); };
A['set-reset'] = () => {
  const def = seedState().settings, html = CAT_BODY[setCat]();
  const keys = [...html.matchAll(/data-k="(\w+)"/g)].map(m => m[1]);
  keys.forEach(k => { S.settings[k] = def[k]; });
  save(); refresh(); toast(t('Section reset'), 'good');
};

/* ---------- Backup ---------- */
const BK = { settings: true, channels: true, sats: true, favorites: true, themes: true, picons: false };
const BK_ITEMS = [['settings', 'Settings', 'All preferences, without passwords.'], ['channels', 'Channels', 'List, order, names, locks.'], ['sats', 'Satellites and transponders', 'Your full satellite database.'], ['favorites', 'Favorites', 'Groups and their channels.'], ['themes', 'Themes', 'Current look and installed themes.'], ['picons', 'Picons', 'Logos you added. Can be large.']];
function buildBackup(scope) {
  const d = { app: 'YOURINADVB', kind: 'backup', version: 1, at: new Date().toISOString(), scope: Object.keys(scope).filter(k => scope[k]) };
  if (scope.settings) { d.settings = { ...S.settings }; delete d.settings.parentalPin; d.layout = S.layout; d.lang = S.lang; }
  if (scope.channels) d.channels = S.channels;
  if (scope.sats) d.sats = S.sats;
  if (scope.favorites) d.groups = S.groups;
  if (scope.themes) { d.theme = S.theme; d.customThemes = S.customThemes || []; }
  if (scope.picons) d.picons = S.picons;
  return d;
}
SCREENS.backup = () => `<div class="page">${pageHead('disk', 'Backup & Restore', 'Keep a copy of your setup or move it to another computer.', `<button class="btn" data-act="bk-restore">${ic('restore')}${t('Restore from file')}</button><button class="btn primary" data-act="bk-make">${ic('archive')}${t('Create backup')}</button>`)}
  <div class="panes" style="grid-template-columns:minmax(0,1fr) minmax(0,1fr)">
    <section class="card pane scroll"><div class="card-head">${ic('layers')}<h2>${t('What to include')}</h2></div>${BK_ITEMS.map(([k, l, s]) => `<div class="set-row"><div><b>${t(l)}</b><small>${t(s)}</small></div><label class="switch"><input id="bk-${k}" type="checkbox" data-chg="bk" data-k="${k}" ${BK[k] ? 'checked' : ''} aria-label="${t(l)}"><i></i></label></div>`).join('')}
      <div class="note">${ic('shield')}<div>${t('Backups leave out server passwords and the parental PIN. BISS keys are left out too, so export them separately if you need them.')}</div></div></section>
    <section class="card pane"><div class="card-head">${ic('restore')}<h2>${t('Backups made here')}</h2></div><div class="scroll" style="display:grid;gap:2px;align-content:start">
      ${S.backups.map(b => `<div class="list-item">${ic('archive')}<div><b>${fmtDayShort(b.at)} <span class="ltr">${fmtTime(b.at)}</span></b><small>${b.scope.map(x => t(BK_ITEMS.find(i => i[0] === x)?.[1] || x)).join(', ')}</small></div><button class="icon-btn" data-act="bk-down" data-v="${b.id}" aria-label="${t('Export')}" data-tip="${t('Export')}">${ic('download')}</button><button class="icon-btn" data-act="bk-del" data-v="${b.id}" aria-label="${t('Delete')}" data-tip="${t('Delete')}">${ic('trash')}</button></div>`).join('') || `<div class="empty">${ic('archive')}<span>${t('No backups yet.')}</span></div>`}</div>
      ${NATIVE ? '' : `<div class="row"><span class="sp"></span><button class="btn sm danger" data-act="bk-reset">${ic('trash')}${t('Reset all preview data')}</button></div>`}</section></div>
  ${NATIVE ? `<section class="card pane" style="flex:none"><div class="card-head">${ic('disk')}<h2>${t('Database copies')}</h2><span class="sp"></span><button class="btn sm" data-act="db-now">${ic('archive')}${t('Copy now')}</button><button class="btn sm" data-act="db-folder">${ic('folder')}${t('Open folder')}</button></div>
    <p class="hint">${t('YOURINADVB copies its database once a day, before an upgrade and before a restore, and keeps the last ten copies. Restoring puts a copy back into the database; nothing is deleted.')}</p>
    <div style="display:grid;gap:2px">${DBK.list === null ? `<div class="hint">${t('Loading...')}</div>` : DBK.list.map(b => `<div class="list-item">${ic('archive')}<div><b>${fmtDayShort(b.at)} <span class="ltr">${fmtTime(b.at)}</span></b><small class="ltr" style="text-align:start">${esc(b.name)} · ${(b.size / 1024).toFixed(0)} KB</small></div><button class="btn sm" data-act="db-restore" data-v="${esc(b.name)}">${ic('restore')}${t('Restore')}</button></div>`).join('') || `<div class="empty">${ic('disk')}<span>${t('No copies yet.')}</span></div>`}</div></section>` : ''}</div>`;
CHG.bk = el => { BK[el.dataset.k] = el.checked; };
/* Database copies made by the Windows app */
const DBK = { list: null, folder: '' };
SCREENS.backup.mount = () => { if (NATIVE && DBK.list === null) window.chrome.webview.postMessage({ cmd: 'dbBackups' }); };
if (NATIVE) window.chrome.webview.addEventListener('message', e => {
  const m = e.data;
  if (m.evt === 'dbBackups') { DBK.list = m.list || []; DBK.folder = m.folder || ''; if (S.view === 'backup') refresh(); }
  else if (m.evt === 'dbRestoreFailed') toast(`${t('The copy could not be restored. Your database was not changed.')} (${m.message || ''})`, 'bad');
});
A['db-now'] = () => window.chrome.webview.postMessage({ cmd: 'dbBackupNow' });
A['db-folder'] = () => { if (DBK.folder) window.chrome.webview.postMessage({ cmd: 'openFolder', path: DBK.folder }); };
A['db-restore'] = el => confirmBox({ title: t('Restore this database copy?'), msg: t('Channels, satellites, settings and the guide go back to how they were in that copy. The current state is copied first, so this can be undone.'), yes: t('Restore'), onYes: () => {
  clearTimeout(saveTimer); save = () => {};        /* nothing from this page may be written after the restore */
  window.chrome.webview.postMessage({ cmd: 'dbRestore', name: el.dataset.v });
  toast(t('Restoring...'));
} });
A['bk-make'] = () => {
  if (!Object.values(BK).some(Boolean)) { toast(t('Choose at least one item.'), 'warn'); return; }
  const d = buildBackup(BK), name = `nova-backup-${d.at.slice(0, 10)}.json`;
  S.backups.unshift({ id: uid('bk'), at: d.at, scope: d.scope, snapshot: BK.picons ? null : d });
  save(); refresh(); toast(t('Backup created'), 'good'); saveFile(name, JSON.stringify(d, null, 2));
};
A['bk-down'] = el => { const b = S.backups.find(x => x.id === el.dataset.v), d = b.snapshot || buildBackup(Object.fromEntries(b.scope.map(k => [k, true]))); saveFile(`nova-backup-${b.at.slice(0, 10)}.json`, JSON.stringify(d, null, 2)); };
A['bk-del'] = el => { S.backups = S.backups.filter(x => x.id !== el.dataset.v); save(); refresh(); };
function applyBackup(d) {
  if (d.settings) { S.settings = { ...S.settings, ...d.settings }; if (d.layout) S.layout = { ...S.layout, ...d.layout }; if (d.lang) S.lang = d.lang; }
  if (Array.isArray(d.channels)) { S.channels = d.channels; if (!chById(S.player.ch)) S.player.ch = S.channels[0]?.id; }
  if (Array.isArray(d.sats)) { S.sats = d.sats; S.selSat = S.sats[0]?.id; }
  if (Array.isArray(d.groups)) S.groups = d.groups;
  if (d.theme) { S.theme = { ...S.theme, ...d.theme }; S.customThemes = d.customThemes || []; }
  if (d.picons) S.picons = d.picons;
  save(); renderAll();
}
A['bk-restore'] = async () => {
  const [f] = await pickFiles('.json,application/json'); if (!f) return;
  try {
    const d = JSON.parse(await readText(f));
    if (!['YOURINADVB', 'MouadDVB', 'NOVA DVB Studio'].includes(d.app) || d.kind !== 'backup') throw new Error('shape');
    confirmBox({ title: t('Restore this backup?'), msg: `${t('This replaces:')} ${d.scope.map(x => t(BK_ITEMS.find(i => i[0] === x)?.[1] || x)).join(', ')}`, yes: t('Restore'), onYes: () => { applyBackup(d); toast(t('Backup restored'), 'good'); } });
  } catch (e) { toast(t('That file is not a YOURINADVB backup.'), 'bad'); }
};
A['bk-reset'] = () => confirmBox({ title: t('Reset all preview data?'), msg: t('Everything you changed in this preview returns to the starting sample data.'), yes: t('Reset'), onYes: () => { const mode = S.mode; S = seedState(); S.mode = mode; S.view = 'backup'; preview = null; liveBuilt = false; $('#view-live').innerHTML = ''; save(); renderAll(); toast(t('Preview data reset'), 'good'); } });
