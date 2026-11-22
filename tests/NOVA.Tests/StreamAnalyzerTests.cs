using NOVA.Core.Psi;
using Xunit;

namespace NOVA.Tests;

public class StreamAnalyzerTests
{
    private static byte[] Plain(int pid, int n, bool scrambled = false)
    {
        var b = new List<byte>();
        for (int i = 0; i < n; i++)
        {
            var p = new byte[188];
            p[0] = 0x47; p[1] = (byte)((i == 0 ? 0x40 : 0) | (pid >> 8)); p[2] = (byte)pid; p[3] = (byte)((scrambled ? 0x80 : 0) | 0x10 | (i & 15));
            for (int j = 4; j < 188; j++) p[j] = (byte)(i + j);
            b.AddRange(p);
        }
        return [.. b];
    }

    [Fact]
    public void An_ordinary_stream_reports_its_pids_and_no_t2mi()
    {
        var a = new StreamAnalyzer();
        var d = Plain(0x100, 50).Concat(Plain(0x101, 30, scrambled: true)).Concat(Plain(0, 5)).ToArray();
        a.Feed(d, d.Length);
        var pids = a.Pids();
        Assert.Equal(0x100, pids[0].Pid);
        Assert.Equal(0, pids[0].Scrambled);
        Assert.Equal(30, pids.First(x => x.Pid == 0x101).Scrambled);
        Assert.Empty(a.T2mi());
        Assert.Equal(85, a.TotalPackets);
    }

    [Fact]
    public void T2mi_is_reported_only_when_crc_verified_packets_were_found_and_inner_pids_are_listed()
    {
        var a = new StreamAnalyzer();
        var inner = T2miTests.Inner(200, 0x200);
        inner.AddRange(T2miTests.Inner(40, 0x11));
        var d = T2miTests.Generate(inner);
        for (int pos = 0; pos < d.Length; pos += 3000) a.Feed(d.Skip(pos).Take(3000).ToArray(), Math.Min(3000, d.Length - pos));
        var f = Assert.Single(a.T2mi());
        Assert.Equal(4096, f.Pid);
        Assert.True(f.InnerPackets >= 230);
        Assert.Contains(f.InnerPids, x => x.Pid == 0x200);
        Assert.Contains(f.InnerPids, x => x.Pid == 0x11);
        Assert.Equal(0, f.CrcErrors);
    }

    [Fact]
    public void Random_payload_that_only_looks_like_t2mi_is_not_reported()
    {
        var a = new StreamAnalyzer();
        var d = Plain(0x300, 100);
        for (int i = 0; i < 100; i++) { d[i * 188 + 4] = 0x00; d[i * 188 + 5] = 0x00; }     // pointer 0, "baseband" type
        a.Feed(d, d.Length);
        Assert.Empty(a.T2mi());
    }

    [Fact]
    public void A_ts_in_ts_pid_without_unit_starts_is_found_like_abertis()
    {
        var a = new StreamAnalyzer();
        var inner = new List<byte[]>();
        for (int k = 0; k < 40; k++) { inner.AddRange(T2miTests.Inner(1, 0)); inner.AddRange(T2miTests.Inner(9, 0x200)); }
        var d = T2miTests.WrapTsInTs(inner, 2025);
        for (int pos = 0; pos < d.Length; pos += 1880) a.Feed(d.Skip(pos).Take(1880).ToArray(), Math.Min(1880, d.Length - pos));
        var f = Assert.Single(a.T2mi());
        Assert.Equal(2025, f.Pid);
        Assert.True(f.Direct);
        Assert.Contains(f.InnerPids, x => x.Pid == 0x200);
    }

    [Fact]
    public void A_video_pid_that_starts_units_is_not_tried_as_ts_in_ts()
    {
        var a = new StreamAnalyzer();
        var d = Plain(0x300, 400);
        for (int i = 0; i < 400; i += 20) d[i * 188 + 1] |= 0x40;      // a PES start now and then, like video
        a.Feed(d, d.Length);
        Assert.Empty(a.T2mi());
        Assert.False(a.Undecided);
    }
}
