using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using NOVA.Core;
using NOVA.Logging;

namespace NOVA.UI;

/// <summary>
/// Weather for the city the user chose. Forecast: MET Norway Locationforecast 2.0 (free, no key; their terms ask
/// for a User-Agent that names the app and a contact, at most 4 decimals, and respecting Expires /
/// If-Modified-Since). City search: OpenStreetMap Nominatim (at most one request per second, only when the user
/// presses Search). The last forecast is kept on disk, so the bar still shows it offline (marked as old).
/// </summary>
internal sealed class WeatherService
{
    private const string Agent = "YOURINADVB/1.3 (+https://t.me/Kingsharing1)";
    private readonly HttpClient _http;
    private readonly string _file;
    private readonly SemaphoreSlim _searchGate = new(1, 1);
    private DateTime _lastSearch = DateTime.MinValue;

    public WeatherService(HttpClient http, string dataDir)
    {
        _http = http;
        _file = Path.Combine(dataDir, "weather.json");
    }

    private sealed class Cache
    {
        public string Lat { get; set; } = "";
        public string Lon { get; set; } = "";
        public long Expires { get; set; }
        public string? LastModified { get; set; }
        public long Fetched { get; set; }
        public string Body { get; set; } = "";
    }

    private Cache? ReadCache()
    {
        try { return File.Exists(_file) ? JsonSerializer.Deserialize<Cache>(File.ReadAllText(_file)) : null; }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    public async Task<JsonArray> SearchAsync(string q, string lang)
    {
        q = q.Trim();
        if (q.Length < 2) return new JsonArray();
        await _searchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var wait = TimeSpan.FromSeconds(1.1) - (DateTime.UtcNow - _lastSearch);
            if (wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);
            _lastSearch = DateTime.UtcNow;
            var url = "https://nominatim.openstreetmap.org/search?format=jsonv2&limit=8&q=" + Uri.EscapeDataString(q) +
                      "&accept-language=" + Uri.EscapeDataString(lang is "ar" ? "ar,en" : lang is "fr" ? "fr,en" : "en");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(Agent);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            return Weather.ParsePlaces(JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false)));
        }
        finally { _searchGate.Release(); }
    }

    /// <summary>The forecast for these coordinates: from the cache while MET says it is fresh, otherwise asked again.</summary>
    public async Task<JsonObject> ForecastAsync(double lat, double lon)
    {
        string la = Weather.Coord(lat), lo = Weather.Coord(lon);
        var cache = ReadCache();
        bool same = cache != null && cache.Lat == la && cache.Lon == lo && cache.Body.Length > 0;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (same && cache!.Expires > now) return Result(cache, stale: false, error: null);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.met.no/weatherapi/locationforecast/2.0/compact?lat={la}&lon={lo}");
            req.Headers.UserAgent.ParseAdd(Agent);
            if (same && cache!.LastModified != null && DateTimeOffset.TryParse(cache.LastModified, out var lm)) req.Headers.IfModifiedSince = lm;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (resp.StatusCode == (HttpStatusCode)203) Log.Warn("Weather: MET Norway reports this API version as deprecated");
            var c = same && resp.StatusCode == HttpStatusCode.NotModified ? cache! : new Cache { Lat = la, Lon = lo };
            if (resp.StatusCode != HttpStatusCode.NotModified)
            {
                resp.EnsureSuccessStatusCode();
                c.Body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                c.LastModified = resp.Content.Headers.LastModified?.ToString("R");
            }
            // MET's Expires decides when to ask again; at least 10 minutes, at most 2 hours
            var exp = resp.Content.Headers.Expires?.ToUnixTimeSeconds() ?? now + 1800;
            c.Expires = Math.Clamp(exp, now + 600, now + 7200);
            c.Fetched = now;
            try { File.WriteAllText(_file, JsonSerializer.Serialize(c)); }
            catch (IOException ex) { Log.Warn($"Weather cache not written: {ex.Message}"); }
            return Result(c, stale: false, error: null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            string kind = ex switch { HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "busy", HttpRequestException { StatusCode: not null } => "http", JsonException => "format", TaskCanceledException => "timeout", _ => "network" };
            Log.Warn($"Weather: {kind} ({ex.GetType().Name})");
            if (same) return Result(cache!, stale: true, error: kind);
            throw;
        }
    }

    private static JsonObject Result(Cache c, bool stale, string? error)
    {
        var data = Weather.ParseForecast(JsonNode.Parse(c.Body), TimeZoneInfo.Local, DateTimeOffset.UtcNow);
        data["fetched"] = c.Fetched;
        data["stale"] = stale;
        if (error != null) data["error"] = error;
        return data;
    }
}
