using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Island;

internal static class NetEaseLyrics
{
    private static readonly HttpClient Client = CreateClient();
    private static readonly ConcurrentDictionary<string, string> Cache = new();
    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Island/1.0");
        client.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        return client;
    }
    private static string Normalize(string text) => Regex.Replace(text.ToLowerInvariant(), @"[\s\p{P}\p{S}]", "");
    public static async Task<string> FetchAsync(string title, string artist, CancellationToken token)
    {
        string key = title + "\u001f" + artist;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        string query = Uri.EscapeDataString(title + " " + artist);
        using var search = JsonDocument.Parse(await Client.GetStringAsync($"https://music.163.com/api/search/get/web?s={query}&type=1&limit=12", token));
        if (!search.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("songs", out var songs)) return "";
        long bestId = -1;
        int bestScore = -1;
        foreach (var song in songs.EnumerateArray())
        {
            string name = song.GetProperty("name").GetString() ?? "";
            if (Normalize(name) != Normalize(title)) continue;
            var artists = song.TryGetProperty("artists", out var a) ? a : song.GetProperty("ar");
            bool artistMatch = string.IsNullOrWhiteSpace(artist) || artists.EnumerateArray().Any(x => Normalize(artist).Contains(Normalize(x.GetProperty("name").GetString() ?? ""), StringComparison.Ordinal));
            int score = artistMatch ? 100 : 0;
            if (score > bestScore) { bestId = song.GetProperty("id").GetInt64(); bestScore = score; }
        }
        // Do not silently attach another artist's recording to the current playback.
        if (bestId < 0 || bestScore < 100) return "";
        string text = await FetchByIdAsync(bestId, token);
        if (text.Length > 0) { if (Cache.Count >= 32) Cache.Clear(); Cache[key] = text; }
        return text;
    }
    public static async Task<string> FetchByIdAsync(long songId, CancellationToken token)
    {
        string key = "id:" + songId;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        using var lyric = JsonDocument.Parse(await Client.GetStringAsync($"https://music.163.com/api/song/lyric?id={songId}&lv=1&kv=1&tv=-1", token));
        string text = lyric.RootElement.TryGetProperty("lrc", out var lrc) && lrc.TryGetProperty("lyric", out var value) ? value.GetString() ?? "" : "";
        if (text.Length > 0) { if (Cache.Count >= 32) Cache.Clear(); Cache[key] = text; }
        return text;
    }
    public static List<(TimeSpan Time, string Text)> Parse(string? text)
    {
        var output = new List<(TimeSpan Time, string Text)>();
        int offset = 0;
        var offsetMatch = Regex.Match(text ?? "", @"\[offset:([+-]?\d+)\]", RegexOptions.IgnoreCase);
        if (offsetMatch.Success) int.TryParse(offsetMatch.Groups[1].Value, out offset);
        foreach (string line in (text ?? "").Split('\n'))
        {
            var stamps = Regex.Matches(line, @"\[(\d+):(\d{2})(?:[.:](\d{1,3}))?\]");
            if (stamps.Count == 0) continue;
            string content = line[(stamps[^1].Index + stamps[^1].Length)..].Trim();
            if (content.Length == 0) continue;
            foreach (Match stamp in stamps)
            {
                double seconds = double.Parse(stamp.Groups[1].Value, CultureInfo.InvariantCulture) * 60 + double.Parse(stamp.Groups[2].Value, CultureInfo.InvariantCulture);
                if (stamp.Groups[3].Success) seconds += double.Parse("0." + stamp.Groups[3].Value, CultureInfo.InvariantCulture);
                output.Add((TimeSpan.FromMilliseconds(Math.Max(0, seconds * 1000 + offset)), content));
            }
        }
        return output.OrderBy(x => x.Time).ToList();
    }
}
