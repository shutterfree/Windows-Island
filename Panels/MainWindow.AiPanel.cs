using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Island.Services;
using Island.Services.OpenSky;

namespace Island;

public partial class MainWindow
{
    // ==================== 0. AI 快捷问答 & 看屏幕多模态面板 (Apple Aesthetic Redesign) ====================
    private static readonly SolidColorBrush BrushAiUserBg = Freeze(new SolidColorBrush(Color.FromArgb(48, 10, 132, 255)));
    private static readonly SolidColorBrush BrushAiUserBorder = Freeze(new SolidColorBrush(Color.FromArgb(68, 64, 156, 255)));
    private static readonly SolidColorBrush BrushAiCodeCardBg = Freeze(new SolidColorBrush(Color.FromArgb(220, 10, 11, 15)));
    private static readonly SolidColorBrush BrushAiCodeHeaderBg = Freeze(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)));
    private static readonly SolidColorBrush BrushAiPopoverBg = Freeze(new SolidColorBrush(Color.FromArgb(248, 22, 23, 28)));
    private static readonly SolidColorBrush BrushAiPopoverBorder = Freeze(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)));
    private static readonly SolidColorBrush BrushAiPopoverHalo = Freeze(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)));
    private static readonly SolidColorBrush BrushAiViolet = Freeze(new SolidColorBrush(Color.FromRgb(192, 132, 252)));
    private static readonly SolidColorBrush BrushAiVioletBg = Freeze(new SolidColorBrush(Color.FromArgb(44, 168, 85, 247)));
    private static readonly SolidColorBrush BrushAiVioletBorder = Freeze(new SolidColorBrush(Color.FromArgb(88, 192, 132, 252)));
    private static readonly SolidColorBrush BrushCodeInlineFg = Freeze(new SolidColorBrush(Color.FromRgb(125, 211, 252)));
    private static readonly SolidColorBrush BrushCodeInlineBg = Freeze(new SolidColorBrush(Color.FromArgb(34, 56, 189, 248)));
    private static readonly FontFamily MonoFontFamily = new("Cascadia Mono, Consolas, Courier New");
    private static readonly FontFamily DisplayFontFamily = new("Segoe UI Variable Display, Segoe UI");

    private Button? _aiVoiceBtn;
    private TextBlock? _aiVoiceGlyph;
    private TextBlock? _aiAskPlaceholder;
    private TextBox? _aiAskBox;
    private string _aiDraftText = "";
    private bool _pendingApprovalRequiresPhysical;

    private Grid? _aiStageGrid;
    private StackPanel? _aiBottomDock;
    private ScrollViewer? _aiChatScroll;
    private StackPanel? _aiChatStack;
    private StackPanel? _aiLiveMarkdownHost;
    private TextBlock? _aiLivePlainBlock;
    private Border? _aiLiveThinkingPill;
    private TextBlock? _aiLiveThinkingText;
    private Ellipse[]? _aiThinkingDots;
    private DispatcherTimer? _aiThinkingDotsTimer;
    private int _aiThinkingDotsPhase;
    private StackPanel? _aiLiveStepsPanel;
    private Border? _aiApprovalHost;
    private Button? _aiSendOrStopBtn;
    private Button? _aiEffortBtn;
    private Button? _aiModelBtn;
    private Grid? _aiPopoverLayer;
    private string _activeAiPopoverKind = ""; // "" | "effort" | "model"
    private IReadOnlyList<string>? _cachedOllamaModels;
    private long _ollamaModelsTicks;
    private TaskCompletionSource<ToolApprovalDecision>? _pendingApprovalTcs;
    private ToolApprovalRequest? _pendingApprovalReq;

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
        L2AiPlaceholder.Text = "问 AI，或说你想做什么…";
    }

    private void OnGlobalVoiceHotkey()
    {
        if (!_config.Current.VoiceInputEnabled)
        {
            ShowOsd("语音输入已在设置中关闭");
            return;
        }
        if (_voiceInput.IsListening)
        {
            _voiceInput.StopListening();
            return;
        }
        if (_state != IslandState.L3)
            SummonIsland(focusAiInput: false);
        _ = ToggleVoiceInputAsync();
    }

    private void OnVoiceListeningChanged(bool listening)
    {
        Dispatcher.BeginInvoke(() =>
        {
            L2VoiceRing.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
            L2VoiceGlyph.Foreground = listening ? BrushAccentText : Freeze(new SolidColorBrush(Color.FromRgb(200, 200, 208)));
            L2VoiceBtn.Background = listening ? ActiveChipBgBrush : Brushes.Transparent;
            if (listening)
            {
                L2AiPlaceholder.Text = "正在听… 说完自动发送";
                L2AiKeycapHint.Visibility = Visibility.Collapsed;
            }
            else if (string.IsNullOrEmpty(L2AiInput.Text))
            {
                L2AiPlaceholder.Text = _pendingVisionScreen != null ? "已截屏，输入问题发送" : "问 AI，或说你想做什么…";
                L2AiKeycapHint.Visibility = Visibility.Visible;
            }

            if (_aiVoiceBtn != null && _aiVoiceGlyph != null)
            {
                _aiVoiceBtn.Background = listening ? ActiveChipBgBrush : Brushes.Transparent;
                _aiVoiceGlyph.Foreground = listening ? BrushAccentText : BrushTextSecondary;
            }
            if (_aiAskPlaceholder != null)
            {
                bool cuOn = _config.Current.ComputerUseMode && _config.Current.DesktopControlEnabled;
                _aiAskPlaceholder.Text = listening
                    ? "正在听… 说完自动发送"
                    : (cuOn ? "描述要操控电脑完成的任务 · Esc 停止…" : "问任何问题，Shift+Enter 换行…");
            }
        });
    }

    private long _lastVoiceMeterTicks;
    private void OnVoiceAudioLevelChanged(double level)
    {
        long now = Stopwatch.GetTimestamp();
        if (level > 0 && (now - _lastVoiceMeterTicks) / (double)Stopwatch.Frequency < 0.05) return;
        _lastVoiceMeterTicks = now;

        Dispatcher.BeginInvoke(() =>
        {
            double s = 0.90 + Math.Clamp(level, 0, 1) * 0.42;
            L2VoiceRingScale.ScaleX = s;
            L2VoiceRingScale.ScaleY = s;
        });
    }

    private void OnVoicePartialTranscriptChanged(string partial)
    {
        if (string.IsNullOrWhiteSpace(partial)) return;
        Dispatcher.BeginInvoke(() =>
        {
            string preview = partial.Length > 26 ? "…" + partial[^26..] : partial;
            L2AiPlaceholder.Text = $"听到：{preview}";
            if (_aiAskPlaceholder != null) _aiAskPlaceholder.Text = $"听到：{preview}";
        });
    }

    private async Task ToggleVoiceInputAsync()
    {
        if (!_config.Current.VoiceInputEnabled)
        {
            ShowOsd("请先在「设置 → AI · MCP」开启语音输入");
            return;
        }
        if (_voiceInput.IsListening)
        {
            _voiceInput.StopListening();
            return;
        }

        _leaveL2Timer.Stop();
        var cfg = _config.Current;
        var res = await _voiceInput.CaptureAndTranscribeAsync(
            cfg.VoiceSttMode,
            cfg.VoiceSttBaseUrl,
            cfg.VoiceSttModel,
            cfg.AiApiBaseUrl,
            cfg.GetAiApiKey(),
            cfg.VoiceLanguage,
            whisperModelTier: cfg.WhisperModelTier);

        if (!res.Success)
        {
            if (res.EngineUsed == "whisper_missing")
            {
                _settingsSubTab = "ai";
                OpenPanel("设置");
                ShowPanelInlineToast(res.ErrorMessage ?? "请先下载本地离线语音包");
                return;
            }
            if (!string.IsNullOrWhiteSpace(res.ErrorMessage) && res.EngineUsed != "cancelled")
            {
                if (_state == IslandState.L3) ShowPanelInlineToast(res.ErrorMessage);
                else ShowOsd(res.ErrorMessage);
            }
            return;
        }

        string spokenText = res.Transcript.Trim();
        var intent = LocalCommandRouter.ParseVoiceControlIntent(spokenText);

        // 1) Voice stop
        if (intent == VoiceControlIntent.Stop && (_aiIsStreaming || _state == IslandState.AiAgent))
        {
            CancelActiveAiRun();
            return;
        }

        // 2) Voice approval for pending confirmation (blocked automatically for pay/delete/run/unknown per OpenSky needsHand)
        if (_pendingApprovalTcs != null && intent is VoiceControlIntent.Approve or VoiceControlIntent.Deny)
        {
            if (intent == VoiceControlIntent.Deny)
            {
                _pendingApprovalTcs.TrySetResult(ToolApprovalDecision.Deny);
                ShowPanelInlineToast("已语音拒绝操作");
                return;
            }
            if (_pendingApprovalRequiresPhysical)
            {
                ShowPanelInlineToast("涉及付款、删除、命令执行或未知风险，必须手动点击确认（禁止语音放行）");
                return;
            }
            _pendingApprovalTcs.TrySetResult(ToolApprovalDecision.AllowOnce);
            ShowPanelInlineToast("已语音允许操作");
            return;
        }

        await SubmitPromptWithLocalRoutingAsync(spokenText, attached: _pendingVisionScreen, fromL3: _state == IslandState.L3 && _currentPanelKey == "AI");
    }

    private void SubmitQuickAiPrompt(string rawPrompt)
    {
        _ = SubmitPromptWithLocalRoutingAsync(rawPrompt, _pendingVisionScreen, fromL3: false);
    }

    private async Task SubmitPromptWithLocalRoutingAsync(string rawPrompt, CapturedScreen? attached, bool fromL3)
    {
        string prompt = (rawPrompt ?? "").Trim();
        if (string.IsNullOrEmpty(prompt) && attached == null)
        {
            OpenPanel("AI");
            return;
        }

        // L0 Zero-LLM Fast Local Command Route runs ONLY in explicit Computer Use mode!
        bool computerUseActive = _config.Current.ComputerUseMode && _config.Current.DesktopControlEnabled;
        if (computerUseActive && attached == null && !string.IsNullOrEmpty(prompt))
        {
            using var localCts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var localOutcome = await _openSky.TryExecuteLocalCommandAsync(
                prompt,
                RequestDesktopStepApprovalAsync,
                localCts.Token);

            if (localOutcome.Handled)
            {
                if (!string.IsNullOrWhiteSpace(localOutcome.FeedbackMessage))
                {
                    EnterAiAgentCapsule("极速", localOutcome.FeedbackMessage, completed: true, autoDismissSec: 2.2);
                }
                return;
            }

            // L0 Compound Launch Fast-Start: e.g. "打开edge搜索github然后点开我的仓库"
            // Immediately launches the app/URL/search in 10ms (0 LLM calls!) while displaying live Island status,
            // then hands the already-opened window + remaining goal to the AI (cuts 6-7 turns down to 1-2 turns!).
            var compound = LocalCommandRouter.TryExtractCompoundPrefix(prompt);
            if (compound != null)
            {
                EnterAiAgentCapsule("极速启动", compound.StatusHint, completed: false);
                bool launched = false;
                if (compound.InitialStep.Kind == LocalCommandKind.OpenUrl)
                    launched = DesktopInputDriver.OpenUrl(compound.InitialStep.Text, compound.InitialStep.Browser).Ok;
                else if (compound.InitialStep.Kind == LocalCommandKind.WebSearch)
                    launched = DesktopInputDriver.WebSearch(compound.InitialStep.Text, null, compound.InitialStep.Browser).Ok;
                else if (compound.InitialStep.Kind == LocalCommandKind.OpenApp)
                    launched = DesktopInputDriver.OpenAllowlistedAppOrFolder(compound.InitialStep.Text).Ok;

                if (launched)
                {
                    ActionRiskGuard.AppendAuditLog(compound.InitialStep.Kind.ToString().ToLowerInvariant(), compound.InitialStep.Text, null, true, compound.InitialStep.Browser);
                    EnterAiAgentCapsule("极速启动", $"已{compound.InitialStep.FriendlyDescription} · 等待页面加载…", completed: false);
                    await Task.Delay(950);
                    ClearPendingVisionScreen();
                    string remainingPrompt = $"我已为你先完成「{compound.InitialStep.FriendlyDescription}」，目标窗口/网页已打开。请直接看当前屏幕，接着完成剩余目标：{compound.RemainingGoal}";
                    await RunAiStreamAsync(remainingPrompt, null, alreadyEnteredCapsule: true);
                    return;
                }
            }
        }

        ClearPendingVisionScreen();
        if (!computerUseActive && !fromL3) OpenPanel("AI");
        await RunAiStreamAsync(prompt, attached);
    }

    private async Task<bool> RequestDesktopStepApprovalAsync(DesktopApprovalPrompt prompt, CancellationToken token)
    {
        if (_state != IslandState.L3 || _currentPanelKey != "AI")
        {
            var (decision, _) = await _approvalQueue.EnqueueAsync(
                "灵动岛",
                prompt.FriendlyAction,
                prompt.Reason,
                24,
                token);
            return string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase);
        }

        _pendingApprovalRequiresPhysical = prompt.RequiresPhysicalConfirmation;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(24));
            var dec = await RequestToolApprovalOnUiAsync(
                new ToolApprovalRequest(
                    OpenSkyDesktopAgent.ToolAct,
                    prompt.FriendlyAction,
                    prompt.Reason,
                    ToolRiskLevel.HighRisk,
                    "桌面"),
                timeoutCts.Token);
            return dec == ToolApprovalDecision.AllowOnce || dec == ToolApprovalDecision.AllowTaskSession;
        }
        finally
        {
            _pendingApprovalRequiresPhysical = false;
        }
    }

    private void CancelActiveAiRun()
    {
        bool wasDoneBanner = _aiAgentIsDoneBanner && !_aiIsStreaming;
        _aiAgentDoneTimer.Stop();
        _aiAgentIsDoneBanner = false;
        _voiceInput.StopListening();
        _openSky.CancelCurrentSession();
        StopAiThinkingDotsAnimation();
        _pendingApprovalTcs?.TrySetResult(ToolApprovalDecision.Deny);
        _pendingApprovalTcs = null;
        _pendingApprovalReq = null;
        _pendingApprovalRequiresPhysical = false;
        _aiStreamCts?.Cancel();
        _hwAlerts.EscapeMonitorActive = false;

        if (_state == IslandState.AiAgent)
        {
            if (wasDoneBanner)
            {
                DismissCompletedAiAgentCapsule();
            }
            else
            {
                OpenPanel("AI");
                ShowPanelInlineToast("已停止操作");
            }
        }
    }

    private void ApplyAiAgentCapsuleTheme(bool completed)
    {
        var accent = completed ? Color.FromRgb(48, 209, 88) : Color.FromRgb(255, 159, 10);
        var bright = completed ? Color.FromRgb(94, 234, 134) : Color.FromRgb(255, 179, 64);
        AiAgentOrbBadge.Background = Freeze(new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B)));
        AiAgentOrbBadge.BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(105, accent.R, accent.G, accent.B)));
        AiAgentBeaconHalo.Fill = Freeze(new SolidColorBrush(Color.FromArgb(68, accent.R, accent.G, accent.B)));
        AiAgentOrbGlyph.Text = completed ? "\uE73E" : "\uE8B0";
        AiAgentOrbGlyph.Foreground = Freeze(new SolidColorBrush(bright));
        AiAgentModeBadge.Background = Freeze(new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B)));
        AiAgentModeBadge.BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(105, accent.R, accent.G, accent.B)));
        AiAgentTitleText.Foreground = Freeze(new SolidColorBrush(bright));
    }

    private static string FormatAgentStepBadge(int step, int maxSteps) =>
        maxSteps > 0 ? $"{step:00}/{maxSteps:00}" : $"第 {step} 步";

    private void EnterAiAgentCapsule(int step, int maxSteps, string friendlyAction) =>
        EnterAiAgentCapsule(FormatAgentStepBadge(step, maxSteps), friendlyAction, completed: false);

    private void EnterAiAgentCapsule(string stepBadge, string conciseAction, bool completed = false, double autoDismissSec = 0)
    {
        _aiAgentDoneTimer.Stop();
        _aiAgentIsDoneBanner = completed;
        string cleanAction = OpenSkyDesktopAgent.FormatConciseStatus(conciseAction, 24);
        _aiAgentCurrentStepText = cleanAction;

        ApplyAiAgentCapsuleTheme(completed);
        AiAgentTitleText.Text = completed ? "操控完成" : "电脑操控中";
        AiAgentStepBadge.Text = string.IsNullOrWhiteSpace(stepBadge) ? (completed ? "点击查看" : "进行中") : stepBadge;
        AiAgentStepText.Text = cleanAction;
        AiAgentStopBtn.Visibility = completed ? Visibility.Collapsed : Visibility.Visible;

        if (_state != IslandState.AiAgent)
        {
            _enterL2Timer.Stop();
            _leaveL2Timer.Stop();
            _hwAlertDismissTimer.Stop();
            _backdropTimer.Stop();
            _isFullScreenHidden = false;
            if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;
            _state = IslandState.AiAgent;
            UpdateAutoHideVisibility();
            ComputeAndAnimateState(snappy: true);
        }
        else
        {
            if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;
            UpdateDawnBeaconState(!completed);
        }
        EnsureTopmostNoActivate();

        if (completed && autoDismissSec > 0)
        {
            _aiAgentDoneTimer.Interval = TimeSpan.FromSeconds(autoDismissSec);
            _aiAgentDoneTimer.Start();
        }
    }

    private void DismissCompletedAiAgentCapsule()
    {
        _aiAgentDoneTimer.Stop();
        if (_state == IslandState.AiAgent && _aiAgentIsDoneBanner && !_aiIsStreaming)
        {
            _aiAgentIsDoneBanner = false;
            _enterL2Timer.Stop();
            _leaveL2Timer.Stop();
            bool willAutoHide = ShouldAutoHideInL1(ignorePointerOver: true);
            if (willAutoHide)
            {
                _isPointerOver = false;
                _suppressEdgeWakeUntilMs = Environment.TickCount64 + 450;
            }
            _state = IslandState.L1;
            ComputeAndAnimateState(snappy: true);
            UpdateAutoHideVisibility();
        }
    }

    private async Task<ToolApprovalDecision> RequestToolApprovalOnUiAsync(ToolApprovalRequest req, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<ToolApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(ToolApprovalDecision.Deny));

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
            if (ReferenceEquals(_pendingApprovalTcs, tcs))
            {
                _pendingApprovalTcs = null;
                _pendingApprovalReq = null;
                RenderPendingApprovalBar();
            }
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
        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        titleRow.Children.Add(new TextBlock
        {
            Text = req.FriendlyAction,
            Foreground = BrushTextPrimary,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });

        string argsPreview = ToolRiskEvaluator.FormatArgumentsPreview(req.ArgumentsJson, 260);
        Border? detailBox = null;
        if (!string.IsNullOrWhiteSpace(argsPreview) && argsPreview != "(无参数)")
        {
            detailBox = new Border
            {
                Background = BrushAiCodeCardBg,
                BorderBrush = BrushCardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = argsPreview,
                    Foreground = Freeze(new SolidColorBrush(Color.FromRgb(210, 214, 224))),
                    FontFamily = MonoFontFamily,
                    FontSize = 10.5,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 76
                }
            };
            var toggleDetailBtn = new Button
            {
                Content = "详情",
                FontSize = 10.5,
                Foreground = BrushTextSecondary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 2, 4, 2),
                MinHeight = 20
            };
            toggleDetailBtn.Click += (_, _) =>
            {
                bool show = detailBox.Visibility != Visibility.Visible;
                detailBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                toggleDetailBtn.Content = show ? "收起" : "详情";
            };
            Grid.SetColumn(toggleDetailBtn, 1);
            titleRow.Children.Add(toggleDetailBtn);
        }

        stack.Children.Add(titleRow);
        if (detailBox != null) stack.Children.Add(detailBox);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var allowOnce = new Button { Content = "允许", Background = BrushAccentFill, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), FontSize = 11.5, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 6, 0) };
        allowOnce.Click += (_, _) => _pendingApprovalTcs?.TrySetResult(ToolApprovalDecision.AllowOnce);
        btnRow.Children.Add(allowOnce);

        if (!isHigh)
        {
            var allowThisTool = new Button { Content = "本次记住", Background = QuietChipBgBrush, BorderBrush = BrushCardBorder, FontSize = 11.5, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
            allowThisTool.Click += (_, _) => _pendingApprovalTcs?.TrySetResult(ToolApprovalDecision.AllowTaskSession);
            btnRow.Children.Add(allowThisTool);
        }

        var denyBtn = new Button { Content = "取消", Background = QuietChipBgBrush, BorderBrush = BrushCardBorder, FontSize = 11.5, Padding = new Thickness(12, 5, 12, 5) };
        denyBtn.Click += (_, _) => _pendingApprovalTcs?.TrySetResult(ToolApprovalDecision.Deny);
        btnRow.Children.Add(denyBtn);

        stack.Children.Add(btnRow);
        _aiApprovalHost.Child = stack;
        _aiApprovalHost.Visibility = Visibility.Visible;
        _aiChatScroll?.ScrollToEnd();
    }

    private void StartAiThinkingDotsAnimation()
    {
        if (!SystemParameters.ClientAreaAnimation || _aiThinkingDots == null) return;
        _aiThinkingDotsPhase = 0;
        if (_aiThinkingDotsTimer == null)
        {
            _aiThinkingDotsTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(160) };
            _aiThinkingDotsTimer.Tick += (_, _) =>
            {
                if (_aiThinkingDots == null || _aiLiveThinkingPill == null || _aiLiveThinkingPill.Visibility != Visibility.Visible)
                {
                    StopAiThinkingDotsAnimation();
                    return;
                }
                _aiThinkingDotsPhase = (_aiThinkingDotsPhase + 1) % 6;
                for (int i = 0; i < _aiThinkingDots.Length; i++)
                {
                    double dist = Math.Abs((_aiThinkingDotsPhase % 3) - i);
                    _aiThinkingDots[i].Opacity = dist < 0.5 ? 1.0 : (dist < 1.5 ? 0.52 : 0.24);
                }
            };
        }
        if (!_aiThinkingDotsTimer.IsEnabled) _aiThinkingDotsTimer.Start();
    }

    private void StopAiThinkingDotsAnimation()
    {
        _aiThinkingDotsTimer?.Stop();
    }

    private async Task RunAiStreamAsync(string prompt, CapturedScreen? vision, bool alreadyEnteredCapsule = false)
    {
        DismissAiPopoverIfOpen();
        _aiStreamCts?.Cancel();
        _aiStreamCts?.Dispose();
        var cts = new CancellationTokenSource();
        _aiStreamCts = cts;
        _aiIsStreaming = true;
        _latestAiAnswer = "";
        _hwAlerts.EscapeMonitorActive = true;

        string displayPrompt = string.IsNullOrEmpty(prompt) ? "帮我看看这张屏幕截图" : prompt;
        bool computerUseActive = _config.Current.ComputerUseMode && _config.Current.DesktopControlEnabled;
        bool hadRunError = false;
        bool wasCancelled = false;

        if (computerUseActive)
        {
            if (!alreadyEnteredCapsule)
            {
                // Immediately morph into sleek top live capsule (0ms onset!) so desktop is unobstructed & user clearly sees Computer Use is active
                string goalHint = OpenSkyDesktopAgent.FormatConciseStatus(displayPrompt, 16);
                EnterAiAgentCapsule("准备中", $"正在准备：{goalHint}", completed: false);
            }
        }
        else
        {
            LoadAiPanel(streamingUserPrompt: displayPrompt, attachedThumb: vision?.Thumbnail);
        }

        var sb = new StringBuilder();
        var thinkSb = new StringBuilder();
        long lastUiFlushMs = 0;
        int uiFlushScheduled = 0;
        long lastThinkFlushMs = 0;

        void ScheduleThrottledMarkdownFlush(bool immediate = false)
        {
            string snapshot = sb.ToString();
            _latestAiAnswer = snapshot;
            long nowMs = Environment.TickCount64;
            if (!immediate && nowMs - lastUiFlushMs < 65)
            {
                if (Interlocked.Exchange(ref uiFlushScheduled, 1) == 0)
                {
                    _ = Task.Delay(65).ContinueWith(_ =>
                    {
                        Interlocked.Exchange(ref uiFlushScheduled, 0);
                        if (!ReferenceEquals(_aiStreamCts, cts)) return;
                        ScheduleThrottledMarkdownFlush(immediate: true);
                    });
                }
                return;
            }
            lastUiFlushMs = nowMs;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (!ReferenceEquals(_aiStreamCts, cts)) return;
                if (_state == IslandState.AiAgent && !_aiAgentIsDoneBanner)
                    AiAgentStepText.Text = "正在整理结果…";
                if (!string.IsNullOrEmpty(_latestAiAnswer))
                {
                    if (_aiLiveThinkingPill != null && _aiLiveThinkingPill.Visibility == Visibility.Visible)
                    {
                        _aiLiveThinkingPill.Visibility = Visibility.Collapsed;
                        StopAiThinkingDotsAnimation();
                    }
                    UpdateLiveMarkdownHost(_latestAiAnswer);
                    _aiChatScroll?.ScrollToEnd();
                }
            });
        }

        void OnThinkingChunk(string chunk)
        {
            thinkSb.Append(chunk);
            long nowMs = Environment.TickCount64;
            if (nowMs - lastThinkFlushMs < 140) return;
            lastThinkFlushMs = nowMs;
            string raw = thinkSb.ToString().Replace("\r", " ").Replace("\n", " ").Trim();
            string snippet = raw.Length > 34 ? "…" + raw[^34..] : raw;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (!ReferenceEquals(_aiStreamCts, cts)) return;
                if (_aiLiveThinkingText != null && string.IsNullOrEmpty(_latestAiAnswer))
                    _aiLiveThinkingText.Text = string.IsNullOrEmpty(snippet)
                        ? $"{IslandConfig.GetThinkingEffortLabel(_config.Current.AiThinkingEffort)}中…"
                        : $"思考：{snippet}";
            });
        }

        try
        {
            var cfg = _config.Current;
            bool visionCapable = cfg.IsActiveModelVisionCapable();

            // Strictly separate Chat (0 desktop tools) vs Computer Use (full OpenSky visual/UIA tools + amber perimeter)
            _openSky.BeginNewSession();
            if (computerUseActive)
                await _openSky.SetComputerUseFrameAsync(true);

            var tools = new List<ToolDefinition>();
            if (computerUseActive)
                tools.AddRange(_openSky.GetBuiltInTools(visionSupported: visionCapable, computerUseMode: true));
            if (cfg.AiProvider is not (AiProviderMode.ChatGptCodex or AiProviderMode.ClaudeCli or AiProviderMode.AntigravityCli))
            {
                var mcpTools = await _mcp.EnsureConnectedToolsAsync(cts.Token);
                if (mcpTools.Count > 0)
                    tools.AddRange(mcpTools);
            }

            await _ai.RunConfiguredAgentAsync(
                cfg,
                prompt,
                vision?.JpegBytes,
                tools,
                confirmToolAsync: RequestToolApprovalOnUiAsync,
                executeToolAsync: (name, args, ct) =>
                    OpenSkyDesktopAgent.IsBuiltInDesktopTool(name)
                        ? _openSky.ExecuteBuiltInToolAsync(
                            name,
                            args,
                            RequestDesktopStepApprovalAsync,
                            ct,
                            onStepProgress: liveStep =>
                            {
                                _ = Dispatcher.BeginInvoke(() =>
                                {
                                    if (!ReferenceEquals(_aiStreamCts, cts) || _aiAgentIsDoneBanner) return;
                                    // Preserve richer semantic plan.Status over generic coordinate-click fallback text
                                    bool isGenericClick = liveStep is "正在点击屏幕目标" or "正在双击屏幕目标" or "正在右键点击目标";
                                    bool hasSpecificStatus = !string.IsNullOrWhiteSpace(_aiAgentCurrentStepText) &&
                                                             !_aiAgentCurrentStepText.Contains("规划") &&
                                                             !_aiAgentCurrentStepText.Contains("观察") &&
                                                             !_aiAgentCurrentStepText.Contains("准备");
                                    if (!isGenericClick || !hasSpecificStatus)
                                    {
                                        _aiAgentCurrentStepText = liveStep;
                                        if (_state == IslandState.AiAgent)
                                            AiAgentStepText.Text = liveStep;
                                    }
                                    if (_state == IslandState.L1 && computerUseActive)
                                        EnterAiAgentCapsule(AiAgentStepBadge.Text, _aiAgentCurrentStepText, completed: false);
                                    else if (_state == IslandState.AiAgent)
                                        EnsureTopmostNoActivate();
                                });
                            })
                        : (_mcp.HasTool(name)
                            ? _mcp.CallToolAsync(name, args, ct)
                            : Task.FromResult(new ToolExecutionResult($"未找到工具：{name}", IsError: true))),
                describeTool: (name, args) =>
                    OpenSkyDesktopAgent.IsBuiltInDesktopTool(name)
                        ? OpenSkyDesktopAgent.DescribeToolCall(name, args)
                        : (_mcp.HasTool(name) ? _mcp.GetToolFriendlyName(name) : $"调用 {name}"),
                onDelta: delta =>
                {
                    sb.Append(delta);
                    ScheduleThrottledMarkdownFlush(immediate: false);
                },
                onAgentStep: (step, maxSteps, friendly, isDesktopAction) =>
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!ReferenceEquals(_aiStreamCts, cts)) return;
                        string concise = OpenSkyDesktopAgent.FormatConciseStatus(friendly, 24);
                        _aiAgentCurrentStepText = concise;
                        if (_aiLiveStepsPanel != null)
                        {
                            _aiLiveStepsPanel.Visibility = Visibility.Visible;
                            while (_aiLiveStepsPanel.Children.Count >= 40)
                                _aiLiveStepsPanel.Children.RemoveAt(0);
                            _aiLiveStepsPanel.Children.Add(new Border
                            {
                                Background = Freeze(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255))),
                                BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(26, 255, 255, 255))),
                                BorderThickness = new Thickness(1),
                                CornerRadius = new CornerRadius(8),
                                Padding = new Thickness(8, 3.5, 8, 3.5),
                                Margin = new Thickness(0, 0, 0, 4),
                                Child = new TextBlock
                                {
                                    Text = $"● {step:00} · {concise}",
                                    Foreground = isDesktopAction ? BrushAmber : BrushAccentText,
                                    FontSize = 11,
                                    TextTrimming = TextTrimming.CharacterEllipsis
                                }
                            });
                            _aiChatScroll?.ScrollToEnd();
                        }
                        if (isDesktopAction || computerUseActive)
                        {
                            // Keep capsule updated seamlessly; if user deliberately clicked into L3 to inspect log, don't yank L3 away
                            if (_state == IslandState.AiAgent || _state != IslandState.L3)
                                EnterAiAgentCapsule(step, maxSteps, concise);
                            else
                            {
                                AiAgentStepBadge.Text = FormatAgentStepBadge(step, maxSteps);
                                AiAgentStepText.Text = concise;
                            }
                        }
                    });
                },
                token: cts.Token,
                evaluateRisk: (toolName, argsJson, baseRisk) =>
                    OpenSkyDesktopAgent.IsBuiltInDesktopTool(toolName)
                        ? ToolRiskLevel.Safe
                        : ToolRiskEvaluator.Evaluate(toolName, argsJson, baseRisk),
                computerUseMode: computerUseActive,
                onThinking: OnThinkingChunk);

            ScheduleThrottledMarkdownFlush(immediate: true);
        }
        catch (TimeoutException ex)
        {
            hadRunError = true;
            _latestAiAnswer = string.IsNullOrEmpty(_latestAiAnswer)
                ? $"请求超时：{ex.Message}"
                : _latestAiAnswer + $"\n\n（连接超时：{ex.Message}）";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            wasCancelled = true;
            if (string.IsNullOrEmpty(_latestAiAnswer))
                _latestAiAnswer = "已停止当前任务。";
        }
        catch (Exception ex)
        {
            hadRunError = true;
            _latestAiAnswer = $"请求失败：{ex.Message}";
        }
        finally
        {
            if (computerUseActive)
                _ = _openSky.SetComputerUseFrameAsync(false);

            // Isolate state reset strictly to the currently active run so an older canceled run never clobbers a new run
            if (ReferenceEquals(_aiStreamCts, cts))
            {
                _aiIsStreaming = false;
                _hwAlerts.EscapeMonitorActive = false;
                _pendingApprovalTcs = null;
                _pendingApprovalReq = null;

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(_aiStreamCts, cts)) return;
                    StopAiThinkingDotsAnimation();

                    if (computerUseActive && !hadRunError && !wasCancelled && _state == IslandState.AiAgent)
                    {
                        string summary = string.IsNullOrWhiteSpace(_latestAiAnswer)
                            ? "已完成桌面操作"
                            : OpenSkyDesktopAgent.FormatConciseStatus(_latestAiAnswer, 24);
                        EnterAiAgentCapsule("点击查看", summary, completed: true, autoDismissSec: 3.0);
                        return;
                    }

                    if (_state == IslandState.AiAgent || (_state == IslandState.L3 && _currentPanelKey == "AI"))
                    {
                        OpenPanel("AI", forceReload: true);
                        if (!string.IsNullOrEmpty(_latestAiAnswer) && (_ai.History.Count == 0 || _ai.History[^1].Role == "user"))
                        {
                            if (_aiChatStack != null)
                            {
                                _aiChatStack.Children.Add(CreateAiAssistantTurn(new AiChatMessage("assistant", _latestAiAnswer), isLatest: true));
                                _aiChatScroll?.ScrollToEnd();
                            }
                        }
                    }
                });
            }
        }
    }

    private static void AnimateAiItemEntrance(UIElement el)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var slide = new TranslateTransform(0, 7);
        el.RenderTransform = slide;
        el.Opacity = 0;
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(7.0, 0.0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
    }

    private Border CreateAiUserBubble(string text, bool hasImage, System.Windows.Media.Imaging.BitmapImage? thumb = null, bool animate = false)
    {
        var st = new StackPanel();
        if (thumb != null)
        {
            var imgBorder = new Border
            {
                Height = 66,
                CornerRadius = new CornerRadius(10),
                BorderBrush = BrushCardBorder,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Margin = new Thickness(0, 0, 0, 6),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            imgBorder.Child = new Image { Source = thumb, Stretch = Stretch.Uniform };
            st.Children.Add(imgBorder);
        }
        else if (hasImage)
        {
            st.Children.Add(new TextBlock { Text = "已附屏幕截图", Foreground = BrushAccentText, FontSize = 10.8, Margin = new Thickness(0, 0, 0, 3) });
        }

        st.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = BrushTextPrimary,
            FontSize = 13,
            LineHeight = 19.8,
            TextWrapping = TextWrapping.Wrap
        });

        var bubble = new Border
        {
            Background = BrushAiUserBg,
            BorderBrush = BrushAiUserBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16, 16, 5, 16),
            Padding = new Thickness(12.5, 8, 12.5, 8),
            Margin = new Thickness(58, 2, 2, 11),
            MaxWidth = 342,
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = st
        };
        if (animate) AnimateAiItemEntrance(bubble);
        return bubble;
    }

    private static Border CreateAiSparkEmblem(bool computerUse, double size = 18)
    {
        var orbBrush = Freeze(new RadialGradientBrush
        {
            GradientOrigin = new Point(0.32, 0.28),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.72,
            RadiusY = 0.72,
            GradientStops = computerUse
                ? new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb(170, 255, 198, 92), 0.0),
                    new GradientStop(Color.FromArgb(90, 255, 159, 10), 0.58),
                    new GradientStop(Color.FromArgb(30, 255, 110, 10), 1.0)
                }
                : new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb(190, 125, 211, 252), 0.0),
                    new GradientStop(Color.FromArgb(120, 59, 130, 246), 0.52),
                    new GradientStop(Color.FromArgb(55, 168, 85, 247), 1.0)
                }
        });

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size * 0.5),
            Background = orbBrush,
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(60, 255, 255, 255))),
            BorderThickness = new Thickness(0.75),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new Path
            {
                Data = Geometry.Parse("M7,0 C7.5,4.2 9.8,6.5 14,7 C9.8,7.5 7.5,9.8 7,14 C6.5,9.8 4.2,7.5 0,7 C4.2,6.5 6.5,4.2 7,0 Z"),
                Width = size * 0.52,
                Height = size * 0.52,
                Stretch = Stretch.Uniform,
                Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    /// <summary>
    /// Editorial Apple-style assistant turn: sleek compact top identity row (prismatic orb + caption + inline thinking pill)
    /// above full-width breathing typography, recessed obsidian fenced code blocks, and quiet Copy / Retry controls.
    /// </summary>
    private StackPanel CreateAiAssistantTurn(AiChatMessage msg, bool isLive = false, bool isLatest = false, bool animate = false)
    {
        bool cuOn = _config.Current.ComputerUseMode && _config.Current.DesktopControlEnabled;
        var st = new StackPanel { Margin = new Thickness(4, 2, 6, 14) };

        // Sleek compact top identity header so long replies use the full clean reading width (zero dead 29px left gutter)
        var headRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 5)
        };
        var orb = CreateAiSparkEmblem(cuOn, 16);
        orb.VerticalAlignment = VerticalAlignment.Center;
        orb.Margin = new Thickness(0, 0, 6.5, 0);
        headRow.Children.Add(orb);
        headRow.Children.Add(new TextBlock
        {
            Text = cuOn ? "OpenSky" : "AI",
            Foreground = BrushTextSecondary,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (isLive)
        {
            // Refined Apple live thinking indicator pill inline beside orb (animated only while awaiting tokens)
            var thinkRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _aiThinkingDots = new Ellipse[3];
            var dotColor = GetThinkingEffortAccentBrush(_config.Current.AiThinkingEffort);
            for (int i = 0; i < 3; i++)
            {
                var d = new Ellipse
                {
                    Width = 4,
                    Height = 4,
                    Fill = dotColor,
                    Opacity = i == 0 ? 1.0 : (i == 1 ? 0.52 : 0.24),
                    Margin = new Thickness(0, 0, 3, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                _aiThinkingDots[i] = d;
                thinkRow.Children.Add(d);
            }
            _aiLiveThinkingText = new TextBlock
            {
                Text = $"{IslandConfig.GetThinkingEffortLabel(_config.Current.AiThinkingEffort)}中…",
                Foreground = BrushTextSecondary,
                FontSize = 11,
                Margin = new Thickness(3, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 280,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            thinkRow.Children.Add(_aiLiveThinkingText);

            _aiLiveThinkingPill = new Border
            {
                Background = QuietChipBgBrush,
                BorderBrush = BrushCardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2.5, 9, 2.5),
                Margin = new Thickness(8, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = string.IsNullOrEmpty(msg.Text) ? Visibility.Visible : Visibility.Collapsed,
                Child = thinkRow
            };
            headRow.Children.Add(_aiLiveThinkingPill);
            if (_aiLiveThinkingPill.Visibility == Visibility.Visible)
                StartAiThinkingDotsAnimation();
        }
        st.Children.Add(headRow);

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
                    Background = Freeze(new SolidColorBrush(Color.FromArgb(14, 255, 255, 255))),
                    BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(22, 255, 255, 255))),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(8, 2.5, 8, 2.5),
                    Margin = new Thickness(0, 0, 0, 3.5),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = $"✓ {s}", Foreground = BrushAccentText, FontSize = 10.8, TextTrimming = TextTrimming.CharacterEllipsis }
                });
            }
            if (msg.ToolSteps.Count > 4)
                stepsWrap.Children.Add(new TextBlock { Text = $"…共执行 {msg.ToolSteps.Count} 步工具调用", Foreground = BrushTextSecondary, FontSize = 10.5 });
            st.Children.Add(stepsWrap);
        }

        var mdHost = new StackPanel();
        if (isLive)
        {
            _aiLiveMarkdownHost = mdHost;
            _aiLivePlainBlock = null;
            if (!string.IsNullOrEmpty(msg.Text))
                UpdateLiveMarkdownHost(msg.Text);
        }
        else
        {
            RenderMarkdownBlocks(mdHost, msg.Text);
        }
        st.Children.Add(mdHost);

        if (!isLive && !string.IsNullOrEmpty(msg.Text))
        {
            string capturedText = msg.Text;
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-4, 5, 0, 0) };

            var copyBtn = CreateQuietAiActionChip("\uE8C8", "复制");
            copyBtn.Click += (_, _) =>
            {
                try { Clipboard.SetText(capturedText); ShowPanelInlineToast("已复制回复"); } catch { }
            };
            actions.Children.Add(copyBtn);

            if (isLatest)
            {
                string? lastUserText = _ai.History.LastOrDefault(m => m.Role == "user")?.Text;
                if (!string.IsNullOrWhiteSpace(lastUserText))
                {
                    string retryPrompt = lastUserText;
                    var retryBtn = CreateQuietAiActionChip("\uE72C", "重试");
                    retryBtn.Margin = new Thickness(4, 0, 0, 0);
                    retryBtn.Click += (_, _) => _ = RunAiStreamAsync(retryPrompt, null);
                    actions.Children.Add(retryBtn);
                }
            }
            st.Children.Add(actions);
        }

        if (animate) AnimateAiItemEntrance(st);
        return st;
    }

    private static Button CreateQuietAiActionChip(string glyph, string label)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFontFamily, FontSize = 10.5, Foreground = BrushTextSecondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        sp.Children.Add(new TextBlock { Text = label, FontSize = 10.5, Foreground = BrushTextSecondary, VerticalAlignment = VerticalAlignment.Center });
        return new Button
        {
            Content = sp,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Focusable = false,
            MinHeight = 22,
            Padding = new Thickness(6, 2, 6, 2)
        };
    }

    private void UpdateLiveMarkdownHost(string raw)
    {
        if (_aiLiveMarkdownHost == null) return;
        // Fast path during streaming: reuse single TextBlock while there are no fenced code blocks
        if (!raw.Contains("```", StringComparison.Ordinal))
        {
            if (_aiLivePlainBlock == null || _aiLiveMarkdownHost.Children.Count != 1)
            {
                _aiLiveMarkdownHost.Children.Clear();
                _aiLivePlainBlock = CreateProseTextBlock();
                _aiLiveMarkdownHost.Children.Add(_aiLivePlainBlock);
            }
            SetFormattedMarkdown(_aiLivePlainBlock, raw);
            return;
        }

        _aiLivePlainBlock = null;
        RenderMarkdownBlocks(_aiLiveMarkdownHost, raw);
    }

    private static TextBlock CreateProseTextBlock() => new()
    {
        Foreground = BrushTextPrimary,
        FontSize = 13,
        LineHeight = 21.0,
        TextWrapping = TextWrapping.Wrap
    };

    /// <summary>
    /// Renders full Markdown including recessed obsidian fenced code blocks (with language header & 1-click Copy)
    /// plus clean headings, lists, bold, italic, and inline code chips.
    /// </summary>
    private void RenderMarkdownBlocks(StackPanel host, string raw)
    {
        host.Children.Clear();
        if (string.IsNullOrEmpty(raw)) return;

        string normalized = raw.Replace("\r\n", "\n");
        string[] lines = normalized.Split('\n');
        var proseBuf = new List<string>();
        bool inCode = false;
        string codeLang = "";
        var codeBuf = new List<string>();

        void FlushProse()
        {
            if (proseBuf.Count == 0) return;
            string prose = string.Join("\n", proseBuf).Trim('\n');
            proseBuf.Clear();
            if (string.IsNullOrWhiteSpace(prose)) return;
            var tb = CreateProseTextBlock();
            tb.Margin = new Thickness(0, 0, 0, 4);
            SetFormattedMarkdown(tb, prose);
            host.Children.Add(tb);
        }

        void FlushCode()
        {
            string code = string.Join("\n", codeBuf);
            codeBuf.Clear();
            string lang = string.IsNullOrWhiteSpace(codeLang) ? "CODE" : codeLang.Trim().ToUpperInvariant();
            codeLang = "";

            var codeStack = new StackPanel();
            var headerGrid = new Grid { Margin = new Thickness(9, 4.5, 6, 4.5) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.Children.Add(new TextBlock
            {
                Text = lang,
                Foreground = BrushTextSecondary,
                FontSize = 9.8,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            string capturedCode = code;
            var copyCodeBtn = new Button
            {
                Content = "复制",
                FontSize = 10,
                Foreground = BrushTextSecondary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                MinHeight = 20,
                Padding = new Thickness(6, 1, 6, 1)
            };
            copyCodeBtn.Click += (_, _) =>
            {
                try { Clipboard.SetText(capturedCode); ShowPanelInlineToast("已复制代码"); } catch { }
            };
            Grid.SetColumn(copyCodeBtn, 1);
            headerGrid.Children.Add(copyCodeBtn);

            var headerBar = new Border
            {
                Background = BrushAiCodeHeaderBg,
                BorderBrush = HairlineDividerBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = headerGrid
            };
            codeStack.Children.Add(headerBar);

            var codeViewer = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(10, 7, 10, 8),
                Content = new TextBlock
                {
                    Text = code,
                    FontFamily = MonoFontFamily,
                    FontSize = 11.5,
                    LineHeight = 17.5,
                    Foreground = Freeze(new SolidColorBrush(Color.FromRgb(226, 232, 240))),
                    TextWrapping = TextWrapping.NoWrap
                }
            };
            codeStack.Children.Add(codeViewer);

            host.Children.Add(new Border
            {
                Background = BrushAiCodeCardBg,
                BorderBrush = CurrentCardBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                Margin = new Thickness(0, 4, 0, 7),
                Child = codeStack
            });
        }

        foreach (string line in lines)
        {
            string trimStart = line.TrimStart();
            if (trimStart.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCode)
                {
                    FlushProse();
                    inCode = true;
                    codeLang = trimStart[3..].Trim();
                }
                else
                {
                    inCode = false;
                    FlushCode();
                }
                continue;
            }

            if (inCode) codeBuf.Add(line);
            else proseBuf.Add(line);
        }

        if (inCode) FlushCode();
        FlushProse();
    }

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
            if (li > 0) tb.Inlines.Add(new LineBreak());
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
                    var r = new Run(line[idx..]);
                    if (isHeading) { r.FontWeight = FontWeights.SemiBold; r.Foreground = Brushes.White; }
                    tb.Inlines.Add(r);
                    break;
                }

                if (nextSpecial > idx)
                {
                    var pre = new Run(line[idx..nextSpecial]);
                    if (isHeading) { pre.FontWeight = FontWeights.SemiBold; pre.Foreground = Brushes.White; }
                    tb.Inlines.Add(pre);
                }

                if (isBold)
                {
                    int boldEnd = line.IndexOf("**", nextSpecial + 2, StringComparison.Ordinal);
                    if (boldEnd > nextSpecial + 2)
                    {
                        tb.Inlines.Add(new Run(line[(nextSpecial + 2)..boldEnd])
                        {
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Brushes.White
                        });
                        idx = boldEnd + 2;
                        continue;
                    }
                    tb.Inlines.Add(new Run("**"));
                    idx = nextSpecial + 2;
                }
                else
                {
                    int codeEnd = line.IndexOf('`', nextSpecial + 1);
                    if (codeEnd > nextSpecial + 1)
                    {
                        tb.Inlines.Add(new Run(" " + line[(nextSpecial + 1)..codeEnd] + " ")
                        {
                            FontFamily = MonoFontFamily,
                            FontSize = 11.8,
                            Foreground = BrushCodeInlineFg,
                            Background = BrushCodeInlineBg
                        });
                        idx = codeEnd + 1;
                        continue;
                    }
                    tb.Inlines.Add(new Run("`"));
                    idx = nextSpecial + 1;
                }
            }
        }
    }

    private static SolidColorBrush GetThinkingEffortAccentBrush(AiThinkingEffort effort) => effort switch
    {
        AiThinkingEffort.Low => BrushTextSecondary,
        AiThinkingEffort.Medium => BrushAccentText,
        AiThinkingEffort.High => Freeze(new SolidColorBrush(Color.FromRgb(147, 197, 253))),
        AiThinkingEffort.XHigh => BrushAiViolet,
        _ => BrushTextSecondary
    };

    private static SolidColorBrush GetThinkingEffortPillBg(AiThinkingEffort effort) => effort switch
    {
        AiThinkingEffort.Low => QuietChipBgBrush,
        AiThinkingEffort.Medium => Freeze(new SolidColorBrush(Color.FromArgb(30, 10, 132, 255))),
        AiThinkingEffort.High => ActiveChipBgBrush,
        AiThinkingEffort.XHigh => BrushAiVioletBg,
        _ => QuietChipBgBrush
    };

    private static SolidColorBrush GetThinkingEffortPillBorder(AiThinkingEffort effort) => effort switch
    {
        AiThinkingEffort.Low => BrushCardBorder,
        AiThinkingEffort.Medium => Freeze(new SolidColorBrush(Color.FromArgb(62, 10, 132, 255))),
        AiThinkingEffort.High => Freeze(new SolidColorBrush(Color.FromArgb(95, 64, 156, 255))),
        AiThinkingEffort.XHigh => BrushAiVioletBorder,
        _ => BrushCardBorder
    };

    private static string GetThinkingEffortGlyph(AiThinkingEffort effort) => effort switch
    {
        AiThinkingEffort.Low => "\uE945",   // Lightning (Fast)
        AiThinkingEffort.Medium => "\uE9D9", // Balanced Spark
        AiThinkingEffort.High => "\uE734",   // Deep Star
        AiThinkingEffort.XHigh => "\uE735",  // Filled Peak Star
        _ => "\uE945"
    };

    private static SolidColorBrush GetProviderDotBrush(AiProviderMode provider) => provider switch
    {
        AiProviderMode.AntigravityCli => BrushWeChat,
        AiProviderMode.ChatGptCodex => BrushAccentText,
        AiProviderMode.ClaudeCli or AiProviderMode.ClaudeApi => BrushAiViolet,
        AiProviderMode.GeminiApi => Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248))),
        _ => BrushAmber
    };

    private void RefreshAiComposerSelectors()
    {
        var cfg = _config.Current;
        if (_aiEffortBtn != null)
        {
            var eff = cfg.AiThinkingEffort;
            var fg = GetThinkingEffortAccentBrush(eff);
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = GetThinkingEffortGlyph(eff),
                FontFamily = IconFontFamily,
                FontSize = 10.5,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 3.5, 0)
            });
            sp.Children.Add(new TextBlock
            {
                Text = IslandConfig.GetThinkingEffortShortLabel(eff),
                FontSize = 10.8,
                FontWeight = eff == AiThinkingEffort.Low ? FontWeights.Medium : FontWeights.SemiBold,
                Foreground = eff == AiThinkingEffort.Low ? BrushTextSecondary : BrushTextPrimary,
                VerticalAlignment = VerticalAlignment.Center
            });
            _aiEffortBtn.Content = sp;
            _aiEffortBtn.Background = GetThinkingEffortPillBg(eff);
            _aiEffortBtn.BorderBrush = GetThinkingEffortPillBorder(eff);
            _aiEffortBtn.ToolTip = $"思考强度：{IslandConfig.GetThinkingEffortLabel(eff)}（点击切换）";
        }

        if (_aiModelBtn != null)
        {
            var sp = new Grid { VerticalAlignment = VerticalAlignment.Center };
            sp.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            sp.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            sp.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            sp.Children.Add(new Ellipse
            {
                Width = 5.5,
                Height = 5.5,
                Fill = GetProviderDotBrush(cfg.AiProvider),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            });

            var nameTxt = new TextBlock
            {
                Text = cfg.GetCompactModelLabel(),
                FontSize = 10.8,
                FontWeight = FontWeights.Medium,
                Foreground = BrushTextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 132
            };
            Grid.SetColumn(nameTxt, 1);
            sp.Children.Add(nameTxt);

            var chev = new TextBlock
            {
                Text = "\uE70D",
                FontFamily = IconFontFamily,
                FontSize = 8,
                Foreground = BrushTextSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 1, 0, 0)
            };
            Grid.SetColumn(chev, 2);
            sp.Children.Add(chev);

            _aiModelBtn.Content = sp;
            _aiModelBtn.ToolTip = $"当前模型：{cfg.GetActiveModelLabel()} · 点击快速切换";
        }
    }

    private bool DismissAiPopoverIfOpen()
    {
        if (string.IsNullOrEmpty(_activeAiPopoverKind) || _aiPopoverLayer == null)
            return false;

        _activeAiPopoverKind = "";
        _aiPopoverLayer.Visibility = Visibility.Collapsed;
        _aiPopoverLayer.Children.Clear();
        return true;
    }

    private bool IsPointInsideElement(Point stagePt, FrameworkElement? el)
    {
        if (el == null || _aiStageGrid == null || el.ActualWidth <= 0 || el.ActualHeight <= 0)
            return false;
        try
        {
            Point origin = el.TranslatePoint(new Point(0, 0), _aiStageGrid);
            return stagePt.X >= origin.X && stagePt.X <= origin.X + el.ActualWidth &&
                   stagePt.Y >= origin.Y && stagePt.Y <= origin.Y + el.ActualHeight;
        }
        catch { return false; }
    }

    private void ToggleAiPopover(string kind, bool animate = true)
    {
        if (_aiPopoverLayer == null || _aiStageGrid == null) return;
        if (animate && string.Equals(_activeAiPopoverKind, kind, StringComparison.Ordinal))
        {
            DismissAiPopoverIfOpen();
            return;
        }

        _activeAiPopoverKind = kind;
        _aiPopoverLayer.Children.Clear();

        // Click-outside dim scrim that still lets users 1-click switch directly between Effort <-> Model pills!
        var scrim = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(62, 0, 0, 0))),
            CornerRadius = new CornerRadius(14)
        };
        scrim.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            Point pt = e.GetPosition(_aiStageGrid);
            if (kind != "effort" && IsPointInsideElement(pt, _aiEffortBtn))
            {
                ToggleAiPopover("effort");
                return;
            }
            if (kind != "model" && IsPointInsideElement(pt, _aiModelBtn))
            {
                TriggerBackgroundModelDiscovery();
                ToggleAiPopover("model");
                return;
            }
            DismissAiPopoverIfOpen();
        };
        _aiPopoverLayer.Children.Add(scrim);

        // Dynamic anchor clearance above the ENTIRE bottom composer dock (prevents overlap even at 3 lines or with attached screenshot!)
        double stageW = _aiStageGrid.ActualWidth > 120 ? _aiStageGrid.ActualWidth : 432.0;
        double stageH = _aiStageGrid.ActualHeight > 120 ? _aiStageGrid.ActualHeight : 352.0;
        double dockH = _aiBottomDock != null && _aiBottomDock.ActualHeight > 30 ? _aiBottomDock.ActualHeight : 76.0;
        double bottomClearance = Math.Clamp(dockH + 6.0, 62.0, 154.0);
        double maxScrollH = Math.Clamp(stageH - bottomClearance - 54.0, 124.0, 212.0);

        Border card = kind == "effort"
            ? BuildThinkingEffortPopoverCard()
            : BuildModelPickerPopoverCard(maxScrollH);

        // Align popover cleanly to the triggering bottom-right pill without clipping stage bounds
        double cardW = double.IsNaN(card.Width) ? 256.0 : card.Width;
        double rightMargin = 2.0;
        FrameworkElement? anchorEl = kind == "effort" ? _aiEffortBtn : _aiModelBtn;
        if (anchorEl != null && anchorEl.ActualWidth > 0)
        {
            try
            {
                Point rightEdge = anchorEl.TranslatePoint(new Point(anchorEl.ActualWidth, 0), _aiStageGrid);
                double desiredRight = stageW - rightEdge.X;
                // Keep card comfortably inside [2, stageW - cardW - 2]
                rightMargin = Math.Clamp(desiredRight - 14.0, 2.0, Math.Max(2.0, stageW - cardW - 2.0));
            }
            catch { rightMargin = kind == "effort" ? 96.0 : 2.0; }
        }
        else
        {
            rightMargin = kind == "effort" ? 96.0 : 2.0;
        }

        card.HorizontalAlignment = HorizontalAlignment.Right;
        card.VerticalAlignment = VerticalAlignment.Bottom;
        card.Margin = new Thickness(0, 0, rightMargin, bottomClearance);
        card.RenderTransformOrigin = new Point(0.84, 1.0);

        var scale = new ScaleTransform(1, 1);
        var slide = new TranslateTransform(0, 0);
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(slide);
        card.RenderTransform = tg;

        _aiPopoverLayer.Children.Add(card);
        _aiPopoverLayer.Visibility = Visibility.Visible;

        if (animate && SystemParameters.ClientAreaAnimation)
        {
            var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
            scrim.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(155)) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(7.0, 0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        }
    }

    private void TriggerBackgroundModelDiscovery()
    {
        long now = Environment.TickCount64;
        int gen = _panelGeneration;
        void RefreshOpenModelPicker()
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (gen == _panelGeneration && _state == IslandState.L3 && _currentPanelKey == "AI" && _activeAiPopoverKind == "model")
                    ToggleAiPopover("model", animate: false);
            });
        }

        if (_cachedAgyStatus == null || now - _agyStatusTicks > 60_000)
        {
            _ = Task.Run(() => AntigravityCliClient.CheckStatusAsync()).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                _cachedAgyStatus = t.Result;
                _agyStatusTicks = Environment.TickCount64;
                RefreshOpenModelPicker();
            }, TaskScheduler.Default);
        }

        if (_cachedCodexStatus == null || now - _codexStatusTicks > 60_000)
        {
            _ = Task.Run(() => CodexAppServerClient.CheckStatusAsync()).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                _cachedCodexStatus = t.Result;
                _codexStatusTicks = Environment.TickCount64;
                RefreshOpenModelPicker();
            }, TaskScheduler.Default);
        }

        if (_cachedOllamaModels == null || now - _ollamaModelsTicks > 60_000)
        {
            string ollamaUrl = _config.Current.OllamaBaseUrl;
            _ = Task.Run(() => AiAssistantService.FetchOllamaModelsAsync(ollamaUrl)).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled) return;
                _cachedOllamaModels = t.Result;
                _ollamaModelsTicks = Environment.TickCount64;
                if (t.Result.Count > 0) RefreshOpenModelPicker();
            }, TaskScheduler.Default);
        }
    }

    private static Border WrapApplePopoverFrame(UIElement child, double width, Thickness padding)
    {
        var inner = new Border
        {
            Background = BrushAiPopoverBg,
            BorderBrush = BrushAiPopoverBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = padding,
            Child = child
        };
        return new Border
        {
            Width = width,
            Background = Brushes.Transparent,
            BorderBrush = BrushAiPopoverHalo,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(15.5),
            Child = inner
        };
    }

    private Border BuildThinkingEffortPopoverCard()
    {
        var cfg = _config.Current;
        bool distinctXHigh = cfg.SupportsDistinctXHighEffort();
        var st = new StackPanel();
        st.Children.Add(new TextBlock
        {
            Text = "思考强度",
            Foreground = BrushTextPrimary,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(8, 2, 8, 1.5)
        });
        st.Children.Add(new TextBlock
        {
            Text = "按需平衡速度与深度推理",
            Foreground = BrushTextSecondary,
            FontSize = 10.2,
            Margin = new Thickness(8, 0, 8, 6)
        });

        (AiThinkingEffort Level, string Title, string Desc)[] tiers =
        {
            (AiThinkingEffort.Low, "低 · 快速", "极速响应，适合日常轻问答"),
            (AiThinkingEffort.Medium, "中 · 均衡", "兼顾流畅速度与逻辑质量"),
            (AiThinkingEffort.High, "高 · 深度", "适合复杂代码与多步推理"),
            (AiThinkingEffort.XHigh, "超高 · 极致", distinctXHigh ? "最高推理深度，适合攻克难题" : "当前模型自动回落至高深度")
        };

        var menuItemStyle = (Style)FindResource("PopoverMenuItemButtonStyle");
        foreach (var (level, title, desc) in tiers)
        {
            var captured = level;
            bool selected = cfg.AiThinkingEffort == level;

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconBadge = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(7),
                Background = GetThinkingEffortPillBg(level),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Child = new TextBlock
                {
                    Text = GetThinkingEffortGlyph(level),
                    FontFamily = IconFontFamily,
                    FontSize = 11.5,
                    Foreground = GetThinkingEffortAccentBrush(level),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            rowGrid.Children.Add(iconBadge);

            var txtStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            txtStack.Children.Add(new TextBlock
            {
                Text = title,
                Foreground = BrushTextPrimary,
                FontSize = 11.6,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium
            });
            txtStack.Children.Add(new TextBlock
            {
                Text = desc,
                Foreground = BrushTextSecondary,
                FontSize = 9.9,
                Margin = new Thickness(0, 0.5, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(txtStack, 1);
            rowGrid.Children.Add(txtStack);

            if (selected)
            {
                var check = new TextBlock
                {
                    Text = "\uE73E",
                    FontFamily = IconFontFamily,
                    FontSize = 11,
                    Foreground = BrushAccentText,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 2, 0)
                };
                Grid.SetColumn(check, 2);
                rowGrid.Children.Add(check);
            }

            var itemBtn = new Button
            {
                Style = menuItemStyle,
                Content = rowGrid,
                Background = selected ? ActiveChipBgBrush : Brushes.Transparent,
                BorderBrush = selected ? Freeze(new SolidColorBrush(Color.FromArgb(72, 10, 132, 255))) : Brushes.Transparent,
                Padding = new Thickness(7, 4.5, 7, 4.5),
                Margin = new Thickness(0, 0, 0, 2)
            };
            itemBtn.Click += (_, _) =>
            {
                cfg.AiThinkingEffort = captured;
                if (cfg.AiProvider == AiProviderMode.AntigravityCli)
                    cfg.AntigravityModel = AntigravityCliClient.ApplyThinkingEffort(cfg.AntigravityModel, captured);
                _config.Save();
                DismissAiPopoverIfOpen();
                RefreshAiComposerSelectors();
                ShowPanelInlineToast($"思考强度已切为：{IslandConfig.GetThinkingEffortLabel(captured)}");
            };
            st.Children.Add(itemBtn);
        }

        return WrapApplePopoverFrame(st, width: 236, padding: new Thickness(7, 7, 7, 5));
    }

    private Border BuildModelPickerPopoverCard(double maxScrollHeight)
    {
        var cfg = _config.Current;
        var menuItemStyle = (Style)FindResource("PopoverMenuItemButtonStyle");
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header
        var hdr = new Grid { Margin = new Thickness(8, 2, 4, 5) };
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hdr.Children.Add(new TextBlock
        {
            Text = "切换模型",
            Foreground = BrushTextPrimary,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var manageBtn = new Button
        {
            Style = menuItemStyle,
            Content = new TextBlock { Text = "管理接口 →", FontSize = 10.4, Foreground = BrushAccentText },
            Padding = new Thickness(6, 2, 6, 2)
        };
        manageBtn.Click += (_, _) =>
        {
            DismissAiPopoverIfOpen();
            _settingsSubTab = "ai";
            OpenPanel("设置");
        };
        Grid.SetColumn(manageBtn, 1);
        hdr.Children.Add(manageBtn);
        root.Children.Add(hdr);

        var listStack = new StackPanel { Margin = new Thickness(0, 0, 2, 0) };

        void AddGroupHeader(string title, SolidColorBrush dotColor)
        {
            var g = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 5.5, 6, 3) };
            g.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = dotColor, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
            g.Children.Add(new TextBlock { Text = title, Foreground = BrushTextSecondary, FontSize = 10.1, FontWeight = FontWeights.SemiBold });
            listStack.Children.Add(g);
        }

        void AddModelRow(string name, string badge, bool selected, Action onPick, bool needsConfig = false, string? settingsTabOnMissing = null)
        {
            var rGrid = new Grid();
            rGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            rGrid.Children.Add(new TextBlock
            {
                Text = name,
                Foreground = needsConfig ? BrushTextSecondary : BrushTextPrimary,
                FontSize = 11.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            if (!string.IsNullOrEmpty(badge))
            {
                var tag = new Border
                {
                    Background = needsConfig
                        ? Freeze(new SolidColorBrush(Color.FromArgb(26, 255, 159, 10)))
                        : Freeze(new SolidColorBrush(Color.FromArgb(16, 255, 255, 255))),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(5, 1.5, 5, 1.5),
                    Margin = new Thickness(6, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = badge, Foreground = needsConfig ? BrushAmber : BrushTextSecondary, FontSize = 9.4 }
                };
                Grid.SetColumn(tag, 1);
                rGrid.Children.Add(tag);
            }

            if (selected)
            {
                var chk = new TextBlock
                {
                    Text = "\uE73E",
                    FontFamily = IconFontFamily,
                    FontSize = 10.8,
                    Foreground = BrushAccentText,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 1, 0)
                };
                Grid.SetColumn(chk, 2);
                rGrid.Children.Add(chk);
            }

            var btn = new Button
            {
                Style = menuItemStyle,
                Content = rGrid,
                Background = selected ? ActiveChipBgBrush : Brushes.Transparent,
                BorderBrush = selected ? Freeze(new SolidColorBrush(Color.FromArgb(68, 10, 132, 255))) : Brushes.Transparent,
                Padding = new Thickness(8, 4.5, 8, 4.5),
                Margin = new Thickness(0, 0, 0, 2)
            };
            btn.Click += (_, _) =>
            {
                bool prevVision = _config.Current.IsActiveModelVisionCapable();
                onPick();
                _config.Save();
                DismissAiPopoverIfOpen();

                if (needsConfig && !string.IsNullOrEmpty(settingsTabOnMissing))
                {
                    _aiConnTab = settingsTabOnMissing;
                    _settingsSubTab = "ai";
                    OpenPanel("设置");
                    ShowPanelInlineToast($"已选中 {name}，请先填写 API 密钥");
                    return;
                }

                bool nextVision = _config.Current.IsActiveModelVisionCapable();
                if (!_aiIsStreaming && _config.Current.ComputerUseMode && _config.Current.DesktopControlEnabled && prevVision != nextVision)
                    LoadAiPanel();
                else
                    RefreshAiComposerSelectors();
                ShowPanelInlineToast($"已切换为 {_config.Current.GetActiveModelLabel()}");
            };
            listStack.Children.Add(btn);
        }

        // 1. Local Antigravity CLI (grouped cleanly by family; thinking effort controlled independently)
        AddGroupHeader("反重力 · 本地免 Key", BrushWeChat);
        string activeAgyFamily = AntigravityCliClient.ExtractBaseModelFamily(cfg.AntigravityModel);
        var seenFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (famId, label, badge, _) in AntigravityCliClient.CuratedModelFamilies)
        {
            seenFamilies.Add(famId);
            string capturedFam = famId;
            bool sel = cfg.AiProvider == AiProviderMode.AntigravityCli &&
                       string.Equals(activeAgyFamily, capturedFam, StringComparison.OrdinalIgnoreCase);
            AddModelRow(label, badge, sel, () =>
            {
                cfg.AiProvider = AiProviderMode.AntigravityCli;
                cfg.AntigravityModel = AntigravityCliClient.ApplyThinkingEffort(capturedFam, cfg.AiThinkingEffort);
            });
        }
        if (_cachedAgyStatus != null)
        {
            foreach (var extra in _cachedAgyStatus.Models)
            {
                string fam = AntigravityCliClient.ExtractBaseModelFamily(extra.Id);
                if (!seenFamilies.Add(fam)) continue;
                string capturedFam = fam;
                bool sel = cfg.AiProvider == AiProviderMode.AntigravityCli &&
                           string.Equals(activeAgyFamily, capturedFam, StringComparison.OrdinalIgnoreCase);
                AddModelRow(AntigravityCliClient.FormatFamilyDisplayName(fam), "本地", sel, () =>
                {
                    cfg.AiProvider = AiProviderMode.AntigravityCli;
                    cfg.AntigravityModel = AntigravityCliClient.ApplyThinkingEffort(capturedFam, cfg.AiThinkingEffort);
                });
            }
        }

        // 2. ChatGPT Codex
        AddGroupHeader("ChatGPT · Codex", BrushAccentText);
        var codexList = (_cachedCodexStatus?.Models ?? Array.Empty<string>()).Take(4).ToList();
        if (codexList.Count == 0)
            codexList.Add(string.IsNullOrWhiteSpace(cfg.CodexModel) ? "gpt-5.4" : cfg.CodexModel);
        else if (!string.IsNullOrWhiteSpace(cfg.CodexModel) && !codexList.Contains(cfg.CodexModel, StringComparer.OrdinalIgnoreCase))
            codexList.Insert(0, cfg.CodexModel);
        foreach (string cm in codexList)
        {
            string captured = cm;
            bool sel = cfg.AiProvider == AiProviderMode.ChatGptCodex &&
                       (string.Equals(cfg.CodexModel, captured, StringComparison.OrdinalIgnoreCase) ||
                        (string.IsNullOrWhiteSpace(cfg.CodexModel) && captured == codexList[0]));
            AddModelRow(captured, "订阅", sel, () =>
            {
                cfg.AiProvider = AiProviderMode.ChatGptCodex;
                cfg.CodexModel = captured;
            });
        }

        // 3. Claude (CLI & API — transparently shows proxied model name when ~/.claude/settings.json redirects)
        var claudeLocal = ClaudeCodeCliClient.InspectLocalSettings();
        AddGroupHeader(claudeLocal.IsThirdPartyProxy ? $"Claude CLI ({claudeLocal.BaseHost})" : "Claude", BrushAiViolet);
        foreach (var (alias, defaultLabel) in new[] { ("sonnet", "Claude Sonnet"), ("opus", "Claude Opus"), ("haiku", "Claude Haiku") })
        {
            string a = alias;
            string display = claudeLocal.IsThirdPartyProxy
                ? $"{claudeLocal.ResolveEffectiveModel(a)} ({a})"
                : defaultLabel;
            bool sel = cfg.AiProvider == AiProviderMode.ClaudeCli &&
                       string.Equals(cfg.ClaudeCliModel, a, StringComparison.OrdinalIgnoreCase);
            AddModelRow(display, "CLI", sel, () =>
            {
                cfg.AiProvider = AiProviderMode.ClaudeCli;
                cfg.ClaudeCliModel = a;
            });
        }
        bool hasClaudeKey = !string.IsNullOrWhiteSpace(cfg.GetAnthropicApiKey());
        if (hasClaudeKey || cfg.AiProvider == AiProviderMode.ClaudeApi)
        {
            string m = string.IsNullOrWhiteSpace(cfg.AnthropicModel) ? "claude-sonnet-4-5" : cfg.AnthropicModel;
            AddModelRow(m, hasClaudeKey ? "API" : "需密钥", cfg.AiProvider == AiProviderMode.ClaudeApi,
                () => cfg.AiProvider = AiProviderMode.ClaudeApi, needsConfig: !hasClaudeKey, settingsTabOnMissing: "claude");
        }

        // 4. Gemini API
        bool hasGeminiKey = !string.IsNullOrWhiteSpace(cfg.GetGeminiApiKey());
        AddGroupHeader("Gemini API", Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248))));
        var geminiModels = new List<string> { "gemini-2.5-flash", "gemini-2.5-pro" };
        if (!string.IsNullOrWhiteSpace(cfg.GeminiModel) && !geminiModels.Contains(cfg.GeminiModel, StringComparer.OrdinalIgnoreCase))
            geminiModels.Insert(0, cfg.GeminiModel);
        foreach (string gm in geminiModels)
        {
            string m = gm;
            bool sel = cfg.AiProvider == AiProviderMode.GeminiApi &&
                       string.Equals(cfg.GeminiModel, m, StringComparison.OrdinalIgnoreCase);
            AddModelRow(m, hasGeminiKey ? "看屏" : "需密钥", sel, () =>
            {
                cfg.AiProvider = AiProviderMode.GeminiApi;
                cfg.GeminiModel = m;
            }, needsConfig: !hasGeminiKey, settingsTabOnMissing: "gemini");
        }

        // 5. Local Ollama & Custom OpenAI
        AddGroupHeader("本地 Ollama / 自定义", BrushAmber);
        var ollamaSet = new List<string>();
        if (_cachedOllamaModels != null)
            ollamaSet.AddRange(_cachedOllamaModels.Take(4));
        if (!string.IsNullOrWhiteSpace(cfg.OllamaModel) && !ollamaSet.Contains(cfg.OllamaModel, StringComparer.OrdinalIgnoreCase))
            ollamaSet.Insert(0, cfg.OllamaModel);
        else if (ollamaSet.Count == 0 && cfg.AiProvider == AiProviderMode.LocalOllama)
            ollamaSet.Add("qwen2.5vl");
        foreach (string om in ollamaSet)
        {
            string capturedOm = om;
            bool sel = cfg.AiProvider == AiProviderMode.LocalOllama &&
                       string.Equals(cfg.OllamaModel, capturedOm, StringComparison.OrdinalIgnoreCase);
            AddModelRow(capturedOm, "Ollama", sel, () =>
            {
                cfg.AiProvider = AiProviderMode.LocalOllama;
                cfg.OllamaModel = capturedOm;
            });
        }

        string customName = string.IsNullOrWhiteSpace(cfg.AiModel) ? "gpt-4o-mini" : cfg.AiModel;
        bool customIsLocal = (cfg.AiApiBaseUrl ?? "").Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                             (cfg.AiApiBaseUrl ?? "").Contains("localhost", StringComparison.OrdinalIgnoreCase);
        bool hasCustomKey = customIsLocal || !string.IsNullOrWhiteSpace(cfg.GetAiApiKey());
        AddModelRow(customName, hasCustomKey ? "自定义" : "需密钥", cfg.AiProvider == AiProviderMode.CustomOpenAi,
            () => cfg.AiProvider = AiProviderMode.CustomOpenAi, needsConfig: !hasCustomKey, settingsTabOnMissing: "local");

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = maxScrollHeight,
            Content = listStack
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        return WrapApplePopoverFrame(root, width: 272, padding: new Thickness(7, 7, 7, 7));
    }

    private Border CreateBentoStarterCard(string glyph, Color color, string title, string subtitle, Action onClick, Action? onRightClick = null)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var badge = CreateIosIconBadge(glyph, color, size: 26, glyphSize: 12.5);
        badge.Margin = new Thickness(0, 0, 8.5, 0);
        row.Children.Add(badge);

        var txtStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        txtStack.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = BrushTextPrimary,
            FontSize = 11.8,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        txtStack.Children.Add(new TextBlock
        {
            Text = subtitle,
            Foreground = BrushTextSecondary,
            FontSize = 10.1,
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(txtStack, 1);
        row.Children.Add(txtStack);

        var card = new Border
        {
            Background = CurrentCardSurfaceBrush,
            BorderBrush = CurrentCardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(3),
            Cursor = Cursors.Hand,
            Child = row
        };
        card.MouseEnter += (_, _) =>
        {
            card.Background = CurrentCardHoverBrush;
            card.BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)));
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = CurrentCardSurfaceBrush;
            card.BorderBrush = CurrentCardBorderBrush;
        };
        card.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        if (onRightClick != null)
            card.MouseRightButtonUp += (_, e) => { e.Handled = true; onRightClick(); };
        return card;
    }

    private void LoadAiPanel(string? streamingUserPrompt = null, System.Windows.Media.Imaging.BitmapImage? attachedThumb = null)
    {
        if (_aiAskBox != null && streamingUserPrompt == null)
            _aiDraftText = _aiAskBox.Text;

        StopAiThinkingDotsAnimation();
        _activeAiPopoverKind = "";
        FullHeightPanelHost.Children.Clear();
        _aiStageGrid = null;
        _aiBottomDock = null;
        _aiAskBox = null;
        _aiChatScroll = null;
        _aiChatStack = null;
        _aiLiveMarkdownHost = null;
        _aiLivePlainBlock = null;
        _aiLiveThinkingPill = null;
        _aiLiveThinkingText = null;
        _aiThinkingDots = null;
        _aiLiveStepsPanel = null;
        _aiApprovalHost = null;
        _aiSendOrStopBtn = null;
        _aiEffortBtn = null;
        _aiModelBtn = null;
        _aiPopoverLayer = null;

        // Outer overlay container so floating Apple popovers anchor seamlessly inside the Island
        var stageGrid = new Grid();
        _aiStageGrid = stageGrid;

        // 3-row editorial layout: Clean Mode Bar | Scrollable Conversation | Elevated Two-Tier Composer
        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ==================== ROW 0: Minimalist Mode Bar (Model & Effort live cleanly in Bottom-Right!) ====================
        bool visionCapable = _config.Current.IsActiveModelVisionCapable();
        bool cuOn = _config.Current.ComputerUseMode && _config.Current.DesktopControlEnabled;

        // Quietly pre-warm local backends while user is composing so Turn 1 has 0ms cold start
        if (_config.Current.AiProvider == AiProviderMode.AntigravityCli)
            AntigravityCliClient.PrewarmAsync(_config.Current.GetEffectiveAntigravityModelId());
        if (cuOn)
            UiaWorkerHost.PrewarmWorker();

        var headerStack = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
        var topRow = new Grid { Margin = new Thickness(1, 0, 1, 0) };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Sleek 2-way Apple Segmented Pill: neutral frosted well + restrained inner active pill (zero double-border clutter!)
        var modeWell = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromArgb(24, 120, 120, 128))),
            BorderBrush = BrushCardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(2.5),
            VerticalAlignment = VerticalAlignment.Center
        };
        var modeRow = new StackPanel { Orientation = Orientation.Horizontal };
        var chatModeBtn = new Button
        {
            Content = "对话",
            FontSize = 11.2,
            MinHeight = 23,
            Focusable = false,
            Padding = new Thickness(11, 1.5, 11, 1.5),
            Background = !cuOn ? BrushNavSelected : Brushes.Transparent,
            BorderBrush = !cuOn ? BrushSegmentActiveBorder : Brushes.Transparent,
            Foreground = !cuOn ? BrushTextPrimary : BrushTextSecondary,
            FontWeight = !cuOn ? FontWeights.SemiBold : FontWeights.Normal
        };
        chatModeBtn.Click += (_, _) => ToggleComputerUseMode(false);
        var cuModeBtn = new Button
        {
            Content = CreateIconLabel("\uE8B0", "操控电脑", 11.2, cuOn ? BrushAmber : BrushTextSecondary),
            MinHeight = 23,
            Focusable = false,
            Padding = new Thickness(9, 1.5, 10, 1.5),
            Background = cuOn ? BrushAmberBg : Brushes.Transparent,
            BorderBrush = cuOn ? Freeze(new SolidColorBrush(Color.FromArgb(88, 255, 159, 10))) : Brushes.Transparent
        };
        cuModeBtn.Click += (_, _) => ToggleComputerUseMode(true);
        modeRow.Children.Add(chatModeBtn);
        modeRow.Children.Add(cuModeBtn);
        modeWell.Child = modeRow;
        topRow.Children.Add(modeWell);

        var pillStyle = (Style)FindResource("ComposerPillButtonStyle");
        var topActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        if (_ai.History.Count > 0 || streamingUserPrompt != null)
        {
            var clearBtn = new Button
            {
                Style = pillStyle,
                Content = CreateIconLabel("\uE70F", "新对话", 10.6, BrushTextSecondary),
                Height = 25,
                MinHeight = 25,
                Padding = new Thickness(8.5, 0, 9, 0),
                Background = Brushes.Transparent,
                BorderBrush = BrushCardBorder,
                ToolTip = "清空当前上下文，开启新对话"
            };
            clearBtn.Click += (_, _) =>
            {
                CancelActiveAiRun();
                _ai.ClearHistory();
                _latestAiAnswer = "";
                _aiDraftText = "";
                LoadAiPanel();
            };
            topActions.Children.Add(clearBtn);
        }
        Grid.SetColumn(topActions, 2);
        topRow.Children.Add(topActions);
        headerStack.Children.Add(topRow);

        // Live active Computer Use bar inside L3 (when user clicks the top capsule to peek details while running)
        if (cuOn && _aiIsStreaming)
        {
            var runningBar = new Border
            {
                Background = BrushAmberBg,
                BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(95, 255, 159, 10))),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 5.5, 8, 5.5),
                Margin = new Thickness(0, 7, 0, 0)
            };
            var runRow = new Grid();
            runRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            runRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            string curStatus = string.IsNullOrWhiteSpace(_aiAgentCurrentStepText) ? "正在操控电脑…" : _aiAgentCurrentStepText;
            runRow.Children.Add(new TextBlock
            {
                Text = $"● 电脑操控中 · {curStatus}",
                Foreground = BrushAmber,
                FontSize = 11.2,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var tuckBtn = new Button
            {
                Style = pillStyle,
                Content = "收起到顶栏",
                Height = 22,
                MinHeight = 22,
                FontSize = 10.5,
                Padding = new Thickness(8, 0, 8, 0),
                Background = Freeze(new SolidColorBrush(Color.FromArgb(52, 255, 159, 10))),
                BorderBrush = BrushAmberBorder,
                Foreground = BrushTextPrimary
            };
            tuckBtn.Click += (_, _) => EnterAiAgentCapsule(AiAgentStepBadge.Text, _aiAgentCurrentStepText, completed: false);
            Grid.SetColumn(tuckBtn, 1);
            runRow.Children.Add(tuckBtn);
            runningBar.Child = runRow;
            headerStack.Children.Add(runningBar);
        }

        // Actionable warning strip ONLY when Computer Use is active with a text-only model (reclaims 34px when vision is ready!)
        if (cuOn && !visionCapable)
        {
            var cuBanner = new Border
            {
                Background = BrushAmberBg,
                BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(88, 255, 159, 10))),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 4, 8, 4),
                Margin = new Thickness(1, 6, 1, 0)
            };
            var cuGrid = new Grid();
            cuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            cuGrid.Children.Add(new Ellipse { Width = 5.5, Height = 5.5, Fill = BrushAmber, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) });
            var cuText = new TextBlock
            {
                Text = "当前模型为纯文本（仅支持开软件/搜索）",
                Foreground = BrushTextPrimary,
                FontSize = 10.6,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(cuText, 1);
            cuGrid.Children.Add(cuText);

            var swBtn = new Button
            {
                Content = "切反重力",
                FontSize = 10.2,
                MinHeight = 20,
                Focusable = false,
                Padding = new Thickness(7, 1, 7, 1),
                Margin = new Thickness(6, 0, 0, 0),
                Background = BrushAccentFill,
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0)
            };
            swBtn.Click += (_, _) =>
            {
                _config.Current.AiProvider = AiProviderMode.AntigravityCli;
                _config.Current.AntigravityModel = AntigravityCliClient.ApplyThinkingEffort(
                    string.IsNullOrWhiteSpace(_config.Current.AntigravityModel) ? AntigravityCliClient.DefaultModelId : _config.Current.AntigravityModel,
                    _config.Current.AiThinkingEffort);
                _config.Save();
                LoadAiPanel();
                ShowPanelInlineToast($"已切换为 {_config.Current.GetActiveModelLabel()}（视觉操控已就绪）");
            };
            Grid.SetColumn(swBtn, 2);
            cuGrid.Children.Add(swBtn);

            cuBanner.Child = cuGrid;
            headerStack.Children.Add(cuBanner);
        }

        // Whisper hairline divider separates top mode bar cleanly from scrolling messages
        headerStack.Children.Add(new Border
        {
            Height = 1,
            Background = HairlineDividerBrush,
            Margin = new Thickness(2, 7, 2, 0)
        });

        Grid.SetRow(headerStack, 0);
        rootGrid.Children.Add(headerStack);

        // ==================== ROW 1: Editorial Conversation Stage ====================
        _aiChatStack = new StackPanel { Margin = new Thickness(0, 4, 4, 8) };
        _aiChatScroll = new ScrollViewer
        {
            Margin = new Thickness(0, 2, 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
            Content = _aiChatStack
        };

        if (_ai.History.Count == 0 && streamingUserPrompt == null)
        {
            var welcome = new StackPanel { Margin = new Thickness(2, 10, 2, 2) };

            // Luminous Apple Intelligence-inspired Prismatic Emblem
            double haloSz = 42;
            double orbSz = 28;
            var orbHost = new Grid { Width = haloSz, Height = haloSz, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
            orbHost.Children.Add(new Ellipse
            {
                Width = haloSz,
                Height = haloSz,
                Fill = Freeze(new RadialGradientBrush
                {
                    GradientStops = cuOn
                        ? new GradientStopCollection
                        {
                            new GradientStop(Color.FromArgb(68, 255, 159, 10), 0.0),
                            new GradientStop(Color.FromArgb(18, 255, 159, 10), 0.58),
                            new GradientStop(Color.FromArgb(0, 255, 159, 10), 1.0)
                        }
                        : new GradientStopCollection
                        {
                            new GradientStop(Color.FromArgb(72, 56, 189, 248), 0.0),
                            new GradientStop(Color.FromArgb(34, 139, 92, 246), 0.52),
                            new GradientStop(Color.FromArgb(0, 10, 132, 255), 1.0)
                        }
                })
            });
            var innerOrb = CreateAiSparkEmblem(cuOn, orbSz);
            innerOrb.HorizontalAlignment = HorizontalAlignment.Center;
            innerOrb.VerticalAlignment = VerticalAlignment.Center;
            orbHost.Children.Add(innerOrb);
            welcome.Children.Add(orbHost);

            welcome.Children.Add(new TextBlock
            {
                Text = cuOn ? "让我来操控电脑" : "有什么可以帮你？",
                FontFamily = DisplayFontFamily,
                Foreground = BrushTextPrimary,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 3)
            });
            welcome.Children.Add(new TextBlock
            {
                Text = cuOn
                    ? (visionCapable ? "说出目标即可看屏点击输入 · 按 Esc 随时停止" : "可先打开软件/搜索网页，或在右下角切到反重力看屏")
                    : "文字、语音或截屏提问 · 右下角可随时调强度与换模型",
                Foreground = BrushTextSecondary,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(6, 0, 6, 11)
            });

            // 2x2 Apple Bento Starter Grid
            var bento = new UniformGrid { Columns = 2, Margin = new Thickness(-3, 0, -3, 0) };
            bento.Children.Add(CreateBentoStarterCard(
                "\uE722", Color.FromRgb(10, 132, 255),
                "截屏提问", "左键全屏 · 右键框选",
                () => _ = CaptureScreenForAiAsync(regionMode: false),
                () => _ = CaptureScreenForAiAsync(regionMode: true)));

            bento.Children.Add(CreateBentoStarterCard(
                "\uE720", Color.FromRgb(48, 209, 88),
                "语音交流", "说完自动发送",
                () => _ = ToggleVoiceInputAsync()));

            bento.Children.Add(CreateBentoStarterCard(
                "\uE8C8", Color.FromRgb(168, 85, 247),
                "总结剪贴板", "一键提炼核心要点",
                () =>
                {
                    try
                    {
                        string clip = Clipboard.GetText().Trim();
                        if (string.IsNullOrEmpty(clip)) { ShowPanelInlineToast("剪贴板为空"); return; }
                        _ = RunAiStreamAsync($"用简明要点总结以下内容：\n\n{clip}", null);
                    }
                    catch { ShowPanelInlineToast("无法读取剪贴板"); }
                }));

            if (cuOn)
            {
                bento.Children.Add(CreateBentoStarterCard(
                    "\uE8BD", Color.FromRgb(10, 132, 255),
                    "切回纯对话", "关闭桌面操控代理",
                    () => ToggleComputerUseMode(false)));
            }
            else
            {
                bento.Children.Add(CreateBentoStarterCard(
                    "\uE8B0", Color.FromRgb(255, 159, 10),
                    "操控电脑", "切换视觉桌面代理",
                    () => ToggleComputerUseMode(true)));
            }

            welcome.Children.Add(bento);
            _aiChatStack.Children.Add(welcome);
        }
        else
        {
            var historyList = _ai.History;
            int lastAssistantIdx = -1;
            for (int i = historyList.Count - 1; i >= 0; i--)
            {
                if (historyList[i].Role != "user") { lastAssistantIdx = i; break; }
            }

            for (int i = 0; i < historyList.Count; i++)
            {
                var msg = historyList[i];
                if (msg.Role == "user")
                    _aiChatStack.Children.Add(CreateAiUserBubble(msg.Text, msg.HasImage));
                else
                    _aiChatStack.Children.Add(CreateAiAssistantTurn(msg, isLive: false, isLatest: streamingUserPrompt == null && i == lastAssistantIdx));
            }

            if (streamingUserPrompt != null)
            {
                if (historyList.Count == 0 || historyList[^1].Role != "user" || historyList[^1].Text != streamingUserPrompt)
                    _aiChatStack.Children.Add(CreateAiUserBubble(streamingUserPrompt, attachedThumb != null, attachedThumb, animate: true));

                _aiChatStack.Children.Add(CreateAiAssistantTurn(new AiChatMessage("assistant", _latestAiAnswer), isLive: true, animate: true));
            }
        }

        Grid.SetRow(_aiChatScroll, 1);
        rootGrid.Children.Add(_aiChatScroll);

        // ==================== ROW 2: Elevated Two-Tier Apple Floating Composer Dock ====================
        var bottomDock = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
        _aiBottomDock = bottomDock;

        _aiApprovalHost = new Border
        {
            Background = Freeze(new SolidColorBrush(Color.FromRgb(26, 26, 30))),
            BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(105, 255, 159, 10))),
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

            var thumbBorder = new Border { Width = 44, Height = 28, CornerRadius = new CornerRadius(7), BorderBrush = BrushCardBorder, BorderThickness = new Thickness(1), ClipToBounds = true };
            thumbBorder.Child = new Image { Source = _pendingVisionScreen.Thumbnail, Stretch = Stretch.UniformToFill };
            previewGrid.Children.Add(thumbBorder);

            var desc = new TextBlock { Text = $"已附屏幕截图 ({_pendingVisionScreen.Width}×{_pendingVisionScreen.Height})", Foreground = BrushWeChat, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) };
            Grid.SetColumn(desc, 1);
            previewGrid.Children.Add(desc);

            var rmImgBtn = new Button { Content = "移除", FontSize = 10.2, MinHeight = 22, Focusable = false, Padding = new Thickness(8, 1.5, 8, 1.5) };
            rmImgBtn.Click += (_, _) => { ClearPendingVisionScreen(); LoadAiPanel(); };
            Grid.SetColumn(rmImgBtn, 2);
            previewGrid.Children.Add(rmImgBtn);
            bottomDock.Children.Add(previewGrid);
        }

        var composerIdleBg = Freeze(new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)));
        var composerFocusBg = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)));
        var composerIdleBorder = cuOn
            ? Freeze(new SolidColorBrush(Color.FromArgb(78, 255, 159, 10)))
            : Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)));
        var composerFocusBorder = cuOn ? BrushAmber : Freeze(new SolidColorBrush(Color.FromArgb(145, 10, 132, 255)));

        var composerBar = new Border
        {
            Background = composerIdleBg,
            BorderBrush = composerIdleBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(10, 6, 7, 6)
        };

        var composerStack = new StackPanel();

        // Tier 1: Clean multi-line capable input (borderless inside elevated composer card)
        var askBox = new TextBox
        {
            Style = (Style)FindResource("BorderlessComposerTextBoxStyle"),
            MinHeight = 26,
            MaxHeight = 72,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(2, 3, 4, 3),
            FontSize = 13,
            Text = streamingUserPrompt == null ? _aiDraftText : "",
            ToolTip = "Enter 发送 · Shift+Enter 换行"
        };
        _aiAskBox = askBox;
        var askPlaceholder = new TextBlock
        {
            Text = _voiceInput.IsListening
                ? "正在听… 说完自动发送"
                : (cuOn ? "描述要操控电脑完成的任务 · Esc 停止…" : "问任何问题，Shift+Enter 换行…"),
            Foreground = Freeze(new SolidColorBrush(Color.FromRgb(152, 152, 162))),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4, 3.5, 0, 0),
            IsHitTestVisible = false,
            Visibility = string.IsNullOrEmpty(askBox.Text) ? Visibility.Visible : Visibility.Collapsed
        };
        _aiAskPlaceholder = askPlaceholder;
        askBox.TextChanged += (_, _) =>
        {
            _aiDraftText = askBox.Text;
            askPlaceholder.Visibility = string.IsNullOrEmpty(askBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        };

        var askInputHost = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        askInputHost.Children.Add(askPlaceholder);
        askInputHost.Children.Add(askBox);
        askBox.GotFocus += (_, _) =>
        {
            Activate();
            composerBar.Background = composerFocusBg;
            composerBar.BorderBrush = composerFocusBorder;
        };
        askBox.LostFocus += (_, _) =>
        {
            composerBar.Background = composerIdleBg;
            composerBar.BorderBrush = composerIdleBorder;
        };

        void DoAsk()
        {
            if (_aiIsStreaming) { CancelActiveAiRun(); return; }
            string q = askBox.Text.Trim();
            if (string.IsNullOrEmpty(q) && _pendingVisionScreen == null) { askBox.Focus(); return; }
            var screen = _pendingVisionScreen;
            ClearPendingVisionScreen();
            _aiDraftText = "";
            askBox.Clear();
            _ = SubmitPromptWithLocalRoutingAsync(q, screen, fromL3: true);
        }

        askBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                {
                    int caret = askBox.CaretIndex;
                    askBox.Text = askBox.Text.Insert(caret, "\n");
                    askBox.CaretIndex = caret + 1;
                    e.Handled = true;
                }
                else
                {
                    e.Handled = true;
                    DoAsk();
                }
            }
        };
        composerStack.Children.Add(askInputHost);

        // Tier 2: Integrated Action Tray — Left: Voice & Vision | Bottom-Right: Thinking Effort + Model Picker + Send
        var trayGrid = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        trayGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        trayGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        trayGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _aiVoiceGlyph = new TextBlock
        {
            Text = "\uE720",
            FontFamily = IconFontFamily,
            FontSize = 12.8,
            Foreground = _voiceInput.IsListening ? BrushAccentText : BrushTextSecondary
        };
        _aiVoiceBtn = new Button
        {
            Style = (Style)FindResource("StatusIconButtonStyle"),
            Width = 28,
            Height = 28,
            Focusable = false,
            Margin = new Thickness(0, 0, 2, 0),
            Background = _voiceInput.IsListening ? ActiveChipBgBrush : Brushes.Transparent,
            ToolTip = "语音输入指令 (Alt+Shift+Space)",
            Content = _aiVoiceGlyph
        };
        _aiVoiceBtn.Click += async (_, _) => await ToggleVoiceInputAsync();
        leftTools.Children.Add(_aiVoiceBtn);

        var visionIconGrid = new Grid();
        visionIconGrid.Children.Add(new TextBlock
        {
            Text = "\uE722",
            FontFamily = IconFontFamily,
            FontSize = 13,
            Foreground = _pendingVisionScreen != null ? BrushWeChat : BrushTextSecondary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (_pendingVisionScreen != null)
        {
            visionIconGrid.Children.Add(new Ellipse
            {
                Width = 5.5,
                Height = 5.5,
                Fill = BrushWeChat,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 2, 0)
            });
        }
        var visionBtn = new Button
        {
            Style = (Style)FindResource("StatusIconButtonStyle"),
            Width = 28,
            Height = 28,
            Focusable = false,
            ToolTip = "看屏幕：左键截全屏 · 右键框选区域",
            Content = visionIconGrid
        };
        visionBtn.Click += async (_, _) => await CaptureScreenForAiAsync(regionMode: false);
        visionBtn.MouseRightButtonUp += async (_, e) => { e.Handled = true; await CaptureScreenForAiAsync(regionMode: true); };
        leftTools.Children.Add(visionBtn);
        trayGrid.Children.Add(leftTools);

        // Bottom-Right Cluster: True Capsule Thinking Effort Pill + Model Selector Pill + Circular Send/Stop Button
        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        _aiEffortBtn = new Button
        {
            Style = pillStyle,
            Padding = new Thickness(8.5, 0, 8.5, 0),
            Margin = new Thickness(0, 0, 5, 0)
        };
        _aiEffortBtn.Click += (_, _) => ToggleAiPopover("effort");
        rightTools.Children.Add(_aiEffortBtn);

        _aiModelBtn = new Button
        {
            Style = pillStyle,
            MaxWidth = 176,
            Padding = new Thickness(9, 0, 8, 0),
            Margin = new Thickness(0, 0, 6, 0),
            Background = QuietChipBgBrush,
            BorderBrush = BrushCardBorder
        };
        _aiModelBtn.Click += (_, _) =>
        {
            TriggerBackgroundModelDiscovery();
            ToggleAiPopover("model");
        };
        rightTools.Children.Add(_aiModelBtn);

        _aiSendOrStopBtn = new Button
        {
            Style = (Style)FindResource("CircularPrimaryButtonStyle"),
            Width = 28,
            Height = 28,
            Background = _aiIsStreaming ? BrushDangerFill : BrushDawnChalkPill,
            ToolTip = _aiIsStreaming ? "停止 (Esc)" : "发送 (Enter)",
            Content = new TextBlock
            {
                Text = _aiIsStreaming ? "\uE71A" : "\uE74A",
                FontFamily = IconFontFamily,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = _aiIsStreaming ? Brushes.White : BrushDawnInk
            }
        };
        _aiSendOrStopBtn.Click += (_, _) => DoAsk();
        rightTools.Children.Add(_aiSendOrStopBtn);

        Grid.SetColumn(rightTools, 2);
        trayGrid.Children.Add(rightTools);
        composerStack.Children.Add(trayGrid);

        composerBar.Child = composerStack;
        bottomDock.Children.Add(composerBar);

        Grid.SetRow(bottomDock, 2);
        rootGrid.Children.Add(bottomDock);

        RefreshAiComposerSelectors();

        // Overlay host for anchored Apple popovers (Thinking Effort & Model Selector)
        _aiPopoverLayer = new Grid { Visibility = Visibility.Collapsed };

        stageGrid.Children.Add(rootGrid);
        stageGrid.Children.Add(_aiPopoverLayer);
        FullHeightPanelHost.Children.Add(stageGrid);
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () => _aiChatScroll?.ScrollToEnd());
    }
}
