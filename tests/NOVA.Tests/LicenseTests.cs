using NOVA.Core;
using Xunit;

namespace NOVA.Tests;

/// <summary>
/// Trial and license rules (NOVA.Core.LicenseLogic). The signature test vector below was produced with the exact
/// WebCrypto signing the license server uses (ECDSA P-256 / SHA-256, signature = raw r||s, base64; public key =
/// SubjectPublicKeyInfo base64), so these tests prove the server's answers verify with the app's own code path.
/// The key here is a throwaway test key, not the deployed one.
/// </summary>
public class LicenseTests
{
    // --- vector from Node WebCrypto (same as license-server/src/worker.js signed()) ---
    private const string Pub = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEVEKN+iR/AKuoRmYbN/PCwioGV6SDuM1aiqSlGz9ELTZVc7DJ+dc2iQhoAVq2TAlZ+u3IXT+ew1pXJZXgfjb0FA==";
    private const string Payload = """{"mid":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","nonce":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","serverTime":1700000000,"trialEnds":1707776000,"licenseEnds":null,"key":"","owner":"Mouad","telegram":"","state":"trial"}""";
    private const string Sig = "XRf/iS6Br5LJcrfoofGSNdq4GCpr2gLughvUKnB2vCt/W6h1KcCWLHY10F5KTVQkqslxMMvSKe7Jecm5PGoNzA==";
    private const string Mid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Nonce = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void Valid_server_signature_is_accepted()
    {
        Assert.True(LicenseLogic.Verify(Payload, Sig, Pub));
        var s = LicenseLogic.Accept(Payload, Sig, Pub, Mid, Nonce);
        Assert.NotNull(s);
        Assert.Equal("trial", s!.State);
        Assert.Equal(Mid, s.Mid);
    }

    [Fact]
    public void Tampered_payload_is_rejected()
    {
        var bad = Payload.Replace("\"state\":\"trial\"", "\"state\":\"licensed\"");
        Assert.False(LicenseLogic.Verify(bad, Sig, Pub));
        Assert.Null(LicenseLogic.Accept(bad, Sig, Pub, Mid, Nonce));
    }

    [Fact]
    public void Tampered_signature_is_rejected()
    {
        var bad = (Sig[0] == 'A' ? 'B' : 'A') + Sig[1..];
        Assert.False(LicenseLogic.Verify(Payload, bad, Pub));
    }

    [Fact]
    public void Answer_for_another_machine_is_rejected()
        => Assert.Null(LicenseLogic.Accept(Payload, Sig, Pub, new string('c', 64), Nonce));

    [Fact]
    public void Answer_with_another_nonce_is_rejected()
        => Assert.Null(LicenseLogic.Accept(Payload, Sig, Pub, Mid, new string('d', 32)));

    [Fact]
    public void Malformed_inputs_never_throw()
    {
        Assert.False(LicenseLogic.Verify(Payload, "not-base64!!", Pub));
        Assert.False(LicenseLogic.Verify(Payload, Sig, "not-a-key"));
        Assert.False(LicenseLogic.Verify(Payload, "", ""));
    }

    [Theory]
    [InlineData("trial", true)]
    [InlineData("licensed", true)]
    [InlineData("expired", false)]
    [InlineData("revoked", false)]
    [InlineData("blocked", false)]
    public void FromServer_allows_only_trial_and_license(string state, bool allowed)
    {
        var d = LicenseLogic.FromServer(new LicenseStatus { State = state, TrialEnds = 2000, LicenseEnds = 2000 });
        Assert.Equal(allowed, d.Allowed);
        Assert.False(d.Offline);
    }

    // --- offline decision (no server reachable) ---
    private static LicenseStatus Cache(string state, long serverTime, long trialEnds = 0, long? licEnds = null)
        => new() { State = state, ServerTime = serverTime, TrialEnds = trialEnds, LicenseEnds = licEnds };

    [Fact]
    public void Offline_valid_trial_is_allowed()
    {
        long now = 1_000_000;
        var d = LicenseLogic.Offline(Cache("trial", now, trialEnds: now + 10 * LicenseLogic.Day), now, now, now - 100);
        Assert.True(d.Allowed);
        Assert.Equal("trial", d.State);
        Assert.True(d.Offline);
    }

    [Fact]
    public void Offline_expired_trial_is_blocked()
    {
        long now = 1_000_000;
        var d = LicenseLogic.Offline(Cache("trial", now, trialEnds: now - LicenseLogic.Day), now, now, now - 100);
        Assert.False(d.Allowed);
        Assert.Equal("expired", d.State);
    }

    [Fact]
    public void Offline_licensed_without_end_is_allowed()
    {
        long now = 1_000_000;
        var d = LicenseLogic.Offline(Cache("licensed", now, licEnds: null), now, now, now - 100);
        Assert.True(d.Allowed);
        Assert.Equal("licensed", d.State);
    }

    [Fact]
    public void Offline_licensed_past_end_is_blocked()
    {
        long now = 1_000_000;
        var d = LicenseLogic.Offline(Cache("licensed", now, licEnds: now - LicenseLogic.Day), now, now, now - 100);
        Assert.False(d.Allowed);
        Assert.Equal("expired", d.State);
    }

    [Fact]
    public void Offline_cache_older_than_the_grace_needs_the_server()
    {
        long server = 1_000_000;
        long now = server + (LicenseLogic.OfflineDaysTrial + 1) * LicenseLogic.Day;   // past the offline window
        var d = LicenseLogic.Offline(Cache("trial", server, trialEnds: now + 10 * LicenseLogic.Day), now, now, server);
        Assert.False(d.Allowed);
        Assert.Equal("needs_online", d.State);
    }

    [Fact]
    public void A_license_gets_a_longer_offline_window_than_a_trial()
    {
        long server = 1_000_000;
        long now = server + (LicenseLogic.OfflineDaysTrial + 1) * LicenseLogic.Day;   // past trial window, within licensed
        var d = LicenseLogic.Offline(Cache("licensed", server, licEnds: null), now, now, server);
        Assert.True(d.Allowed);
    }

    [Fact]
    public void Clock_set_far_back_while_offline_is_blocked()
    {
        long lastSeen = 2_000_000;
        long now = lastSeen - 3 * 3600;                                               // more than the 2h slack
        var d = LicenseLogic.Offline(Cache("licensed", lastSeen, licEnds: null), now, lastSeen, 1_000_000);
        Assert.False(d.Allowed);
        Assert.Equal("clock", d.State);
    }

    [Fact]
    public void First_run_without_a_cache_gets_a_short_grace_then_needs_the_server()
    {
        long first = 1_000_000;
        var inGrace = LicenseLogic.Offline(null, first + LicenseLogic.Day, 0, first);
        Assert.True(inGrace.Allowed);
        Assert.Equal("offline_grace", inGrace.State);

        var afterGrace = LicenseLogic.Offline(null, first + (LicenseLogic.FirstRunGraceDays + 1) * LicenseLogic.Day, 0, first);
        Assert.False(afterGrace.Allowed);
        Assert.Equal("needs_online", afterGrace.State);
    }
}
