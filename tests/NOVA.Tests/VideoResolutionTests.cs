using NOVA.Core.Psi;
using Xunit;

namespace NOVA.Tests;

/// <summary>
/// HD/SD from the real picture size in the video headers (not from the declared service type).
/// The H.264 parameter sets are real ones (1080p High profile with cropping, 720p Main profile).
/// </summary>
public class VideoResolutionTests
{
    private static byte[] Hex(string h) => Convert.FromHexString(h);
    private static byte[] Es(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    [Fact]
    public void Mpeg2SequenceHeader()
    {
        var es = Es([0xAA, 0x00, 0x00, 0x01, 0xB3, 0x2D, 0x02, 0x40, 0x33, 0xFF, 0xFF, 0xE0, 0x18]);
        Assert.Equal((720, 576), VideoResolution.Find(es, "MPEG-2"));
    }

    [Fact]
    public void H264HighProfile1080WithCropping()
    {
        var es = Es([0x00, 0x00, 0x00, 0x01], Hex("67640028ACD940780227E5C044000003000400000300F03C60C658"), [0x00, 0x00, 0x01, 0x68, 0xEB]);
        Assert.Equal((1920, 1080), VideoResolution.Find(es, "H.264"));
    }

    [Fact]
    public void H264MainProfile720()
    {
        var es = Es([0x00, 0x00, 0x01], Hex("674d4028965602802dd0800000030080000019478c1912"));
        Assert.Equal((1280, 720), VideoResolution.Find(es, "H.264"));
    }

    [Fact]
    public void NoHeaderOrCutHeaderGivesNothing()
    {
        Assert.Equal((0, 0), VideoResolution.Find(new byte[400], "H.264"));
        Assert.Equal((0, 0), VideoResolution.Find(Es([0x00, 0x00, 0x01], Hex("67640028AC")), "H.264"));
        Assert.Equal((0, 0), VideoResolution.Find(Es([0x00, 0x00, 0x01, 0xB3, 0x2D]), "MPEG-2"));
    }

    [Theory]
    [InlineData(1920, 1080, "HD")]
    [InlineData(1440, 1080, "HD")]
    [InlineData(1280, 720, "HD")]
    [InlineData(720, 576, "SD")]
    [InlineData(544, 576, "SD")]
    [InlineData(3840, 2160, "4K")]
    [InlineData(0, 0, "")]
    public void QualityFromSize(int w, int h, string q) => Assert.Equal(q, VideoResolution.Quality(w, h));

    [Fact]
    public void ScannerReadsThePictureSizeOfAClearVideoPid()
    {
        var sc = new ServiceScanner();
        // PAT: program 1 -> PMT PID 0x100; PMT: H.264 video on PID 0x101
        sc.FeedPacket(Packet(0, Section([0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01, 0xE1, 0x00])), 0);
        sc.FeedPacket(Packet(0x100, Section([0x02, 0xB0, 0x12, 0x00, 0x01, 0xC1, 0x00, 0x00, 0xE1, 0x01, 0xF0, 0x00, 0x1B, 0xE1, 0x01, 0xF0, 0x00])), 0);
        Assert.Equal(1, sc.PendingVideo);
        var es = Es([0x00, 0x00, 0x01, 0xE0, 0x00, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x09, 0xF0, 0x00, 0x00, 0x00, 0x01],
                    Hex("67640028ACD940780227E5C044000003000400000300F03C60C658"), [0x00, 0x00, 0x01, 0x68, 0xEB, 0xEC, 0xB2, 0x2C]);
        sc.FeedPacket(Packet(0x101, es, unitStart: true), 0);
        var svc = sc.Services.Single(s => s.Sid == 1);
        Assert.Equal(1920, svc.VideoWidth);
        Assert.Equal(1080, svc.VideoHeight);
        Assert.Equal(0, sc.PendingVideo);
    }

    /// <summary>A section with its CRC (the scanner's assembler checks it) after a pointer field.</summary>
    private static byte[] Section(byte[] body)
    {
        uint crc = Crc32Mpeg(body);
        return [0x00, .. body, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    private static uint Crc32Mpeg(byte[] d)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in d)
        {
            crc ^= (uint)b << 24;
            for (int i = 0; i < 8; i++) crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }

    private static byte[] Packet(int pid, byte[] payload, bool unitStart = true)
    {
        var p = new byte[188];
        Array.Fill(p, (byte)0xFF);
        p[0] = 0x47;
        p[1] = (byte)((unitStart ? 0x40 : 0) | (pid >> 8));
        p[2] = (byte)pid;
        p[3] = 0x10;
        Array.Copy(payload, 0, p, 4, Math.Min(payload.Length, 184));
        return p;
    }
}
