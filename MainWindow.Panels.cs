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
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Power;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;

namespace Island;

public partial class MainWindow
{
    // Apple Dark Mode neutral elevated surfaces (#1C1C1E secondary / #2C2C2E tertiary)
    private static readonly LinearGradientBrush BentoCardSurfaceBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(222, 32, 32, 36), 0.0),
            new GradientStop(Color.FromArgb(232, 24, 24, 28), 1.0)
        }
    });

    private static readonly LinearGradientBrush AcrylicBentoCardSurfaceBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(174, 36, 37, 43), 0.0),
            new GradientStop(Color.FromArgb(186, 26, 27, 32), 1.0)
        }
    });

    private static readonly LinearGradientBrush BentoCardBorderBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(40, 255, 255, 255), 0.0),
            new GradientStop(Color.FromArgb(16, 255, 255, 255), 1.0)
        }
    });

    private static readonly LinearGradientBrush AcrylicBentoCardBorderBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(56, 255, 255, 255), 0.0),
            new GradientStop(Color.FromArgb(22, 255, 255, 255), 1.0)
        }
    });

    private static readonly LinearGradientBrush BentoCardHoverBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(236, 48, 48, 53), 0.0),
            new GradientStop(Color.FromArgb(242, 38, 38, 43), 1.0)
        }
    });

    private static readonly LinearGradientBrush AcrylicBentoCardHoverBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(208, 50, 52, 60), 0.0),
            new GradientStop(Color.FromArgb(216, 40, 42, 48), 1.0)
        }
    });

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
                if (!IsTopTabActive(key)) pill.Background = BrushHoverBg;
            };
            btn.MouseLeave += (_, _) =>
            {
                if (!IsTopTabActive(key)) pill.Background = Brushes.Transparent;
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

    private void UpdatePanelNavigationSelection()
    {
        foreach (var btn in PanelNavigation.Children.OfType<Button>())
        {
            string tag = btn.Tag as string ?? "";
            bool active = IsTopTabActive(tag);
            if (btn.Content is Border pill && pill.Child is TextBlock txt)
            {
                pill.Background = active ? BrushNavSelected : Brushes.Transparent;
                pill.BorderBrush = active ? BrushSegmentActiveBorder : Brushes.Transparent;
                txt.Foreground = active ? BrushTextPrimary : BrushTextSecondary;
                txt.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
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
            Background = Freeze(new SolidColorBrush(Color.FromArgb(36, 120, 120, 128))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 12)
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
        _isPanelPinned = false;
        UpdatePanelPinVisual();
        StopAudioVisualizer();
        _enterL2Timer.Stop();
        _panelGeneration++;
        _currentPanelKey = "";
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
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        target.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(6.0, 0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
    }

    private async void OpenPanel(string key)
    {
        _sessionSnoozed = false;
        if (key == "媒体") key = "音乐";
        if (key == "应用") key = "控制";
        if (key == "桌面") key = _lastDesktopSubTab;
        if (key is "控制" or "消息" or "天气") _lastDesktopSubTab = key;

        if (key != "音乐") StopAudioVisualizer();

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

        UpdatePanelNavigationSelection();

        // AI panel uses FullHeightPanelHost (sticky header + scrollable history + sticky bottom composer)
        bool isFullHeight = key == "AI";
        PanelScroll.Visibility = isFullHeight ? Visibility.Collapsed : Visibility.Visible;
        FullHeightPanelHost.Visibility = isFullHeight ? Visibility.Visible : Visibility.Collapsed;
        PanelContent.Children.Clear();
        FullHeightPanelHost.Children.Clear();
        PanelSubNavHost.Children.Clear();
        PanelSubNavHost.Visibility = Visibility.Collapsed;
        PanelScroll.ScrollToTop();

        if (!wasL3) ComputeAndAnimateState();
        else UpdateDynamicKeyline();

        if (wasL3 && panelSwitched)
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
                    LoadControlCenterPanel();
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
                case "设置": LoadSettingsPanel(); break;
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

    // ==================== 0. AI 快捷问答 & 看屏幕多模态面板 ====================
    private async Task CaptureScreenForAiAsync(bool regionMode)
    {
        var captured = regionMode
            ? await ScreenVisionHelper.CaptureRegionAsync(this)
            : await ScreenVisionHelper.CaptureMonitorAsync(this);

        if (captured == null) return;

        _pendingVisionScreen = captured;
        L2VisionAttachedDot.Visibility = Visibility.Visible;
        L2VisionGlyph.Foreground = BrushWeChat;
        L2AiPlaceholder.Text = "已看屏幕！输入问题回车，或直接点发送";

        if (_state == IslandState.L3 && _currentPanelKey == "AI")
        {
            LoadAiPanel();
        }
        else
        {
            _state = IslandState.L2;
            UpdateAutoHideVisibility();
            ComputeAndAnimateState(snappy: true);
            Activate();
            L2AiInput.Focus();
        }
    }

    private void ClearPendingVisionScreen()
    {
        _pendingVisionScreen = null;
        L2VisionAttachedDot.Visibility = Visibility.Collapsed;
        L2VisionGlyph.Foreground = Freeze(new SolidColorBrush(Color.FromRgb(200, 200, 208)));
        L2AiPlaceholder.Text = "问 AI 或截屏提问…";
    }

    private void SubmitQuickAiPrompt(string rawPrompt)
    {
        string prompt = (rawPrompt ?? "").Trim();
        var attached = _pendingVisionScreen;
        if (string.IsNullOrEmpty(prompt) && attached == null)
        {
            OpenPanel("AI");
            return;
        }

        ClearPendingVisionScreen();
        OpenPanel("AI");
        _ = RunAiStreamAsync(prompt, attached);
    }

    private ScrollViewer? _aiChatScroll;
    private StackPanel? _aiChatStack;
    private TextBlock? _aiLiveAnswerBlock;
    private StackPanel? _aiLiveStepsPanel;
    private Border? _aiApprovalHost;
    private Button? _aiSendOrStopBtn;
    private TaskCompletionSource<ToolApprovalDecision>? _pendingApprovalTcs;
    private ToolApprovalRequest? _pendingApprovalReq;

    private void CancelActiveAiRun()
    {
        _pendingApprovalTcs?.TrySetResult(ToolApprovalDecision.Deny);
        _pendingApprovalTcs = null;
        _pendingApprovalReq = null;
        _aiStreamCts?.Cancel();
        _hwAlerts.EscapeMonitorActive = false;

        if (_state == IslandState.AiAgent)
        {
            OpenPanel("AI");
            ShowPanelInlineToast("已急停 AI 桌面操作");
        }
    }

    private void EnterAiAgentCapsule(int step, int maxSteps, string friendlyAction)
    {
        AiAgentTitleText.Text = $"AI 连续操作 · {step:00}/{maxSteps:00}";
        AiAgentStepText.Text = $"{friendlyAction} · Esc 急停";
        if (_state != IslandState.AiAgent)
        {
            _state = IslandState.AiAgent;
            UpdateAutoHideVisibility();
            ComputeAndAnimateState(snappy: true);
        }
    }

    private async Task<ToolApprovalDecision> RequestToolApprovalOnUiAsync(ToolApprovalRequest req, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<ToolApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = token.Register(() => tcs.TrySetResult(ToolApprovalDecision.Deny));

        await Dispatcher.InvokeAsync(() =>
        {
            _pendingApprovalTcs = tcs;
            _pendingApprovalReq = req;
            if (_state != IslandState.L3 || _currentPanelKey != "AI")
                OpenPanel("AI");
            RenderPendingApprovalBar();
            Activate();
        });

        var result = await tcs.Task;
        await Dispatcher.InvokeAsync(() =>
        {
            _pendingApprovalTcs = null;
            _pendingApprovalReq = null;
            RenderPendingApprovalBar();
        });
        return result;
    }

    private void RenderPendingApprovalBar()
    {
        if (_aiApprovalHost == null) return;
        if (_pendingApprovalReq == null)
        {
            _aiApprovalHost.Visibility = Visibility.Collapsed;
            _aiApprovalHost.Child = null;
            return;
        }

        var req = _pendingApprovalReq;
        bool isHigh = req.Risk == ToolRiskLevel.HighRisk;

        var stack = new StackPanel();
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        titleRow.Children.Add(new Border
        {
            Background = isHigh ? Freeze(new SolidColorBrush(Color.FromArgb(60, 239, 68, 68))) : Freeze(new SolidColorBrush(Color.FromArgb(60, 245, 158, 11))),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 7, 0),
            Child = new TextBlock
            {
                Text = isHigh ? "高危命令确认" : $"确认 · {req.SourceLabel}",
                Foreground = isHigh ? BrushDanger : Freeze(new SolidColorBrush(Color.FromRgb(251, 191, 36))),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold
            }
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = req.FriendlyAction,
            Foreground = BrushTextPrimary,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(titleRow);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        var allowOnce = new Button { Content = "允许一次", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), Margin = new Thickness(0, 0, 6, 0) };
        allowOnce.Click += (_, _) => _pendingApprovalTcs?.TrySetResult(ToolApprovalDecision.AllowOnce);
        btnRow.Children.Add(allowOnce);

        if (!isHigh)
        {
            var allowAll = new Button { Content = "本次全程允许", Background = Freeze(new SolidColorBrush(Color.FromArgb(44, 48, 209, 88))), BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(140, 48, 209, 88))), FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), Margin = new Thickness(0, 0, 6, 0) };
            allowAll.Click += (_, _) => _pendingApprovalTcs?.TrySetResult(ToolApprovalDecision.AllowTaskSession);
            btnRow.Children.Add(allowAll);
        }

        var denyBtn = new Button { Content = "拒绝", Background = Freeze(new SolidColorBrush(Color.FromArgb(44, 255, 69, 58))), BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(140, 255, 69, 58))), FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5) };
        denyBtn.Click += (_, _) => _pendingApprovalTcs?.TrySetResult(ToolApprovalDecision.Deny);
        btnRow.Children.Add(denyBtn);

        stack.Children.Add(btnRow);
        _aiApprovalHost.Child = stack;
        _aiApprovalHost.Visibility = Visibility.Visible;
        _aiChatScroll?.ScrollToEnd();
    }

    private async Task RunAiStreamAsync(string prompt, CapturedScreen? vision)
    {
        _aiStreamCts?.Cancel();
        _aiStreamCts?.Dispose();
        var cts = new CancellationTokenSource();
        _aiStreamCts = cts;
        _aiIsStreaming = true;
        _latestAiAnswer = "";
        _hwAlerts.EscapeMonitorActive = true;

        string displayPrompt = string.IsNullOrEmpty(prompt) ? "帮我看看这张屏幕截图" : prompt;
        LoadAiPanel(streamingUserPrompt: displayPrompt, attachedThumb: vision?.Thumbnail);

        try
        {
            var cfg = _config.Current;

            // Gather enabled external MCP Client tools (e.g. Playwright-MCP / Windows-MCP / Filesystem)
            var tools = new List<ToolDefinition>();
            var mcpTools = await _mcp.EnsureConnectedToolsAsync(cts.Token);
            if (mcpTools.Count > 0)
                tools.AddRange(mcpTools);

            var sb = new System.Text.StringBuilder();
            await _ai.RunAgentAsync(
                cfg.AiApiBaseUrl,
                cfg.AiApiKey,
                cfg.AiModel,
                prompt,
                vision?.JpegBytes,
                tools,
                confirmToolAsync: RequestToolApprovalOnUiAsync,
                executeToolAsync: (name, args, ct) =>
                    _mcp.HasTool(name)
                        ? _mcp.CallToolAsync(name, args, ct)
                        : Task.FromResult(new ToolExecutionResult($"未找到工具：{name}", IsError: true)),
                describeTool: (name, args) =>
                    _mcp.HasTool(name) ? _mcp.GetToolFriendlyName(name) : $"调用 {name}",
                onDelta: delta =>
                {
                    sb.Append(delta);
                    string text = sb.ToString();
                    _latestAiAnswer = text;
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                    {
                        if (_state == IslandState.AiAgent)
                        {
                            AiAgentStepText.Text = "正在生成回复…";
                        }
                        if (_aiLiveAnswerBlock != null)
                        {
                            SetFormattedMarkdown(_aiLiveAnswerBlock, text);
                            _aiChatScroll?.ScrollToEnd();
                        }
                    });
                },
                onAgentStep: (step, maxSteps, friendly, isDesktopAction) =>
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_aiLiveStepsPanel != null)
                        {
                            _aiLiveStepsPanel.Visibility = Visibility.Visible;
                            _aiLiveStepsPanel.Children.Add(new Border
                            {
                                Background = Freeze(new SolidColorBrush(Color.FromArgb(20, 255, 255, 255))),
                                BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255))),
                                BorderThickness = new Thickness(1),
                                CornerRadius = new CornerRadius(7),
                                Padding = new Thickness(7, 3, 7, 3),
                                Margin = new Thickness(0, 0, 0, 4),
                                Child = new TextBlock { Text = $"● {step:00} · {friendly}", Foreground = BrushAccentText, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis }
                            });
                            _aiChatScroll?.ScrollToEnd();
                        }
                        if (isDesktopAction)
                            EnterAiAgentCapsule(step, maxSteps, friendly);
                    });
                },
                token: cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (string.IsNullOrEmpty(_latestAiAnswer))
                _latestAiAnswer = "已停止当前任务。";
        }
        catch (Exception ex)
        {
            _latestAiAnswer = $"请求失败：{ex.Message}";
        }
        finally
        {
            _aiIsStreaming = false;
            _hwAlerts.EscapeMonitorActive = false;
            _pendingApprovalTcs = null;
            _pendingApprovalReq = null;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_state == IslandState.AiAgent || (_state == IslandState.L3 && _currentPanelKey == "AI"))
                {
                    OpenPanel("AI");
                    if (!string.IsNullOrEmpty(_latestAiAnswer) && (_ai.History.Count == 0 || _ai.History[^1].Role == "user"))
                    {
                        if (_aiChatStack != null)
                        {
                            _aiChatStack.Children.Add(CreateAiAssistantBubble(new AiChatMessage("assistant", _latestAiAnswer)));
                            _aiChatScroll?.ScrollToEnd();
                        }
                    }
                }
            });
        }
    }

    private Border CreateAiUserBubble(string text, bool hasImage, System.Windows.Media.Imaging.BitmapImage? thumb = null)
    {
        var st = new StackPanel();
        if (thumb != null)
        {
            var imgBorder = new Border { Height = 64, CornerRadius = new CornerRadius(9), ClipToBounds = true, Margin = new Thickness(0, 0, 0, 6), HorizontalAlignment = HorizontalAlignment.Left };
            imgBorder.Child = new Image { Source = thumb, Stretch = Stretch.Uniform };
            st.Children.Add(imgBorder);
        }
        else if (hasImage)
        {
            st.Children.Add(new TextBlock { Text = "已附屏幕截图", Foreground = BrushAccentText, FontSize = 11, Margin = new Thickness(0, 0, 0, 3) });
        }
        st.Children.Add(new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 13, LineHeight = 19.5, TextWrapping = TextWrapping.Wrap });

        return new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(38, 255, 255, 255))),
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14, 14, 4, 14),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(48, 0, 2, 9),
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = st
        };
    }

    private Border CreateAiAssistantBubble(AiChatMessage msg, bool isLive = false)
    {
        var st = new StackPanel();

        if (isLive)
        {
            _aiLiveStepsPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 6) };
            st.Children.Add(_aiLiveStepsPanel);
        }
        else if (msg.ToolSteps != null && msg.ToolSteps.Count > 0)
        {
            var stepsWrap = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (string s in msg.ToolSteps.Take(4))
            {
                stepsWrap.Children.Add(new Border
                {
                    Background = Freeze(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255))),
                    BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(26, 255, 255, 255))),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 2.5, 7, 2.5),
                    Margin = new Thickness(0, 0, 0, 3),
                    Child = new TextBlock { Text = $"✓ {s}", Foreground = BrushAccentText, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis }
                });
            }
            if (msg.ToolSteps.Count > 4)
                stepsWrap.Children.Add(new TextBlock { Text = $"…共执行 {msg.ToolSteps.Count} 步工具调用", Foreground = BrushTextSecondary, FontSize = 10.5 });
            st.Children.Add(stepsWrap);
        }

        var body = new TextBlock
        {
            Foreground = BrushTextPrimary,
            FontSize = 13,
            LineHeight = 20.5,
            TextWrapping = TextWrapping.Wrap
        };
        SetFormattedMarkdown(body, string.IsNullOrEmpty(msg.Text) ? "正在思考…" : msg.Text);
        if (isLive) _aiLiveAnswerBlock = body;
        st.Children.Add(body);

        if (!isLive && !string.IsNullOrEmpty(msg.Text))
        {
            string capturedText = msg.Text;
            var copyBtn = new Button
            {
                Content = "复制",
                FontSize = 10,
                Foreground = BrushTextSecondary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            copyBtn.Click += (_, _) => { try { Clipboard.SetText(capturedText); ShowPanelInlineToast("已复制回复"); } catch { } };
            st.Children.Add(copyBtn);
        }

        return new Border
        {
            Background = CurrentCardSurfaceBrush,
            BorderBrush = CurrentCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15, 15, 15, 4),
            Padding = new Thickness(12, 9, 12, 8),
            Margin = new Thickness(0, 0, 22, 9),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = st
        };
    }

    private static readonly SolidColorBrush BrushCodeInlineFg = Freeze(new SolidColorBrush(Color.FromRgb(125, 211, 252)));
    private static readonly SolidColorBrush BrushCodeInlineBg = Freeze(new SolidColorBrush(Color.FromArgb(34, 56, 189, 248)));
    private static readonly FontFamily MonoFontFamily = new("Cascadia Mono, Consolas, Courier New");

    /// <summary>
    /// Lightweight zero-dependency Markdown inline formatter (**bold**, `code`, and # headings)
    /// so AI responses look clean and native instead of showing raw asterisks and backticks.
    /// </summary>
    private static void SetFormattedMarkdown(TextBlock tb, string raw)
    {
        tb.Inlines.Clear();
        if (string.IsNullOrEmpty(raw)) return;

        string[] lines = raw.Replace("\r\n", "\n").Split('\n');
        for (int li = 0; li < lines.Length; li++)
        {
            if (li > 0) tb.Inlines.Add(new System.Windows.Documents.LineBreak());
            string line = lines[li];
            bool isHeading = false;
            string trimmedStart = line.TrimStart();
            if (trimmedStart.StartsWith("### ", StringComparison.Ordinal)) { line = trimmedStart[4..]; isHeading = true; }
            else if (trimmedStart.StartsWith("## ", StringComparison.Ordinal)) { line = trimmedStart[3..]; isHeading = true; }
            else if (trimmedStart.StartsWith("# ", StringComparison.Ordinal)) { line = trimmedStart[2..]; isHeading = true; }
            else if (trimmedStart.StartsWith("- ", StringComparison.Ordinal) || trimmedStart.StartsWith("* ", StringComparison.Ordinal))
                line = "• " + trimmedStart[2..];

            int idx = 0;
            while (idx < line.Length)
            {
                int boldStart = line.IndexOf("**", idx, StringComparison.Ordinal);
                int codeStart = line.IndexOf('`', idx);
                int nextSpecial = -1;
                bool isBold = false;
                if (boldStart >= 0 && (codeStart < 0 || boldStart < codeStart)) { nextSpecial = boldStart; isBold = true; }
                else if (codeStart >= 0) { nextSpecial = codeStart; isBold = false; }

                if (nextSpecial < 0)
                {
                    var r = new System.Windows.Documents.Run(line[idx..]);
                    if (isHeading) { r.FontWeight = FontWeights.SemiBold; r.Foreground = Brushes.White; }
                    tb.Inlines.Add(r);
                    break;
                }

                if (nextSpecial > idx)
                {
                    var pre = new System.Windows.Documents.Run(line[idx..nextSpecial]);
                    if (isHeading) { pre.FontWeight = FontWeights.SemiBold; pre.Foreground = Brushes.White; }
                    tb.Inlines.Add(pre);
                }

                if (isBold)
                {
                    int boldEnd = line.IndexOf("**", nextSpecial + 2, StringComparison.Ordinal);
                    if (boldEnd > nextSpecial + 2)
                    {
                        tb.Inlines.Add(new System.Windows.Documents.Run(line[(nextSpecial + 2)..boldEnd])
                        {
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Brushes.White
                        });
                        idx = boldEnd + 2;
                        continue;
                    }
                    tb.Inlines.Add(new System.Windows.Documents.Run("**"));
                    idx = nextSpecial + 2;
                }
                else
                {
                    int codeEnd = line.IndexOf('`', nextSpecial + 1);
                    if (codeEnd > nextSpecial + 1)
                    {
                        tb.Inlines.Add(new System.Windows.Documents.Run(" " + line[(nextSpecial + 1)..codeEnd] + " ")
                        {
                            FontFamily = MonoFontFamily,
                            FontSize = 12,
                            Foreground = BrushCodeInlineFg,
                            Background = BrushCodeInlineBg
                        });
                        idx = codeEnd + 1;
                        continue;
                    }
                    tb.Inlines.Add(new System.Windows.Documents.Run("`"));
                    idx = nextSpecial + 1;
                }
            }
        }
    }

    private void LoadAiPanel(string? streamingUserPrompt = null, System.Windows.Media.Imaging.BitmapImage? attachedThumb = null)
    {
        FullHeightPanelHost.Children.Clear();
        _aiChatScroll = null;
        _aiChatStack = null;
        _aiLiveAnswerBlock = null;
        _aiLiveStepsPanel = null;
        _aiApprovalHost = null;
        _aiSendOrStopBtn = null;

        // True 3-row minimalist chat layout: Sticky Header | Flexible Scrollable History | Sticky Bottom Composer
        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ROW 0: Minimalist Sticky Status Bar
        var topRow = new Grid { Margin = new Thickness(2, 0, 2, 8) };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var mcpStatuses = _mcp.GetServerStatuses();
        int mcpEnabledCount = mcpStatuses.Count(s => s.Enabled);
        string capBadge = mcpEnabledCount > 0 ? $"识图 · {mcpEnabledCount} MCP" : "识图 · 多轮对话";

        var modelBadge = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        modelBadge.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = BrushAccent, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        modelBadge.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_config.Current.AiModel) ? "未配置模型" : _config.Current.AiModel,
            Foreground = BrushTextPrimary,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        });
        modelBadge.Children.Add(new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(20, 255, 255, 255))),
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(7, 0, 0, 0),
            Child = new TextBlock { Text = capBadge, Foreground = BrushAccentText, FontSize = 10.5, FontWeight = FontWeights.Medium }
        });
        topRow.Children.Add(modelBadge);

        var topActions = new StackPanel { Orientation = Orientation.Horizontal };
        if (_ai.History.Count > 0)
        {
            var clearBtn = new Button { Content = "新对话", FontSize = 11, Padding = new Thickness(8, 3.5, 8, 3.5), Margin = new Thickness(0, 0, 6, 0) };
            clearBtn.Click += (_, _) => { CancelActiveAiRun(); _ai.ClearHistory(); _latestAiAnswer = ""; LoadAiPanel(); };
            topActions.Children.Add(clearBtn);
        }
        var cfgBtn = new Button { Content = "MCP / API", FontSize = 11, Padding = new Thickness(8, 3.5, 8, 3.5) };
        cfgBtn.Click += (_, _) => { _settingsSubTab = "ai"; OpenPanel("设置"); };
        topActions.Children.Add(cfgBtn);
        Grid.SetColumn(topActions, 1);
        topRow.Children.Add(topActions);
        Grid.SetRow(topRow, 0);
        rootGrid.Children.Add(topRow);

        // ROW 1: Full Scrollable Conversation History (ALL turns visible, auto-scrolls to bottom!)
        _aiChatStack = new StackPanel { Margin = new Thickness(0, 2, 4, 4) };
        _aiChatScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Content = _aiChatStack
        };

        if (_ai.History.Count == 0 && streamingUserPrompt == null)
        {
            var welcome = new StackPanel { Margin = new Thickness(2, 14, 2, 10) };
            welcome.Children.Add(new TextBlock { Text = "AI 快捷问答 · 看屏幕 · MCP 扩展", Foreground = BrushTextPrimary, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            welcome.Children.Add(new TextBlock
            {
                Text = "• 岛内提问调用下方配置的模型 API（支持连续多轮对话）\n• 点相机图标（左键全屏 / 右键框选）即可截屏识图提问\n• 如需控浏览器或控电脑，可在「设置 → AI · MCP」挂载开源 Playwright-MCP 或 Windows-MCP\n• Antigravity 等外部 AI 则是反向连入灵动岛 MCP Server，用来推送通知与审批弹窗",
                Foreground = BrushTextSecondary,
                FontSize = 11.8,
                LineHeight = 20.5,
                TextWrapping = TextWrapping.Wrap
            });
            _aiChatStack.Children.Add(CreateGlassCard(welcome, new Thickness(14)));
        }
        else
        {
            foreach (var msg in _ai.History)
            {
                if (msg.Role == "user")
                    _aiChatStack.Children.Add(CreateAiUserBubble(msg.Text, msg.HasImage));
                else
                    _aiChatStack.Children.Add(CreateAiAssistantBubble(msg));
            }

            if (streamingUserPrompt != null)
            {
                // Avoid duplicating user bubble if already persisted in _ai.History
                if (_ai.History.Count == 0 || _ai.History[^1].Role != "user" || _ai.History[^1].Text != streamingUserPrompt)
                    _aiChatStack.Children.Add(CreateAiUserBubble(streamingUserPrompt, attachedThumb != null, attachedThumb));

                _aiChatStack.Children.Add(CreateAiAssistantBubble(new AiChatMessage("assistant", _latestAiAnswer), isLive: true));
            }
        }

        Grid.SetRow(_aiChatScroll, 1);
        rootGrid.Children.Add(_aiChatScroll);

        // ROW 2: Fixed Bottom Composer + Inline Permission Confirmation Bar (NEVER scrolls away!)
        var bottomDock = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };

        _aiApprovalHost = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromRgb(28, 28, 30))),
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(95, 255, 159, 10))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 0, 0, 7),
            Visibility = Visibility.Collapsed
        };
        bottomDock.Children.Add(_aiApprovalHost);
        RenderPendingApprovalBar();

        if (_pendingVisionScreen != null)
        {
            var previewGrid = new Grid { Margin = new Thickness(2, 0, 2, 6) };
            previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var thumbBorder = new Border { Width = 44, Height = 28, CornerRadius = new CornerRadius(6), ClipToBounds = true };
            thumbBorder.Child = new Image { Source = _pendingVisionScreen.Thumbnail, Stretch = Stretch.UniformToFill };
            previewGrid.Children.Add(thumbBorder);

            var desc = new TextBlock { Text = $"已看屏幕 ({_pendingVisionScreen.Width}×{_pendingVisionScreen.Height})", Foreground = BrushWeChat, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) };
            Grid.SetColumn(desc, 1);
            previewGrid.Children.Add(desc);

            var rmImgBtn = new Button { Content = "移除", FontSize = 10, Padding = new Thickness(7, 2.5, 7, 2.5) };
            rmImgBtn.Click += (_, _) => { ClearPendingVisionScreen(); LoadAiPanel(); };
            Grid.SetColumn(rmImgBtn, 2);
            previewGrid.Children.Add(rmImgBtn);
            bottomDock.Children.Add(previewGrid);
        }

        var composerBar = new Border
        {
            Background = CurrentCardSurfaceBrush,
            BorderBrush = CurrentCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(8, 4, 5, 4)
        };
        var askGrid = new Grid();
        askGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        askGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        askGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var askBox = new TextBox
        {
            Height = 32,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 5, 6, 5),
            FontSize = 13,
            ToolTip = "继续对话或提问（Enter 发送）"
        };
        var askPlaceholder = new TextBlock
        {
            Text = "继续对话或输入问题…",
            Foreground = Freeze(new SolidColorBrush(Color.FromRgb(162, 162, 172))),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            IsHitTestVisible = false
        };
        askBox.TextChanged += (_, _) => askPlaceholder.Visibility = string.IsNullOrEmpty(askBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        var askInputHost = new Grid();
        askInputHost.Children.Add(askPlaceholder);
        askInputHost.Children.Add(askBox);
        askBox.GotFocus += (_, _) => Activate();
        void DoAsk()
        {
            if (_aiIsStreaming) { CancelActiveAiRun(); return; }
            string q = askBox.Text.Trim();
            if (string.IsNullOrEmpty(q) && _pendingVisionScreen == null) { askBox.Focus(); return; }
            var screen = _pendingVisionScreen;
            ClearPendingVisionScreen();
            askBox.Clear();
            _ = RunAiStreamAsync(q, screen);
        }
        askBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; DoAsk(); } };

        var visionBtn = new Button
        {
            Style = (Style)FindResource("StatusIconButtonStyle"),
            Width = 30,
            Height = 30,
            Margin = new Thickness(4, 0, 4, 0),
            ToolTip = "看屏幕：左键截全屏 | 右键框选区域",
            Content = new TextBlock { Text = "\uE722", FontFamily = IconFontFamily, FontSize = 13.5, Foreground = BrushTextSecondary }
        };
        visionBtn.Click += async (_, _) => await CaptureScreenForAiAsync(regionMode: false);
        visionBtn.MouseRightButtonUp += async (_, e) => { e.Handled = true; await CaptureScreenForAiAsync(regionMode: true); };

        _aiSendOrStopBtn = new Button
        {
            Content = new TextBlock
            {
                Text = _aiIsStreaming ? "\uE71A" : "\uE724",
                FontFamily = IconFontFamily,
                FontSize = 11.5,
                Foreground = _aiIsStreaming ? Brushes.White : BrushDawnInk
            },
            Width = 30,
            Height = 30,
            Background = _aiIsStreaming ? BrushDangerFill : BrushDawnChalkPill,
            BorderThickness = new Thickness(0),
            ToolTip = _aiIsStreaming ? "停止 (Esc)" : "发送 (Enter)"
        };
        _aiSendOrStopBtn.Click += (_, _) => DoAsk();

        Grid.SetColumn(visionBtn, 1);
        Grid.SetColumn(_aiSendOrStopBtn, 2);
        askGrid.Children.Add(askInputHost);
        askGrid.Children.Add(visionBtn);
        askGrid.Children.Add(_aiSendOrStopBtn);
        composerBar.Child = askGrid;
        bottomDock.Children.Add(composerBar);

        Grid.SetRow(bottomDock, 2);
        rootGrid.Children.Add(bottomDock);

        FullHeightPanelHost.Children.Add(rootGrid);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _aiChatScroll?.ScrollToEnd());
    }

    // ==================== 1. Apple Bento 控制中心 ====================
    private void LoadControlCenterPanel()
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
            Background = Freeze(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255))),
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

        // Async hydrate Wi-Fi & Bluetooth live states without blocking UI
        _ = Task.Run(async () =>
        {
            try
            {
                var access = await Radio.RequestAccessAsync();
                if (access != RadioAccessStatus.Allowed)
                {
                    _ = Dispatcher.BeginInvoke(() => { wifiStatusTxt.Text = "需授权"; btStatusTxt.Text = "需授权"; });
                    return;
                }
                var radios = await Radio.GetRadiosAsync();
                var wifi = radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
                var bt = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (gen != _panelGeneration) return;
                    BindBentoRadio(wifiCircle, wifiStatusTxt, wifi);
                    BindBentoRadio(btCircle, btStatusTxt, bt);
                });
            }
            catch { }
        });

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
                MinHeight = 22,
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 4, 0),
                Background = Freeze(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255))),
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

        // ROW 2: Unified Display, Sound, Battery & Audio Output Bento Card (true macOS Control Center!)
        var sliderStyle = (Style)FindResource("AppleSliderStyle");
        var slidersStack = new StackPanel();

        // Compact Battery header strip (shown automatically on laptops / battery devices)
        try
        {
            var report = Battery.AggregateBattery.GetReport();
            if (report.FullChargeCapacityInMilliwattHours.HasValue && report.RemainingCapacityInMilliwattHours.HasValue && report.FullChargeCapacityInMilliwattHours.Value > 0)
            {
                double pct = Math.Clamp((double)report.RemainingCapacityInMilliwattHours.Value / report.FullChargeCapacityInMilliwattHours.Value * 100.0, 0, 100);
                bool charging = report.Status == Windows.System.Power.BatteryStatus.Charging;
                Color batColor = charging ? Color.FromRgb(48, 209, 88) : (pct <= 20 ? Color.FromRgb(255, 69, 58) : Color.FromRgb(174, 174, 182));

                var batHeader = new Grid { Margin = new Thickness(0, 0, 0, 9) };
                batHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                batHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                batHeader.Children.Add(new TextBlock { Text = "显示与声音", Foreground = BrushTextSecondary, FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

                var batPill = new Border
                {
                    Background = Freeze(new SolidColorBrush(Color.FromArgb(30, batColor.R, batColor.G, batColor.B))),
                    BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(64, batColor.R, batColor.G, batColor.B))),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(7, 2, 8, 2),
                    Child = CreateIconLabel(charging ? "\uE83E" : "\uE83F", $"{pct:F0}% · {(charging ? "充电中" : "电池")}", 11, Freeze(new SolidColorBrush(batColor)))
                };
                Grid.SetColumn(batPill, 1);
                batHeader.Children.Add(batPill);
                slidersStack.Children.Add(batHeader);
            }
        }
        catch { }

        double curVol = _sysMonitor.GetCurrentVolume();
        var volVal = CreateTabularValueText($"{curVol:F0}%", 11.5);
        volVal.Width = 34;
        volVal.TextAlignment = TextAlignment.Right;
        var volRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volRow.Children.Add(new TextBlock { Text = "\uE767", FontFamily = IconFontFamily, FontSize = 13.5, Foreground = BrushTextPrimary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0), ToolTip = "系统音量" });
        var volSlider = new Slider { Style = sliderStyle, Minimum = 0, Maximum = 100, Value = curVol, ToolTip = "拖动调节系统音量" };
        volSlider.ValueChanged += (_, e) => { _sysMonitor.SetVolume(e.NewValue); volVal.Text = $"{e.NewValue:F0}%"; };
        Grid.SetColumn(volSlider, 1);
        Grid.SetColumn(volVal, 2);
        volRow.Children.Add(volSlider);
        volRow.Children.Add(volVal);
        slidersStack.Children.Add(volRow);

        var brightVal = CreateTabularValueText("--", 11.5);
        brightVal.Width = 34;
        brightVal.TextAlignment = TextAlignment.Right;
        var brightRow = new Grid { Margin = new Thickness(0, 0, 0, 9) };
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        brightRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        brightRow.Children.Add(new TextBlock { Text = "\uE706", FontFamily = IconFontFamily, FontSize = 13.5, Foreground = Freeze(new SolidColorBrush(Color.FromRgb(255, 214, 10))), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0), ToolTip = "屏幕亮度" });
        var brightSlider = new Slider { Style = sliderStyle, Minimum = 0, Maximum = 100, Value = 50, IsEnabled = false, ToolTip = "拖动调节内置屏幕亮度" };
        brightSlider.ValueChanged += (_, e) => { if (!brightSlider.IsEnabled) return; brightVal.Text = $"{e.NewValue:F0}%"; _sysMonitor.SetBrightnessDebounced((int)e.NewValue); };
        Grid.SetColumn(brightSlider, 1);
        Grid.SetColumn(brightVal, 2);
        brightRow.Children.Add(brightSlider);
        brightRow.Children.Add(brightVal);
        slidersStack.Children.Add(brightRow);

        _ = SystemMonitorService.GetBrightnessAsync().ContinueWith(t =>
        {
            if (t.IsFaulted || t.IsCanceled) return;
            int b = t.Result;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (gen != _panelGeneration) return;
                if (b >= 0) { brightVal.Text = $"{b}%"; brightSlider.Value = b; brightSlider.IsEnabled = true; }
                else brightVal.Text = "N/A";
            });
        });

        // Inline Audio Output Device Quick-Switcher inside Display & Sound Card (0ms warm cache!)
        slidersStack.Children.Add(new Border { Height = 0.75, Background = Freeze(new SolidColorBrush(Color.FromArgb(22, 255, 255, 255))), Margin = new Thickness(0, 0, 0, 7) });
        var audioHost = new WrapPanel();
        slidersStack.Children.Add(audioHost);

        void RenderAudioDevices(IReadOnlyList<PlaybackDeviceItem> list)
        {
            if (gen != _panelGeneration) return;
            audioHost.Children.Clear();
            if (list.Count == 0)
            {
                audioHost.Children.Add(new TextBlock { Text = "未检测到可用播放设备", Foreground = BrushTextSecondary, FontSize = 11.5 });
                return;
            }
            static string CleanAudioChipLabel(string fullName, string deviceName)
            {
                string cleaned = (fullName ?? deviceName ?? "音频设备")
                    .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("High Definition Audio", "HD Audio", StringComparison.OrdinalIgnoreCase)
                    .Replace("Steam Streaming ", "Steam ", StringComparison.OrdinalIgnoreCase)
                    .Trim();
                int paren = cleaned.IndexOf('(');
                if (paren > 0 && cleaned.EndsWith(')'))
                {
                    string prefix = cleaned[..paren].Trim();
                    string inner = cleaned[(paren + 1)..^1].Trim();
                    string firstWord = inner.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? inner;
                    cleaned = string.IsNullOrEmpty(firstWord) ? prefix : $"{prefix} · {firstWord}";
                }
                return cleaned.Length > 16 ? cleaned[..16] + "…" : cleaned;
            }

            foreach (var d in list)
            {
                string shortName = CleanAudioChipLabel(d.FullName, d.Name);
                var chipContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                if (d.IsDefault)
                    chipContent.Children.Add(new Ellipse { Width = 5.5, Height = 5.5, Fill = BrushAccent, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
                chipContent.Children.Add(new TextBlock { Text = shortName, Foreground = d.IsDefault ? BrushTextPrimary : BrushTextSecondary, FontSize = 11.5, FontWeight = d.IsDefault ? FontWeights.SemiBold : FontWeights.Normal });

                var btn = new Button
                {
                    Content = chipContent,
                    ToolTip = d.IsDefault ? $"当前输出：{d.FullName}" : $"点击切换至：{d.FullName}",
                    Background = d.IsDefault ? BrushNavSelected : Freeze(new SolidColorBrush(Color.FromArgb(24, 120, 120, 128))),
                    BorderBrush = d.IsDefault ? BrushSegmentActiveBorder : BrushCardBorder,
                    MinHeight = 26,
                    Padding = new Thickness(9, 4, 9, 4),
                    Margin = new Thickness(0, 0, 6, 4)
                };
                string devId = d.Id;
                btn.Click += async (_, _) =>
                {
                    bool ok = await Task.Run(() => _sysMonitor.SetDefaultPlaybackDevice(devId));
                    if (ok)
                    {
                        ShowPanelInlineToast($"已切换音频输出：{shortName}");
                        await Task.Delay(140);
                        if (_state == IslandState.L3 && _currentPanelKey == "控制")
                            OpenPanel("控制");
                    }
                    else
                    {
                        ShowPanelInlineToast("切换音频输出失败");
                    }
                };
                audioHost.Children.Add(btn);
            }
        }

        // Render instantaneously from warm STA cache (no stuck loading text!), then silently refresh if empty
        var cachedDevices = _sysMonitor.GetActivePlaybackDevices(4);
        RenderAudioDevices(cachedDevices);
        if (cachedDevices.Count == 0)
        {
            _ = Task.Run(() => _sysMonitor.GetActivePlaybackDevices(4, forceRefresh: true)).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                _ = Dispatcher.BeginInvoke(() => RenderAudioDevices(t.Result));
            });
        }

        PanelContent.Children.Add(CreateGlassCard(slidersStack, new Thickness(12, 9, 12, 7)));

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
                Text = "\uEC4F",
                FontFamily = IconFontFamily,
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

        _musicTimeText = CreateTabularValueText(
            _mediaState.Duration > TimeSpan.Zero ? $"{_media.CurrentPosition:mm\\:ss} / {_mediaState.Duration:mm\\:ss}" : "实时同步",
            11, BrushTextSecondary, FontWeights.Normal);
        _musicTimeText.Margin = new Thickness(0, 4, 0, 0);
        _musicTimeText.HorizontalAlignment = HorizontalAlignment.Right;
        infoStack.Children.Add(_musicTimeText);

        Grid.SetColumn(infoStack, 1);
        trackGrid.Children.Add(infoStack);

        // Ambient radial album-cover glow card (Apple Music Dark Mode concentric 14px card)
        Color glow = _currentAlbumAccent;
        var trackCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderBrush = BentoCardBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(13),
            Margin = new Thickness(0, 0, 0, 12),
            Background = Freeze(new RadialGradientBrush
            {
                GradientOrigin = new Point(0.18, 0.25),
                Center = new Point(0.18, 0.25),
                RadiusX = 0.85,
                RadiusY = 1.1,
                GradientStops = new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb(84, glow.R, glow.G, glow.B), 0.0),
                    new GradientStop(Color.FromRgb(28, 28, 30), 0.65),
                    new GradientStop(Color.FromRgb(22, 22, 24), 1.0)
                }
            }),
            Child = trackGrid
        };
        PanelContent.Children.Add(trackCard);

        // Controls row (iconic Apple Music pure-white Play/Pause circle!)
        var ctrlRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };
        var btnPrev = CreateRoundMediaBtn("\uE892", 38, isPrimary: false, tooltip: "上一首");
        var btnPlay = CreateRoundMediaBtn(_mediaState.IsPlaying ? "\uE769" : "\uE768", 48, isPrimary: true, tooltip: "播放 / 暂停");
        _musicPlayGlyph = (btnPlay.Content as Border)?.Child as TextBlock;
        var btnNext = CreateRoundMediaBtn("\uE893", 38, isPrimary: false, tooltip: "下一首");

        btnPrev.Click += async (_, _) => await _media.PreviousTrackAsync();
        btnPlay.Click += async (_, _) => await _media.TogglePlayPauseAsync();
        btnNext.Click += async (_, _) => await _media.NextTrackAsync();

        var spectrumBtn = new Button { Content = "频谱", FontSize = 11.5, Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "切换实时 FFT 音频频谱" };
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
                    FontSize = 13.5,
                    Opacity = 0.44,
                    Margin = new Thickness(6, 6, 6, 6),
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(0.96, 0.96)
                });
            }
        }

        scroll.Content = _lyricStack;
        _lyricScroll = scroll;
        PanelContent.Children.Add(scroll);
        _currentLyricIndex = -1;
        UpdateLyricAndWave();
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

        // Pass 2: International / TUN fallback (returns exact lat/lon + localized Chinese city name directly)
        try
        {
            string json = await App.SharedHttp.GetStringAsync("http://ip-api.com/json/?lang=zh-CN&fields=status,city,regionName,lat,lon");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("status", out var st) && st.GetString() == "success")
            {
                string city = doc.RootElement.TryGetProperty("city", out var cEl) ? (cEl.GetString() ?? "").Trim() : "";
                string region = doc.RootElement.TryGetProperty("regionName", out var rEl) ? (rEl.GetString() ?? "").Trim() : "";
                double? lat = doc.RootElement.TryGetProperty("lat", out var la) ? la.GetDouble() : null;
                double? lon = doc.RootElement.TryGetProperty("lon", out var lo) ? lo.GetDouble() : null;
                string picked = !string.IsNullOrEmpty(city) ? city : region;
                if (!string.IsNullOrEmpty(picked))
                    return (picked, lat, lon);
            }
        }
        catch { }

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

    // ==================== 6. 设置面板（4 纯应用偏好分页：外观 | AI · MCP | 邮箱 | 通知与通用） ====================
    private string _settingsSubTab = "appearance";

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
            Background = Freeze(new SolidColorBrush(Color.FromArgb(36, 120, 120, 128))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 12)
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

    private void LoadSettingsPanel()
    {
        AddSettingsSubNavigationBar();

        switch (_settingsSubTab)
        {
            case "ai":
                LoadSettingsAiMcpSubTab();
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
        // Card 1: Pure Black vs Win11 Fluent Acrylic (clean 2-mode switcher)
        PanelContent.Children.Add(CreateSectionHeader("材质风格"));
        var glassStack = new StackPanel();
        var segWell = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(36, 120, 120, 128))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var modeGrid = new Grid();
        for (int i = 0; i < 2; i++)
            modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        (GlassThemeMode Mode, string Label)[] modes =
        {
            (GlassThemeMode.PureBlack, "纯黑深邃"),
            (GlassThemeMode.Win11Acrylic, "Win11 毛玻璃")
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

        glassStack.Children.Add(new TextBlock
        {
            Text = "Fluent 亚克力磨砂 + 微噪点，随背景明暗自动护眼调色。",
            Foreground = BrushTextSecondary,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 1, 2, 0)
        });
        var glassCard = CreateGlassCard(glassStack, new Thickness(12, 8, 12, 8));
        glassCard.Margin = new Thickness(0, 0, 0, 6);
        PanelContent.Children.Add(glassCard);

        // Card 2: Visibility, Hover Delay & Ghost Mode
        PanelContent.Children.Add(CreateSectionHeader("显隐与防误触"));
        var visStack = new StackPanel();
        visStack.Children.Add(CreateToggleRow("平常自动隐藏（顶边触碰 / Alt+Space 召唤）", () => _config.Current.AutoHideEnabled, v =>
        {
            _config.Current.AutoHideEnabled = v;
            _config.Save();
            UpdateAutoHideVisibility();
        }, "\uED1A", Color.FromRgb(167, 139, 250)));
        visStack.Children.Add(CreateSettingsDivider());
        visStack.Children.Add(CreateToggleRow("录屏 / 截屏时隐藏灵动岛", () => _config.Current.HideFromCapture, v =>
        {
            _config.Current.HideFromCapture = v;
            _config.Save();
            ApplyGlassThemeSettings();
        }, "\uE722", Color.FromRgb(100, 116, 139)));
        visStack.Children.Add(CreateSettingsDivider());
        visStack.Children.Add(CreateToggleRow("全屏游戏 / 观影时自动隐藏", () => _config.Current.FullScreenHide, v =>
        {
            _config.Current.FullScreenHide = v;
            _config.Save();
            OnSystemTick();
        }, "\uE740", Color.FromRgb(94, 92, 230)));
        visStack.Children.Add(CreateSettingsDivider());

        var hoverSliderStyle = (Style)FindResource("AppleSliderStyle");
        var hoverValTxt = CreateTabularValueText($"{Math.Clamp(_config.Current.HoverDelayMs, 0, 350)} ms", 11.5);
        var hoverHeader = new Grid { Margin = new Thickness(2, 4, 2, 1) };
        hoverHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hoverHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hoverHeader.Children.Add(new TextBlock { Text = "悬停防误触延迟（点击胶囊始终瞬开）", Foreground = BrushTextPrimary, FontSize = 12.5 });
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
            Margin = new Thickness(0, 0, 0, 2),
            ToolTip = "鼠标划过顶部标签页时避免误触展开（推荐 180 ms）"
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

        // Card 3: Multi-monitor & Position
        PanelContent.Children.Add(CreateSectionHeader("显示器与位置微调"));
        var displayStack = new StackPanel();
        var screens = System.Windows.Forms.Screen.AllScreens;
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

        AddScreenBtn("", "自动 (主屏)");
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            AddScreenBtn(s.DeviceName, $"屏幕 {i + 1} · {s.Bounds.Width}×{s.Bounds.Height} ({(s.Primary ? "主" : "副")})");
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
        var horizHeader = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        horizHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        horizHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        horizHeader.Children.Add(new TextBlock { Text = "水平偏移微调", Foreground = BrushTextPrimary, FontSize = 12.5 });
        Grid.SetColumn(horizValTxt, 1);
        horizHeader.Children.Add(horizValTxt);
        var horizSlider = new Slider { Style = posSliderStyle, Minimum = -300, Maximum = 300, Value = Math.Clamp(_config.Current.HorizontalOffsetPx, -300, 300), Margin = new Thickness(0, 0, 0, 8) };
        horizSlider.ValueChanged += (_, e) => { _config.Current.HorizontalOffsetPx = Math.Round(e.NewValue); horizValTxt.Text = $"{_config.Current.HorizontalOffsetPx:+#;-#;0} px"; PositionHost(); };
        horizSlider.PreviewMouseLeftButtonUp += (_, _) => _config.Save();
        displayStack.Children.Add(horizHeader);
        displayStack.Children.Add(horizSlider);

        var resetPosBtn = new Button { Content = "居中重置", FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5), HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "将灵动岛恢复到屏幕正中央" };
        resetPosBtn.Click += (_, _) => { _config.Current.TopOffsetPx = 4; _config.Current.HorizontalOffsetPx = 0; _config.Save(); PositionHost(); OpenPanel("设置"); };
        displayStack.Children.Add(resetPosBtn);
        displayStack.Children.Add(new TextBlock
        {
            Text = "提示：也可直接按住 L1 / L2 胶囊空白处左右拖动，靠近屏幕中央时会自动磁吸居中。",
            Foreground = BrushTextSecondary,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 7, 2, 0)
        });
        PanelContent.Children.Add(CreateGlassCard(displayStack, new Thickness(13, 11, 13, 11)));
    }

    private void LoadSettingsAiMcpSubTab()
    {
        // Card 1: Local MCP Server (Expose Windows-Island to Antigravity / Muse / Cursor / Claude)
        PanelContent.Children.Add(CreateSectionHeader("本机 MCP 服务（供外部 AI 调用灵动岛）"));
        var srvStack = new StackPanel();
        srvStack.Children.Add(CreateToggleRow("对外提供 Streamable HTTP MCP", () => _config.Current.EnableMcpServer, v =>
        {
            _config.Current.EnableMcpServer = v;
            _config.Save();
            if (v) _mcpServer.Start();
            else _mcpServer.Stop();
            OpenPanel("设置");
            ShowPanelInlineToast(v ? $"MCP Server 已启动：{_mcpServer.EndpointUrl}" : "本地 MCP Server 已关闭");
        }, "\uE968", Color.FromRgb(48, 209, 88)));

        srvStack.Children.Add(new TextBlock
        {
            Text = _mcpServer.IsRunning
                ? "运行中 · 8 个工具就绪（供 Antigravity / Cursor / Claude 向灵动岛推通知、弹窗审批与暂存文件）"
                : $"未运行 · {_mcpServer.LastError ?? "已关闭"}",
            Foreground = _mcpServer.IsRunning ? BrushWeChat : BrushTextSecondary,
            FontSize = 10.8,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 2, 0, 5)
        });

        var endpointRow = new Grid();
        endpointRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        endpointRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        endpointRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var endpointBox = new TextBox { Text = _mcpServer.EndpointUrl, IsReadOnly = true, Height = 32, FontSize = 11.5, Margin = new Thickness(0, 0, 6, 0) };
        endpointBox.GotFocus += (_, _) => { Activate(); endpointBox.SelectAll(); };

        var copyUrlBtn = new Button { Content = "复制地址", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Height = 32, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 5, 0) };
        copyUrlBtn.Click += (_, _) => { try { Clipboard.SetText(_mcpServer.EndpointUrl); ShowPanelInlineToast($"已复制 MCP 地址：{_mcpServer.EndpointUrl}"); } catch { } };

        var copyMcpCfgBtn = new Button { Content = "复制 JSON", FontSize = 10.8, Height = 32, Padding = new Thickness(9, 0, 9, 0) };
        copyMcpCfgBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText($$"""
{
  "mcpServers": {
    "windows-island": {
      "url": "{{_mcpServer.EndpointUrl}}"
    }
  }
}
""");
                ShowPanelInlineToast("已复制标准 MCP JSON，可直接粘进 Antigravity / Cursor / Claude / Muse");
            }
            catch { }
        };
        Grid.SetColumn(copyUrlBtn, 1);
        Grid.SetColumn(copyMcpCfgBtn, 2);
        endpointRow.Children.Add(endpointBox);
        endpointRow.Children.Add(copyUrlBtn);
        endpointRow.Children.Add(copyMcpCfgBtn);
        srvStack.Children.Add(endpointRow);
        PanelContent.Children.Add(CreateGlassCard(srvStack, new Thickness(13, 11, 13, 11)));

        // Card 2: AI Model API Configuration
        PanelContent.Children.Add(CreateSectionHeader("岛内对话模型 API（在灵动岛输入框提问时调用此配置）"));
        var aiStack = new StackPanel();
        var presetWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var (urlHost, urlBox) = CreatePlaceholderTextBox(_config.Current.AiApiBaseUrl, "https://api.openai.com/v1", height: 34, fontSize: 12.5, tooltip: "OpenAI 兼容 API Base URL", margin: new Thickness(0, 0, 0, 8));
        var (modelHost, modelBox) = CreatePlaceholderTextBox(_config.Current.AiModel, "例如 gpt-4o-mini / qwen-vl-max", height: 34, fontSize: 12.5, tooltip: "模型名称（识图需支持视觉的模型）", margin: new Thickness(0, 0, 0, 8));
        var (keyHost, keyBox) = CreatePlaceholderTextBox(_config.Current.AiApiKey, "粘贴你的 API Key（仅存本机）", height: 34, fontSize: 12.5, tooltip: "API Key（仅保存在本地 config.json）");

        foreach (var p in AiAssistantService.Presets)
        {
            var preset = p;
            var pBtn = new Button { Content = preset.Name, FontSize = 11, Padding = new Thickness(8.5, 4, 8.5, 4), Margin = new Thickness(0, 0, 5, 5) };
            pBtn.Click += (_, _) =>
            {
                urlBox.Text = preset.BaseUrl;
                modelBox.Text = preset.DefaultModel;
                _config.Current.AiApiBaseUrl = preset.BaseUrl;
                _config.Current.AiModel = preset.DefaultModel;
                _config.Save();
                ShowPanelInlineToast($"已填入 {preset.Name} 预设，填写 Key 后即可使用");
            };
            presetWrap.Children.Add(pBtn);
        }
        aiStack.Children.Add(presetWrap);

        aiStack.Children.Add(new TextBlock { Text = "API 地址", Foreground = BrushTextSecondary, FontSize = 11.5, Margin = new Thickness(2, 0, 0, 3) });
        aiStack.Children.Add(urlHost);
        aiStack.Children.Add(new TextBlock { Text = "模型名称（识图需支持视觉的模型）", Foreground = BrushTextSecondary, FontSize = 11.5, Margin = new Thickness(2, 0, 0, 3) });
        aiStack.Children.Add(modelHost);
        aiStack.Children.Add(new TextBlock { Text = "API Key", Foreground = BrushTextSecondary, FontSize = 11.5, Margin = new Thickness(2, 0, 0, 3) });
        aiStack.Children.Add(keyHost);

        var saveAiBtn = new Button { Content = "保存 AI 配置", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 9, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        saveAiBtn.Click += (_, _) =>
        {
            _config.Current.AiApiBaseUrl = urlBox.Text.Trim();
            _config.Current.AiModel = modelBox.Text.Trim();
            _config.Current.AiApiKey = keyBox.Text.Trim();
            _config.Save();
            ShowPanelInlineToast("AI 配置已保存");
        };
        aiStack.Children.Add(saveAiBtn);
        PanelContent.Children.Add(CreateGlassCard(aiStack, new Thickness(13, 11, 13, 11)));

        // Card 3: External MCP Client (optional Playwright-MCP / Windows-MCP / Filesystem)
        PanelContent.Children.Add(CreateSectionHeader("外部 MCP 客户端（可选：给岛内 AI 挂载开源工具）"));
        var mcpStack = new StackPanel();

        var statuses = _mcp.GetServerStatuses();
        if (statuses.Count == 0)
        {
            mcpStack.Children.Add(new TextBlock
            {
                Text = "尚未挂载外部 MCP。可点击下方模板一键添加开源 MCP，或直接编辑 mcp_servers.json。",
                Foreground = BrushTextSecondary,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 4, 2, 7)
            });
        }
        else
        {
            foreach (var st in statuses)
            {
                var captured = st;
                var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                string statusDesc = captured.Connected
                    ? $"{captured.Transport} · 已连 ({captured.ToolCount} 工具)"
                    : !string.IsNullOrEmpty(captured.LastError)
                        ? $"{captured.Transport} · {captured.LastError}"
                        : $"{captured.Transport} · 待连接（提问时按需启动）";
                info.Children.Add(new TextBlock { Text = captured.Name, Foreground = BrushTextPrimary, FontSize = 12.2, FontWeight = FontWeights.Medium });
                info.Children.Add(new TextBlock { Text = statusDesc, Foreground = captured.Connected ? BrushWeChat : BrushTextSecondary, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis });
                row.Children.Add(info);

                var tog = new CheckBox { Style = (Style)FindResource("IosToggleStyle"), IsChecked = captured.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) };
                tog.Click += (_, _) => _mcp.SetServerEnabled(captured.Name, tog.IsChecked == true);
                Grid.SetColumn(tog, 1);
                row.Children.Add(tog);

                var delBtn = new Button
                {
                    Style = (Style)FindResource("StatusIconButtonStyle"),
                    Width = 28,
                    Height = 28,
                    ToolTip = "删除该 MCP",
                    Content = new TextBlock { Text = "\uE711", FontFamily = IconFontFamily, FontSize = 10, Foreground = BrushTextSecondary }
                };
                delBtn.Click += (_, _) => { _mcp.RemoveServer(captured.Name); OpenPanel("设置"); };
                Grid.SetColumn(delBtn, 2);
                row.Children.Add(delBtn);
                mcpStack.Children.Add(row);
            }
        }

        var addRow = new Grid { Margin = new Thickness(0, 6, 0, 7) };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var (mcpNameHost, mcpNameBox) = CreatePlaceholderTextBox("", "服务名", height: 32, fontSize: 11.5, tooltip: "服务名（如 playwright）", margin: new Thickness(0, 0, 6, 0));
        var (mcpTargetHost, mcpTargetBox) = CreatePlaceholderTextBox("", "http://... 或 uvx windows-mcp", height: 32, fontSize: 11.5, tooltip: "HTTP 地址 (http://...) 或 stdio 命令 (如 uvx windows-mcp)", margin: new Thickness(0, 0, 6, 0));

        var addMcpBtn = new Button { Content = "添加", FontSize = 11.5, Height = 32, Padding = new Thickness(10, 0, 10, 0) };
        addMcpBtn.Click += (_, _) =>
        {
            string n = mcpNameBox.Text.Trim();
            string t = mcpTargetBox.Text.Trim();
            if (string.IsNullOrEmpty(n) || string.IsNullOrEmpty(t))
            {
                ShowPanelInlineToast("请填写服务名和地址/命令（例如 windows-mcp + uvx windows-mcp）");
                return;
            }
            McpServerEntry entry = (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                ? new McpServerEntry { Enabled = true, Url = t }
                : new McpServerEntry { Enabled = true, Command = t.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0], Args = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList() };
            _mcp.AddOrUpdateServer(n, entry);
            OpenPanel("设置");
            ShowPanelInlineToast($"已添加 MCP：{n}");
        };
        Grid.SetColumn(mcpTargetHost, 1);
        Grid.SetColumn(addMcpBtn, 2);
        addRow.Children.Add(mcpNameHost);
        addRow.Children.Add(mcpTargetHost);
        addRow.Children.Add(addMcpBtn);
        mcpStack.Children.Add(addRow);

        var mcpPresetWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
        foreach (var (pKey, pLabel, pEntry) in McpClientService.Presets)
        {
            string k = pKey;
            var eTemplate = pEntry;
            var pBtn = new Button { Content = "+ " + pLabel, FontSize = 10.6, Padding = new Thickness(8, 3.5, 8, 3.5), Margin = new Thickness(0, 0, 5, 5) };
            pBtn.Click += (_, _) => { _mcp.AddOrUpdateServer(k, eTemplate); OpenPanel("设置"); ShowPanelInlineToast($"已添加模板 {k}"); };
            mcpPresetWrap.Children.Add(pBtn);
        }
        mcpStack.Children.Add(mcpPresetWrap);

        var mcpActionRow = new StackPanel { Orientation = Orientation.Horizontal };
        var editJsonBtn = new Button { Content = "编辑 mcp_servers.json", FontSize = 11, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 7, 0) };
        editJsonBtn.Click += (_, _) => _mcp.OpenConfigInEditor();
        var reloadMcpBtn = new Button { Content = "连接 / 重载 MCP", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(11, 5, 11, 5) };
        reloadMcpBtn.Click += async (_, _) =>
        {
            reloadMcpBtn.IsEnabled = false;
            ShowPanelInlineToast("正在连接已启用的 MCP 服务…");
            try
            {
                await _mcp.ReloadAllAsync();
                OpenPanel("设置");
                int connectedTools = _mcp.GetServerStatuses().Where(x => x.Connected).Sum(x => x.ToolCount);
                ShowPanelInlineToast($"MCP 重载完成，已就绪 {connectedTools} 个外部工具");
            }
            catch (Exception ex) { ShowPanelInlineToast($"MCP 连接失败：{ex.Message}"); }
            finally { reloadMcpBtn.IsEnabled = true; }
        };
        mcpActionRow.Children.Add(editJsonBtn);
        mcpActionRow.Children.Add(reloadMcpBtn);
        mcpStack.Children.Add(mcpActionRow);
        PanelContent.Children.Add(CreateGlassCard(mcpStack, new Thickness(13, 11, 13, 11)));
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

        // Add new email account card (QQ / Gmail / 163 / Outlook / Custom)
        PanelContent.Children.Add(CreateSectionHeader("添加邮箱账号（本地 DPAPI 加密保存授权码）"));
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
        PanelContent.Children.Add(CreateSectionHeader("智能免打扰与消息去重"));
        var smartStack = new StackPanel();
        smartStack.Children.Add(CreateToggleRow("前台静默（正在看微信 / QQ / Antigravity 时不弹岛）", () => _config.Current.ForegroundSilenceEnabled, v =>
        {
            _config.Current.ForegroundSilenceEnabled = v;
            _messages.ForegroundSilenceEnabled = v;
            _config.Save();
        }, "\uE7ED", Color.FromRgb(10, 132, 255)));
        smartStack.Children.Add(CreateSettingsDivider());
        smartStack.Children.Add(CreateToggleRow("屏蔽 Antigravity 重复系统通知（仅保留 MCP 胶囊）", () => _config.Current.SuppressAntigravityDuplicateToast, v =>
        {
            _config.Current.SuppressAntigravityDuplicateToast = v;
            _messages.SuppressAntigravityDuplicateToast = v;
            _config.Save();
        }, "\uE73E", Color.FromRgb(48, 209, 88)));
        PanelContent.Children.Add(CreateGlassCard(smartStack, new Thickness(13, 8, 13, 8)));

        PanelContent.Children.Add(CreateSectionHeader("隐私微露灯 · 剪贴板微动作 · 下载进度"));
        var microStack = new StackPanel();
        microStack.Children.Add(CreateToggleRow("麦克风 / 摄像头隐私微露灯（自动隐藏时顶边微露）", () => _config.Current.PrivacyIndicatorEnabled, v =>
        {
            _config.Current.PrivacyIndicatorEnabled = v;
            _privacyMonitor.Enabled = v;
            UpdatePrivacyIndicators();
            _config.Save();
        }, "\uE720", Color.FromRgb(255, 159, 10)));
        microStack.Children.Add(CreateSettingsDivider());
        microStack.Children.Add(CreateToggleRow("剪贴板智能微动作（报错问 AI / 翻译 / 扫码 / 色值）", () => _config.Current.SmartClipboardEnabled, v =>
        {
            _config.Current.SmartClipboardEnabled = v;
            _config.Save();
        }, "\uE77F", Color.FromRgb(191, 90, 242)));
        microStack.Children.Add(CreateSettingsDivider());
        microStack.Children.Add(CreateToggleRow("浏览器下载实时进度上岛（完成后自动入暂存架）", () => _config.Current.DownloadMonitorEnabled, v =>
        {
            _config.Current.DownloadMonitorEnabled = v;
            _downloadMonitor.Enabled = v;
            _config.Save();
        }, "\uE896", Color.FromRgb(64, 156, 255)));
        PanelContent.Children.Add(CreateGlassCard(microStack, new Thickness(13, 8, 13, 8)));

        PanelContent.Children.Add(CreateSectionHeader("微信 / QQ 与硬件提醒"));
        var notifyStack = new StackPanel();
        notifyStack.Children.Add(CreateToggleRow("消息通知轻打开上岛", () => _config.Current.NotificationInterrupt, v =>
        {
            _config.Current.NotificationInterrupt = v;
            _messages.InterruptEnabled = v;
            _config.Save();
        }, "\uEA8F", Color.FromRgb(255, 69, 58)));
        notifyStack.Children.Add(CreateSettingsDivider());
        notifyStack.Children.Add(CreateToggleRow("微信 / QQ 无侵入隐私感知（仅显示发件人）", () => _config.Current.WeChatQQAssistEnabled, v =>
        {
            _config.Current.WeChatQQAssistEnabled = v;
            _messages.AssistEnabled = v;
            _config.Save();
        }, "\uE8BD", Color.FromRgb(7, 193, 96)));
        notifyStack.Children.Add(CreateSettingsDivider());
        notifyStack.Children.Add(CreateToggleRow("硬件微提醒（充电 / 大小写 / 蓝牙耳机）", () => _config.Current.HardwareAlertsEnabled, v =>
        {
            _config.Current.HardwareAlertsEnabled = v;
            _hwAlerts.Enabled = v;
            _config.Save();
        }, "\uE945", Color.FromRgb(255, 159, 10)));
        PanelContent.Children.Add(CreateGlassCard(notifyStack, new Thickness(13, 8, 13, 8)));

        PanelContent.Children.Add(CreateSectionHeader("启动与剪贴板"));
        var prefStack = new StackPanel();
        prefStack.Children.Add(CreateToggleRow("开机自动启动", () => _isStartupEnabled, v =>
        {
            if (_config.SetStartup(v)) _isStartupEnabled = v;
            else ShowPanelInlineToast("无法修改开机启动项");
        }, "\uE7E8", Color.FromRgb(10, 132, 255)));
        prefStack.Children.Add(CreateSettingsDivider());
        prefStack.Children.Add(CreateToggleRow("记录本次剪贴板历史", () => _config.Current.ClipboardHistory, v =>
        {
            _config.Current.ClipboardHistory = v;
            if (!v) _clipboardHistory.Clear();
            _config.Save();
        }, "\uE77F", Color.FromRgb(48, 176, 199)));
        PanelContent.Children.Add(CreateGlassCard(prefStack, new Thickness(13, 8, 13, 8)));

        // About & App Lifecycle Card (Apple Settings pattern: version + system shortcut + Exit)
        PanelContent.Children.Add(CreateSectionHeader("应用与退出"));
        var appStack = new StackPanel();
        var verRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        verRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        verRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        verRow.Children.Add(CreateIconLabel("\uE946", "Windows Island · v4.3", 12.5, BrushTextPrimary));
        var winSetBtn = new Button { Content = "Windows 设置", FontSize = 11.5, Padding = new Thickness(10, 4.5, 10, 4.5), ToolTip = "打开系统设置" };
        winSetBtn.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true }); } catch { } };
        Grid.SetColumn(winSetBtn, 1);
        verRow.Children.Add(winSetBtn);
        appStack.Children.Add(verRow);

        var exitBtn = new Button
        {
            Content = CreateIconLabel("\uE7E8", "退出 Windows Island", 12.5, Brushes.White),
            Background = BrushDangerFill,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 7, 12, 7),
            ToolTip = "完全关闭灵动岛后台进程与托盘图标"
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
