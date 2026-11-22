# Clears IMAGE_DLLCHARACTERISTICS_NX_COMPAT (0x0100) in the PE header of the built exe.
# Reason: AltDVB 2.4 is built without it (DllCharacteristics = 0), so on the default Windows DEP policy (OptIn)
# old MD-API plugins run there without DEP. The C# compiler always sets the flag, which makes DEP permanent for the
# process. Without the flag the program decides at start-up (setting MdApiDep, see src/MouadDVB.Plugins/DepPolicy.cs).
param([Parameter(Mandatory = $true)][string]$Path)
$b = [IO.File]::ReadAllBytes($Path)
$pe = [BitConverter]::ToInt32($b, 0x3C)
if ($b[$pe] -ne 0x50 -or $b[$pe + 1] -ne 0x45) { Write-Error "not a PE file: $Path"; exit 1 }
$off = $pe + 24 + 70
$dc = [BitConverter]::ToUInt16($b, $off)
if (($dc -band 0x0100) -ne 0) {
  $dc = $dc -band (-bnot 0x0100)
  $b[$off] = [byte]($dc -band 0xFF); $b[$off + 1] = [byte](($dc -shr 8) -band 0xFF)
  [IO.File]::WriteAllBytes($Path, $b)
  Write-Host ("NX_COMPAT cleared in " + $Path + " (DllCharacteristics now 0x" + $dc.ToString("X4") + ")")
} else { Write-Host ("NX_COMPAT already clear in " + $Path) }
