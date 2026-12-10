using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace Island.Services;

public enum MediaSourceKind
{
    Unknown,
    NetEase,
    QQMusic,
    Other
}

public static class LyricsService
{
    private static readonly ConcurrentDictionary<long, BitmapImage?> NetEaseCoverCache = new();

    public static async Task<List<(TimeSpan Time, string Text)>> FetchLyricsAsync(
        MediaSourceKind source,
        string title,
        string artist,
        long netEaseSongId,
        CancellationToken token)
    {
        string raw = "";

        if (source == MediaSourceKind.NetEase && netEaseSongId > 0)
        {
            try { raw = await NetEaseLyrics.FetchByIdAsync(netEaseSongId, token); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            if (source == MediaSourceKind.QQMusic)
            {
                try { raw = await QQMusicLyrics.FetchAsync(title, artist, token); }
                catch (OperationCanceledException) { throw; }
                catch { }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    try { raw = await NetEaseLyrics.FetchAsync(title, artist, token); }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }
            else
            {
                try { raw = await NetEaseLyrics.FetchAsync(title, artist, token); }
                catch (OperationCanceledException) { throw; }
                catch { }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    try { raw = await QQMusicLyrics.FetchAsync(title, artist, token); }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }
        }

        return NetEaseLyrics.Parse(raw);
    }

    /// <summary>
    /// Fetches and caches NetEase album cover when playing via cloudmusic.elog without SMTC thumbnail.
    /// </summary>
    public static async Task<BitmapImage?> FetchNetEaseCoverAsync(long songId, CancellationToken token)
    {
        if (songId <= 0) return null;
        if (NetEaseCoverCache.TryGetValue(songId, out var cached)) return cached;

        try
        {
            string url = $"https://music.163.com/api/song/detail/?id={songId}&ids=[{songId}]";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://music.163.com/");
            using var resp = await App.SharedHttp.SendAsync(req, token);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("songs", out var songs) || songs.GetArrayLength() == 0)
                return null;

            if (!songs[0].TryGetProperty("album", out var album) || !album.TryGetProperty("picUrl", out var picUrlEl))
                return null;

            string? picUrl = picUrlEl.GetString();
            if (string.IsNullOrWhiteSpace(picUrl)) return null;

            byte[] imgBytes = await App.SharedHttp.GetByteArrayAsync(picUrl + "?param=140y140", token);
            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(imgBytes))
            {
                bmp.BeginInit();
                bmp.StreamSource = ms;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 140;
                bmp.EndInit();
                bmp.Freeze();
            }

            if (NetEaseCoverCache.Count >= 32) NetEaseCoverCache.Clear();
            NetEaseCoverCache[songId] = bmp;
            return bmp;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    public static List<(TimeSpan Time, string Text)> ParseLrc(string? text) => NetEaseLyrics.Parse(text);

    public static int FindActiveLyricIndex(IReadOnlyList<(TimeSpan Time, string Text)> lyrics, TimeSpan position)
    {
        if (lyrics.Count == 0) return -1;
        int left = 0, right = lyrics.Count - 1, index = -1;
        while (left <= right)
        {
            int mid = left + (right - left) / 2;
            if (lyrics[mid].Time <= position)
            {
                index = mid;
                left = mid + 1;
            }
            else
            {
                right = mid - 1;
            }
        }
        return index;
    }
}
