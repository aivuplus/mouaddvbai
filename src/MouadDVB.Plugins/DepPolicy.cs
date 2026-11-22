using System;
using System.Runtime.InteropServices;

namespace MouadDVB.Plugins
{
    /// <summary>
    /// Data Execution Prevention of the process. AltDVB.exe is built without NX_COMPAT, so on the default Windows policy
    /// (OptIn) old MD-API plugins run there without DEP; some old plugins (packers, self-modifying code, code in data
    /// pages) crash with DEP on. MouadDVB.Engine.exe is also built without NX_COMPAT (cleared by the build) and decides here.
    /// When Windows forces DEP (AlwaysOn, or OptOut without an exception) it cannot be turned off - that is logged.
    /// </summary>
    public static class DepPolicy
    {
        private const uint PROCESS_DEP_ENABLE = 0x1;

        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessDEPPolicy(IntPtr hProcess, out uint flags, out bool permanent);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessDEPPolicy(uint flags);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern int GetSystemDEPPolicy();

        public static string Status { get; private set; } = "unknown";
        public static bool Enabled { get; private set; }

        /// <param name="mode">AppSettings.MdApiDep: 0 = off where allowed (AltDVB behaviour), 1 = on.</param>
        public static void Apply(int mode)
        {
            if (Environment.Is64BitProcess) { Enabled = true; Status = "on (64-bit process, always)"; Log.Info("Engine", "DEP: " + Status); return; }
            try
            {
                string sys;
                switch (GetSystemDEPPolicy()) { case 0: sys = "AlwaysOff"; break; case 1: sys = "AlwaysOn"; break; case 2: sys = "OptIn"; break; case 3: sys = "OptOut"; break; default: sys = "?"; break; }
                uint flags; bool permanent;
                GetProcessDEPPolicy(GetCurrentProcess(), out flags, out permanent);
                bool on = (flags & PROCESS_DEP_ENABLE) != 0;
                string action = "";
                if (!permanent)
                {
                    if (mode == 1 && !on) action = SetProcessDEPPolicy(PROCESS_DEP_ENABLE) ? " -> turned on (setting)" : " -> turning on failed (error " + Marshal.GetLastWin32Error() + ")";
                    else if (mode == 0 && on) action = SetProcessDEPPolicy(0) ? " -> turned off for plugin compatibility (like AltDVB)" : " -> turning off failed (error " + Marshal.GetLastWin32Error() + ")";
                    GetProcessDEPPolicy(GetCurrentProcess(), out flags, out permanent);
                    on = (flags & PROCESS_DEP_ENABLE) != 0;
                }
                else if (mode == 0 && on) action = " (permanent - Windows policy " + sys + " forces it; old plugins that need DEP off cannot run here or in AltDVB on this PC)";
                Enabled = on;
                Status = (on ? "on" : "off") + (permanent ? ", permanent" : "") + ", system policy " + sys + action;
                Log.Info("Engine", "DEP: " + Status);
            }
            catch (Exception ex) { Status = "unknown (" + ex.Message + ")"; Log.Warn("Engine", "DEP status: " + ex.Message); }
        }
    }
}
