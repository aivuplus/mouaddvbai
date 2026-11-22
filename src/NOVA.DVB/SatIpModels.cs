namespace NOVA.DVB;

/// <summary>
/// A SAT&gt;IP server found on the network (or added by hand). Only what the server actually reported is filled;
/// unknown fields stay empty or zero. This is plain data passed to the UI and used to open a <see cref="SatIpTuner"/>.
/// </summary>
public sealed class SatIpServer
{
    /// <summary>Friendly name from the device description, or the host when none was reported.</summary>
    public string Name { get; set; } = "";
    /// <summary>Host or IP of the server (no scheme, no port).</summary>
    public string Host { get; set; } = "";
    /// <summary>RTSP control port. SAT&gt;IP servers use 554 unless the description says otherwise.</summary>
    public int RtspPort { get; set; } = 554;
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>The UPnP description URL (the LOCATION header from SSDP), empty for a manual entry.</summary>
    public string Location { get; set; } = "";
    /// <summary>UPnP UDN (uuid:...), used to recognise the same server across SSDP refreshes.</summary>
    public string Udn { get; set; } = "";
    /// <summary>Number of frontends (tuners) the server exposes, 0 when not reported.</summary>
    public int FrontendCount { get; set; }
    /// <summary>Raw X_SATIPCAP capability string (e.g. "DVBS2-4"), for display and diagnostics.</summary>
    public string Caps { get; set; } = "";

    /// <summary>Base RTSP URL, e.g. rtsp://host:554.</summary>
    public string RtspBase => $"rtsp://{Host}:{RtspPort}";
}

/// <summary>Signal/lock status a SAT&gt;IP server reports over RTCP (the "tuner=fe,level,lock,quality,..." string).</summary>
public readonly record struct SatIpTunerStatus(bool Locked, int Level, int Quality, int Frontend)
{
    /// <summary>Signal strength as a 0–100 percentage (SAT&gt;IP level is 0–255).</summary>
    public int StrengthPercent => (int)Math.Round(Level * 100.0 / 255.0);
    /// <summary>Signal quality as a 0–100 percentage (SAT&gt;IP quality is 0–15).</summary>
    public int QualityPercent => (int)Math.Round(Quality * 100.0 / 15.0);
}
