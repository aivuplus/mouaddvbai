using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NOVA.Core;
using NOVA.Database;
using NOVA.Logging;

namespace NOVA.UI.Iptv;

/// <summary>
/// IPTV subscriptions the user adds (M3U address or file, or Xtream Codes host + user + password).
/// Passwords and list addresses are encrypted with Windows DPAPI for the current Windows user and never written
/// to a log; the catalogs (names, logos, categories) are cached in %LOCALAPPDATA%\MouadDVB\iptv. The page gets
/// names and ids only; stream addresses are made here when something is played.
/// </summary>
internal sealed class IptvService
{
    private const string SubsKey = "iptv_subs";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MouadDVB-IPTV-v1");
    private readonly Store _store;
    private readonly HttpClient _http;
    private readonly string _dir;
    private readonly Dictionary<string, IptvCatalog> _catalogs = [];
    private readonly Dictionary<string, List<string>> _m3uUrls = [];
    private readonly object _gate = new();

    public IptvService(Store store, HttpClient http, string dataDir)
    {
        _store = store;
        _http = http;
        _dir = Path.Combine(dataDir, "iptv");
    }

    // ---------- subscriptions ----------

    private sealed class Secret { public string Pass { get; set; } = ""; public string Url { get; set; } = ""; }

    private JsonArray Subs()
    {
        try { return JsonNode.Parse(_store.Get(SubsKey) ?? "[]") as JsonArray ?? new JsonArray(); }
        catch (JsonException) { return new JsonArray(); }
    }

    private void SaveSubs(JsonArray subs) => _store.SetLater(SubsKey, subs.ToJsonString());

    private static string Protect(Secret s) =>
        Convert.ToBase64String(ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(s), Entropy, DataProtectionScope.CurrentUser));

    private static Secret Unprotect(string? b64)
    {
        if (string.IsNullOrEmpty(b64)) return new Secret();
        try { return JsonSerializer.Deserialize<Secret>(ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.CurrentUser)) ?? new Secret(); }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException) { return new Secret(); }
    }

    private JsonObject? Sub(string id) => Subs().OfType<JsonObject>().FirstOrDefault(s => (string?)s["id"] == id);

    /// <summary>Subscriptions for the page: no password, no list address.</summary>
    public JsonArray List()
    {
        var list = new JsonArray();
        foreach (var s in Subs().OfType<JsonObject>())
        {
            var id = (string?)s["id"] ?? "";
            var c = Catalog(id);
            list.Add(new JsonObject
            {
                ["id"] = id, ["name"] = (string?)s["name"], ["kind"] = (string?)s["kind"], ["host"] = (string?)s["host"] ?? "",
                ["user"] = (string?)s["user"] ?? "", ["fromFile"] = (bool?)s["fromFile"] ?? false,
                ["status"] = c?.Status ?? "", ["expires"] = c?.Expires ?? 0, ["updated"] = c?.Updated ?? 0,
                ["live"] = c?.Live.Items.Count ?? 0, ["movies"] = c?.Movies.Items.Count ?? 0, ["series"] = c?.Series.Items.Count ?? 0,
            });
        }
        return list;
    }

    /// <summary>Adds or edits a subscription. An empty password or address when editing keeps the stored one.</summary>
    public string Save(JsonObject m)
    {
        var subs = Subs();
        var id = (string?)m["id"];
        var old = id is null ? null : subs.OfType<JsonObject>().FirstOrDefault(s => (string?)s["id"] == id);
        var kind = (string?)m["kind"] == "xtream" ? "xtream" : "m3u";
        var secret = Unprotect((string?)old?["secret"]);
        var o = new JsonObject
        {
            ["id"] = old != null ? id : "sub" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant(),
            ["name"] = ((string?)m["name"] ?? "").Trim() is { Length: > 0 } n ? n : "IPTV",
            ["kind"] = kind,
            ["created"] = (long?)old?["created"] ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        if (kind == "xtream")
        {
            o["host"] = Core.Iptv.NormalizeHost((string?)m["host"] ?? "");
            o["user"] = ((string?)m["user"] ?? "").Trim();
            if (((string?)o["user"])!.Length == 0) throw new ArgumentException("user");
            var pass = (string?)m["pass"] ?? "";
            if (pass.Length > 0) secret.Pass = pass;
            if (secret.Pass.Length == 0) throw new ArgumentException("pass");
        }
        else
        {
            var url = ((string?)m["url"] ?? "").Trim();
            bool fromFile = (bool?)m["fromFile"] ?? (old != null && ((bool?)old["fromFile"] ?? false));
            if (url.Length > 0)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new ArgumentException("url");
                secret.Url = url;
                fromFile = false;
                o["host"] = u.Host;
            }
            else o["host"] = (string?)old?["host"] ?? "";
            o["fromFile"] = fromFile;
            if (!fromFile && secret.Url.Length == 0) throw new ArgumentException("url");
        }
        o["secret"] = Protect(secret);
        if (old != null) subs[subs.IndexOf(old)] = o; else subs.Add(o);
        SaveSubs(subs);
        return (string)o["id"]!;
    }

    public void Delete(string id)
    {
        var subs = Subs();
        var s = subs.OfType<JsonObject>().FirstOrDefault(x => (string?)x["id"] == id);
        if (s != null) subs.Remove(s);
        SaveSubs(subs);
        lock (_gate) { _catalogs.Remove(id); _m3uUrls.Remove(id); }
        try { var d = Path.Combine(_dir, SafeId(id)); if (Directory.Exists(d)) Directory.Delete(d, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"IPTV cache not removed: {ex.Message}"); }
    }

    private static string SafeId(string id) => new(id.Where(char.IsAsciiLetterOrDigit).ToArray());

    // ---------- catalogs ----------

    private IptvCatalog? Catalog(string id)
    {
        lock (_gate) if (_catalogs.TryGetValue(id, out var cached)) return cached;
        var file = Path.Combine(_dir, SafeId(id), "catalog.json");
        if (!File.Exists(file)) return null;
        try
        {
            var c = JsonSerializer.Deserialize<IptvCatalog>(File.ReadAllText(file));
            if (c != null) lock (_gate) _catalogs[id] = c;
            return c;
        }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    private void Keep(string id, IptvCatalog c, List<string>? urls)
    {
        var d = Path.Combine(_dir, SafeId(id));
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "catalog.json"), JsonSerializer.Serialize(c));
        if (urls != null)
            File.WriteAllBytes(Path.Combine(d, "urls.bin"), ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(urls), Entropy, DataProtectionScope.CurrentUser));
        lock (_gate) { _catalogs[id] = c; if (urls != null) _m3uUrls[id] = urls; }
    }

    private List<string> M3uUrls(string id)
    {
        lock (_gate) if (_m3uUrls.TryGetValue(id, out var known)) return known;
        var f = Path.Combine(_dir, SafeId(id), "urls.bin");
        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(ProtectedData.Unprotect(File.ReadAllBytes(f), Entropy, DataProtectionScope.CurrentUser)) ?? [];
            lock (_gate) _m3uUrls[id] = list;
            return list;
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException) { return []; }
    }

    /// <summary>Downloads the catalog again (or reads the given M3U text for a list from a file). Returns the new counts.</summary>
    public async Task<JsonObject> RefreshAsync(string id, string? m3uText = null)
    {
        var s = Sub(id) ?? throw new ArgumentException("subscription");
        var secret = Unprotect((string?)s["secret"]);
        if ((string?)s["kind"] == "xtream")
        {
            string host = (string)s["host"]!, user = (string)s["user"]!;
            var cat = new IptvCatalog { Updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            var login = await GetJsonAsync(Core.Iptv.ApiUrl(host, user, secret.Pass)).ConfigureAwait(false);
            if (Core.Iptv.At(login, "user_info") is null) throw new InvalidDataException("login");
            Core.Iptv.ApplyUserInfo(cat, login);
            if (Core.Iptv.At(Core.Iptv.At(login, "user_info"), "auth")?.ToString() == "0") throw new InvalidDataException("login");
            // sections the provider does not offer simply stay empty
            cat.Live.Cats = Core.Iptv.ParseCategories(await TryJsonAsync(Core.Iptv.ApiUrl(host, user, secret.Pass, "get_live_categories")).ConfigureAwait(false));
            cat.Live.Items = Core.Iptv.ParseStreams(await TryJsonAsync(Core.Iptv.ApiUrl(host, user, secret.Pass, "get_live_streams")).ConfigureAwait(false), "live");
            cat.Movies.Cats = Core.Iptv.ParseCategories(await TryJsonAsync(Core.Iptv.ApiUrl(host, user, secret.Pass, "get_vod_categories")).ConfigureAwait(false));
            cat.Movies.Items = Core.Iptv.ParseStreams(await TryJsonAsync(Core.Iptv.ApiUrl(host, user, secret.Pass, "get_vod_streams")).ConfigureAwait(false), "movies");
            cat.Series.Cats = Core.Iptv.ParseCategories(await TryJsonAsync(Core.Iptv.ApiUrl(host, user, secret.Pass, "get_series_categories")).ConfigureAwait(false));
            cat.Series.Items = Core.Iptv.ParseStreams(await TryJsonAsync(Core.Iptv.ApiUrl(host, user, secret.Pass, "get_series")).ConfigureAwait(false), "series");
            Keep(id, cat, null);
            Log.Info($"IPTV {id}: {cat.Live.Items.Count} live, {cat.Movies.Items.Count} movies, {cat.Series.Items.Count} series, status {cat.Status}");
            return Counts(cat);
        }
        string text = m3uText ?? (secret.Url.Length > 0 ? await _http.GetStringAsync(secret.Url).ConfigureAwait(false) : throw new InvalidDataException("file"));
        var (c, urls) = Core.Iptv.ParseM3u(text);
        if (urls.Count == 0) throw new InvalidDataException("empty");
        Keep(id, c, urls);
        Log.Info($"IPTV {id}: M3U with {urls.Count} entries");
        return Counts(c);
    }

    private static JsonObject Counts(IptvCatalog c) => new()
    {
        ["live"] = c.Live.Items.Count, ["movies"] = c.Movies.Items.Count, ["series"] = c.Series.Items.Count, ["status"] = c.Status, ["expires"] = c.Expires,
    };

    private async Task<JsonNode?> GetJsonAsync(string url)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var resp = await _http.GetAsync(url, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}", null, resp.StatusCode);
        return JsonNode.Parse(await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false));
    }

    private async Task<JsonNode?> TryJsonAsync(string url)
    {
        try { return await GetJsonAsync(url).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Log.Warn($"IPTV: a section could not be read ({ex.GetType().Name})");
            return null;
        }
    }

    private static IptvSection SectionOf(IptvCatalog c, string section) => section switch { "movies" => c.Movies, "series" => c.Series, _ => c.Live };

    private static JsonObject ItemJson(IptvItem i, string sub, string section) => new()
    {
        ["sub"] = sub, ["section"] = section, ["id"] = i.Id, ["name"] = i.Name, ["logo"] = i.Logo, ["cat"] = i.Cat,
        ["rating"] = i.Rating, ["year"] = i.Year, ["num"] = i.Num,
    };

    public JsonArray Categories(string id, string section)
    {
        var c = Catalog(id);
        var arr = new JsonArray();
        if (c is null) return arr;
        var sec = SectionOf(c, section);
        var counts = sec.Items.GroupBy(i => i.Cat).ToDictionary(g => g.Key, g => g.Count());
        var known = sec.Cats.Select(x => x.Id).ToHashSet();
        foreach (var cat in sec.Cats.Where(x => counts.ContainsKey(x.Id)))
            arr.Add(new JsonObject { ["id"] = cat.Id, ["name"] = cat.Name.Length > 0 ? cat.Name : "—", ["count"] = counts[cat.Id] });
        int loose = sec.Items.Count(i => !known.Contains(i.Cat));
        if (loose > 0) arr.Add(new JsonObject { ["id"] = "", ["name"] = "—", ["count"] = loose });
        return arr;
    }

    public JsonObject Items(string id, string section, string? cat, string? q, int offset, int limit)
    {
        var c = Catalog(id);
        var res = new JsonArray();
        int total = 0;
        if (c != null)
        {
            var sec = SectionOf(c, section);
            IEnumerable<IptvItem> items = sec.Items;
            var known = sec.Cats.Select(x => x.Id).ToHashSet();
            if (cat == "") items = items.Where(i => !known.Contains(i.Cat));
            else if (cat != null) items = items.Where(i => i.Cat == cat);
            if (!string.IsNullOrWhiteSpace(q)) items = items.Where(i => i.Name.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase));
            var list = items.ToList();
            total = list.Count;
            foreach (var i in list.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 500))) res.Add(ItemJson(i, id, section));
        }
        return new JsonObject { ["items"] = res, ["total"] = total };
    }

    /// <summary>Search in every subscription and section by name.</summary>
    public JsonArray Search(string q, int limit)
    {
        var res = new JsonArray();
        q = q.Trim();
        if (q.Length < 2) return res;
        foreach (var s in Subs().OfType<JsonObject>())
        {
            var id = (string?)s["id"] ?? "";
            var c = Catalog(id);
            if (c is null) continue;
            foreach (var section in new[] { "live", "movies", "series" })
                foreach (var i in SectionOf(c, section).Items.Where(i => i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))
                {
                    res.Add(ItemJson(i, id, section));
                    if (res.Count >= limit) return res;
                }
        }
        return res;
    }

    public async Task<JsonObject> SeriesInfoAsync(string id, string seriesId)
    {
        var s = Sub(id) ?? throw new ArgumentException("subscription");
        if ((string?)s["kind"] != "xtream") return new JsonObject { ["seasons"] = new JsonArray() };
        var secret = Unprotect((string?)s["secret"]);
        var root = await GetJsonAsync(Core.Iptv.ApiUrl((string)s["host"]!, (string)s["user"]!, secret.Pass, "get_series_info", "series_id=" + Uri.EscapeDataString(seriesId))).ConfigureAwait(false);
        return Core.Iptv.ParseSeriesInfo(root);
    }

    public async Task<JsonObject> VodInfoAsync(string id, string vodId)
    {
        var s = Sub(id) ?? throw new ArgumentException("subscription");
        if ((string?)s["kind"] != "xtream") return new JsonObject();
        var secret = Unprotect((string?)s["secret"]);
        var root = await GetJsonAsync(Core.Iptv.ApiUrl((string)s["host"]!, (string)s["user"]!, secret.Pass, "get_vod_info", "vod_id=" + Uri.EscapeDataString(vodId))).ConfigureAwait(false);
        return Core.Iptv.ParseVodInfo(root);
    }

    /// <summary>The address to play: from the stored list (M3U) or made from host, user and password (Xtream).</summary>
    public string StreamUrl(string id, string section, string itemId, string? episodeExt)
    {
        var s = Sub(id) ?? throw new ArgumentException("subscription");
        if ((string?)s["kind"] == "xtream")
        {
            var secret = Unprotect((string?)s["secret"]);
            string ext = episodeExt ?? Catalog(id)?.Movies.Items.FirstOrDefault(i => i.Id == itemId)?.Ext ?? "";
            return Core.Iptv.StreamUrl((string)s["host"]!, (string)s["user"]!, secret.Pass, section, itemId, ext);
        }
        var urls = M3uUrls(id);
        return int.TryParse(itemId, out var n) && n >= 0 && n < urls.Count ? urls[n] : throw new ArgumentException("item");
    }
}
