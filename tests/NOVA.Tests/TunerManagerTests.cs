using NOVA.Core;
using NOVA.DVB;
using Xunit;

namespace NOVA.Tests;

/// <summary>
/// TunerManager source selection and TunerCapabilities (phase 2). BDA creation needs real hardware/COM, so it is
/// not constructed here; the default-source routing is covered by the engine and manual regression testing.
/// </summary>
public class TunerManagerTests
{
    [Fact]
    public void NetworkTs_source_creates_a_network_tuner()
    {
        using var t = TunerManager.Create(new TunerConnectionSettings { Source = TunerSource.NetworkTs, Url = "udp://127.0.0.1:1234" });
        Assert.IsType<NetworkTsTuner>(t);
    }

    [Fact]
    public void Mock_flag_creates_the_mock_tuner_whatever_the_source()
    {
        using var t = TunerManager.Create(new TunerConnectionSettings { Source = TunerSource.Bda }, mock: true);
        Assert.IsType<MockTuner>(t);
    }

    [Fact]
    public void SatIp_source_creates_a_satip_tuner()
    {
        using var t = TunerManager.Create(new TunerConnectionSettings { Source = TunerSource.SatIp, Url = "rtsp://127.0.0.1:554?src=1" });
        Assert.IsType<SatIpTuner>(t);
        Assert.Equal("satip", t.Capabilities.SourceKind);
    }

    [Fact]
    public void Enigma2_source_creates_a_network_tuner_tagged_enigma2()
    {
        using var t = TunerManager.Create(new TunerConnectionSettings { Source = TunerSource.Enigma2, Url = "http://127.0.0.1:8001/1:0:19:283D:3FB:1:C00000:0:0:0:" });
        Assert.IsType<NetworkTsTuner>(t);
        Assert.Equal("enigma2", t.Capabilities.SourceKind);
    }

    [Fact]
    public void Network_tuner_advertises_no_rf_tuning_scanning_or_signal()
    {
        using var t = TunerManager.Create(new TunerConnectionSettings { Source = TunerSource.NetworkTs, Url = "udp://127.0.0.1:1234" });
        var c = t.Capabilities;
        Assert.Equal("networkts", c.SourceKind);
        Assert.False(c.CanRfTune);
        Assert.False(c.CanScan);
        Assert.False(c.HasSignal);
        Assert.False(c.UsesServiceSelection);
    }

    [Fact]
    public void A_full_rf_tuner_advertises_tuning_scanning_and_signal_by_default()
    {
        using var t = TunerManager.Create(new TunerConnectionSettings { Source = TunerSource.Bda }, mock: true);  // MockTuner uses the defaults
        var c = t.Capabilities;
        Assert.True(c.CanRfTune);
        Assert.True(c.CanScan);
        Assert.True(c.HasSignal);
    }

    [Fact]
    public void Bad_network_url_is_rejected_at_creation()
        => Assert.ThrowsAny<Exception>(() => TunerManager.Create(new TunerConnectionSettings { Source = TunerSource.NetworkTs, Url = "not-a-url" }));
}
