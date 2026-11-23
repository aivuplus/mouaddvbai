# YOURINADVB

Satellite TV, IPTV and IP Audio for Windows 10 and 11 (64-bit), based on NOVA DVB Studio, with MD-API (AltDVB compatible) plugins and FFDecsa descrambling in a 32-bit engine process. See `docs/MDAPI-PLUGINS.md`.

| Folder | Contents |
| --- | --- |
| `design/` | Interface source, bundled into `src/NOVA.UI/wwwroot/index.html` by `python3 design/build.py` |
| `src/NOVA.Core` | Tuning model, DiSEqC, LNB, transport stream and service parsing |
| `src/NOVA.DVB` | BDA tuner graph, TBS driver extension, test-only mock tuner |
| `src/NOVA.DVB.Host` | The engine process (`engine\YOURINADVB.Engine.exe`, 32-bit), so a driver or plugin failure cannot freeze the app |
| `src/YOURINADVB.Plugins` | MD-API plugin host, PAT/PMT watcher, FFDecsa descrambling (ported from MouadSmartDVB) |
| `tests/YOURINADVB.PluginTests` | 32-bit tests of the plugin host with real native plugins |
| `tools/MdApiDiag` | Diagnostic MD-API plugin (no decryption), shipped in `Tools\MdApiDiag` |
| `src/NOVA.Media` | LibVLC playback |
| `src/NOVA.Database` | SQLite storage |
| `src/NOVA.UI` | Windows app: WPF window hosting the interface in WebView2 |
| `license-server/` | Trial and license server (Cloudflare Workers + D1) with the owner panel; see its README |
| `tests/` | Automated tests |
| `installer/` | Inno Setup script |

The GitHub workflow builds, tests and produces `YOURINADVB-Setup` and `YOURINADVB-portable`. See `docs/first-test-tbs6902.md`.

## YOURINADVB 1.3.0

© Mouad — All Rights Reserved · Telegram [@Kingsharing1](https://t.me/Kingsharing1)

- **IPTV**: the user's own M3U addresses or files and Xtream Codes subscriptions (passwords encrypted with
  Windows DPAPI, never in a log); Live TV, Movies, Series with seasons and episodes, Favorites, Search; only the
  sections a subscription has are shown; end date of the subscription.
- **Weather** in the top bar: MET Norway forecast for a city chosen in Settings (OpenStreetMap city search),
  kept for offline use.
- **Subtitles**: external SRT/ASS/VTT files, size, position and file encoding.
- **Themes** Modern, Cinema and Classic; **info bar designs** YOURINADVB, Glass, Classic receiver and Minimal.
- **Trial and license**: 3 months free, then a license key, checked by `license-server/` (signed answers,
  works offline for a while, no data is deleted, nothing stops in the middle of watching).
- IP Audio button in the bottom bar and the player, station picker, one sound at a time.
- Single-file exes, original icon, copyright in every file. Report: `MOUADDVB_MASTER_REPORT.md`.

## YOURINADVB 1.1.0

- **Rescan without duplicates**: services are identified by satellite + ONID + TSID + SID; only transponders
  scanned completely replace their results; favorites and renamed channels are kept; counts after each save.
- **IP Audio**: M3U / M3U8 station lists, a second sound-only player, TV sound muted while a station plays,
  stations linked to TV channels, automatic reconnect.
- **Audio delay per channel**, shown as applied only when LibVLC confirms it.
- Playback settings that reach LibVLC (hardware decoding, buffer, deinterlacing, preferred languages).
- Honest signal panel (driver values only, N/A for the rest), logo cache, database copies with restore.
- Reports: `CODEX_AUDIT.md`, `CODEX_FINAL_REPORT.md`. Interface tests: `python3 design/build.py && node tests/ui/run-all.cjs`.

## NOVA DVB Studio 0.3.0 base (inherited features)

- **Plugins**: a plugins folder (`%LOCALAPPDATA%\YOURINADVB\plugins` (JavaScript plugins; MD-API DLL plugins are separate, see `docs/MDAPI-PLUGINS.md`)), turned on and off in
  Settings, Plugins. Each plugin declares permissions; NOVA asks before turning on one that runs programs
  or accepts network connections. Guide for writing one: `docs/JS-ADDONS.md` (also placed in the folder).
- Built-in plugins: **Extra guide sources** (XMLTV), **Stream to the network** (`/live.ts` with only the
  channel on screen, `/transponder.ts`), **Phone remote** (web page with PIN), **After recording**
  (MP4 copy with FFmpeg, or your own program).
- The info bar is smaller: by default under half the picture width. Sizes: small, medium, large.
- The installer allows NOVA through Windows Firewall on private networks.

## NOVA DVB Studio 0.2.0 (inherited)

- **Info bar** over the picture on every channel change: logo, number and name, clock and date, now and
  next with progress and minutes left, satellite and transponder, SNR and AGC, HD / FHD / 4K, codec,
  aspect and size, audio, subtitle and teletext buttons. In the app it is a transparent window above the
  video window (`OsdWindow.cs`), so it can sit on the native picture.
- **Program guide from the broadcast**: the engine reads EIT while tuned (`SiMonitor`), in the preferred
  language, and keeps it in the database. XMLTV files and addresses (gzip too) also work.
- **Channel logos from the internet**: the picons project (github.com/picons/picons), matched by service
  reference (`SID_TSID_ONID_NAMESPACE`) and then by name, or your own server with an address pattern.
  SVG logos are stored as PNG so the info bar window can draw them.
- **Scheduled recordings** start, stop and repeat by themselves while NOVA is open.
- **Network search**: a scan can read the NIT and add the transponders it lists.
- Teletext, audio track and subtitle switching from the info bar or the keyboard.

Not included: blind scan (needs the TBS SDK). YOURINADVB adds descrambling only through MD-API plugins that the user supplies
(see `docs/MDAPI-PLUGINS.md`); it does not contain keys or connect to servers itself.

Interface tests: `node tests/ui/run-all.cjs` (app mode against a fake engine; needs Playwright).
Third-party licences: LibVLC (LGPL), Lucide icons (ISC), Figtree, Outfit and IBM Plex Sans Arabic fonts (OFL).
Channel logos downloaded at run time come from the picons project and keep that project's terms.
