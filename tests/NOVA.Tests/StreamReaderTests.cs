using System.Runtime.InteropServices;
using NOVA.Core;
using NOVA.DVB;
using Xunit;

namespace NOVA.Tests;

/// <summary>
/// StreamReader.dll support. The DLL and a card are not available on the build machine, so these tests check what
/// can be checked without them: the SEARCH_RESULT layout (StreamReader.h, default 8-byte packing, 120 bytes on x86)
/// and that a missing DLL gives a clear error instead of a crash.
/// </summary>
public class StreamReaderTests
{
    [Fact]
    public void Search_result_fields_are_read_at_the_header_offsets()
    {
        IntPtr p = Marshal.AllocHGlobal(StreamReaderTuner.SearchResultSize);
        try
        {
            for (int i = 0; i < StreamReaderTuner.SearchResultSize; i++) Marshal.WriteByte(p, i, 0);
            Marshal.WriteInt32(p, 0, 1);              // Lock
            Marshal.WriteInt32(p, 4, 11222500);       // Freq, kHz
            Marshal.WriteInt32(p, 8, 0);              // Pol
            Marshal.WriteInt32(p, 12, 29998000);      // SR, Sym/s
            Marshal.WriteInt32(p, 16, 2);             // StdType = STD_DVBS2
            Marshal.WriteInt32(p, 20, 2);             // ModType = MOD_8PSK
            Marshal.WriteInt32(p, 24, 3);             // FEC = VR_3_4
            Marshal.WriteInt32(p, 52, 2);             // MIS = two input streams
            Marshal.WriteByte(p, 56, 5);              // IS[0]
            Marshal.WriteByte(p, 57, 6);              // IS[1]
            Marshal.WriteInt32(p, 80, 36000);         // CW, kHz
            Marshal.WriteInt32(p, 88, -41);           // RFLevel, dBm
            Marshal.WriteInt64(p, 96, BitConverter.DoubleToInt64Bits(11.27));   // SNR, dB (8-aligned)
            var c = StreamReaderTuner.ReadCarrier(p, "H");
            Assert.True(c.Locked);
            Assert.Equal(11222.5, c.FreqMHz, 3);
            Assert.Equal(29998, c.SymbolRateK);
            Assert.Equal("DVB-S2", c.Std);
            Assert.Equal("8PSK", c.Mod);
            Assert.Equal("3/4", c.Fec);
            Assert.Equal(new[] { 5, 6 }, c.Streams);
            Assert.Equal(11.3, c.SnrDb, 1);
            Assert.Equal(-41, c.RfLevelDbm);
            Assert.Equal(36.0, c.CarrierWidthMHz, 3);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void Single_stream_carrier_has_no_stream_ids()
    {
        IntPtr p = Marshal.AllocHGlobal(StreamReaderTuner.SearchResultSize);
        try
        {
            for (int i = 0; i < StreamReaderTuner.SearchResultSize; i++) Marshal.WriteByte(p, i, 0);
            Marshal.WriteInt32(p, 4, 10971000);
            Marshal.WriteInt32(p, 12, 27500000);
            Marshal.WriteInt32(p, 16, 1);             // STD_DVBS
            Marshal.WriteInt32(p, 20, 1);             // MOD_QPSK
            var c = StreamReaderTuner.ReadCarrier(p, "V");
            Assert.Empty(c.Streams);
            Assert.Equal("DVB-S", c.Std);
            Assert.Equal("Auto", c.Fec);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    [Fact]
    public void Missing_library_gives_a_clear_error()
    {
        if (StreamReaderTuner.FindLibrary() != null) return;     // a developer machine with the DLL: nothing to check
        Assert.Throws<InvalidOperationException>(() => TunerManager.Create(new TunerConnectionSettings { Source = TunerSource.StreamReader }));
        var list = StreamReaderTuner.ListDevices(out var error);
        Assert.Empty(list);
        Assert.Contains("not found", error);
    }
}
