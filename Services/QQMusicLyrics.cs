using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

public static class QQMusicLyrics
{
    private static readonly ConcurrentDictionary<string, string> Cache = new();
    private static readonly Regex NormRegex = new(@"[\s\p{P}\p{S}]", RegexOptions.Compiled);

    private static string Normalize(string text) => NormRegex.Replace(text.ToLowerInvariant(), "");

    public static async Task<string> FetchAsync(string title, string artist, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        string key = title + "\u001f" + artist;
        if (Cache.TryGetValue(key, out var cached)) return cached;

        try
        {
            string songMid = await SearchSongMidAsync(title, artist, token);
            if (string.IsNullOrEmpty(songMid)) return "";

            string lrc = await FetchByMidAsync(songMid, token);
            if (!string.IsNullOrWhiteSpace(lrc))
            {
                if (Cache.Count >= 48) Cache.Clear();
                Cache[key] = lrc;
            }
            return lrc;
        }
        catch (OperationCanceledException) { throw; }
        catch { return ""; }
    }

    private static async Task<string> SearchSongMidAsync(string title, string artist, CancellationToken token)
    {
        string rawQuery = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";
        string normTitle = Normalize(title);
        string normArtist = Normalize(artist);

        // Primary: QQ Music Desktop musicu.fcg search API
        try
        {
            var payload = new
            {
                comm = new { ct = "19", cv = "1859", uin = "0" },
                req = new
                {
                    method = "DoSearchForQQMusicDesktop",
                    module = "music.search.SearchCgiService",
                    param = new { grp = 1, num_per_page = 8, page_num = 1, query = rawQuery, search_type = 0 }
                }
            };
            using var postReq = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            postReq.Headers.Referrer = new Uri("https://y.qq.com/");
            using var postResp = await App.SharedHttp.SendAsync(postReq, token);
            if (postResp.IsSuccessStatusCode)
            {
                string json = await postResp.Content.ReadAsStringAsync(token);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("req", out var reqEl) &&
                    reqEl.TryGetProperty("data", out var dEl) &&
                    dEl.TryGetProperty("body", out var bodyEl) &&
                    bodyEl.TryGetProperty("song", out var sEl) &&
                    sEl.TryGetProperty("list", out var listEl))
                {
                    string mid = PickBestMid(listEl, normTitle, normArtist, isNewSchema: true);
                    if (!string.IsNullOrEmpty(mid)) return mid;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // Fallback: legacy client_search_cp endpoint
        string query = Uri.EscapeDataString(rawQuery);
        string url = $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?p=1&n=8&w={query}&format=json";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri("https://y.qq.com/");
        using var resp = await App.SharedHttp.SendAsync(req, token);
        if (!resp.IsSuccessStatusCode) return "";

        string legacyJson = await resp.Content.ReadAsStringAsync(token);
        using var legacyDoc = JsonDocument.Parse(legacyJson);
        if (!legacyDoc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("song", out var songObj) ||
            !songObj.TryGetProperty("list", out var list))
        {
            return "";
        }

        return PickBestMid(list, normTitle, normArtist, isNewSchema: false);
    }

    private static string PickBestMid(JsonElement list, string normTitle, string normArtist, bool isNewSchema)
    {
        string bestMid = "";
        int bestScore = -1;

        foreach (var item in list.EnumerateArray())
        {
            string name = isNewSchema
                ? (item.TryGetProperty("name", out var n1) ? n1.GetString() ?? "" : (item.TryGetProperty("title", out var t1) ? t1.GetString() ?? "" : ""))
                : (item.TryGetProperty("songname", out var sn) ? sn.GetString() ?? "" : "");
            string mid = isNewSchema
                ? (item.TryGetProperty("mid", out var m1) ? m1.GetString() ?? "" : "")
                : (item.TryGetProperty("songmid", out var sm) ? sm.GetString() ?? "" : "");
            if (string.IsNullOrEmpty(mid)) continue;

            string normName = Normalize(name);
            int score = 0;
            if (normName == normTitle) score += 60;
            else if (normName.Contains(normTitle, StringComparison.Ordinal) || normTitle.Contains(normName, StringComparison.Ordinal)) score += 30;
            else continue;

            bool artistMatch = string.IsNullOrWhiteSpace(normArtist);
            if (!artistMatch && item.TryGetProperty("singer", out var singers))
            {
                artistMatch = singers.EnumerateArray().Any(s =>
                {
                    string sName = Normalize(s.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");
                    return sName.Length > 0 && (normArtist.Contains(sName, StringComparison.Ordinal) || sName.Contains(normArtist, StringComparison.Ordinal));
                });
            }
            if (artistMatch) score += 40;

            if (score > bestScore)
            {
                bestScore = score;
                bestMid = mid;
            }
        }

        return bestScore >= 70 ? bestMid : "";
    }

    private static async Task<string> FetchByMidAsync(string songMid, CancellationToken token)
    {
        string url = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={Uri.EscapeDataString(songMid)}&format=json&nobase64=0";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri("https://y.qq.com/");
        using var resp = await App.SharedHttp.SendAsync(req, token);
        if (!resp.IsSuccessStatusCode) return "";

        string json = await resp.Content.ReadAsStringAsync(token);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("lyric", out var lyricEl)) return "";

        string raw = lyricEl.GetString() ?? "";
        if (string.IsNullOrWhiteSpace(raw)) return "";

        try
        {
            byte[] bytes = Convert.FromBase64String(raw);
            string decoded = Encoding.UTF8.GetString(bytes);
            return WebUtility.HtmlDecode(decoded);
        }
        catch
        {
            return WebUtility.HtmlDecode(raw);
        }
    }
}
