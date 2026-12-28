using System.Text;
using NOVA.Core;
using NOVA.Core.Psi;
using Xunit;

namespace NOVA.Tests;

/// <summary>What OSCam Stream Relay needs from the source stream. Test data only.</summary>
public class StreamRelaySourceTests
{
    [Theory]
    [InlineData("GET /1:0:19 HTTP/1.1\r\nHost: a\r\n\r\n")]
    [InlineData("GET /1:0:19 HTTP/1.1\nHost: a\n\n")]      // OSCam
    public void RequestHead_EndsWithCrLfOrBareLf(string request)
    {
        var bytes = Encoding.ASCII.GetBytes(request);
        Assert.Equal(bytes.Length, HttpHead.End(bytes));
        Assert.Equal(-1, HttpHead.End(bytes.AsSpan(0, bytes.Length - 1)));
        Assert.Equal("Host: a", HttpHead.Lines(request)[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ServiceFilter_PassesTheEcmPidOnlyWhenAsked(bool includeEcm)
    {
        var seen = new List<int>();
        var filter = new ServiceFilter(1, (p, o) => seen.Add(((p[o + 1] & 0x1F) << 8) | p[o + 2]), includeEcm);
        filter.FeedPacket(Section(0, [0x00, 0xB0, 0x0D, 0, 1, 0xC1, 0, 0, 0, 1, 0xE0, 0x64]), 0);
        filter.FeedPacket(Section(0x64, [0x02, 0xB0, 0x18, 0, 1, 0xC1, 0, 0, 0xE2, 0x00, 0xF0, 0x06,
            0x09, 0x04, 0x09, 0x8C, 0xE1, 0x00, 0x1B, 0xE2, 0x00, 0xF0, 0x00]), 0);
        seen.Clear();
        filter.FeedPacket(Packet(0x100), 0);
        filter.FeedPacket(Packet(0x200), 0);
        Assert.Equal(includeEcm ? new[] { 0x100, 0x200 } : new[] { 0x200 }, seen);
    }

    private static byte[] Packet(int pid)
    {
        var p = new byte[188];
        p[0] = 0x47; p[1] = (byte)(pid >> 8); p[2] = (byte)pid; p[3] = 0x10;
        return p;
    }

    private static byte[] Section(int pid, byte[] body)
    {
        var p = Packet(pid);
        Array.Fill(p, (byte)0xFF, 4, 184);
        p[1] |= 0x40; p[4] = 0;
        body.CopyTo(p, 5);
        uint crc = Crc32Mpeg.Compute(body);
        for (int i = 0; i < 4; i++) p[5 + body.Length + i] = (byte)(crc >> (24 - 8 * i));
        return p;
    }
}
