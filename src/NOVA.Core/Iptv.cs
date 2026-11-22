using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NOVA.Core;

/// <summary>One entry of an IPTV catalog: a live channel, a movie or a series. No address or password in it.</summary>
public sealed class IptvItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Logo { get; set; } = "";
    public string Cat { get; set; } = "";
    public string Ext { get; set; } = "";
    public string Rating { get; set; } = "";
    public string Year { get; set; } = "";
    public string EpgId { get; set; } = "";
    public int Num { get; set; }
}

public sealed class IptvCategory
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>Live, Movies or Series of one subscription.</summary>
public sealed class IptvSection
{
    public List<IptvCategory> Cats { get; set; } = [];
    public List<IptvItem> Items { get; set; } = [];
}

public sealed class IptvCatalog
{
    public IptvSection Live { get; set; } = new();
    public IptvSection Movies { get; set; } = new();
    public IptvSection Series { get; set; } = new();
    public long Updated { get; set; }
    /// <summary>active, expired, disabled, banned or "" when the provider does not say.</summary>
    public string Status { get; set; } = "";
    /// <summary>Unix seconds of the end of the subscription, 0 when unknown or unlimited.</summary>
    public long Expires { get; set; }
    public int MaxConnections { get; set; }
}

/// <summary>
/// Reading IPTV subscriptions the user provides: M3U / M3U8 lists and the Xtream Codes player API
/// (player_api.php). Pure functions, so they can be tested without a server.
/// </summary>
public static class Iptv
{
    private static readonly Regex Attr = new("([\\w-]+)\\s*=\\s*\"([^\"]*)\"", RegexOptions.Compiled);

    /// <summary>
    /// An M3U list. Entries whose address contains /movie/ go to Movies, /series/ to Series, the rest to Live;
    /// group-title gives the category. The addresses come back separately (they can carry the user's password).
    /// </summary>
    public static (IptvCatalog Catalog, List<string> Urls) ParseM3u(string text)
    {
        var cat = new IptvCatalog();
        var urls = new List<string>();
        var groups = new Dictionary<string, Dictionary<string, string>>
        {
            ["live"] = [], ["movies"] = [], ["series"] = [],
        };
        string name = "", logo = "", group = "", epg = "";
        bool haveInfo = false;
        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var (head, title) = SplitTitle(line[8..]);
                var a = new Dictionary<string, string>();
                foreach (Match m in Attr.Matches(head)) a[m.Groups[1].Value.ToLowerInvariant()] = m.Groups[2].Value.Trim();
                name = title.Length > 0 ? title : a.GetValueOrDefault("tvg-name", "");
                logo = a.GetValueOrDefault("tvg-logo", "");
                group = a.GetValueOrDefault("group-title", "");
                epg = a.GetValueOrDefault("tvg-id", "");
                haveInfo = true;
                continue;
            }
            if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase)) { group = line[8..].Trim(); continue; }
            if (line.StartsWith('#')) continue;
            if (!Uri.TryCreate(line, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "rtmp" or "rtsp" or "udp" or "rtp"))
            {
                haveInfo = false;
                continue;
            }
            string section = u.AbsolutePath.Contains("/movie/", StringComparison.OrdinalIgnoreCase) ? "movies"
                : u.AbsolutePath.Contains("/series/", StringComparison.OrdinalIgnoreCase) ? "series" : "live";
            var sec = section == "movies" ? cat.Movies : section == "series" ? cat.Series : cat.Live;
            var g = group.Length > 0 ? group : "";
            if (!groups[section].TryGetValue(g, out var catId))
            {
                catId = (groups[section].Count + 1).ToString(CultureInfo.InvariantCulture);
                groups[section][g] = catId;
                sec.Cats.Add(new IptvCategory { Id = catId, Name = g });
            }
            sec.Items.Add(new IptvItem
            {
                Id = urls.Count.ToString(CultureInfo.InvariantCulture),
                Name = haveInfo && name.Length > 0 ? name : u.Host,
                Logo = SafeImage(logo),
                Cat = catId,
                EpgId = epg,
                Ext = Path.GetExtension(u.AbsolutePath).TrimStart('.'),
            });
            urls.Add(line);
            haveInfo = false;
            name = logo = epg = "";
        }
        cat.Updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return (cat, urls);
    }

    private static (string Head, string Title) SplitTitle(string s)
    {
        bool q = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '"') q = !q;
            else if (s[i] == ',' && !q) return (s[..i], s[(i + 1)..].Trim());
        }
        return (s, "");
    }

    /// <summary>Only web images are shown as logos and covers.</summary>
    public static string SafeImage(string? s) =>
        s != null && (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? s : "";

    // ---------- Xtream Codes ----------

    /// <summary>"http://host:port" from what the user typed (with or without scheme, with or without a trailing path).</summary>
    public static string NormalizeHost(string host)
    {
        host = host.Trim().TrimEnd('/');
        if (!host.Contains("://", StringComparison.Ordinal)) host = "http://" + host;
        if (!Uri.TryCreate(host, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new ArgumentException("host");
        return $"{u.Scheme}://{u.Authority}";
    }

    public static string ApiUrl(string host, string user, string pass, string? action = null, string? extra = null) =>
        $"{host}/player_api.php?username={Uri.EscapeDataString(user)}&password={Uri.EscapeDataString(pass)}" +
        (action is null ? "" : $"&action={action}") + (extra is null ? "" : "&" + extra);

    /// <summary>Address of a stream: live (.ts), movie or series episode (with the provider's container extension).</summary>
    public static string StreamUrl(string host, string user, string pass, string section, string id, string ext)
    {
        string kind = section switch { "movies" => "movie", "series" => "series", _ => "live" };
        string e = section == "live" ? "ts" : (string.IsNullOrWhiteSpace(ext) ? "mp4" : SafeExt(ext));
        return $"{host}/{kind}/{Uri.EscapeDataString(user)}/{Uri.EscapeDataString(pass)}/{Uri.EscapeDataString(id)}.{e}";
    }

    private static string SafeExt(string ext) => Regex.IsMatch(ext, "^[A-Za-z0-9]{1,5}$") ? ext : "mp4";

    /// <summary>A field of an object; providers sometimes send [] where an object is expected.</summary>
    public static JsonNode? At(JsonNode? n, string key) => (n as JsonObject)?[key];

    private static string Str(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue(out string? s) => s ?? "",
        JsonValue v when v.TryGetValue(out long l) => l.ToString(CultureInfo.InvariantCulture),
        JsonValue v when v.TryGetValue(out double d) => d.ToString(CultureInfo.InvariantCulture),
        _ => "",
    };

    /// <summary>user_info of player_api.php: status, end date, connections.</summary>
    public static void ApplyUserInfo(IptvCatalog cat, JsonNode? root)
    {
        var u = At(root, "user_info");
        if (u is null) return;
        cat.Status = Str(At(u, "status")).ToLowerInvariant();
        cat.Expires = long.TryParse(Str(At(u, "exp_date")), out var e) ? e : 0;
        cat.MaxConnections = int.TryParse(Str(At(u, "max_connections")), out var m) ? m : 0;
        if (cat.Expires > 0 && cat.Expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds() && cat.Status == "active") cat.Status = "expired";
    }

    public static List<IptvCategory> ParseCategories(JsonNode? arr) =>
        (arr as JsonArray)?.Select(c => new IptvCategory { Id = Str(At(c, "category_id")), Name = Str(At(c, "category_name")) })
            .Where(c => c.Id.Length > 0).ToList() ?? [];

    /// <summary>get_live_streams, get_vod_streams or get_series.</summary>
    public static List<IptvItem> ParseStreams(JsonNode? arr, string section)
    {
        var list = new List<IptvItem>();
        if (arr is not JsonArray a) return list;
        foreach (var s in a)
        {
            if (s is not JsonObject) continue;
            var id = section == "series" ? Str(s["series_id"]) : Str(s["stream_id"]);
            if (id.Length == 0) continue;
            list.Add(new IptvItem
            {
                Id = id,
                Name = Str(s["name"]),
                Logo = SafeImage(section == "series" ? Str(s["cover"]) : Str(s["stream_icon"])),
                Cat = Str(s["category_id"]),
                Ext = Str(s["container_extension"]),
                Rating = Str(s["rating"]),
                Year = section == "series" ? Year(Str(s["releaseDate"])) : Year(Str(s["year"])),
                EpgId = Str(s["epg_channel_id"]),
                Num = int.TryParse(Str(s["num"]), out var n) ? n : 0,
            });
        }
        return list;
    }

    private static string Year(string s) => s.Length >= 4 && int.TryParse(s[..4], out var y) && y > 1900 ? s[..4] : "";

    /// <summary>get_series_info: seasons with their episodes (id, number, title, extension, plot, picture).</summary>
    public static JsonObject ParseSeriesInfo(JsonNode? root)
    {
        var info = At(root, "info");
        var seasons = new JsonArray();
        if (At(root, "episodes") is JsonObject eps)
        {
            foreach (var (season, list) in eps.OrderBy(kv => int.TryParse(kv.Key, out var k) ? k : 999))
            {
                var items = new JsonArray();
                foreach (var e in (list as JsonArray) ?? new JsonArray())
                {
                    if (e is not JsonObject) continue;
                    var ei = At(e, "info");
                    items.Add(new JsonObject
                    {
                        ["id"] = Str(e["id"]),
                        ["num"] = Str(e["episode_num"]),
                        ["title"] = Str(e["title"]),
                        ["ext"] = Str(e["container_extension"]),
                        ["plot"] = Str(At(ei, "plot")),
                        ["duration"] = Str(At(ei, "duration")),
                        ["image"] = SafeImage(Str(At(ei, "movie_image"))),
                    });
                }
                seasons.Add(new JsonObject { ["season"] = season, ["episodes"] = items });
            }
        }
        return new JsonObject
        {
            ["name"] = Str(At(info, "name")),
            ["plot"] = Str(At(info, "plot")),
            ["cast"] = Str(At(info, "cast")),
            ["genre"] = Str(At(info, "genre")),
            ["rating"] = Str(At(info, "rating")),
            ["year"] = Year(Str(At(info, "releaseDate"))),
            ["cover"] = SafeImage(Str(At(info, "cover"))),
            ["seasons"] = seasons,
        };
    }

    /// <summary>get_vod_info: details of a movie.</summary>
    public static JsonObject ParseVodInfo(JsonNode? root)
    {
        var i = At(root, "info");
        return new JsonObject
        {
            ["plot"] = Str(At(i, "plot")),
            ["cast"] = Str(At(i, "cast")),
            ["director"] = Str(At(i, "director")),
            ["genre"] = Str(At(i, "genre")),
            ["rating"] = Str(At(i, "rating")),
            ["year"] = Year(Str(At(i, "releasedate"))),
            ["duration"] = Str(At(i, "duration")),
            ["cover"] = SafeImage(Str(At(i, "movie_image"))),
        };
    }

    /// <summary>Removes user name, password and query from an address before it is written to a log.</summary>
    public static string Redact(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "?";
        var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // /live/user/pass/id.ts and the like: keep only the kind
        string path = parts.Length >= 4 && parts[0] is "live" or "movie" or "series" ? $"/{parts[0]}/…/{parts[^1]}" : u.AbsolutePath.Length > 1 ? "/…" : "/";
        return $"{u.Scheme}://{u.Host}{path}";
    }
}
