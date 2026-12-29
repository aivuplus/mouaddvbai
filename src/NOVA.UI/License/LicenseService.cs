using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using NOVA.Core;
using NOVA.Database;
using NOVA.Logging;

namespace NOVA.UI.License;

/// <summary>
/// Trial and license of this PC, decided by the MouadDVB license server (license-server/). The last signed
/// answer is kept twice (database and registry) for offline days; the latest time seen and the first start
/// are kept the same way, so deleting one copy or setting the clock back does not reset the trial.
/// Nothing personal is sent: a SHA-256 of the Windows machine id and the system drive serial, the app
/// version, a random nonce and, when the viewer types one, the license key.
/// </summary>
internal sealed class LicenseService
{
    private const string RegPath = @"Software\MouadDVB\State";
    private readonly Store _store;
    private readonly HttpClient _http;
    private readonly string _serverUrl, _publicKey;

    /// <summary>
    /// A client built for the license check only. It bypasses two things that make the check time out while a
    /// browser on the same PC still works: a broken auto-proxy (UseProxy = false) and a dead IPv6 route (the
    /// connect callback resolves the host and tries IPv4 first, then IPv6, each with its own short timeout).
    /// </summary>
    private static readonly HttpClient Net = BuildClient();

    private static HttpClient BuildClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (ctx, ct) =>
            {
                var host = ctx.DnsEndPoint.Host;
                var port = ctx.DnsEndPoint.Port;
                IPAddress[] addrs;
                try { addrs = await Dns.GetHostAddressesAsync(host, ct); }
                catch (SocketException) { addrs = Array.Empty<IPAddress>(); }
                var ordered = addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                                   .Concat(addrs.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6))
                                   .ToArray();
                if (ordered.Length == 0 && IPAddress.TryParse(host, out var literal)) ordered = new[] { literal };
                Exception? last = null;
                foreach (var ip in ordered)
                {
                    var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        attempt.CancelAfter(TimeSpan.FromSeconds(5));
                        await sock.ConnectAsync(new IPEndPoint(ip, port), attempt.Token);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                    {
                        last = ex;
                        sock.Dispose();
                    }
                }
                throw last ?? new SocketException((int)SocketError.HostNotFound);
            }
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("YOURINADVB-License/1.1");
        return http;
    }
    public string MachineId { get; }
    public bool Configured => _serverUrl.Length > 0 && _publicKey.Length > 0;
    public LicenseDecision Decision { get; private set; } = new(true, "checking", null, false, "");
    public LicenseStatus? Status { get; private set; }

    public event Action<LicenseDecision>? Changed;

    public LicenseService(Store store, HttpClient http)
    {
        _store = store;
        _http = http;
        (_serverUrl, _publicKey) = ReadConfig();
        MachineId = ComputeMachineId();
    }

    private static (string, string) ReadConfig()
    {
        try
        {
            using var s = typeof(LicenseService).Assembly.GetManifestResourceStream("MouadDVB.license.json");
            if (s is null) return ("", "");
            var o = JsonNode.Parse(s)?.AsObject();
            return (((string?)o?["serverUrl"] ?? "").Trim().TrimEnd('/'), ((string?)o?["publicKey"] ?? "").Trim());
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException) { return ("", ""); }
    }

    /// <summary>SHA-256 (hex) of the Windows MachineGuid and the serial of the system drive.</summary>
    private static string ComputeMachineId()
    {
        string guid = "", serial = "";
        try
        {
            using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            guid = k?.GetValue("MachineGuid") as string ?? "";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        try
        {
            var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            if (GetVolumeInformation(root, null, 0, out uint vs, out _, out _, null, 0)) serial = vs.ToString("X8");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"MouadDVB|{guid}|{serial}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool GetVolumeInformation(string root, StringBuilder? name, int nameSize, out uint serial, out uint maxLen, out uint flags, StringBuilder? fs, int fsSize);

    // ---------- times and the kept answer, stored twice ----------

    private static long UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private string? RegGet(string name)
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(RegPath); return k?.GetValue(name) as string; }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    private void RegSet(string name, string value)
    {
        try { using var k = Registry.CurrentUser.CreateSubKey(RegPath); k.SetValue(name, value); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
    }

    private long ReadTime(string name, bool max)
    {
        long a = long.TryParse(_store.Get("license_" + name), out var x) ? x : 0;
        long b = long.TryParse(RegGet(name), out var y) ? y : 0;
        if (a == 0) return b;
        if (b == 0) return a;
        return max ? Math.Max(a, b) : Math.Min(a, b);
    }

    private void WriteTime(string name, long v)
    {
        _store.SetLater("license_" + name, v.ToString());
        RegSet(name, v.ToString());
    }

    private (string payload, string sig)? ReadCache()
    {
        foreach (var raw in new[] { _store.Get("license_cache"), RegGet("cache") })
        {
            if (string.IsNullOrEmpty(raw)) continue;
            try
            {
                var o = JsonNode.Parse(raw)?.AsObject();
                var p = (string?)o?["payload"];
                var s = (string?)o?["sig"];
                if (p != null && s != null && LicenseLogic.Accept(p, s, _publicKey, MachineId, null) != null) return (p, s);
            }
            catch (System.Text.Json.JsonException) { }
        }
        return null;
    }

    private void WriteCache(string payload, string sig)
    {
        var raw = new JsonObject { ["payload"] = payload, ["sig"] = sig }.ToJsonString();
        _store.SetLater("license_cache", raw);
        RegSet("cache", raw);
    }

    // ---------- checking ----------

    /// <summary>Decides from what this PC kept (instant), then asks the server. Safe to call again at any time.</summary>
    public async Task CheckAsync()
    {
        if (!Configured)
        {
            Set(new LicenseDecision(true, "unconfigured", null, false, ""));
            return;
        }
        long now = UnixNow();
        long first = ReadTime("first", max: false);
        if (first == 0) { first = now; WriteTime("first", now); }
        long seen = ReadTime("seen", max: true);
        var cached = ReadCache();
        var cachedStatus = cached is { } c ? LicenseLogic.Parse(c.payload) : null;
        if (Decision.State == "checking") Set(LicenseLogic.Offline(cachedStatus, now, seen, first), cachedStatus);

        var fresh = await AskAsync("/api/check", null);
        if (fresh.Status != null)
        {
            Set(LicenseLogic.FromServer(fresh.Status), fresh.Status);
            WriteTime("seen", Math.Max(seen, Math.Max(now, fresh.Status.ServerTime)));
        }
        else
        {
            Set(LicenseLogic.Offline(cachedStatus, now, seen, first), cachedStatus);
            if (now > seen) WriteTime("seen", now);
        }
    }

    /// <summary>Activates a license key on this PC. Returns an error code (invalid_key, other_device, revoked, offline) or null.</summary>
    public async Task<string?> ActivateAsync(string key)
    {
        if (!Configured) return "unconfigured";
        var r = await AskAsync("/api/activate", key.Trim().ToUpperInvariant());
        if (r.Status != null)
        {
            Set(LicenseLogic.FromServer(r.Status), r.Status);
            WriteTime("seen", Math.Max(UnixNow(), r.Status.ServerTime));
            return r.Status.State == "licensed" ? null : r.Status.State;
        }
        return r.Error ?? "offline";
    }

    /// <summary>
    /// Feed keys: the posts of the owner's private key channel, through the license server (POST /api/feeds, the same
    /// machine id as the check). The relay's read key stays on the server; this PC only ever sees the posts.
    /// Returns (json text, null) or (null, error code: unconfigured, offline, unknown_machine, expired, relay, ...).
    /// </summary>
    public async Task<(string? Text, string? Error)> FeedsAsync()
    {
        if (!Configured) return (null, "unconfigured");
        var json = new JsonObject { ["mid"] = MachineId, ["nonce"] = LicenseLogic.NewNonce(), ["app"] = typeof(LicenseService).Assembly.GetName().Version?.ToString(3) ?? "" }.ToJsonString();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await Net.PostAsync(_serverUrl + "/api/feeds", content, cts.Token);
                var text = await resp.Content.ReadAsStringAsync(cts.Token);
                var o = JsonNode.Parse(text)?.AsObject();
                if (!resp.IsSuccessStatusCode || (bool?)o?["ok"] != true) return (null, (string?)o?["error"] ?? $"http {(int)resp.StatusCode}");
                return (text, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
            {
                if (attempt == 2) { Log.Info($"Feed keys: license server not reachable ({ex.GetType().Name})"); return (null, "offline"); }
                try { await Task.Delay(700); } catch (Exception d) when (d is TaskCanceledException) { }
            }
        }
        return (null, "offline");
    }

    private async Task<(LicenseStatus? Status, string? Error)> AskAsync(string path, string? key)
    {
        var nonce = LicenseLogic.NewNonce();
        var body = new JsonObject { ["mid"] = MachineId, ["nonce"] = nonce, ["app"] = typeof(LicenseService).Assembly.GetName().Version?.ToString(3) ?? "" };
        if (key != null) body["key"] = key;
        var json = body.ToJsonString();
        // Up to three tries: a slow network or a just-woken Wi-Fi often fails the first connect and succeeds right after.
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await Net.PostAsync(_serverUrl + path, content, cts.Token);
                var text = await resp.Content.ReadAsStringAsync(cts.Token);
                var o = JsonNode.Parse(text)?.AsObject();
                if (!resp.IsSuccessStatusCode) return (null, (string?)o?["error"] ?? $"http {(int)resp.StatusCode}");
                var payload = (string?)o?["payload"];
                var sig = (string?)o?["sig"];
                if (payload is null || sig is null) return (null, "server");
                var status = LicenseLogic.Accept(payload, sig, _publicKey, MachineId, nonce);
                if (status is null)
                {
                    Log.Warn("License: the server answer is not signed by the license key, ignored");
                    return (null, "signature");
                }
                WriteCache(payload, sig);
                return (status, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
            {
                last = ex;
                if (attempt < 3) { try { await Task.Delay(700); } catch (Exception d) when (d is TaskCanceledException) { } }
            }
        }
        Log.Info($"License server not reachable ({last?.GetType().Name}) after 3 tries");
        return (null, "offline");
    }

    private void Set(LicenseDecision d, LicenseStatus? s = null)
    {
        Decision = d;
        if (s != null) Status = s;
        Log.Info($"License: {d.State}{(d.Offline ? " (offline)" : "")}");
        Changed?.Invoke(d);
    }

    /// <summary>For the interface: state, end date, days left, short machine id, owner contact.</summary>
    public JsonObject ToJson()
    {
        var d = Decision;
        long now = UnixNow();
        return new JsonObject
        {
            ["evt"] = "license",
            ["configured"] = Configured,
            ["allowed"] = d.Allowed,
            ["state"] = d.State,
            ["ends"] = d.Ends,
            ["daysLeft"] = d.Ends is long e ? Math.Max(0, (int)Math.Ceiling((e - now) / 86400.0)) : null,
            ["offline"] = d.Offline,
            ["key"] = Status?.Key ?? "",
            ["machine"] = MachineId[..16].ToUpperInvariant(),
            ["machineFull"] = MachineId,
            ["telegram"] = "https://t.me/Kingsharing1",
        };
    }
}
