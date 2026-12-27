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
    private static readonly ConcurrentDictionary<string, (string Text, DateTime CachedAtUtc)> Cache = new();
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(5);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Island/4.4");
        client.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        return client;
    }

    private static string Normalize(string text) => Regex.Replace(text.ToLowerInvariant(), @"[\s\p{P}\p{S}]", "");

    private static bool TryGetCached(string key, out string text)
    {
        if (Cache.TryGetValue(key, out var entry))
        {
            if (entry.Text.Length > 0 || (DateTime.UtcNow - entry.CachedAtUtc) < NegativeCacheTtl)
            {
                text = entry.Text;
                return true;
            }
            Cache.TryRemove(key, out _);
        }
        text = "";
        return false;
    }

    private static void SetCached(string key, string text)
    {
        if (Cache.Count >= 64)
        {
            foreach (var old in Cache.OrderBy(kv => kv.Value.CachedAtUtc).Take(24).Select(kv => kv.Key).ToList())
                Cache.TryRemove(old, out _);
        }
        Cache[key] = (text, DateTime.UtcNow);
    }

    public static async Task<string> FetchAsync(string title, string artist, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        string key = title + "\u001f" + artist;
        if (TryGetCached(key, out var cached)) return cached;

        string query = Uri.EscapeDataString(title + " " + artist);
        using var search = JsonDocument.Parse(await Client.GetStringAsync($"https://music.163.com/api/search/get/web?s={query}&type=1&limit=12", token));
        if (!search.RootElement.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("songs", out var songs) ||
            songs.ValueKind != JsonValueKind.Array)
        {
            SetCached(key, "");
            return "";
        }

        string normTitle = Normalize(title);
        string normArtist = Normalize(artist);
        long bestId = -1;
        int bestScore = -1;
        foreach (var song in songs.EnumerateArray())
        {
            if (!song.TryGetProperty("name", out var nameEl)) continue;
            string name = nameEl.GetString() ?? "";
            if (Normalize(name) != normTitle) continue;

            if (!song.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out long songId)) continue;

            bool artistMatch = string.IsNullOrWhiteSpace(normArtist);
            if (!artistMatch)
            {
                JsonElement artistsEl = default;
                bool hasArtists = (song.TryGetProperty("artists", out artistsEl) || song.TryGetProperty("ar", out artistsEl)) &&
                                  artistsEl.ValueKind == JsonValueKind.Array;
                if (hasArtists)
                {
                    artistMatch = artistsEl.EnumerateArray().Any(x =>
                    {
                        string aName = x.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                        string na = Normalize(aName);
                        return na.Length > 0 && normArtist.Contains(na, StringComparison.Ordinal);
                    });
                }
            }

            int score = artistMatch ? 100 : 0;
            if (score > bestScore) { bestId = songId; bestScore = score; }
        }

        if (bestId < 0 || bestScore < 100)
        {
            SetCached(key, "");
            return "";
        }

        string text = await FetchByIdAsync(bestId, token);
        SetCached(key, text);
        return text;
    }

    public static async Task<string> FetchByIdAsync(long songId, CancellationToken token)
    {
        string key = "id:" + songId;
        if (TryGetCached(key, out var cached)) return cached;

        using var lyric = JsonDocument.Parse(await Client.GetStringAsync($"https://music.163.com/api/song/lyric?id={songId}&lv=1&kv=1&tv=-1", token));
        string text = lyric.RootElement.TryGetProperty("lrc", out var lrc) &&
                      lrc.ValueKind == JsonValueKind.Object &&
                      lrc.TryGetProperty("lyric", out var value) &&
                      value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
        SetCached(key, text);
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
