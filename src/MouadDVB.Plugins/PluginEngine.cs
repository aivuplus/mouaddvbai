using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace MouadDVB.Plugins
{
    /// <summary>The program the interface is playing (sent with the "program" engine command).</summary>
    public sealed class ProgramRequest
    {
        public int Sid { get; set; }
        public string Name { get; set; } = "";
        public string Provider { get; set; } = "";
        public int FreqMHz { get; set; }
        public string Pol { get; set; } = "H";
        public int SymbolRate { get; set; }
        /// <summary>Orbital position in tenths of a degree, east positive.</summary>
        public int SatPosition { get; set; }
        public int Number { get; set; }
        public int PmtPid { get; set; }
        public int ServiceType { get; set; }
        /// <summary>DiSEqC committed port 1..4 (0 = none), as plugins expect in TProgramm82.diseqc.</summary>
        public int DiseqcPort { get; set; }
        /// <summary>BISS key linked to this channel in the interface (12 or 16 hex digits), empty = none.</summary>
        public string Biss { get; set; } = "";
        /// <summary>Id of that key in the interface's BISS list (reported back with the descrambling check).</summary>
        public string BissId { get; set; } = "";
        public string BissLabel { get; set; } = "";
    }

    /// <summary>
    /// Everything MD-API in the engine process: TS router, PAT/PMT/CAT watcher for the played program, FFDecsa
    /// descrambling and the plugin host. The engine pushes the raw transport stream in; the descrambled program
    /// stream comes out through <see cref="ProgramData"/> once the program's PMT is known.
    /// </summary>
    public sealed class PluginEngine : IMdApiApplication, IProgramSink, IDisposable
    {
        private readonly string _settingsFile;
        private readonly object _psiSync = new object();
        private SectionSink _patSink, _pmtSink, _catSink;
        private List<CaEntry> _catEntries = new List<CaEntry>();
        private Channel _current;
        private int _generation;
        private int _lastPmtVersion = -1;
        private bool _notified;
        private volatile bool _programActive;
        private volatile bool _programRunning;
        private Timer _notifyTimer;

        // BISS key of the current program and the descrambling check (see TsRouter.CheckPes)
        private volatile string _bissId, _bissLabel, _bissProblem;
        private readonly object _verifySync = new object();
        private const int VerifyWindow = 5;            // seconds of measurements the state is based on
        private readonly long[] _wScr = new long[VerifyWindow], _wOk = new long[VerifyWindow], _wBad = new long[VerifyWindow], _wClear = new long[VerifyWindow];
        private int _wPos;
        private long _lScr, _lOk, _lBad, _lClear, _sOk, _sBad;
        private volatile string _verifyState = "waiting";
        private string _loggedVerify;
        private Timer _verifyTimer;

        public TsRouter Router { get; } = new TsRouter();
        public CsaDescrambler Csa { get; } = new CsaDescrambler();
        public AppSettings Settings { get; private set; }
        public MdApiHost MdApi { get; }
        public Channel CurrentChannel { get { return _current; } }
        public int CurrentDiseqcPort { get; private set; }

        /// <summary>Descrambled packets of the played program (capture thread).</summary>
        public event Action<byte[], int, int> ProgramData;
        /// <summary>Plugins, keys or program changed (for the interface).</summary>
        public event Action StatusChanged;

        /// <summary>True once the program's PMT is known: the engine then sends the descrambled program instead of the whole transponder.</summary>
        public bool ProgramActive { get { return _programActive; } }

        public PluginEngine(string settingsFile)
        {
            _settingsFile = settingsFile;
            Settings = LoadSettings(settingsFile);
            Log.DebugEnabled = Settings.DebugLog;
            DepPolicy.Apply(Settings.MdApiDep);          // before any plugin DLL is loaded
            Csa.FixChecksum = Settings.FixCwChecksum;
            Csa.Load();
            Router.Descrambler = Csa;
            Router.AddProgramSink(this);
            Csa.KeysChanged += RaiseStatus;
            MdApi = new MdApiHost(this);
            MdApi.PluginsChanged += () => { SaveSettings(); RaiseStatus(); };
            _verifyTimer = new Timer(_ => VerifyTick(), null, 1000, 1000);
        }

        public void Start()
        {
            if (Settings.PluginsEnabled) MdApi.LoadPlugins();
            else MdApi.Start();
        }

        // ------------------------------------------------------------ data

        public unsafe void Push(byte[] data, int length)
        {
            if (length <= 0) return;
            fixed (byte* p = data) Router.Push((IntPtr)p, length);
        }

        public void OnProgramData(byte[] data, int offset, int length)
        {
            if (!_programActive) return;
            var h = ProgramData;
            if (h != null) h(data, offset, length);
        }

        // ------------------------------------------------------------ program

        private static Polarization PolOf(string? p) => p == "V" ? Polarization.V : p == "L" ? Polarization.L : p == "R" ? Polarization.R : Polarization.H;

        public void SetProgram(ProgramRequest r)
        {
            // The interface may send "play" more than once for a single channel change. Without this guard each repeat
            // tears the program down and announces it again, so an MD-API plugin (OSCam dvbapi) opens another demuxer
            // for the same service and the card server is flooded with duplicate ECM requests (seen as rejected/timeout,
            // even when the subscription is valid - it works on Enigma2 because that sends the CA PMT once). A repeat of
            // the program already running is ignored here; only its BISS key is refreshed, in case it changed.
            // Keyed on the service identity (SID + transponder), not the PMT PID: a repeat sometimes arrives before the
            // PMT PID is known (PmtPid 0), and that must be ignored too, or it opens a third demuxer with PMT PID 0.
            var cur = _current;
            if (_programRunning && cur != null && cur.Sid == r.Sid && cur.FrequencyKHz == r.FreqMHz * 1000
                && cur.Pol == PolOf(r.Pol))
            {
                ApplyBiss(r.Biss, r.BissId, r.BissLabel, cur.Name);
                Log.Info("Program", "Repeat play of " + cur.Name + " (SID " + cur.Sid + ") ignored - already running");
                return;
            }
            int gen = Interlocked.Increment(ref _generation);
            StopPsi();
            _programActive = false;
            Router.SetProgramPids(null);
            Router.SetMediaPids(null);
            Router.SetProgramInfo(0, -1, -1);
            Csa.ClearKeys();
            var ch = new Channel
            {
                Sid = r.Sid,
                Name = r.Name ?? "",
                Provider = r.Provider ?? "",
                FrequencyKHz = r.FreqMHz * 1000,
                Pol = r.Pol == "V" ? Polarization.V : r.Pol == "L" ? Polarization.L : r.Pol == "R" ? Polarization.R : Polarization.H,
                SymbolRate = r.SymbolRate,
                SatPosition = r.SatPosition,
                Number = r.Number,
                PmtPid = r.PmtPid,
                ServiceType = r.ServiceType,
            };
            CurrentDiseqcPort = r.DiseqcPort;
            ApplyBiss(r.Biss, r.BissId, r.BissLabel, ch.Name);
            ResetVerify();
            _programRunning = true;
            _current = ch;
            _notified = false;
            _lastPmtVersion = -1;
            _catEntries = new List<CaEntry>();
            Log.Info("Program", "#" + gen + " " + ch.Name + " (SID " + ch.Sid + ", " + r.FreqMHz + " " + r.Pol + " " + r.SymbolRate + ")");
            lock (_psiSync)
            {
                _patSink = new SectionSink(0, true, (pid, s, l) => OnPat(ch, gen, s, l));
                Router.Subscribe(0, _patSink);
                _catSink = new SectionSink(1, true, (pid, s, l) => OnCat(ch, gen, s, l));
                Router.Subscribe(1, _catSink);
                if (ch.PmtPid > 0 && ch.PmtPid < 0x1FFF) SubscribePmt(ch, gen, ch.PmtPid);
            }
            // plugins are told about the channel even if the PMT never arrives (as AltDVB does)
            _notifyTimer = new Timer(_ => { if (gen == _generation && !_notified) Notify(ch); }, null, 2500, Timeout.Infinite);
            RaiseStatus();
        }

        public void StopProgram()
        {
            Interlocked.Increment(ref _generation);
            StopPsi();
            _programActive = false;
            _programRunning = false;
            Router.SetProgramPids(null);
            Router.SetMediaPids(null);
            Router.SetProgramInfo(0, -1, -1);
            ResetVerify();
            RaiseStatus();
        }

        /// <summary>
        /// The interface changed the BISS keys while this program plays: the new key (or none) is used at once,
        /// without a new program request, so the picture is not restarted. Ignored for another or a stopped program.
        /// </summary>
        public void SetProgramKey(string biss, string bissId, string bissLabel, int sid)
        {
            var ch = _current;
            if (!_programRunning || ch == null || (sid >= 0 && ch.Sid != sid)) return;
            ApplyBiss(biss, bissId, bissLabel, ch.Name);
            ResetVerify();
            RaiseStatus();
        }

        /// <summary>
        /// Puts a BISS key into the descrambler (or takes the previous BISS key out). Keys a plugin delivered are left
        /// alone when no BISS key is given. The key itself is never written to the log, only a masked form.
        /// </summary>
        private void ApplyBiss(string biss, string bissId, string bissLabel, string channelName)
        {
            _bissId = null; _bissLabel = null; _bissProblem = null;
            if (string.IsNullOrWhiteSpace(biss))
            {
                if (Csa.KeySource == "BISS") Csa.ClearKeys();
                return;
            }
            string why = CsaDescrambler.BissProblem(biss);
            byte[] cw = why == null ? CsaDescrambler.ParseBiss(biss) : null;
            if (cw == null)
            {
                _bissProblem = why ?? "invalid key";
                _bissLabel = bissLabel ?? "";
                Log.Warn("BISS", "Key for " + channelName + " not applied: " + _bissProblem);
                if (Csa.KeySource == "BISS") Csa.ClearKeys();
                return;
            }
            Csa.SetFixedKey(cw, "BISS");
            _bissId = string.IsNullOrEmpty(bissId) ? "?" : bissId;
            _bissLabel = bissLabel ?? "";
            Log.Info("BISS", "Key " + CsaDescrambler.MaskKey(biss) + " (" + _bissLabel + ") set for " + channelName +
                             (Csa.Loaded ? " - waiting for the descrambling check" : " - FFDecsa.dll is not loaded, nothing can be descrambled"));
        }

        // ------------------------------------------------------------ descrambling check

        private void ResetVerify()
        {
            lock (_verifySync)
            {
                Router.ResetVerify();
                Array.Clear(_wScr, 0, VerifyWindow); Array.Clear(_wOk, 0, VerifyWindow);
                Array.Clear(_wBad, 0, VerifyWindow); Array.Clear(_wClear, 0, VerifyWindow);
                _lScr = _lOk = _lBad = _lClear = 0;
                _sOk = _sBad = 0;
                _verifyState = "waiting";
                _loggedVerify = null;
            }
        }

        /// <summary>Once a second: the last seconds of measurements decide the state (an old result does not stick).</summary>
        private void VerifyTick()
        {
            try
            {
                string state;
                lock (_verifySync)
                {
                    long scr = Router.VerifyScrambledIn, ok = Router.VerifyPesOk, bad = Router.VerifyPesBad, clear = Router.VerifyClearPes;
                    int i = _wPos++ % VerifyWindow;
                    _wScr[i] = scr - _lScr; _wOk[i] = ok - _lOk; _wBad[i] = bad - _lBad; _wClear[i] = clear - _lClear;
                    _lScr = scr; _lOk = ok; _lBad = bad; _lClear = clear;
                    long sScr = 0, sOk = 0, sBad = 0, sClear = 0;
                    for (int k = 0; k < VerifyWindow; k++) { sScr += _wScr[k]; sOk += _wOk[k]; sBad += _wBad[k]; sClear += _wClear[k]; }
                    _sOk = sOk; _sBad = sBad;
                    state = VerifyState(_programActive, Csa.HasKeys, Csa.Loaded, sScr, sOk, sBad, sClear);
                    if (state == _verifyState) return;
                    _verifyState = state;
                    if (state == "verified" || state == "failed" || state == "clear")
                    {
                        if (_loggedVerify != state)
                        {
                            _loggedVerify = state;
                            var ch = _current;
                            string who = (ch != null ? ch.Name : "?") + (Csa.KeySource != null ? " (keys: " + Csa.KeySource + (_bissLabel != null && Csa.KeySource == "BISS" ? " " + _bissLabel : "") + ")" : "");
                            if (state == "verified") Log.Info("CSA", "Descrambling verified for " + who + ": " + sOk + " of " + (sOk + sBad) + " PES headers valid");
                            else if (state == "failed") Log.Warn("CSA", "Descrambling fails for " + who + ": only " + sOk + " of " + (sOk + sBad) + " PES headers valid - wrong key?");
                            else Log.Info("CSA", "Program is not scrambled: " + who);
                        }
                    }
                }
                RaiseStatus();
            }
            catch (Exception ex) { Log.Warn("CSA", "Descrambling check: " + ex.Message); }
        }

        /// <summary>
        /// State of descrambling from a few seconds of measurements:
        /// waiting (no program data yet), clear (not scrambled), nokey, nocsa (keys but FFDecsa.dll not loaded),
        /// checking (too few PES starts seen yet), verified (at least 90% of 3 or more PES starts valid),
        /// failed (8 or more PES starts seen, fewer than half valid).
        /// </summary>
        public static string VerifyState(bool programActive, bool hasKeys, bool csaLoaded, long scrambledIn, long pesOk, long pesBad, long clearPes)
        {
            if (!programActive) return "waiting";
            if (scrambledIn == 0) return clearPes > 0 ? "clear" : "waiting";
            if (!hasKeys) return "nokey";
            if (!csaLoaded) return "nocsa";
            long n = pesOk + pesBad;
            if (n >= 3 && pesOk * 10 >= n * 9) return "verified";
            if (n >= 8 && pesOk * 2 < n) return "failed";
            return "checking";
        }

        /// <summary>The program's PES PIDs: the ones the descrambling check looks at.</summary>
        public static IEnumerable<int> MediaPids(Channel ch)
        {
            var l = new List<int>();
            if (ch.VideoPid > 0) l.Add(ch.VideoPid);
            foreach (var a in ch.Audio) l.Add(a.Pid);
            if (ch.TeletextPid > 0) l.Add(ch.TeletextPid);
            foreach (var s in ch.SubtitlePids) l.Add(s);
            return l.Distinct();
        }

        private void StopPsi()
        {
            var t = _notifyTimer;
            _notifyTimer = null;
            if (t != null) t.Dispose();
            lock (_psiSync)
            {
                if (_patSink != null) { Router.Unsubscribe(0, _patSink); _patSink = null; }
                if (_pmtSink != null) { Router.Unsubscribe(_pmtSink.Pid, _pmtSink); _pmtSink = null; }
                if (_catSink != null) { Router.Unsubscribe(1, _catSink); _catSink = null; }
            }
        }

        private void SubscribePmt(Channel ch, int gen, int pid)
        {
            if (_pmtSink != null) Router.Unsubscribe(_pmtSink.Pid, _pmtSink);
            _pmtSink = new SectionSink(pid, true, (p, s, l) => OnPmt(ch, gen, s, l));
            Router.Subscribe(pid, _pmtSink);
        }

        private void OnPat(Channel ch, int gen, byte[] s, int len)
        {
            if (gen != _generation) return;
            var pat = Psi.ParsePat(s, len);
            if (pat == null) return;
            if (pat.Tsid > 0) ch.Tsid = pat.Tsid;
            int pmtPid;
            if (!pat.Programs.TryGetValue(ch.Sid, out pmtPid)) return;
            lock (_psiSync)
            {
                if (gen != _generation) return;
                if (pmtPid != ch.PmtPid || _pmtSink == null)
                {
                    if (ch.PmtPid != 0 && pmtPid != ch.PmtPid) Log.Info("PSI", ch.Name + ": PMT PID 0x" + ch.PmtPid.ToString("X4") + " -> 0x" + pmtPid.ToString("X4"));
                    ch.PmtPid = pmtPid;
                    SubscribePmt(ch, gen, pmtPid);
                }
            }
        }

        private void OnPmt(Channel ch, int gen, byte[] s, int len)
        {
            if (gen != _generation) return;
            var pmt = Psi.ParsePmt(s, len);
            if (pmt == null || pmt.ProgramNumber != ch.Sid) return;
            if (pmt.Version == _lastPmtVersion && _notified) return;
            _lastPmtVersion = pmt.Version;
            ApplyPmt(ch, pmt);
            MergeCat(ch);
            Router.SetProgramPids(ProgramPids(ch));
            Router.SetMediaPids(MediaPids(ch));
            if (Settings.SingleProgramPat) Router.SetProgramInfo(ch.Tsid, ch.Sid, ch.PmtPid);
            if (!_programActive)
            {
                _programActive = true;
                Log.Info("PSI", ch.Name + ": PMT 0x" + ch.PmtPid.ToString("X4") + ", video 0x" + ch.VideoPid.ToString("X4") + ", " + ch.Audio.Count + " audio, CA " +
                                (ch.Ca.Count == 0 ? "none (free)" : string.Join(" ", ch.Ca.Select(c => c.CaSystemId.ToString("X4") + "/0x" + c.EcmPid.ToString("X4")))));
            }
            Notify(ch);
        }

        private void OnCat(Channel ch, int gen, byte[] s, int len)
        {
            if (gen != _generation) return;
            var list = Psi.ParseCat(s, len);
            if (list.Count == 0) return;
            _catEntries = list;
            lock (_psiSync)
            {
                if (_catSink != null) { Router.Unsubscribe(1, _catSink); _catSink = null; }
            }
            if (MergeCat(ch) && _notified) Notify(ch);
        }

        private bool MergeCat(Channel ch)
        {
            bool changed = false;
            foreach (var ca in ch.Ca)
            {
                var emm = _catEntries.FirstOrDefault(e => e.CaSystemId == ca.CaSystemId);
                if (emm != null && ca.EmmPid != emm.EmmPid) { ca.EmmPid = emm.EmmPid; changed = true; }
            }
            return changed;
        }

        private void Notify(Channel ch)
        {
            _notified = true;
            ch.Scrambled = ch.Ca.Count > 0;
            MdApi.ChannelChanged(ch);
            RaiseStatus();
        }

        public static void ApplyPmt(Channel ch, PmtInfo pmt)
        {
            ch.PcrPid = pmt.PcrPid;
            ch.VideoPid = 0;
            ch.VideoType = 0;
            ch.Audio = new List<AudioStream>();
            ch.TeletextPid = 0;
            ch.SubtitlePids = new List<int>();
            var ca = new List<CaEntry>(pmt.Ca);
            foreach (var st in pmt.Streams)
            {
                if (Psi.IsVideo(st.StreamType) && ch.VideoPid == 0) { ch.VideoPid = st.Pid; ch.VideoType = st.StreamType; }
                else if (Psi.IsAudio(st)) ch.Audio.Add(new AudioStream { Pid = st.Pid, StreamType = st.StreamType, Codec = Psi.AudioCodec(st), Language = st.Language });
                else if (st.Teletext) ch.TeletextPid = st.Pid;
                else if (st.Subtitle) ch.SubtitlePids.Add(st.Pid);
                foreach (var c in st.Ca) if (!ca.Any(x => x.CaSystemId == c.CaSystemId && x.EcmPid == c.EcmPid)) ca.Add(c);
            }
            foreach (var c in ca)
            {
                var old = ch.Ca.FirstOrDefault(x => x.CaSystemId == c.CaSystemId);
                if (old != null && c.EmmPid == 0) c.EmmPid = old.EmmPid;
            }
            ch.Ca = ca;
        }

        public static IEnumerable<int> ProgramPids(Channel ch)
        {
            var l = new List<int> { 0, ch.PmtPid };
            if (ch.PcrPid > 0 && ch.PcrPid < 0x1FFF) l.Add(ch.PcrPid);
            if (ch.VideoPid > 0) l.Add(ch.VideoPid);
            foreach (var a in ch.Audio) l.Add(a.Pid);
            if (ch.TeletextPid > 0) l.Add(ch.TeletextPid);
            foreach (var s in ch.SubtitlePids) l.Add(s);
            l.Add(0x11);        // SDT: VLC shows the service name
            return l.Distinct();
        }

        // ------------------------------------------------------------ IMdApiApplication (requests plugins may send)

        public void RequestChannelNumber(int number) { Log.Info("MD-API", "A plugin asked for channel number " + number + " (ignored, as in AltDVB)"); }
        public void RequestCatScan() { }
        public void RequestSaveChannels() { }
        public Channel FindChannel(int sid, int frequencyKHz, Polarization? pol)
        {
            var c = _current;
            return c != null && c.Sid == sid ? c : null;
        }

        // ------------------------------------------------------------ settings / status

        public void SetPluginEnabled(string file, bool on)
        {
            var pl = MdApi.Plugins.FirstOrDefault(p => string.Equals(p.FileName, file, StringComparison.OrdinalIgnoreCase));
            if (pl != null) MdApi.SetEnabled(pl, on);
        }

        public string OpenPlugin(string file)
        {
            var pl = MdApi.Plugins.FirstOrDefault(p => string.Equals(p.FileName, file, StringComparison.OrdinalIgnoreCase));
            if (pl == null) return "not found";
            string reason;
            return MdApi.OpenPlugin(pl, out reason) ? null : reason ?? "not possible";
        }

        /// <summary>Plugins, FFDecsa, keys and the current program as JSON for the interface.</summary>
        public JsonObject Status()
        {
            var plugins = new JsonArray();
            foreach (var p in MdApi.Plugins)
            {
                plugins.Add(new JsonObject
                {
                    ["file"] = p.FileName,
                    ["name"] = p.Name,
                    ["state"] = p.State.ToString(),
                    ["status"] = p.Status,
                    ["enabled"] = p.Enabled,
                    ["arch"] = p.Architecture,
                    ["filters"] = p.FilterCount,
                    ["sections"] = p.SectionsDelivered,
                    ["packets"] = p.PacketsDelivered,
                    ["cbAvgUs"] = Math.Round(p.CallbackAvgUs),
                    ["cbMaxMs"] = Math.Round(p.CallbackMaxMs, 1),
                    ["canOpen"] = p.Started && p.X.OnHotKey != null,
                });
            }
            var ch = _current;
            bool scrambledOut = (DateTime.UtcNow - Router.LastScrambledOutput).TotalSeconds < 2;
            bool flowing = (DateTime.UtcNow - Router.LastProgramPacket).TotalSeconds < 2;
            string vs = _verifyState;
            // "descrambled" only after the check found valid PES headers: FFDecsa clears the scrambling bits even with a wrong key
            string progState = !_programActive ? "waiting" : !flowing ? "nodata"
                : vs == "clear" ? "free" : vs == "verified" ? "descrambled" : vs == "failed" ? "badkey"
                : vs == "nokey" || vs == "nocsa" ? "scrambled" : vs == "checking" ? "checking"
                : scrambledOut ? "scrambled" : "waiting";
            JsonObject biss = null;
            string bissId = _bissId, bissProblem = _bissProblem;
            if (ch != null && _programRunning && (bissId != null || bissProblem != null))
            {
                string bs = bissProblem != null ? "invalid"
                    : Csa.KeySource != "BISS" ? "replaced"
                    : vs == "verified" ? "verified" : vs == "failed" ? "failed" : vs == "clear" ? "clear"
                    : !Csa.Loaded ? "nocsa" : _programActive ? "checking" : "waiting";
                biss = new JsonObject
                {
                    ["id"] = bissId,
                    ["label"] = _bissLabel,
                    ["state"] = bs,
                    ["problem"] = bissProblem,
                    ["pesOk"] = Interlocked.Read(ref _sOk),
                    ["pesBad"] = Interlocked.Read(ref _sBad),
                    ["channel"] = ch.Name,
                };
            }
            return new JsonObject
            {
                ["pluginsFolder"] = AppPaths.Plugins,
                ["csaFolder"] = AppPaths.Csa,
                ["loading"] = MdApi.Loading,
                ["crashed"] = MdApi.CrashedPlugin,
                ["plugins"] = plugins,
                ["csa"] = new JsonObject
                {
                    ["loaded"] = Csa.Loaded,
                    ["path"] = Csa.Loaded ? Csa.DllPath : null,
                    ["error"] = Csa.Loaded ? null : Csa.LoadError,
                    ["even"] = Csa.EvenHex,
                    ["odd"] = Csa.OddHex,
                    ["source"] = Csa.KeySource,
                    ["count"] = Csa.CwCount,
                    ["last"] = Csa.CwCount > 0 ? Csa.LastKeyTime.ToString("HH:mm:ss") : null,
                },
                ["program"] = ch == null ? null : new JsonObject
                {
                    ["sid"] = ch.Sid,
                    ["name"] = ch.Name,
                    ["pmt"] = ch.PmtPid,
                    ["ca"] = string.Join(" ", ch.Ca.Select(c => c.CaSystemId.ToString("X4") + "/0x" + c.EcmPid.ToString("X4"))),
                    ["active"] = _programActive,
                    ["state"] = progState,
                },
                ["biss"] = biss,
            };
        }

        private long _lastStatus;
        private void RaiseStatus()
        {
            // at most 4 updates per second
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastStatus) < 250) return;
            Interlocked.Exchange(ref _lastStatus, now);
            var h = StatusChanged;
            if (h != null) try { h(); } catch { }
        }

        private static AppSettings LoadSettings(string file)
        {
            try
            {
                if (File.Exists(file)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file)) ?? new AppSettings();
            }
            catch (Exception ex) { Log.Warn("Settings", "Plugin settings unreadable (" + ex.Message + ") - defaults used"); }
            return new AppSettings();
        }

        public void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_settingsFile));
                string tmp = _settingsFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, _settingsFile, true);
            }
            catch (Exception ex) { Log.Warn("Settings", "Plugin settings not saved: " + ex.Message); }
        }

        public void Dispose()
        {
            var vt = _verifyTimer;
            _verifyTimer = null;
            if (vt != null) vt.Dispose();
            StopPsi();
            try { MdApi.Dispose(); } catch (Exception ex) { Log.Error("MD-API", "Shutdown", ex); }
            Router.RemoveProgramSink(this);
            Router.Dispose();
            Csa.Dispose();
        }
    }
}
