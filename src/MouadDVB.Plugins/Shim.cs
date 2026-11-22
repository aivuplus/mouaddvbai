using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MouadDVB.Plugins
{
    /// <summary>Category log on top of the engine log (NOVA.Logging). Debug lines are written only when enabled.</summary>
    public static class Log
    {
        public static bool DebugEnabled;
        public static event Action<string, string, string> Added;   // level, category, message (shown in the interface)

        public static void Debug(string cat, string msg) { if (DebugEnabled) { NOVA.Logging.Log.Info("[" + cat + "] " + msg); Raise("debug", cat, msg); } }
        public static void Info(string cat, string msg) { NOVA.Logging.Log.Info("[" + cat + "] " + msg); Raise("info", cat, msg); }
        public static void Warn(string cat, string msg) { NOVA.Logging.Log.Warn("[" + cat + "] " + msg); Raise("warn", cat, msg); }
        public static void Error(string cat, string msg, Exception ex = null) { NOVA.Logging.Log.Error("[" + cat + "] " + msg, ex); Raise("error", cat, ex == null ? msg : msg + ": " + ex.Message); }

        private static void Raise(string level, string cat, string msg)
        {
            var h = Added;
            if (h == null) return;
            try { h(level, cat, msg); } catch { }
        }
    }

    /// <summary>Folders used by the plugin system. User data lives in %LOCALAPPDATA%\MouadDVB (writable, kept on updates).</summary>
    public static class AppPaths
    {
        public static string AppDir { get; private set; } = AppContext.BaseDirectory.TrimEnd('\\', '/');
        public static string Data { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MouadDVB");
        /// <summary>MD-API plugins (each may sit in its own sub-folder with its ini / key files, like AltDVB's Plugins\Av0).</summary>
        public static string Plugins { get { return Ensure(Path.Combine(Data, "Plugins")); } }
        /// <summary>FFDecsa.dll (32-bit) goes here.</summary>
        public static string Csa { get { return Ensure(Path.Combine(Data, "Csa")); } }

        /// <summary>For tests: puts all data folders under another root.</summary>
        public static void SetRoots(string appDir, string data)
        {
            if (!string.IsNullOrEmpty(appDir)) AppDir = appDir;
            if (!string.IsNullOrEmpty(data)) Data = data;
        }

        public static string Ensure(string dir)
        {
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    /// <summary>The system ANSI code page (plugins are ANSI programs; .NET's Encoding.Default is UTF-8).</summary>
    public static class Ansi
    {
        private static System.Text.Encoding _enc;
        public static System.Text.Encoding Encoding
        {
            get
            {
                if (_enc != null) return _enc;
                try
                {
                    System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    _enc = System.Text.Encoding.GetEncoding(0);
                }
                catch { _enc = System.Text.Encoding.Latin1; }
                return _enc;
            }
        }
    }

    internal static class NativeMethods
    {
        public const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x00000008;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool FreeLibrary(IntPtr module);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)] public static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetDllDirectory(string dir);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
    }

    public enum Polarization { H, V, L, R }

    public class AudioStream
    {
        public int Pid;
        public int StreamType;
        /// <summary>MPEG, AC3, E-AC3, AAC, DTS.</summary>
        public string Codec = "MPEG";
        public string Language = "";
    }

    public class CaEntry
    {
        public int CaSystemId;
        public int EcmPid;
        public int EmmPid;
        public int ProviderId;
    }

    /// <summary>The program being watched, as the plugins see it (filled from the interface's channel and the live PMT).</summary>
    public class Channel
    {
        public int Number;
        public string Name = "";
        public string Provider = "";
        public int SatPosition;
        public int FrequencyKHz;
        public Polarization Pol;
        public int SymbolRate;
        public int Tsid;
        public int Onid;
        public int Sid;
        public int PmtPid;
        public int PcrPid;
        public int VideoPid;
        public int VideoType;
        public List<AudioStream> Audio = new List<AudioStream>();
        public int TeletextPid;
        public List<int> SubtitlePids = new List<int>();
        public List<CaEntry> Ca = new List<CaEntry>();
        /// <summary>ECM PID chosen by a plugin (MDAPI_SET_PROGRAMM); 0 = first CA entry.</summary>
        public int PreferredEcmPid;
        public bool Scrambled;
        public int ServiceType;

        public bool IsRadio { get { return ServiceType == 2 || ServiceType == 0x0A || (VideoPid == 0 && Audio.Count > 0); } }

        /// <summary>Copy handed to the plugin thread (the PMT watcher keeps changing the original).</summary>
        public Channel Clone()
        {
            var c = (Channel)MemberwiseClone();
            c.Audio = new List<AudioStream>();
            foreach (var a in Audio) c.Audio.Add(new AudioStream { Pid = a.Pid, StreamType = a.StreamType, Codec = a.Codec, Language = a.Language });
            c.SubtitlePids = new List<int>(SubtitlePids);
            c.Ca = new List<CaEntry>();
            foreach (var x in Ca) c.Ca.Add(new CaEntry { CaSystemId = x.CaSystemId, EcmPid = x.EcmPid, EmmPid = x.EmmPid, ProviderId = x.ProviderId });
            return c;
        }
    }

    /// <summary>Plugin settings (saved as JSON in the data folder by the engine).</summary>
    public class AppSettings
    {
        public bool PluginsEnabled { get; set; } = true;
        /// <summary>Frequency unit in TProgramm82.freq: 0 = kHz (AltDVB), 1 = MHz (classic MultiDec).</summary>
        public int MdApiFreqUnit { get; set; } = 0;
        /// <summary>Bytes per TS-filter call: 188 (AltDVB) or 184.</summary>
        public int MdApiTsPacketSize { get; set; } = 188;
        /// <summary>Section filters: raw payload bytes per call, 184 (AltDVB), 368 or 920.</summary>
        public int MdApiSectionChunk { get; set; } = 184;
        /// <summary>0 = callbacks on the capture thread like AltDVB, 1 = section filters on a plugin thread.</summary>
        public int MdApiCallbackThread { get; set; } = 0;
        /// <summary>Legacy, no longer applied to plugin control words: those are now used verbatim (see MdApiHost.DvbCommand),
        /// because rewriting the checksum bytes corrupts keys that use all 8 bytes as key material (e.g. CANAL+ EXTRA).</summary>
        public bool FixCwChecksum { get; set; } = false;
        /// <summary>Feed the player a clean one-program PAT (SPTS) instead of the raw transponder PAT, so VLC never trips
        /// on "duplicate program pid" and always resolves the selected service. Set false to forward the raw PAT.</summary>
        public bool SingleProgramPat { get; set; } = true;
        /// <summary>Data Execution Prevention: 0 = off where Windows allows it (like AltDVB, old plugins need it), 1 = always on.</summary>
        public int MdApiDep { get; set; } = 0;
        public bool DebugLog { get; set; }
        public List<string> DisabledPlugins { get; set; } = new List<string>();
    }
}
