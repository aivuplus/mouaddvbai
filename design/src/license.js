/* Trial and license (the Windows app asks the YOURINADVB license server; see license-server/).
   The app itself refuses to play without a valid trial or license (MainWindow.LicenseBlocked); this page shows
   the state, takes a license key and gives the owner's contact. User data is never touched by an expiry. */
const OWNER = { name: 'Mouad', copyright: '© Mouad — All Rights Reserved', telegram: 'https://t.me/Kingsharing1', handle: '@Kingsharing1' };
const LIC = { configured: false, allowed: true, state: 'checking', ends: null, daysLeft: null, offline: false, key: '', machine: '', machineFull: '', okSession: false, warned: false, busy: false };

const LIC_TEXT = {
  trial: 'Free trial', licensed: 'Licensed', expired: 'Trial or license ended', revoked: 'License cancelled', blocked: 'This PC is blocked',
  needs_online: 'Internet needed to check the license', clock: 'The PC clock was set back', offline_grace: 'First start without internet',
  checking: 'Checking…', unconfigured: 'Licensing is not set up in this build',
};
const licLabel = () => t(LIC_TEXT[LIC.state] || LIC.state);
const licEnds = () => (LIC.ends ? new Date(LIC.ends * 1000).toLocaleDateString(locale(), { day: '2-digit', month: 'long', year: 'numeric' }) : '');

function licenseBody(compact = false) {
  const st = LIC.state;
  const tone = LIC.allowed ? (st === 'licensed' ? 'good' : 'warn') : 'bad';
  return `<div class="lic">
    <div class="row nw"><span class="state ${tone}">${esc(licLabel())}</span>${LIC.offline ? `<span class="sub">${t('(saved answer, offline)')}</span>` : ''}</div>
    ${LIC.ends && LIC.allowed ? `<p>${t(st === 'licensed' ? 'License valid until' : 'Trial ends on')} <b>${esc(licEnds())}</b>${LIC.daysLeft != null ? ` · ${LIC.daysLeft} ${t('days left')}` : ''}</p>` : st === 'licensed' ? `<p>${t('License without end date')}</p>` : ''}
    ${st === 'clock' ? `<p class="hint">${t('Set the correct date and time in Windows, connect to the internet, then press Check again.')}</p>` : ''}
    ${st === 'needs_online' ? `<p class="hint">${t('Connect this PC to the internet once, then press Check again.')}</p>` : ''}
    ${LIC.configured ? `<label class="field"><span>${t('License key')}</span><input id="lic-key" dir="ltr" placeholder="MDVB-XXXXX-XXXXX-XXXXX-XXXXX" autocomplete="off" spellcheck="false"></label>
    <div class="row"><button class="btn primary" data-act="lic-activate" ${LIC.busy ? 'disabled' : ''}>${ic('key')}${t('Activate')}</button><button class="btn" data-act="lic-check" ${LIC.busy ? 'disabled' : ''}>${ic('refresh')}${t('Check again')}</button></div>` : ''}
    ${LIC.machine ? `<div class="row nw lic-mid"><span class="sub">${t('PC id')}</span><b class="ltr mono">${esc(LIC.machine)}</b><button class="btn sm" data-act="lic-copy">${ic('copy')}${t('Copy')}</button></div>
    <p class="hint">${t('To buy a license or extend the trial, send this PC id to the owner on Telegram.')}</p>` : ''}
    <div class="row"><button class="btn" data-act="lic-telegram">${ic('link')}Telegram ${esc(OWNER.handle)}</button></div>
    ${compact ? '' : `<p class="hint">${t('Your channels, subscriptions and settings stay on this PC whatever the license state.')}</p>`}
    <p class="lic-copy">${esc(OWNER.copyright)}</p></div>`;
}

/* The full screen that appears when the trial or license is over (at start; never in the middle of watching). */
function licenseGate() {
  if ($('#lic-gate')) { $('#lic-gate .lic-slot').innerHTML = licenseBody(); return; }
  const el = document.createElement('div');
  el.id = 'lic-gate'; el.className = 'lic-gate'; el.setAttribute('role', 'dialog'); el.setAttribute('aria-modal', 'true');
  el.innerHTML = `<div class="lic-card"><div class="lic-brand">${typeof DISH === 'string' ? DISH : ''}<b>YOURINADVB</b></div>
    <h2>${t(LIC.state === 'expired' ? 'The free trial has ended' : 'A license is needed')}</h2>
    <div class="lic-slot">${licenseBody()}</div></div>`;
  document.body.append(el);
}
function licenseGateClose() { $('#lic-gate')?.remove(); }

function licenseRefreshViews() {
  if ($('#lic-gate')) { if (LIC.allowed) licenseGateClose(); else licenseGate(); }
  const box = $('#lic-box'); if (box) box.innerHTML = licenseBody(true);
  renderStatus();
}

if (NATIVE) {
  window.chrome.webview.addEventListener('message', e => {
    const m = e.data;
    if (m.evt === 'license') {
      Object.assign(LIC, { configured: !!m.configured, allowed: !!m.allowed, state: m.state, ends: m.ends ?? null, daysLeft: m.daysLeft ?? null, offline: !!m.offline, key: m.key || '', machine: m.machine || '', machineFull: m.machineFull || '' });
      if (LIC.allowed && LIC.state !== 'checking') LIC.okSession = true;
      if (!LIC.allowed && !LIC.okSession && LIC.state !== 'checking') licenseGate();
      if (LIC.allowed && LIC.state === 'trial' && LIC.daysLeft != null && LIC.daysLeft <= 7 && !LIC.warned) {
        LIC.warned = true;
        toast(`${t('Free trial')}: ${LIC.daysLeft} ${t('days left')}. ${t('Contact the owner on Telegram for a license.')}`, 'warn');
      }
      if (!LIC.allowed && LIC.okSession && !LIC.warned) { LIC.warned = true; toast(t('The trial or license has ended. You can keep watching now; a license key will be needed at the next start.'), 'warn'); }
      licenseRefreshViews();
    } else if (m.evt === 'licenseRequired') {
      licenseGate();
    } else if (m.evt === 'licenseResult') {
      LIC.busy = false;
      const err = { invalid_key: 'This license key is not valid.', other_device: 'This key is already used on another PC. A device change request was sent to the owner.', revoked: 'This license key was cancelled.', offline: 'The license server cannot be reached. Check the internet connection.', signature: 'The answer did not come from the YOURINADVB license server.', unconfigured: 'Licensing is not set up in this build' }[m.error];
      toast(m.ok ? t('License activated. Thank you!') : t(err || 'The key could not be activated.'), m.ok ? 'good' : 'bad');
      licenseRefreshViews();
    }
  });
}
A['lic-activate'] = () => {
  const key = ($('#lic-key')?.value || '').trim().toUpperCase();
  if (!/^MDVB(-[A-Z2-9]{5}){4}$/.test(key)) { toast(t('This license key is not valid.'), 'bad'); return; }
  LIC.busy = true; licenseRefreshViews();
  window.chrome?.webview?.postMessage({ cmd: 'licenseActivate', key });
};
A['lic-check'] = () => { window.chrome?.webview?.postMessage({ cmd: 'licenseCheck' }); toast(t('Checking…')); };
A['lic-copy'] = () => { navigator.clipboard?.writeText(LIC.machineFull || LIC.machine).then(() => toast(t('Copied'), 'good'), () => toast(LIC.machineFull || LIC.machine)); };
A['lic-telegram'] = () => { if (NATIVE) window.chrome.webview.postMessage({ cmd: 'openUrl', url: OWNER.telegram }); else window.open(OWNER.telegram, '_blank', 'noopener'); };

/* Settings: License; About: copyright and owner */
CATS.splice(CATS.findIndex(c => c[0] === 'language') + 1, 0, ['license', 'key', 'License']);
CAT_BODY.license = () => `<div class="card" style="padding:14px" id="lic-box">${licenseBody(true)}</div>
  <div class="set-h">${t('About YOURINADVB')}</div><div class="card" style="padding:14px"><p><b>YOURINADVB</b> — ${t('by')} ${OWNER.name}</p><p>${esc(OWNER.copyright)}</p><p><a href="#" data-act="lic-telegram">${OWNER.telegram}</a></p></div>`;
{
  const baseAbout = A.about;
  A.about = () => {
    baseAbout?.();
    const body = [...document.querySelectorAll('.modal .modal-body')].at(-1);
    body?.insertAdjacentHTML('beforeend', `<div class="lic-about"><p><b>${t('License')}:</b> ${esc(licLabel())}${LIC.ends && LIC.allowed ? ` · ${esc(licEnds())}` : ''}</p><p>${esc(OWNER.copyright)}</p><p><a href="#" data-act="lic-telegram">Telegram ${OWNER.handle}</a></p></div>`);
  };
}
/* the bottom bar shows the trial days and any license problem */
{
  const baseStatus = renderStatus;
  renderStatus = () => {
    baseStatus();
    if (!NATIVE || LIC.state === 'licensed' || LIC.state === 'checking' || LIC.state === 'unconfigured') return;
    const el = $('#status');
    const txt = LIC.allowed && LIC.state === 'trial' ? `${t('Free trial')}: ${LIC.daysLeft ?? '?'} ${t('days left')}` : licLabel();
    el?.insertAdjacentHTML('beforeend', `<button class="st-lic ${LIC.allowed ? '' : 'bad'}" data-act="lic-open">${ic('key')}<span>${esc(txt)}</span></button>`);
  };
}
A['lic-open'] = () => { go('preferences'); setCat = 'license'; refresh(); };
