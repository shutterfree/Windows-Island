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
using Island.Services;
using Island.Services.OpenSky;

namespace Island;

public partial class MainWindow
{
    // ==================== 6. 设置面板（4 纯应用偏好分页：外观 | AI · MCP | 邮箱 | 通知与通用） ====================
    private string _settingsSubTab = "appearance";
    private UpdateCheckResult? _lastUpdateCheck;
    private bool _isCheckingUpdate;
    private bool _isDownloadingUpdate;
    private double _updateDownloadProgress;
    private string _updateStatusMessage = "";
    private bool _editingUpdateRepo;
    private CancellationTokenSource? _updateDownloadCts;

    private void OpenSettingsUpdateSection()
    {
        _settingsSubTab = "notify";
        OpenPanel("设置");
        Activate();
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            try { PanelScroll.ScrollToEnd(); } catch { }
        });
    }

    private void CancelUpdateDownload()
    {
        try { _updateDownloadCts?.Cancel(); } catch { }
        try { _updateDownloadCts?.Dispose(); } catch { }
        _updateDownloadCts = null;
    }

    private void RefreshSettingsNotifyIfVisible()
    {
        if (_state == IslandState.L3 && _currentPanelKey == "设置" && _settingsSubTab == "notify")
            OpenPanel("设置");
    }

    private async Task TriggerManualUpdateCheckAsync()
    {
        if (_isCheckingUpdate || _isDownloadingUpdate) return;
        _isCheckingUpdate = true;
        _updateStatusMessage = "正在连接 GitHub 检查最新版本…";
        RefreshSettingsNotifyIfVisible();

        try
        {
            var result = await AppUpdateService.CheckForUpdateAsync(_config.Current.UpdateGitHubRepo);
            _lastUpdateCheck = result;
            _updateStatusMessage = result.Message;
            if (result.Success)
            {
                _config.Current.LastUpdateCheckUnixUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                _config.Save();
            }
        }
        finally
        {
            _isCheckingUpdate = false;
            RefreshSettingsNotifyIfVisible();
        }
    }

    private async Task StartUpdateDownloadAsync(UpdateReleaseInfo release)
    {
        if (_isDownloadingUpdate) return;
        CancelUpdateDownload();
        var cts = new CancellationTokenSource();
        _updateDownloadCts = cts;
        _isDownloadingUpdate = true;
        _updateDownloadProgress = 0.02;
        _updateStatusMessage = $"准备下载 {release.TagName}…";
        RefreshSettingsNotifyIfVisible();

        try
        {
            var apply = await AppUpdateService.DownloadAndApplyUpdateAsync(
                release,
                (ratio, status) => _ = Dispatcher.BeginInvoke(() =>
                {
                    _updateDownloadProgress = Math.Clamp(ratio, 0.0, 1.0);
                    _updateStatusMessage = status;
                    if (_updateProgressBarRef != null) _updateProgressBarRef.Value = _updateDownloadProgress * 100.0;
                    if (_updateStatusTextRef != null) _updateStatusTextRef.Text = status;
                }),
                cts.Token);

            _updateStatusMessage = apply.Message;
            if (apply.Success && apply.NeedsShutdown)
            {
                _updateDownloadProgress = 1.0;
                if (_updateProgressBarRef != null) _updateProgressBarRef.Value = 100.0;
                if (_updateStatusTextRef != null) _updateStatusTextRef.Text = apply.Message;
                await Task.Delay(350);
                Application.Current.Shutdown();
                return;
            }
        }
        finally
        {
            _isDownloadingUpdate = false;
            if (ReferenceEquals(_updateDownloadCts, cts))
                _updateDownloadCts = null;
            cts.Dispose();
            RefreshSettingsNotifyIfVisible();
        }
    }

    private ProgressBar? _updateProgressBarRef;
    private TextBlock? _updateStatusTextRef;

    private static Border CreateSettingsDivider() => new()
    {
        Height = 0.75,
        Background = Freeze(new SolidColorBrush(Color.FromArgb(26, 255, 255, 255))),
        Margin = new Thickness(37, 0.5, 0, 0.5)
    };

    private void AddSettingsSubNavigationBar()
    {
        if (_settingsSubTab == "system") _settingsSubTab = "notify";

        (string Key, string Label)[] tabs =
        {
            ("appearance", "外观"),
            ("ai", "AI · MCP"),
            ("mail", "邮箱"),
            ("notify", "通知与通用")
        };

        var row = new Grid();
        for (int i = 0; i < tabs.Length; i++)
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

        for (int i = 0; i < tabs.Length; i++)
        {
            var (subKey, subLabel) = tabs[i];
            bool isSel = string.Equals(_settingsSubTab, subKey, StringComparison.Ordinal);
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
            string captured = subKey;
            b.Click += (_, _) => { _settingsSubTab = captured; OpenPanel("设置"); };
            Grid.SetColumn(b, i);
            row.Children.Add(b);
        }

        well.Child = row;
        well.Margin = new Thickness(0);
        PanelSubNavHost.Children.Clear();
        PanelSubNavHost.Children.Add(well);
        PanelSubNavHost.Visibility = Visibility.Visible;
    }

    private void LoadSettingsPanel(CancellationToken panelCt = default)
    {
        AddSettingsSubNavigationBar();

        switch (_settingsSubTab)
        {
            case "ai":
                LoadSettingsAiMcpSubTab(panelCt);
                break;
            case "mail":
                LoadSettingsMailSubTab();
                break;
            case "notify":
                LoadSettingsNotifySubTab();
                break;
            default:
                LoadSettingsAppearanceSubTab();
                break;
        }
    }

    private void LoadSettingsAppearanceSubTab()
    {
        PanelContent.Children.Add(CreateSectionHeader("材质"));
        var glassStack = new StackPanel();
        var segWell = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(36, 120, 120, 128))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(3)
        };
        var modeGrid = new Grid();
        for (int i = 0; i < 2; i++)
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        (GlassThemeMode Mode, string Label)[] modes =
        {
            (GlassThemeMode.PureBlack, "纯黑"),
            (GlassThemeMode.Win11Acrylic, "毛玻璃")
        };
        var modeButtons = new List<(GlassThemeMode Mode, Button Btn)>();
        void SyncModeButtons()
        {
            foreach (var (m, b) in modeButtons)
            {
                bool sel = _config.Current.ThemeMode == m;
                b.FontWeight = sel ? FontWeights.SemiBold : FontWeights.Normal;
                b.Background = sel ? BrushNavSelected : Brushes.Transparent;
                b.BorderBrush = sel ? BrushSegmentActiveBorder : Brushes.Transparent;
                b.Foreground = sel ? BrushTextPrimary : BrushTextSecondary;
            }
        }

        for (int i = 0; i < modes.Length; i++)
        {
            var (mode, label) = modes[i];
            var btn = new Button { Content = label, Height = 30, FontSize = 12, Margin = new Thickness(1, 0, 1, 0) };
            btn.Click += (_, _) =>
            {
                if (_config.Current.ThemeMode == mode) return;
                _config.Current.ThemeMode = mode;
                _config.Save();
                SyncModeButtons();
                ApplyGlassThemeSettings();
                OpenPanel("设置");
            };
            modeButtons.Add((mode, btn));
            Grid.SetColumn(btn, i);
            modeGrid.Children.Add(btn);
        }
        SyncModeButtons();
        segWell.Child = modeGrid;
        glassStack.Children.Add(segWell);

        var glassCard = CreateGlassCard(glassStack, new Thickness(12, 8, 12, 8));
        glassCard.Margin = new Thickness(0, 0, 0, 6);
        PanelContent.Children.Add(glassCard);

        PanelContent.Children.Add(CreateSectionHeader("显示与隐藏"));
        var visStack = new StackPanel();
        visStack.Children.Add(CreateToggleRow("自动隐藏", () => _config.Current.AutoHideEnabled, v =>
        {
            _config.Current.AutoHideEnabled = v;
            _config.Save();
            UpdateAutoHideVisibility();
        }, "\uED1A", Color.FromRgb(167, 139, 250)));
        visStack.Children.Add(CreateSettingsDivider());
        visStack.Children.Add(CreateToggleRow("截屏与录屏时隐藏", () => _config.Current.HideFromCapture, v =>
        {
            _config.Current.HideFromCapture = v;
            _config.Save();
            ApplyGlassThemeSettings();
        }, "\uE722", Color.FromRgb(100, 116, 139)));
        visStack.Children.Add(CreateSettingsDivider());
        visStack.Children.Add(CreateToggleRow("全屏时自动隐藏", () => _config.Current.FullScreenHide, v =>
        {
            _config.Current.FullScreenHide = v;
            _config.Save();
            _ = OnSystemTickAsync();
        }, "\uE740", Color.FromRgb(94, 92, 230)));
        visStack.Children.Add(CreateSettingsDivider());

        var hoverSliderStyle = (Style)FindResource("AppleSliderStyle");
        var hoverValTxt = CreateTabularValueText($"{Math.Clamp(_config.Current.HoverDelayMs, 0, 350)} ms", 11.5);
        var hoverHeader = new Grid { Margin = new Thickness(2, 4, 2, 1) };
        hoverHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hoverHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hoverHeader.Children.Add(new TextBlock { Text = "悬停延迟", Foreground = BrushTextPrimary, FontSize = 12.5 });
        Grid.SetColumn(hoverValTxt, 1);
        hoverHeader.Children.Add(hoverValTxt);
        var hoverSlider = new Slider
        {
            Style = hoverSliderStyle,
            Minimum = 0,
            Maximum = 350,
            TickFrequency = 10,
            IsSnapToTickEnabled = true,
            Value = Math.Clamp(_config.Current.HoverDelayMs, 0, 350),
            Margin = new Thickness(0, 0, 0, 2)
        };
        hoverSlider.ValueChanged += (_, e) =>
        {
            _config.Current.HoverDelayMs = (int)Math.Round(e.NewValue);
            hoverValTxt.Text = $"{_config.Current.HoverDelayMs} ms";
        };
        hoverSlider.PreviewMouseLeftButtonUp += (_, _) => _config.Save();
        visStack.Children.Add(hoverHeader);
        visStack.Children.Add(hoverSlider);
        PanelContent.Children.Add(CreateGlassCard(visStack, new Thickness(12, 6, 12, 6)));

        PanelContent.Children.Add(CreateSectionHeader("位置"));
        var displayStack = new StackPanel();
        var screens = NativeDesktopUtil.GetAllMonitors();
        var screenWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

        void AddScreenBtn(string deviceName, string label)
        {
            bool sel = string.Equals(_config.Current.PreferredMonitor, deviceName, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Content = label,
                FontSize = 11.2,
                Background = sel ? BrushNavSelected : BrushCardBg,
                BorderBrush = sel ? BrushTextSecondary : BrushCardBorder,
                Padding = new Thickness(10, 4.5, 10, 4.5),
                Margin = new Thickness(0, 0, 6, 6)
            };
            btn.Click += (_, _) =>
            {
                _config.Current.PreferredMonitor = deviceName;
                _config.Save();
                PositionHost();
                OpenPanel("设置");
            };
            screenWrap.Children.Add(btn);
        }

        AddScreenBtn("", "主屏");
        for (int i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            AddScreenBtn(s.DeviceName, $"屏幕 {i + 1} · {s.Bounds.Width}×{s.Bounds.Height}");
        }
        displayStack.Children.Add(screenWrap);

        var posSliderStyle = (Style)FindResource("AppleSliderStyle");

        var topValTxt = CreateTabularValueText($"{_config.Current.TopOffsetPx:F0} px", 12);
        var topHeader = new Grid { Margin = new Thickness(0, 2, 0, 3) };
        topHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topHeader.Children.Add(new TextBlock { Text = "顶部距离", Foreground = BrushTextPrimary, FontSize = 12.5 });
        Grid.SetColumn(topValTxt, 1);
        topHeader.Children.Add(topValTxt);
        var topSlider = new Slider { Style = posSliderStyle, Minimum = 0, Maximum = 40, Value = Math.Clamp(_config.Current.TopOffsetPx, 0, 40), Margin = new Thickness(0, 0, 0, 8) };
        topSlider.ValueChanged += (_, e) => { _config.Current.TopOffsetPx = Math.Round(e.NewValue); topValTxt.Text = $"{_config.Current.TopOffsetPx:F0} px"; PositionHost(); };
        topSlider.PreviewMouseLeftButtonUp += (_, _) => _config.Save();
        displayStack.Children.Add(topHeader);
        displayStack.Children.Add(topSlider);

        var horizValTxt = CreateTabularValueText($"{_config.Current.HorizontalOffsetPx:+#;-#;0} px", 12);
        var horizHeader = new Grid { Margin = new Thickness(0, 2, 0, 3) };
        horizHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        horizHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        horizHeader.Children.Add(new TextBlock { Text = "水平偏移", Foreground = BrushTextPrimary, FontSize = 12.5 });
        Grid.SetColumn(horizValTxt, 1);
        horizHeader.Children.Add(horizValTxt);
        var horizSlider = new Slider { Style = posSliderStyle, Minimum = -300, Maximum = 300, Value = Math.Clamp(_config.Current.HorizontalOffsetPx, -300, 300), Margin = new Thickness(0, 0, 0, 8) };
        horizSlider.ValueChanged += (_, e) => { _config.Current.HorizontalOffsetPx = Math.Round(e.NewValue); horizValTxt.Text = $"{_config.Current.HorizontalOffsetPx:+#;-#;0} px"; PositionHost(); };
        horizSlider.PreviewMouseLeftButtonUp += (_, _) => _config.Save();
        displayStack.Children.Add(horizHeader);
        displayStack.Children.Add(horizSlider);

        var resetPosBtn = new Button { Content = "居中重置", FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), HorizontalAlignment = HorizontalAlignment.Left };
        resetPosBtn.Click += (_, _) => { _config.Current.TopOffsetPx = 4; _config.Current.HorizontalOffsetPx = 0; _config.Save(); PositionHost(); OpenPanel("设置"); };
        displayStack.Children.Add(resetPosBtn);
        PanelContent.Children.Add(CreateGlassCard(displayStack, new Thickness(13, 11, 13, 11)));
    }

    private (Grid Host, PasswordBox Box, TextBlock Placeholder) CreateMaskedSecretBox(string placeholderText, double height = 32)
    {
        var box = new PasswordBox
        {
            Height = height,
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Freeze(new SolidColorBrush(Color.FromArgb(44, 255, 255, 255))),
            Foreground = BrushTextPrimary,
            CaretBrush = BrushTextPrimary,
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 0, 10, 0)
        };
        var ph = new TextBlock
        {
            Text = placeholderText,
            Foreground = BrushTextSecondary,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 10, 0),
            IsHitTestVisible = false,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        box.PasswordChanged += (_, _) => ph.Visibility = string.IsNullOrEmpty(box.Password) ? Visibility.Visible : Visibility.Collapsed;
        box.GotFocus += (_, _) => Activate();
        var host = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        host.Children.Add(box);
        host.Children.Add(ph);
        return (host, box, ph);
    }

    private void LoadSettingsAiMcpSubTab(CancellationToken panelCt = default)
    {
        int gen = _panelGeneration;
        var cfg = _config.Current;

        if (string.IsNullOrEmpty(_aiConnTab))
        {
            _aiConnTab = cfg.AiProvider switch
            {
                AiProviderMode.AntigravityCli => "antigravity",
                AiProviderMode.ChatGptCodex => "chatgpt",
                AiProviderMode.ClaudeCli or AiProviderMode.ClaudeApi => "claude",
                AiProviderMode.GeminiApi => "gemini",
                _ => "local"
            };
        }

        // ==================== Card 1: Clean 5-Way AI Connection ====================
        PanelContent.Children.Add(CreateSectionHeader($"连接模型 · 当前：{cfg.GetActiveModelLabel()}"));
        var connCardStack = new StackPanel();

        var tabWell = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(34, 120, 120, 128))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var tabGrid = new Grid();
        (string Key, string Label, bool IsActiveProvider)[] connTabs =
        {
            ("antigravity", "反重力", cfg.AiProvider == AiProviderMode.AntigravityCli),
            ("chatgpt", "ChatGPT", cfg.AiProvider == AiProviderMode.ChatGptCodex),
            ("claude", "Claude", cfg.AiProvider is AiProviderMode.ClaudeCli or AiProviderMode.ClaudeApi),
            ("gemini", "Gemini", cfg.AiProvider == AiProviderMode.GeminiApi),
            ("local", "更多", cfg.AiProvider is AiProviderMode.LocalOllama or AiProviderMode.CustomOpenAi)
        };
        for (int i = 0; i < connTabs.Length; i++)
            tabGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < connTabs.Length; i++)
        {
            var (tKey, tLabel, activeProv) = connTabs[i];
            bool sel = string.Equals(_aiConnTab, tKey, StringComparison.Ordinal);
            var contentSp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            if (activeProv)
                contentSp.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = BrushWeChat, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center });
            contentSp.Children.Add(new TextBlock
            {
                Text = tLabel,
                FontSize = 11.2,
                FontWeight = sel ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = sel ? BrushTextPrimary : BrushTextSecondary
            });

            var btn = new Button
            {
                Content = contentSp,
                Height = 28,
                Background = sel ? BrushNavSelected : Brushes.Transparent,
                BorderBrush = sel ? BrushSegmentActiveBorder : Brushes.Transparent,
                Padding = new Thickness(2, 0, 2, 0),
                Margin = new Thickness(1, 0, 1, 0)
            };
            string captured = tKey;
            btn.Click += (_, _) => { _aiConnTab = captured; OpenPanel("设置"); };
            Grid.SetColumn(btn, i);
            tabGrid.Children.Add(btn);
        }
        tabWell.Child = tabGrid;
        connCardStack.Children.Add(tabWell);

        var connBody = new StackPanel();
        if (_aiConnTab == "antigravity")
        {
            var agyStatusTxt = new TextBlock { Text = "正在检测本机反重力（agy.exe）…", Foreground = BrushTextSecondary, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 8) };
            connBody.Children.Add(agyStatusTxt);

            var curatedWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            string activeAgyFam = AntigravityCliClient.ExtractBaseModelFamily(cfg.AntigravityModel);
            var curatedFamSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (famId, famLabel, _, _) in AntigravityCliClient.CuratedModelFamilies)
            {
                curatedFamSet.Add(famId);
                string capturedFam = famId;
                bool selM = cfg.AiProvider == AiProviderMode.AntigravityCli &&
                            string.Equals(activeAgyFam, capturedFam, StringComparison.OrdinalIgnoreCase);
                var chip = new Button
                {
                    Content = famLabel,
                    FontSize = 10.8,
                    Background = selM ? ActiveChipBgBrush : QuietChipBgBrush,
                    BorderBrush = selM ? BrushAccent : Brushes.Transparent,
                    Padding = new Thickness(8, 3.5, 8, 3.5),
                    Margin = new Thickness(0, 0, 5, 4)
                };
                chip.Click += (_, _) =>
                {
                    cfg.AntigravityModel = AntigravityCliClient.ApplyThinkingEffort(capturedFam, cfg.AiThinkingEffort);
                    cfg.AiProvider = AiProviderMode.AntigravityCli;
                    _config.Save();
                    OpenPanel("设置");
                    ShowPanelInlineToast($"已切换为 {cfg.GetActiveModelLabel()}");
                };
                curatedWrap.Children.Add(chip);
            }
            connBody.Children.Add(curatedWrap);

            var moreModelsToggle = new Button
            {
                Content = "全部模型 ▸",
                FontSize = 10.5,
                Foreground = BrushTextSecondary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2, 1, 6, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed
            };
            var extraModelsWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
            moreModelsToggle.Click += (_, _) =>
            {
                bool show = extraModelsWrap.Visibility != Visibility.Visible;
                extraModelsWrap.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                moreModelsToggle.Content = show ? "收起全部模型 ▾" : "全部模型 ▸";
            };
            connBody.Children.Add(moreModelsToggle);
            connBody.Children.Add(extraModelsWrap);

            var agyActRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
            var useAgyBtn = new Button { Content = "启用本地反重力", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 6, 4) };
            useAgyBtn.Click += (_, _) =>
            {
                cfg.AntigravityModel = AntigravityCliClient.ApplyThinkingEffort(
                    string.IsNullOrWhiteSpace(cfg.AntigravityModel) ? AntigravityCliClient.DefaultModelId : cfg.AntigravityModel,
                    cfg.AiThinkingEffort);
                cfg.AiProvider = AiProviderMode.AntigravityCli;
                _config.Save();
                OpenPanel("设置");
                ShowPanelInlineToast($"已启用 {cfg.GetActiveModelLabel()}");
            };
            var loginAgyBtn = new Button { Content = "登录反重力", FontSize = 11, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 4) };
            loginAgyBtn.Click += (_, _) =>
            {
                if (AntigravityCliClient.LaunchLogin())
                    ShowPanelInlineToast("已打开反重力登录窗口，完成后点「重新检测」");
                else
                    ShowPanelInlineToast("未检测到本机 agy.exe，请先安装 Antigravity CLI");
            };
            var refreshAgyBtn = new Button { Content = "重新检测", FontSize = 11, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 4) };
            refreshAgyBtn.Click += (_, _) => { _agyStatusTicks = 0; _cachedAgyStatus = null; OpenPanel("设置", forceReload: true); };

            agyActRow.Children.Add(useAgyBtn);
            agyActRow.Children.Add(loginAgyBtn);
            agyActRow.Children.Add(refreshAgyBtn);
            connBody.Children.Add(agyActRow);

            void ApplyAgyStatus(AntigravityCliStatus st)
            {
                if (gen != _panelGeneration) return;
                agyStatusTxt.Text = st.StatusText;
                agyStatusTxt.Foreground = st.LoggedIn ? BrushWeChat : BrushTextSecondary;
                loginAgyBtn.Content = st.LoggedIn ? "重新登录" : "登录反重力";

                var seenExtraFams = new HashSet<string>(curatedFamSet, StringComparer.OrdinalIgnoreCase);
                var extras = new List<(string FamId, string Label)>();
                foreach (var m in st.Models)
                {
                    string fam = AntigravityCliClient.ExtractBaseModelFamily(m.Id);
                    if (seenExtraFams.Add(fam))
                        extras.Add((fam, AntigravityCliClient.FormatFamilyDisplayName(fam)));
                }
                extraModelsWrap.Children.Clear();
                if (extras.Count > 0)
                {
                    moreModelsToggle.Visibility = Visibility.Visible;
                    foreach (var (famId, famLabel) in extras)
                    {
                        string capturedFam = famId;
                        bool selM = cfg.AiProvider == AiProviderMode.AntigravityCli &&
                                    string.Equals(AntigravityCliClient.ExtractBaseModelFamily(cfg.AntigravityModel), capturedFam, StringComparison.OrdinalIgnoreCase);
                        var chip = new Button
                        {
                            Content = famLabel,
                            FontSize = 10.4,
                            Background = selM ? ActiveChipBgBrush : QuietChipBgBrush,
                            BorderBrush = selM ? BrushAccent : Brushes.Transparent,
                            Padding = new Thickness(7, 3, 7, 3),
                            Margin = new Thickness(0, 0, 5, 4)
                        };
                        chip.Click += (_, _) =>
                        {
                            cfg.AntigravityModel = AntigravityCliClient.ApplyThinkingEffort(capturedFam, cfg.AiThinkingEffort);
                            cfg.AiProvider = AiProviderMode.AntigravityCli;
                            _config.Save();
                            OpenPanel("设置", forceReload: true);
                            ShowPanelInlineToast($"已切换为 {cfg.GetActiveModelLabel()}");
                        };
                        extraModelsWrap.Children.Add(chip);
                    }
                }
            }

            if (_cachedAgyStatus != null && Environment.TickCount64 - _agyStatusTicks < 60_000)
            {
                ApplyAgyStatus(_cachedAgyStatus);
            }
            else
            {
                _ = Task.Run(() => AntigravityCliClient.CheckStatusAsync(panelCt), panelCt).ContinueWith(t =>
                {
                    if (t.IsFaulted || t.IsCanceled || panelCt.IsCancellationRequested) return;
                    _cachedAgyStatus = t.Result;
                    _agyStatusTicks = Environment.TickCount64;
                    _ = Dispatcher.BeginInvoke(() => ApplyAgyStatus(t.Result));
                }, TaskScheduler.Default);
            }
        }
        else if (_aiConnTab == "chatgpt")
        {
            var statusTxt = new TextBlock { Text = "正在检测本机 Codex 登录状态…", Foreground = BrushTextSecondary, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 8) };
            connBody.Children.Add(statusTxt);

            var modelsWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            connBody.Children.Add(modelsWrap);

            var actionRow = new WrapPanel();
            var loginBtn = new Button { Content = "用 ChatGPT 登录", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 6, 4) };
            loginBtn.Click += (_, _) =>
            {
                if (CodexAppServerClient.LaunchBrowserLogin())
                    ShowPanelInlineToast("已打开浏览器登录，完成后点「重新检测」");
                else
                    ShowPanelInlineToast("请先安装 Codex CLI：npm i -g @openai/codex");
            };
            var useBtn = new Button { Content = "启用 ChatGPT", FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), Margin = new Thickness(0, 0, 6, 4) };
            useBtn.Click += (_, _) =>
            {
                cfg.AiProvider = AiProviderMode.ChatGptCodex;
                _config.Save();
                OpenPanel("设置");
                ShowPanelInlineToast("已切换为 ChatGPT");
            };
            var copyInstallBtn = new Button { Content = "复制安装命令", FontSize = 11, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 4), Visibility = Visibility.Collapsed };
            copyInstallBtn.Click += (_, _) => { try { Clipboard.SetText("npm install -g @openai/codex"); ShowPanelInlineToast("已复制安装命令"); } catch { } };
            var refreshBtn = new Button { Content = "重新检测", FontSize = 11, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 4) };
            refreshBtn.Click += (_, _) => { _codexStatusTicks = 0; _cachedCodexStatus = null; OpenPanel("设置", forceReload: true); };

            actionRow.Children.Add(loginBtn);
            actionRow.Children.Add(useBtn);
            actionRow.Children.Add(copyInstallBtn);
            actionRow.Children.Add(refreshBtn);
            connBody.Children.Add(actionRow);

            void ApplyCodexStatus(CodexStatus st)
            {
                if (gen != _panelGeneration) return;
                statusTxt.Text = st.StatusText;
                statusTxt.Foreground = st.LoggedIn ? BrushWeChat : BrushTextSecondary;
                copyInstallBtn.Visibility = st.Installed ? Visibility.Collapsed : Visibility.Visible;
                loginBtn.Content = st.LoggedIn ? "重新登录" : "用 ChatGPT 登录";
                if (st.LoggedIn)
                {
                    useBtn.Background = BrushAccentFill;
                    useBtn.Foreground = Brushes.White;
                    useBtn.FontWeight = FontWeights.SemiBold;
                    loginBtn.Background = QuietChipBgBrush;
                    loginBtn.Foreground = BrushTextPrimary;
                    loginBtn.FontWeight = FontWeights.Normal;
                }
                modelsWrap.Children.Clear();
                foreach (string m in st.Models.Take(6))
                {
                    string modelId = m;
                    bool selM = string.Equals(cfg.CodexModel, modelId, StringComparison.OrdinalIgnoreCase);
                    var chip = new Button
                    {
                        Content = modelId,
                        FontSize = 10.8,
                        Background = selM ? ActiveChipBgBrush : QuietChipBgBrush,
                        BorderBrush = selM ? BrushAccent : Brushes.Transparent,
                        Padding = new Thickness(8, 3.5, 8, 3.5),
                        Margin = new Thickness(0, 0, 5, 4)
                    };
                    chip.Click += (_, _) =>
                    {
                        cfg.CodexModel = modelId;
                        cfg.AiProvider = AiProviderMode.ChatGptCodex;
                        _config.Save();
                        OpenPanel("设置", forceReload: true);
                    };
                    modelsWrap.Children.Add(chip);
                }
            }

            if (_cachedCodexStatus != null && Environment.TickCount64 - _codexStatusTicks < 60_000)
            {
                ApplyCodexStatus(_cachedCodexStatus);
            }
            else
            {
                _ = Task.Run(() => CodexAppServerClient.CheckStatusAsync(panelCt), panelCt).ContinueWith(t =>
                {
                    if (t.IsFaulted || t.IsCanceled || panelCt.IsCancellationRequested) return;
                    _cachedCodexStatus = t.Result;
                    _codexStatusTicks = Environment.TickCount64;
                    _ = Dispatcher.BeginInvoke(() => ApplyCodexStatus(t.Result));
                }, TaskScheduler.Default);
            }
        }
        else if (_aiConnTab == "claude")
        {
            // Mode A: Local Claude Account (OAuth via installed claude CLI)
            var cliStatusTxt = new TextBlock { Text = "正在检测本机 Claude 账号…", Foreground = BrushTextSecondary, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 6) };
            connBody.Children.Add(cliStatusTxt);

            var proxySwitchBtn = new Button
            {
                Content = "改用「反重力」直连真 Claude 5.5 / Gemini 4 →",
                FontSize = 11,
                Background = ActiveChipBgBrush,
                BorderBrush = BrushAccent,
                Foreground = BrushTextPrimary,
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 0, 7),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed
            };
            proxySwitchBtn.Click += (_, _) => { _aiConnTab = "antigravity"; OpenPanel("设置"); };
            connBody.Children.Add(proxySwitchBtn);

            var aliasWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
            foreach (var (alias, label) in new[] { ("sonnet", "Sonnet（推荐）"), ("opus", "Opus"), ("haiku", "Haiku") })
            {
                string a = alias;
                bool selA = cfg.AiProvider == AiProviderMode.ClaudeCli && string.Equals(cfg.ClaudeCliModel, a, StringComparison.OrdinalIgnoreCase);
                var chip = new Button
                {
                    Content = label,
                    FontSize = 11,
                    Background = selA ? ActiveChipBgBrush : QuietChipBgBrush,
                    BorderBrush = selA ? BrushAccent : Brushes.Transparent,
                    Padding = new Thickness(9, 4, 9, 4),
                    Margin = new Thickness(0, 0, 5, 4)
                };
                chip.Click += (_, _) =>
                {
                    cfg.ClaudeCliModel = a;
                    cfg.AiProvider = AiProviderMode.ClaudeCli;
                    _config.Save();
                    OpenPanel("设置");
                    ShowPanelInlineToast($"已切换为 {ClaudeCodeCliClient.GetEffectiveModelDisplay(a)}");
                };
                aliasWrap.Children.Add(chip);
            }
            connBody.Children.Add(aliasWrap);

            var cliActRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            var useCliBtn = new Button { Content = "用本机 Claude CLI", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 6, 4) };
            useCliBtn.Click += (_, _) =>
            {
                cfg.AiProvider = AiProviderMode.ClaudeCli;
                _config.Save();
                OpenPanel("设置");
                ShowPanelInlineToast($"已启用 {ClaudeCodeCliClient.GetEffectiveModelDisplay(cfg.ClaudeCliModel)}");
            };
            var loginCliBtn = new Button { Content = "登录 Claude", FontSize = 11, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 4) };
            loginCliBtn.Click += (_, _) =>
            {
                if (ClaudeCodeCliClient.LaunchBrowserLogin())
                    ShowPanelInlineToast("已打开 Claude 登录，完成后点设置刷新");
                else
                    ShowPanelInlineToast("未检测到本机 Claude CLI，可在下方填写 API Key");
            };
            cliActRow.Children.Add(useCliBtn);
            cliActRow.Children.Add(loginCliBtn);
            connBody.Children.Add(cliActRow);

            string activeClaudeAlias = cfg.ClaudeCliModel;
            void ApplyClaudeStatus(ClaudeCliStatus st)
            {
                if (gen != _panelGeneration) return;
                cliStatusTxt.Text = st.StatusText;
                if (st.IsThirdPartyProxy)
                {
                    cliStatusTxt.Foreground = Freeze(new SolidColorBrush(Color.FromRgb(251, 191, 36)));
                    proxySwitchBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    cliStatusTxt.Foreground = st.LoggedIn ? BrushWeChat : BrushTextSecondary;
                    proxySwitchBtn.Visibility = Visibility.Collapsed;
                }
            }

            if (_cachedClaudeStatus != null &&
                string.Equals(_cachedClaudeAlias, activeClaudeAlias, StringComparison.OrdinalIgnoreCase) &&
                Environment.TickCount64 - _claudeStatusTicks < 60_000)
            {
                ApplyClaudeStatus(_cachedClaudeStatus);
            }
            else
            {
                _ = Task.Run(() => ClaudeCodeCliClient.CheckStatusAsync(activeClaudeAlias, panelCt), panelCt).ContinueWith(t =>
                {
                    if (t.IsFaulted || t.IsCanceled || panelCt.IsCancellationRequested) return;
                    _cachedClaudeStatus = t.Result;
                    _cachedClaudeAlias = activeClaudeAlias;
                    _claudeStatusTicks = Environment.TickCount64;
                    _ = Dispatcher.BeginInvoke(() => ApplyClaudeStatus(t.Result));
                }, TaskScheduler.Default);
            }

            // Mode B: Native Anthropic Messages API Key
            connBody.Children.Add(CreateSettingsDivider());
            connBody.Children.Add(new TextBlock { Text = "或使用 Anthropic API Key", Foreground = BrushTextSecondary, FontSize = 11.2, Margin = new Thickness(2, 4, 0, 6) });
            var (antKeyHost, antKeyBox, antKeyPh) = CreateMaskedSecretBox(
                string.IsNullOrWhiteSpace(cfg.GetAnthropicApiKey()) ? "粘贴 sk-ant-... 密钥" : "已保存密钥（留空保持不变）");
            var (antModelHost, antModelBox) = CreatePlaceholderTextBox(cfg.AnthropicModel, "claude-sonnet-4-5", height: 32, fontSize: 12, margin: new Thickness(0, 0, 0, 7));
            var (antUrlHost, antUrlBox) = CreatePlaceholderTextBox(cfg.AnthropicBaseUrl, "https://api.anthropic.com", height: 30, fontSize: 11.5, margin: new Thickness(0, 0, 0, 7));
            connBody.Children.Add(antKeyHost);
            connBody.Children.Add(antModelHost);
            connBody.Children.Add(antUrlHost);

            var saveAntBtn = new Button { Content = "使用 Claude API", FontSize = 11.5, Padding = new Thickness(12, 5, 12, 5), HorizontalAlignment = HorizontalAlignment.Left };
            saveAntBtn.Click += (_, _) =>
            {
                cfg.AnthropicBaseUrl = string.IsNullOrWhiteSpace(antUrlBox.Text) ? "https://api.anthropic.com" : antUrlBox.Text.Trim();
                cfg.AnthropicModel = string.IsNullOrWhiteSpace(antModelBox.Text) ? "claude-sonnet-4-5" : antModelBox.Text.Trim();
                if (!string.IsNullOrWhiteSpace(antKeyBox.Password))
                {
                    cfg.SetAnthropicApiKey(antKeyBox.Password);
                    antKeyBox.Clear();
                    antKeyPh.Text = "已保存密钥（留空保持不变）";
                    antKeyPh.Visibility = Visibility.Visible;
                }
                cfg.AiProvider = AiProviderMode.ClaudeApi;
                _config.Save();
                OpenPanel("设置");
                ShowPanelInlineToast("已启用 Claude API");
            };
            connBody.Children.Add(saveAntBtn);
        }
        else if (_aiConnTab == "gemini")
        {
            connBody.Children.Add(new TextBlock { Text = "从 Google AI Studio 复制密钥即可看屏使用。", Foreground = BrushTextSecondary, FontSize = 11.8, Margin = new Thickness(2, 0, 2, 8) });

            var gemModelWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
            foreach (string gm in new[] { "gemini-2.5-flash", "gemini-2.5-pro" })
            {
                string m = gm;
                bool selM = string.Equals(cfg.GeminiModel, m, StringComparison.OrdinalIgnoreCase);
                var chip = new Button
                {
                    Content = m,
                    FontSize = 11,
                    Background = selM ? ActiveChipBgBrush : QuietChipBgBrush,
                    BorderBrush = selM ? BrushAccent : Brushes.Transparent,
                    Padding = new Thickness(9, 4, 9, 4),
                    Margin = new Thickness(0, 0, 5, 4)
                };
                chip.Click += (_, _) => { cfg.GeminiModel = m; _config.Save(); OpenPanel("设置"); };
                gemModelWrap.Children.Add(chip);
            }
            connBody.Children.Add(gemModelWrap);

            var (gemKeyHost, gemKeyBox, gemKeyPh) = CreateMaskedSecretBox(
                string.IsNullOrWhiteSpace(cfg.GetGeminiApiKey()) ? "粘贴 Gemini API Key" : "已保存密钥（留空保持不变）");
            connBody.Children.Add(gemKeyHost);

            var gemActRow = new WrapPanel();
            var openAiStudioBtn = new Button { Content = "获取 Gemini Key", FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), Margin = new Thickness(0, 0, 6, 4) };
            openAiStudioBtn.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("https://aistudio.google.com/apikey") { UseShellExecute = true }); } catch { }
            };
            var saveGemBtn = new Button { Content = "连接 Gemini", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(13, 5, 13, 5), Margin = new Thickness(0, 0, 0, 4) };
            saveGemBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(gemKeyBox.Password))
                {
                    cfg.SetGeminiApiKey(gemKeyBox.Password);
                    gemKeyBox.Clear();
                    gemKeyPh.Text = "已保存密钥（留空保持不变）";
                    gemKeyPh.Visibility = Visibility.Visible;
                }
                if (string.IsNullOrWhiteSpace(cfg.GetGeminiApiKey()))
                {
                    ShowPanelInlineToast("请先粘贴 Gemini API Key");
                    return;
                }
                cfg.AiProvider = AiProviderMode.GeminiApi;
                _config.Save();
                OpenPanel("设置");
                ShowPanelInlineToast($"已连接 {cfg.GeminiModel}");
            };
            gemActRow.Children.Add(openAiStudioBtn);
            gemActRow.Children.Add(saveGemBtn);
            connBody.Children.Add(gemActRow);
        }
        else
        {
            // Local Ollama auto-detect
            var ollamaStatus = new TextBlock { Text = "正在检测本机 Ollama…", Foreground = BrushTextSecondary, FontSize = 11.5, Margin = new Thickness(2, 0, 2, 6) };
            var ollamaWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            connBody.Children.Add(ollamaStatus);
            connBody.Children.Add(ollamaWrap);

            _ = Task.Run(() => AiAssistantService.FetchOllamaModelsAsync(cfg.OllamaBaseUrl)).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                var list = t.Result;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (gen != _panelGeneration) return;
                    ollamaWrap.Children.Clear();
                    if (list.Count == 0)
                    {
                        ollamaStatus.Text = "未检测到运行中的 Ollama（可直接使用下方自定义接口）";
                        return;
                    }
                    ollamaStatus.Text = $"本机 Ollama 已就绪（{list.Count} 个模型，点击即用）：";
                    ollamaStatus.Foreground = BrushWeChat;
                    foreach (string m in list.Take(8))
                    {
                        string modelName = m;
                        bool selM = cfg.AiProvider == AiProviderMode.LocalOllama && string.Equals(cfg.OllamaModel, modelName, StringComparison.OrdinalIgnoreCase);
                        var chip = new Button
                        {
                            Content = modelName,
                            FontSize = 10.8,
                            Background = selM ? ActiveChipBgBrush : QuietChipBgBrush,
                            BorderBrush = selM ? BrushAccent : Brushes.Transparent,
                            Padding = new Thickness(8, 3.5, 8, 3.5),
                            Margin = new Thickness(0, 0, 5, 4)
                        };
                        chip.Click += (_, _) =>
                        {
                            cfg.OllamaModel = modelName;
                            cfg.AiProvider = AiProviderMode.LocalOllama;
                            _config.Save();
                            OpenPanel("设置");
                            ShowPanelInlineToast($"已切换为本地 {modelName}");
                        };
                        ollamaWrap.Children.Add(chip);
                    }
                });
            });

            connBody.Children.Add(CreateSettingsDivider());
            connBody.Children.Add(new TextBlock { Text = "自定义兼容接口", Foreground = BrushTextSecondary, FontSize = 11.2, Margin = new Thickness(2, 4, 0, 6) });

            var presetWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            var (urlHost, urlBox) = CreatePlaceholderTextBox(cfg.AiApiBaseUrl, "接口地址", height: 32, fontSize: 12, margin: new Thickness(0, 0, 0, 6));
            var (modelHost, modelBox) = CreatePlaceholderTextBox(cfg.AiModel, "模型名称", height: 32, fontSize: 12, margin: new Thickness(0, 0, 0, 6));
            var (keyHost, keyBox, keyPh) = CreateMaskedSecretBox(
                string.IsNullOrWhiteSpace(cfg.GetAiApiKey()) ? "粘贴 API 密钥" : "已保存密钥（留空保持不变）");

            foreach (var p in AiAssistantService.Presets)
            {
                var preset = p;
                var pBtn = new Button { Content = preset.Name, FontSize = 10.8, Padding = new Thickness(8, 3.5, 8, 3.5), Margin = new Thickness(0, 0, 5, 5) };
                pBtn.Click += (_, _) =>
                {
                    urlBox.Text = preset.BaseUrl;
                    modelBox.Text = preset.DefaultModel;
                };
                presetWrap.Children.Add(pBtn);
            }
            connBody.Children.Add(presetWrap);
            connBody.Children.Add(urlHost);
            connBody.Children.Add(modelHost);
            connBody.Children.Add(keyHost);

            var customBtnRow = new WrapPanel();
            var saveCustomBtn = new Button { Content = "保存并启用", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 6, 4) };
            saveCustomBtn.Click += (_, _) =>
            {
                cfg.AiApiBaseUrl = urlBox.Text.Trim();
                cfg.AiModel = modelBox.Text.Trim();
                cfg.CustomModelSupportsVision = null;
                if (!string.IsNullOrWhiteSpace(keyBox.Password))
                {
                    cfg.SetAiApiKey(keyBox.Password);
                    keyBox.Clear();
                    keyPh.Text = "已保存密钥（留空保持不变）";
                    keyPh.Visibility = Visibility.Visible;
                }
                cfg.AiProvider = AiProviderMode.CustomOpenAi;
                _config.Save();
                OpenPanel("设置");
                ShowPanelInlineToast($"已启用 {cfg.AiModel}");
            };
            var probeBtn = new Button { Content = "检测看屏", FontSize = 11, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 4) };
            probeBtn.Click += async (_, _) =>
            {
                probeBtn.IsEnabled = false;
                probeBtn.Content = "检测中…";
                try
                {
                    string testKey = !string.IsNullOrWhiteSpace(keyBox.Password) ? keyBox.Password.Trim() : cfg.GetAiApiKey();
                    var (ok, msg) = await AiAssistantService.ProbeModelVisionAsync(urlBox.Text.Trim(), testKey, modelBox.Text.Trim());
                    cfg.CustomModelSupportsVision = ok;
                    _config.Save();
                    ShowPanelInlineToast(msg);
                }
                finally
                {
                    probeBtn.Content = "检测看屏";
                    probeBtn.IsEnabled = true;
                }
            };
            customBtnRow.Children.Add(saveCustomBtn);
            customBtnRow.Children.Add(probeBtn);
            connBody.Children.Add(customBtnRow);
        }

        connCardStack.Children.Add(connBody);

        // Synced 4-level Thinking Effort Control (also accessible in 1 click at AI panel bottom-right)
        connCardStack.Children.Add(CreateSettingsDivider());
        var effortHeader = new Grid { Margin = new Thickness(2, 4, 2, 6) };
        effortHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        effortHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        effortHeader.Children.Add(new TextBlock { Text = "思考强度（AI 面板右下角也可随时切换）", Foreground = BrushTextSecondary, FontSize = 11.2, VerticalAlignment = VerticalAlignment.Center });
        var effVal = new TextBlock { Text = IslandConfig.GetThinkingEffortLabel(cfg.AiThinkingEffort), Foreground = BrushAccentText, FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(effVal, 1);
        effortHeader.Children.Add(effVal);
        connCardStack.Children.Add(effortHeader);

        var effWell = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(30, 120, 120, 128))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(2.5)
        };
        var effGrid = new Grid();
        (AiThinkingEffort Effort, string Label)[] effortChoices =
        {
            (AiThinkingEffort.Low, "低 · 快速"),
            (AiThinkingEffort.Medium, "中 · 均衡"),
            (AiThinkingEffort.High, "高 · 深度"),
            (AiThinkingEffort.XHigh, "超高 · 极致")
        };
        for (int i = 0; i < effortChoices.Length; i++)
            effGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < effortChoices.Length; i++)
        {
            var (eff, lbl) = effortChoices[i];
            bool selE = cfg.AiThinkingEffort == eff;
            var btn = new Button
            {
                Content = lbl,
                Height = 26,
                MinHeight = 26,
                FontSize = 10.8,
                FontWeight = selE ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = selE ? BrushTextPrimary : BrushTextSecondary,
                Background = selE ? BrushNavSelected : Brushes.Transparent,
                BorderBrush = selE ? BrushSegmentActiveBorder : Brushes.Transparent,
                Padding = new Thickness(2, 0, 2, 0),
                Margin = new Thickness(1, 0, 1, 0)
            };
            var capturedEff = eff;
            btn.Click += (_, _) =>
            {
                cfg.AiThinkingEffort = capturedEff;
                if (cfg.AiProvider == AiProviderMode.AntigravityCli)
                    cfg.AntigravityModel = AntigravityCliClient.ApplyThinkingEffort(cfg.AntigravityModel, capturedEff);
                _config.Save();
                OpenPanel("设置");
                ShowPanelInlineToast($"思考强度已切为：{IslandConfig.GetThinkingEffortLabel(capturedEff)}");
            };
            Grid.SetColumn(btn, i);
            effGrid.Children.Add(btn);
        }
        effWell.Child = effGrid;
        connCardStack.Children.Add(effWell);

        PanelContent.Children.Add(CreateGlassCard(connCardStack, new Thickness(13, 10, 13, 10)));

        // ==================== Card 2: Desktop Control & Local Offline Voice ====================
        PanelContent.Children.Add(CreateSectionHeader("桌面操控与本地语音"));
        var skyStack = new StackPanel();
        skyStack.Children.Add(CreateToggleRow("桌面操控", () => cfg.DesktopControlEnabled, v =>
        {
            cfg.DesktopControlEnabled = v;
            _config.Save();
            if (!v) _openSky.ClearOverlay();
        }, "\uE8B0", Color.FromRgb(10, 132, 255)));

        var policyRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) };
        void AddPolicyBtn(DesktopApprovalPolicy pol, string label)
        {
            bool sel = cfg.DesktopApprovalPolicy == pol;
            var btn = new Button
            {
                Content = label,
                FontSize = 11.2,
                Background = sel ? ActiveChipBgBrush : QuietChipBgBrush,
                BorderBrush = sel ? BrushAccent : Brushes.Transparent,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 2)
            };
            btn.Click += (_, _) => { cfg.DesktopApprovalPolicy = pol; _config.Save(); OpenPanel("设置"); };
            policyRow.Children.Add(btn);
        }
        AddPolicyBtn(DesktopApprovalPolicy.CostOnly, "仅重要操作确认（推荐）");
        AddPolicyBtn(DesktopApprovalPolicy.EveryAction, "每步确认");
        skyStack.Children.Add(policyRow);

        skyStack.Children.Add(CreateSettingsDivider());
        skyStack.Children.Add(CreateToggleRow("语音输入 (Alt+Shift+Space)", () => cfg.VoiceInputEnabled, v =>
        {
            cfg.VoiceInputEnabled = v;
            _config.Save();
            if (!v) _voiceInput.StopListening();
        }, "\uE720", Color.FromRgb(48, 209, 88)));

        var wStatus = _voiceInput.LocalWhisper.GetStatus(cfg.WhisperModelTier);
        var wStatusText = new TextBlock
        {
            Text = wStatus.StatusText,
            Foreground = (wStatus.EngineReady && wStatus.ModelReady) ? BrushWeChat : BrushTextSecondary,
            FontSize = 11.2,
            Margin = new Thickness(2, 4, 2, 6)
        };
        skyStack.Children.Add(wStatusText);

        var tierRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var (tierKey, tierLabel) in new[] { ("base", "标准版 · 57 MB"), ("small", "中文增强 · 181 MB") })
        {
            string tk = tierKey;
            bool selT = string.Equals(cfg.WhisperModelTier, tk, StringComparison.OrdinalIgnoreCase);
            var chip = new Button
            {
                Content = tierLabel,
                FontSize = 10.8,
                Background = selT ? ActiveChipBgBrush : QuietChipBgBrush,
                BorderBrush = selT ? BrushAccent : Brushes.Transparent,
                Padding = new Thickness(9, 3.5, 9, 3.5),
                Margin = new Thickness(0, 0, 6, 2)
            };
            chip.Click += (_, _) =>
            {
                cfg.WhisperModelTier = tk;
                _config.Save();
                OpenPanel("设置");
            };
            tierRow.Children.Add(chip);
        }
        skyStack.Children.Add(tierRow);

        var dlProgress = new ProgressBar
        {
            Style = (Style)FindResource("AppleProgressBarStyle"),
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Margin = new Thickness(0, 2, 0, 6),
            Visibility = Visibility.Collapsed
        };
        skyStack.Children.Add(dlProgress);

        var wActionRow = new StackPanel { Orientation = Orientation.Horizontal };
        bool readyNow = wStatus.EngineReady && wStatus.ModelReady;
        var dlBtn = new Button
        {
            Content = readyNow ? "已安装 · 重新校验" : $"下载离线语音（{wStatus.SizeLabel}）",
            Background = readyNow ? QuietChipBgBrush : BrushAccentFill,
            Foreground = readyNow ? BrushTextPrimary : Brushes.White,
            FontWeight = readyNow ? FontWeights.Normal : FontWeights.SemiBold,
            BorderThickness = new Thickness(0),
            FontSize = 11.5,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 6, 0)
        };
        var cancelDlBtn = new Button { Content = "取消", FontSize = 11.2, Padding = new Thickness(10, 5, 10, 5), Visibility = Visibility.Collapsed };
        cancelDlBtn.Click += (_, _) => { try { _whisperDownloadCts?.Cancel(); } catch { } };

        dlBtn.Click += async (_, _) =>
        {
            _whisperDownloadCts?.Cancel();
            _whisperDownloadCts?.Dispose();
            var dlCts = new CancellationTokenSource();
            _whisperDownloadCts = dlCts;
            dlBtn.IsEnabled = false;
            cancelDlBtn.Visibility = Visibility.Visible;
            dlProgress.Visibility = Visibility.Visible;
            dlProgress.Value = 2;

            var (ok, msg) = await _voiceInput.LocalWhisper.DownloadAndInstallAsync(
                cfg.WhisperModelTier,
                (p, txt) => Dispatcher.BeginInvoke(() =>
                {
                    if (gen != _panelGeneration) return;
                    dlProgress.Value = Math.Clamp(p * 100.0, 0, 100);
                    wStatusText.Text = txt;
                }),
                dlCts.Token);

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (gen != _panelGeneration) return;
                dlBtn.IsEnabled = true;
                cancelDlBtn.Visibility = Visibility.Collapsed;
                dlProgress.Visibility = Visibility.Collapsed;
                ShowPanelInlineToast(msg);
                if (ok) OpenPanel("设置", forceReload: true);
                else wStatusText.Text = msg;
            });
        };
        wActionRow.Children.Add(dlBtn);
        wActionRow.Children.Add(cancelDlBtn);
        skyStack.Children.Add(wActionRow);
        PanelContent.Children.Add(CreateGlassCard(skyStack, new Thickness(13, 10, 13, 10)));

        // ==================== Collapsible Advanced Drawer (collapsed by default!) ====================
        var advToggleBtn = new Button
        {
            Content = _showAdvancedAiSettings ? "高级 ▾" : "高级 ▸",
            FontSize = 11.5,
            Foreground = BrushTextSecondary,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 4, 10, 4),
            Margin = new Thickness(2, 0, 0, 6)
        };
        advToggleBtn.Click += (_, _) => { _showAdvancedAiSettings = !_showAdvancedAiSettings; OpenPanel("设置"); };
        PanelContent.Children.Add(advToggleBtn);

        if (!_showAdvancedAiSettings)
            return;

        // Advanced 1: Voice engine override
        PanelContent.Children.Add(CreateSectionHeader("语音引擎高级设置"));
        var advVoiceStack = new StackPanel();
        var sttModeRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        void AddSttModeBtn(VoiceSttMode m, string label)
        {
            bool sel = cfg.VoiceSttMode == m;
            var btn = new Button
            {
                Content = label,
                FontSize = 10.8,
                Background = sel ? ActiveChipBgBrush : QuietChipBgBrush,
                BorderBrush = sel ? BrushAccent : Brushes.Transparent,
                Padding = new Thickness(8.5, 3.5, 8.5, 3.5),
                Margin = new Thickness(0, 0, 5, 4)
            };
            btn.Click += (_, _) => { cfg.VoiceSttMode = m; _config.Save(); OpenPanel("设置"); };
            sttModeRow.Children.Add(btn);
        }
        AddSttModeBtn(VoiceSttMode.Auto, "自动");
        AddSttModeBtn(VoiceSttMode.LocalWhisper, "仅本地离线");
        AddSttModeBtn(VoiceSttMode.ApiEndpoint, "仅语音接口");
        AddSttModeBtn(VoiceSttMode.WindowsNative, "系统语音");
        advVoiceStack.Children.Add(sttModeRow);

        var (sttUrlHost, sttUrlBox) = CreatePlaceholderTextBox(cfg.VoiceSttBaseUrl, "自定义语音接口地址（可选）", height: 30, fontSize: 11.5, margin: new Thickness(0, 0, 0, 6));
        var sttBottomRow = new Grid();
        sttBottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sttBottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var (sttModelHost, sttModelBox) = CreatePlaceholderTextBox(cfg.VoiceSttModel, "whisper-1", height: 30, fontSize: 11.5, margin: new Thickness(0, 0, 6, 0));
        var saveVoiceBtn = new Button { Content = "保存", FontSize = 11, Height = 30, Padding = new Thickness(10, 0, 10, 0) };
        saveVoiceBtn.Click += (_, _) =>
        {
            cfg.VoiceSttBaseUrl = sttUrlBox.Text.Trim();
            cfg.VoiceSttModel = string.IsNullOrWhiteSpace(sttModelBox.Text) ? "whisper-1" : sttModelBox.Text.Trim();
            _config.Save();
            ShowPanelInlineToast("已保存语音设置");
        };
        Grid.SetColumn(saveVoiceBtn, 1);
        sttBottomRow.Children.Add(sttModelHost);
        sttBottomRow.Children.Add(saveVoiceBtn);
        advVoiceStack.Children.Add(sttUrlHost);
        advVoiceStack.Children.Add(sttBottomRow);
        PanelContent.Children.Add(CreateGlassCard(advVoiceStack, new Thickness(12, 9, 12, 9)));

        // Advanced 2: Local MCP Server
        PanelContent.Children.Add(CreateSectionHeader("本机 MCP 服务"));
        var srvStack = new StackPanel();
        srvStack.Children.Add(CreateToggleRow("允许外部 AI 调用灵动岛", () => cfg.EnableMcpServer, v =>
        {
            cfg.EnableMcpServer = v;
            _config.Save();
            if (v) _mcpServer.Start();
            else _mcpServer.Stop();
            OpenPanel("设置");
            ShowPanelInlineToast(v ? $"服务已启动：{_mcpServer.EndpointUrl}" : "服务已关闭");
        }, "\uE968", Color.FromRgb(48, 209, 88)));

        srvStack.Children.Add(CreateSettingsDivider());
        srvStack.Children.Add(CreateToggleRow("要求令牌验证", () => cfg.RequireMcpAuthToken, v =>
        {
            cfg.RequireMcpAuthToken = v;
            if (v) _config.GetOrCreateMcpAuthToken();
            _config.Save();
            OpenPanel("设置");
        }, "\uE72E", Color.FromRgb(10, 132, 255)));

        var endpointRow = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        endpointRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        endpointRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        endpointRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var endpointBox = new TextBox { Text = _mcpServer.EndpointUrl, IsReadOnly = true, Height = 30, FontSize = 11, Margin = new Thickness(0, 0, 5, 0) };
        endpointBox.GotFocus += (_, _) => { Activate(); endpointBox.SelectAll(); };
        var copyMcpCfgBtn = new Button { Content = "复制配置", FontSize = 10.8, Height = 30, Padding = new Thickness(9, 0, 9, 0), Margin = new Thickness(0, 0, 5, 0) };
        copyMcpCfgBtn.Click += (_, _) =>
        {
            try
            {
                object serverObj = cfg.RequireMcpAuthToken
                    ? new { url = _mcpServer.EndpointUrl, headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {_config.GetOrCreateMcpAuthToken()}" } }
                    : new { url = _mcpServer.EndpointUrl };
                string jsonCfg = JsonSerializer.Serialize(
                    new { mcpServers = new Dictionary<string, object> { ["windows-island"] = serverObj } },
                    new JsonSerializerOptions { WriteIndented = true });
                Clipboard.SetText(jsonCfg);
                ShowPanelInlineToast("已复制 MCP 配置");
            }
            catch { }
        };
        var rotateTokBtn = new Button { Content = "重置令牌", FontSize = 10.5, Height = 30, Padding = new Thickness(8, 0, 8, 0) };
        rotateTokBtn.Click += (_, _) => { _config.RotateMcpAuthToken(); ShowPanelInlineToast("已重置令牌"); };
        Grid.SetColumn(copyMcpCfgBtn, 1);
        Grid.SetColumn(rotateTokBtn, 2);
        endpointRow.Children.Add(endpointBox);
        endpointRow.Children.Add(copyMcpCfgBtn);
        endpointRow.Children.Add(rotateTokBtn);
        srvStack.Children.Add(endpointRow);
        PanelContent.Children.Add(CreateGlassCard(srvStack, new Thickness(12, 9, 12, 9)));

        // Advanced 3: External MCP Client
        PanelContent.Children.Add(CreateSectionHeader("外部工具扩展"));
        var mcpStack = new StackPanel();
        var statuses = _mcp.GetServerStatuses();
        foreach (var st in statuses)
        {
            var captured = st;
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            string statusDesc = captured.Connected ? $"已连 ({captured.ToolCount})" : (!string.IsNullOrEmpty(captured.LastError) ? captured.LastError : "待连接");
            info.Children.Add(new TextBlock { Text = captured.Name, Foreground = BrushTextPrimary, FontSize = 12, FontWeight = FontWeights.Medium });
            info.Children.Add(new TextBlock { Text = statusDesc, Foreground = captured.Connected ? BrushWeChat : BrushTextSecondary, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(info);

            var tog = new CheckBox { Style = (Style)FindResource("IosToggleStyle"), IsChecked = captured.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) };
            tog.Click += (_, _) => _mcp.SetServerEnabled(captured.Name, tog.IsChecked == true);
            Grid.SetColumn(tog, 1);
            row.Children.Add(tog);

            var delBtn = new Button
            {
                Style = (Style)FindResource("StatusIconButtonStyle"),
                Width = 26,
                Height = 26,
                Content = new TextBlock { Text = "\uE711", FontFamily = IconFontFamily, FontSize = 10, Foreground = BrushTextSecondary }
            };
            delBtn.Click += (_, _) => { _mcp.RemoveServer(captured.Name); OpenPanel("设置"); };
            Grid.SetColumn(delBtn, 2);
            row.Children.Add(delBtn);
            mcpStack.Children.Add(row);
        }

        var mcpPresetWrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 6) };
        foreach (var (pKey, pLabel, pEntry) in McpClientService.Presets)
        {
            string k = pKey;
            var eTemplate = pEntry;
            var pBtn = new Button { Content = "+ " + pLabel, FontSize = 10.6, Padding = new Thickness(8, 3.5, 8, 3.5), Margin = new Thickness(0, 0, 5, 4) };
            pBtn.Click += (_, _) => { _mcp.AddOrUpdateServer(k, eTemplate); OpenPanel("设置"); };
            mcpPresetWrap.Children.Add(pBtn);
        }
        mcpStack.Children.Add(mcpPresetWrap);

        var mcpActionRow = new StackPanel { Orientation = Orientation.Horizontal };
        var editJsonBtn = new Button { Content = "编辑配置", FontSize = 11, Padding = new Thickness(10, 4.5, 10, 4.5), Margin = new Thickness(0, 0, 6, 0) };
        editJsonBtn.Click += (_, _) => _mcp.OpenConfigInEditor();
        var reloadMcpBtn = new Button { Content = "重载连接", FontSize = 11, Padding = new Thickness(10, 4.5, 10, 4.5) };
        reloadMcpBtn.Click += async (_, _) =>
        {
            reloadMcpBtn.IsEnabled = false;
            try
            {
                await _mcp.ReloadAllAsync();
                OpenPanel("设置");
                ShowPanelInlineToast("外部工具已重载");
            }
            catch (Exception ex) { ShowPanelInlineToast($"连接失败：{ex.Message}"); }
            finally { reloadMcpBtn.IsEnabled = true; }
        };
        mcpActionRow.Children.Add(editJsonBtn);
        mcpActionRow.Children.Add(reloadMcpBtn);
        mcpStack.Children.Add(mcpActionRow);
        PanelContent.Children.Add(CreateGlassCard(mcpStack, new Thickness(12, 9, 12, 9)));
    }

    private readonly Dictionary<string, TextBlock> _mailStatusLabels = new(StringComparer.Ordinal);

    private void LoadSettingsMailSubTab()
    {
        _mailStatusLabels.Clear();
        PanelContent.Children.Add(CreateSectionHeader("验证码自动提取（QQ / Gmail / 任意 IMAP）"));
        var optStack = new StackPanel();
        optStack.Children.Add(CreateToggleRow("收到验证码自动复制（45 秒后自动清除）", () => _config.Current.MailAutoCopyOtp, v =>
        {
            _config.Current.MailAutoCopyOtp = v;
            _config.Save();
        }, "\uE8D7", Color.FromRgb(10, 132, 255)));
        optStack.Children.Add(new TextBlock
        {
            Text = "提示：个人版 Outlook / Hotmail 已停用 IMAP 密码登录；保持 Windows 新版 Outlook 桌面通知开启，微软「一次性代码」也会自动识别上岛。",
            Foreground = BrushTextSecondary,
            FontSize = 10.8,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 4, 2, 2)
        });
        PanelContent.Children.Add(CreateGlassCard(optStack, new Thickness(13, 8, 13, 8)));

        // Connected accounts list
        var statuses = _mailMonitor.GetStatuses().ToDictionary(s => s.AccountId, s => s);
        if (_config.Current.MailAccounts.Count > 0)
        {
            PanelContent.Children.Add(CreateSectionHeader("已接入邮箱"));
            var accListStack = new StackPanel();
            for (int idx = 0; idx < _config.Current.MailAccounts.Count; idx++)
            {
                if (idx > 0) accListStack.Children.Add(CreateSettingsDivider());
                var acc = _config.Current.MailAccounts[idx];
                statuses.TryGetValue(acc.Id, out var st);

                var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock { Text = $"{acc.Email}  ({acc.Provider})", Foreground = BrushTextPrimary, FontSize = 12.5, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
                string desc = !acc.Enabled ? "已暂停" : (st != null ? st.StatusText : "等待连接…");
                var statusTb = new TextBlock { Text = desc, Foreground = (st?.Connected == true && acc.Enabled) ? BrushWeChat : (desc.Contains("失败") ? BrushDanger : BrushTextSecondary), FontSize = 11, TextWrapping = TextWrapping.Wrap, Cursor = Cursors.Hand, ToolTip = "点击复制状态信息" };
                statusTb.MouseLeftButtonUp += (_, _) =>
                {
                    try { Clipboard.SetText(statusTb.Text); ShowPanelInlineToast("已复制状态信息"); } catch { }
                };
                _mailStatusLabels[acc.Id] = statusTb;
                info.Children.Add(statusTb);
                row.Children.Add(info);

                var tog = new CheckBox { Style = (Style)FindResource("IosToggleStyle"), IsChecked = acc.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) };
                tog.Click += (_, _) =>
                {
                    acc.Enabled = tog.IsChecked == true;
                    _config.Save();
                    _mailMonitor.Restart(_config.Current.MailAccounts);
                    OpenPanel("设置");
                };
                Grid.SetColumn(tog, 1);
                row.Children.Add(tog);

                var delBtn = new Button
                {
                    Style = (Style)FindResource("StatusIconButtonStyle"),
                    Width = 28,
                    Height = 28,
                    ToolTip = "移除该邮箱",
                    Content = new TextBlock { Text = "\uE711", FontFamily = IconFontFamily, FontSize = 10, Foreground = BrushTextSecondary }
                };
                delBtn.Click += (_, _) =>
                {
                    _config.Current.MailAccounts.RemoveAll(a => a.Id == acc.Id);
                    _config.Save();
                    _mailMonitor.Restart(_config.Current.MailAccounts);
                    OpenPanel("设置");
                };
                Grid.SetColumn(delBtn, 2);
                row.Children.Add(delBtn);
                accListStack.Children.Add(row);
            }
            PanelContent.Children.Add(CreateGlassCard(accListStack, new Thickness(13, 8, 13, 8)));
        }

        // Add new email account card
        PanelContent.Children.Add(CreateSectionHeader("添加邮箱"));
        var addStack = new StackPanel();
        string selectedProvider = "QQ";
        var hintBlock = new TextBlock { Text = MailMonitorService.Presets[0].Hint, Foreground = BrushTextSecondary, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 8) };

        var (emailHost, emailBox) = CreatePlaceholderTextBox("", "例如 123456@qq.com 或 yourname@gmail.com", height: 32, fontSize: 12.5, margin: new Thickness(0, 0, 0, 7));
        var (hostHost, hostBox) = CreatePlaceholderTextBox("imap.qq.com", "imap.qq.com", height: 32, fontSize: 12, tooltip: "IMAP 服务器地址", margin: new Thickness(0, 0, 6, 0));
        var (portHost, portBox) = CreatePlaceholderTextBox("993", "993", height: 32, fontSize: 12, tooltip: "SSL 端口（通常为 993）");
        portHost.Width = 64;
        var (passHost, passBox) = CreatePlaceholderTextBox("", "粘贴 16 位 IMAP 授权码 / 应用专用密码", height: 32, fontSize: 12, tooltip: "QQ 授权码或 Gmail 16 位应用专用密码（非登录密码）", margin: new Thickness(0, 0, 0, 9));

        var presetWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var p in MailMonitorService.Presets)
        {
            var preset = p;
            var pBtn = new Button { Content = preset.Label, FontSize = 11, Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 6, 6) };
            pBtn.Click += (_, _) =>
            {
                selectedProvider = preset.Key;
                hostBox.Text = preset.Host;
                portBox.Text = preset.Port.ToString();
                hintBlock.Text = preset.Hint;
            };
            presetWrap.Children.Add(pBtn);
        }
        addStack.Children.Add(presetWrap);
        addStack.Children.Add(hintBlock);

        addStack.Children.Add(new TextBlock { Text = "邮箱地址", Foreground = BrushTextSecondary, FontSize = 11.5, Margin = new Thickness(2, 0, 0, 3) });
        addStack.Children.Add(emailHost);

        addStack.Children.Add(new TextBlock { Text = "IMAP 服务器与 SSL 端口", Foreground = BrushTextSecondary, FontSize = 11.5, Margin = new Thickness(2, 0, 0, 3) });
        var serverGrid = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        serverGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        serverGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(portHost, 1);
        serverGrid.Children.Add(hostHost);
        serverGrid.Children.Add(portHost);
        addStack.Children.Add(serverGrid);

        addStack.Children.Add(new TextBlock { Text = "IMAP 授权码 / 应用专用密码", Foreground = BrushTextSecondary, FontSize = 11.5, Margin = new Thickness(2, 0, 0, 3) });
        addStack.Children.Add(passHost);

        var testResultBorder = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(24, 255, 255, 255))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 7, 8, 7),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed
        };
        var testResultGrid = new Grid();
        testResultGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        testResultGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var testResultText = new TextBlock { Foreground = BrushTextPrimary, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var copyTestResultBtn = new Button { Content = "复制", FontSize = 10.5, Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        copyTestResultBtn.Click += (_, _) =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(testResultText.Text))
                {
                    Clipboard.SetText(testResultText.Text);
                    ShowPanelInlineToast("已复制连接结果");
                }
            }
            catch { }
        };
        Grid.SetColumn(copyTestResultBtn, 1);
        testResultGrid.Children.Add(testResultText);
        testResultGrid.Children.Add(copyTestResultBtn);
        testResultBorder.Child = testResultGrid;

        var actRow = new StackPanel { Orientation = Orientation.Horizontal };
        var testBtn = new Button { Content = "测试连接", FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), Margin = new Thickness(0, 0, 8, 0) };
        testBtn.Click += async (_, _) =>
        {
            string em = emailBox.Text.Trim();
            string h = hostBox.Text.Trim();
            int pt = int.TryParse(portBox.Text.Trim(), out int pv) && pv > 0 ? pv : 993;
            string pw = passBox.Text.Trim();
            if (string.IsNullOrEmpty(em) || string.IsNullOrEmpty(h) || string.IsNullOrEmpty(pw))
            {
                testResultBorder.Visibility = Visibility.Visible;
                testResultBorder.BorderBrush = BrushDanger;
                testResultText.Foreground = BrushDanger;
                testResultText.Text = "请完整填写邮箱地址、IMAP 服务器和授权码";
                return;
            }
            testBtn.IsEnabled = false;
            testBtn.Content = "测试中…";
            testResultBorder.Visibility = Visibility.Visible;
            testResultBorder.BorderBrush = BrushCardBorder;
            testResultText.Foreground = BrushTextSecondary;
            testResultText.Text = $"正在连接 {h}:{pt} 并验证授权码…";
            try
            {
                var (ok, msg) = await MailMonitorService.TestConnectionAsync(h, pt, em, pw, CancellationToken.None);
                testResultBorder.BorderBrush = ok ? BrushWeChat : BrushDanger;
                testResultText.Foreground = ok ? BrushWeChat : BrushDanger;
                testResultText.Text = msg;
                ShowPanelInlineToast(msg);
            }
            catch (Exception ex)
            {
                testResultBorder.BorderBrush = BrushDanger;
                testResultText.Foreground = BrushDanger;
                testResultText.Text = $"连接异常：{ex.Message}";
            }
            finally
            {
                testBtn.Content = "测试连接";
                testBtn.IsEnabled = true;
            }
        };

        var addMailBtn = new Button { Content = "添加并开始监听", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(13, 5, 13, 5) };
        addMailBtn.Click += (_, _) =>
        {
            string em = emailBox.Text.Trim();
            string h = hostBox.Text.Trim();
            int pt = int.TryParse(portBox.Text.Trim(), out int pv) && pv > 0 ? pv : 993;
            string pw = passBox.Text.Trim();
            if (string.IsNullOrEmpty(em) || string.IsNullOrEmpty(h) || string.IsNullOrEmpty(pw))
            {
                ShowPanelInlineToast("请完整填写邮箱地址、IMAP 服务器和授权码");
                return;
            }
            string prov = h.Contains("qq.com", StringComparison.OrdinalIgnoreCase) ? "QQ"
                        : h.Contains("gmail.com", StringComparison.OrdinalIgnoreCase) ? "Gmail"
                        : h.Contains("163.com", StringComparison.OrdinalIgnoreCase) ? "163"
                        : h.Contains("office365", StringComparison.OrdinalIgnoreCase) || h.Contains("outlook", StringComparison.OrdinalIgnoreCase) ? "Outlook"
                        : selectedProvider;
            _config.Current.MailAccounts.RemoveAll(a => a.Email.Equals(em, StringComparison.OrdinalIgnoreCase));
            _config.Current.MailAccounts.Add(new EmailAccountConfig
            {
                Provider = prov,
                Email = em,
                ImapHost = h,
                ImapPort = pt,
                ProtectedPasswordBase64 = ConfigService.ProtectSecret(pw),
                Enabled = true
            });
            _config.Save();
            _mailMonitor.Restart(_config.Current.MailAccounts);
            OpenPanel("设置");
            ShowPanelInlineToast($"已添加 {em}，正在建立 IDLE 实时监听");
        };
        actRow.Children.Add(testBtn);
        actRow.Children.Add(addMailBtn);
        addStack.Children.Add(actRow);
        addStack.Children.Add(testResultBorder);
        PanelContent.Children.Add(CreateGlassCard(addStack, new Thickness(13, 11, 13, 11)));
    }

    private void LoadSettingsNotifySubTab()
    {
        PanelContent.Children.Add(CreateSectionHeader("免打扰与隐私"));
        var smartStack = new StackPanel();
        smartStack.Children.Add(CreateToggleRow("前台静默", () => _config.Current.ForegroundSilenceEnabled, v =>
        {
            _config.Current.ForegroundSilenceEnabled = v;
            _messages.ForegroundSilenceEnabled = v;
            _config.Save();
        }, "\uE7ED", Color.FromRgb(10, 132, 255)));
        smartStack.Children.Add(CreateSettingsDivider());
        smartStack.Children.Add(CreateToggleRow("屏蔽重复 AI 通知", () => _config.Current.SuppressAntigravityDuplicateToast, v =>
        {
            _config.Current.SuppressAntigravityDuplicateToast = v;
            _messages.SuppressAntigravityDuplicateToast = v;
            _config.Save();
        }, "\uE73E", Color.FromRgb(48, 209, 88)));
        smartStack.Children.Add(CreateSettingsDivider());
        smartStack.Children.Add(CreateToggleRow("隐藏系统通知正文", () => _config.Current.MaskGenericSystemNotifications, v =>
        {
            _config.Current.MaskGenericSystemNotifications = v;
            _config.Save();
        }, "\uE72E", Color.FromRgb(94, 92, 230)));
        PanelContent.Children.Add(CreateGlassCard(smartStack, new Thickness(13, 8, 13, 8)));

        PanelContent.Children.Add(CreateSectionHeader("辅助感知"));
        var microStack = new StackPanel();
        microStack.Children.Add(CreateToggleRow("麦克风与摄像头指示灯", () => _config.Current.PrivacyIndicatorEnabled, v =>
        {
            _config.Current.PrivacyIndicatorEnabled = v;
            _privacyMonitor.Enabled = v;
            UpdatePrivacyIndicators();
            _config.Save();
        }, "\uE720", Color.FromRgb(255, 159, 10)));
        microStack.Children.Add(CreateSettingsDivider());
        microStack.Children.Add(CreateToggleRow("剪贴板快捷动作", () => _config.Current.SmartClipboardEnabled, v =>
        {
            _config.Current.SmartClipboardEnabled = v;
            _config.Save();
        }, "\uE77F", Color.FromRgb(191, 90, 242)));
        microStack.Children.Add(CreateSettingsDivider());
        microStack.Children.Add(CreateToggleRow("下载进度提示", () => _config.Current.DownloadMonitorEnabled, v =>
        {
            _config.Current.DownloadMonitorEnabled = v;
            _downloadMonitor.Enabled = v;
            _config.Save();
        }, "\uE896", Color.FromRgb(64, 156, 255)));
        PanelContent.Children.Add(CreateGlassCard(microStack, new Thickness(13, 8, 13, 8)));

        PanelContent.Children.Add(CreateSectionHeader("消息与硬件"));
        var notifyStack = new StackPanel();
        notifyStack.Children.Add(CreateToggleRow("消息弹窗提醒", () => _config.Current.NotificationInterrupt, v =>
        {
            _config.Current.NotificationInterrupt = v;
            _messages.InterruptEnabled = v;
            _config.Save();
        }, "\uEA8F", Color.FromRgb(255, 69, 58)));
        notifyStack.Children.Add(CreateSettingsDivider());
        notifyStack.Children.Add(CreateToggleRow("微信 / QQ 仅显发件人", () => _config.Current.WeChatQQAssistEnabled, v =>
        {
            _config.Current.WeChatQQAssistEnabled = v;
            _messages.AssistEnabled = v;
            _config.Save();
        }, "\uE8BD", Color.FromRgb(7, 193, 96)));
        notifyStack.Children.Add(CreateSettingsDivider());
        notifyStack.Children.Add(CreateToggleRow("充电与设备提示", () => _config.Current.HardwareAlertsEnabled, v =>
        {
            _config.Current.HardwareAlertsEnabled = v;
            _hwAlerts.Enabled = v;
            _config.Save();
        }, "\uE945", Color.FromRgb(255, 159, 10)));
        PanelContent.Children.Add(CreateGlassCard(notifyStack, new Thickness(13, 8, 13, 8)));

        PanelContent.Children.Add(CreateSectionHeader("通用"));
        var prefStack = new StackPanel();
        prefStack.Children.Add(CreateToggleRow("开机自动启动", () => _isStartupEnabled, v =>
        {
            if (_config.SetStartup(v)) _isStartupEnabled = v;
            else ShowPanelInlineToast("无法修改开机启动项");
        }, "\uE7E8", Color.FromRgb(10, 132, 255)));
        prefStack.Children.Add(CreateSettingsDivider());
        prefStack.Children.Add(CreateToggleRow("记录剪贴板历史", () => _config.Current.ClipboardHistory, v =>
        {
            _config.Current.ClipboardHistory = v;
            if (!v) _clipboardHistory.Clear();
            _config.Save();
        }, "\uE77F", Color.FromRgb(48, 176, 199)));
        PanelContent.Children.Add(CreateGlassCard(prefStack, new Thickness(13, 8, 13, 8)));

        PanelContent.Children.Add(CreateSectionHeader("关于与更新"));
        _updateProgressBarRef = null;
        _updateStatusTextRef = null;

        var appStack = new StackPanel();
        var verRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        verRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        verRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var verTitle = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        verTitle.Children.Add(CreateIconLabel("\uE946", $"Windows Island · v{AppUpdateService.CurrentVersionDisplay}", 12.5, BrushTextPrimary));
        verRow.Children.Add(verTitle);

        var verBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var checkUpdBtn = new Button
        {
            Content = CreateIconLabel("\uE895", _isCheckingUpdate ? "检查中…" : "检查更新", 11.2, BrushAccent),
            IsEnabled = !_isCheckingUpdate && !_isDownloadingUpdate,
            Background = ActiveChipBgBrush,
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 10, 132, 255))),
            Padding = new Thickness(9, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "从 GitHub Releases 检查并下载新版本"
        };
        checkUpdBtn.Click += (_, _) => _ = TriggerManualUpdateCheckAsync();
        verBtns.Children.Add(checkUpdBtn);

        var winSetBtn = new Button { Content = "系统设置", FontSize = 11.2, Padding = new Thickness(9, 4.5, 9, 4.5) };
        winSetBtn.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true }); } catch { } };
        verBtns.Children.Add(winSetBtn);
        Grid.SetColumn(verBtns, 1);
        verRow.Children.Add(verBtns);
        appStack.Children.Add(verRow);

        appStack.Children.Add(CreateSettingsDivider());
        appStack.Children.Add(CreateToggleRow("每日自动检查更新", () => _config.Current.AutoCheckUpdates, v =>
        {
            _config.Current.AutoCheckUpdates = v;
            _config.Save();
        }, "\uE896", Color.FromRgb(10, 132, 255)));

        // Compact update repository row (editable on demand, stays unobtrusive at rest)
        appStack.Children.Add(CreateSettingsDivider());
        string configuredRepo = string.IsNullOrWhiteSpace(_config.Current.UpdateGitHubRepo)
            ? AppUpdateService.DefaultGitHubRepo
            : _config.Current.UpdateGitHubRepo;

        var repoRow = new Grid { MinHeight = 28, Margin = new Thickness(0, 2, 0, 4) };
        repoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        repoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var repoLabelStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        repoLabelStack.Children.Add(new TextBlock { Text = "更新源", Foreground = BrushTextSecondary, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 8, 0) });
        repoLabelStack.Children.Add(new TextBlock { Text = configuredRepo, Foreground = BrushTextPrimary, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 });
        repoRow.Children.Add(repoLabelStack);

        var editRepoBtn = new Button
        {
            Content = _editingUpdateRepo ? "收起" : "修改",
            FontSize = 11,
            Padding = new Thickness(8, 2.5, 8, 2.5),
            Background = QuietChipBgBrush,
            BorderThickness = new Thickness(0)
        };
        editRepoBtn.Click += (_, _) => { _editingUpdateRepo = !_editingUpdateRepo; RefreshSettingsNotifyIfVisible(); };
        Grid.SetColumn(editRepoBtn, 1);
        repoRow.Children.Add(editRepoBtn);
        appStack.Children.Add(repoRow);

        if (_editingUpdateRepo)
        {
            var repoEditRow = new Grid { Margin = new Thickness(0, 2, 0, 8) };
            repoEditRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            repoEditRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            repoEditRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var repoBox = new TextBox
            {
                Text = configuredRepo,
                FontSize = 11.8,
                Height = 28,
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = "填写 owner/repo 或 GitHub 仓库链接"
            };
            repoBox.GotFocus += (_, _) => Activate();
            repoEditRow.Children.Add(repoBox);

            var saveRepoBtn = new Button
            {
                Content = "保存",
                FontSize = 11.2,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 5, 0),
                Background = ActiveChipBgBrush,
                BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 10, 132, 255)))
            };
            saveRepoBtn.Click += (_, _) =>
            {
                if (!AppUpdateService.TryNormalizeGitHubRepo(repoBox.Text, out string norm))
                {
                    ShowPanelInlineToast("仓库格式无效，请填 owner/repo");
                    return;
                }
                _config.Current.UpdateGitHubRepo = norm;
                _config.Current.SkippedUpdateVersion = "";
                _config.Save();
                _lastUpdateCheck = null;
                _updateStatusMessage = "";
                _editingUpdateRepo = false;
                ShowPanelInlineToast($"已保存更新源：{norm}");
                RefreshSettingsNotifyIfVisible();
            };
            Grid.SetColumn(saveRepoBtn, 1);
            repoEditRow.Children.Add(saveRepoBtn);

            var resetRepoBtn = new Button { Content = "默认", FontSize = 11.2, Padding = new Thickness(8, 4, 8, 4) };
            resetRepoBtn.Click += (_, _) =>
            {
                _config.Current.UpdateGitHubRepo = AppUpdateService.DefaultGitHubRepo;
                _config.Save();
                _lastUpdateCheck = null;
                _updateStatusMessage = "";
                _editingUpdateRepo = false;
                ShowPanelInlineToast("已恢复默认更新源");
                RefreshSettingsNotifyIfVisible();
            };
            Grid.SetColumn(resetRepoBtn, 2);
            repoEditRow.Children.Add(resetRepoBtn);
            appStack.Children.Add(repoEditRow);
        }

        // Dynamic update status / download banner
        if (_isCheckingUpdate || _isDownloadingUpdate || _lastUpdateCheck != null || !string.IsNullOrWhiteSpace(_updateStatusMessage))
        {
            var updBox = new Border
            {
                Background = QuietChipBgBrush,
                BorderBrush = (_lastUpdateCheck?.HasUpdate == true)
                    ? Freeze(new SolidColorBrush(Color.FromArgb(88, 10, 132, 255)))
                    : BrushCardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 4, 0, 10)
            };
            var updStack = new StackPanel();

            string statusMsg = !string.IsNullOrWhiteSpace(_updateStatusMessage)
                ? _updateStatusMessage
                : (_lastUpdateCheck?.Message ?? "");
            bool hasNew = _lastUpdateCheck is { Success: true, HasUpdate: true, Latest: not null };
            Color statusColor = _isDownloadingUpdate || hasNew
                ? Color.FromRgb(10, 132, 255)
                : (_lastUpdateCheck is { Success: true, HasUpdate: false }
                    ? Color.FromRgb(48, 209, 88)
                    : Color.FromRgb(255, 159, 10));

            var statusTextBlock = new TextBlock
            {
                Text = statusMsg,
                Foreground = Freeze(new SolidColorBrush(statusColor)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            _updateStatusTextRef = statusTextBlock;
            updStack.Children.Add(statusTextBlock);

            if (_isDownloadingUpdate)
            {
                var pBar = new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = _updateDownloadProgress * 100.0,
                    Height = 6,
                    Margin = new Thickness(0, 7, 0, 7),
                    Foreground = BrushAccent,
                    Background = Freeze(new SolidColorBrush(Color.FromArgb(32, 255, 255, 255))),
                    BorderThickness = new Thickness(0)
                };
                _updateProgressBarRef = pBar;
                updStack.Children.Add(pBar);

                var cancelBtn = new Button
                {
                    Content = "取消下载",
                    FontSize = 11.2,
                    Padding = new Thickness(10, 4, 10, 4),
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                cancelBtn.Click += (_, _) => CancelUpdateDownload();
                updStack.Children.Add(cancelBtn);
            }
            else if (hasNew && _lastUpdateCheck?.Latest is UpdateReleaseInfo rel)
            {
                string sizeLabel = rel.AssetSizeBytes > 0
                    ? $" · {rel.AssetSizeBytes / (1024.0 * 1024.0):F1} MB"
                    : "";
                string assetLabel = string.IsNullOrWhiteSpace(rel.AssetName) ? "手动下载" : $"{rel.AssetName}{sizeLabel}";
                updStack.Children.Add(new TextBlock
                {
                    Text = $"当前 v{AppUpdateService.CurrentVersionDisplay} → 最新 {rel.TagName}（{assetLabel}）",
                    Foreground = BrushTextSecondary,
                    FontSize = 11,
                    Margin = new Thickness(0, 3, 0, 0)
                });

                if (!string.IsNullOrWhiteSpace(rel.ReleaseNotes))
                {
                    string briefNotes = rel.ReleaseNotes.Length > 420 ? rel.ReleaseNotes[..420] + "…" : rel.ReleaseNotes;
                    updStack.Children.Add(new ScrollViewer
                    {
                        MaxHeight = 76,
                        Margin = new Thickness(0, 6, 0, 2),
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = new TextBlock
                        {
                            Text = briefNotes,
                            Foreground = BrushTextSecondary,
                            FontSize = 11,
                            TextWrapping = TextWrapping.Wrap,
                            LineHeight = 16
                        }
                    });
                }

                var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
                if (!string.IsNullOrWhiteSpace(rel.DownloadUrl))
                {
                    var dlBtn = new Button
                    {
                        Content = CreateIconLabel("\uE896", "下载并更新", 11.5, Brushes.White),
                        Background = BrushAccent,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(11, 5, 12, 5),
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    dlBtn.Click += (_, _) => _ = StartUpdateDownloadAsync(rel);
                    actionRow.Children.Add(dlBtn);
                }

                var pageBtn = new Button
                {
                    Content = "发布页",
                    FontSize = 11.2,
                    Padding = new Thickness(9, 4.5, 9, 4.5),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                pageBtn.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(rel.ReleaseUrl) { UseShellExecute = true }); }
                    catch { ShowPanelInlineToast("无法打开浏览器"); }
                };
                actionRow.Children.Add(pageBtn);

                var skipBtn = new Button
                {
                    Content = "忽略此版",
                    FontSize = 11.2,
                    Padding = new Thickness(9, 4.5, 9, 4.5)
                };
                skipBtn.Click += (_, _) =>
                {
                    _config.Current.SkippedUpdateVersion = rel.TagName;
                    _config.Save();
                    _lastUpdateCheck = null;
                    _updateStatusMessage = "";
                    ShowPanelInlineToast($"已忽略版本 {rel.TagName}");
                    RefreshSettingsNotifyIfVisible();
                };
                actionRow.Children.Add(skipBtn);
                updStack.Children.Add(actionRow);
            }
            else if (_lastUpdateCheck is { Success: false } failedCheck)
            {
                string releasesUrl = AppUpdateService.TryNormalizeGitHubRepo(configuredRepo, out string normR)
                    ? $"https://github.com/{normR}/releases"
                    : $"https://github.com/{AppUpdateService.DefaultGitHubRepo}/releases";
                var openRelBtn = new Button
                {
                    Content = "在浏览器中打开发布页",
                    FontSize = 11,
                    Padding = new Thickness(9, 3.5, 9, 3.5),
                    Margin = new Thickness(0, 6, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                openRelBtn.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(releasesUrl) { UseShellExecute = true }); }
                    catch { }
                };
                updStack.Children.Add(openRelBtn);
            }

            updBox.Child = updStack;
            appStack.Children.Add(updBox);
        }

        var exitBtn = new Button
        {
            Content = CreateIconLabel("\uE7E8", "退出灵动岛", 12.5, Brushes.White),
            Background = BrushDangerFill,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
            Padding = new Thickness(12, 7, 12, 7)
        };
        exitBtn.Click += (_, _) => Application.Current.Shutdown();
        appStack.Children.Add(exitBtn);
        PanelContent.Children.Add(CreateGlassCard(appStack, new Thickness(13, 11, 13, 11)));
    }

    private Grid CreateToggleRow(string label, Func<bool> getter, Action<bool> setter, string? glyph = null, Color? badgeColor = null)
    {
        var row = new Grid { MinHeight = 29, Margin = new Thickness(0, 1, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(glyph) && badgeColor.HasValue)
        {
            var badge = CreateIosIconBadge(glyph, badgeColor.Value, 26, 12);
            badge.Margin = new Thickness(0, 0, 10, 0);
            left.Children.Add(badge);
        }
        left.Children.Add(new TextBlock { Text = label, Foreground = BrushTextPrimary, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(left);

        var toggle = new CheckBox
        {
            Style = (Style)FindResource("IosToggleStyle"),
            IsChecked = getter(),
            VerticalAlignment = VerticalAlignment.Center
        };
        toggle.Click += (_, _) => setter(toggle.IsChecked == true);
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        return row;
    }
}
