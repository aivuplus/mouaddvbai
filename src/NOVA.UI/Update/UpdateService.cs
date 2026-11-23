using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NOVA.Logging;

namespace NOVA.UI.Update;

/// <summary>
/// In-app updater. It reads a small manifest (update.json) from a URL you control, compares the version there with
/// the running one, and — when the user accepts — downloads the installer, checks its SHA-256, and hands it to
/// <see cref="MainWindow"/> to run. The app shows which version it is on and whether an update is waiting.
/// Nothing is downloaded or installed without the user's click; the check itself only reads a tiny JSON file.
/// The manifest URL comes from the embedded update.json, overridable by an update.json placed next to the exe.
/// </summary>
internal sealed class UpdateService
{
    private readonly HttpClient _http;
    private readonly string _manifestUrl;
    public bool AutoCheck { get; }

    /// <summary>The running version, three parts (e.g. "1.3.0").</summary>
    public string CurrentVersion { get; } = typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private sealed record Manifest(string Version, string Notes, string Url, string Sha256, bool Mandatory, string Page);
    private Manifest? _latest;

    private string _state = "idle";       // idle | checking | available | uptodate | downloading | ready | error
    private int _pct;
    private string? _error;

    /// <summary>Current state: idle, checking, available, uptodate, downloading, ready or error.</summary>
    public string State => _state;

    /// <summary>Path of the downloaded installer once the state is "ready".</summary>
    public string? InstallerPath { get; private set; }

    public event Action? Changed;

    public UpdateService(HttpClient http)
    {
        _http = http;
        (_manifestUrl, AutoCheck) = ReadConfig();
    }

    /// <summary>True once a real manifest URL has been set (the placeholder OWNER/REPO does not count).</summary>
    public bool Configured => _manifestUrl.Length > 0 && !_manifestUrl.Contains("OWNER/REPO", StringComparison.OrdinalIgnoreCase);

    private static (string url, bool autoCheck) ReadConfig()
    {
        // A file next to the exe wins, so the URL can change without a rebuild; otherwise the built-in copy.
        try
        {
            string beside = Path.Combine(AppContext.BaseDirectory, "update.json");
            string? text = File.Exists(beside) ? File.ReadAllText(beside) : null;
            if (text is null)
            {
                using var s = typeof(UpdateService).Assembly.GetManifestResourceStream("YOURINADVB.update.json");
                if (s != null) { using var r = new StreamReader(s); text = r.ReadToEnd(); }
            }
            if (text is null) return ("", true);
            var o = JsonNode.Parse(text)?.AsObject();
            return (((string?)o?["manifestUrl"] ?? "").Trim(), (bool?)o?["autoCheck"] ?? true);
        }
        catch (Exception ex) when (ex is JsonException or IOException) { return ("", true); }
    }

    public JsonObject ToJson() => new()
    {
        ["evt"] = "update",
        ["configured"] = Configured,
        ["state"] = _state,
        ["current"] = CurrentVersion,
        ["version"] = _latest?.Version,
        ["notes"] = _latest?.Notes,
        ["page"] = _latest?.Page,
        ["mandatory"] = _latest?.Mandatory ?? false,
        ["pct"] = _pct,
        ["error"] = _error,
    };

    private void Set(string state) { _state = state; Changed?.Invoke(); }

    /// <summary>Reads the manifest and decides whether a newer version is published. Safe to call on a timer.</summary>
    public async Task CheckAsync()
    {
        if (!Configured) { _state = "idle"; return; }        // not set up yet: stay silent, no error shown
        _error = null;
        Set("checking");
        try
        {
            string json = await _http.GetStringAsync(_manifestUrl).ConfigureAwait(false);
            var o = JsonNode.Parse(json)?.AsObject() ?? throw new JsonException("empty manifest");
            var m = new Manifest(
                ((string?)o["version"] ?? "").Trim(),
                ((string?)o["notes"] ?? "").Trim(),
                ((string?)o["url"] ?? "").Trim(),
                ((string?)o["sha256"] ?? "").Trim(),
                (bool?)o["mandatory"] ?? false,
                ((string?)o["page"] ?? "").Trim());
            if (m.Version.Length == 0) throw new JsonException("manifest has no version");
            _latest = m;
            Set(IsNewer(m.Version, CurrentVersion) ? "available" : "uptodate");
        }
        catch (HttpRequestException hex) when (hex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // No release / manifest published at that URL yet: not an error, just nothing to update to.
            Log.Info("Update check: no manifest published yet (404).");
            Set("uptodate");
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            Log.Warn($"Update check failed: {ex.Message}");
            Set("error");
        }
    }

    /// <summary>Downloads the installer for the latest manifest and verifies it. On success the state becomes "ready".</summary>
    public async Task DownloadAsync()
    {
        if (_latest is null || _latest.Url.Length == 0) return;
        _error = null; _pct = 0;
        Set("downloading");
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "YOURINADVB-update");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, $"YOURINADVB-Setup-{Safe(_latest.Version)}.exe");
            await DownloadToAsync(_latest.Url, file).ConfigureAwait(false);

            if (_latest.Sha256.Length > 0 && !VerifySha256(file, _latest.Sha256))
            {
                _error = "The downloaded file did not match its checksum.";
                Log.Warn("Update: SHA-256 mismatch, refusing to install.");
                Set("error");
                return;
            }
            InstallerPath = file;
            Set("ready");                                     // MainWindow runs the installer and quits
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            Log.Warn($"Update download failed: {ex.Message}");
            Set("error");
        }
    }

    private async Task DownloadToAsync(string url, string file)
    {
        // ResponseHeadersRead so the body read is not bound by HttpClient.Timeout (installers can be large).
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
        await using var dst = File.Create(file);
        var buf = new byte[81920];
        long done = 0; int n, last = -1;
        while ((n = await src.ReadAsync(buf).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n)).ConfigureAwait(false);
            done += n;
            if (total > 0) { int p = (int)(done * 100 / total); if (p != last) { last = p; _pct = p; Changed?.Invoke(); } }
        }
    }

    private static bool VerifySha256(string file, string expected)
    {
        using var s = File.OpenRead(file);
        string got = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
        return got == expected.Replace(" ", "").ToLowerInvariant();
    }

    /// <summary>True when <paramref name="a"/> is a higher version than <paramref name="b"/> (numeric, dot-separated).</summary>
    public static bool IsNewer(string a, string b)
    {
        var pa = Parts(a); var pb = Parts(b);
        for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            int x = i < pa.Length ? pa[i] : 0, y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x > y;
        }
        return false;
    }

    private static int[] Parts(string v) =>
        (v ?? "").Split('.', '-', '+').Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out int n) ? n : 0).ToArray();

    private static string Safe(string v) => new(v.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
}
