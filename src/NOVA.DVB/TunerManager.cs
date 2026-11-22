using NOVA.Core;

namespace NOVA.DVB;

/// <summary>
/// Creates the reception source behind <see cref="ITunerDevice"/> from <see cref="TunerConnectionSettings"/>.
/// BDA stays the default; the rest of the engine is unaffected by which source is chosen.
/// </summary>
public static class TunerManager
{
    /// <summary>Opens the source described by <paramref name="settings"/>. With <paramref name="mock"/> the test tuner is used.</summary>
    public static ITunerDevice Create(TunerConnectionSettings settings, bool mock = false)
    {
        if (mock) return new MockTuner();
        return settings.Source switch
        {
            TunerSource.Bda => new BdaTuner(settings.Index),
            TunerSource.NetworkTs => new NetworkTsTuner(settings.Url),
            TunerSource.SatIp => new SatIpTuner(settings.Url),
            TunerSource.Enigma2 => new NetworkTsTuner(settings.Url, "enigma2"),   // an Enigma2 service streams over HTTP
            TunerSource.StreamReader => new StreamReaderTuner(settings.Index),
            _ => throw new NotSupportedException($"Unknown tuner source: {settings.Source}"),
        };
    }
}
