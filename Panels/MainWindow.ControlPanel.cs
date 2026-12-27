using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Island.Services;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;

namespace Island;

public partial class MainWindow
{
    // ==================== 1. Apple Bento 控制中心（零同步 COM / 零锁 / 秒开快照） ====================
    private void LoadControlCenterPanel(CancellationToken panelCt = default)
    {
        int gen = _panelGeneration;

        // ROW 1: 2-Column Apple Control Center Hero Bento Grid
        var heroGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left Bento Tile: Connectivity (Wi-Fi + Bluetooth circular Apple toggles)
        var connGrid = new Grid();
        connGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        connGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var radioButtonsGrid = new Grid { Margin = new Thickness(0, 2, 0, 10) };
        radioButtonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        radioButtonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var (wifiCircle, wifiStatusTxt, wifiPanel) = CreateBentoRadioCircle("Wi-Fi", "\uE701", "读取中");
        var (btCircle, btStatusTxt, btPanel) = CreateBentoRadioCircle("蓝牙", "\uE702", "读取中");
        Grid.SetColumn(btPanel, 1);
        radioButtonsGrid.Children.Add(wifiPanel);
        radioButtonsGrid.Children.Add(btPanel);

        var connFooter = new Button
        {
            Content = CreateIconLabel("\uE701", "网络与蓝牙详情", 11.5, BrushTextSecondary),
            Background = QuietChipBgBrush,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 5, 10, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            ToolTip = "查看附近 Wi-Fi 与已配对蓝牙设备"
        };
        connFooter.Click += (_, _) => OpenPanel("连接");
        Grid.SetRow(connFooter, 1);

        connGrid.Children.Add(radioButtonsGrid);
        connGrid.Children.Add(connFooter);
        var connCard = CreateGlassCard(connGrid, new Thickness(12));
        connCard.Margin = new Thickness(0);
        heroGrid.Children.Add(connCard);

        // Instant 0ms cached Radio hydration; background refresh ONLY if TTL > 30s (cancelled on fast tab switch!)
        bool hasFreshRadio = _radioCacheTicks > 0 && Environment.TickCount64 - _radioCacheTicks < 30_000;
        if (hasFreshRadio)
        {
            if (_cachedRadioDenied) { wifiStatusTxt.Text = "需授权"; btStatusTxt.Text = "需授权"; }
            else { BindBentoRadio(wifiCircle, wifiStatusTxt, _cachedWifiRadio); BindBentoRadio(btCircle, btStatusTxt, _cachedBtRadio); }
        }
        else
        {
            if (_cachedWifiRadio != null) BindBentoRadio(wifiCircle, wifiStatusTxt, _cachedWifiRadio);
            if (_cachedBtRadio != null) BindBentoRadio(btCircle, btStatusTxt, _cachedBtRadio);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (panelCt.IsCancellationRequested) return;
                    var access = await Radio.RequestAccessAsync();
                    if (panelCt.IsCancellationRequested) return;
                    if (access != RadioAccessStatus.Allowed)
                    {
                        _cachedRadioDenied = true;
                        _radioCacheTicks = Environment.TickCount64;
                        _ = Dispatcher.BeginInvoke(() => { if (gen == _panelGeneration) { wifiStatusTxt.Text = "需授权"; btStatusTxt.Text = "需授权"; } });
                        return;
                    }
                    var radios = await Radio.GetRadiosAsync();
                    if (panelCt.IsCancellationRequested) return;
                    _cachedRadioDenied = false;
                    _cachedWifiRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
                    _cachedBtRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
                    _radioCacheTicks = Environment.TickCount64;
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (gen != _panelGeneration) return;
                        BindBentoRadio(wifiCircle, wifiStatusTxt, _cachedWifiRadio);
                        BindBentoRadio(btCircle, btStatusTxt, _cachedBtRadio);
                    });
                }
                catch { }
            }, panelCt);
        }

        // Right Column: Stacked Focus Pomodoro Tile + Screenshot/Translate Quick Tiles
        var rightCol = new Grid();
        rightCol.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightCol.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        rightCol.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top-right tile: Focus / Custom Countdown Live Activity (5m / 15m / 25m / 45m quick chips)
        var pomoStack = new StackPanel();
        var pomoRow = new Grid { Cursor = Cursors.Hand };
        pomoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pomoRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        pomoRow.Children.Add(CreateIosIconBadge("\uE916", _isPomoRunning ? Color.FromRgb(255, 69, 58) : Color.FromRgb(255, 159, 10), 28, 13, solidFill: _isPomoRunning));
        var pomoTexts = new StackPanel { Margin = new Thickness(9, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        string pomoSub = _isPomoRunning
            ? $"剩余 {FormatPomodoroRemaining(_pomoEndTime - DateTime.Now)} · 点击停止"
            : "一键开启 Live Activity";
        pomoTexts.Children.Add(new TextBlock { Text = _isPomoRunning ? "倒计时进行中" : "倒计时 · 番茄钟", Foreground = BrushTextPrimary, FontSize = 12, FontWeight = FontWeights.SemiBold });
        pomoTexts.Children.Add(new TextBlock { Text = pomoSub, Foreground = BrushTextSecondary, FontSize = 10.5, Margin = new Thickness(0, 1, 0, 0) });
        Grid.SetColumn(pomoTexts, 1);
        pomoRow.Children.Add(pomoTexts);
        pomoStack.Children.Add(pomoRow);

        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };
        foreach (int mins in new[] { 5, 15, 25, 45 })
        {
            int capturedMins = mins;
            var chip = new Button
            {
                Content = $"{mins}m",
                FontSize = 10.5,
                Foreground = BrushTextSecondary,
                MinHeight = 22,
                Padding = new Thickness(7.5, 2, 7.5, 2),
                Margin = new Thickness(0, 0, 4, 0),
                Background = QuietChipBgBrush,
                BorderThickness = new Thickness(0),
                ToolTip = $"开启 {mins} 分钟倒计时"
            };
            chip.Click += (_, e) => { e.Handled = true; StartPomodoro(capturedMins); OpenPanel("控制"); };
            presetRow.Children.Add(chip);
        }
        pomoStack.Children.Add(presetRow);

        var pomoCard = CreateGlassCard(pomoStack, new Thickness(11, 9, 11, 8));
        pomoCard.Margin = new Thickness(0);
        pomoCard.Cursor = Cursors.Hand;
        pomoCard.ToolTip = _isPomoRunning ? "点击停止倒计时" : "点击开启 25 分钟番茄钟";
        pomoCard.MouseEnter += (_, _) => pomoCard.Background = CurrentCardHoverBrush;
        pomoCard.MouseLeave += (_, _) => pomoCard.Background = CurrentCardSurfaceBrush;
        pomoCard.MouseLeftButtonDown += (_, _) =>
        {
            if (_isPomoRunning) { _isPomoRunning = false; _pomoTimer.Stop(); UpdateClock(); RefreshL1LiveStrip(); }
            else { StartPomodoro(25); }
            OpenPanel("控制");
        };
        rightCol.Children.Add(pomoCard);

        // Bottom-right split tiles: Screenshot (hides Island first!) & Clipboard Translate (inline copyable card!)
        var splitTools = new Grid();
        splitTools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        splitTools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        splitTools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var snapTile = CreateMiniBentoAction("\uE78B", "截图", Color.FromRgb(191, 90, 242), async () =>
        {
            ClosePanel(forceToL1: true);
            await Task.Delay(140);
            try { Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true }); }
            catch { ShowHardwareMicroAlert(new HardwareAlertEvent(HardwareAlertKind.PowerPluggedIn, "\uE78B", "截图启动失败", "无法打开 Windows 截图工具", Color.FromRgb(255, 69, 58))); }
        }, "先收起面板再调用 Windows 系统截图");
        splitTools.Children.Add(snapTile);

        var transTile = CreateMiniBentoAction("\uE774", "翻译", Color.FromRgb(48, 209, 88), async () =>
        {
            try
            {
                string txt = Clipboard.GetText().Trim();
                if (string.IsNullOrEmpty(txt)) { ShowPanelInlineToast("剪贴板中没有可翻译的文本"); return; }
                ShowPanelInlineToast("正在翻译剪贴板内容…");
                string res = await TranslateTextAsync(txt);
                _lastTranslationSource = txt;
                _lastTranslationResult = res;
                if (_state == IslandState.L3 && _currentPanelKey == "控制")
                    OpenPanel("控制");
            }
            catch { ShowPanelInlineToast("无法读取剪贴板"); }
        }, "翻译当前剪贴板文本并在卡片内展示可复制结果");
        Grid.SetColumn(transTile, 2);
        splitTools.Children.Add(transTile);

        Grid.SetRow(splitTools, 2);
        rightCol.Children.Add(splitTools);

        Grid.SetColumn(rightCol, 2);
        heroGrid.Children.Add(rightCol);
        PanelContent.Children.Add(heroGrid);

        // ROW 1.5 (Conditional): Inline Copyable Translation Result Card
        if (!string.IsNullOrWhiteSpace(_lastTranslationResult))
        {
            var trStack = new StackPanel();
            var trHeader = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            trHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            trHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            trHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string srcSnippet = _lastTranslationSource.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (srcSnippet.Length > 32) srcSnippet = srcSnippet[..32] + "…";
            trHeader.Children.Add(CreateIconLabel("\uE774", string.IsNullOrEmpty(srcSnippet) ? "翻译结果" : $"翻译 · {srcSnippet}", 11.5, Freeze(new SolidColorBrush(Color.FromRgb(48, 209, 88)))));

            string capturedRes = _lastTranslationResult;
            var copyTrBtn = new Button
            {
                Content = "复制译文",
                Background = BrushAccentFill,
                Foreground = Brushes.White,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                BorderThickness = new Thickness(0),
                MinHeight = 24,
                Padding = new Thickness(9, 2, 9, 2),
                Margin = new Thickness(6, 0, 4, 0),
                ToolTip = "复制译文到剪贴板"
            };
            copyTrBtn.Click += (_, _) =>
            {
                try
                {
                    _ignoreNextClipboardText = capturedRes;
                    Clipboard.SetText(capturedRes);
                    ShowPanelInlineToast("已复制译文");
                }
                catch { }
            };
            var closeTrBtn = new Button
            {
                Style = (Style)FindResource("StatusIconButtonStyle"),
                Width = 24,
                Height = 24,
                ToolTip = "关闭翻译卡片",
                Content = new TextBlock { Text = "\uE711", FontFamily = IconFontFamily, FontSize = 9.5, Foreground = BrushTextSecondary }
            };
            closeTrBtn.Click += (_, _) => { _lastTranslationSource = ""; _lastTranslationResult = ""; OpenPanel("控制"); };

            Grid.SetColumn(copyTrBtn, 1);
            Grid.SetColumn(closeTrBtn, 2);
            trHeader.Children.Add(copyTrBtn);
            trHeader.Children.Add(closeTrBtn);
            trStack.Children.Add(trHeader);

            trStack.Children.Add(new TextBlock
            {
                Text = _lastTranslationResult,
                Foreground = BrushTextPrimary,
                FontSize = 13,
                LineHeight = 19.5,
                TextWrapping = TextWrapping.Wrap
            });

            var trCard = CreateGlassCard(trStack, new Thickness(12, 10, 12, 10));
            trCard.BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(88, 48, 209, 88)));
            PanelContent.Children.Add(trCard);
        }

        // ROW 2: Unified Display, Sound, Battery & Audio Output Bento Card (zero synchronous hardware stalls!)
        var sliderStyle = (Style)FindResource("AppleSliderStyle");
        var slidersStack = new StackPanel();

        // Compact Battery header strip (renders cached state in 0ms, hydrates async off UI thread)
        var batHeader = new Grid { Margin = new Thickness(0, 0, 0, 9) };
        batHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        batHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        batHeader.Children.Add(new TextBlock { Text = "显示与声音", Foreground = BrushTextSecondary, FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var batPillHost = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(batPillHost, 1);
        batHeader.Children.Add(batPillHost);
        slidersStack.Children.Add(batHeader);

        void RenderBatteryBadge(int pct, bool charging)
        {
            if (pct < 0) { batPillHost.Content = null; return; }
            Color batColor = charging ? Color.FromRgb(48, 209, 88) : (pct <= 20 ? Color.FromRgb(255, 69, 58) : Color.FromRgb(174, 174, 182));
            batPillHost.Content = new Border
            {
                Background = Freeze(new SolidColorBrush(Color.FromArgb(24, batColor.R, batColor.G, batColor.B))),
                BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(48, batColor.R, batColor.G, batColor.B))),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(7, 2, 8, 2),
                Child = CreateIconLabel(charging ? "\uE83E" : "\uE83F", $"{pct}% · {(charging ? "充电中" : "电池")}", 11, Freeze(new SolidColorBrush(batColor)))
            };
        }
        // Zero-COM, zero-lock instantaneous Battery + Volume readout (0ms!)
        var pwrNow = NativeDesktopUtil.GetPowerStatus();
        _cachedBatteryPct = pwrNow.HasBattery ? pwrNow.BatteryPercent : -1;
        _cachedBatteryCharging = pwrNow.IsAcOnline;
        _cachedVolumePct = _sysMonitor.CachedVolume;
        if (_cachedBatteryPct >= 0) RenderBatteryBadge(_cachedBatteryPct, _cachedBatteryCharging);

        var volVal = CreateTabularValueText($"{_cachedVolumePct:F0}%", 11.5);
        volVal.Width = 34;
        volVal.TextAlignment = TextAlignment.Right;
        var volRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volRow.Children.Add(new TextBlock { Text = "\uE767", FontFamily = IconFontFamily, FontSize = 13.5, Foreground = BrushTextPrimary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0), ToolTip = "系统音量" });
        var volSlider = new Slider { Style = sliderStyle, Minimum = 0, Maximum = 100, Value = _cachedVolumePct, ToolTip = "拖动调节系统音量" };
        volSlider.ValueChanged += (_, e) =>
        {
            _cachedVolumePct = e.NewValue;
            _sysMonitor.SetVolume(e.NewValue);
            volVal.Text = $"{e.NewValue:F0}%";
        };
        Grid.SetColumn(volSlider, 1);
        Grid.SetColumn(volVal, 2);
        volRow.Children.Add(volSlider);
        volRow.Children.Add(volVal);
        slidersStack.Children.Add(volRow);

        bool hasFreshBright = _brightnessCacheTicks > 0 && Environment.TickCount64 - _brightnessCacheTicks < 15_000;
        var brightVal = CreateTabularValueText(hasFreshBright ? (_cachedBrightness >= 0 ? $"{_cachedBrightness}%" : "N/A") : "--", 11.5);
        brightVal.Width = 34;
        brightVal.TextAlignment = TextAlignment.Right;
        var brightRow = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightRow.Children.Add(new TextBlock { Text = "\uE706", FontFamily = IconFontFamily, FontSize = 13.5, Foreground = Freeze(new SolidColorBrush(Color.FromRgb(255, 214, 10))), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0), ToolTip = "屏幕亮度" });
        var brightSlider = new Slider
        {
            Style = sliderStyle,
            Minimum = 0,
            Maximum = 100,
            Value = _cachedBrightness >= 0 ? _cachedBrightness : 50,
            IsEnabled = hasFreshBright && _cachedBrightness >= 0,
            ToolTip = "拖动调节屏幕亮度"
        };
        brightSlider.ValueChanged += (_, e) =>
        {
            if (!brightSlider.IsEnabled) return;
            _cachedBrightness = (int)Math.Round(e.NewValue);
            _brightnessCacheTicks = Environment.TickCount64;
            brightVal.Text = $"{_cachedBrightness}%";
            _sysMonitor.SetBrightnessDebounced(_cachedBrightness);
        };
        Grid.SetColumn(brightSlider, 1);
        Grid.SetColumn(brightVal, 2);
        brightRow.Children.Add(brightSlider);
        brightRow.Children.Add(brightVal);
        slidersStack.Children.Add(brightRow);

        if (!hasFreshBright)
        {
            _ = SystemMonitorService.GetBrightnessAsync(panelCt).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled || panelCt.IsCancellationRequested) return;
                int b = t.Result;
                _cachedBrightness = b;
                _brightnessCacheTicks = Environment.TickCount64;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (gen != _panelGeneration) return;
                    if (b >= 0) { brightVal.Text = $"{b}%"; brightSlider.Value = b; brightSlider.IsEnabled = true; }
                    else brightVal.Text = "N/A";
                });
            }, TaskScheduler.Default);
        }

        PanelContent.Children.Add(CreateGlassCard(slidersStack, new Thickness(12, 9, 12, 9)));

        // ROW 3: Spotlight-style Web Search Bar
        var spotGrid = new Grid();
        spotGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        spotGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        spotGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        spotGrid.Children.Add(new TextBlock
        {
            Text = "\uE721",
            FontFamily = IconFontFamily,
            FontSize = 13,
            Foreground = BrushTextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0)
        });
        var searchBox = new TextBox
        {
            Height = 30,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 4, 4, 4),
            FontSize = 13,
            ToolTip = "输入关键词后按 Enter 在默认浏览器中搜索"
        };
        var searchPlaceholder = new TextBlock
        {
            Text = "搜索网页…",
            Foreground = Freeze(new SolidColorBrush(Color.FromRgb(162, 162, 172))),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0),
            IsHitTestVisible = false
        };
        searchBox.TextChanged += (_, _) => searchPlaceholder.Visibility = string.IsNullOrEmpty(searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        var searchHost = new Grid();
        searchHost.Children.Add(searchPlaceholder);
        searchHost.Children.Add(searchBox);
        var searchGoBtn = new Button { Content = "搜索", FontSize = 12, Padding = new Thickness(11, 4, 11, 4), Background = BrushNavSelected, BorderThickness = new Thickness(0), ToolTip = "使用默认浏览器搜索" };
        void DoSearch()
        {
            string q = searchBox.Text.Trim();
            if (q.Length == 0) { searchBox.Focus(); return; }
            try { Process.Start(new ProcessStartInfo($"https://www.bing.com/search?q={Uri.EscapeDataString(q)}") { UseShellExecute = true }); }
            catch { ShowPanelInlineToast("无法打开默认浏览器"); }
        }
        searchBox.GotFocus += (_, _) => Activate();
        searchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { DoSearch(); e.Handled = true; } };
        searchGoBtn.Click += (_, _) => DoSearch();
        Grid.SetColumn(searchHost, 1);
        Grid.SetColumn(searchGoBtn, 2);
        spotGrid.Children.Add(searchHost);
        spotGrid.Children.Add(searchGoBtn);
        PanelContent.Children.Add(CreateGlassCard(spotGrid, new Thickness(10, 6, 8, 6)));

        // ROW 4: Compact Power & System Quick Strip (Lock, Sleep w/ 2-click safety, Recycle Bin w/ 2-click safety)
        var actionStrip = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };

        var lockBtn = new Button
        {
            Content = CreateIconLabel("\uE72E", "锁屏", 11.5, BrushTextPrimary),
            Padding = new Thickness(11, 6, 12, 6),
            Margin = new Thickness(0, 0, 7, 6),
            ToolTip = "立即锁定 Windows 屏幕 (Win+L)"
        };
        lockBtn.Click += (_, _) => { ClosePanel(forceToL1: true); SystemMonitorService.LockScreen(); };
        actionStrip.Children.Add(lockBtn);

        bool sleepArmed = false;
        var sleepBtn = new Button
        {
            Content = CreateIconLabel("\uE708", "睡眠", 11.5, BrushTextSecondary),
            Padding = new Thickness(11, 6, 12, 6),
            Margin = new Thickness(0, 0, 7, 6),
            ToolTip = "点击两次让电脑进入睡眠状态"
        };
        sleepBtn.Click += (_, _) =>
        {
            if (!sleepArmed) { sleepArmed = true; sleepBtn.Content = "再次点击确认睡眠"; sleepBtn.Background = BrushAccentFill; sleepBtn.Foreground = Brushes.White; return; }
            sleepArmed = false;
            ClosePanel(forceToL1: true);
            SystemMonitorService.SleepComputer();
        };
        actionStrip.Children.Add(sleepBtn);

        bool recycleArmed = false;
        var recycleBtn = new Button
        {
            Content = CreateIconLabel("\uE74D", "清空回收站", 11.5, BrushTextSecondary),
            Padding = new Thickness(11, 6, 12, 6),
            Margin = new Thickness(0, 0, 7, 6),
            ToolTip = "点击两次清空 Windows 回收站"
        };
        recycleBtn.Click += (_, _) =>
        {
            if (!recycleArmed) { recycleArmed = true; recycleBtn.Content = "再次点击确认清空"; recycleBtn.Background = BrushDangerFill; recycleBtn.Foreground = Brushes.White; return; }
            recycleArmed = false;
            recycleBtn.Content = CreateIconLabel("\uE74D", "清空回收站", 11.5, BrushTextSecondary);
            recycleBtn.Background = BrushCardBg;
            recycleBtn.Foreground = BrushTextPrimary;
            ShowPanelInlineToast(SystemMonitorService.EmptyRecycleBin() ? "回收站已清空" : "回收站为空或无法清空");
        };
        actionStrip.Children.Add(recycleBtn);
        PanelContent.Children.Add(actionStrip);

        if (_config.Current.ClipboardHistory)
        {
            PanelContent.Children.Add(CreateSectionHeader("最近复制"));
            var clipStack = new StackPanel();
            if (_clipboardHistory.Count == 0)
            {
                clipStack.Children.Add(new TextBlock { Text = "复制文本后会自动暂存在这里", Foreground = BrushTextSecondary, FontSize = 12 });
            }
            else
            {
                foreach (var item in _clipboardHistory.Take(4))
                {
                    string preview = item.Replace('\n', ' ');
                    if (preview.Length > 34) preview = preview[..34] + "…";
                    var row = CreateListRowButton(preview, item);
                    string captured = item;
                    row.Click += (_, _) => { try { _ignoreNextClipboardText = captured; Clipboard.SetText(captured); ShowPanelInlineToast("已复制到剪贴板"); } catch { } };
                    clipStack.Children.Add(row);
                }
            }
            PanelContent.Children.Add(CreateGlassCard(clipStack, new Thickness(10)));
        }
    }

    private static (Border Circle, TextBlock Status, StackPanel Container) CreateBentoRadioCircle(string title, string glyph, string initStatus)
    {
        var circle = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(21),
            Background = BrushHoverBg,
            HorizontalAlignment = HorizontalAlignment.Center,
            Cursor = Cursors.Hand,
            ToolTip = $"点击开关 {title}",
            Child = new TextBlock
            {
                Text = glyph,
                FontFamily = IconFontFamily,
                FontSize = 16,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var status = new TextBlock { Text = initStatus, Foreground = BrushTextSecondary, FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(circle);
        stack.Children.Add(new TextBlock { Text = title, Foreground = BrushTextPrimary, FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) });
        stack.Children.Add(status);
        return (circle, status, stack);
    }

    private void BindBentoRadio(Border circle, TextBlock statusTxt, Radio? radio)
    {
        if (radio == null) { statusTxt.Text = "无硬件"; circle.IsEnabled = false; return; }
        void Refresh()
        {
            bool on = radio.State == RadioState.On;
            circle.Background = on ? BrushAccent : BrushHoverBg;
            statusTxt.Text = on ? "已开启" : "已关闭";
            statusTxt.Foreground = on ? BrushTextPrimary : BrushTextSecondary;
        }
        Refresh();
        circle.MouseLeftButtonDown += async (_, _) =>
        {
            circle.IsEnabled = false;
            try
            {
                bool cur = radio.State == RadioState.On;
                await radio.SetStateAsync(cur ? RadioState.Off : RadioState.On);
                Refresh();
            }
            catch { }
            finally { circle.IsEnabled = true; }
        };
    }

    private Border CreateMiniBentoAction(string glyph, string label, Color color, Action onClick, string? tooltip = null)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(CreateIosIconBadge(glyph, color, 26, 12));
        stack.Children.Add(new TextBlock { Text = label, Foreground = BrushTextPrimary, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) });

        var card = CreateGlassCard(stack, new Thickness(8, 10, 8, 10));
        card.Margin = new Thickness(0);
        card.Cursor = Cursors.Hand;
        if (!string.IsNullOrWhiteSpace(tooltip)) card.ToolTip = tooltip;
        card.MouseEnter += (_, _) => card.Background = CurrentCardHoverBrush;
        card.MouseLeave += (_, _) => card.Background = CurrentCardSurfaceBrush;
        card.MouseLeftButtonDown += (_, _) => onClick();
        return card;
    }

    private async Task<string> TranslateTextAsync(string text)
    {
        try
        {
            return await _ai.TranslateConfiguredAsync(_config.Current, text, CancellationToken.None);
        }
        catch (Exception ex)
        {
            return $"翻译失败：{ex.Message}";
        }
    }

    // ==================== 1b. 文件暂存架（Drop Shelf：拖入暂存，按住拖出） ====================
    private void LoadFileShelfPanel()
    {
        PanelContent.Children.Clear();
        var items = _fileShelf.GetSnapshot();

        var headerGrid = new Grid { Margin = new Thickness(2, 0, 2, 10) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        headerGrid.Children.Add(new TextBlock
        {
            Text = items.Count > 0 ? $"已暂存 {items.Count} 项 · 按住文件直接拖出发送" : "把文件拖到顶部灵动岛即可快速暂存",
            Foreground = BrushTextSecondary,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        if (items.Count > 0)
        {
            var dragAllBadge = new Border
            {
                Background = BrushAccentFill,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                ToolTip = "按住此处将全部暂存文件一次拖出到微信或文件夹",
                Child = CreateIconLabel("\uE898", "拖出全部", 11.5, Brushes.White)
            };
            Point dragAllStart = default;
            bool dragAllDown = false;
            dragAllBadge.MouseLeftButtonDown += (_, e) => { dragAllStart = e.GetPosition(dragAllBadge); dragAllDown = true; };
            dragAllBadge.MouseLeftButtonUp += (_, _) => dragAllDown = false;
            dragAllBadge.MouseMove += (_, e) =>
            {
                if (!dragAllDown || e.LeftButton != MouseButtonState.Pressed) return;
                var pos = e.GetPosition(dragAllBadge);
                if (Math.Abs(pos.X - dragAllStart.X) > 4 || Math.Abs(pos.Y - dragAllStart.Y) > 4)
                {
                    dragAllDown = false;
                    var paths = _fileShelf.GetAllValidPaths();
                    if (paths.Length > 0)
                    {
                        _isInternalDragOut = true;
                        try { DragDrop.DoDragDrop(dragAllBadge, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy); }
                        finally { _isInternalDragOut = false; }
                    }
                }
            };
            actions.Children.Add(dragAllBadge);

            var clearBtn = new Button { Content = "清空", FontSize = 11, Padding = new Thickness(9, 4, 9, 4) };
            clearBtn.Click += (_, _) => _fileShelf.Clear();
            actions.Children.Add(clearBtn);
        }
        Grid.SetColumn(actions, 1);
        headerGrid.Children.Add(actions);
        PanelContent.Children.Add(headerGrid);

        if (items.Count == 0)
        {
            var dropHost = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            dropHost.Children.Add(new System.Windows.Shapes.Rectangle
            {
                RadiusX = 14,
                RadiusY = 14,
                Stroke = Freeze(new SolidColorBrush(Color.FromArgb(110, 10, 132, 255))),
                StrokeThickness = 1.2,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                Fill = Freeze(new SolidColorBrush(Color.FromArgb(18, 10, 132, 255)))
            });

            var emptyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(16, 22, 16, 22) };
            emptyStack.Children.Add(new TextBlock
            {
                Text = "\uE896",
                FontFamily = IconFontFamily,
                FontSize = 28,
                Foreground = BrushAccentText,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 8)
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "将任意文件或文件夹拖到这里",
                Foreground = BrushTextPrimary,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "拖动桌面/资源管理器文件时灵动岛也会自动弹出，随时拖入跨窗口发送",
                Foreground = BrushTextSecondary,
                FontSize = 11.2,
                Margin = new Thickness(0, 4, 0, 12),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            var pickBtn = new Button { Content = CreateIconLabel("\uE8E5", "选择文件加入暂存", 11.5), Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Center };
            pickBtn.Click += (_, _) =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "选择要暂存到灵动岛的文件" };
                if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
                    _fileShelf.AddFiles(dlg.FileNames);
            };
            emptyStack.Children.Add(pickBtn);
            dropHost.Children.Add(emptyStack);
            PanelContent.Children.Add(dropHost);
            return;
        }

        // Persistent compact drop zone bar even when files are already staged
        var compactDropHost = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        compactDropHost.Children.Add(new System.Windows.Shapes.Rectangle
        {
            RadiusX = 14,
            RadiusY = 14,
            Stroke = Freeze(new SolidColorBrush(Color.FromArgb(100, 96, 165, 250))),
            StrokeThickness = 1.1,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            Fill = Freeze(new SolidColorBrush(Color.FromArgb(16, 10, 132, 255)))
        });
        var compactRow = new Grid { Margin = new Thickness(12, 9, 10, 9) };
        compactRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        compactRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var dropHint = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        dropHint.Children.Add(new TextBlock
        {
            Text = "\uE896",
            FontFamily = IconFontFamily,
            FontSize = 14,
            Foreground = BrushAccentText,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        dropHint.Children.Add(new TextBlock
        {
            Text = "拖入更多文件到此处暂存",
            Foreground = BrushTextPrimary,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });
        compactRow.Children.Add(dropHint);
        var addMoreBtn = new Button { Content = "+ 添加文件", FontSize = 11, Padding = new Thickness(9, 4, 9, 4) };
        addMoreBtn.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "选择要暂存到灵动岛的文件" };
            if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
                _fileShelf.AddFiles(dlg.FileNames);
        };
        Grid.SetColumn(addMoreBtn, 1);
        compactRow.Children.Add(addMoreBtn);
        compactDropHost.Children.Add(compactRow);
        PanelContent.Children.Add(compactDropHost);

        foreach (var item in items)
        {
            var rowGrid = new Grid { Cursor = Cursors.Hand, Background = Brushes.Transparent };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconBorder = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = BrushHoverBg, VerticalAlignment = VerticalAlignment.Center };
            if (item.Icon != null)
                iconBorder.Child = new Image { Source = item.Icon, Width = 22, Height = 22, Stretch = Stretch.Uniform };
            else
                iconBorder.Child = new TextBlock { Text = "\uE8A5", FontFamily = IconFontFamily, FontSize = 14, Foreground = BrushTextPrimary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

            var textStack = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock { Text = item.FileName, Foreground = BrushTextPrimary, FontSize = 13, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
            textStack.Children.Add(new TextBlock { Text = $"{item.SizeText}  ·  按住拖出，双击打开", Foreground = BrushTextSecondary, FontSize = 11, Margin = new Thickness(0, 1.5, 0, 0) });

            var removeBtn = new Button
            {
                Style = (Style)FindResource("StatusIconButtonStyle"),
                Width = 28,
                Height = 28,
                ToolTip = "移出暂存架",
                Content = new TextBlock { Text = "\uE711", FontFamily = IconFontFamily, FontSize = 10, Foreground = BrushTextSecondary }
            };
            var captured = item;
            removeBtn.Click += (_, e) => { e.Handled = true; _fileShelf.Remove(captured.FullPath); };

            Grid.SetColumn(textStack, 1);
            Grid.SetColumn(removeBtn, 2);
            rowGrid.Children.Add(iconBorder);
            rowGrid.Children.Add(textStack);
            rowGrid.Children.Add(removeBtn);

            var card = CreateGlassCard(rowGrid, new Thickness(10, 8, 10, 8));
            card.Margin = new Thickness(0, 0, 0, 7);

            Point dragStart = default;
            bool isDown = false;
            rowGrid.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2)
                {
                    isDown = false;
                    try { Process.Start(new ProcessStartInfo(captured.FullPath) { UseShellExecute = true }); } catch { }
                    return;
                }
                dragStart = e.GetPosition(rowGrid);
                isDown = true;
            };
            rowGrid.MouseLeftButtonUp += (_, _) => isDown = false;
            rowGrid.MouseMove += (_, e) =>
            {
                if (!isDown || e.LeftButton != MouseButtonState.Pressed) return;
                var pos = e.GetPosition(rowGrid);
                if (Math.Abs(pos.X - dragStart.X) > 4 || Math.Abs(pos.Y - dragStart.Y) > 4)
                {
                    isDown = false;
                    if (System.IO.File.Exists(captured.FullPath) || System.IO.Directory.Exists(captured.FullPath))
                    {
                        _isInternalDragOut = true;
                        try { DragDrop.DoDragDrop(card, new DataObject(DataFormats.FileDrop, new[] { captured.FullPath }), DragDropEffects.Copy); }
                        finally { _isInternalDragOut = false; }
                    }
                    else
                        ShowPanelInlineToast("原文件已移动或删除");
                }
            };
            card.MouseEnter += (_, _) => card.Background = CurrentCardHoverBrush;
            card.MouseLeave += (_, _) => card.Background = CurrentCardSurfaceBrush;
            PanelContent.Children.Add(card);
        }
    }


    // ==================== 6. 连接面板（合并 Wi-Fi 与蓝牙） ====================
    private async Task LoadConnectivityPanelAsync()
    {
        int gen = _panelGeneration;
        var loading = new TextBlock { Text = "正在读取无线硬件状态…", Foreground = BrushTextSecondary, FontSize = 12.5, Margin = new Thickness(4, 6, 4, 8) };
        PanelContent.Children.Add(loading);

        RadioAccessStatus access;
        try { access = await Radio.RequestAccessAsync(); }
        catch { access = RadioAccessStatus.DeniedBySystem; }
        if (gen != _panelGeneration) return;
        PanelContent.Children.Remove(loading);

        if (access != RadioAccessStatus.Allowed)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = "需要 Windows 允许访问无线设备才能控制 Wi-Fi 与蓝牙。", Foreground = BrushTextSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
            var btn = new Button { Content = "打开无线设备隐私设置", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
            btn.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("ms-settings:privacy-radios") { UseShellExecute = true }); } catch { } };
            stack.Children.Add(btn);
            PanelContent.Children.Add(CreateGlassCard(stack));
            return;
        }

        var radios = await Radio.GetRadiosAsync();
        if (gen != _panelGeneration) return;

        // Top radio toggle strip
        var toggleGrid = new Grid();
        toggleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toggleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var wifiRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
        var btRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);

        toggleGrid.Children.Add(CreateRadioTile("Wi-Fi", "\uE701", wifiRadio, new Thickness(0, 0, 5, 0)));
        var btTile = CreateRadioTile("蓝牙", "\uE702", btRadio, new Thickness(5, 0, 0, 0));
        Grid.SetColumn(btTile, 1);
        toggleGrid.Children.Add(btTile);
        PanelContent.Children.Add(toggleGrid);

        // Nearby Wi-Fi list
        if (wifiRadio?.State == RadioState.On)
        {
            PanelContent.Children.Add(CreateSectionHeader("附近 Wi-Fi"));
            var wifiList = new StackPanel();
            try
            {
                var adapters = await WiFiAdapter.FindAllAdaptersAsync();
                if (gen != _panelGeneration) return;
                if (adapters.Count > 0)
                {
                    var adapter = adapters[0];
                    await adapter.ScanAsync();
                    if (gen != _panelGeneration) return;
                    var connected = await adapter.NetworkAdapter.GetConnectedProfileAsync();
                    var nets = adapter.NetworkReport.AvailableNetworks
                        .Where(n => !string.IsNullOrWhiteSpace(n.Ssid))
                        .GroupBy(n => n.Ssid)
                        .Select(g => g.OrderByDescending(x => x.NetworkRssiInDecibelMilliwatts).First())
                        .OrderByDescending(n => n.NetworkRssiInDecibelMilliwatts)
                        .Take(5);
                    foreach (var net in nets)
                    {
                        bool isConn = connected != null && connected.ProfileName == net.Ssid;
                        var row = CreateListRowButton(isConn ? $"{net.Ssid}  · 已连接" : net.Ssid, net.Ssid);
                        var captured = net;
                        row.Click += async (_, _) =>
                        {
                            try
                            {
                                if (isConn) adapter.Disconnect();
                                else
                                {
                                    var res = await adapter.ConnectAsync(captured, WiFiReconnectionKind.Automatic);
                                    if (res.ConnectionStatus != WiFiConnectionStatus.Success)
                                        ShowPanelInlineToast("连接失败，该网络可能需要输入密码");
                                }
                                OpenPanel("连接");
                            }
                            catch (Exception ex) { ShowPanelInlineToast($"Wi-Fi 操作失败：{ex.Message}"); }
                        };
                        wifiList.Children.Add(row);
                    }
                }
            }
            catch { wifiList.Children.Add(new TextBlock { Text = "扫描 Wi-Fi 需开启系统定位服务", Foreground = BrushTextSecondary, FontSize = 12 }); }
            PanelContent.Children.Add(CreateGlassCard(wifiList, new Thickness(10)));
        }

        // Paired Bluetooth devices
        if (btRadio?.State == RadioState.On)
        {
            PanelContent.Children.Add(CreateSectionHeader("已配对蓝牙设备"));
            var btList = new StackPanel();
            try
            {
                var devs = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true));
                if (gen != _panelGeneration) return;
                if (!devs.Any())
                {
                    btList.Children.Add(new TextBlock { Text = "暂无已配对设备", Foreground = BrushTextSecondary, FontSize = 12 });
                }
                else
                {
                    foreach (var dev in devs.Take(5))
                    {
                        var row = CreateListRowButton(dev.Name, "点击打开蓝牙设置");
                        row.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); } catch { } };
                        btList.Children.Add(row);
                    }
                }
            }
            catch { btList.Children.Add(new TextBlock { Text = "无法读取蓝牙列表", Foreground = BrushTextSecondary, FontSize = 12 }); }
            PanelContent.Children.Add(CreateGlassCard(btList, new Thickness(10)));
        }
    }

    private Border CreateRadioTile(string name, string glyph, Radio? radio, Thickness margin)
    {
        bool isOn = radio?.State == RadioState.On;
        var statusTxt = new TextBlock { Text = radio == null ? "未检测到" : (isOn ? "已开启" : "已关闭"), Foreground = BrushTextSecondary, FontSize = 11.5 };
        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFontFamily, FontSize = 18, Foreground = BrushTextPrimary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        var texts = new StackPanel();
        texts.Children.Add(new TextBlock { Text = name, Foreground = BrushTextPrimary, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
        texts.Children.Add(statusTxt);
        stack.Children.Add(texts);

        var card = new Border
        {
            Background = isOn ? BrushAccent : BrushCardBg,
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(margin.Left, 0, margin.Right, 10),
            Cursor = radio != null ? Cursors.Hand : Cursors.Arrow,
            Child = stack
        };

        if (radio != null)
        {
            card.MouseLeftButtonDown += async (_, _) =>
            {
                card.IsEnabled = false;
                try
                {
                    bool cur = radio.State == RadioState.On;
                    var res = await radio.SetStateAsync(cur ? RadioState.Off : RadioState.On);
                    if (res == RadioAccessStatus.Allowed) OpenPanel("连接");
                }
                catch { }
                finally { card.IsEnabled = true; }
            };
        }

        return card;
    }

    private void OpenQrCodePanel(string url)
    {
        _leaveL2Timer.Stop();
        _state = IslandState.L3;
        _currentPanelKey = "控制";
        _panelGeneration++;
        UpdatePanelNavigationSelection();
        PanelScroll.Visibility = Visibility.Visible;
        FullHeightPanelHost.Visibility = Visibility.Collapsed;
        PanelContent.Children.Clear();
        ComputeAndAnimateState();

        var st = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        st.Children.Add(new TextBlock { Text = "手机扫码打开链接", Foreground = BrushTextPrimary, FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 10) });

        var qrBmp = SmartClipboardService.RenderQrBitmap(url, 188);
        if (qrBmp != null)
        {
            var qrFrame = new Border
            {
                Background = Brushes.White,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(10),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 10),
                Child = new Image { Source = qrBmp, Width = 176, Height = 176, Stretch = Stretch.Uniform }
            };
            RenderOptions.SetBitmapScalingMode(qrFrame, BitmapScalingMode.NearestNeighbor);
            st.Children.Add(qrFrame);
        }
        else
        {
            st.Children.Add(new TextBlock { Text = "链接过长，无法生成二维码", Foreground = BrushDanger, FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 12) });
        }

        st.Children.Add(new TextBlock
        {
            Text = url,
            Foreground = BrushTextSecondary,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 360,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var openUrlBtn = new Button { Content = "在浏览器打开", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        openUrlBtn.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } };
        var backBtn = new Button { Content = "关闭", Padding = new Thickness(14, 6, 14, 6) };
        backBtn.Click += (_, _) => ClosePanel();
        btns.Children.Add(openUrlBtn);
        btns.Children.Add(backBtn);
        st.Children.Add(btns);

        PanelContent.Children.Add(CreateGlassCard(st, new Thickness(16)));
    }

}
