using NOVA.DVB;
using Xunit;

namespace NOVA.Tests;

/// <summary>Enigma2 (phase 4): OpenWebif JSON parsing and stream-URL building (pure, no network).</summary>
public class Enigma2Tests
{
    [Fact]
    public void About_friendly_name_is_read()
    {
        Assert.Equal("Living Room Vu+", Enigma2Client.ParseAbout("""{"info":{"friendlyname":"Living Room Vu+","brand":"Vu+","model":"Uno 4K SE"}}"""));
        Assert.Equal("Vu+ Uno 4K SE", Enigma2Client.ParseAbout("""{"info":{"brand":"Vu+","model":"Uno 4K SE"}}"""));
        Assert.Null(Enigma2Client.ParseAbout("not json"));
    }

    [Fact]
    public void Bouquets_are_read()
    {
        const string json = """{"bouquets":[["1:7:1:0:0:0:0:0:0:0:FROM BOUQUET \"a\" ORDER BY bouquet","Favourites (TV)"],["1:7:1:0:0:0:0:0:0:0:x","Arabic"]]}""";
        var b = Enigma2Client.ParseBouquets(json);
        Assert.Equal(2, b.Count);
        Assert.Equal("Favourites (TV)", b[0].Name);
        Assert.StartsWith("1:7:1:", b[0].Ref);
    }

    [Fact]
    public void Services_are_read_markers_skipped_and_urls_built()
    {
        const string json = """
        {"services":[
          {"servicename":"TV 1 HD","servicereference":"1:0:19:283D:3FB:1:C00000:0:0:0:"},
          {"servicename":"--- Sports ---","servicereference":"1:64:0:0:0:0:0:0:0:0:"},
          {"servicename":"TV 2","servicereference":"1:0:1:445C:453:1:C00000:0:0:0:"}
        ]}
        """;
        var s = Enigma2Client.ParseServices(json, "192.168.1.20", 8001);
        Assert.Equal(2, s.Count);                                  // the marker (1:64:...) is dropped
        Assert.Equal("TV 1 HD", s[0].Name);
        Assert.Equal("http://192.168.1.20:8001/1:0:19:283D:3FB:1:C00000:0:0:0:", s[0].Url);
    }

    [Theory]
    [InlineData("box", 8001, "1:0:1:2:3:4:5:0:0:0:", "http://box:8001/1:0:1:2:3:4:5:0:0:0:")]
    [InlineData("10.0.0.2", 8002, "ref", "http://10.0.0.2:8002/ref")]
    public void Stream_url_is_built(string host, int port, string reff, string expected)
        => Assert.Equal(expected, Enigma2Client.StreamUrl(host, port, reff));

    [Fact]
    public void Empty_or_odd_json_gives_nothing()
    {
        Assert.Empty(Enigma2Client.ParseServices("{}", "h", 8001));
        Assert.Empty(Enigma2Client.ParseBouquets("{}"));
        Assert.Empty(Enigma2Client.ParseServices("[]", "h", 8001));
    }
}
