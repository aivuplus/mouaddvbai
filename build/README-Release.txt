YOURINADVB 1.3.0
© Mouad — All Rights Reserved
Telegram: @Kingsharing1 — https://t.me/Kingsharing1

Folder contents
  YOURINADVB.exe            the program (64-bit): interface, player, IPTV, IP Audio, weather
  engine\YOURINADVB.Engine.exe
                          the DVB engine (32-bit): tuner, DiSEqC, MD-API plugins, FFDecsa
  libvlc\                 the LibVLC player (do not remove)
  LAV\                    LAV Filters (optional DirectShow engine: Settings, Playback, Playback engine).
                          GNU GPL v2, source at https://github.com/Nevcairiel/LAVFilters . Deleting this
                          folder only removes that engine; LibVLC keeps playing.
  wwwroot\                the interface pages and fonts
  *.dll beside YOURINADVB.exe  native parts of Windows Presentation Foundation and WebView2
  Tools\MdApiDiag\        diagnostic plugin for MD-API problems
  StreamReader.dll        (not included, optional) CrazyCat's StreamReaderEx library, 32-bit. Copy it here
                          (with its StreamReader.ini) to use Settings, Tuner source, StreamReader: SNR in dB,
                          blind scan (BLScan2) and RF spectrum on cards it supports (TBS, TeVii and others).
  MDAPI-PLUGINS.md        how MD-API plugins are loaded

Your data
  Channels, settings, IPTV subscriptions (passwords encrypted for your Windows user), IP Audio stations,
  plugins and logs are kept in %LOCALAPPDATA%\YOURINADVB, not in this folder. Updating or uninstalling
  YOURINADVB keeps them.

Requirements
  Windows 10 or 11 (64-bit), Microsoft Edge WebView2 Runtime (included in Windows 11), a DVB-S/S2 card
  with a BDA driver for satellite TV (IPTV, IP Audio and weather work without a card).
  .NET 10 Desktop Runtime (x64): the Setup installs it if missing. For this portable folder, install it once by
  hand from https://dotnet.microsoft.com/download/dotnet/10.0 (the 32-bit engine carries its own runtime, so no
  x86 .NET is needed). The media engine (LibVLC) is bundled in the libvlc folder, so no VLC install is required.

-----------------------------------------------------------------------------------------------
YOURINADVB 1.3.0 — © Mouad — جميع الحقوق محفوظة — تيليجرام: https://t.me/Kingsharing1

بياناتك (القنوات، الإعدادات، اشتراكات IPTV بكلمات مرور مشفّرة لمستخدم Windows، محطات الصوت، الإضافات
والسجلات) محفوظة في %LOCALAPPDATA%\YOURINADVB وليست في هذا المجلد، لذلك لا تُحذف عند التحديث أو إزالة البرنامج.
