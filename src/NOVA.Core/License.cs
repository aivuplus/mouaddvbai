using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NOVA.Core;

/// <summary>A license answer from the YOURINADVB license server (the signed payload).</summary>
public sealed class LicenseStatus
{
    [JsonPropertyName("mid")] public string Mid { get; set; } = "";
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = "";
    [JsonPropertyName("serverTime")] public long ServerTime { get; set; }
    /// <summary>trial, licensed, expired, revoked or blocked.</summary>
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("trialEnds")] public long TrialEnds { get; set; }
    [JsonPropertyName("licenseEnds")] public long? LicenseEnds { get; set; }
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("owner")] public string Owner { get; set; } = "";
    [JsonPropertyName("telegram")] public string Telegram { get; set; } = "";
}

/// <summary>What the app does with the license: may it play, and what to tell the viewer.</summary>
public sealed record LicenseDecision(bool Allowed, string State, long? Ends, bool Offline, string Reason);

/// <summary>
/// The rules of the trial and license, without any I/O, so they can be tested.
/// The server decides; the app only keeps the last signed answer for a few offline days, and refuses an
/// answer that is not signed by the server's key, belongs to another PC, or arrives with another nonce.
/// A clock set back by more than two hours, while offline, needs the server again.
/// </summary>
public static class LicenseLogic
{
    public const long Day = 86400;
    public const long OfflineDaysTrial = 7, OfflineDaysLicensed = 14, FirstRunGraceDays = 3;
    private const long ClockSlack = 2 * 3600;

    /// <summary>True when <paramref name="sigBase64"/> is the server's ECDSA P-256 / SHA-256 signature (r||s) of the payload.</summary>
    public static bool Verify(string payload, string sigBase64, string publicKeySpkiBase64)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeySpkiBase64), out _);
            return ecdsa.VerifyData(Encoding.UTF8.GetBytes(payload), Convert.FromBase64String(sigBase64), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    public static LicenseStatus? Parse(string payload)
    {
        try { return JsonSerializer.Deserialize<LicenseStatus>(payload); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Checks a signed answer: signature, machine and (for a fresh answer) the nonce sent with the request.
    /// Returns the status or null.
    /// </summary>
    public static LicenseStatus? Accept(string payload, string sig, string publicKey, string machineId, string? nonce)
    {
        if (!Verify(payload, sig, publicKey)) return null;
        var s = Parse(payload);
        if (s is null || s.Mid != machineId) return null;
        if (nonce != null && s.Nonce != nonce) return null;
        return s;
    }

    /// <summary>Decision from a status the server just sent.</summary>
    public static LicenseDecision FromServer(LicenseStatus s)
    {
        long? ends = s.State == "licensed" ? s.LicenseEnds : s.State == "trial" ? s.TrialEnds : null;
        bool allowed = s.State is "trial" or "licensed";
        return new LicenseDecision(allowed, s.State, ends, false, allowed ? "" : s.State);
    }

    /// <summary>
    /// Decision without the server: from the last signed answer kept on this PC, the local clock, the latest
    /// time this PC has seen (to notice a clock set back) and the first start of the app on this PC.
    /// </summary>
    public static LicenseDecision Offline(LicenseStatus? cached, long now, long lastSeen, long firstRun)
    {
        bool clockBack = lastSeen > 0 && now + ClockSlack < lastSeen;
        if (clockBack) return new LicenseDecision(false, "clock", null, true, "clock");
        if (cached is null)
        {
            bool grace = firstRun > 0 && now - firstRun <= FirstRunGraceDays * Day;
            return grace
                ? new LicenseDecision(true, "offline_grace", firstRun + FirstRunGraceDays * Day, true, "")
                : new LicenseDecision(false, "needs_online", null, true, "needs_online");
        }
        long limit = (cached.State == "licensed" ? OfflineDaysLicensed : OfflineDaysTrial) * Day;
        if (now - cached.ServerTime > limit) return new LicenseDecision(false, "needs_online", null, true, "needs_online");
        switch (cached.State)
        {
            case "licensed" when cached.LicenseEnds is null || now < cached.LicenseEnds:
                return new LicenseDecision(true, "licensed", cached.LicenseEnds, true, "");
            case "trial" when now < cached.TrialEnds:
                return new LicenseDecision(true, "trial", cached.TrialEnds, true, "");
            case "licensed":
            case "trial":
                return new LicenseDecision(false, "expired", null, true, "expired");
            default:
                return new LicenseDecision(false, cached.State, null, true, cached.State);
        }
    }

    /// <summary>A random nonce for one request (hex).</summary>
    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
