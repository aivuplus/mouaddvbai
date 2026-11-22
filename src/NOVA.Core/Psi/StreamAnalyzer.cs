namespace NOVA.Core.Psi;

/// <summary>What was counted for one PID.</summary>
public sealed class PidStat
{
    public int Pid { get; init; }
    public long Packets { get; set; }
    /// <summary>Packets whose transport_scrambling_control bits are not 00.</summary>
    public long Scrambled { get; set; }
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
}

/// <summary>
/// Looks at the raw transponder stream and reports what is really in it: the PIDs, which of them are scrambled,
/// and whether any PID carries T2-MI (decided only by CRC-32 verified T2-MI packets, never by assumption).
/// For each confirmed T2-MI PID the inner stream is rebuilt and counted too, so the inner PIDs and their
/// scrambling are known before anything is scanned.
/// </summary>
public sealed class StreamAnalyzer
{
    private const int MaxProbes = 4, ConfirmPackets = 3;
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

    public StreamAnalyzer() => _aligner = new TsAligner(OnPacket);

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
        if ((p[o + 1] & 0x40) == 0 || (p[o + 3] & 0xC0) != 0 || (p[o + 3] & 0x10) == 0) return;
        int pos = o + 4;
        if ((p[o + 3] & 0x20) != 0) pos += 1 + p[o + 4];
        if (pos >= o + TsAligner.PacketSize - 7) return;
        pos += 1 + p[pos];                                                   // pointer field
        if (pos + 6 > o + TsAligner.PacketSize || !T2Types.Contains(p[pos])) return;
        int bits = (p[pos + 4] << 8) | p[pos + 5];
        if (bits == 0) return;
        var pr = new Probe { Demux = new T2miDemux(pid, -1, (b, len) =>
        {
            for (int i = 0; i + TsAligner.PacketSize <= len; i += TsAligner.PacketSize) { Count(_probes[pid].Inner, b, i); _probes[pid].InnerPackets++; }
        }) };
        _probes[pid] = pr;
        Buffer.BlockCopy(p, o, _copy, 0, TsAligner.PacketSize);
        pr.Demux.Feed(_copy, TsAligner.PacketSize);
    }

    /// <summary>PIDs seen, busiest first.</summary>
    public List<PidStat> Pids() => [.. _pids.Values.OrderByDescending(x => x.Packets)];

    /// <summary>PIDs that proved to carry T2-MI. A candidate that never produced valid packets is not reported.</summary>
    public List<T2miFinding> T2mi()
    {
        var list = new List<T2miFinding>();
        foreach (var (pid, pr) in _probes)
        {
            var d = pr.Demux;
            if (d.T2miPackets < ConfirmPackets) continue;
            list.Add(new T2miFinding
            {
                Pid = pid, Packets = d.T2miPackets, BasebandFrames = d.BasebandFrames, CrcErrors = d.CrcErrors, Plps = d.Plps, Plp = d.Plp,
                InnerPackets = pr.InnerPackets, InnerPids = [.. pr.Inner.Values.OrderByDescending(x => x.Packets)],
            });
        }
        return list;
    }

    public static string PidName(int pid) => pid switch
    {
        0x00 => "PAT", 0x01 => "CAT", 0x10 => "NIT", 0x11 => "SDT/BAT", 0x12 => "EIT", 0x13 => "RST", 0x14 => "TDT/TOT", 0x1FFF => "Null", _ => "",
    };
}
