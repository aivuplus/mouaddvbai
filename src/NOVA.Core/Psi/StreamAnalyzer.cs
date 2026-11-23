namespace NOVA.Core.Psi;

/// <summary>What was counted for one PID.</summary>
public sealed class PidStat
{
    public int Pid { get; init; }
    public long Packets { get; set; }
    /// <summary>Packets whose transport_scrambling_control bits are not 00.</summary>
    public long Scrambled { get; set; }
    /// <summary>Packets with payload_unit_start set (video and audio set it on every PES; a T2-MI feed from a
    /// professional modulator, like Abertis on 30W, and a TS-in-TS PID never do).</summary>
    public long UnitStarts { get; set; }
}

/// <summary>An evidence-based T2-MI finding: a PID whose payload really parsed as T2-MI packets (CRC-32 verified).</summary>
public sealed class T2miFinding
{
    public int Pid { get; init; }
    public long Packets { get; init; }
    public long BasebandFrames { get; init; }
    public long CrcErrors { get; init; }
    public int[] Plps { get; init; } = [];
    /// <summary>PLP whose inner stream was examined (the first one seen).</summary>
    public int Plp { get; init; }
    public long InnerPackets { get; init; }
    public List<PidStat> InnerPids { get; init; } = [];
    /// <summary>The PID carries a plain inner transport stream (TS-in-TS), not T2-MI framing.</summary>
    public bool Direct { get; init; }
}

/// <summary>
/// Looks at the raw transponder stream and reports what is really in it: the PIDs, which of them are scrambled,
/// and whether any PID carries T2-MI (decided only by CRC-32 verified T2-MI packets, never by assumption).
/// For each confirmed T2-MI PID the inner stream is rebuilt and counted too, so the inner PIDs and their
/// scrambling are known before anything is scanned.
/// </summary>
public sealed class StreamAnalyzer
{
    private const int MaxProbes = 12, ConfirmPackets = 3;
    /// <summary>Clear packets of a PID without any unit start before it is tried as T2-MI / TS-in-TS.</summary>
    private const int NoStartProbeAfter = 120;
    private readonly TsAligner _aligner;
    private readonly Dictionary<int, PidStat> _pids = [];
    private readonly Dictionary<int, Probe> _probes = [];
    private readonly HashSet<int> _rejected = [];
    private readonly byte[] _copy = new byte[TsAligner.PacketSize];
    public long TotalPackets { get; private set; }
    public long Bytes { get; private set; }

    private sealed class Probe
    {
        public required T2miDemux Demux;
        public readonly Dictionary<int, PidStat> Inner = [];
        public long InnerPackets;
    }

    // T2-MI packet types (ETSI TS 102 773, table 1)
    private static readonly HashSet<byte> T2Types = [0x00, 0x01, 0x02, 0x10, 0x11, 0x12, 0x20, 0x21, 0x30, 0x31, 0x32, 0x33];

    private readonly bool _nestProbes;
    public StreamAnalyzer() : this(true) { }
    /// <param name="nestProbes">Whether a TS-in-TS probe may look for T2-MI inside (off for the look inside itself).</param>
    public StreamAnalyzer(bool nestProbes) { _nestProbes = nestProbes; _aligner = new TsAligner(OnPacket); }

    public void Feed(byte[] data, int length)
    {
        Bytes += length;
        _aligner.Feed(data, length);
    }

    private static void Count(Dictionary<int, PidStat> into, byte[] p, int o)
    {
        int pid = ((p[o + 1] & 0x1F) << 8) | p[o + 2];
        if (!into.TryGetValue(pid, out var s)) into[pid] = s = new PidStat { Pid = pid };
        s.Packets++;
        if ((p[o + 3] & 0xC0) != 0) s.Scrambled++;
        if ((p[o + 1] & 0x40) != 0) s.UnitStarts++;
    }

    private void OnPacket(byte[] p, int o)
    {
        TotalPackets++;
        Count(_pids, p, o);
        int pid = ((p[o + 1] & 0x1F) << 8) | p[o + 2];
        if (pid is < 0x20 or 0x1FFF || (p[o + 1] & 0x80) != 0) return;
        if (_probes.TryGetValue(pid, out var probe))
        {
            Buffer.BlockCopy(p, o, _copy, 0, TsAligner.PacketSize);
            probe.Demux.Feed(_copy, TsAligner.PacketSize);
            return;
        }
        if (_rejected.Contains(pid) || _probes.Count >= MaxProbes) return;
        // A clear PID that never starts a unit (no PES, no section) is no video or audio: try it as T2-MI without
        // PUSI (the demux locks on CRC-valid packets) or, failing that, as TS-in-TS (it realigns on the inner sync).
        if ((p[o + 3] & 0xC0) == 0 && _pids.TryGetValue(pid, out var st) && st.UnitStarts == 0 && st.Scrambled == 0 && st.Packets >= NoStartProbeAfter)
        {
            StartProbe(pid, p, o);
            return;
        }
        if ((p[o + 1] & 0x40) == 0 || (p[o + 3] & 0xC0) != 0 || (p[o + 3] & 0x10) == 0) return;
        int pos = o + 4;
        if ((p[o + 3] & 0x20) != 0) pos += 1 + p[o + 4];
        if (pos >= o + TsAligner.PacketSize - 7) return;
        pos += 1 + p[pos];                                                   // pointer field
        if (pos + 6 > o + TsAligner.PacketSize || !T2Types.Contains(p[pos])) return;
        int bits = (p[pos + 4] << 8) | p[pos + 5];
        if (bits == 0) return;
        StartProbe(pid, p, o);
    }

    private void StartProbe(int pid, byte[] p, int o)
    {
        var pr = new Probe { Demux = new T2miDemux(pid, -1, (b, len) =>
        {
            for (int i = 0; i + TsAligner.PacketSize <= len; i += TsAligner.PacketSize) { Count(_probes[pid].Inner, b, i); _probes[pid].InnerPackets++; }
        }, _nestProbes) };
        _probes[pid] = pr;
        Buffer.BlockCopy(p, o, _copy, 0, TsAligner.PacketSize);
        pr.Demux.Feed(_copy, TsAligner.PacketSize);
    }

    /// <summary>Probes still deciding, so the scan may give them a moment: still looking for T2-MI (before the TS-in-TS
    /// decision), or a TS-in-TS whose inner stream has started but is not proven yet or is being checked for T2-MI
    /// inside. A probe that found nothing either way is decided.</summary>
    public bool Undecided => _probes.Values.Any(pr =>
        (!pr.Demux.DirectDecap && pr.Demux.T2miPackets < ConfirmPackets)
        || (pr.Demux.DirectDecap && pr.InnerPackets > 0 && (pr.InnerPackets < 50 || (InnerLooksReal(pr) && pr.Demux.NestState == "deciding"))));

    /// <summary>PIDs seen, busiest first.</summary>
    public List<PidStat> Pids() => [.. _pids.Values.OrderByDescending(x => x.Packets)];

    /// <summary>PIDs that proved to carry T2-MI. A candidate that never produced valid packets is not reported.</summary>
    public List<T2miFinding> T2mi()
    {
        var list = new List<T2miFinding>();
        foreach (var (pid, pr) in _probes)
        {
            var d = pr.Demux;
            // T2-MI proven by CRC-valid packets, or TS-in-TS proven by a steady inner stream (whole 0x47-aligned packets)
            bool direct = d.DirectDecap && d.T2miPackets == 0 && pr.InnerPackets >= 50 && InnerLooksReal(pr);
            if (d.T2miPackets < ConfirmPackets && !direct) continue;
            list.Add(new T2miFinding
            {
                Pid = pid, Packets = d.T2miPackets, BasebandFrames = d.BasebandFrames, CrcErrors = d.CrcErrors, Plps = d.Plps, Plp = d.Plp,
                InnerPackets = pr.InnerPackets, InnerPids = [.. pr.Inner.Values.OrderByDescending(x => x.Packets)], Direct = direct,
            });
        }
        return list;
    }

    /// <summary>A real inner transport stream has a PAT (PID 0) among its packets; random payload does not.</summary>
    private static bool InnerLooksReal(Probe pr) => pr.Inner.ContainsKey(0) && pr.Inner.Count >= 2;

    public static string PidName(int pid) => pid switch
    {
        0x00 => "PAT", 0x01 => "CAT", 0x10 => "NIT", 0x11 => "SDT/BAT", 0x12 => "EIT", 0x13 => "RST", 0x14 => "TDT/TOT", 0x1FFF => "Null", _ => "",
    };
}
