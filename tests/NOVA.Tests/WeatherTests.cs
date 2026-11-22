using System.Globalization;
using System.Text.Json.Nodes;
using NOVA.Core;
using Xunit;

namespace NOVA.Tests;

/// <summary>MET Norway and Nominatim answers, invented for the test (same shape as the real ones).</summary>
public class WeatherTests
{
    private static string Step(string time, double temp, string sym1, double rain1, bool hourly = true)
    {
        var data = new JsonObject { ["instant"] = new JsonObject { ["details"] = new JsonObject { ["air_temperature"] = temp } } };
        if (hourly)
        {
            var d = (JsonObject)data["instant"]!["details"]!;
            d["wind_speed"] = 3.4; d["relative_humidity"] = 61.2; d["wind_from_direction"] = 200;
            data["next_1_hours"] = new JsonObject { ["summary"] = new JsonObject { ["symbol_code"] = sym1 }, ["details"] = new JsonObject { ["precipitation_amount"] = rain1 } };
            // the 6-hour amount overlaps the hourly ones and must not be added on top of them
            data["next_6_hours"] = new JsonObject { ["summary"] = new JsonObject { ["symbol_code"] = sym1 }, ["details"] = new JsonObject { ["precipitation_amount"] = 9 } };
        }
        else data["next_6_hours"] = new JsonObject { ["summary"] = new JsonObject { ["symbol_code"] = sym1 }, ["details"] = new JsonObject { ["precipitation_amount"] = rain1 } };
        return new JsonObject { ["time"] = time, ["data"] = data }.ToJsonString();
    }

    [Fact]
    public void Forecast_now_hours_and_days()
    {
        var json = "{\"properties\":{\"timeseries\":[" + string.Join(",",
            Step("2026-11-12T10:00:00Z", 14.0, "partlycloudy_day", 0),
            Step("2026-11-12T11:00:00Z", 16.5, "clearsky_day", 0),
            Step("2026-11-12T12:00:00Z", 18.2, "clearsky_day", 0.2),
            Step("2026-11-12T22:00:00Z", 9.1, "rain", 1.4),
            Step("2026-11-13T06:00:00Z", 7.0, "lightrain", 2.0, hourly: false),
            Step("2026-11-13T12:00:00Z", 12.0, "cloudy", 0.5, hourly: false)) + "]}}";
        var f = Weather.ParseForecast(JsonNode.Parse(json), TimeZoneInfo.Utc, DateTimeOffset.Parse("2026-11-12T11:10:00Z", CultureInfo.InvariantCulture));
        Assert.Equal(16.5, (double)f["now"]!["temp"]!);
        Assert.Equal("clearsky_day", (string)f["now"]!["symbol"]!);
        Assert.Equal(61.2, (double)f["now"]!["humidity"]!);
        var hours = (JsonArray)f["hours"]!;
        Assert.Equal(2, hours.Count);                                   // only hourly steps after now
        var days = (JsonArray)f["days"]!;
        Assert.Equal(2, days.Count);
        Assert.Equal("2026-11-12", (string)days[0]!["date"]!);
        Assert.Equal(9.1, (double)days[0]!["min"]!);
        Assert.Equal(18.2, (double)days[0]!["max"]!);
        Assert.Equal("clearsky_day", (string)days[0]!["symbol"]!);       // the step closest to noon
        Assert.Equal(1.6, (double)days[0]!["precip"]!);                  // hourly amounts, not the 6-hour ones
        Assert.Equal(2.5, (double)days[1]!["precip"]!);                  // 6-hour amounts where no hourly step
        Assert.Equal("cloudy", (string)days[1]!["symbol"]!);
    }

    [Fact]
    public void Empty_or_strange_answers_give_nothing_invented()
    {
        Assert.Empty(Weather.ParseForecast(JsonNode.Parse("{}"), TimeZoneInfo.Utc, DateTimeOffset.UtcNow));
        Assert.Empty(Weather.ParseForecast(JsonNode.Parse("[]"), TimeZoneInfo.Utc, DateTimeOffset.UtcNow));
        var f = Weather.ParseForecast(JsonNode.Parse("{\"properties\":{\"timeseries\":[{\"time\":\"2026-11-12T10:00:00Z\",\"data\":{\"instant\":{\"details\":{}}}}]}}"), TimeZoneInfo.Utc, DateTimeOffset.Parse("2026-11-12T10:00:00Z", CultureInfo.InvariantCulture));
        Assert.Null(f["now"]!["temp"]);
        Assert.Empty((JsonArray)f["days"]!);
    }

    [Fact]
    public void Coordinates_have_four_decimals_and_places_are_read()
    {
        Assert.Equal("33.5731", Weather.Coord(33.573109));
        Assert.Equal("-7.5898", Weather.Coord(-7.58984));
        var p = Weather.ParsePlaces(JsonNode.Parse("[{\"lat\":\"33.5950627\",\"lon\":\"-7.6187768\",\"name\":\"الدار البيضاء\",\"display_name\":\"الدار البيضاء، المغرب\"},{\"lat\":\"x\",\"lon\":\"1\",\"name\":\"bad\"}]"));
        Assert.Single(p);
        Assert.Equal("الدار البيضاء", (string)p[0]!["name"]!);
        Assert.Equal(33.5951, (double)p[0]!["lat"]!);
    }
}
