namespace NOVA.Core;

/// <summary>Where the transport stream comes from. BDA is the default (local card).</summary>
public enum TunerSource
{
    /// <summary>Local BDA/DirectShow DVB card (the existing, default source).</summary>
    Bda,
    /// <summary>SAT&gt;IP network tuner (phase 3, not implemented yet).</summary>
    SatIp,
    /// <summary>Enigma2 network receiver (phase 4, not implemented yet).</summary>
    Enigma2,
    /// <summary>A plain network transport stream: UDP unicast/multicast, RTP/UDP or HTTP MPEG-TS.</summary>
    NetworkTs,
    /// <summary>CrazyCat's StreamReader.dll (StreamReaderEx API 3.3) driving the local card: real SNR in dB, BLScan2 blind scan, RF scan.</summary>
    StreamReader,
}

/// <summary>How to open a tuner. Only the fields of the chosen <see cref="Source"/> are used.</summary>
public sealed class TunerConnectionSettings
{
    public TunerSource Source { get; set; } = TunerSource.Bda;

    /// <summary>BDA: the local tuner index from the device list.</summary>
    public int Index { get; set; }

    /// <summary>Network-TS: the stream URL — udp://[@]host:port, rtp://[@]host:port or http(s)://host:port/path.</summary>
    public string Url { get; set; } = "";
}
