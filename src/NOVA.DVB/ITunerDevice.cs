using NOVA.Core;

namespace NOVA.DVB;

/// <summary>What the rest of the app needs from a tuner. New hardware plugs in behind this interface.</summary>
public interface ITunerDevice : IDisposable
{
    /// <summary>Raw transport stream bytes. The buffer is only valid during the call.</summary>
    event Action<byte[], int>? Data;

    string Name { get; }
    TunerCapabilities Capabilities { get; }

    void Tune(TuneRequest request);
    /// <summary>What the driver said to the multistream setting of the last tuning ("" when none was asked).</summary>
    string StreamStatus => "";
    SignalStatus ReadSignal();
    bool SendDiseqc(byte[] message);
}

/// <summary>Only what has been confirmed from the driver is set to true.</summary>
public sealed class TunerCapabilities
{
    public bool RawDiseqc { get; set; }
    public bool LnbPowerControl { get; set; }
    public bool ToneControl { get; set; }
    public bool Dvbs2Params { get; set; }
    public string Extension { get; set; } = "none";

    // Source kind and feature flags, so the interface never offers an operation a source cannot do.
    // The defaults describe a full RF tuner (BDA, Mock), so existing sources keep their behaviour unchanged.
    /// <summary>"bda", "networkts", "satip", "enigma2".</summary>
    public string SourceKind { get; set; } = "bda";
    /// <summary>The source tunes an RF transponder (frequency, polarisation, symbol rate...).</summary>
    public bool CanRfTune { get; set; } = true;
    /// <summary>A transponder scan is meaningful on this source.</summary>
    public bool CanScan { get; set; } = true;
    /// <summary>The source reports signal lock / strength / quality.</summary>
    public bool HasSignal { get; set; } = true;
    /// <summary>The source chooses a service/channel instead of tuning RF (e.g. an Enigma2 receiver).</summary>
    public bool UsesServiceSelection { get; set; }
    /// <summary>The source can find transponders on its own (StreamReader BLScan2).</summary>
    public bool BlindScan { get; set; }
    /// <summary>The source can measure the RF level across the band (StreamReader RFScan).</summary>
    public bool Spectrum { get; set; }
    /// <summary>The source reports SNR in dB.</summary>
    public bool SnrDb { get; set; }
}

/// <summary>Maker-specific control beyond standard BDA. One class per maker.</summary>
internal interface IVendorExtension : IDisposable
{
    string Id { get; }
    void Fill(TunerCapabilities caps);
    bool SendDiseqc(byte[] message);
    bool SetLnbPower(bool on);
    bool SetTone(bool on);
    bool SetDvbS2(int rollOff, bool pilot, int fecRate, int modulation);
    int ModulationFor(TuneRequest request);
}
