namespace NOVA.DVB;

/// <summary>One channel read from an Enigma2 receiver's bouquet (via OpenWebif), with its ready-to-play stream URL.</summary>
public sealed class Enigma2Service
{
    public string Name { get; set; } = "";
    /// <summary>Enigma2 service reference, e.g. "1:0:19:283D:3FB:1:C00000:0:0:0:".</summary>
    public string Ref { get; set; } = "";
    /// <summary>Direct TS stream URL on the receiver, e.g. http://box:8001/&lt;ref&gt;.</summary>
    public string Url { get; set; } = "";
}

/// <summary>A bouquet (channel list) on the receiver.</summary>
public sealed class Enigma2Bouquet
{
    public string Name { get; set; } = "";
    public string Ref { get; set; } = "";
}
