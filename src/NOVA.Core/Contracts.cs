using System.Text.Json;
using System.Text.Json.Serialization;

namespace NOVA.Core;

/// <summary>Everything the DVB engine needs to tune one transponder.</summary>
public sealed class TuneRequest
{
    public int FreqMHz { get; set; }
    public string Pol { get; set; } = "H";
    public int SymbolRate { get; set; }
    public string Fec { get; set; } = "Auto";
    public string Mod { get; set; } = "QPSK";
    public string Std { get; set; } = "DVB-S";
    public string RollOff { get; set; } = "0.35";
    public string Pilot { get; set; } = "Auto";
    public LnbConfig Lnb { get; set; } = new();
    /// <summary>None, 1.0, 1.1 or 1.2</summary>
    public string Diseqc { get; set; } = "None";
    /// <summary>Committed port 0..3 (A..D), or -1 for none.</summary>
    public int Port { get; set; } = -1;
    /// <summary>Uncommitted port 0..15, or -1 for none.</summary>
    public int Uncommitted { get; set; } = -1;
    /// <summary>Stored motor position 1..255, or 0 for none.</summary>
    public int MotorPosition { get; set; }
    /// <summary>DVB-S2 multistream: input stream id 0..255, or -1 for a single-stream transponder.</summary>
    public int Isi { get; set; } = -1;
    /// <summary>Physical layer scrambling: Root, Gold or Combo, with its code (0 = default scrambling).</summary>
    public string PlsMode { get; set; } = "Root";
    public int PlsCode { get; set; }
    /// <summary>T2-MI: the transponder carries a DVB-T2 feed; the inner transport stream is rebuilt from this PID and PLP.</summary>
    public bool T2mi { get; set; }
    public int T2miPid { get; set; } = 4096;
    /// <summary>PLP to keep, or -1 for the first one found.</summary>
    public int T2miPlp { get; set; } = -1;
    /// <summary>BISS key of the T2-MI PID when that PID is scrambled (12 or 16 hex digits), empty = clear PID.</summary>
    public string T2miBiss { get; set; } = "";
    /// <summary>Id and name of that key in the interface's BISS list (reported back with the T2-MI state).</summary>
    public string T2miBissId { get; set; } = "";
    public string T2miBissLabel { get; set; } = "";

    /// <summary>
    /// The value given to the driver as stream id: the ISI alone, or with PLS in the layout the TBS drivers use on
    /// Linux (ISI in bits 0-7, PLS code in bits 8-25, PLS mode in bits 26-27). -1 when there is nothing to set.
    /// </summary>
    public long StreamIdValue()
    {
        int mode = PlsMode switch { "Gold" => 1, "Combo" => 2, _ => 0 };
        bool pls = PlsCode > 0 || mode != 0;
        if (Isi < 0 && !pls) return -1;
        long v = Math.Clamp(Isi < 0 ? 0 : Isi, 0, 255);
        if (pls) v |= ((long)Math.Clamp(PlsCode, 0, 0x3FFFF) << 8) | ((long)mode << 26);
        return v;
    }
}

public sealed class TunerInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Maker { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class SignalStatus
{
    public bool Available { get; set; }
    public bool Locked { get; set; }
    public bool Present { get; set; }
    /// <summary>Raw value from the driver. Units differ between drivers.</summary>
    public int? Strength { get; set; }
    /// <summary>0..100 as reported by the driver.</summary>
    public int? Quality { get; set; }
    public int BitrateKbps { get; set; }
    /// <summary>Signal/noise in dB, when the source measures it (StreamReader). Null otherwise.</summary>
    public double? SnrDb { get; set; }
    /// <summary>RF level in dBm (-100..0), when the source measures it (StreamReader).</summary>
    public int? RfLevelDbm { get; set; }
    /// <summary>Bit error rate after FEC, when the source measures it (StreamReader).</summary>
    public double? Ber { get; set; }
}

public sealed class StreamInfo
{
    public int Pid { get; set; }
    public int Type { get; set; }
    public string Kind { get; set; } = "";
    public string Codec { get; set; } = "";
    public string Lang { get; set; } = "";
}

/// <summary>A transponder announced in the network information table (NIT).</summary>
public sealed class TransponderInfo
{
    public int FreqMHz { get; set; }
    public string Pol { get; set; } = "H";
    public int SymbolRate { get; set; }
    public string Fec { get; set; } = "Auto";
    public string Mod { get; set; } = "QPSK";
    public string Std { get; set; } = "DVB-S";
    public string RollOff { get; set; } = "0.35";
    /// <summary>Orbital position in tenths of a degree, east positive, west negative.</summary>
    public int Orbital { get; set; }
    public int Tsid { get; set; }
    public int Onid { get; set; }
}

/// <summary>One program from the broadcast guide (EIT).</summary>
public sealed class EpgEvent
{
    public int Onid { get; set; }
    public int Tsid { get; set; }
    public int Sid { get; set; }
    public int Id { get; set; }
    /// <summary>Start time in Unix seconds, UTC.</summary>
    public long Start { get; set; }
    /// <summary>Length in seconds.</summary>
    public int Duration { get; set; }
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>EN 300 468 content nibble (1 movie, 2 news, 4 sport, 5 children, 6 music ...), 0 when absent.</summary>
    public int Genre { get; set; }
    /// <summary>ISO 639 code of the title that was chosen, for example "ara".</summary>
    public string Lang { get; set; } = "";
    /// <summary>running_status: 0 undefined, 1 not running, 2 starts in a few seconds, 3 pausing, 4 running, 5 off-air.</summary>
    public int Running { get; set; }
    /// <summary>True for present/following tables (0x4E, 0x4F), false for the schedule (0x50 to 0x6F).</summary>
    public bool PresentFollowing { get; set; }
    /// <summary>True when the event belongs to the tuned transport stream ("actual" tables 0x4E, 0x50 to 0x5F).</summary>
    public bool Actual { get; set; }
}

public sealed class ServiceInfo
{
    public int Sid { get; set; }
    public int Tsid { get; set; }
    public int Onid { get; set; }
    public string Name { get; set; } = "";
    public string Provider { get; set; } = "";
    public int ServiceType { get; set; }
    public bool FreeToAir { get; set; } = true;
    /// <summary>CA_system_ID of each CA descriptor in the PMT (e.g. 0x0500 Viaccess, 0x1800 Nagravision, 0x2600 BISS).</summary>
    public List<int> CaSystems { get; set; } = [];
    public int PmtPid { get; set; }
    public int PcrPid { get; set; }
    public List<StreamInfo> Streams { get; set; } = [];
    /// <summary>Real picture size read from the video stream's own header during the scan (0 when scrambled or not seen).</summary>
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }
    /// <summary>Measured bitrate of the video PID during the scan (kb/s, 0 when too short to tell).</summary>
    public int VideoKbps { get; set; }
    public bool IsRadio => ServiceType is 0x02 or 0x0A;
    public bool IsTv => ServiceType is 0x01 or 0x11 or 0x16 or 0x19 or 0x1F or 0x20;
}

/// <summary>JSON used on the line between the app and the engine process.</summary>
public static class Wire
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
