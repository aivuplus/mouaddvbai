using System;
using System.IO;
using System.Runtime.InteropServices;

namespace MouadDVB.Plugins
{
    /// <summary>
    /// DVB-CSA descrambling through FFDecsa.dll (GPL). Supports two DLL flavours:
    ///  - AltDVB build: get_keyset_size / get_parallelism / set_control_words(even, odd, keys) / decrypt_packets(cluster, keys), stdcall
    ///  - classic FFdecsa: get_key_struct / get_suggested_cluster_size / set_control_words(keys, even, odd) / decrypt_packets(keys, cluster), cdecl
    /// Control words come from BISS keys or from MD-API plugins (DVB command 7).
    /// </summary>
    public sealed unsafe class CsaDescrambler : IDescrambler, IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetIntStd();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetCwAlt(IntPtr even, IntPtr odd, IntPtr keys);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DecryptAlt(IntPtr cluster, IntPtr keys);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetIntC();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr GetKeyStructC();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetCwC(IntPtr keys, IntPtr even, IntPtr odd);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DecryptC(IntPtr keys, IntPtr cluster);

        private readonly object _sync = new object();
        private IntPtr _lib;
        private bool _altFlavour;
        private SetCwAlt _setAlt;
        private DecryptAlt _decAlt;
        private SetCwC _setC;
        private DecryptC _decC;
        private IntPtr _keysRaw, _keys;
        private IntPtr _cluster;
        private IntPtr _cwEven, _cwOdd;
        private readonly byte[] _even = new byte[8];
        private readonly byte[] _odd = new byte[8];
        private bool _hasEven, _hasOdd;
        private bool _enabled = true;

        public bool Loaded { get { return _lib != IntPtr.Zero; } }
        public string LoadError { get; private set; }
        public string DllPath { get; private set; }
        public int Parallelism { get; private set; }
        public bool FixChecksum = false;   // control words are applied verbatim; see MdApiHost.DvbCommand
        public string KeySource { get; private set; }
        public DateTime LastKeyTime { get; private set; }
        public long CwCount { get; private set; }

        public bool Enabled { get { return _enabled; } set { _enabled = value; } }
        public bool Active { get { return _enabled && Loaded && (_hasEven || _hasOdd); } }
        /// <summary>A control word is set (it is only used when FFDecsa.dll is loaded: see <see cref="Active"/>).</summary>
        public bool HasKeys { get { lock (_sync) return _hasEven || _hasOdd; } }

        public string EvenHex { get { lock (_sync) return _hasEven ? Hex(_even) : "--"; } }
        public string OddHex { get { lock (_sync) return _hasOdd ? Hex(_odd) : "--"; } }

        public event Action KeysChanged;

        private string _lastLoggedError;
        private readonly System.Collections.Generic.Dictionary<string, string> _failed = new System.Collections.Generic.Dictionary<string, string>();

        /// <summary>
        /// Loads FFDecsa.dll. Can be called again at any time (the card page retries while it is not loaded), so a DLL
        /// copied while the program runs is picked up without a restart.
        /// </summary>
        public bool Load()
        {
            lock (_sync)
            {
                if (Loaded) return true;
                string[] candidates =
                {
                    Path.Combine(AppPaths.Csa, "FFDecsa.dll"),
                    Path.Combine(AppPaths.AppDir, "FFDecsa.dll"),
                    Path.GetFullPath(Path.Combine(AppPaths.AppDir, "..", "FFDecsa.dll")),     // next to YOURINADVB.exe (the engine is in "engine")
                    Path.Combine(AppPaths.AppDir, "Devices", "FFDecsa.dll")
                };
                string error = null;
                foreach (var c in candidates)
                {
                    if (!File.Exists(c)) continue;
                    DateTime stamp = File.GetLastWriteTimeUtc(c);
                    string known;
                    if (_failed.TryGetValue(c + "|" + stamp.Ticks, out known)) { error = known; continue; }   // same file failed before: no retry until it is replaced
                    try
                    {
                        var pe = PeInfo.Read(c);
                        if (pe != null && pe.Machine != 0x014C)
                        {
                            error = Path.GetFileName(c) + " is " + pe.MachineText + " - a 32-bit (x86) FFDecsa.dll is needed (" + c + ")";
                            continue;
                        }
                        int code;
                        var h = LoadFfdecsa(c, out code);
                        if (h == IntPtr.Zero)
                        {
                            error = "LoadLibrary error " + code + " " + PeInfo.LoadErrorText(code) + " (" + c + ")";
                            _failed[c + "|" + stamp.Ticks] = error;
                            continue;
                        }
                        if (Bind(h))
                        {
                            _cluster = Marshal.AllocHGlobal(IntPtr.Size * 4);
                            _cwEven = Marshal.AllocHGlobal(8);
                            _cwOdd = Marshal.AllocHGlobal(8);
                            DllPath = c;
                            _lib = h;                // last: Descramble() only runs once everything above is ready
                            Apply();                 // keys that arrived before the DLL was loaded
                            break;
                        }
                        error = "FFDecsa.dll has unknown exports (neither the AltDVB nor the classic FFdecsa API) (" + c + ")";
                        NativeMethods.FreeLibrary(h);
                    }
                    catch (Exception ex) { error = ex.Message + " (" + c + ")"; }
                }
                if (!Loaded)
                {
                    LoadError = error ?? "FFDecsa.dll not found - put the 32-bit FFDecsa.dll into " + AppPaths.Csa;
                    if (LoadError != _lastLoggedError) { _lastLoggedError = LoadError; Log.Warn("CSA", LoadError); }
                    return false;
                }
                LoadError = null;
            }
            Log.Info("CSA", "FFDecsa loaded (" + (_altFlavour ? "AltDVB API" : "classic API") + ", parallelism " + Parallelism + "): " + DllPath);
            var h2 = KeysChanged; if (h2 != null) h2();
            return true;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetModuleHandleA(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetModuleFileNameW(IntPtr module, System.Text.StringBuilder buf, int size);

        private const string LibgccName = "libgcc_s_dw2-1.dll";

        /// <summary>
        /// Loads the DLL. FFDecsa builds made with MinGW gcc (like AltDVB's "FFDecsa_v2_128_SSE2_C2_Gcc820") run, while
        /// loading, a start-up routine that looks for libgcc_s_dw2-1.dll in the process and, if it is there, registers
        /// the DLL's exception tables with THAT libgcc. When another program component has loaded a different libgcc
        /// build, this crashes inside DllMain and LoadLibrary fails with error 998 (it works in AltDVB because no
        /// libgcc is loaded there). Fallback on 998: a copy of the DLL in which only the name of that optional module is
        /// changed, so the registration (only needed for C++ exceptions, which FFDecsa's C code never throws) is
        /// skipped. The original file is never modified.
        /// </summary>
        private static IntPtr LoadFfdecsa(string file, out int error)
        {
            IntPtr h = NativeMethods.LoadLibraryEx(file, IntPtr.Zero, NativeMethods.LOAD_WITH_ALTERED_SEARCH_PATH);
            error = h == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            if (h != IntPtr.Zero || error != 998) return h;

            IntPtr gcc = GetModuleHandleA(LibgccName);
            string where = "not loaded";
            if (gcc != IntPtr.Zero)
            {
                var sb = new System.Text.StringBuilder(520);
                GetModuleFileNameW(gcc, sb, sb.Capacity);
                where = sb.ToString();
            }
            Log.Warn("CSA", "LoadLibrary " + file + ": error 998 (crash inside the DLL's start-up code). " + LibgccName + " in this process: " + where);

            try
            {
                byte[] data = File.ReadAllBytes(file);
                byte[] name = System.Text.Encoding.ASCII.GetBytes(LibgccName + "\0");
                byte[] repl = System.Text.Encoding.ASCII.GetBytes("nolibgcc_frame.dll\0");     // same length
                int at = IndexOf(data, name);
                if (at < 0) { Log.Warn("CSA", "No " + LibgccName + " reference in the DLL - the fallback does not apply"); return IntPtr.Zero; }
                Buffer.BlockCopy(repl, 0, data, at, repl.Length);
                string dir = AppPaths.Ensure(Path.Combine(AppPaths.Csa, "_loaded"));
                string copy = Path.Combine(dir, "FFDecsa_noframes.dll");
                bool same = File.Exists(copy) && File.ReadAllBytes(copy).Length == data.Length && IndexOf(File.ReadAllBytes(copy), repl) == at;
                if (!same) File.WriteAllBytes(copy, data);
                h = NativeMethods.LoadLibraryEx(copy, IntPtr.Zero, NativeMethods.LOAD_WITH_ALTERED_SEARCH_PATH);
                error = h == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
                if (h != IntPtr.Zero) Log.Info("CSA", "FFDecsa loaded from a copy without the libgcc exception-table registration: " + copy);
                else Log.Warn("CSA", "The copy without libgcc registration also failed: error " + error);
                return h;
            }
            catch (Exception ex)
            {
                Log.Warn("CSA", "Fallback copy failed: " + ex.Message);
                return IntPtr.Zero;
            }
        }

        private static int IndexOf(byte[] data, byte[] pattern)
        {
            for (int i = 0; i + pattern.Length <= data.Length; i++)
            {
                int k = 0;
                while (k < pattern.Length && data[i + k] == pattern[k]) k++;
                if (k == pattern.Length) return i;
            }
            return -1;
        }

        private bool Bind(IntPtr h)
        {
            IntPtr pSize = NativeMethods.GetProcAddress(h, "get_keyset_size");
            IntPtr pPar = NativeMethods.GetProcAddress(h, "get_parallelism");
            IntPtr pSet = NativeMethods.GetProcAddress(h, "set_control_words");
            IntPtr pDec = NativeMethods.GetProcAddress(h, "decrypt_packets");
            if (pSize != IntPtr.Zero && pSet != IntPtr.Zero && pDec != IntPtr.Zero)
            {
                _altFlavour = true;
                int size = ((GetIntStd)Marshal.GetDelegateForFunctionPointer(pSize, typeof(GetIntStd)))();
                Parallelism = pPar != IntPtr.Zero ? ((GetIntStd)Marshal.GetDelegateForFunctionPointer(pPar, typeof(GetIntStd)))() : 64;
                if (size <= 0 || size > 1 << 20) return false;
                _keysRaw = Marshal.AllocHGlobal(size + 64);
                _keys = new IntPtr(((_keysRaw.ToInt64() + 63) / 64) * 64);
                byte* z = (byte*)_keys;
                for (int i = 0; i < size; i++) z[i] = 0;
                _setAlt = (SetCwAlt)Marshal.GetDelegateForFunctionPointer(pSet, typeof(SetCwAlt));
                _decAlt = (DecryptAlt)Marshal.GetDelegateForFunctionPointer(pDec, typeof(DecryptAlt));
                return true;
            }
            IntPtr pKs = NativeMethods.GetProcAddress(h, "get_key_struct");
            IntPtr pCs = NativeMethods.GetProcAddress(h, "get_suggested_cluster_size");
            if (pKs != IntPtr.Zero && pSet != IntPtr.Zero && pDec != IntPtr.Zero)
            {
                _altFlavour = false;
                _keys = ((GetKeyStructC)Marshal.GetDelegateForFunctionPointer(pKs, typeof(GetKeyStructC)))();
                Parallelism = pCs != IntPtr.Zero ? ((GetIntC)Marshal.GetDelegateForFunctionPointer(pCs, typeof(GetIntC)))() : 64;
                _setC = (SetCwC)Marshal.GetDelegateForFunctionPointer(pSet, typeof(SetCwC));
                _decC = (DecryptC)Marshal.GetDelegateForFunctionPointer(pDec, typeof(DecryptC));
                return _keys != IntPtr.Zero;
            }
            return false;
        }

        /// <summary>Sets one control word. parity: 0 = even, 1 = odd. The checksum bytes are rewritten when <see cref="FixChecksum"/> is on.</summary>
        public void SetControlWord(int parity, byte[] cw, string source)
        {
            SetControlWord(parity, cw, source, FixChecksum);
        }

        /// <summary>Sets one control word; fixChecksum = rewrite bytes 3 and 7 as the sums of the three bytes before them.</summary>
        public void SetControlWord(int parity, byte[] cw, string source, bool fixChecksum)
        {
            if (cw == null || cw.Length < 8) return;
            var k = new byte[8];
            Array.Copy(cw, k, 8);
            if (fixChecksum)
            {
                k[3] = (byte)(k[0] + k[1] + k[2]);
                k[7] = (byte)(k[4] + k[5] + k[6]);
            }
            lock (_sync)
            {
                if (parity == 0) { Array.Copy(k, _even, 8); _hasEven = true; }
                else { Array.Copy(k, _odd, 8); _hasOdd = true; }
                Apply();
                KeySource = source;
                LastKeyTime = DateTime.Now;
                CwCount++;
            }
            var h = KeysChanged; if (h != null) h();
        }

        /// <summary>
        /// Sets the same key for even and odd (BISS). The 8 bytes are used exactly as given: a 12-digit key already got
        /// its checksum bytes in <see cref="ParseBiss"/>, and a 16-digit key is a full control word that some encoders
        /// use without checksum bytes, so rewriting them (FixChecksum, meant for plugin control words) would break it.
        /// </summary>
        public void SetFixedKey(byte[] cw, string source)
        {
            SetControlWord(0, cw, source, false);
            SetControlWord(1, cw, source, false);
        }

        public void ClearKeys()
        {
            lock (_sync)
            {
                _hasEven = _hasOdd = false;
                Array.Clear(_even, 0, 8);
                Array.Clear(_odd, 0, 8);
                KeySource = null;
                Apply();
            }
            var h = KeysChanged; if (h != null) h();
        }

        private void Apply()
        {
            if (!Loaded) return;
            Marshal.Copy(_even, 0, _cwEven, 8);
            Marshal.Copy(_odd, 0, _cwOdd, 8);
            if (_altFlavour) _setAlt(_cwEven, _cwOdd, _keys);
            else _setC(_keys, _cwEven, _cwOdd);
        }

        public void Descramble(byte* data, int packets)
        {
            if (!Active || packets <= 0) return;
            lock (_sync)
            {
                IntPtr* cl = (IntPtr*)_cluster;
                cl[0] = (IntPtr)data;
                cl[1] = (IntPtr)(data + packets * 188);
                cl[2] = IntPtr.Zero;
                cl[3] = IntPtr.Zero;
                int guard = packets + 4;
                while (guard-- > 0)
                {
                    int n = _altFlavour ? _decAlt(_cluster, _keys) : _decC(_keys, _cluster);
                    if (n <= 0) break;
                    if (cl[0] == IntPtr.Zero || (long)cl[0] >= (long)cl[1]) break;
                }
            }
        }

        /// <summary>
        /// Parses a BISS key: 12 hex digits (BISS-1 session word, checksum bytes are inserted) or 16 hex digits (a full
        /// DVB-CSA control word, used as it is). Spaces, '-' and ':' are allowed between digits; any other character makes
        /// the key invalid (it is not skipped, so "11 22 33 GG ..." is refused instead of becoming a different key).
        /// A BISS-E encrypted session word must already be decrypted to its 16-digit clear form; decryption with an
        /// injected ID is not done here. Returns null when the key cannot be used (see <see cref="BissProblem"/>).
        /// </summary>
        public static byte[] ParseBiss(string key)
        {
            string h = BissDigits(key);
            if (h == null) return null;
            byte[] raw;
            if (h.Length == 12)
            {
                raw = new byte[8];
                byte[] six = HexBytes(h);
                raw[0] = six[0]; raw[1] = six[1]; raw[2] = six[2]; raw[3] = (byte)(six[0] + six[1] + six[2]);
                raw[4] = six[3]; raw[5] = six[4]; raw[6] = six[5]; raw[7] = (byte)(six[3] + six[4] + six[5]);
                return raw;
            }
            if (h.Length == 16) return HexBytes(h);
            return null;
        }

        /// <summary>Why a BISS key cannot be used, or null when it can.</summary>
        public static string BissProblem(string key)
        {
            string h = BissDigits(key);
            if (h == null) return string.IsNullOrWhiteSpace(key) ? "no key" : "characters other than 0-9 and A-F";
            if (h.Length == 32) return "32 digits = BISS2 (AES-128): not supported, FFDecsa.dll descrambles DVB-CSA only";
            if (h.Length != 12 && h.Length != 16) return h.Length + " digits (a BISS key has 12 or 16)";
            return null;
        }

        /// <summary>The hex digits of a key without separators, upper case; null when it holds anything else.</summary>
        private static string BissDigits(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            var hex = new System.Text.StringBuilder(key.Length);
            foreach (char c in key)
            {
                if (Uri.IsHexDigit(c)) hex.Append(char.ToUpperInvariant(c));
                else if (c == ' ' || c == '-' || c == ':' || c == '\t') continue;
                else return null;
            }
            return hex.Length > 0 ? hex.ToString() : null;
        }

        /// <summary>A key for the log: first and last two digits only.</summary>
        public static string MaskKey(string key)
        {
            string h = BissDigits(key) ?? "";
            return h.Length < 6 ? "(" + h.Length + " digits)" : h.Substring(0, 2) + new string('*', h.Length - 4) + h.Substring(h.Length - 2);
        }

        private static byte[] HexBytes(string h)
        {
            var b = new byte[h.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(h.Substring(i * 2, 2), 16);
            return b;
        }

        public static string Hex(byte[] b)
        {
            return BitConverter.ToString(b).Replace("-", " ");
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _hasEven = _hasOdd = false;
                if (_altFlavour && _keysRaw != IntPtr.Zero) Marshal.FreeHGlobal(_keysRaw);
                _keysRaw = IntPtr.Zero; _keys = IntPtr.Zero;
                if (_cluster != IntPtr.Zero) Marshal.FreeHGlobal(_cluster);
                if (_cwEven != IntPtr.Zero) Marshal.FreeHGlobal(_cwEven);
                if (_cwOdd != IntPtr.Zero) Marshal.FreeHGlobal(_cwOdd);
                _cluster = _cwEven = _cwOdd = IntPtr.Zero;
                if (_lib != IntPtr.Zero) NativeMethods.FreeLibrary(_lib);
                _lib = IntPtr.Zero;
            }
        }
    }
}
