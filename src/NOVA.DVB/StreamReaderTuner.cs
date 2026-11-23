using System.Runtime.InteropServices;
using NOVA.Core;
using NOVA.Logging;

namespace NOVA.DVB;

/// <summary>
/// The local card through CrazyCat's StreamReader.dll (StreamReaderEx API 3.3, the library behind CrazyScan,
/// BLScan2, EBSpro and DVB Dream's blind scan). Declarations follow the SDK's StreamReader.h and StreamReaderDLL.h:
/// every function is cdecl (WINAPIV), the data, enumeration and blind-scan callbacks are stdcall, SEARCH_RESULT has
/// the default 8-byte packing (120 bytes on x86). StreamReader.dll is not shipped with YOURINADVB: the user copies it
/// (32-bit) beside the engine or the app. It opens the card itself, so it is used instead of BDA, never beside it.
/// </summary>
public sealed class StreamReaderTuner : ITunerDevice
{
    // ---------------------------------------------------------------- SDK constants (StreamReader.h)
    private const ushort FullTsPid = 8192;           // MPID: fake PID for the full transport stream
    private const uint CallbackStdcall = 0x02, Blocks4K = 2;
    private const uint SR_SIGNALEX = 0x08, SR_DISEQC10 = 0x20, SR_DISEQC1X = 0x40, SR_DISEQC2X = 0x80,
        SR_RFSCAN = 0x100, SR_MISSEL = 0x800, SR_BLSCAN2 = 0x20000, SR_PLSSEL = 0x40000;
    public const int SearchResultSize = 120;

    // ---------------------------------------------------------------- function types
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnVoid();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnInt(int index);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint FnCaps();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnEnumEx(EnumCallbackEx cb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnEnum(EnumCallback cb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSetChannelExEx(uint freq, uint sr, uint pol, uint fec, uint lof1, uint lof2, uint lofsw, uint mod, uint inv, uint pilot, uint rolloff);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSetChannelEx(uint freq, uint sr, uint pol, uint fec, uint lof1, uint lof2, uint lofsw, uint mod);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSetChannel(uint freq, uint sr, uint pol, uint fec, uint lof1, uint lof2, uint lofsw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSetFilter(ushort pid, IntPtr func, uint callbackType, uint size, out uint filterNum);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnDelFilter(uint filterNum);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnDiseqcCmd(byte[] cmd, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnDiseqc(uint type, byte data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSignalExEx(out int present, out int locked, out int rfLevel, out float snr, out float ber);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnStatistic([Out] int[] stat4);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnMisSel(int enable, byte filter, byte mask);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnPlsSel(byte mode, uint code);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnBlScan2(uint start, uint stop, uint pol, uint lof1, uint lof2, uint lofsw, IntPtr results, ref uint count, IntPtr callback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnRfScan(uint freq, uint pol, uint lof1, uint lof2, uint lofsw, out double rfLevel);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void TsCallback(IntPtr data, IntPtr length);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void EnumCallbackEx(int index, IntPtr name, int type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void EnumCallback(int index, IntPtr name);

    // ---------------------------------------------------------------- the library (loaded once per process)
    private static IntPtr _lib;
    private static string _libPath = "";
    private static readonly object LibGate = new();

    private static T? Fn<T>(string name) where T : Delegate =>
        _lib != IntPtr.Zero && NativeLibrary.TryGetExport(_lib, name, out var p) ? Marshal.GetDelegateForFunctionPointer<T>(p) : null;

    /// <summary>Where StreamReader.dll is looked for: beside the engine, beside the app, and their StreamReader folders.</summary>
    public static IEnumerable<string> Candidates()
    {
        var engine = AppContext.BaseDirectory;
        var app = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(engine)) ?? engine;
        foreach (var dir in new[] { engine, Path.Combine(engine, "StreamReader"), app, Path.Combine(app, "StreamReader") })
            yield return Path.Combine(dir, "StreamReader.dll");
    }

    public static string? FindLibrary() => Candidates().FirstOrDefault(File.Exists);

    private const uint LoadWithAlteredSearchPath = 0x00000008;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string fileName, IntPtr reserved, uint flags);

    /// <summary>The usual Windows loader errors in words, with what to do.</summary>
    public static string LoadErrorText(int code) => code switch
    {
        126 => "a file it needs is missing (ksproxy.ax / Windows media components, or a file that came with this StreamReader.dll)",
        193 => "wrong build: a 32-bit StreamReader.dll is needed",
        998 => "it crashed while starting (often a driver or protection problem)",
        1114 => "it refused to start: StreamReader found no supported card, or its driver is not installed",
        5 => "access denied (unblock the file in its Properties, or check the antivirus)",
        _ => new System.ComponentModel.Win32Exception(code).Message,
    };

    /// <summary>Loads StreamReader.dll. False (with the reason) when it is missing or cannot load (wrong bitness).</summary>
    public static bool EnsureLoaded(out string error)
    {
        lock (LibGate)
        {
            error = "";
            if (_lib != IntPtr.Zero) return true;
            var path = FindLibrary();
            if (path == null) { error = "StreamReader.dll not found"; return false; }
            // Loaded with the Windows loader directly, so the real reason of a failure is known (.NET only says
            // "Dll was not found" for every failure). Its own folder is the search path for its dependencies and the
            // current folder while it starts, so StreamReader.ini and the log beside it are found.
            string? dir = Path.GetDirectoryName(path);
            string cwd = Environment.CurrentDirectory;
            try
            {
                if (dir != null) Environment.CurrentDirectory = dir;
                IntPtr h = LoadLibraryExW(path, IntPtr.Zero, LoadWithAlteredSearchPath);
                int code = h == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
                if (h == IntPtr.Zero)
                {
                    error = $"StreamReader.dll could not be loaded: {LoadErrorText(code)} (Windows error {code}, {path})";
                    Log.Warn($"StreamReader: {error}; this process is {(Environment.Is64BitProcess ? "64" : "32")}-bit");
                    return false;
                }
                _lib = h;
                _libPath = path;
                Log.Info($"StreamReader: loaded {path}");
                return true;
            }
            catch (Exception ex)
            {
                error = $"StreamReader.dll could not be loaded ({ex.Message}).";
                return false;
            }
            finally { try { Environment.CurrentDirectory = cwd; } catch (IOException) { } }
        }
    }

    /// <summary>Devices StreamReader sees (CheckForDVBExEx, else CheckForDVBEx). Empty when the library is missing.</summary>
    public static List<(int Index, string Name, int Type)> ListDevices(out string error)
    {
        var list = new List<(int, string, int)>();
        if (!EnsureLoaded(out error)) return list;
        try
        {
            var ex2 = Fn<FnEnumEx>("CheckForDVBExEx");
            if (ex2 != null)
            {
                EnumCallbackEx cb = (i, n, t) => list.Add((i, Marshal.PtrToStringAnsi(n) ?? $"Device {i}", t));
                if (ex2(cb) == 0) error = "CheckForDVBExEx found no device";
                GC.KeepAlive(cb);
                return list;
            }
            var ex1 = Fn<FnEnum>("CheckForDVBEx");
            if (ex1 != null)
            {
                EnumCallback cb = (i, n) => list.Add((i, Marshal.PtrToStringAnsi(n) ?? $"Device {i}", 0));
                if (ex1(cb) == 0) error = "CheckForDVBEx found no device";
                GC.KeepAlive(cb);
                return list;
            }
            var basic = Fn<FnVoid>("CheckForDVB");
            if (basic != null && basic() != 0) list.Add((0, "StreamReader device", 0));
            else error = "CheckForDVB found no device";
        }
        catch (Exception e) { error = e.Message; }
        return list;
    }

    // ---------------------------------------------------------------- instance

    private readonly TsCallback _onTs;           // kept alive for the life of the filter
    private readonly uint _caps;
    private uint _filter;
    private bool _filterSet;
    private byte[] _buf = new byte[65536];
    private long _bytes, _lastBytes, _lastTicks;
    private int _lastMotor;
    private bool _disposed;
    private readonly object _gate = new();

    public event Action<byte[], int>? Data;
    public string Name { get; }
    public TunerCapabilities Capabilities { get; } = new();
    public string StreamStatus { get; private set; } = "";
    public string LibraryPath => _libPath;

    public StreamReaderTuner(int index)
    {
        if (!EnsureLoaded(out var err)) throw new InvalidOperationException(err);
        var devices = ListDevices(out var listErr);
        var startEx = Fn<FnInt>("StartDVBEx");
        bool ok = startEx != null ? startEx(index) != 0 : (Fn<FnVoid>("StartDVB")?.Invoke() ?? 0) != 0;
        if (!ok) throw new InvalidOperationException($"StreamReader could not start device {index}{(listErr.Length > 0 ? $" ({listErr})" : "")}");
        Name = devices.FirstOrDefault(d => d.Index == index).Name is { Length: > 0 } n ? $"{n} (StreamReader)" : $"StreamReader device {index}";
        _caps = Fn<FnCaps>("GetCaps")?.Invoke() ?? 0;
        _onTs = OnTs;
        var c = Capabilities;
        c.SourceKind = "streamreader";
        c.Extension = "streamreader";
        c.CanRfTune = true;
        c.CanScan = true;
        c.HasSignal = true;
        c.Dvbs2Params = true;
        c.LnbPowerControl = true;
        c.ToneControl = true;
        c.RawDiseqc = (_caps & (SR_DISEQC1X | SR_DISEQC2X)) != 0 && Fn<FnDiseqcCmd>("SendDiseqCmd") != null;
        c.SnrDb = (_caps & SR_SIGNALEX) != 0 && Fn<FnSignalExEx>("GetSignalExEx") != null;
        c.BlindScan = (_caps & SR_BLSCAN2) != 0 && Fn<FnBlScan2>("BLScan2") != null;
        c.Spectrum = (_caps & SR_RFSCAN) != 0 && Fn<FnRfScan>("RFScan") != null;
        Log.Info($"StreamReader: started {Name}, caps 0x{_caps:X8} (SNR dB {c.SnrDb}, BLScan2 {c.BlindScan}, RFScan {c.Spectrum}, raw DiSEqC {c.RawDiseqc})");
    }

    private void OnTs(IntPtr data, IntPtr length)
    {
        int n = (int)length;
        if (n <= 0 || data == IntPtr.Zero || _disposed) return;
        var buf = _buf;
        if (buf.Length < n) _buf = buf = new byte[n];
        Marshal.Copy(data, buf, 0, n);
        Interlocked.Add(ref _bytes, n);
        try { Data?.Invoke(buf, n); }
        catch (Exception ex) { Log.Warn($"StreamReader data: {ex.Message}"); }
    }

    // ---------------------------------------------------------------- mapping to the SDK's enums

    private static uint PolCode(string pol) => pol switch { "V" => 1, "L" => 2, "R" => 3, _ => 0 };

    private static uint FecCode(string fec) => fec switch
    {
        "1/2" => 1, "2/3" => 2, "3/4" => 3, "4/5" => 4, "5/6" => 5, "6/7" => 6, "7/8" => 7, "8/9" => 8, "9/10" => 9,
        "1/4" => 10, "1/3" => 11, "2/5" => 12, "3/5" => 13, _ => 0,
    };

    /// <summary>MOD_TYPE: DVB-S QPSK = 1, DVB-S2 QPSK = 5, 8PSK = 2, 16APSK = 3, 32APSK = 4, auto = 0.</summary>
    private static uint ModCode(TuneRequest r) => r.Mod switch
    {
        "8PSK" => 2, "16APSK" => 3, "32APSK" => 4,
        "QPSK" => r.Std == "DVB-S2" ? 5u : 1u,
        _ => 0,
    };

    private static uint RollOffCode(string ro) => ro switch { "0.35" => 1, "0.25" => 2, "0.20" => 3, "0.15" => 4, "0.10" => 5, "0.05" => 6, _ => 0 };
    private static uint PilotCode(string p) => p switch { "Off" => 1, "On" => 2, _ => 0 };

    /// <summary>LOFs in kHz. A single LNB (no switch frequency) is passed as LOFSW = 0, which StreamReader reads as "LOF1 only".</summary>
    private static (uint Lof1, uint Lof2, uint LofSw) Lofs(LnbConfig l)
    {
        if (l.SwitchMHz <= 0) return ((uint)l.LowMHz * 1000, (uint)l.LowMHz * 1000, 0);
        return ((uint)l.LowMHz * 1000, (uint)l.HighMHz * 1000, (uint)l.SwitchMHz * 1000);
    }

    // ---------------------------------------------------------------- ITunerDevice

    public void Tune(TuneRequest r)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_filterSet) { Fn<FnDelFilter>("DelFilter")?.Invoke(_filter); _filterSet = false; }
            Switch(r);
            ApplyStream(r);
            var (lof1, lof2, lofsw) = Lofs(r.Lnb);
            uint freq = (uint)r.FreqMHz * 1000, sr = (uint)r.SymbolRate * 1000, pol = PolCode(r.Pol), fec = FecCode(r.Fec);
            int locked;
            var exex = Fn<FnSetChannelExEx>("SetChannelExEx");
            if (exex != null) locked = exex(freq, sr, pol, fec, lof1, lof2, lofsw, ModCode(r), 0, PilotCode(r.Pilot), RollOffCode(r.RollOff));
            else if (Fn<FnSetChannelEx>("SetChannelEx") is { } ex) locked = ex(freq, sr, pol, fec, lof1, lof2, lofsw, ModCode(r));
            else locked = Fn<FnSetChannel>("SetChannel")?.Invoke(freq, sr, pol, fec, lof1, lof2, lofsw) ?? 0;
            // The full-TS filter is set again after each tune, as the SDK demo does (SetChannel -> SetFilter).
            var setFilter = Fn<FnSetFilter>("SetFilter") ?? throw new InvalidOperationException("StreamReader.dll has no SetFilter");
            if (setFilter(FullTsPid, Marshal.GetFunctionPointerForDelegate(_onTs), CallbackStdcall, Blocks4K, out _filter) != 0) _filterSet = true;
            else Log.Warn("StreamReader: SetFilter for the full transport stream failed");
            Log.Info($"StreamReader: tuned {r.FreqMHz} {r.Pol} {r.SymbolRate} {r.Std} {r.Mod} {r.Fec}, lock={locked != 0}{(r.Isi >= 0 ? $", stream {r.Isi}" : "")}");
        }
    }

    /// <summary>DiSEqC as the BDA tuner does it (committed, uncommitted, motor); tone and voltage are set by SetChannel.</summary>
    private void Switch(TuneRequest r)
    {
        if (r.Diseqc == "None") return;
        bool horizontal = r.Pol is "H" or "L";
        bool high = r.Lnb.IsHighBand(r.FreqMHz);
        if (r.Port >= 0)
        {
            if (!SendDiseqc(Diseqc.Committed(r.Port, horizontal, high)))
            {
                // no raw DiSEqC: the SDK's DiSEqC 1.0 call (MULTI) with the same committed byte
                byte data = (byte)(0xF0 | (r.Port << 2) | (horizontal ? 0x02 : 0x00) | (high ? 0x01 : 0x00));
                Fn<FnDiseqc>("SendDiSEqC")?.Invoke(2, data);
            }
            Thread.Sleep(60);
        }
        if (r.Diseqc is "1.1" or "1.2" && r.Uncommitted >= 0) { SendDiseqc(Diseqc.Uncommitted(r.Uncommitted)); Thread.Sleep(60); }
        if (r.Diseqc == "1.2" && r.MotorPosition > 0 && r.MotorPosition != _lastMotor)
        {
            SendDiseqc(Diseqc.MotorGoto(r.MotorPosition));
            _lastMotor = r.MotorPosition;
            Thread.Sleep(60);
        }
    }

    /// <summary>Multistream (MISSel) and PLS (PLSSel), when the card reports them.</summary>
    private void ApplyStream(TuneRequest r)
    {
        var parts = new List<string>();
        if ((_caps & SR_MISSEL) != 0 && Fn<FnMisSel>("MISSel") is { } mis)
        {
            bool on = r.Isi >= 0;
            int ok = mis(on ? 1 : 0, (byte)Math.Clamp(on ? r.Isi : 0, 0, 255), 0xFF);
            if (on) parts.Add($"stream {r.Isi} {(ok != 0 ? "accepted" : "refused")}");
        }
        else if (r.Isi >= 0) parts.Add("this card does not report multistream (MISSel)");
        int mode = r.PlsMode switch { "Gold" => 1, "Combo" => 2, _ => 0 };
        if (r.PlsCode > 0 || mode != 0 || (_caps & SR_PLSSEL) != 0)
        {
            if ((_caps & SR_PLSSEL) != 0 && Fn<FnPlsSel>("PLSSel") is { } pls)
            {
                int ok = pls((byte)mode, (uint)Math.Clamp(r.PlsCode, 0, 0x3FFFF));
                if (r.PlsCode > 0 || mode != 0) parts.Add($"PLS {r.PlsMode} {r.PlsCode} {(ok != 0 ? "accepted" : "refused")}");
            }
            else if (r.PlsCode > 0 || mode != 0) parts.Add("this card does not report PLS (PLSSel)");
        }
        StreamStatus = string.Join(", ", parts);
    }

    public SignalStatus ReadSignal()
    {
        long now = Environment.TickCount64, total = Interlocked.Read(ref _bytes);
        int kbps = now > _lastTicks ? (int)((total - _lastBytes) * 8 / (now - _lastTicks)) : 0;
        _lastTicks = now;
        _lastBytes = total;
        var s = new SignalStatus { BitrateKbps = kbps };
        lock (_gate)
        {
            if (_disposed) return s;
            try
            {
                // Statistic: [0] locked, [1] quality %, [2] present, [3] strength
                if (Fn<FnStatistic>("Statistic") is { } stat)
                {
                    var a = new int[4];
                    if (stat(a) != 0)
                    {
                        s.Available = true;
                        s.Locked = a[0] != 0;
                        s.Present = a[2] != 0;
                        s.Quality = Math.Clamp(a[1], 0, 100);
                        s.Strength = a[3];
                    }
                }
                if (Capabilities.SnrDb && Fn<FnSignalExEx>("GetSignalExEx") is { } ex && ex(out int present, out int locked, out int rf, out float snr, out float ber) != 0)
                {
                    s.Available = true;
                    s.Locked |= locked != 0;
                    s.Present |= present != 0;
                    if (rf is < 0 and >= -120) s.RfLevelDbm = rf;
                    if (float.IsFinite(snr) && snr > 0 && snr < 60) s.SnrDb = Math.Round(snr, 1);
                    if (float.IsFinite(ber) && ber >= 0) s.Ber = ber;
                }
            }
            catch (Exception ex) { Log.Warn($"StreamReader signal: {ex.Message}"); }
        }
        return s;
    }

    public bool SendDiseqc(byte[] message)
    {
        if (message.Length == 0) return false;
        var raw = Fn<FnDiseqcCmd>("SendDiseqCmd");
        return raw != null && raw(message, (uint)message.Length) != 0;
    }

    // ---------------------------------------------------------------- blind scan and RF scan

    /// <summary>One carrier found by BLScan2 (SEARCH_RESULT, frequencies in MHz, symbol rate in kS/s).</summary>
    public sealed record Carrier(bool Locked, double FreqMHz, string Pol, int SymbolRateK, string Std, string Mod, string Fec, int[] Streams, double SnrDb, int RfLevelDbm, double CarrierWidthMHz);

    /// <summary>
    /// BLScan2 over [startMHz, stopMHz] for one polarisation, split at the LNB switch frequency as the SDK's BLScan2
    /// tool does. The result buffer holds 2048 carriers per call (the SDK tool uses 200 for a whole run).
    /// </summary>
    public List<Carrier> BlindScan(int startMHz, int stopMHz, string pol, LnbConfig lnb, TuneRequest? switching, Func<bool> cancelled)
    {
        var found = new List<Carrier>();
        var fn = Fn<FnBlScan2>("BLScan2");
        if (fn == null || !Capabilities.BlindScan) return found;
        var (lof1, lof2, lofsw) = Lofs(lnb);
        var ranges = new List<(int, int)>();
        int sw = (int)(lofsw / 1000);
        if (lofsw > 0 && startMHz < sw && stopMHz > sw) { ranges.Add((startMHz, sw)); ranges.Add((sw, stopMHz)); }
        else ranges.Add((startMHz, stopMHz));
        const int Capacity = 2048;
        IntPtr buffer = Marshal.AllocHGlobal(Capacity * SearchResultSize);
        try
        {
            foreach (var (a, b) in ranges)
            {
                if (cancelled()) break;
                lock (_gate)
                {
                    if (_disposed) break;
                    if (_filterSet) { Fn<FnDelFilter>("DelFilter")?.Invoke(_filter); _filterSet = false; }
                    if (switching != null)
                    {
                        var req = new TuneRequest { FreqMHz = a, Pol = pol, Lnb = lnb, Diseqc = switching.Diseqc, Port = switching.Port, Uncommitted = switching.Uncommitted, MotorPosition = switching.MotorPosition };
                        Switch(req);
                    }
                    for (int i = 0; i < Capacity * SearchResultSize; i += 8) Marshal.WriteInt64(buffer, i, 0);
                    uint count = 0;
                    int ok = fn((uint)a * 1000, (uint)b * 1000, PolCode(pol), lof1, lof2, lofsw, buffer, ref count, IntPtr.Zero);
                    int n = (int)Math.Min(count, (uint)Capacity);
                    Log.Info($"StreamReader: BLScan2 {a}-{b} MHz {pol}: {(ok != 0 ? "ok" : "failed")}, {n} carrier(s)");
                    for (int i = 0; i < n; i++) found.Add(ReadCarrier(buffer + i * SearchResultSize, pol));
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return found;
    }

    /// <summary>Reads one SEARCH_RESULT (StreamReader.h; offsets for the default 8-byte packing on x86).</summary>
    public static Carrier ReadCarrier(IntPtr p, string pol)
    {
        int I(int off) => Marshal.ReadInt32(p, off);
        uint freq = (uint)I(4), sr = (uint)I(12), std = (uint)I(16), mod = (uint)I(20), fec = (uint)I(24), mis = (uint)I(52);
        var streams = new int[Math.Min(mis, 16u)];           // MIS = number of input streams, IS[] their ids
        for (int i = 0; i < streams.Length; i++) streams[i] = Marshal.ReadByte(p, 56 + i);
        uint cw = (uint)I(80);
        int rf = I(88);
        double snr = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p, 96));
        string stdName = std switch { 1 => "DVB-S", 2 => "DVB-S2", 3 => "DSS", 4 => "Turbo", 5 => "DC2", _ => mod is 2 or 3 or 4 or 5 ? "DVB-S2" : "DVB-S" };
        string modName = mod switch { 1 => "QPSK", 2 => "8PSK", 3 => "16APSK", 4 => "32APSK", 5 => "QPSK", _ => "QPSK" };
        string fecName = fec switch
        {
            1 => "1/2", 2 => "2/3", 3 => "3/4", 4 => "4/5", 5 => "5/6", 6 => "6/7", 7 => "7/8", 8 => "8/9", 9 => "9/10",
            10 => "1/4", 11 => "1/3", 12 => "2/5", 13 => "3/5", _ => "Auto",
        };
        return new Carrier(I(0) != 0, freq / 1000.0, pol, (int)Math.Round(sr / 1000.0), stdName, modName, fecName, streams,
            double.IsFinite(snr) ? Math.Round(snr, 1) : 0, rf, cw / 1000.0);
    }

    /// <summary>RF level (dBm) every stepMHz across [startMHz, stopMHz] for one polarisation (RFScan).</summary>
    public List<(int FreqMHz, double Dbm)> RfScan(int startMHz, int stopMHz, int stepMHz, string pol, LnbConfig lnb, TuneRequest? switching, Func<bool> cancelled)
    {
        var points = new List<(int, double)>();
        var fn = Fn<FnRfScan>("RFScan");
        if (fn == null || !Capabilities.Spectrum) return points;
        var (lof1, lof2, lofsw) = Lofs(lnb);
        lock (_gate)
        {
            if (_disposed) return points;
            if (_filterSet) { Fn<FnDelFilter>("DelFilter")?.Invoke(_filter); _filterSet = false; }
            bool? lastHigh = null;
            for (int f = startMHz; f <= stopMHz; f += Math.Max(1, stepMHz))
            {
                if (cancelled()) break;
                bool high = lnb.IsHighBand(f);
                if (switching != null && lastHigh != high)
                {
                    Switch(new TuneRequest { FreqMHz = f, Pol = pol, Lnb = lnb, Diseqc = switching.Diseqc, Port = switching.Port, Uncommitted = switching.Uncommitted, MotorPosition = switching.MotorPosition });
                    lastHigh = high;
                }
                if (fn((uint)f * 1000, PolCode(pol), lof1, lof2, lofsw, out double dbm) != 0 && double.IsFinite(dbm)) points.Add((f, Math.Round(dbm, 1)));
            }
        }
        return points;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_filterSet) Fn<FnDelFilter>("DelFilter")?.Invoke(_filter);
                Fn<FnVoid>("StopDVB")?.Invoke();
            }
            catch (Exception ex) { Log.Warn($"StreamReader stop: {ex.Message}"); }
            _filterSet = false;
        }
        // The library stays loaded: unloading a driver DLL while its threads may still run is unsafe.
    }
}
