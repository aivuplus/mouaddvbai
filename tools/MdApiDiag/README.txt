MdApiDiag.dll - MD-API host diagnostic plugin (32-bit)
======================================================

What it is
  A small MD-API plugin WITHOUT any CA / descrambling / keys. It only checks how the host program
  runs plugins, so a failing real plugin can be traced to the host, the plugin or its dependencies.
  The same DLL works in MouadSmartDVB and in AltDVB 2.4 - run it in both and compare the two logs.

How to use
  1. Close the program. Copy MdApiDiag.dll into the program's Plugins folder
     (MouadSmartDVB: Plugins\ next to MouadSmartDVB.exe; AltDVB: its plugins folder).
     Remove the other plugins for this test (one plugin at a time).
  2. Start the program and play a free-to-air channel with a good signal.
  3. The window "MD-API Diagnostic" shows the 9 checks (green PASS, red FAIL, grey = waiting).
     The whole run takes about 10 seconds after the channel starts.
  4. Close the program normally. MdApiDiag.log (next to the DLL) ends with a summary of all checks.
  5. Repeat: change channel a few times, close and start the program again 3 times - the result
     must be the same every time.

The 9 checks
  1 DLL loaded                  DllMain ran (if this is missing the DLL was not loaded at all)
  2 Init (On_Start)             On_Start called; DLL_ID, Log_Set and host version string logged
  3 API version                 MDAPI_GET_VERSION answers "MD-API Version ..."
  4 Windows                     the hwnd passed to On_Start is a valid window; status window created
  5 Filter registration         START_FILTER for PAT (sections), PAT (TS) and PMT (TS) returns a Running_ID
  6 Callbacks executed          section and TS callbacks arrive (thread logged; AltDVB: capture thread)
  7 Data correct                TS: 188 bytes, sync byte 0x47, right PID, continuity counter;
                                sections: raw 184-byte payload chunks with pointer field and a PAT whose
                                CRC-32 is correct (this is how AltDVB delivers section filters)
  8 Replacement + stop          START_FILTER with the same FILTER_ID and another PID (SDT 0x0011) replaces
                                the old filter (no PAT afterwards); STOP_FILTER really stops the PMT filter
  9 Shutdown                    On_Exit called, filters stopped, no callback after On_Exit, DLL unloaded

  Continuity errors can also come from a weak signal (the host drops packets with the transport error
  flag, like AltDVB) - repeat on a strong transponder before blaming the host.

What it proves / does not prove
  All 9 PASS = the host side of MD-API works like AltDVB for these calls. It does NOT prove that a
  particular CA plugin works: such plugins also need their own dependencies (for example mdvbapi.dll needs
  mfc140.dll and the Visual C++ 2015-2022 x86 runtime, and FFDecsa.dll in the host for control words),
  their configuration files and their server. Test those only after MdApiDiag passes.

Source: MdApiDiag.c (C, no dependencies besides Windows). Build with MSVC x86:
  cl /nologo /LD /O2 /W3 /MT MdApiDiag.c /link /DEF:MdApiDiag.def user32.lib gdi32.lib kernel32.lib /OUT:MdApiDiag.dll
