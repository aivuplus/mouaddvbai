using System.Globalization;
using System.Text.Json.Nodes;

namespace NOVA.Core;

/// <summary>
/// Weather from MET Norway (api.met.no, Locationforecast 2.0 "compact") and city search from OpenStreetMap
/// Nominatim. This class only reads their answers; WeatherService in the app does the requests and the cache.
/// </summary>
public static class Weather
{
    /// <summary>MET Norway asks for at most four decimals (better caching on their side).</summary>
    public static string Coord(double v) => Math.Round(v, 4).ToString("0.####", CultureInfo.InvariantCulture);

    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? d : null;
    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";
    private static JsonNode? At(JsonNode? n, string k) => (n as JsonObject)?[k];

    private sealed record Step(DateTimeOffset Time, double? Temp, string Symbol, double? Precip, bool Hourly, double? Wind, double? WindDir, double? Humidity);

    /// <summary>
    /// The forecast for the page: now (the step closest to the current time), the next 12 hours, and up to
    /// 7 days in the given time zone (lowest and highest temperature, the midday symbol, total precipitation).
    /// Values that MET does not send stay null; nothing is invented.
    /// </summary>
    public static JsonObject ParseForecast(JsonNode? root, TimeZoneInfo zone, DateTimeOffset now)
    {
        var steps = new List<Step>();
        if (At(At(root, "properties"), "timeseries") is JsonArray ts)
        {
            foreach (var e in ts)
            {
                if (!DateTimeOffset.TryParse(Str(At(e, "time")), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) continue;
                var data = At(e, "data");
                var inst = At(At(data, "instant"), "details");
                var h1 = At(data, "next_1_hours");
                var h6 = At(data, "next_6_hours");
                var h12 = At(data, "next_12_hours");
                string sym = Str(At(At(h1, "summary"), "symbol_code"));
                if (sym.Length == 0) sym = Str(At(At(h6, "summary"), "symbol_code"));
                if (sym.Length == 0) sym = Str(At(At(h12, "summary"), "symbol_code"));
                bool hourly = h1 is not null;
                double? precip = hourly ? Num(At(At(h1, "details"), "precipitation_amount")) : Num(At(At(h6, "details"), "precipitation_amount"));
                steps.Add(new Step(time, Num(At(inst, "air_temperature")), sym, precip, hourly, Num(At(inst, "wind_speed")),
                    Num(At(inst, "wind_from_direction")), Num(At(inst, "relative_humidity"))));
            }
        }
        steps.Sort((a, b) => a.Time.CompareTo(b.Time));
        var res = new JsonObject();
        if (steps.Count == 0) return res;

        var cur = steps.MinBy(s => Math.Abs((s.Time - now).TotalMinutes))!;
        res["now"] = new JsonObject
        {
            ["time"] = cur.Time.ToUnixTimeSeconds(), ["temp"] = cur.Temp, ["symbol"] = cur.Symbol, ["wind"] = cur.Wind,
            ["windDir"] = cur.WindDir, ["humidity"] = cur.Humidity, ["precip"] = cur.Precip,
        };
        var hours = new JsonArray();
        foreach (var s in steps.Where(s => s.Hourly && s.Time > cur.Time).Take(12))
            hours.Add(new JsonObject { ["time"] = s.Time.ToUnixTimeSeconds(), ["temp"] = s.Temp, ["symbol"] = s.Symbol, ["precip"] = s.Precip });
        res["hours"] = hours;

        var days = new JsonArray();
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        foreach (var g in steps.GroupBy(s => TimeZoneInfo.ConvertTime(s.Time, zone).Date).Where(g => g.Key >= today).OrderBy(g => g.Key).Take(7))
        {
            var temps = g.Where(s => s.Temp.HasValue).Select(s => s.Temp!.Value).ToList();
            if (temps.Count == 0) continue;
            // the symbol of the step closest to 12:00 local time that has one
            var mid = g.Where(s => s.Symbol.Length > 0).OrderBy(s => Math.Abs(TimeZoneInfo.ConvertTime(s.Time, zone).TimeOfDay.TotalHours - 12)).FirstOrDefault();
            var withRain = g.Where(s => s.Precip.HasValue).ToList();
            days.Add(new JsonObject
            {
                ["date"] = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["min"] = Math.Round(temps.Min(), 1), ["max"] = Math.Round(temps.Max(), 1),
                ["symbol"] = mid?.Symbol ?? "",
                ["precip"] = withRain.Count > 0 ? Math.Round(withRain.Sum(s => s.Precip!.Value), 1) : (double?)null,
            });
        }
        res["days"] = days;
        return res;
    }

    /// <summary>Nominatim search answer (jsonv2): places with a short name, a longer label and the coordinates.</summary>
    public static JsonArray ParsePlaces(JsonNode? root)
    {
        var list = new JsonArray();
        if (root is not JsonArray a) return list;
        foreach (var p in a)
        {
            if (!double.TryParse(Str(At(p, "lat")), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
                !double.TryParse(Str(At(p, "lon")), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
            string label = Str(At(p, "display_name"));
            string name = Str(At(p, "name"));
            if (name.Length == 0) name = label.Split(',')[0].Trim();
            if (name.Length == 0) continue;
            list.Add(new JsonObject { ["name"] = name, ["label"] = label, ["lat"] = Math.Round(lat, 4), ["lon"] = Math.Round(lon, 4) });
        }
        return list;
    }
}
