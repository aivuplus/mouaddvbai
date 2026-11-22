using System.Text;
using NOVA.Core.Psi;
using Xunit;

namespace NOVA.Tests;

/// <summary>
/// T2-MI decapsulation against streams built here the way a T2 gateway builds them: inner TS packets in
/// baseband frames (normal or high efficiency mode, null packet deletion, ISSY), frames in T2-MI packets with
/// CRC-32, packets piped continuously into TS packets on PID 4096 with pointer fields, other PIDs in between.
/// </summary>
public class T2miTests
{
    internal static List<byte[]> Inner(int n, int pid = 0x100)
    {
        var list = new List<byte[]>();
        for (int i = 0; i < n; i++)
        {
            var p = new byte[188];
            p[0] = 0x47; p[1] = (byte)((pid >> 8) & 0x1F); p[2] = (byte)pid; p[3] = (byte)(0x10 | (i & 15));
            for (int j = 4; j < 188; j++) p[j] = (byte)(i * 7 + j - 4);
            list.Add(p);
        }
        return list;
    }

    internal static byte[] Generate(List<byte[]> packets, bool hem = true, bool npd = false, int issy = 0, int plp = 0, int dfl = 1200, int otherPlp = -1)
    {
        var stream = new List<byte>();
        var starts = new List<int>();
        foreach (var p in packets)
        {
            starts.Add(stream.Count);
            if (!hem) stream.Add(0xAA);                                       // CRC-8 of the previous packet in normal mode
            stream.AddRange(p.Skip(1));
            if (!hem && issy == 2) stream.AddRange(new byte[] { 0x12, 0x34 });
            if (!hem && issy == 3) stream.AddRange(new byte[] { 0x92, 0x34, 0x56 });
            if (npd) stream.Add(0);
        }
        var frames = new List<byte[]>();
        for (int off = 0; off < stream.Count; off += dfl)
        {
            var chunk = stream.Skip(off).Take(dfl).ToArray();
            int first = starts.FirstOrDefault(x => x >= off && x < off + chunk.Length, -1);
            int syncd = first < 0 ? 0xFFFF : (first - off) * 8;
            byte m1 = (byte)(0xC0 | (issy > 0 && !hem ? 0x08 : 0) | (npd ? 0x04 : 0));
            var h = new byte[] { m1, 0, (byte)(hem ? 0 : 1504 >> 8), (byte)(hem ? 0 : 1504 & 0xFF), (byte)((chunk.Length * 8) >> 8), (byte)(chunk.Length * 8), (byte)(hem ? 0 : 0x47), (byte)(syncd >> 8), (byte)syncd, 0 };
            h[9] = (byte)(T2miDemux.Crc8(h, 0, 9) ^ (hem ? 1 : 0));
            frames.Add(h.Concat(chunk).ToArray());
        }
        var t2 = new List<byte[]>();
        int count = 0;
        for (int i = 0; i < frames.Count; i++)
        {
            foreach (int pl in otherPlp < 0 ? new[] { plp } : new[] { otherPlp, plp })
            {
                var f = pl == plp ? frames[i] : frames[i].Take(10).Concat(new byte[frames[i].Length - 10]).ToArray();
                var payload = new byte[] { (byte)i, (byte)pl, 0x80 }.Concat(f).ToArray();
                int bits = payload.Length * 8;
                // ETSI TS 102 773 header: type(1) count(1) superframe_idx+rfu(1) payload_length(2, bits) = 5 bytes.
                var pk = new byte[] { 0x00, (byte)count++, 0, (byte)(bits >> 8), (byte)bits }.Concat(payload).ToList();
                uint crc = T2miDemux.Crc32(pk.ToArray(), 0, pk.Count);
                pk.AddRange(new[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc });
                t2.Add(pk.ToArray());
            }
        }
        var piped = t2.SelectMany(x => x).ToArray();
        var pktStarts = new HashSet<int>();
        int o = 0;
        foreach (var pk in t2) { pktStarts.Add(o); o += pk.Length; }
        var ts = new List<byte>();
        int cc = 0, pos = 0, n = 0;
        while (pos < piped.Length)
        {
            int start = Enumerable.Range(pos, Math.Min(183, piped.Length - pos)).FirstOrDefault(pktStarts.Contains, -1);
            var body = new List<byte>();
            bool pusi = start >= 0;
            if (pusi) { body.Add((byte)(start - pos)); body.AddRange(piped.Skip(pos).Take(183)); pos += 183; }
            else { body.AddRange(piped.Skip(pos).Take(184)); pos += 184; }
            while (body.Count < 184) body.Add(0xFF);
            ts.AddRange(new byte[] { 0x47, (byte)((pusi ? 0x40 : 0) | (4096 >> 8)), 4096 & 0xFF, (byte)(0x10 | cc) });
            ts.AddRange(body);
            cc = (cc + 1) & 15;
            if (++n % 5 == 0) { ts.AddRange(new byte[] { 0x47, 0, 0, 0x10 }); ts.AddRange(Enumerable.Repeat((byte)0xFF, 184)); }
        }
        return ts.ToArray();
    }

    private static List<byte[]> Run(byte[] data, int plp = -1, int seed = 1)
    {
        var got = new List<byte[]>();
        var demux = new T2miDemux(4096, plp, (b, len) => { for (int i = 0; i < len; i += 188) got.Add(b.Skip(i).Take(188).ToArray()); });
        var r = new Random(seed);
        for (int pos = 0; pos < data.Length;)
        {
            int n = Math.Min(r.Next(1, 5000), data.Length - pos);
            demux.Feed(data.Skip(pos).Take(n).ToArray(), n);
            pos += n;
        }
        return got;
    }

    [Fact]
    public void Crc_check_values()
    {
        var digits = Encoding.ASCII.GetBytes("123456789");
        Assert.Equal(0x0376E6E7u, T2miDemux.Crc32(digits, 0, digits.Length));
        Assert.Equal(0xBC, T2miDemux.Crc8(digits, 0, digits.Length));
    }

    [Theory]
    [InlineData(true, false, 0, 1200)]       // high efficiency mode
    [InlineData(false, false, 0, 1200)]      // normal mode
    [InlineData(true, true, 0, 1200)]        // null packet deletion
    [InlineData(false, true, 2, 1200)]       // normal mode, short ISSY and NPD
    [InlineData(false, false, 3, 1200)]      // normal mode, long ISSY
    [InlineData(true, false, 0, 150)]        // frames shorter than a packet
    public void Inner_packets_come_out_unchanged(bool hem, bool npd, int issy, int dfl)
    {
        var inner = Inner(300);
        var got = Run(Generate(inner, hem, npd, issy, dfl: dfl));
        Assert.Equal(inner.Count, got.Count);
        for (int i = 0; i < inner.Count; i++) Assert.Equal(inner[i], got[i]);
    }

    [Fact]
    public void The_chosen_plp_is_kept_and_all_plps_are_listed()
    {
        var inner = Inner(200);
        var data = Generate(inner, plp: 2, otherPlp: 1);
        var got = new List<byte[]>();
        var demux = new T2miDemux(4096, 2, (b, len) => { for (int i = 0; i < len; i += 188) got.Add(b.Skip(i).Take(188).ToArray()); });
        demux.Feed(data, data.Length);
        Assert.Equal(inner.Count, got.Count);
        Assert.Equal(inner[150], got[150]);
        Assert.Equal(new[] { 1, 2 }, demux.Plps);
    }

    /// <summary>Wraps a plain inner transport stream as the continuous payload of outer TS packets on one PID, the way
    /// a TS-in-TS encapsulation (Abertis on Hispasat 30°W) does: no T2-MI, the descrambled PID payload is the inner TS.</summary>
    internal static byte[] WrapTsInTs(List<byte[]> inner, int pid = 4096)
    {
        var bytes = inner.SelectMany(x => x).ToArray();
        var ts = new List<byte>();
        int cc = 0, pos = 0, n = 0;
        while (pos < bytes.Length)
        {
            int take = Math.Min(184, bytes.Length - pos);
            ts.AddRange(new byte[] { 0x47, (byte)((pid >> 8) & 0x1F), (byte)(pid & 0xFF), (byte)(0x10 | cc) });
            ts.AddRange(bytes.Skip(pos).Take(take));
            for (int k = take; k < 184; k++) ts.Add(0xFF);
            pos += take; cc = (cc + 1) & 15;
            if (++n % 7 == 0) { ts.AddRange(new byte[] { 0x47, 0, 0, 0x10 }); ts.AddRange(Enumerable.Repeat((byte)0xFF, 184)); }
        }
        return ts.ToArray();
    }

    [Fact]
    public void Ts_in_ts_without_t2mi_is_decapsulated_directly()
    {
        var inner = Inner(300);
        var got = Run(WrapTsInTs(inner));
        Assert.True(got.Count >= 298, $"expected ~300 inner packets, got {got.Count}");
        // the tail is recovered exactly (the very first packet may be lost to the initial resync)
        for (int i = 1; i <= 100; i++) Assert.Equal(inner[^i], got[^i]);
    }

    [Fact]
    public void Damaged_packets_are_dropped_and_the_stream_recovers()
    {
        var inner = Inner(300);
        var data = Generate(inner);
        data[188 * 40 + 100] ^= 0xFF;                                      // breaks one T2-MI packet (CRC-32)
        var got = Run(data);
        Assert.True(got.Count > 250 && got.Count < 300);
        Assert.Equal(inner[^1], got[^1]);                                   // the end comes through again
        Assert.All(got, p => Assert.Equal(0x47, p[0]));
    }
}
