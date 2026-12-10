using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace Island.Services;

public sealed record MediaStateSnapshot(
    bool IsPlaying,
    bool HasTrack,
    MediaSourceKind SourceKind,
    string SourceLabel,
    string StatusText,
    string Title,
    string Artist,
    long NetEaseSongId,
    BitmapImage? AlbumArt,
    TimeSpan Duration,
    bool HasTimeline);

public sealed class MediaCoordinator : IDisposable
{
    private readonly NetEaseLogReader _netEaseLog = new();
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _boundSession;
    private bool _checking;
    private bool _metadataDirty = true;
    private DateTime _lastMetadataReadUtc = DateTime.MinValue;
    private DateTime _fallbackLastAudibleUtc = DateTime.MinValue;
    private bool _usingNetEaseLog;
    private bool _usingWindowFallback;

    private string _currentTrackKey = "";
    private string _currentTitle = "";
    private string _currentArtist = "";
    private long _currentNetEaseSongId;
    private BitmapImage? _currentAlbumArt;
    private MediaSourceKind _sourceKind = MediaSourceKind.Unknown;
    private string _sourceLabel = "媒体中心";
    private string _statusText = "等待播放器提供媒体信息";
    private bool _isPlaying;
    private bool _hasTimeline;

    private TimeSpan _basePosition = TimeSpan.Zero;
    private DateTime _baseTimestampUtc = DateTime.MinValue;
    private TimeSpan _duration = TimeSpan.Zero;
    private DateTime _optimisticPlayLockUntilUtc = DateTime.MinValue;
    private MediaStateSnapshot? _lastEmittedSnapshot;

    private CancellationTokenSource? _trackAssetCts;
    private List<(TimeSpan Time, string Text)> _lyrics = new();
    private bool _disposed;

    public event Action<MediaStateSnapshot>? StateChanged;
    public event Action<IReadOnlyList<(TimeSpan Time, string Text)>>? LyricsChanged;

    public MediaStateSnapshot CurrentSnapshot => new(
        _isPlaying,
        !string.IsNullOrWhiteSpace(_currentTitle),
        _sourceKind,
        _sourceLabel,
        _statusText,
        _currentTitle,
        _currentArtist,
        _currentNetEaseSongId,
        _currentAlbumArt,
        _duration,
        _hasTimeline);

    public IReadOnlyList<(TimeSpan Time, string Text)> CurrentLyrics => _lyrics;

    public TimeSpan CurrentPosition
    {
        get
        {
            TimeSpan pos = _basePosition;
            if (_isPlaying && _baseTimestampUtc != DateTime.MinValue)
                pos += DateTime.UtcNow - _baseTimestampUtc;
            if (_duration > TimeSpan.Zero && pos > _duration)
                pos = _duration;
            return pos < TimeSpan.Zero ? TimeSpan.Zero : pos;
        }
    }

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => _ = RefreshAsync();
            _manager.SessionsChanged += (_, _) => _ = RefreshAsync();
            await RefreshAsync();
        }
        catch { }
    }

    public async Task RefreshAsync()
    {
        if (_disposed || _checking) return;
        _checking = true;
        try
        {
            // 1. Check Windows SMTC first (supports QQ Music, NetEase with SMTC, Spotify, Browsers, etc.)
            GlobalSystemMediaTransportControlsSession? session = SelectBestSmtcSession(out bool smtcPlaying);

            // 2. If SMTC is playing NetEase OR no SMTC is playing, inspect NetEase cloudmusic.elog for exact SongId & timeline
            bool smtcIsNetEase = session != null && DetectSourceKind(session.SourceAppUserModelId) == MediaSourceKind.NetEase;
            if (!smtcPlaying || smtcIsNetEase)
            {
                var netEase = await Task.Run(_netEaseLog.Read);
                if (netEase != null && (netEase.Playing || (!smtcPlaying && _usingNetEaseLog)))
                {
                    if (!smtcIsNetEase && _boundSession != null) BindSession(null);
                    else if (smtcIsNetEase) BindSession(session);

                    _usingNetEaseLog = true;
                    _usingWindowFallback = false;
                    _basePosition = TimeSpan.FromSeconds(netEase.Position);
                    _baseTimestampUtc = DateTime.UtcNow;
                    _duration = TimeSpan.FromSeconds(netEase.Duration);
                    _hasTimeline = true;
                    bool inOptLock = DateTime.UtcNow < _optimisticPlayLockUntilUtc;
                    if (!inOptLock || netEase.Playing == _isPlaying)
                    {
                        _isPlaying = netEase.Playing;
                        if (inOptLock && netEase.Playing == _isPlaying)
                            _optimisticPlayLockUntilUtc = DateTime.MinValue;
                    }
                    _sourceKind = MediaSourceKind.NetEase;
                    _sourceLabel = "网易云音乐";
                    _statusText = _isPlaying ? "网易云音乐 · 精准进度同步" : "网易云音乐 · 已暂停";

                    string key = $"netease:{netEase.SongId}";
                    if (_currentTrackKey != key)
                    {
                        _currentTrackKey = key;
                        _currentTitle = netEase.Title;
                        _currentArtist = netEase.Artist;
                        _currentNetEaseSongId = netEase.SongId;
                        _currentAlbumArt = null;
                        _ = LoadTrackAssetsAsync(MediaSourceKind.NetEase, netEase.Title, netEase.Artist, netEase.SongId, fetchNetEaseCover: true);
                    }

                    RaiseStateChanged();
                    return;
                }
            }

            _usingNetEaseLog = false;

            // 3. Active SMTC session path (QQ Music, Spotify, Edge, NetEase SMTC, etc.)
            if (session != null && smtcPlaying)
            {
                BindSession(session);
                _usingWindowFallback = false;
                _isPlaying = true;
                _sourceKind = DetectSourceKind(session.SourceAppUserModelId);
                _sourceLabel = FormatSourceLabel(_sourceKind, session.SourceAppUserModelId);
                _statusText = $"{_sourceLabel} · 系统媒体同步";

                if (_metadataDirty || string.IsNullOrWhiteSpace(_currentTitle) || DateTime.UtcNow - _lastMetadataReadUtc > TimeSpan.FromSeconds(15))
                {
                    GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
                    try
                    {
                        props = await session.TryGetMediaPropertiesAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                        _metadataDirty = false;
                        _lastMetadataReadUtc = DateTime.UtcNow;
                    }
                    catch { }

                    if (props != null && !string.IsNullOrWhiteSpace(props.Title))
                    {
                        string title = props.Title.Trim();
                        string artist = (props.Artist ?? "").Trim();
                        string key = $"{_sourceKind}:{title}\u001f{artist}";
                        if (_currentTrackKey != key)
                        {
                            _currentTrackKey = key;
                            _currentTitle = title;
                            _currentArtist = artist;
                            _currentNetEaseSongId = 0;
                            _currentAlbumArt = await DecodeThumbnailAsync(props.Thumbnail);
                            _ = LoadTrackAssetsAsync(_sourceKind, title, artist, 0, fetchNetEaseCover: false);
                        }
                    }
                }

                UpdateSmtcTimeline();
                RaiseStateChanged();
                return;
            }

            // 4. Fallback when SMTC is unavailable/disabled: check QQ Music & NetEase audible windows
            BindSession(session);
            var qqTrack = await Task.Run(QQMusicPlayback.ReadAudibleTrack);
            if (qqTrack.HasValue)
            {
                ApplyWindowFallback(MediaSourceKind.QQMusic, "QQ音乐", qqTrack.Value.Title, qqTrack.Value.Artist);
                return;
            }

            var neTrack = await Task.Run(NetEasePlayback.ReadAudibleTrack);
            if (neTrack.HasValue)
            {
                ApplyWindowFallback(MediaSourceKind.NetEase, "网易云音乐", neTrack.Value.Title, neTrack.Value.Artist);
                return;
            }

            // Hold window fallback briefly across quiet passages between songs (5s grace window)
            if (_usingWindowFallback && DateTime.UtcNow - _fallbackLastAudibleUtc < TimeSpan.FromSeconds(5))
                return;

            _usingWindowFallback = false;
            bool wasPlaying = _isPlaying;
            bool withinLock = DateTime.UtcNow < _optimisticPlayLockUntilUtc;
            if (!withinLock)
                _isPlaying = false;
            _statusText = session == null
                ? "播放网易云音乐或 QQ 音乐后自动上岛"
                : $"{FormatSourceLabel(DetectSourceKind(session.SourceAppUserModelId), session.SourceAppUserModelId)} · 已暂停";

            if (wasPlaying || !string.IsNullOrEmpty(_currentTitle))
                RaiseStateChanged();
        }
        catch { }
        finally
        {
            _checking = false;
        }
    }

    private void ApplyWindowFallback(MediaSourceKind kind, string label, string title, string artist)
    {
        _fallbackLastAudibleUtc = DateTime.UtcNow;
        _usingWindowFallback = true;
        _isPlaying = true;
        _hasTimeline = false;
        _sourceKind = kind;
        _sourceLabel = label;
        _statusText = $"{label} · 窗口实时识别";

        string key = $"win:{kind}:{title}\u001f{artist}";
        if (_currentTrackKey != key)
        {
            _currentTrackKey = key;
            _currentTitle = title;
            _currentArtist = artist;
            _currentNetEaseSongId = 0;
            _currentAlbumArt = null;
            _basePosition = TimeSpan.Zero;
            _baseTimestampUtc = DateTime.UtcNow;
            _duration = TimeSpan.Zero;
            _ = LoadTrackAssetsAsync(kind, title, artist, 0, fetchNetEaseCover: false);
        }

        RaiseStateChanged();
    }

    private async Task LoadTrackAssetsAsync(MediaSourceKind source, string title, string artist, long songId, bool fetchNetEaseCover)
    {
        _trackAssetCts?.Cancel();
        _trackAssetCts?.Dispose();
        var cts = new CancellationTokenSource();
        _trackAssetCts = cts;
        var token = cts.Token;

        _lyrics = new List<(TimeSpan, string)>();
        LyricsChanged?.Invoke(_lyrics);

        Task<BitmapImage?>? coverTask = fetchNetEaseCover && songId > 0
            ? LyricsService.FetchNetEaseCoverAsync(songId, token)
            : null;

        try
        {
            var parsed = await LyricsService.FetchLyricsAsync(source, title, artist, songId, token);
            if (token.IsCancellationRequested) return;
            _lyrics = parsed;
            if (parsed.Count > 0 && _hasTimeline)
                _statusText = $"{_sourceLabel} · 实时歌词";
            LyricsChanged?.Invoke(_lyrics);
            RaiseStateChanged();
        }
        catch (OperationCanceledException) { return; }
        catch { }

        if (coverTask != null)
        {
            try
            {
                var cover = await coverTask;
                if (!token.IsCancellationRequested && cover != null)
                {
                    _currentAlbumArt = cover;
                    RaiseStateChanged();
                }
            }
            catch { }
        }
    }

    public Task TogglePlayPauseAsync()
    {
        // 0ms optimistic UI update so button glyph & rhythm wave react instantaneously
        bool targetPlay = !_isPlaying;
        if (!targetPlay)
            _basePosition = CurrentPosition;
        _isPlaying = targetPlay;
        _baseTimestampUtc = DateTime.UtcNow;
        _optimisticPlayLockUntilUtc = DateTime.UtcNow.AddMilliseconds(1350);
        _statusText = targetPlay ? $"{_sourceLabel} · 播放中" : $"{_sourceLabel} · 已暂停";
        RaiseStateChanged(force: true);

        var session = _boundSession;
        if (session != null && !_usingWindowFallback)
        {
            // Fire single non-blocking WinRT toggle IPC without waiting on redundant GetPlaybackInfo()
            _ = Task.Run(async () =>
            {
                try
                {
                    bool ok = await session.TryTogglePlayPauseAsync();
                    if (!ok)
                    {
                        if (targetPlay) await session.TryPlayAsync();
                        else await session.TryPauseAsync();
                    }
                }
                catch
                {
                    QQMusicPlayback.SendMediaKey(QQMusicPlayback.VK_MEDIA_PLAY_PAUSE);
                }
                await Task.Delay(450);
                _optimisticPlayLockUntilUtc = DateTime.MinValue;
                await RefreshAsync();
            });
            return Task.CompletedTask;
        }

        // NetEase cloudmusic.elog / QQ Music window fallback: send global media key off UI thread + confirm after log flush
        _ = Task.Run(async () =>
        {
            QQMusicPlayback.SendMediaKey(QQMusicPlayback.VK_MEDIA_PLAY_PAUSE);
            await Task.Delay(380);
            await RefreshAsync();
            await Task.Delay(950);
            _optimisticPlayLockUntilUtc = DateTime.MinValue;
            await RefreshAsync();
        });
        return Task.CompletedTask;
    }

    public Task NextTrackAsync()
    {
        var session = _boundSession;
        _ = Task.Run(async () =>
        {
            if (session != null && !_usingWindowFallback)
            {
                try { await session.TrySkipNextAsync(); }
                catch { QQMusicPlayback.SendMediaKey(QQMusicPlayback.VK_MEDIA_NEXT_TRACK); }
            }
            else
            {
                QQMusicPlayback.SendMediaKey(QQMusicPlayback.VK_MEDIA_NEXT_TRACK);
            }
            await Task.Delay(260);
            await RefreshAsync();
            await Task.Delay(650);
            await RefreshAsync();
        });
        return Task.CompletedTask;
    }

    public Task PreviousTrackAsync()
    {
        var session = _boundSession;
        _ = Task.Run(async () =>
        {
            if (session != null && !_usingWindowFallback)
            {
                try { await session.TrySkipPreviousAsync(); }
                catch { QQMusicPlayback.SendMediaKey(QQMusicPlayback.VK_MEDIA_PREV_TRACK); }
            }
            else
            {
                QQMusicPlayback.SendMediaKey(QQMusicPlayback.VK_MEDIA_PREV_TRACK);
            }
            await Task.Delay(260);
            await RefreshAsync();
            await Task.Delay(650);
            await RefreshAsync();
        });
        return Task.CompletedTask;
    }

    public void FocusActivePlayerWindow()
    {
        switch (_sourceKind)
        {
            case MediaSourceKind.NetEase:
                SystemMonitorService.FocusProcessMainWindow("cloudmusic");
                break;
            case MediaSourceKind.QQMusic:
                SystemMonitorService.FocusProcessMainWindow("QQMusic");
                break;
        }
    }

    private GlobalSystemMediaTransportControlsSession? SelectBestSmtcSession(out bool isPlaying)
    {
        isPlaying = false;
        if (_manager == null) return null;

        try
        {
            var current = _manager.GetCurrentSession();
            if (current != null && IsSessionPlaying(current))
            {
                isPlaying = true;
                return current;
            }

            var sessions = _manager.GetSessions();
            // Prefer QQ Music or NetEase if multiple sessions are playing
            var preferred = sessions.FirstOrDefault(s =>
                IsSessionPlaying(s) &&
                DetectSourceKind(s.SourceAppUserModelId) is MediaSourceKind.QQMusic or MediaSourceKind.NetEase);
            if (preferred != null)
            {
                isPlaying = true;
                return preferred;
            }

            var anyPlaying = sessions.FirstOrDefault(IsSessionPlaying);
            if (anyPlaying != null)
            {
                isPlaying = true;
                return anyPlaying;
            }

            return current;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSessionPlaying(GlobalSystemMediaTransportControlsSession session)
    {
        try { return session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
        catch { return false; }
    }

    private void BindSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (Equals(_boundSession, session)) return;
        if (_boundSession != null)
        {
            try
            {
                _boundSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _boundSession.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                _boundSession.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
            }
            catch { }
        }

        _boundSession = session;
        _metadataDirty = true;

        if (session != null)
        {
            try
            {
                session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                session.PlaybackInfoChanged += OnPlaybackInfoChanged;
                session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
            }
            catch { }
        }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        _metadataDirty = true;
        _ = RefreshAsync();
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        => _ = RefreshAsync();

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        => UpdateSmtcTimeline();

    private void UpdateSmtcTimeline()
    {
        if (_usingNetEaseLog || _boundSession == null) return;
        try
        {
            var timeline = _boundSession.GetTimelineProperties();
            _duration = timeline.EndTime;
            _hasTimeline = _duration > TimeSpan.Zero || timeline.Position > TimeSpan.Zero;
            TimeSpan pos = timeline.Position;
            double elapsed = Math.Clamp((DateTimeOffset.Now - timeline.LastUpdatedTime).TotalSeconds, 0, 30);
            if (_isPlaying) pos += TimeSpan.FromSeconds(elapsed);
            _basePosition = pos;
            _baseTimestampUtc = DateTime.UtcNow;
        }
        catch { }
    }

    private static async Task<BitmapImage?> DecodeThumbnailAsync(Windows.Storage.Streams.IRandomAccessStreamReference? thumb)
    {
        if (thumb == null) return null;
        try
        {
            using var stream = await thumb.OpenReadAsync();
            using var ms = new MemoryStream();
            await stream.AsStreamForRead().CopyToAsync(ms);
            ms.Position = 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = ms;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 140;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private static MediaSourceKind DetectSourceKind(string? aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return MediaSourceKind.Other;
        if (aumid.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase) ||
            aumid.Contains("netease", StringComparison.OrdinalIgnoreCase))
            return MediaSourceKind.NetEase;
        if (aumid.Contains("qqmusic", StringComparison.OrdinalIgnoreCase) ||
            aumid.Contains("tencent.qqmusic", StringComparison.OrdinalIgnoreCase))
            return MediaSourceKind.QQMusic;
        return MediaSourceKind.Other;
    }

    private static string FormatSourceLabel(MediaSourceKind kind, string? aumid)
    {
        return kind switch
        {
            MediaSourceKind.NetEase => "网易云音乐",
            MediaSourceKind.QQMusic => "QQ音乐",
            _ => string.IsNullOrWhiteSpace(aumid) ? "系统媒体" : Path.GetFileNameWithoutExtension(aumid)
        };
    }

    private void RaiseStateChanged(bool force = false)
    {
        var snap = CurrentSnapshot;
        if (!force && Equals(_lastEmittedSnapshot, snap)) return;
        _lastEmittedSnapshot = snap;
        StateChanged?.Invoke(snap);
    }

    public void Dispose()
    {
        _disposed = true;
        BindSession(null);
        _trackAssetCts?.Cancel();
        _trackAssetCts?.Dispose();
    }
}
