using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Island.Services;
using NAudio.Wave;

namespace Island;

public partial class MainWindow
{
    // ==================== 2. 音乐面板（网易云 + QQ 音乐 + Apple Music 玻璃歌词） ====================
    private Brush CreateMusicAmbientBrush(Color glow) => Freeze(new RadialGradientBrush
    {
        GradientOrigin = new Point(0.16, 0.28),
        Center = new Point(0.16, 0.28),
        RadiusX = 0.90,
        RadiusY = 1.15,
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(68, glow.R, glow.G, glow.B), 0.0),
            new GradientStop(Color.FromArgb(22, glow.R, glow.G, glow.B), 0.48),
            new GradientStop(Color.FromArgb(14, 255, 255, 255), 1.0)
        }
    });

    private UIElement CreateMusicCoverContent()
    {
        if (_mediaState.AlbumArt != null)
        {
            var img = new Image { Source = _mediaState.AlbumArt, Width = 74, Height = 74, Stretch = Stretch.UniformToFill };
            img.Clip = new RectangleGeometry(new Rect(0, 0, 74, 74), 13, 13);
            return img;
        }
        return new TextBlock
        {
            Text = "\uEC4F",
            FontFamily = IconFontFamily,
            FontSize = 26,
            Foreground = BrushTextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private void UpdateMusicPanelInPlace()
    {
        if (_musicTitleText == null || _musicArtistText == null || _musicCoverBorder == null || _musicTrackCard == null)
        {
            LoadMusicPanel();
            return;
        }

        _musicTitleText.Text = _mediaState.Title;
        _musicArtistText.Text = string.IsNullOrWhiteSpace(_mediaState.Artist)
            ? _mediaState.SourceLabel
            : $"{_mediaState.Artist} · {_mediaState.SourceLabel}";
        _musicCoverBorder.Child = CreateMusicCoverContent();
        _musicTrackCard.Background = CreateMusicAmbientBrush(_currentAlbumAccent);
        if (_musicProgressBar != null)
            _musicProgressBar.Foreground = _mediaState.SourceKind == MediaSourceKind.QQMusic ? BrushWeChat : BrushTextPrimary;
        if (_musicTimeText != null)
            _musicTimeText.Text = _mediaState.Duration > TimeSpan.Zero ? $"{_media.CurrentPosition:mm\\:ss}" : "实时同步";
        if (_musicTotalTimeText != null)
            _musicTotalTimeText.Text = _mediaState.Duration > TimeSpan.Zero ? $"{_mediaState.Duration:mm\\:ss}" : "";
    }

    private void RebuildMusicLyricsOnly()
    {
        if (_lyricStack == null) return;
        _lyricStack.Children.Clear();
        var lyrics = _media.CurrentLyrics;
        if (lyrics.Count == 0)
        {
            _lyricStack.Children.Add(new TextBlock
            {
                Text = "暂无匹配歌词",
                Foreground = BrushTextSecondary,
                FontSize = 13,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 26, 0, 0)
            });
        }
        else
        {
            foreach (var ly in lyrics)
            {
                _lyricStack.Children.Add(new TextBlock
                {
                    Text = ly.Text,
                    Foreground = BrushTextSecondary,
                    FontSize = 13.5,
                    Opacity = 0.40,
                    Margin = new Thickness(6, 6, 6, 6),
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(0.96, 0.96)
                });
            }
        }
        _currentLyricIndex = -1;
        UpdateLyricAndWave();
    }

    private void LoadMusicPanel()
    {
        PanelContent.Children.Clear();
        _musicProgressBar = null;
        _musicTimeText = null;
        _musicTotalTimeText = null;
        _musicPlayGlyph = null;
        _musicTitleText = null;
        _musicArtistText = null;
        _musicCoverBorder = null;
        _musicTrackCard = null;
        _lyricStack = null;
        _lyricScroll = null;

        if (!_mediaState.HasTrack)
        {
            var emptyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(12, 24, 12, 18) };
            emptyStack.Children.Add(new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(14),
                Background = QuietChipBgBrush,
                BorderBrush = BrushCardBorder,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 12),
                Child = new TextBlock { Text = "\uEC4F", FontFamily = IconFontFamily, FontSize = 20, Foreground = BrushTextSecondary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
            emptyStack.Children.Add(new TextBlock { Text = "当前未播放音乐", Foreground = BrushTextPrimary, FontSize = 15.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 5) });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "播放网易云音乐或 QQ 音乐时自动上岛显示封面与逐句歌词",
                Foreground = BrushTextSecondary,
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            PanelContent.Children.Add(emptyStack);
            return;
        }

        // Hero Track Card (74px Album Art + Clean 2-Line Typography + Split Time Progress)
        var trackGrid = new Grid();
        trackGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        trackGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _musicCoverBorder = new Border
        {
            Width = 74,
            Height = 74,
            CornerRadius = new CornerRadius(14),
            Background = QuietChipBgBrush,
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255))),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Cursor = Cursors.Hand,
            ToolTip = "点击切换至播放器窗口",
            Child = CreateMusicCoverContent()
        };
        _musicCoverBorder.MouseLeftButtonDown += (_, _) => _media.FocusActivePlayerWindow();
        trackGrid.Children.Add(_musicCoverBorder);

        var infoStack = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _musicTitleText = new TextBlock
        {
            Text = _mediaState.Title,
            Foreground = BrushTextPrimary,
            FontSize = 16.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        infoStack.Children.Add(_musicTitleText);

        var artistRow = new Grid { Margin = new Thickness(0, 3, 0, 10) };
        artistRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        artistRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _musicArtistText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_mediaState.Artist) ? _mediaState.SourceLabel : $"{_mediaState.Artist} · {_mediaState.SourceLabel}",
            Foreground = BrushTextSecondary,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        artistRow.Children.Add(_musicArtistText);
        if (_mediaState.SourceKind is MediaSourceKind.NetEase or MediaSourceKind.QQMusic)
        {
            var focusBtn = new Button
            {
                Content = "\uE8A7",
                FontFamily = IconFontFamily,
                FontSize = 10.5,
                Foreground = BrushTextSecondary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                MinHeight = 20,
                Padding = new Thickness(5, 2, 2, 2),
                Margin = new Thickness(6, 0, 0, 0),
                ToolTip = "切换至播放器窗口"
            };
            focusBtn.Click += (_, _) => _media.FocusActivePlayerWindow();
            Grid.SetColumn(focusBtn, 1);
            artistRow.Children.Add(focusBtn);
        }
        infoStack.Children.Add(artistRow);

        _musicProgressBar = new ProgressBar
        {
            Style = (Style)FindResource("AppleProgressBarStyle"),
            Minimum = 0,
            Maximum = 100,
            Foreground = _mediaState.SourceKind == MediaSourceKind.QQMusic ? BrushWeChat : BrushTextPrimary
        };
        infoStack.Children.Add(_musicProgressBar);

        var timeRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _musicTimeText = CreateTabularValueText(
            _mediaState.Duration > TimeSpan.Zero ? $"{_media.CurrentPosition:mm\\:ss}" : "实时同步",
            10.5, BrushTextSecondary, FontWeights.Normal);
        _musicTotalTimeText = CreateTabularValueText(
            _mediaState.Duration > TimeSpan.Zero ? $"{_mediaState.Duration:mm\\:ss}" : "",
            10.5, BrushTextSecondary, FontWeights.Normal);
        Grid.SetColumn(_musicTotalTimeText, 1);
        timeRow.Children.Add(_musicTimeText);
        timeRow.Children.Add(_musicTotalTimeText);
        infoStack.Children.Add(timeRow);

        Grid.SetColumn(infoStack, 1);
        trackGrid.Children.Add(infoStack);

        // Ambient radial album-cover glow card (Apple Music Dark Mode concentric 14px card)
        _musicTrackCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderBrush = CurrentCardBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13),
            Margin = new Thickness(0, 0, 0, 12),
            Background = CreateMusicAmbientBrush(_currentAlbumAccent),
            Child = trackGrid
        };
        PanelContent.Children.Add(_musicTrackCard);

        // Controls row (calm monochrome prev/next flanking pure-white Apple Music Play/Pause focal button)
        var ctrlRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
        var btnPrev = CreateRoundMediaBtn("\uE892", 36, isPrimary: false, tooltip: "上一首");
        var btnPlay = CreateRoundMediaBtn(_mediaState.IsPlaying ? "\uE769" : "\uE768", 46, isPrimary: true, tooltip: "播放 / 暂停");
        _musicPlayGlyph = (btnPlay.Content as Border)?.Child as TextBlock;
        var btnNext = CreateRoundMediaBtn("\uE893", 36, isPrimary: false, tooltip: "下一首");

        btnPrev.Click += async (_, _) => await _media.PreviousTrackAsync();
        btnPlay.Click += async (_, _) => await _media.TogglePlayPauseAsync();
        btnNext.Click += async (_, _) => await _media.NextTrackAsync();

        var spectrumBtn = new Button
        {
            Content = CreateIconLabel("\uE9D2", "频谱", 11, BrushTextSecondary),
            Background = QuietChipBgBrush,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "切换实时 FFT 音频频谱"
        };
        spectrumBtn.Click += (_, _) =>
        {
            if (_visualizerCanvas == null) return;
            bool enable = _visualizerCanvas.Visibility != Visibility.Visible;
            _visualizerCanvas.Visibility = enable ? Visibility.Visible : Visibility.Collapsed;
            spectrumBtn.Background = enable ? ActiveChipBgBrush : QuietChipBgBrush;
            if (enable) StartAudioVisualizer();
            else StopAudioVisualizer();
        };

        ctrlRow.Children.Add(btnPrev);
        ctrlRow.Children.Add(btnPlay);
        ctrlRow.Children.Add(btnNext);
        ctrlRow.Children.Add(spectrumBtn);
        PanelContent.Children.Add(ctrlRow);

        // Optional real 256-point FFT 28-bar center-symmetric Apple Music waveform visualizer
        const int barCount = 28;
        _visualizerCanvas = new Canvas { Width = 280, Height = 36, Margin = new Thickness(0, 2, 0, 10), HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
        _visualizerScales = new ScaleTransform[barCount];
        double totalW = (barCount - 1) * 7.5 + 3.2;
        double offsetX = (280 - totalW) * 0.5;
        Color cStart = _mediaState.SourceKind == MediaSourceKind.QQMusic ? Color.FromRgb(48, 209, 88) : Color.FromRgb(255, 84, 112);
        Color cMid = _mediaState.SourceKind == MediaSourceKind.QQMusic ? Color.FromRgb(100, 232, 184) : Color.FromRgb(244, 114, 182);
        Color cEnd = _mediaState.SourceKind == MediaSourceKind.QQMusic ? Color.FromRgb(90, 200, 250) : Color.FromRgb(129, 140, 248);

        for (int i = 0; i < barCount; i++)
        {
            double u = i / (double)(barCount - 1);
            Color c = u < 0.5
                ? LerpColor(cStart, cMid, u * 2.0)
                : LerpColor(cMid, cEnd, (u - 0.5) * 2.0);
            var scale = new ScaleTransform(1.0, 0.12);
            _visualizerScales[i] = scale;
            var bar = new Border
            {
                Width = 3.2,
                Height = 32,
                CornerRadius = new CornerRadius(1.6),
                Background = Freeze(new SolidColorBrush(c)),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = scale
            };
            Canvas.SetLeft(bar, offsetX + i * 7.5);
            Canvas.SetTop(bar, 2);
            _visualizerCanvas.Children.Add(bar);
        }
        PanelContent.Children.Add(_visualizerCanvas);

        // Clean lyrics ScrollViewer (no OpacityMask: zero offscreen software alpha compositing)
        var scroll = new ScrollViewer
        {
            Height = 148,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
        };

        _lyricStack = new StackPanel { Margin = new Thickness(0, 26, 0, 26) };
        scroll.Content = _lyricStack;
        _lyricScroll = scroll;
        PanelContent.Children.Add(scroll);
        RebuildMusicLyricsOnly();
    }

    private Button CreateRoundMediaBtn(string glyph, int size, bool isPrimary, string? tooltip = null)
    {
        var defaultBg = isPrimary ? Brushes.White : BrushCardBg;
        var hoverBg = isPrimary ? Freeze(new SolidColorBrush(Color.FromRgb(232, 236, 242))) : BrushHoverBg;
        var border = new Border { Background = defaultBg, BorderBrush = isPrimary ? Brushes.Transparent : BrushCardBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(size / 2.0) };
        border.Child = new TextBlock
        {
            Text = glyph,
            FontFamily = IconFontFamily,
            Foreground = isPrimary ? Brushes.Black : BrushTextPrimary,
            FontSize = size * 0.36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var btn = new Button
        {
            Content = border,
            Width = size,
            Height = size,
            ToolTip = tooltip,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(9, 0, 9, 0)
        };
        btn.MouseEnter += (_, _) => border.Background = hoverBg;
        btn.MouseLeave += (_, _) => border.Background = defaultBg;
        return btn;
    }

    private static Color LerpColor(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t),
        (byte)(a.G + (b.G - a.G) * t),
        (byte)(a.B + (b.B - a.B) * t));

    private static void ComputeFft256(double[] re, double[] im)
    {
        const int n = 256;
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
            int m = n >> 1;
            while (m >= 1 && j >= m) { j -= m; m >>= 1; }
            j += m;
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang), wlenIm = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0, wIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int u = i + k, v = u + half;
                    double tRe = re[v] * wRe - im[v] * wIm;
                    double tIm = re[v] * wIm + im[v] * wRe;
                    re[v] = re[u] - tRe; im[v] = im[u] - tIm;
                    re[u] += tRe; im[u] += tIm;
                    double nextRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextRe;
                }
            }
        }
    }

    private void StartAudioVisualizer()
    {
        if (!_mediaState.IsPlaying || _state != IslandState.L3 || _currentPanelKey != "音乐" || _loopbackCapture != null) return;
        try
        {
            _loopbackCapture = new WasapiLoopbackCapture();
            int channels = Math.Max(1, _loopbackCapture.WaveFormat.Channels);
            double[] fftRe = new double[256];
            double[] fftIm = new double[256];
            double[] hann = new double[256];
            for (int i = 0; i < 256; i++)
                hann[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / 255.0));

            _loopbackCapture.DataAvailable += (_, a) =>
            {
                if (!_visualizerActive) return;
                long now = Stopwatch.GetTimestamp();
                long last = Interlocked.Read(ref _lastVisualizerTicks);
                if (now - last < Stopwatch.Frequency / 40) return;
                Interlocked.Exchange(ref _lastVisualizerTicks, now);

                int floats = a.BytesRecorded / 4;
                int frames = floats / channels;
                if (frames < 64) return;
                var wb = new WaveBuffer(a.Buffer);

                int step = Math.Max(1, frames / 256);
                for (int i = 0; i < 256; i++)
                {
                    int frameIdx = Math.Min(frames - 1, i * step);
                    float mono = 0;
                    for (int ch = 0; ch < channels; ch++)
                        mono += wb.FloatBuffer[frameIdx * channels + ch];
                    fftRe[i] = (mono / channels) * hann[i];
                    fftIm[i] = 0;
                }

                ComputeFft256(fftRe, fftIm);

                const int barCount = 28;
                double[] nextBars = new double[barCount];
                // Map 28 bars symmetrically (mirror low-to-high energy softly with bell envelope like Apple Music)
                for (int b = 0; b < barCount; b++)
                {
                    double norm = Math.Abs((b - (barCount - 1) * 0.5) / ((barCount - 1) * 0.5)); // 0 at center, 1 at edge
                    int binStart = 1 + (int)Math.Pow(norm, 1.55) * 64;
                    int binEnd = Math.Min(110, binStart + 3);
                    double mag = 0;
                    for (int k = binStart; k <= binEnd; k++)
                        mag += Math.Sqrt(fftRe[k] * fftRe[k] + fftIm[k] * fftIm[k]);
                    mag /= (binEnd - binStart + 1);

                    // Subtle bell-curve shaping so outer bars taper gracefully (owned exclusively by audio callback thread)
                    double bell = 1.0 - 0.35 * norm * norm;
                    double raw = Math.Clamp(Math.Log10(1.0 + mag * 3.8) * 0.92 * bell, 0.08, 1.0);
                    double prev = _spectrumBars[b];
                    double smoothed = raw > prev ? prev * 0.45 + raw * 0.55 : prev * 0.78 + raw * 0.22;
                    _spectrumBars[b] = smoothed;
                    nextBars[b] = smoothed;
                }

                Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                {
                    if (!_visualizerActive || _visualizerScales == null) return;
                    for (int i = 0; i < barCount && i < _visualizerScales.Length; i++)
                    {
                        _visualizerScales[i].ScaleY = nextBars[i];
                    }
                });
            };
            _visualizerActive = true;
            _loopbackCapture.StartRecording();
        }
        catch { StopAudioVisualizer(); }
    }

    private void StopAudioVisualizer()
    {
        _visualizerActive = false;
        if (_loopbackCapture == null) return;
        try { _loopbackCapture.StopRecording(); } catch { }
        try { _loopbackCapture.Dispose(); } catch { }
        _loopbackCapture = null;
    }

    // ==================== 3. 微信 / QQ 与系统消息面板 ====================
    private async Task LoadMessagesPanelAsync()
    {
        int gen = _panelGeneration;
        var loading = new TextBlock { Text = "正在读取消息…", Foreground = BrushTextSecondary, FontSize = 12.5, Margin = new Thickness(4, 6, 4, 8) };
        PanelContent.Children.Add(loading);

        bool hasAccess = await _messages.EnsureNotificationAccessAsync();
        if (gen != _panelGeneration) return;
        PanelContent.Children.Remove(loading);

        // Refined Apple/Fluent monochrome action pills with subtle brand indicator dots (ZERO garish solid neon blocks!)
        var quickChatRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };

        static StackPanel BuildDotLabel(Color dotColor, string text)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Freeze(new SolidColorBrush(dotColor)), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = text, Foreground = BrushTextPrimary, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            return sp;
        }

        var wechatBtn = new Button { Content = BuildDotLabel(Color.FromRgb(7, 193, 96), "打开微信"), Padding = new Thickness(12, 6, 13, 6), Margin = new Thickness(0, 0, 8, 0) };
        wechatBtn.Click += (_, _) => MessageIslandService.FocusSourceApp(IslandMessageSource.WeChat);
        var qqBtn = new Button { Content = BuildDotLabel(Color.FromRgb(18, 183, 245), "打开 QQ"), Padding = new Thickness(12, 6, 13, 6), Margin = new Thickness(0, 0, 8, 0) };
        qqBtn.Click += (_, _) => MessageIslandService.FocusSourceApp(IslandMessageSource.QQ);
        var mailCfgBtn = new Button { Content = BuildDotLabel(Color.FromRgb(255, 159, 10), "邮箱设置"), Padding = new Thickness(12, 6, 13, 6) };
        mailCfgBtn.Click += (_, _) => { _settingsSubTab = "mail"; OpenPanel("设置"); };
        quickChatRow.Children.Add(wechatBtn);
        quickChatRow.Children.Add(qqBtn);
        quickChatRow.Children.Add(mailCfgBtn);
        PanelContent.Children.Add(quickChatRow);

        // In-Island Mail Inbox section (QQ Mail / Gmail / IMAP + inline OTP quick copy + delete/clear!)
        var emails = _mailMonitor.GetRecentEmails(8);
        if (emails.Count > 0)
        {
            var mailHdr = new Grid { Margin = new Thickness(4, 10, 4, 6) };
            mailHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            mailHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            mailHdr.Children.Add(new TextBlock { Text = $"邮箱收件箱 · {emails.Count}", Foreground = BrushTextSecondary, FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            var clearMailBtn = new Button { Content = "清空", FontSize = 11, Padding = new Thickness(8, 2, 8, 2), MinHeight = 22, ToolTip = "清空岛内邮箱列表（不删除服务器原件）" };
            clearMailBtn.Click += (_, _) => { _mailMonitor.ClearRecentEmails(); OpenPanel("消息"); };
            Grid.SetColumn(clearMailBtn, 1);
            mailHdr.Children.Add(clearMailBtn);
            PanelContent.Children.Add(mailHdr);

            foreach (var mail in emails)
            {
                var capturedMail = mail;
                var mGrid = new Grid { Cursor = Cursors.Hand };
                mGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                mGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                mGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                mGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var mBadge = new Border
                {
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(9),
                    Background = Freeze(new SolidColorBrush(Color.FromArgb(44, 10, 132, 255))),
                    BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 10, 132, 255))),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = "\uE715", FontFamily = IconFontFamily, FontSize = 13, Foreground = BrushAccentText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                };

                var mText = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                mText.Children.Add(new TextBlock { Text = $"{mail.SenderName} · {mail.Provider}", Foreground = BrushTextSecondary, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
                mText.Children.Add(new TextBlock { Text = mail.Subject, Foreground = BrushTextPrimary, FontSize = 13, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1.5, 0, 0) });

                if (!string.IsNullOrEmpty(mail.OtpCode))
                {
                    string capturedOtp = mail.OtpCode;
                    var otpBtn = new Button
                    {
                        Content = $"验证码 {capturedOtp} · 复制",
                        Background = BrushAccentFill,
                        Foreground = Brushes.White,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        BorderThickness = new Thickness(0),
                        MinHeight = 24,
                        Padding = new Thickness(9, 2.5, 9, 2.5),
                        Margin = new Thickness(0, 5, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    otpBtn.Click += (_, e) =>
                    {
                        e.Handled = true;
                        CopyOtpToClipboardWithAutoClear(capturedOtp);
                        ShowPanelInlineToast($"已复制验证码：{capturedOtp}");
                    };
                    mText.Children.Add(otpBtn);
                }
                else if (!string.IsNullOrWhiteSpace(mail.Preview) && mail.Preview != mail.Subject)
                {
                    mText.Children.Add(new TextBlock { Text = mail.Preview, Foreground = BrushTextSecondary, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
                }

                var mTime = CreateTabularValueText(mail.ReceivedAt.ToString("HH:mm"), 11, BrushTextSecondary, FontWeights.Normal);
                mTime.VerticalAlignment = VerticalAlignment.Center;

                var mDelBtn = new Button
                {
                    Style = (Style)FindResource("StatusIconButtonStyle"),
                    Width = 24,
                    Height = 24,
                    Margin = new Thickness(4, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = "删除该条记录（不删邮箱原件）",
                    Content = new TextBlock { Text = "\uE711", FontFamily = IconFontFamily, FontSize = 9.5, Foreground = BrushTextSecondary }
                };
                mDelBtn.Click += (_, e) =>
                {
                    e.Handled = true;
                    _mailMonitor.DismissEmail(capturedMail.AccountId, capturedMail.Uid);
                    OpenPanel("消息");
                };

                Grid.SetColumn(mText, 1);
                Grid.SetColumn(mTime, 2);
                Grid.SetColumn(mDelBtn, 3);
                mGrid.Children.Add(mBadge);
                mGrid.Children.Add(mText);
                mGrid.Children.Add(mTime);
                mGrid.Children.Add(mDelBtn);

                string webUrl = MailMonitorService.GetWebmailUrl(mail.Provider);
                mGrid.MouseLeftButtonDown += (_, _) => { try { Process.Start(new ProcessStartInfo(webUrl) { UseShellExecute = true }); } catch { } };
                var mailCard = CreateGlassCard(mGrid, new Thickness(11));
                mailCard.ToolTip = $"点击在浏览器中打开 {mail.Provider} 网页邮箱";
                mailCard.MouseEnter += (_, _) => mailCard.Background = CurrentCardHoverBrush;
                mailCard.MouseLeave += (_, _) => mailCard.Background = CurrentCardSurfaceBrush;
                PanelContent.Children.Add(mailCard);
            }
        }
        else if (_config.Current.MailAccounts.Count == 0)
        {
            var hintRow = new Grid();
            hintRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hintRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            hintRow.Children.Add(new TextBlock { Text = "接入 QQ / Gmail 邮箱后可直接在岛内看邮件并自动提取注册验证码", Foreground = BrushTextSecondary, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
            var goMailBtn = new Button { Content = "去配置", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), VerticalAlignment = VerticalAlignment.Center };
            goMailBtn.Click += (_, _) => { _settingsSubTab = "mail"; OpenPanel("设置"); };
            Grid.SetColumn(goMailBtn, 1);
            hintRow.Children.Add(goMailBtn);
            PanelContent.Children.Add(CreateGlassCard(hintRow, new Thickness(12, 10, 12, 10)));
        }

        var msgHdr = new Grid { Margin = new Thickness(4, 10, 4, 6) };
        msgHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        msgHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        msgHdr.Children.Add(new TextBlock { Text = "微信 / QQ 与系统消息", Foreground = BrushTextSecondary, FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var clearMsgBtn = new Button { Content = "清空", FontSize = 11, Padding = new Thickness(8, 2, 8, 2), MinHeight = 22, ToolTip = "清空全部通知记录" };
        clearMsgBtn.Click += async (_, _) => { await _messages.ClearAllMessagesAsync(); OpenPanel("消息"); };
        Grid.SetColumn(clearMsgBtn, 1);
        msgHdr.Children.Add(clearMsgBtn);
        PanelContent.Children.Add(msgHdr);

        if (!hasAccess)
        {
            var guide = new StackPanel();
            guide.Children.Add(new TextBlock
            {
                Text = "尚未开启 Windows 系统通知访问权限。开启后微信/QQ 消息将通过主通道精准上岛（当前辅助弹窗通道已运行）。",
                Foreground = BrushTextSecondary,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });
            var openBtn = new Button { Content = "前往 Windows 通知权限设置", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
            openBtn.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("ms-settings:privacy-notifications") { UseShellExecute = true }); } catch { } };
            guide.Children.Add(openBtn);
            PanelContent.Children.Add(CreateGlassCard(guide));
        }

        var items = await _messages.LoadSystemNotificationsAsync(10);
        if (gen != _panelGeneration) return;

        if (items.Count == 0)
        {
            PanelContent.Children.Add(CreateGlassCard(new TextBlock
            {
                Text = "暂无新消息。收到微信、QQ 或系统通知时，灵动岛会自动弹出极简隐私胶囊。",
                Foreground = BrushTextSecondary,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap
            }));
            return;
        }

        foreach (var msg in items)
        {
            var cardGrid = new Grid { Cursor = Cursors.Hand };
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(9),
                Background = msg.Source switch
                {
                    IslandMessageSource.WeChat => Freeze(new SolidColorBrush(Color.FromArgb(42, 7, 193, 96))),
                    IslandMessageSource.QQ => Freeze(new SolidColorBrush(Color.FromArgb(42, 18, 183, 245))),
                    _ => Freeze(new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)))
                },
                BorderBrush = msg.Source switch
                {
                    IslandMessageSource.WeChat => Freeze(new SolidColorBrush(Color.FromArgb(75, 7, 193, 96))),
                    IslandMessageSource.QQ => Freeze(new SolidColorBrush(Color.FromArgb(75, 18, 183, 245))),
                    _ => BrushCardBorder
                },
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center
            };
            if (msg.Source == IslandMessageSource.WeChat)
                badge.Child = new TextBlock { Text = "微", Foreground = Freeze(new SolidColorBrush(Color.FromRgb(74, 222, 128))), FontWeight = FontWeights.SemiBold, FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            else if (msg.Source == IslandMessageSource.QQ)
                badge.Child = new TextBlock { Text = "QQ", Foreground = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248))), FontWeight = FontWeights.SemiBold, FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            else if (msg.Icon != null)
                badge.Child = new Image { Source = msg.Icon, Width = 18, Height = 18 };
            else
                badge.Child = new TextBlock { Text = "通", Foreground = BrushTextPrimary, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

            var textStack = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock { Text = $"{msg.Sender}  ·  {msg.AppName}", Foreground = BrushTextSecondary, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
            textStack.Children.Add(new TextBlock { Text = msg.Preview, Foreground = BrushTextPrimary, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });

            var timeLabel = new TextBlock { Text = msg.Timestamp.ToString("HH:mm"), Foreground = BrushTextSecondary, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            var captured = msg;
            var delMsgBtn = new Button
            {
                Style = (Style)FindResource("StatusIconButtonStyle"),
                Width = 24,
                Height = 24,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "删除该条通知",
                Content = new TextBlock { Text = "\uE711", FontFamily = IconFontFamily, FontSize = 9.5, Foreground = BrushTextSecondary }
            };
            delMsgBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _messages.DismissMessage(captured);
                OpenPanel("消息");
            };

            Grid.SetColumn(textStack, 1);
            Grid.SetColumn(timeLabel, 2);
            Grid.SetColumn(delMsgBtn, 3);
            cardGrid.Children.Add(badge);
            cardGrid.Children.Add(textStack);
            cardGrid.Children.Add(timeLabel);
            cardGrid.Children.Add(delMsgBtn);

            cardGrid.MouseLeftButtonDown += (_, _) =>
            {
                if (captured.Source is IslandMessageSource.WeChat or IslandMessageSource.QQ)
                    MessageIslandService.FocusSourceApp(captured.Source);
            };
            var msgCard = CreateGlassCard(cardGrid, new Thickness(11));
            if (captured.Source is IslandMessageSource.WeChat or IslandMessageSource.QQ)
            {
                msgCard.ToolTip = $"点击唤醒 {captured.AppName} 窗口";
                msgCard.MouseEnter += (_, _) => msgCard.Background = CurrentCardHoverBrush;
                msgCard.MouseLeave += (_, _) => msgCard.Background = CurrentCardSurfaceBrush;
            }
            PanelContent.Children.Add(msgCard);
        }
    }

    // ==================== 4. 天气面板（IP 自动定位 + 30 分钟定时刷新 + 7 天彩色图标预报） ====================
    private string _resolvedWeatherCity = "";
    private static readonly System.Net.Http.HttpClient DirectNoProxyHttp = new(new System.Net.Http.SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(3)
    })
    { Timeout = TimeSpan.FromSeconds(4) };

    private static async Task<(string City, double? Lat, double? Lon)?> TryDetectLocationByIpAsync()
    {
        // Pass 1: Direct ISP lookup (bypasses system HTTP proxy so China users get their REAL city even with VPN/proxy!)
        try
        {
            byte[] raw = await DirectNoProxyHttp.GetByteArrayAsync("https://whois.pconline.com.cn/ipJson.jsp?json=true");
            string text = System.Text.Encoding.GetEncoding("GB18030").GetString(raw).Trim();
            using var doc = JsonDocument.Parse(text);
            string city = doc.RootElement.TryGetProperty("city", out var cEl) ? (cEl.GetString() ?? "").Trim() : "";
            string pro = doc.RootElement.TryGetProperty("pro", out var pEl) ? (pEl.GetString() ?? "").Trim() : "";
            string picked = !string.IsNullOrEmpty(city) ? city : pro;
            picked = picked.TrimEnd('市', '省');
            if (!string.IsNullOrEmpty(picked))
                return (picked, null, null);
        }
        catch { }

        try
        {
            string json = await DirectNoProxyHttp.GetStringAsync("https://myip.ipip.net/json");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("location", out var loc) && loc.GetArrayLength() >= 3)
            {
                string city = (loc[2].GetString() ?? "").Trim().TrimEnd('市');
                string prov = (loc[1].GetString() ?? "").Trim().TrimEnd('省', '市');
                string picked = !string.IsNullOrEmpty(city) ? city : prov;
                if (!string.IsNullOrEmpty(picked))
                    return (picked, null, null);
            }
        }
        catch { }

        // Pass 2: International / TUN HTTPS fallback (returns exact lat/lon + city name over TLS)
        try
        {
            string json = await App.SharedHttp.GetStringAsync("https://ipwho.is/");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("success", out var ok) && ok.GetBoolean())
            {
                string city = doc.RootElement.TryGetProperty("city", out var cEl) ? (cEl.GetString() ?? "").Trim() : "";
                double? lat = doc.RootElement.TryGetProperty("latitude", out var la) ? la.GetDouble() : null;
                double? lon = doc.RootElement.TryGetProperty("longitude", out var lo) ? lo.GetDouble() : null;
                if (!string.IsNullOrEmpty(city))
                    return (city, lat, lon);
            }
        }
        catch { }

        return null;
    }

    private void FetchWeatherDataAsync()
    {
        bool autoIp = _config.Current.WeatherAutoLocateByIp;
        string fallbackLoc = _config.Current.CustomLocation;

        _ = Task.Run(async () =>
        {
            try
            {
                double? lat = null, lon = null;
                string loc = fallbackLoc;

                if (autoIp)
                {
                    var ipLoc = await TryDetectLocationByIpAsync();
                    if (ipLoc.HasValue)
                    {
                        loc = ipLoc.Value.City;
                        lat = ipLoc.Value.Lat;
                        lon = ipLoc.Value.Lon;
                    }
                }

                if (!lat.HasValue || !lon.HasValue)
                {
                    lat = 39.9042;
                    lon = 116.4074;
                    string geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(loc)}&count=1&language=zh&format=json";
                    using var geoDoc = JsonDocument.Parse(await App.SharedHttp.GetStringAsync(geoUrl));
                    if (geoDoc.RootElement.TryGetProperty("results", out var res) && res.GetArrayLength() > 0)
                    {
                        lat = res[0].GetProperty("latitude").GetDouble();
                        lon = res[0].GetProperty("longitude").GetDouble();
                    }
                }

                string wUrl = $"https://api.open-meteo.com/v1/forecast?latitude={lat.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}&longitude={lon.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m&daily=weather_code,temperature_2m_max,temperature_2m_min&timezone=auto";
                using var wDoc = JsonDocument.Parse(await App.SharedHttp.GetStringAsync(wUrl));
                var root = wDoc.RootElement;
                var info = new WeatherInfo
                {
                    CurrentTemp = CleanTemp(root.GetProperty("current").GetProperty("temperature_2m").GetDouble()),
                    CurrentCode = root.GetProperty("current").GetProperty("weather_code").GetInt32(),
                    Humidity = root.GetProperty("current").GetProperty("relative_humidity_2m").GetDouble(),
                    WindSpeed = root.GetProperty("current").GetProperty("wind_speed_10m").GetDouble()
                };

                var daily = root.GetProperty("daily");
                var times = daily.GetProperty("time");
                var codes = daily.GetProperty("weather_code");
                var maxs = daily.GetProperty("temperature_2m_max");
                var mins = daily.GetProperty("temperature_2m_min");
                for (int i = 0; i < times.GetArrayLength(); i++)
                {
                    info.Daily.Add(new DailyWeather
                    {
                        Date = times[i].GetString() ?? "",
                        Code = codes[i].GetInt32(),
                        MaxTemp = CleanTemp(maxs[i].GetDouble()),
                        MinTemp = CleanTemp(mins[i].GetDouble())
                    });
                }

                _currentWeather = info;
                _resolvedWeatherCity = loc;
                _lastWeatherFetchUtc = DateTime.UtcNow;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    string tempStr = FormatTemp(info.CurrentTemp);
                    WeatherText.Text = tempStr;
                    IdleWeatherText.Text = tempStr;
                    L2WeatherIconHost.Content = CreateWeatherVectorIcon(info.CurrentCode, 15);
                    IdleWeatherIconHost.Content = CreateWeatherVectorIcon(info.CurrentCode, 14);
                    if (_state == IslandState.L3 && _currentPanelKey == "天气") LoadWeatherPanel();
                });
            }
            catch { }
        });
    }

    private static double CleanTemp(double value)
    {
        double r = Math.Round(value);
        return r == 0.0 ? 0.0 : r; // Eliminates IEEE 754 "-0.0" formatting as "-0°"
    }

    private static string FormatTemp(double value) => $"{(int)CleanTemp(value)}°";

    /// <summary>
    /// Crisp multi-color Apple Weather–style pure WPF vector icons (ZERO font PUA tofu boxes on any Windows build!).
    /// </summary>
    private static Viewbox CreateWeatherVectorIcon(int code, double size)
    {
        var canvas = new Canvas { Width = 24, Height = 24 };

        static Path MakeCloud(string data, Brush fill) => new()
        {
            Data = Geometry.Parse(data),
            Fill = fill,
            SnapsToDevicePixels = false
        };

        var sunFill = Freeze(new RadialGradientBrush
        {
            GradientOrigin = new Point(0.35, 0.35),
            Center = new Point(0.5, 0.5),
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Color.FromRgb(254, 240, 138), 0.0),
                new GradientStop(Color.FromRgb(251, 191, 36), 0.65),
                new GradientStop(Color.FromRgb(245, 158, 11), 1.0)
            }
        });
        var cloudLight = Freeze(new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Color.FromRgb(241, 245, 249), 0.0),
                new GradientStop(Color.FromRgb(186, 198, 214), 1.0)
            }
        });
        var cloudBack = Freeze(new SolidColorBrush(Color.FromRgb(136, 149, 168)));

        if (code == 0)
        {
            // Sunny: soft amber halo + golden sun disc + 8 crisp rays
            var halo = new Ellipse { Width = 18, Height = 18, Fill = Freeze(new SolidColorBrush(Color.FromArgb(42, 251, 191, 36))) };
            Canvas.SetLeft(halo, 3); Canvas.SetTop(halo, 3);
            canvas.Children.Add(halo);

            var sun = new Ellipse { Width = 10.5, Height = 10.5, Fill = sunFill };
            Canvas.SetLeft(sun, 6.75); Canvas.SetTop(sun, 6.75);
            canvas.Children.Add(sun);

            var rayBrush = Freeze(new SolidColorBrush(Color.FromRgb(251, 191, 36)));
            double[][] rays =
            {
                new[] { 12.0, 2.0, 12.0, 4.4 }, new[] { 12.0, 19.6, 12.0, 22.0 },
                new[] { 2.0, 12.0, 4.4, 12.0 }, new[] { 19.6, 12.0, 22.0, 12.0 },
                new[] { 4.9, 4.9, 6.6, 6.6 }, new[] { 17.4, 17.4, 19.1, 19.1 },
                new[] { 19.1, 4.9, 17.4, 6.6 }, new[] { 6.6, 17.4, 4.9, 19.1 }
            };
            foreach (var r in rays)
                canvas.Children.Add(new Line { X1 = r[0], Y1 = r[1], X2 = r[2], Y2 = r[3], Stroke = rayBrush, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }
        else if (code is 1 or 2)
        {
            // Partly cloudy: warm sun peeking behind sculpted frosted cloud
            var sun = new Ellipse { Width = 9.5, Height = 9.5, Fill = sunFill };
            Canvas.SetLeft(sun, 11.5); Canvas.SetTop(sun, 3.2);
            canvas.Children.Add(sun);
            canvas.Children.Add(MakeCloud("M 6.5,19.5 H 17.2 A 3.8,3.8 0 0 0 17.4,11.9 A 5.2,5.2 0 0 0 7.5,10.5 A 4.4,4.4 0 0 0 6.5,19.5 Z", cloudLight));
        }
        else if (code is 45 or 48)
        {
            // Fog / Mist: soft cloud + 3 tapered silver mist bars
            canvas.Children.Add(MakeCloud("M 6.2,14.2 H 17.6 A 3.4,3.4 0 0 0 17.7,7.5 A 4.8,4.8 0 0 0 8.4,6.4 A 3.9,3.9 0 0 0 6.2,14.2 Z", cloudLight));
            var fogBrush = Freeze(new SolidColorBrush(Color.FromRgb(164, 174, 190)));
            canvas.Children.Add(new Line { X1 = 4.5, Y1 = 17.0, X2 = 19.5, Y2 = 17.0, Stroke = fogBrush, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            canvas.Children.Add(new Line { X1 = 6.5, Y1 = 20.2, X2 = 17.5, Y2 = 20.2, Stroke = fogBrush, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }
        else if (code is 51 or 53 or 55 or 61 or 63 or 65 or 80 or 81 or 82)
        {
            // Rain / Showers: cloud + 3 angled sky-blue raindrops
            canvas.Children.Add(MakeCloud("M 6.0,14.6 H 17.8 A 3.5,3.5 0 0 0 17.9,7.7 A 5.0,5.0 0 0 0 8.3,6.5 A 4.0,4.0 0 0 0 6.0,14.6 Z", cloudLight));
            var rainBrush = Freeze(new SolidColorBrush(Color.FromRgb(96, 165, 250)));
            canvas.Children.Add(new Line { X1 = 8.4, Y1 = 17.0, X2 = 7.2, Y2 = 20.8, Stroke = rainBrush, StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            canvas.Children.Add(new Line { X1 = 12.6, Y1 = 17.0, X2 = 11.4, Y2 = 21.4, Stroke = rainBrush, StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            canvas.Children.Add(new Line { X1 = 16.8, Y1 = 17.0, X2 = 15.6, Y2 = 20.6, Stroke = rainBrush, StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }
        else if (code is 71 or 73 or 75 or 77 or 85 or 86)
        {
            // Snow: cloud + 3 crisp ice-cyan crystal asterisks (ZERO font tofu!)
            canvas.Children.Add(MakeCloud("M 6.0,14.4 H 17.8 A 3.5,3.5 0 0 0 17.9,7.5 A 5.0,5.0 0 0 0 8.3,6.3 A 4.0,4.0 0 0 0 6.0,14.4 Z", cloudLight));
            var snowBrush = Freeze(new SolidColorBrush(Color.FromRgb(103, 232, 249)));
            void AddFlake(double cx, double cy, double r)
            {
                canvas.Children.Add(new Line { X1 = cx, Y1 = cy - r, X2 = cx, Y2 = cy + r, Stroke = snowBrush, StrokeThickness = 1.35, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                canvas.Children.Add(new Line { X1 = cx - r * 0.86, Y1 = cy - r * 0.5, X2 = cx + r * 0.86, Y2 = cy + r * 0.5, Stroke = snowBrush, StrokeThickness = 1.35, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                canvas.Children.Add(new Line { X1 = cx - r * 0.86, Y1 = cy + r * 0.5, X2 = cx + r * 0.86, Y2 = cy - r * 0.5, Stroke = snowBrush, StrokeThickness = 1.35, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            }
            AddFlake(8.0, 18.6, 2.0);
            AddFlake(12.6, 20.2, 2.1);
            AddFlake(16.8, 18.4, 1.9);
        }
        else if (code is 95 or 96 or 99)
        {
            // Thunderstorm: dark-tinted cloud + vivid golden lightning bolt
            canvas.Children.Add(MakeCloud("M 6.0,14.4 H 17.8 A 3.5,3.5 0 0 0 17.9,7.5 A 5.0,5.0 0 0 0 8.3,6.3 A 4.0,4.0 0 0 0 6.0,14.4 Z", cloudBack));
            canvas.Children.Add(new Path
            {
                Data = Geometry.Parse("M 13.4,13.5 L 9.8,18.2 H 12.6 L 11.4,22.4 L 16.2,16.8 H 13.2 Z"),
                Fill = Freeze(new SolidColorBrush(Color.FromRgb(251, 191, 36)))
            });
        }
        else
        {
            // Cloudy / Overcast: 2-layer dimensional cloud
            canvas.Children.Add(MakeCloud("M 9.0,15.5 H 18.6 A 3.1,3.1 0 0 0 18.7,9.4 A 4.3,4.3 0 0 0 10.6,8.2 A 3.5,3.5 0 0 0 9.0,15.5 Z", cloudBack));
            canvas.Children.Add(MakeCloud("M 5.4,18.8 H 16.8 A 3.6,3.6 0 0 0 17.0,11.6 A 5.0,5.0 0 0 0 7.4,10.3 A 4.2,4.2 0 0 0 5.4,18.8 Z", cloudLight));
        }

        return new Viewbox { Width = size, Height = size, Stretch = Stretch.Uniform, Child = canvas };
    }

    private void LoadWeatherPanel()
    {
        PanelContent.Children.Clear();
        AddDesktopSubNavigationBar("天气");

        // Top Sky-Tinted Apple Weather Hero Bento Card (refined compact proportion so all 7 days fit cleanly!)
        Color skyTop = _currentWeather.CurrentCode switch
        {
            0 => Color.FromRgb(34, 52, 82),
            1 or 2 or 3 => Color.FromRgb(32, 40, 58),
            _ => Color.FromRgb(24, 34, 56)
        };

        var heroGrid = new Grid();
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftHero = new StackPanel();
        var cityRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        cityRow.Children.Add(new TextBlock { Text = "\uE707", FontFamily = IconFontFamily, FontSize = 12, Foreground = _config.Current.WeatherAutoLocateByIp ? BrushAccentText : BrushTextSecondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });

        string displayCity = _config.Current.WeatherAutoLocateByIp && !string.IsNullOrWhiteSpace(_resolvedWeatherCity)
            ? _resolvedWeatherCity
            : _config.Current.CustomLocation;

        var (locHost, locBox) = CreatePlaceholderTextBox(displayCity, "输入城市名回车…", height: 26, fontSize: 12, tooltip: "输入城市名称后按 Enter 切换");
        locHost.Width = 114;
        locBox.Padding = new Thickness(6, 2, 6, 2);
        locBox.Background = Freeze(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)));
        void CommitLoc()
        {
            string val = locBox.Text.Trim();
            if (!string.IsNullOrEmpty(val) && val != displayCity)
            {
                _config.Current.WeatherAutoLocateByIp = false;
                _config.Current.CustomLocation = val;
                _resolvedWeatherCity = val;
                _config.Save();
                FetchWeatherDataAsync();
                ShowPanelInlineToast($"已切换为手动城市「{val}」…");
            }
        }
        locBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitLoc(); Keyboard.ClearFocus(); e.Handled = true; } };
        locBox.LostKeyboardFocus += (_, _) => CommitLoc();
        cityRow.Children.Add(locHost);

        var autoLocBtn = new Button
        {
            Style = (Style)FindResource("StatusIconButtonStyle"),
            Width = 26,
            Height = 26,
            Margin = new Thickness(5, 0, 0, 0),
            Background = _config.Current.WeatherAutoLocateByIp ? Freeze(new SolidColorBrush(Color.FromArgb(44, 10, 132, 255))) : Freeze(new SolidColorBrush(Color.FromArgb(24, 255, 255, 255))),
            ToolTip = _config.Current.WeatherAutoLocateByIp ? "已开启按 IP 自动定位（点击重新定位）" : "点击切换为按当前 IP 自动定位",
            Content = new TextBlock { Text = "\uE81D", FontFamily = IconFontFamily, FontSize = 12, Foreground = _config.Current.WeatherAutoLocateByIp ? BrushAccentText : BrushTextSecondary }
        };
        autoLocBtn.Click += (_, _) =>
        {
            _config.Current.WeatherAutoLocateByIp = true;
            _config.Save();
            FetchWeatherDataAsync();
            ShowPanelInlineToast("正在按当前 IP 自动定位天气…");
        };
        cityRow.Children.Add(autoLocBtn);

        var refreshBtn = new Button
        {
            Style = (Style)FindResource("StatusIconButtonStyle"),
            Width = 26,
            Height = 26,
            Margin = new Thickness(4, 0, 0, 0),
            Background = Freeze(new SolidColorBrush(Color.FromArgb(24, 255, 255, 255))),
            ToolTip = _lastWeatherFetchUtc != DateTime.MinValue ? $"手动刷新天气（上次更新 {_lastWeatherFetchUtc.ToLocalTime():HH:mm}，每 30 分钟自动更新）" : "立即刷新天气",
            Content = new TextBlock { Text = "\uE72C", FontFamily = IconFontFamily, FontSize = 11.5, Foreground = BrushTextSecondary }
        };
        refreshBtn.Click += (_, _) => { FetchWeatherDataAsync(); ShowPanelInlineToast("正在刷新天气数据…"); };
        cityRow.Children.Add(refreshBtn);
        leftHero.Children.Add(cityRow);

        var tempLine = new StackPanel { Orientation = Orientation.Horizontal };
        var tempDisplay = CreateTabularValueText(FormatTemp(_currentWeather.CurrentTemp), 36, BrushTextPrimary, FontWeights.Regular);
        tempLine.Children.Add(tempDisplay);
        tempLine.Children.Add(new TextBlock { Text = GetWeatherDesc(_currentWeather.CurrentCode), Foreground = BrushTextSecondary, FontSize = 14, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(9, 0, 0, 7) });
        leftHero.Children.Add(tempLine);

        var chips = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
        chips.Children.Add(new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255))),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 2.5, 7, 2.5),
            Margin = new Thickness(0, 0, 6, 0),
            Child = CreateTabularValueText($"湿度 {_currentWeather.Humidity:F0}%", 11, BrushTextPrimary, FontWeights.Normal)
        });
        chips.Children.Add(new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255))),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 2.5, 7, 2.5),
            Child = CreateTabularValueText($"风速 {_currentWeather.WindSpeed:F1} km/h", 11, BrushTextPrimary, FontWeights.Normal)
        });
        leftHero.Children.Add(chips);
        heroGrid.Children.Add(leftHero);

        var weatherIconBadge = new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(14),
            Background = Freeze(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255))),
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255))),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = CreateWeatherVectorIcon(_currentWeather.CurrentCode, 34)
        };
        Grid.SetColumn(weatherIconBadge, 1);
        heroGrid.Children.Add(weatherIconBadge);

        var heroCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderBrush = CurrentCardBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13, 8, 13, 8),
            Margin = new Thickness(0, 0, 0, 7),
            Background = Freeze(new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(skyTop, 0.0),
                    new GradientStop(Color.FromRgb(24, 24, 27), 1.0)
                }
            }),
            Child = heroGrid
        };
        PanelContent.Children.Add(heroCard);

        // 7-Day Forecast Card: Multi-color Vector Icons + Right-aligned Tabular Temps + Wide Gradient Range Bar (ALL 7 days visible!)
        var forecastStack = new StackPanel();
        if (_currentWeather.Daily.Count > 0)
        {
            var days = _currentWeather.Daily.Take(7).ToList();
            double weekMin = days.Min(d => d.MinTemp);
            double weekMax = days.Max(d => d.MaxTemp);
            double span = Math.Max(1.0, weekMax - weekMin);

            var tempBarGrad = Freeze(new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Color.FromRgb(56, 189, 248), 0.0),
                    new GradientStop(Color.FromRgb(251, 191, 36), 0.55),
                    new GradientStop(Color.FromRgb(251, 113, 133), 1.0)
                }
            });

            for (int i = 0; i < days.Count; i++)
            {
                var d = days[i];
                var row = new Grid { Margin = new Thickness(0, 1.9, 0, 1.9) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });

                row.Children.Add(new TextBlock { Text = FormatDate(d.Date, i), Foreground = BrushTextPrimary, FontSize = 12, FontWeight = i == 0 ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center });

                var iconEl = CreateWeatherVectorIcon(d.Code, 17);
                iconEl.VerticalAlignment = VerticalAlignment.Center;
                iconEl.HorizontalAlignment = HorizontalAlignment.Center;
                Grid.SetColumn(iconEl, 1);

                var desc = new TextBlock { Text = GetWeatherDesc(d.Code), Foreground = BrushTextSecondary, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
                Grid.SetColumn(desc, 2);

                var minTxt = CreateTabularValueText(FormatTemp(d.MinTemp), 12, BrushTextSecondary, FontWeights.Normal);
                minTxt.Width = 30;
                minTxt.TextAlignment = TextAlignment.Right;
                minTxt.HorizontalAlignment = HorizontalAlignment.Right;
                minTxt.Margin = new Thickness(0, 0, 4, 0);
                Grid.SetColumn(minTxt, 3);

                // Full-width proportional range bar (148px track filling the star column cleanly!)
                const double trackW = 148;
                double leftFrac = (d.MinTemp - weekMin) / span;
                double widthFrac = Math.Max(0.14, (d.MaxTemp - d.MinTemp) / span);
                var barHost = new Grid { Width = trackW, Height = 5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
                barHost.Children.Add(new Border { Background = Freeze(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255))), CornerRadius = new CornerRadius(2.5) });
                barHost.Children.Add(new Border
                {
                    Background = tempBarGrad,
                    CornerRadius = new CornerRadius(2.5),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Width = Math.Min(trackW, trackW * widthFrac),
                    Margin = new Thickness(Math.Clamp(trackW * leftFrac, 0, trackW - 18), 0, 0, 0)
                });
                Grid.SetColumn(barHost, 4);

                var maxTxt = CreateTabularValueText(FormatTemp(d.MaxTemp), 12, BrushTextPrimary, FontWeights.Medium);
                maxTxt.Width = 30;
                maxTxt.TextAlignment = TextAlignment.Right;
                maxTxt.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(maxTxt, 5);

                row.Children.Add(iconEl);
                row.Children.Add(desc);
                row.Children.Add(minTxt);
                row.Children.Add(barHost);
                row.Children.Add(maxTxt);
                forecastStack.Children.Add(row);
            }
        }
        else
        {
            forecastStack.Children.Add(new TextBlock { Text = "正在获取未来 7 天天气预报…", Foreground = BrushTextSecondary, FontSize = 12 });
        }
        var forecastCard = CreateGlassCard(forecastStack, new Thickness(13, 6, 13, 6));
        forecastCard.Margin = new Thickness(0, 0, 0, 4);
        PanelContent.Children.Add(forecastCard);
    }

    private static string GetWeatherDesc(int code) => code switch
    {
        0 => "晴",
        1 or 2 or 3 => "多云",
        45 or 48 => "雾",
        51 or 53 or 55 => "毛毛雨",
        61 or 63 or 65 => "雨",
        71 or 73 or 75 => "雪",
        80 or 81 or 82 => "阵雨",
        95 or 96 or 99 => "雷阵雨",
        _ => "阴"
    };

    private static string FormatDate(string dateStr, int index)
    {
        if (index == 0) return "今天";
        if (index == 1) return "明天";
        return DateTime.TryParse(dateStr, out var dt)
            ? "周" + "日一二三四五六"[(int)dt.DayOfWeek]
            : dateStr;
    }

}
