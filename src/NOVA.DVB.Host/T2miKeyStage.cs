using System.Text.Json.Nodes;
using NOVA.Core.Psi;
using NOVA.Logging;
using Plug = MouadDVB.Plugins;

namespace NOVA.DVB.Host;

/// <summary>
/// BISS on the T2-MI PID. Some T2-MI feeds (terrestrial distribution over satellite) scramble the PID that carries
/// T2-MI, so the T2-MI packets can only be found after that PID is descrambled. This stage takes the packets of that
/// PID from the raw transponder stream, descrambles them with FFDecsa (DVB-CSA, BISS key) and hands them to the T2-MI
/// decapsulation. The inner transport stream then goes on as usual (scan, guide, plugins, player).
/// Proof that the key is right: T2-MI packets whose CRC32 is valid appear (T2miDemux.T2miPackets > 0).
/// Feed runs on the capture thread; SetKey/Clear on the command thread.
/// </summary>
internal sealed unsafe class T2miKeyStage : IDisposable
{
    private const int Batch = 256;                       // packets per FFDecsa call (it works in groups)
    private readonly Plug.CsaDescrambler _csa = new();
    private readonly TsAligner _aligner;
    private readonly byte[] _batch = new byte[TsAligner.PacketSize * Batch];
    private int _n;
    private T2miDemux? _target;
    private volatile int _pid = -1;
    private long _scrambled, _notDescrambled, _packets, _pusi;
    private string? _loggedState;
    private int _dumped;                                 // diagnostic: first descrambled packets logged

    // Diagnostic: write the first few MB of the descrambled PID to a .ts file, so the real T2-MI framing can be
    // checked offline when a key is right (clean padding) but no CRC-valid T2-MI packet is found. Armed on SetKey.
    private readonly object _dumpLock = new();
    private System.IO.FileStream? _dump;
    private long _dumpWritten;
    private bool _dumpArm;
    private string? _dumpPath;
    private const long DumpCap = 6L * 1024 * 1024;

    public T2miKeyStage() { _aligner = new TsAligner(OnPacket); }

    /// <summary>A key is set: packets of the T2-MI PID go through this stage.</summary>
    public bool Active => _pid >= 0;
    public string? KeyId { get; private set; }
    public string? Label { get; private set; }

    /// <summary>Sets the key for the T2-MI PID. Returns null when it is in use, otherwise why not.</summary>
    public string? SetKey(int pid, string key, string? id, string? label)
    {
        string? why = Plug.CsaDescrambler.BissProblem(key);
        if (why != null) { Clear(); return why; }
        _csa.Load();
        _pid = -1;                                       // nothing passes while the key changes
        _csa.ClearKeys();
        _csa.SetFixedKey(Plug.CsaDescrambler.ParseBiss(key)!, "BISS (T2-MI PID)");
        Interlocked.Exchange(ref _scrambled, 0);
        Interlocked.Exchange(ref _notDescrambled, 0);
        Interlocked.Exchange(ref _packets, 0);
        Interlocked.Exchange(ref _pusi, 0);
        KeyId = id; Label = label;
        _loggedState = null;
        _dumped = 0;
        lock (_dumpLock)
        {
            _dump?.Dispose(); _dump = null; _dumpWritten = 0; _dumpArm = true;
            _dumpPath = System.IO.Path.Combine(DataFolder.Path, $"t2mi-dump-{pid}.bin");
        }
        _pid = pid;
        Log.Info($"[BISS] Key {Plug.CsaDescrambler.MaskKey(key)} ({label}) set for T2-MI PID {pid}" +
                 (_csa.Loaded ? " - descrambled before T2-MI" : " - FFDecsa.dll is not loaded, nothing can be descrambled"));
        return _csa.Loaded ? null : _csa.LoadError ?? "FFDecsa.dll is not loaded";
    }

    public void Clear()
    {
        if (_pid < 0 && KeyId == null) return;
        _pid = -1;
        KeyId = null; Label = null;
        _csa.ClearKeys();
        lock (_dumpLock) { _dump?.Dispose(); _dump = null; _dumpArm = false; }
    }

    /// <summary>Raw transponder bytes in; the descrambled packets of the T2-MI PID go to the T2-MI decapsulation.</summary>
    public void Feed(byte[] data, int length, T2miDemux t2)
    {
        _target = t2;
        _aligner.Feed(data, length);
        Flush();
    }

    private void OnPacket(byte[] p, int o)
    {
        int pid = ((p[o + 1] & 0x1F) << 8) | p[o + 2];
        if (pid != _pid) return;
        Buffer.BlockCopy(p, o, _batch, _n * TsAligner.PacketSize, TsAligner.PacketSize);
        if (++_n == Batch) Flush();
    }

    private void Flush()
    {
        int n = _n;
        if (n == 0) return;
        _n = 0;
        int scr = 0, still = 0;
        for (int i = 0; i < n; i++) if ((_batch[i * TsAligner.PacketSize + 3] & 0xC0) != 0) scr++;
        if (scr > 0)
        {
            fixed (byte* b = _batch) _csa.Descramble(b, n);
            for (int i = 0; i < n; i++) if ((_batch[i * TsAligner.PacketSize + 3] & 0xC0) != 0) still++;
        }
        Interlocked.Add(ref _packets, n);
        Interlocked.Add(ref _scrambled, scr);
        Interlocked.Add(ref _notDescrambled, still);
        // Diagnostic: the first descrambled packets as hex (whether or not they carry PUSI), plus a count of how many
        // packets set PUSI. A correct key shows a plausible T2-MI structure after the pointer field (packet type 0x00,
        // sane length); a wrong key shows random bytes; no PUSI at all means the demux can never sync on this carrier.
        for (int i = 0; i < n; i++) if ((_batch[i * TsAligner.PacketSize + 1] & 0x40) != 0) Interlocked.Increment(ref _pusi);
        for (int i = 0; i < n && _dumped < 4; i++)
        {
            int b = i * TsAligner.PacketSize;
            bool pusi = (_batch[b + 1] & 0x40) != 0;
            var sb = new System.Text.StringBuilder();
            for (int k = 0; k < 28 && k < TsAligner.PacketSize; k++) sb.Append(_batch[b + k].ToString("X2")).Append(k == 3 || k == 4 ? '|' : ' ');
            Log.Info($"[BISS] T2-MI PID {_pid} descrambled packet (pusi={pusi}): {sb}");
            _dumped++;
        }
        if (_dumpArm) DumpWrite(n);
        _target?.Feed(_batch, n * TsAligner.PacketSize);
    }

    /// <summary>Append the descrambled PID batch to the dump file until the cap is reached, then close it.</summary>
    private void DumpWrite(int n)
    {
        lock (_dumpLock)
        {
            if (!_dumpArm) return;
            try
            {
                if (_dump == null && _dumpPath != null)
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_dumpPath)!);
                    _dump = new System.IO.FileStream(_dumpPath, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.Read);
                    Log.Info($"[BISS] Writing descrambled PID {_pid} to {_dumpPath} (first {DumpCap / (1024 * 1024)} MB) for offline T2-MI analysis");
                }
                if (_dump == null) { _dumpArm = false; return; }
                long room = DumpCap - _dumpWritten;
                if (room <= 0) { FinishDump(); return; }
                int w = (int)Math.Min(room, (long)n * TsAligner.PacketSize);
                _dump.Write(_batch, 0, w);
                _dumpWritten += w;
                if (_dumpWritten >= DumpCap) FinishDump();
            }
            catch (Exception e) { Log.Warn($"[BISS] descrambled PID dump failed: {e.Message}"); _dump?.Dispose(); _dump = null; _dumpArm = false; }
        }
    }

    private void FinishDump()
    {
        _dump?.Flush(); _dump?.Dispose(); _dump = null; _dumpArm = false;
        Log.Info($"[BISS] Descrambled PID dump complete: {_dumpWritten} bytes at {_dumpPath}");
    }

    /// <summary>
    /// State for the interface: waiting (no packet on the PID yet), nocsa, verified (CRC-valid T2-MI packets after
    /// descrambling), failed (many packets descrambled but no valid T2-MI packet: wrong key or wrong PID), checking.
    /// </summary>
    public JsonObject? State(T2miDemux? t2)
    {
        if (!Active) return null;
        long packets = Interlocked.Read(ref _packets), scr = Interlocked.Read(ref _scrambled), still = Interlocked.Read(ref _notDescrambled);
        // Proof the key is right: either CRC-valid T2-MI packets, or (TS-in-TS encapsulation, e.g. Abertis) a recovered
        // inner transport stream after descrambling.
        long t2Ok = (t2?.T2miPackets ?? 0) + (t2?.TsPackets ?? 0);
        string state = !_csa.Loaded ? "nocsa" : packets == 0 ? "waiting" : t2Ok > 0 ? "verified"
            : scr > 0 && still >= scr ? "nocsa" : packets > 5000 ? "failed" : "checking";
        if (state != _loggedState && state != "checking")
        {
            _loggedState = state;
            Log.Info($"[BISS] T2-MI PID {_pid} ({Label}): {state}{Summary()}, {t2Ok} T2-MI packets with a valid CRC");
        }
        return new JsonObject
        {
            ["id"] = KeyId, ["label"] = Label, ["pid"] = _pid, ["state"] = state,
            ["packets"] = packets, ["scrambled"] = scr, ["notDescrambled"] = still, ["t2miPackets"] = t2Ok,
            ["csaLoaded"] = _csa.Loaded, ["csaError"] = _csa.Loaded ? null : (_csa.LoadError ?? "FFDecsa.dll was not found"),
        };
    }

    /// <summary>For the log: what reached the stage. 0 packets = wrong PID; all still scrambled = FFDecsa did nothing;
    /// descrambled but no T2-MI packet = wrong key (or the PID is not T2-MI).</summary>
    public string Summary() => !Active ? "" :
        $"; key stage: {Interlocked.Read(ref _packets)} packets on PID {_pid}, {Interlocked.Read(ref _scrambled)} scrambled, " +
        $"{Interlocked.Read(ref _notDescrambled)} still scrambled after FFDecsa, {Interlocked.Read(ref _pusi)} with PUSI{(_csa.Loaded ? "" : " (FFDecsa.dll not loaded)")}";

    public void Dispose()
    {
        lock (_dumpLock) { _dump?.Dispose(); _dump = null; _dumpArm = false; }
        _csa.Dispose();
    }
}
