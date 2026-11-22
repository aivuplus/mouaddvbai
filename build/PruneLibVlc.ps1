# Removes LibVLC plugins (and their Qt runtime) that an embedded LibVLCSharp player on Windows never loads.
# It renders into an HWND and is driven through the API, so VLC's own GUI, audio visualisations, remote-control
# interfaces and network service discovery are dead weight. Everything needed for live DVB, IPTV (HTTP/HLS/RTP),
# VOD (MP4/MKV/...), recording and TLS is kept: access, codec, demux, packetizer, mux, stream_out, audio_*,
# video_*, spu, text_renderer, stream_filter, misc (gnutls), lua, d3d11, keystore.
#
# Usage: build/PruneLibVlc.ps1 -Root publish/libvlc/win-x64
param([Parameter(Mandatory = $true)][string]$Root)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Root)) { Write-Error "LibVLC folder not found: $Root"; exit 1 }

function FolderSize($p) { if (Test-Path $p) { (Get-ChildItem $p -Recurse -File | Measure-Object Length -Sum).Sum } else { 0 } }
$before = FolderSize $Root

# Plugin categories safe to remove for an embedded, API-driven player.
$pluginDirs = 'gui', 'visualization', 'services_discovery', 'control'
foreach ($d in $pluginDirs) {
    $p = Join-Path $Root "plugins/$d"
    if (Test-Path $p) { Write-Host "removing plugins/$d ($([math]::Round((FolderSize $p)/1MB,1)) MB)"; Remove-Item $p -Recurse -Force }
}

# Qt runtime that only the (now removed) Qt GUI plugin used.
foreach ($f in Get-ChildItem $Root -Filter 'Qt5*.dll' -ErrorAction SilentlyContinue) { Write-Host "removing $($f.Name)"; Remove-Item $f.FullName -Force }
foreach ($d in 'plugins/platforms', 'plugins/styles', 'plugins/imageformats') {
    $p = Join-Path $Root $d
    if (Test-Path $p) { Write-Host "removing $d"; Remove-Item $p -Recurse -Force }
}

# The plugin cache is rebuilt by libvlc on first run; drop it so it never points at removed plugins.
$cache = Join-Path $Root 'plugins/plugins.dat'
if (Test-Path $cache) { Remove-Item $cache -Force }

$after = FolderSize $Root
Write-Host ("LibVLC pruned: {0:N1} MB -> {1:N1} MB (freed {2:N1} MB)" -f ($before/1MB), ($after/1MB), (($before-$after)/1MB))

# Safety net: the essentials must still be present.
foreach ($need in 'libvlc.dll', 'libvlccore.dll', 'plugins/codec/libavcodec_plugin.dll', 'plugins/demux/libts_plugin.dll', 'plugins/access/libhttp_plugin.dll') {
    if (-not (Test-Path (Join-Path $Root $need))) { Write-Error "prune removed something essential: $need"; exit 1 }
}
