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
using AudioSwitcher.AudioApi.CoreAudio;
using Island.Services;
using NAudio.Wave;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Power;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;

namespace Island;

public partial class MainWindow
{
    private static readonly Lazy<CoreAudioController> LazyAudioController = new(() => new CoreAudioController());
    private CancellationTokenSource? _appsPanelCts;

    private void BuildPanelNavigation()
    {
        (string Key, string Label)[] sections =
        {
            ("快捷", "快捷"),
            ("暂存", "暂存"),
            ("音乐", "音乐"),
            ("消息", "消息"),
            ("应用", "应用"),
            ("天气", "天气"),
            ("连接", "连接"),
            ("设置", "设置")
        };

        PanelNavigation.Children.Clear();
        foreach (var (key, label) in sections)
        {
            var txt = new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                Foreground = BrushTextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var pill = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 5, 8, 5),
                Child = txt
            };
            var btn = new Button
            {
                Tag = key,
                Content = pill,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Margin = new Thickness(1, 0, 1, 0),
                Cursor = Cursors.Hand
            };
            btn.MouseEnter += (_, _) =>
            {
                if (!string.Equals(_currentPanelKey, key, StringComparison.Ordinal)) pill.Background = BrushHoverBg;
            };
            btn.MouseLeave += (_, _) =>
            {
                if (!string.Equals(_currentPanelKey, key, StringComparison.Ordinal)) pill.Background = Brushes.Transparent;
            };
            btn.Click += (_, _) => OpenPanel(key);
            PanelNavigation.Children.Add(btn);
        }
    }

    private void UpdatePanelNavigationSelection()
    {
        foreach (var btn in PanelNavigation.Children.OfType<Button>())
        {
            bool active = string.Equals(btn.Tag as string, _currentPanelKey, StringComparison.Ordinal);
            if (btn.Content is Border pill && pill.Child is TextBlock txt)
            {
                pill.Background = active ? BrushNavSelected : Brushes.Transparent;
                txt.Foreground = active ? Brushes.White : BrushTextSecondary;
                txt.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
    }

    private void ClosePanel()
    {
        if (_state != IslandState.L3) return;
        StopAudioVisualizer();
        _appsPanelCts?.Cancel();
        _panelGeneration++;
        _currentPanelKey = "";
        PanelInlineToast.Visibility = Visibility.Collapsed;
        _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
        UpdatePanelNavigationSelection();
        ComputeAndAnimateState();
    }

    private async void OpenPanel(string key)
    {
        if (key != "音乐") StopAudioVisualizer();
        if (key != "应用") _appsPanelCts?.Cancel();

        _leaveL2Timer.Stop();
        _messageDismissTimer.Stop();
        _activeMessage = null;
        PanelInlineToast.Visibility = Visibility.Collapsed;

        bool wasL3 = _state == IslandState.L3;
        _state = IslandState.L3;
        _currentPanelKey = key;
        int gen = ++_panelGeneration;

        UpdatePanelNavigationSelection();
        PanelContent.Children.Clear();
        PanelScroll.ScrollToTop();

        if (!wasL3) ComputeAndAnimateState();

        try
        {
            switch (key)
            {
                case "快捷": LoadControlCenterPanel(); break;
                case "暂存": LoadFileShelfPanel(); break;
                case "音乐": LoadMusicPanel(); break;
                case "消息": await LoadMessagesPanelAsync(); break;
                case "应用": await LoadAppsPanelAsync(); break;
                case "天气": LoadWeatherPanel(); break;
                case "连接": await LoadConnectivityPanelAsync(); break;
                case "设置": LoadSettingsPanel(); break;
            }
        }
        catch (Exception ex)
        {
            if (gen == _panelGeneration)
            {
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

    private static Border CreateGlassCard(UIElement child, Thickness? padding = null)
    {
        return new Border
        {
            Background = BrushCardBg,
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15),
            Padding = padding ?? new Thickness(14),
            Margin = new Thickness(0, 0, 0, 10),
            Child = child
        };
    }

    private static TextBlock CreateSectionHeader(string title) => new()
    {
        Text = title,
        Foreground = BrushTextSecondary,
        FontSize = 11.5,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(4, 2, 0, 6)
    };

    private static Button CreateListRowButton(string text, string? tooltip = null)
    {
        var label = new TextBlock { Text = text, Foreground = BrushTextPrimary, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis };
        var surface = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 8, 10, 8), Child = label };
        var btn = new Button
        {
            Content = surface,
            ToolTip = string.IsNullOrWhiteSpace(tooltip) ? null : tooltip,
            Background = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 2),
            BorderThickness = new Thickness(0)
        };
        btn.MouseEnter += (_, _) => surface.Background = BrushHoverBg;
        btn.MouseLeave += (_, _) => surface.Background = Brushes.Transparent;
        return btn;
    }

    private static StackPanel CreateIconLabel(string mdl2Glyph, string text, double fontSize = 12.5, Brush? foreground = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock
        {
            Text = mdl2Glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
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

    // ==================== 1. 快捷控制中心 ====================
    private void LoadControlCenterPanel()
    {
        PanelContent.Children.Add(CreateSectionHeader("搜索与效率"));

        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var searchBox = new TextBox { Height = 34, ToolTip = "输入关键词后按 Enter 使用 Bing 搜索" };
        var searchBtn = new Button { Content = CreateIconLabel("\uE721", "搜索", 12), Height = 34, Background = BrushNavSelected, BorderBrush = BrushCardBorder, Padding = new Thickness(13, 0, 13, 0), Margin = new Thickness(8, 0, 0, 0) };
        void DoSearch()
        {
            string q = searchBox.Text.Trim();
            if (q.Length == 0) { searchBox.Focus(); return; }
            try { Process.Start(new ProcessStartInfo($"https://www.bing.com/search?q={Uri.EscapeDataString(q)}") { UseShellExecute = true }); }
            catch { ShowPanelInlineToast("无法打开默认浏览器"); }
        }
        searchBox.GotFocus += (_, _) => Activate();
        searchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { DoSearch(); e.Handled = true; } };
        searchBtn.Click += (_, _) => DoSearch();
        Grid.SetColumn(searchBtn, 1);
        searchGrid.Children.Add(searchBox);
        searchGrid.Children.Add(searchBtn);
        PanelContent.Children.Add(CreateGlassCard(searchGrid, new Thickness(11)));

        // Quick tools row with clean monochrome Fluent glyphs
        var quickWrap = new WrapPanel();

        var snapBtn = new Button { Content = CreateIconLabel("\uE78B", "截图", 12), Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 8) };
        snapBtn.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true }); } catch { ShowPanelInlineToast("无法启动系统截图"); } };
        quickWrap.Children.Add(snapBtn);

        var transBtn = new Button { Content = CreateIconLabel("\uE774", "翻译剪贴板", 12), Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 8) };
        transBtn.Click += async (_, _) =>
        {
            try
            {
                string txt = Clipboard.GetText().Trim();
                if (string.IsNullOrEmpty(txt)) { ShowPanelInlineToast("剪贴板中没有文本"); return; }
                transBtn.IsEnabled = false;
                transBtn.Content = "翻译中…";
                string res = await TranslateTextAsync(txt);
                ShowPanelInlineToast($"翻译结果：{res}");
            }
            catch { ShowPanelInlineToast("无法读取剪贴板"); }
            finally { transBtn.IsEnabled = true; transBtn.Content = CreateIconLabel("\uE774", "翻译剪贴板", 12); }
        };
        quickWrap.Children.Add(transBtn);

        bool recycleArmed = false;
        var recycleBtn = new Button { Content = CreateIconLabel("\uE74D", "清空回收站", 12), Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 8) };
        recycleBtn.Click += (_, _) =>
        {
            if (!recycleArmed)
            {
                recycleArmed = true;
                recycleBtn.Content = "再次点击确认清空";
                recycleBtn.Background = BrushDanger;
                return;
            }
            recycleArmed = false;
            recycleBtn.Content = CreateIconLabel("\uE74D", "清空回收站", 12);
            recycleBtn.Background = BrushCardBg;
            ShowPanelInlineToast(SystemMonitorService.EmptyRecycleBin() ? "回收站已清空" : "回收站为空或无法清空");
        };
        quickWrap.Children.Add(recycleBtn);
        PanelContent.Children.Add(CreateGlassCard(quickWrap, new Thickness(11, 11, 11, 3)));

        // Focus Pomodoro
        PanelContent.Children.Add(CreateSectionHeader("专注计时"));
        var pomoStack = new StackPanel { Orientation = Orientation.Horizontal };
        if (_isPomoRunning)
        {
            pomoStack.Children.Add(CreateIconLabel("\uE916", "专注倒计时进行中", 12.5));
            var stopBtn = new Button { Content = "结束", Background = BrushDanger, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(12, 0, 0, 0) };
            stopBtn.Click += (_, _) => { _isPomoRunning = false; _pomoTimer.Stop(); UpdateClock(); OpenPanel("快捷"); };
            pomoStack.Children.Add(stopBtn);
        }
        else
        {
            var minsBox = new TextBox { Text = "25", Width = 52, Height = 32, TextAlignment = TextAlignment.Center, Padding = new Thickness(4) };
            minsBox.GotFocus += (_, _) => Activate();
            pomoStack.Children.Add(minsBox);
            pomoStack.Children.Add(new TextBlock { Text = "分钟", Foreground = BrushTextSecondary, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 12, 0) });
            var startBtn = new Button { Content = CreateIconLabel("\uE768", "开始专注", 12), Background = BrushNavSelected, Padding = new Thickness(13, 6, 13, 6) };
            startBtn.Click += (_, _) =>
            {
                if (int.TryParse(minsBox.Text, out int m) && m is > 0 and <= 180)
                {
                    StartPomodoro(m);
                    OpenPanel("快捷");
                }
                else ShowPanelInlineToast("请输入 1 到 180 之间的分钟数");
            };
            pomoStack.Children.Add(startBtn);
        }
        PanelContent.Children.Add(CreateGlassCard(pomoStack, new Thickness(11)));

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
                    row.Click += (_, _) => { try { Clipboard.SetText(captured); ShowPanelInlineToast("已复制到剪贴板"); } catch { } };
                    clipStack.Children.Add(row);
                }
            }
            PanelContent.Children.Add(CreateGlassCard(clipStack, new Thickness(10)));
        }
    }

    private static async Task<string> TranslateTextAsync(string text)
    {
        try
        {
            string url = $"https://v.api.aa1.cn/api/api-fanyi-rm-ms/index.php?msg={Uri.EscapeDataString(text)}";
            string res = await App.SharedHttp.GetStringAsync(url);
            if (!string.IsNullOrWhiteSpace(res)) return res.Trim();
        }
        catch { }
        return "网络异常，翻译失败";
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
                Background = BrushAccent,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                ToolTip = "按住此处将全部暂存文件一次拖出到微信或文件夹",
                Child = CreateIconLabel("\uE898", "拖出全部", 11)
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
                        DragDrop.DoDragDrop(dragAllBadge, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy);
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
            var emptyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 22) };
            emptyStack.Children.Add(new TextBlock
            {
                Text = "\uE896",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 28,
                Foreground = BrushTextSecondary,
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
                Text = "切换窗口后，按住文件即可直接拖入微信、QQ 或浏览器上传框",
                Foreground = BrushTextSecondary,
                FontSize = 11.5,
                Margin = new Thickness(0, 4, 0, 12),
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
            PanelContent.Children.Add(CreateGlassCard(emptyStack));
            return;
        }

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
                iconBorder.Child = new TextBlock { Text = "\uE8A5", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14, Foreground = BrushTextPrimary, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

            var textStack = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock { Text = item.FileName, Foreground = BrushTextPrimary, FontSize = 13, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
            textStack.Children.Add(new TextBlock { Text = $"{item.SizeText}  ·  按住拖出，双击打开", Foreground = BrushTextSecondary, FontSize = 11, Margin = new Thickness(0, 1.5, 0, 0) });

            var removeBtn = new Button
            {
                Style = (Style)FindResource("StatusIconButtonStyle"),
                Width = 24,
                Height = 24,
                ToolTip = "移出暂存架",
                Content = new TextBlock { Text = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Foreground = BrushTextSecondary }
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
                        DragDrop.DoDragDrop(card, new DataObject(DataFormats.FileDrop, new[] { captured.FullPath }), DragDropEffects.Copy);
                    else
                        ShowPanelInlineToast("原文件已移动或删除");
                }
            };
            card.MouseEnter += (_, _) => card.Background = BrushHoverBg;
            card.MouseLeave += (_, _) => card.Background = BrushCardBg;
            PanelContent.Children.Add(card);
        }
    }

    // ==================== 2. 音乐面板（网易云 + QQ 音乐 + 透明玻璃歌词） ====================
    private void LoadMusicPanel()
    {
        PanelContent.Children.Clear();
        _musicProgressBar = null;
        _musicTimeText = null;
        _musicPlayGlyph = null;
        _lyricStack = null;
        _lyricScroll = null;

        // Top source & status pill
        var statusRow = new Grid { Margin = new Thickness(2, 0, 2, 10) };
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        statusRow.Children.Add(new TextBlock { Text = _mediaState.StatusText, Foreground = BrushTextSecondary, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center });

        var openPlayerBtn = new Button { Content = "打开播放器", FontSize = 11, Padding = new Thickness(9, 4, 9, 4), Visibility = _mediaState.SourceKind is MediaSourceKind.NetEase or MediaSourceKind.QQMusic ? Visibility.Visible : Visibility.Collapsed };
        openPlayerBtn.Click += (_, _) => _media.FocusActivePlayerWindow();
        Grid.SetColumn(openPlayerBtn, 1);
        statusRow.Children.Add(openPlayerBtn);
        PanelContent.Children.Add(statusRow);

        if (!_mediaState.HasTrack)
        {
            var emptyStack = new StackPanel();
            emptyStack.Children.Add(new TextBlock { Text = "当前未播放音乐", Foreground = BrushTextPrimary, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "支持网易云音乐与 QQ 音乐自动上岛：\n• 优先对接 Windows 系统媒体控制（SMTC）获取封面与实时进度\n• 网易云支持无 SMTC 时的 cloudmusic.elog 精准进度与逐句歌词\n• QQ 音乐支持无 SMTC 时的窗口识别与 QQ 音乐歌词库匹配",
                Foreground = BrushTextSecondary,
                FontSize = 12,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap
            });
            PanelContent.Children.Add(CreateGlassCard(emptyStack));
            return;
        }

        // Track card (Album Art + Title + Artist + Progress)
        var trackGrid = new Grid();
        trackGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        trackGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var coverBorder = new Border
        {
            Width = 68,
            Height = 68,
            CornerRadius = new CornerRadius(14),
            Background = BrushHoverBg,
            ClipToBounds = true,
            Cursor = Cursors.Hand,
            ToolTip = "点击切换至播放器窗口"
        };
        coverBorder.MouseLeftButtonDown += (_, _) => _media.FocusActivePlayerWindow();

        if (_mediaState.AlbumArt != null)
        {
            var img = new Image { Source = _mediaState.AlbumArt, Width = 68, Height = 68, Stretch = Stretch.UniformToFill };
            img.Clip = new RectangleGeometry(new Rect(0, 0, 68, 68), 14, 14);
            coverBorder.Child = img;
        }
        else
        {
            coverBorder.Child = new TextBlock
            {
                Text = "\uE8D6",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 26,
                Foreground = BrushTextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        trackGrid.Children.Add(coverBorder);

        var infoStack = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(new TextBlock
        {
            Text = _mediaState.Title,
            Foreground = BrushTextPrimary,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        infoStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_mediaState.Artist) ? _mediaState.SourceLabel : $"{_mediaState.Artist} · {_mediaState.SourceLabel}",
            Foreground = BrushTextSecondary,
            FontSize = 12.5,
            Margin = new Thickness(0, 3, 0, 8),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        _musicProgressBar = new ProgressBar
        {
            Style = (Style)FindResource("AppleProgressBarStyle"),
            Minimum = 0,
            Maximum = 100,
            Foreground = _mediaState.SourceKind == MediaSourceKind.QQMusic ? BrushWeChat : BrushTextPrimary
        };
        infoStack.Children.Add(_musicProgressBar);

        _musicTimeText = new TextBlock
        {
            Text = _mediaState.Duration > TimeSpan.Zero ? $"{_media.CurrentPosition:mm\\:ss} / {_mediaState.Duration:mm\\:ss}" : "实时同步",
            Foreground = BrushTextSecondary,
            FontSize = 10.5,
            Margin = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        infoStack.Children.Add(_musicTimeText);

        Grid.SetColumn(infoStack, 1);
        trackGrid.Children.Add(infoStack);
        PanelContent.Children.Add(CreateGlassCard(trackGrid, new Thickness(12)));

        // Controls row (always enabled: SMTC + SendInput media-key fallback!)
        var ctrlRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };
        var btnPrev = CreateRoundMediaBtn("\uE892", 38, isPrimary: false);
        var btnPlay = CreateRoundMediaBtn(_mediaState.IsPlaying ? "\uE769" : "\uE768", 46, isPrimary: true);
        _musicPlayGlyph = (btnPlay.Content as Border)?.Child as TextBlock;
        var btnNext = CreateRoundMediaBtn("\uE893", 38, isPrimary: false);

        btnPrev.Click += async (_, _) => await _media.PreviousTrackAsync();
        btnPlay.Click += async (_, _) => await _media.TogglePlayPauseAsync();
        btnNext.Click += async (_, _) => await _media.NextTrackAsync();

        var spectrumBtn = new Button { Content = "频谱", FontSize = 11.5, Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        spectrumBtn.Click += (_, _) =>
        {
            if (_visualizerCanvas == null) return;
            bool enable = _visualizerCanvas.Visibility != Visibility.Visible;
            _visualizerCanvas.Visibility = enable ? Visibility.Visible : Visibility.Collapsed;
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

        // Glass-native Lyrics ScrollViewer using OpacityMask (zero opaque black gradients!)
        var scroll = new ScrollViewer
        {
            Height = 132,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            OpacityMask = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Colors.Transparent, 0.0),
                    new GradientStop(Colors.White, 0.2),
                    new GradientStop(Colors.White, 0.8),
                    new GradientStop(Colors.Transparent, 1.0)
                }
            }
        };

        _lyricStack = new StackPanel { Margin = new Thickness(0, 26, 0, 26) };
        var lyrics = _media.CurrentLyrics;
        if (lyrics.Count == 0)
        {
            _lyricStack.Children.Add(new TextBlock
            {
                Text = "暂无匹配歌词",
                Foreground = BrushTextSecondary,
                FontSize = 13,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 24, 0, 0)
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
                    FontSize = 13,
                    Opacity = 0.55,
                    Margin = new Thickness(4, 6, 4, 6),
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center
                });
            }
        }

        scroll.Content = _lyricStack;
        _lyricScroll = scroll;
        PanelContent.Children.Add(scroll);
        _currentLyricIndex = -1;
        UpdateLyricAndWave();
    }

    private Button CreateRoundMediaBtn(string glyph, int size, bool isPrimary)
    {
        var defaultBg = isPrimary ? BrushAccent : BrushCardBg;
        var border = new Border { Background = defaultBg, CornerRadius = new CornerRadius(size / 2.0) };
        border.Child = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            Foreground = BrushTextPrimary,
            FontSize = size * 0.36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var btn = new Button
        {
            Content = border,
            Width = size,
            Height = size,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(8, 0, 8, 0)
        };
        btn.MouseEnter += (_, _) => border.Background = BrushHoverBg;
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

                    // Subtle bell-curve shaping so outer bars taper gracefully
                    double bell = 1.0 - 0.35 * norm * norm;
                    double raw = Math.Clamp(Math.Log10(1.0 + mag * 3.8) * 0.92 * bell, 0.08, 1.0);
                    double prev = _spectrumBars[b];
                    nextBars[b] = raw > prev ? prev * 0.45 + raw * 0.55 : prev * 0.78 + raw * 0.22;
                }

                Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                {
                    if (!_visualizerActive || _visualizerScales == null) return;
                    for (int i = 0; i < barCount && i < _visualizerScales.Length; i++)
                    {
                        _spectrumBars[i] = nextBars[i];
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

        // Quick jump + test buttons for WeChat & QQ
        var quickChatRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var wechatBtn = new Button { Content = "打开微信", Background = BrushWeChat, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        wechatBtn.Click += (_, _) => MessageIslandService.FocusSourceApp(IslandMessageSource.WeChat);
        var qqBtn = new Button { Content = "打开 QQ", Background = BrushQQ, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        qqBtn.Click += (_, _) => MessageIslandService.FocusSourceApp(IslandMessageSource.QQ);
        var testWechatBtn = new Button { Content = "测试微信上岛", Padding = new Thickness(11, 6, 11, 6) };
        testWechatBtn.Click += (_, _) =>
        {
            ClosePanel();
            _messages.TriggerTestMessage(IslandMessageSource.WeChat);
        };
        quickChatRow.Children.Add(wechatBtn);
        quickChatRow.Children.Add(qqBtn);
        quickChatRow.Children.Add(testWechatBtn);
        PanelContent.Children.Add(quickChatRow);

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
            var openBtn = new Button { Content = "前往 Windows 通知权限设置", Background = BrushAccent, Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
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
                Text = "暂无新消息。收到微信、QQ 或系统通知时，灵动岛会自动以液态玻璃卡片弹出提醒。",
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

            var badge = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(9),
                Background = msg.Source switch
                {
                    IslandMessageSource.WeChat => BrushWeChat,
                    IslandMessageSource.QQ => BrushQQ,
                    _ => BrushAccent
                },
                VerticalAlignment = VerticalAlignment.Center
            };
            if (msg.Source == IslandMessageSource.WeChat)
                badge.Child = new TextBlock { Text = "微", Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            else if (msg.Source == IslandMessageSource.QQ)
                badge.Child = new TextBlock { Text = "QQ", Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            else if (msg.Icon != null)
                badge.Child = new Image { Source = msg.Icon, Width = 18, Height = 18 };
            else
                badge.Child = new TextBlock { Text = "通", Foreground = Brushes.White, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

            var textStack = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock { Text = $"{msg.Sender}  ·  {msg.AppName}", Foreground = BrushTextSecondary, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
            textStack.Children.Add(new TextBlock { Text = msg.Preview, Foreground = BrushTextPrimary, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });

            var timeLabel = new TextBlock { Text = msg.Timestamp.ToString("HH:mm"), Foreground = BrushTextSecondary, FontSize = 11, VerticalAlignment = VerticalAlignment.Top };

            Grid.SetColumn(textStack, 1);
            Grid.SetColumn(timeLabel, 2);
            cardGrid.Children.Add(badge);
            cardGrid.Children.Add(textStack);
            cardGrid.Children.Add(timeLabel);

            var captured = msg;
            cardGrid.MouseLeftButtonDown += (_, _) =>
            {
                if (captured.Source is IslandMessageSource.WeChat or IslandMessageSource.QQ)
                    MessageIslandService.FocusSourceApp(captured.Source);
            };
            PanelContent.Children.Add(CreateGlassCard(cardGrid, new Thickness(11)));
        }
    }

    // ==================== 4. 应用面板（后台异步图标提取，零 UI 卡顿） ====================
    private async Task LoadAppsPanelAsync()
    {
        int gen = _panelGeneration;
        _appsPanelCts?.Cancel();
        _appsPanelCts?.Dispose();
        _appsPanelCts = new CancellationTokenSource();
        var token = _appsPanelCts.Token;

        var loading = new TextBlock { Text = "正在扫描应用…", Foreground = BrushTextSecondary, FontSize = 12.5, Margin = new Thickness(4, 6, 4, 8) };
        PanelContent.Children.Add(loading);

        var apps = await SystemMonitorService.ScanInstalledAppsAsync(token);
        if (gen != _panelGeneration || token.IsCancellationRequested) return;
        PanelContent.Children.Remove(loading);

        if (apps.Count == 0)
        {
            PanelContent.Children.Add(new TextBlock { Text = "未扫描到应用", Foreground = BrushTextSecondary, Margin = new Thickness(6) });
            return;
        }

        var searchBox = new TextBox { Height = 34, ToolTip = "输入应用名称筛选" };
        searchBox.GotFocus += (_, _) => Activate();
        PanelContent.Children.Add(CreateGlassCard(searchBox, new Thickness(10)));

        var countLabel = CreateSectionHeader($"应用 · {apps.Count}");
        var wrap = new WrapPanel();
        var emptyLabel = new TextBlock { Text = "没有匹配的应用", Foreground = BrushTextSecondary, Margin = new Thickness(6), Visibility = Visibility.Collapsed };

        var iconTargets = new List<(Image Img, string Path)>(apps.Count);
        foreach (var app in apps)
        {
            var img = new Image { Width = 34, Height = 34, Margin = new Thickness(0, 0, 0, 5), Stretch = Stretch.Uniform };
            iconTargets.Add((img, app.Path));

            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(img);
            stack.Children.Add(new TextBlock
            {
                Text = app.Name,
                Foreground = BrushTextPrimary,
                FontSize = 11,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 76
            });

            var item = new Button
            {
                Width = 84,
                Height = 80,
                Background = Brushes.Transparent,
                Margin = new Thickness(3),
                ToolTip = app.Name,
                Content = stack
            };
            item.MouseEnter += (_, _) => item.Background = BrushHoverBg;
            item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
            var captured = app;
            item.Click += (_, _) =>
            {
                _config.IncrementAppLaunch(captured.Name);
                try { Process.Start(new ProcessStartInfo(captured.Path) { UseShellExecute = true }); }
                catch { ShowPanelInlineToast($"无法打开 {captured.Name}"); }
            };
            wrap.Children.Add(item);
        }

        searchBox.TextChanged += (_, _) =>
        {
            string q = searchBox.Text.Trim();
            int visible = 0;
            foreach (var btn in wrap.Children.OfType<Button>())
            {
                bool match = string.IsNullOrEmpty(q) || (btn.ToolTip as string)?.Contains(q, StringComparison.CurrentCultureIgnoreCase) == true;
                btn.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (match) visible++;
            }
            countLabel.Text = $"应用 · {visible}";
            emptyLabel.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
        };

        PanelContent.Children.Add(countLabel);
        PanelContent.Children.Add(wrap);
        PanelContent.Children.Add(emptyLabel);

        // Extract icons off UI thread in batches so opening the Apps tab is instantaneous
        _ = Task.Run(() =>
        {
            foreach (var batch in iconTargets.Chunk(12))
            {
                if (token.IsCancellationRequested) return;
                var loaded = batch.Select(x => (x.Img, Icon: _iconCache.GetFileIcon(x.Path))).ToArray();
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (gen != _panelGeneration || token.IsCancellationRequested) return;
                    foreach (var (img, icon) in loaded)
                        img.Source = icon;
                });
            }
        }, token);
    }

    // ==================== 5. 天气面板 ====================
    private void FetchWeatherDataAsync()
    {
        string loc = _config.Current.CustomLocation;
        _ = Task.Run(async () =>
        {
            try
            {
                double lat = 39.9042, lon = 116.4074;
                string geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(loc)}&count=1&language=zh&format=json";
                using (var geoDoc = JsonDocument.Parse(await App.SharedHttp.GetStringAsync(geoUrl)))
                {
                    if (geoDoc.RootElement.TryGetProperty("results", out var res) && res.GetArrayLength() > 0)
                    {
                        lat = res[0].GetProperty("latitude").GetDouble();
                        lon = res[0].GetProperty("longitude").GetDouble();
                    }
                }

                string wUrl = $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m&daily=weather_code,temperature_2m_max,temperature_2m_min&timezone=auto";
                using var wDoc = JsonDocument.Parse(await App.SharedHttp.GetStringAsync(wUrl));
                var root = wDoc.RootElement;
                var info = new WeatherInfo
                {
                    CurrentTemp = Math.Round(root.GetProperty("current").GetProperty("temperature_2m").GetDouble()),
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
                        MaxTemp = Math.Round(maxs[i].GetDouble()),
                        MinTemp = Math.Round(mins[i].GetDouble())
                    });
                }

                _currentWeather = info;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    WeatherText.Text = $"{info.CurrentTemp}°";
                    if (_state == IslandState.L3 && _currentPanelKey == "天气") LoadWeatherPanel();
                });
            }
            catch { }
        });
    }

    private void LoadWeatherPanel()
    {
        PanelContent.Children.Clear();
        var locRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 10) };
        locRow.Children.Add(CreateIconLabel("\uE707", "城市", 12, BrushTextSecondary));
        var locBox = new TextBox { Text = _config.Current.CustomLocation, Width = 136, Height = 30, Padding = new Thickness(8, 3, 8, 3), FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
        locBox.GotFocus += (_, _) => Activate();
        void CommitLoc()
        {
            string val = locBox.Text.Trim();
            if (!string.IsNullOrEmpty(val) && val != _config.Current.CustomLocation)
            {
                _config.Current.CustomLocation = val;
                _config.Save();
                FetchWeatherDataAsync();
                ShowPanelInlineToast($"正在刷新「{val}」天气…");
            }
        }
        locBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitLoc(); Keyboard.ClearFocus(); e.Handled = true; } };
        locBox.LostKeyboardFocus += (_, _) => CommitLoc();
        locRow.Children.Add(locBox);
        PanelContent.Children.Add(locRow);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock { Text = $"{_currentWeather.CurrentTemp}°", Foreground = BrushTextPrimary, FontSize = 50, FontWeight = FontWeights.Light, FontFamily = new FontFamily("Bahnschrift") });
        left.Children.Add(new TextBlock { Text = GetWeatherDesc(_currentWeather.CurrentCode), Foreground = BrushTextPrimary, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) });
        left.Children.Add(new TextBlock { Text = $"湿度 {_currentWeather.Humidity}%  ·  风速 {_currentWeather.WindSpeed} km/h", Foreground = BrushTextSecondary, FontSize = 11.5 });
        grid.Children.Add(left);

        var right = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        if (_currentWeather.Daily.Count > 0)
        {
            for (int i = 0; i < Math.Min(6, _currentWeather.Daily.Count); i++)
            {
                var d = _currentWeather.Daily[i];
                var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
                row.Children.Add(new TextBlock { Text = FormatDate(d.Date, i), Foreground = BrushTextPrimary, FontSize = 12 });
                var desc = new TextBlock { Text = GetWeatherDesc(d.Code), Foreground = BrushTextSecondary, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center };
                Grid.SetColumn(desc, 1);
                var temps = new TextBlock { Text = $"{d.MaxTemp}° / {d.MinTemp}°", Foreground = BrushTextPrimary, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
                Grid.SetColumn(temps, 2);
                row.Children.Add(desc);
                row.Children.Add(temps);
                right.Children.Add(row);
            }
        }
        else
        {
            right.Children.Add(new TextBlock { Text = "正在获取天气预报…", Foreground = BrushTextSecondary, FontSize = 12 });
        }
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        PanelContent.Children.Add(CreateGlassCard(grid));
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
            var btn = new Button { Content = "打开无线设备隐私设置", Background = BrushAccent, Padding = new Thickness(12, 7, 12, 7), HorizontalAlignment = HorizontalAlignment.Left };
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
        stack.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 18, Foreground = BrushTextPrimary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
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

    // ==================== 7. 设置与液态玻璃面板 ====================
    private void LoadSettingsPanel()
    {
        PanelContent.Children.Add(CreateSectionHeader("外观与液态玻璃"));
        var glassStack = new StackPanel();

        // Refined Apple segmented control well
        var segWell = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromRgb(10, 11, 15))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var modeGrid = new Grid();
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        (GlassThemeMode Mode, string Label)[] modes =
        {
            (GlassThemeMode.PureBlack, "纯黑灵动岛"),
            (GlassThemeMode.LiquidGlass, "深邃液态玻璃"),
            (GlassThemeMode.CrystalGlass, "亮透液态玻璃")
        };
        for (int i = 0; i < modes.Length; i++)
        {
            var (mode, label) = modes[i];
            bool selected = _config.Current.ThemeMode == mode;
            var btn = new Button
            {
                Content = label,
                Height = 28,
                FontSize = 12,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Background = selected ? BrushNavSelected : Brushes.Transparent,
                BorderBrush = selected ? BrushCardBorder : Brushes.Transparent,
                Foreground = selected ? Brushes.White : BrushTextSecondary,
                Margin = new Thickness(1, 0, 1, 0)
            };
            btn.Click += (_, _) =>
            {
                _config.Current.ThemeMode = mode;
                _config.Save();
                ApplyGlassThemeSettings();
                OpenPanel("设置");
            };
            Grid.SetColumn(btn, i);
            modeGrid.Children.Add(btn);
        }
        segWell.Child = modeGrid;
        glassStack.Children.Add(segWell);

        glassStack.Children.Add(CreateToggleRow("GPU 位移折射滤镜 (强度 43 / 模糊 6.53)", () => _config.Current.EnableGlassRefraction, v =>
        {
            _config.Current.EnableGlassRefraction = v;
            _config.Save();
            ApplyGlassThemeSettings();
        }));
        PanelContent.Children.Add(CreateGlassCard(glassStack, new Thickness(12)));

        // Message & behavior settings
        PanelContent.Children.Add(CreateSectionHeader("微信 / QQ 与行为"));
        var behaviorStack = new StackPanel();
        behaviorStack.Children.Add(CreateToggleRow("消息通知上岛打断", () => _config.Current.NotificationInterrupt, v =>
        {
            _config.Current.NotificationInterrupt = v;
            _messages.InterruptEnabled = v;
            _config.Save();
        }));
        behaviorStack.Children.Add(CreateToggleRow("微信 / QQ 辅助弹窗感知（无侵入）", () => _config.Current.WeChatQQAssistEnabled, v =>
        {
            _config.Current.WeChatQQAssistEnabled = v;
            _messages.AssistEnabled = v;
            _config.Save();
        }));
        behaviorStack.Children.Add(CreateToggleRow("硬件微提醒（充电 / 大小写 / 蓝牙耳机）", () => _config.Current.HardwareAlertsEnabled, v =>
        {
            _config.Current.HardwareAlertsEnabled = v;
            _hwAlerts.Enabled = v;
            _config.Save();
        }));
        behaviorStack.Children.Add(CreateToggleRow("全屏应用时自动隐藏", () => _config.Current.FullScreenHide, v =>
        {
            _config.Current.FullScreenHide = v;
            _config.Save();
            OnSystemTick();
        }));
        behaviorStack.Children.Add(CreateToggleRow("开机自动启动", () => _isStartupEnabled, v =>
        {
            if (_config.SetStartup(v)) _isStartupEnabled = v;
            else ShowPanelInlineToast("无法修改开机启动项");
        }));
        behaviorStack.Children.Add(CreateToggleRow("记录本次剪贴板历史", () => _config.Current.ClipboardHistory, v =>
        {
            _config.Current.ClipboardHistory = v;
            if (!v) _clipboardHistory.Clear();
            _config.Save();
        }));
        PanelContent.Children.Add(CreateGlassCard(behaviorStack, new Thickness(12)));

        // Multi-monitor & position offset settings
        PanelContent.Children.Add(CreateSectionHeader("多显示器与位置微调"));
        var displayStack = new StackPanel();
        var screens = System.Windows.Forms.Screen.AllScreens;
        var screenWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

        void AddScreenBtn(string deviceName, string label)
        {
            bool sel = string.Equals(_config.Current.PreferredMonitor, deviceName, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Content = label,
                FontSize = 11.5,
                Background = sel ? BrushNavSelected : BrushCardBg,
                BorderBrush = sel ? BrushTextSecondary : BrushCardBorder,
                Padding = new Thickness(10, 5, 10, 5),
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

        AddScreenBtn("", "自动 (主屏)");
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            string tag = s.Primary ? "主" : "副";
            AddScreenBtn(s.DeviceName, $"屏幕 {i + 1} · {s.Bounds.Width}×{s.Bounds.Height} ({tag})");
        }
        displayStack.Children.Add(screenWrap);

        var posSliderStyle = (Style)FindResource("AppleSliderStyle");

        var topValTxt = new TextBlock { Text = $"{_config.Current.TopOffsetPx:F0} px", Foreground = BrushTextSecondary, FontSize = 11.5, FontFamily = new FontFamily("Bahnschrift") };
        var topHeader = new Grid { Margin = new Thickness(0, 2, 0, 3) };
        topHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topHeader.Children.Add(new TextBlock { Text = "顶部距离", Foreground = BrushTextPrimary, FontSize = 12 });
        Grid.SetColumn(topValTxt, 1);
        topHeader.Children.Add(topValTxt);
        var topSlider = new Slider { Style = posSliderStyle, Minimum = 0, Maximum = 40, Value = Math.Clamp(_config.Current.TopOffsetPx, 0, 40), Margin = new Thickness(0, 0, 0, 8) };
        topSlider.ValueChanged += (_, e) =>
        {
            _config.Current.TopOffsetPx = Math.Round(e.NewValue);
            topValTxt.Text = $"{_config.Current.TopOffsetPx:F0} px";
            PositionHost();
        };
        topSlider.PreviewMouseLeftButtonUp += (_, _) => _config.Save();
        displayStack.Children.Add(topHeader);
        displayStack.Children.Add(topSlider);

        var horizValTxt = new TextBlock { Text = $"{_config.Current.HorizontalOffsetPx:+#;-#;0} px", Foreground = BrushTextSecondary, FontSize = 11.5, FontFamily = new FontFamily("Bahnschrift") };
        var horizHeader = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        horizHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        horizHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        horizHeader.Children.Add(new TextBlock { Text = "水平偏移微调", Foreground = BrushTextPrimary, FontSize = 12 });
        Grid.SetColumn(horizValTxt, 1);
        horizHeader.Children.Add(horizValTxt);
        var horizSlider = new Slider { Style = posSliderStyle, Minimum = -300, Maximum = 300, Value = Math.Clamp(_config.Current.HorizontalOffsetPx, -300, 300), Margin = new Thickness(0, 0, 0, 8) };
        horizSlider.ValueChanged += (_, e) =>
        {
            _config.Current.HorizontalOffsetPx = Math.Round(e.NewValue);
            horizValTxt.Text = $"{_config.Current.HorizontalOffsetPx:+#;-#;0} px";
            PositionHost();
        };
        horizSlider.PreviewMouseLeftButtonUp += (_, _) => _config.Save();
        displayStack.Children.Add(horizHeader);
        displayStack.Children.Add(horizSlider);

        var resetPosBtn = new Button { Content = "居中重置", FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), HorizontalAlignment = HorizontalAlignment.Left };
        resetPosBtn.Click += (_, _) =>
        {
            _config.Current.TopOffsetPx = 4;
            _config.Current.HorizontalOffsetPx = 0;
            _config.Save();
            PositionHost();
            OpenPanel("设置");
        };
        displayStack.Children.Add(resetPosBtn);
        PanelContent.Children.Add(CreateGlassCard(displayStack, new Thickness(12)));

        // Hardware control with Apple Sleek Sliders & Monochrome Fluent Icons
        PanelContent.Children.Add(CreateSectionHeader("系统与硬件"));
        var hwStack = new StackPanel();

        try
        {
            var report = Battery.AggregateBattery.GetReport();
            if (report.FullChargeCapacityInMilliwattHours.HasValue && report.RemainingCapacityInMilliwattHours.HasValue && report.FullChargeCapacityInMilliwattHours.Value > 0)
            {
                double pct = (double)report.RemainingCapacityInMilliwattHours.Value / report.FullChargeCapacityInMilliwattHours.Value * 100.0;
                string status = report.Status == Windows.System.Power.BatteryStatus.Charging ? "充电中" : "使用电池";
                var batRow = CreateIconLabel("\uE83F", $"电池电量  {pct:F0}% ({status})", 12.5);
                batRow.Margin = new Thickness(0, 0, 0, 10);
                hwStack.Children.Add(batRow);
            }
        }
        catch { }

        var sliderStyle = (Style)FindResource("AppleSliderStyle");

        double curVol = _sysMonitor.GetCurrentVolume();
        var volValTxt = new TextBlock { Text = $"{curVol:F0}%", Foreground = BrushTextSecondary, FontSize = 11.5, FontFamily = new FontFamily("Bahnschrift") };
        var volHeader = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        volHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        volHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volHeader.Children.Add(CreateIconLabel("\uE767", "系统音量", 12));
        Grid.SetColumn(volValTxt, 1);
        volHeader.Children.Add(volValTxt);
        var volSlider = new Slider { Style = sliderStyle, Minimum = 0, Maximum = 100, Value = curVol, Margin = new Thickness(0, 0, 0, 10) };
        volSlider.ValueChanged += (_, e) =>
        {
            _sysMonitor.SetVolume(e.NewValue);
            volValTxt.Text = $"{e.NewValue:F0}%";
        };
        hwStack.Children.Add(volHeader);
        hwStack.Children.Add(volSlider);

        var brightValTxt = new TextBlock { Text = "读取中", Foreground = BrushTextSecondary, FontSize = 11.5, FontFamily = new FontFamily("Bahnschrift") };
        var brightHeader = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        brightHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        brightHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightHeader.Children.Add(CreateIconLabel("\uE706", "屏幕亮度", 12));
        Grid.SetColumn(brightValTxt, 1);
        brightHeader.Children.Add(brightValTxt);
        var brightSlider = new Slider { Style = sliderStyle, Minimum = 0, Maximum = 100, Value = 50, IsEnabled = false };
        brightSlider.ValueChanged += (_, e) =>
        {
            if (!brightSlider.IsEnabled) return;
            brightValTxt.Text = $"{e.NewValue:F0}%";
            _sysMonitor.SetBrightnessDebounced((int)e.NewValue);
        };
        hwStack.Children.Add(brightHeader);
        hwStack.Children.Add(brightSlider);

        int gen = _panelGeneration;
        _ = SystemMonitorService.GetBrightnessAsync().ContinueWith(t =>
        {
            int b = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (gen != _panelGeneration) return;
                if (b >= 0)
                {
                    brightValTxt.Text = $"{b}%";
                    brightSlider.Value = b;
                    brightSlider.IsEnabled = true;
                }
                else
                {
                    brightValTxt.Text = "不支持 WMI";
                }
            });
        });

        PanelContent.Children.Add(CreateGlassCard(hwStack, new Thickness(12)));

        // Audio Output Devices
        var audioHost = new WrapPanel();
        audioHost.Children.Add(new TextBlock { Text = "正在读取音频设备…", Foreground = BrushTextSecondary, FontSize = 12 });
        PanelContent.Children.Add(CreateSectionHeader("音频输出设备"));
        PanelContent.Children.Add(CreateGlassCard(audioHost, new Thickness(12, 10, 12, 4)));

        _ = Task.Run(() =>
        {
            try
            {
                var ctrl = LazyAudioController.Value;
                var defId = ctrl.DefaultPlaybackDevice?.Id;
                var list = ctrl.GetPlaybackDevices(AudioSwitcher.AudioApi.DeviceState.Active).Take(4).ToList();
                Dispatcher.BeginInvoke(() =>
                {
                    if (gen != _panelGeneration) return;
                    audioHost.Children.Clear();
                    foreach (var d in list)
                    {
                        bool isDef = d.Id == defId;
                        string shortName = d.Name.Length > 12 ? d.Name[..12] + "…" : d.Name;
                        var btn = new Button
                        {
                            Content = shortName,
                            ToolTip = d.FullName,
                            Background = isDef ? BrushNavSelected : BrushCardBg,
                            BorderBrush = isDef ? BrushTextSecondary : BrushCardBorder,
                            Padding = new Thickness(10, 5, 10, 5),
                            Margin = new Thickness(0, 0, 8, 8)
                        };
                        var dev = d;
                        btn.Click += (_, _) => { Task.Run(() => dev.SetAsDefault()); ShowPanelInlineToast($"已切换输出：{shortName}"); };
                        audioHost.Children.Add(btn);
                    }
                });
            }
            catch { }
        });

        var sysRow = new WrapPanel();
        sysRow.Children.Add(CreateShellShortcutBtn("CMD", "cmd.exe"));
        sysRow.Children.Add(CreateShellShortcutBtn("PowerShell", "powershell.exe"));
        sysRow.Children.Add(CreateShellShortcutBtn("Windows 设置", "ms-settings:"));
        PanelContent.Children.Add(CreateGlassCard(sysRow, new Thickness(12, 10, 12, 4)));
    }

    private Grid CreateToggleRow(string label, Func<bool> getter, Action<bool> setter)
    {
        var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock { Text = label, Foreground = BrushTextPrimary, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });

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

    private Button CreateShellShortcutBtn(string label, string target)
    {
        var btn = new Button { Content = label, Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 8) };
        btn.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch { ShowPanelInlineToast($"无法启动 {label}"); }
        };
        return btn;
    }
}
