/* YOURINADVB interface changes on top of NOVA DVB Studio: a cleaner live view, the signal panel on demand,
   and keyboard and mouse control of the picture. */

/* The side menu and the cards beside and under the picture (Signal, guide, quick tools) are off by default:
   their functions are in the top bar, in the player's Signal and Record buttons and in Settings.
   Customize layout brings them back. Done once. */
NAV.splice(NAV.findIndex(x => x[0] === 'satellites') + 1, 0, ['scan', 'dish', 'Scan']);
NAV.splice(NAV.findIndex(x => x[0] === 'recordings') + 1, 0, ['ipaudio', 'radio', 'IP Audio']);
if (!S.layoutV2) {
  S.layout.signal = false; S.layout.epg = false; S.layout.tools = false;
  S.layout.sidebar = false;                         /* the top bar has the same sections */
  /* NOVA's default buffer (400 ms) was never used before; 1000 ms keeps 4K and busy transponders steadier */
  if (Number(S.settings.buffer) === 400) S.settings.buffer = 1000;
  S.layoutV2 = true;
  save();
}

/* YOURINADVB 1.1 raised the buffer to 1000 ms, which made every channel change about half a second slower.
   500 ms is the new default (the buffer is in Settings, Playback, for a channel that stutters). Once. */
if (!S.settings.bufV3) { if (Number(S.settings.buffer) === 1000) S.settings.buffer = 500; S.settings.bufV3 = true; }

/* Signal & Tuner as a pop-up from the player; its figures keep updating while it is open. */
A['sig-pop'] = el => openPop(el, `<div class="sig-pop">${signalHTML()}</div>`);

/* Settings, DVB Devices: the same live signal figures, so they stay reachable with the cards hidden. */
{
  const baseDevices = CAT_BODY.devices;
  CAT_BODY.devices = () => `${baseDevices()}<div class="set-h">${t('Signal & Tuner')}</div><div class="card" style="padding:12px">${signalHTML()}</div>`;
}

/* Keyboard: + and - change the volume, Page Up / Page Down change channel (besides the arrow keys). */
const volStep = d => {
  const p = S.player;
  p.vol = clamp(p.vol + d, 0, 100);
  if (p.vol > 0 && d > 0) p.muted = false;
  save();
  if (NATIVE) { window.chrome.webview.postMessage({ cmd: 'volume', value: p.vol }); window.chrome.webview.postMessage({ cmd: 'mute', value: p.muted }); }
  if (S.view === 'live') renderPlayer();
  toast(`${t('Volume')}: ${p.vol}%`);
};
const playerKey = key => {
  if (key === '+' || key === '=' || key === 'Add') volStep(5);
  else if (key === '-' || key === '_' || key === 'Subtract') volStep(-5);
  else if (key === 'PageDown') A['ch-step']({ dataset: { v: 1 } });
  else if (key === 'PageUp') A['ch-step']({ dataset: { v: -1 } });
  else return false;
  return true;
};
document.addEventListener('keydown', e => {
  if (e.target.matches?.('input,select,textarea') || modals.length || S.view !== 'live') return;
  if (playerKey(e.key)) e.preventDefault();
});
/* Mouse wheel over the picture changes the volume. */
document.addEventListener('wheel', e => {
  if (S.view !== 'live' || !e.target.closest?.('#stage') || e.target.closest?.('.controls')) return;
  e.preventDefault();
  volStep(e.deltaY < 0 ? 5 : -5);
}, { passive: false });

/* In the Windows app the picture is a separate native window: it sends its keys and wheel here. */
if (NATIVE) {
  window.chrome.webview.addEventListener('message', e => {
    const m = e.data;
    if (m.evt === 'videoWheel') volStep(m.delta > 0 ? 5 : -5);
    else if (m.evt === 'videoKey') {
      if (modals.length) return;
      const k = m.key;
      if (playerKey(k)) return;
      if (k === 'Up' || k === 'Down') A['ch-step']({ dataset: { v: k === 'Down' ? 1 : -1 } });
      else if (k === 'M') A['toggle-mute']();
      else if (k === 'F' || k === 'Enter') A.fullscreen();
      else if (k === 'Space') A['toggle-play']();
      else if (k === 'I') A.infobar?.();
    }
  });
}
