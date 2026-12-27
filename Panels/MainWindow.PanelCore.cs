using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Island.Services;
using Island.Services.OpenSky;
using Windows.Devices.Radios;

namespace Island;

public partial class MainWindow
{
    // Apple HIG Dark Mode restrained flat elevated surfaces (eliminates "glass-on-glass" clutter)
    private static readonly SolidColorBrush BentoCardSurfaceBrush = Freeze(new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)));          // ~5.5% white over #060608
    private static readonly SolidColorBrush AcrylicBentoCardSurfaceBrush = Freeze(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)));   // ~7% white over dark acrylic
    private static readonly SolidColorBrush BentoCardBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(16, 255, 255, 255)));           // Whisper 6% hairline
    private static readonly SolidColorBrush AcrylicBentoCardBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)));    // Quiet 8.5% hairline
    private static readonly SolidColorBrush BentoCardHoverBrush = Freeze(new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)));
    private static readonly SolidColorBrush AcrylicBentoCardHoverBrush = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)));
    private static readonly SolidColorBrush QuietChipBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(16, 255, 255, 255)));
    private static readonly SolidColorBrush ActiveChipBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(46, 10, 132, 255)));
    private static readonly SolidColorBrush HairlineDividerBrush = Freeze(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)));

    private bool _showAdvancedAiSettings;
    private string _aiConnTab = "";
    private CancellationTokenSource? _whisperDownloadCts;
    private CancellationTokenSource? _panelLoadCts;
    private long _lastOpenPanelMs;
    private string _lastOpenPanelSig = "";

    // Short-TTL non-blocking snapshots so clicking `···` or switching Settings chips renders in 0ms without spawning storms
    private Radio? _cachedWifiRadio;
    private Radio? _cachedBtRadio;
    private bool _cachedRadioDenied;
    private long _radioCacheTicks;
    private int _cachedBrightness = -2;
    private long _brightnessCacheTicks;
    private AntigravityCliStatus? _cachedAgyStatus;
    private long _agyStatusTicks;
    private CodexStatus? _cachedCodexStatus;
    private long _codexStatusTicks;
    private ClaudeCliStatus? _cachedClaudeStatus;
    private string _cachedClaudeAlias = "";
    private long _claudeStatusTicks;

    private static readonly SolidColorBrush BrushAmber = Freeze(new SolidColorBrush(Color.FromRgb(255, 159, 10)));
    private static readonly SolidColorBrush BrushAmberBg = Freeze(new SolidColorBrush(Color.FromArgb(42, 255, 159, 10)));
    private static readonly SolidColorBrush BrushAmberBorder = Freeze(new SolidColorBrush(Color.FromArgb(130, 255, 159, 10)));

    private void ToggleComputerUseMode(bool? explicitState = null)
    {
        var cfg = _config.Current;
        bool next = explicitState ?? !cfg.ComputerUseMode;
        if (next && !cfg.DesktopControlEnabled)
        {
            cfg.DesktopControlEnabled = true;
        }
        cfg.ComputerUseMode = next;
        _config.Save();
        if (next)
        {
            UiaWorkerHost.PrewarmWorker();
            if (cfg.AiProvider == AiProviderMode.AntigravityCli)
                AntigravityCliClient.PrewarmAsync(cfg.GetEffectiveAntigravityModelId());
        }
        else
        {
            _openSky.ClearOverlay();
        }

        SyncL2ComputerUseVisual();
        UpdateDynamicKeyline();

        if (_state == IslandState.L3 && _currentPanelKey == "AI")
        {
            LoadAiPanel();
        }
        else
        {
            ShowOsd(next ? "已开启电脑操控模式" : "已切回普通对话模式");
        }
    }

    private void SyncL2ComputerUseVisual()
    {
        if (L2ComputerUseBtn == null || L2AiBarBorder == null) return;
        bool on = _config.Current.ComputerUseMode && _config.Current.DesktopControlEnabled;
        L2ComputerUseBtn.Background = on ? BrushAmberBg : QuietChipBgBrush;
        L2ComputerUseBtn.BorderBrush = on ? BrushAmberBorder : BrushCardBorder;
        L2ComputerUseGlyph.Foreground = on ? BrushAmber : BrushTextSecondary;
        L2ComputerUseLabel.Foreground = on ? BrushTextPrimary : BrushTextSecondary;
        L2ComputerUseLabel.FontWeight = on ? FontWeights.SemiBold : FontWeights.Medium;
        L2ComputerUseLabel.Text = on ? "操控中" : "操控";
        L2AiBarBorder.BorderBrush = on ? BrushAmberBorder : Freeze(new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)));
        L2AiPlaceholder.Text = on ? "电脑操控模式 · 说出要执行的任务…" : "问 AI 任何问题…";
    }

    private CancellationToken ResetPanelLoadCts()
    {
        try { _panelLoadCts?.Cancel(); } catch { }
        try { _panelLoadCts?.Dispose(); } catch { }
        _panelLoadCts = new CancellationTokenSource();
        return _panelLoadCts.Token;
    }

    private bool IsAcrylicThemeActive => _config.Current.ThemeMode == GlassThemeMode.Win11Acrylic;
    private Brush CurrentCardSurfaceBrush => IsAcrylicThemeActive ? AcrylicBentoCardSurfaceBrush : BentoCardSurfaceBrush;
    private Brush CurrentCardBorderBrush => IsAcrylicThemeActive ? AcrylicBentoCardBorderBrush : BentoCardBorderBrush;
    private Brush CurrentCardHoverBrush => IsAcrylicThemeActive ? AcrylicBentoCardHoverBrush : BentoCardHoverBrush;

    private void BuildPanelNavigation()
    {
        // Modern minimalist 5-tab top navigation (generous breathing room, zero crowding!)
        (string Key, string Label)[] sections =
        {
            ("AI", "AI"),
            ("音乐", "音乐"),
            ("暂存", "暂存"),
            ("桌面", "桌面"),
            ("设置", "设置")
        };

        PanelNavigation.Children.Clear();
        foreach (var (key, label) in sections)
        {
            var txt = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = BrushTextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var pill = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(13, 4.5, 13, 4.5),
                Child = txt
            };
            var btn = new Button
            {
                Tag = key,
                Content = pill,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Margin = new Thickness(1, 0, 1, 0),
                Cursor = Cursors.Hand
            };
            btn.MouseEnter += (_, _) =>
            {
                if (!IsTopTabActive(key))
                {
                    pill.Background = QuietChipBgBrush;
                    txt.Foreground = BrushTextPrimary;
                }
            };
            btn.MouseLeave += (_, _) =>
            {
                if (!IsTopTabActive(key))
                {
                    pill.Background = Brushes.Transparent;
                    txt.Foreground = BrushTextSecondary;
                }
            };
            btn.Click += (_, _) => OpenPanel(key == "桌面" ? _lastDesktopSubTab : key);
            PanelNavigation.Children.Add(btn);
        }
    }

    private string _lastDesktopSubTab = "控制";

    private bool IsTopTabActive(string tabKey)
    {
        if (string.Equals(tabKey, _currentPanelKey, StringComparison.Ordinal)) return true;
        if (tabKey == "桌面" && _currentPanelKey is "桌面" or "控制" or "快捷" or "消息" or "天气" or "连接")
            return true;
        return false;
    }

    private void UpdatePanelNavigationSelection(bool animateIndicator = true)
    {
        foreach (var btn in PanelNavigation.Children.OfType<Button>())
        {
            string tag = btn.Tag as string ?? "";
            bool active = IsTopTabActive(tag);
            if (btn.Content is Border pill && pill.Child is TextBlock txt)
            {
                pill.Background = Brushes.Transparent;
                pill.BorderBrush = Brushes.Transparent;
                txt.Foreground = active ? BrushTextPrimary : BrushTextSecondary;
                txt.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
        PositionPanelNavIndicator(animateIndicator);
    }

    private void PositionPanelNavIndicator(bool animate)
    {
        if (PanelNavIndicator == null || PanelNavigation == null || PanelNavHost == null) return;
        Button? activeBtn = PanelNavigation.Children.OfType<Button>()
            .FirstOrDefault(b => IsTopTabActive(b.Tag as string ?? ""));

        if (activeBtn == null)
        {
            PanelNavIndicator.Opacity = 0;
            return;
        }

        if (activeBtn.ActualWidth <= 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => PositionPanelNavIndicator(animate: false));
            return;
        }

        Point pos = activeBtn.TranslatePoint(new Point(0, 0), PanelNavHost);
        double targetX = pos.X + 1;
        double targetW = Math.Max(28, activeBtn.ActualWidth - 2);
        bool shouldAnim = animate && SystemParameters.ClientAreaAnimation && PanelNavIndicator.Opacity > 0.5;
        PanelNavIndicator.Opacity = 1.0;

        if (!shouldAnim)
        {
            PanelNavIndicatorSlide.BeginAnimation(TranslateTransform.XProperty, null);
            PanelNavIndicator.BeginAnimation(WidthProperty, null);
            PanelNavIndicatorSlide.X = targetX;
            PanelNavIndicator.Width = targetW;
            return;
        }

        var ease = new System.Windows.Media.Animation.QuinticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        PanelNavIndicatorSlide.BeginAnimation(TranslateTransform.XProperty,
            new System.Windows.Media.Animation.DoubleAnimation(targetX, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        PanelNavIndicator.BeginAnimation(WidthProperty,
            new System.Windows.Media.Animation.DoubleAnimation(targetW, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private void AddDesktopSubNavigationBar(string activeSubKey)
    {
        (string Key, string Label)[] subTabs =
        {
            ("控制", "控制中心"),
            ("消息", "消息"),
            ("天气", "天气")
        };

        var row = new Grid();
        for (int i = 0; i < subTabs.Length; i++)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var well = new Border
        {
            Background = QuietChipBgBrush,
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 10)
        };

        for (int i = 0; i < subTabs.Length; i++)
        {
            var (subKey, subLabel) = subTabs[i];
            bool isSel = string.Equals(activeSubKey, subKey, StringComparison.Ordinal) ||
                         (activeSubKey == "连接" && subKey == "控制") ||
                         (activeSubKey == "快捷" && subKey == "控制");
            var pill = new Border
            {
                Background = isSel ? BrushNavSelected : Brushes.Transparent,
                BorderBrush = isSel ? BrushSegmentActiveBorder : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 5, 6, 5),
                Child = new TextBlock
                {
                    Text = subLabel,
                    FontSize = 11.5,
                    FontWeight = isSel ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = isSel ? BrushTextPrimary : BrushTextSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            var b = new Button
            {
                Content = pill,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Margin = new Thickness(1, 0, 1, 0),
                Cursor = Cursors.Hand
            };
            if (!isSel)
            {
                b.MouseEnter += (_, _) => pill.Background = BrushHoverBg;
                b.MouseLeave += (_, _) => pill.Background = Brushes.Transparent;
            }
            string target = subKey;
            b.Click += (_, _) => OpenPanel(target);
            Grid.SetColumn(b, i);
            row.Children.Add(b);
        }

        well.Child = row;
        well.Margin = new Thickness(0);
        PanelSubNavHost.Children.Clear();
        PanelSubNavHost.Children.Add(well);
        PanelSubNavHost.Visibility = Visibility.Visible;
    }

    private void ClosePanel(bool forceToL1 = false)
    {
        if (_state != IslandState.L3) return;
        _lastPanelInteractionMs = Environment.TickCount64;
        try { _panelLoadCts?.Cancel(); } catch { }
        _isPanelPinned = false;
        UpdatePanelPinVisual();
        StopAudioVisualizer();
        StopAiThinkingDotsAnimation();
        DismissAiPopoverIfOpen();
        _enterL2Timer.Stop();
        _panelGeneration++;
        _currentPanelKey = "";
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
        PanelInlineToast.Visibility = Visibility.Collapsed;
        if (forceToL1)
        {
            _suppressHoverUntilLeave = _isPointerOver;
            _state = IslandState.L1;
        }
        else
        {
            _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
        }
        UpdatePanelNavigationSelection();
        ComputeAndAnimateState();
    }

    private void AnimatePanelEntrance(UIElement target, TranslateTransform slide)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            target.BeginAnimation(OpacityProperty, null);
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            target.Opacity = 1.0;
            slide.Y = 0.0;
            return;
        }
        var ease = new System.Windows.Media.Animation.QuinticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        target.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(5.0, 0.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
    }

    private async void OpenPanel(string key, bool forceReload = false)
    {
        _sessionSnoozed = false;
        if (key == "媒体") key = "音乐";
        if (key == "应用") key = "控制";
        if (key == "桌面") key = _lastDesktopSubTab;
        if (key is "控制" or "消息" or "天气") _lastDesktopSubTab = key;

        long nowMs = Environment.TickCount64;
        _lastPanelInteractionMs = nowMs;
        string openSig = key == "设置"
            ? $"设置|{_settingsSubTab}|{_aiConnTab}|{_config.Current.AiProvider}|{_config.Current.AntigravityModel}|{_config.Current.AiThinkingEffort}|{_config.Current.ClaudeCliModel}|{_config.Current.CodexModel}|{_config.Current.ThemeMode}|{_showAdvancedAiSettings}"
            : key;
        if (!forceReload && _state == IslandState.L3 &&
            string.Equals(_lastOpenPanelSig, openSig, StringComparison.Ordinal) &&
            nowMs - _lastOpenPanelMs < 90)
        {
            return;
        }
        _lastOpenPanelMs = nowMs;
        _lastOpenPanelSig = openSig;

        if (key != "音乐") StopAudioVisualizer();
        if (key != "AI") { StopAiThinkingDotsAnimation(); DismissAiPopoverIfOpen(); }

        _enterL2Timer.Stop();
        _leaveL2Timer.Stop();
        _messageDismissTimer.Stop();
        _activeMessage = null;
        PanelInlineToast.Visibility = Visibility.Collapsed;

        bool wasL3 = _state == IslandState.L3;
        bool panelSwitched = !string.Equals(_currentPanelKey, key, StringComparison.Ordinal);
        _state = IslandState.L3;
        _currentPanelKey = key;
        int gen = ++_panelGeneration;
        CancellationToken panelCt = ResetPanelLoadCts();

        UpdatePanelNavigationSelection(animateIndicator: wasL3);

        // AI panel uses FullHeightPanelHost (sticky header + scrollable history + sticky bottom composer)
        bool isFullHeight = key == "AI";
        PanelScroll.Visibility = isFullHeight ? Visibility.Collapsed : Visibility.Visible;
        FullHeightPanelHost.Visibility = isFullHeight ? Visibility.Visible : Visibility.Collapsed;
        PanelContent.Children.Clear();
        FullHeightPanelHost.Children.Clear();
        PanelSubNavHost.Children.Clear();
        PanelSubNavHost.Visibility = Visibility.Collapsed;
        PanelScroll.ScrollToTop();

        if (!wasL3)
        {
            ComputeAndAnimateState();
        }
        else
        {
            UpdateDynamicKeyline();
        }

        if (panelSwitched || !wasL3)
        {
            if (isFullHeight) AnimatePanelEntrance(FullHeightPanelHost, FullHeightSlide);
            else AnimatePanelEntrance(PanelContent, PanelContentSlide);
        }

        try
        {
            switch (key)
            {
                case "AI": LoadAiPanel(); break;
                case "控制":
                case "快捷":
                    AddDesktopSubNavigationBar("控制");
                    LoadControlCenterPanel(panelCt);
                    break;
                case "暂存": LoadFileShelfPanel(); break;
                case "音乐": LoadMusicPanel(); break;
                case "消息":
                    AddDesktopSubNavigationBar("消息");
                    await LoadMessagesPanelAsync();
                    break;
                case "天气":
                    LoadWeatherPanel();
                    break;
                case "连接":
                    AddDesktopSubNavigationBar("控制");
                    await LoadConnectivityPanelAsync();
                    break;
                case "设置": LoadSettingsPanel(panelCt); break;
            }
        }
        catch (Exception ex)
        {
            if (gen == _panelGeneration)
            {
                PanelScroll.Visibility = Visibility.Visible;
                FullHeightPanelHost.Visibility = Visibility.Collapsed;
                PanelContent.Children.Clear();
                PanelContent.Children.Add(new TextBlock
                {
                    Text = $"面板加载失败：{ex.Message}",
                    Foreground = BrushDanger,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 6, 4, 12)
                });
            }
        }
    }

    private Border CreateGlassCard(UIElement child, Thickness? padding = null)
    {
        // Concentric with L3 28px outer corner - 14px host margin = 14px inner card corner
        return new Border
        {
            Background = CurrentCardSurfaceBrush,
            BorderBrush = CurrentCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = padding ?? new Thickness(14),
            Margin = new Thickness(0, 0, 0, 10),
            Child = child
        };
    }

    private (Grid Host, TextBox Box) CreatePlaceholderTextBox(
        string initialText,
        string placeholder,
        double height = 34,
        double fontSize = 12.5,
        string? tooltip = null,
        Thickness? margin = null)
    {
        var box = new TextBox
        {
            Text = initialText,
            Height = height,
            FontSize = fontSize,
            ToolTip = string.IsNullOrWhiteSpace(tooltip) ? placeholder : tooltip
        };
        box.GotFocus += (_, _) => Activate();

        var ph = new TextBlock
        {
            Text = placeholder,
            Foreground = Freeze(new SolidColorBrush(Color.FromRgb(142, 142, 152))),
            FontSize = fontSize,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 10, 0),
            IsHitTestVisible = false,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = string.IsNullOrEmpty(initialText) ? Visibility.Visible : Visibility.Collapsed
        };
        box.TextChanged += (_, _) => ph.Visibility = string.IsNullOrEmpty(box.Text) ? Visibility.Visible : Visibility.Collapsed;

        var host = new Grid { Margin = margin ?? new Thickness(0) };
        host.Children.Add(box);
        host.Children.Add(ph);
        return (host, box);
    }

    private static Border CreateIosIconBadge(string glyph, Color color, double size = 26, double glyphSize = 12.5, bool solidFill = false)
    {
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.28),
            Background = solidFill
                ? Freeze(new SolidColorBrush(color))
                : Freeze(new SolidColorBrush(Color.FromArgb(46, color.R, color.G, color.B))),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = IconFontFamily,
                FontSize = glyphSize,
                Foreground = solidFill ? Brushes.White : Freeze(new SolidColorBrush(color)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static TextBlock CreateSectionHeader(string title) => new()
    {
        Text = title,
        Foreground = BrushTextSecondary,
        FontSize = 11.5,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(10, 4, 0, 6)
    };

    private static Button CreateListRowButton(string text, string? tooltip = null)
    {
        var label = new TextBlock { Text = text, Foreground = BrushTextPrimary, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        var surface = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(9), Padding = new Thickness(10, 8, 10, 8), Child = label };
        var btn = new Button
        {
            Content = surface,
            ToolTip = string.IsNullOrWhiteSpace(tooltip) ? null : tooltip,
            Background = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 2),
            BorderThickness = new Thickness(0)
        };
        btn.MouseEnter += (_, _) => surface.Background = BrushHoverBg;
        btn.MouseLeave += (_, _) => surface.Background = Brushes.Transparent;
        return btn;
    }

    private static StackPanel CreateIconLabel(string glyph, string text, double fontSize = 12.5, Brush? foreground = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = IconFontFamily,
            FontSize = fontSize,
            Foreground = foreground ?? BrushTextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        sp.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = foreground ?? BrushTextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        });
        return sp;
    }

    private static TextBlock CreateTabularValueText(string text, double fontSize, Brush? foreground = null, FontWeight? weight = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            Foreground = foreground ?? BrushTextSecondary,
            FontSize = fontSize,
            FontWeight = weight ?? FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }

}
