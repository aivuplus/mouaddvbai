using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using NOVA.Logging;

namespace NOVA.DVB;

/// <summary>
/// Reads an Enigma2 receiver through its OpenWebif HTTP API: the device name, its bouquets, and the services in them.
/// Each service is turned into a direct TS stream URL (http://host:streamPort/&lt;ref&gt;) that the existing HTTP
/// reception (NetworkTsTuner) plays — so an Enigma2 box is just a source of ready channels, and the receiver does the
/// tuning on its own tuner. The JSON parsing here is pure and unit-tested; the network calls are async and cancellable.
/// </summary>
public sealed class Enigma2Client(HttpClient http, string host, int webPort = 80, int streamPort = 8001)
{
    private string Base => $"http://{host}:{webPort}";

    /// <summary>The receiver's display name from /api/about (falls back to the host).</summary>
    public async Task<string> AboutAsync(CancellationToken ct = default)
    {
        try
        {
            string json = await http.GetStringAsync($"{Base}/api/about", ct).ConfigureAwait(false);
            return ParseAbout(json) is { Length: > 0 } name ? name : host;
        }
        catch (Exception ex) { Log.Warn($"Enigma2 about: {ex.Message}"); return host; }
    }

    public async Task<List<Enigma2Bouquet>> BouquetsAsync(CancellationToken ct = default)
    {
        string json = await http.GetStringAsync($"{Base}/api/bouquets", ct).ConfigureAwait(false);
        return ParseBouquets(json);
    }

    public async Task<List<Enigma2Service>> ServicesAsync(string bouquetRef, CancellationToken ct = default)
    {
        string json = await http.GetStringAsync($"{Base}/api/getservices?sRef={Uri.EscapeDataString(bouquetRef)}", ct).ConfigureAwait(false);
        return ParseServices(json, host, streamPort);
    }

    /// <summary>Convenience: the channels of the first bouquet (or all bouquets, capped), each with a stream URL.</summary>
    public async Task<List<Enigma2Service>> ChannelsAsync(int maxBouquets = 20, int maxChannels = 5000, CancellationToken ct = default)
    {
        var all = new List<Enigma2Service>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bouquets = await BouquetsAsync(ct).ConfigureAwait(false);
        foreach (var b in bouquets.Take(maxBouquets))
        {
            if (all.Count >= maxChannels) break;
            try
            {
                foreach (var s in await ServicesAsync(b.Ref, ct).ConfigureAwait(false))
                    if (s.Ref.Length > 0 && seen.Add(s.Ref)) { all.Add(s); if (all.Count >= maxChannels) break; }
            }
            catch (Exception ex) { Log.Warn($"Enigma2 bouquet '{b.Name}': {ex.Message}"); }
        }
        return all;
    }

    /// <summary>The direct stream URL for a service reference on this receiver.</summary>
    public string StreamUrl(string serviceRef) => StreamUrl(host, streamPort, serviceRef);

    // ---------- pure parsing (unit-tested) ----------

    public static string StreamUrl(string host, int streamPort, string serviceRef)
        => $"http://{host}:{streamPort}/{serviceRef.Trim()}";

    /// <summary>Reads a display name from /api/about JSON (info.friendlyname, else brand + model).</summary>
    public static string? ParseAbout(string json)
    {
        try
        {
            // "as JsonObject" is null-safe: a non-object root (e.g. an array) yields null instead of throwing.
            var info = (JsonNode.Parse(json) as JsonObject)?["info"] as JsonObject;
            if (info is null) return null;
            string friendly = (string?)info["friendlyname"] ?? "";
            if (friendly.Length > 0) return friendly;
            string brand = (string?)info["brand"] ?? "", model = (string?)info["model"] ?? "";
            return $"{brand} {model}".Trim();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Reads bouquets from /api/bouquets JSON: { "bouquets": [ [ref, name], ... ] }.</summary>
    public static List<Enigma2Bouquet> ParseBouquets(string json)
    {
        var list = new List<Enigma2Bouquet>();
        try
        {
            var arr = (JsonNode.Parse(json) as JsonObject)?["bouquets"] as JsonArray;
            if (arr is null) return list;
            foreach (var pair in arr)
            {
                if (pair is not JsonArray a || a.Count < 2) continue;
                string reff = (string?)a[0] ?? "", name = (string?)a[1] ?? "";
                if (reff.Length > 0) list.Add(new Enigma2Bouquet { Ref = reff, Name = name.Length > 0 ? name : reff });
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return list;
    }

    /// <summary>Reads services from /api/getservices JSON: { "services": [ { servicename, servicereference }, ... ] }.</summary>
    public static List<Enigma2Service> ParseServices(string json, string host, int streamPort)
    {
        var list = new List<Enigma2Service>();
        try
        {
            var arr = (JsonNode.Parse(json) as JsonObject)?["services"] as JsonArray;
            if (arr is null) return list;
            foreach (var node in arr)
            {
                if (node is not JsonObject o) continue;
                string reff = (string?)o["servicereference"] ?? "";
                string name = (string?)o["servicename"] ?? "";
                if (reff.Length == 0) continue;
                // Skip markers / separators (their reference starts with "1:64:" in Enigma2).
                if (reff.StartsWith("1:64:", StringComparison.Ordinal)) continue;
                list.Add(new Enigma2Service { Ref = reff, Name = name.Length > 0 ? name : reff, Url = StreamUrl(host, streamPort, reff) });
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return list;
    }
}
