using System.Text.Json.Nodes;
using NOVA.Core;
using Xunit;

namespace NOVA.Tests;

/// <summary>IPTV reading with invented lists and answers (no real subscription, no real server).</summary>
public class IptvTests
{
    [Fact]
    public void M3u_live_movies_series_and_groups()
    {
        const string text = "﻿#EXTM3U\r\n" +
            "#EXTINF:-1 tvg-id=\"news.test\" tvg-logo=\"https://img.example.invalid/n.png\" group-title=\"أخبار\",قناة الاختبار\r\nhttp://tv.example.invalid:8080/u/p/101\r\n" +
            "#EXTINF:-1 group-title=\"Films\",Test Movie (2020)\nhttp://tv.example.invalid:8080/movie/u/p/5001.mkv\n" +
            "#EXTINF:-1 group-title=\"Shows\",Test Show S01E01\nhttp://tv.example.invalid:8080/series/u/p/7001.mp4\n" +
            "#EXTINF:-1 tvg-logo=\"javascript:x\" group-title=\"أخبار\",Second\nhttp://tv.example.invalid:8080/u/p/102\n" +
            "ftp://bad.example.invalid/x\n";
        var (cat, urls) = Iptv.ParseM3u(text);
        Assert.Equal(2, cat.Live.Items.Count);
        Assert.Single(cat.Movies.Items);
        Assert.Single(cat.Series.Items);
        Assert.Equal("قناة الاختبار", cat.Live.Items[0].Name);
        Assert.Equal("أخبار", cat.Live.Cats[0].Name);
        Assert.Single(cat.Live.Cats);                                   // same group once
        Assert.Equal("", cat.Live.Items[1].Logo);                       // unsafe logo dropped
        Assert.Equal("mkv", cat.Movies.Items[0].Ext);
        Assert.Equal(4, urls.Count);
        Assert.Equal("http://tv.example.invalid:8080/movie/u/p/5001.mkv", urls[int.Parse(cat.Movies.Items[0].Id)]);
    }

    [Fact]
    public void Xtream_host_api_and_stream_addresses()
    {
        var host = Iptv.NormalizeHost("tv.example.invalid:8080/");
        Assert.Equal("http://tv.example.invalid:8080", host);
        Assert.Equal("http://tv.example.invalid:8080/player_api.php?username=a%20b&password=p%26q&action=get_live_streams",
            Iptv.ApiUrl(host, "a b", "p&q", "get_live_streams"));
        Assert.Equal("http://tv.example.invalid:8080/live/u/p/101.ts", Iptv.StreamUrl(host, "u", "p", "live", "101", ""));
        Assert.Equal("http://tv.example.invalid:8080/movie/u/p/5001.mkv", Iptv.StreamUrl(host, "u", "p", "movies", "5001", "mkv"));
        Assert.Equal("http://tv.example.invalid:8080/series/u/p/7001.mp4", Iptv.StreamUrl(host, "u", "p", "series", "7001", "../x"));
        Assert.Throws<ArgumentException>(() => Iptv.NormalizeHost("ftp://x"));
    }

    [Fact]
    public void Xtream_answers_are_read()
    {
        var cat = new IptvCatalog();
        Iptv.ApplyUserInfo(cat, JsonNode.Parse("{\"user_info\":{\"status\":\"Active\",\"exp_date\":\"1000\",\"max_connections\":\"2\"}}"));
        Assert.Equal("expired", cat.Status);                              // end date in the past
        Assert.Equal(2, cat.MaxConnections);
        var cats = Iptv.ParseCategories(JsonNode.Parse("[{\"category_id\":\"3\",\"category_name\":\"Sport\"},{\"category_name\":\"no id\"}]"));
        Assert.Single(cats);
        var live = Iptv.ParseStreams(JsonNode.Parse("[{\"num\":1,\"name\":\"Ch\",\"stream_id\":101,\"stream_icon\":\"https://i.example.invalid/c.png\",\"category_id\":\"3\"}]"), "live");
        Assert.Equal("101", live[0].Id);
        Assert.Equal(1, live[0].Num);
        var series = Iptv.ParseStreams(JsonNode.Parse("[{\"series_id\":\"9\",\"name\":\"Show\",\"cover\":\"https://i.example.invalid/s.jpg\",\"releaseDate\":\"2021-05-01\",\"category_id\":\"4\"}]"), "series");
        Assert.Equal("9", series[0].Id);
        Assert.Equal("2021", series[0].Year);
        var info = Iptv.ParseSeriesInfo(JsonNode.Parse("{\"info\":{\"name\":\"Show\",\"plot\":\"P\"},\"episodes\":{\"2\":[{\"id\":\"22\",\"episode_num\":1,\"title\":\"E1\",\"container_extension\":\"mkv\"}],\"1\":[{\"id\":\"11\",\"episode_num\":1,\"title\":\"E1\",\"container_extension\":\"mp4\"}]}}"));
        var seasons = (JsonArray)info["seasons"]!;
        Assert.Equal("1", (string)seasons[0]!["season"]!);              // seasons in order
        Assert.Equal("11", (string)seasons[0]!["episodes"]![0]!["id"]!);
        // some panels send [] instead of an object; that must not break the screen
        var odd = Iptv.ParseSeriesInfo(JsonNode.Parse("{\"info\":[],\"episodes\":{\"1\":[{\"id\":\"5\",\"info\":[]}]}}"));
        Assert.Equal("5", (string)odd["seasons"]![0]!["episodes"]![0]!["id"]!);
        Assert.Empty(Iptv.ParseStreams(JsonNode.Parse("{\"user_info\":{}}"), "live"));
        Iptv.ApplyUserInfo(new IptvCatalog(), JsonNode.Parse("[]"));
    }

    [Fact]
    public void Addresses_in_logs_carry_no_user_or_password()
    {
        var r = Iptv.Redact("http://tv.example.invalid:8080/live/myuser/mypass/101.ts");
        Assert.DoesNotContain("myuser", r);
        Assert.DoesNotContain("mypass", r);
        Assert.DoesNotContain("secret", Iptv.Redact("http://h.example.invalid/get.php?username=a&password=secret"));
    }
}
