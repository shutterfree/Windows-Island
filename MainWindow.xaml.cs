using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Island.Rendering;
using Island.Services;
using NAudio.Wave;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Island;

public sealed class WeatherInfo
{
    public double CurrentTemp { get; set; } = 18;
    public int CurrentCode { get; set; }
    public double Humidity { get; set; } = 45;
    public double WindSpeed { get; set; } = 3;
    public List<DailyWeather> Daily { get; set; } = new();
}

public sealed class DailyWeather
{
    public string Date { get; set; } = "";
    public int Code { get; set; }
    public double MaxTemp { get; set; } = 20;
    public double MinTemp { get; set; } = 10;
}

public partial class MainWindow : Window
{
    private const double HostOuterPadX = 28;
    private const double HostOuterPadTop = 8;
    private const double BackdropBlurMargin = 0;
    private const double L1IdleWidth = 142;
    private const double L1IdleHeight = 30;
    private const double L1MusicWidth = 296;
    private const double L1MusicHeight = 36;
    private const double NotificationWidth = 332;
    private const double NotificationHeight = 54;
    private const double HardwareAlertWidth = 268;
    private const double HardwareAlertHeight = 46;
    private const double DropZoneWidth = 340;
    private const double DropZoneHeight = 76;
    private const double AiAgentWidth = 356;
    private const double AiAgentHeight = 54;
    private const double L2Width = 420;
    private const double L2CompactHeight = 96;
    private const double L2MediaHeight = 148;
    private const double OsdCapsuleWidth = 280;
    private const double OsdCapsuleHeight = 44;
    private const double L3Width = 460;
    private const double L3Height = 420;
    private const double TopMargin = 4;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_SUMMON_ID = 0x4953;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_SPACE = 0x20;
    private const int VK_LBUTTON = 0x01;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    private enum IslandState { L1, Notification, HardwareAlert, DropZone, AiAgent, L2, L3 }

    // Core modular services
    private readonly ConfigService _config = new();
    private readonly IconCacheService _iconCache = new();
    private readonly SystemMonitorService _sysMonitor;
    private readonly FileShelfService _fileShelf;
    private readonly HardwareAlertService _hwAlerts = new();
    private readonly AiAssistantService _ai = new();
    private readonly McpClientService _mcp = new();
    private readonly DesktopAutomationService _desktopAuto;
    private readonly BrowserAutomationService _browserAuto = new();
    private readonly IslandMcpServerService _mcpServer;
    private readonly MediaCoordinator _media = new();
    private readonly MessageIslandService _messages = new();
    private readonly BackdropCaptureService _backdropCapture = new();

    // Win11 Fluent Acrylic rendering & spring animation
    private readonly RectangleGeometry _glassClip = new();
    private readonly RectangleGeometry _contentClip = new();
    private readonly IslandSpringEngine _spring;
    private bool _usingPanelDisplacementMap;
    private double _smoothedBackdropLuma = 0.25;

    // Timers (strictly demand-driven to keep idle CPU < 1%)
    private readonly DispatcherTimer _leaveL2Timer;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _backdropTimer;
    private readonly DispatcherTimer _systemTickTimer;
    private readonly DispatcherTimer _mediaRecoveryTimer;
    private readonly DispatcherTimer _lyricTimer;
    private readonly DispatcherTimer _messageDismissTimer;
    private readonly DispatcherTimer _hwAlertDismissTimer;
    private readonly DispatcherTimer _osdDismissTimer;
    private readonly DispatcherTimer _pomoTimer;
    private readonly DispatcherTimer _panelToastTimer;
    private readonly DispatcherTimer _edgeWakeTimer;
    private readonly DispatcherTimer _fileDragPollTimer;

    // Frozen reusable brushes (Apple HIG macOS Dark + Windows 11 Fluent 2 cohesive palette)
    private static readonly SolidColorBrush BrushTextPrimary = Freeze(new SolidColorBrush(Color.FromRgb(245, 245, 247)));
    private static readonly SolidColorBrush BrushTextSecondary = Freeze(new SolidColorBrush(Color.FromRgb(152, 154, 162)));
    private static readonly SolidColorBrush BrushCardBg = Freeze(new SolidColorBrush(Color.FromArgb(204, 22, 23, 27)));
    private static readonly SolidColorBrush BrushCardBorder = Freeze(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)));
    private static readonly SolidColorBrush BrushHoverBg = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)));
    private static readonly SolidColorBrush BrushAccent = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
    private static readonly SolidColorBrush BrushWeChat = Freeze(new SolidColorBrush(Color.FromRgb(7, 193, 96)));
    private static readonly SolidColorBrush BrushQQ = Freeze(new SolidColorBrush(Color.FromRgb(18, 183, 245)));
    private static readonly SolidColorBrush BrushDanger = Freeze(new SolidColorBrush(Color.FromRgb(239, 68, 68)));
    private static readonly SolidColorBrush BrushNavSelected = Freeze(new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)));
    private static readonly SolidColorBrush BrushSegmentActiveBorder = Freeze(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)));
    private static readonly SolidColorBrush BrushDawnChalkPill = Freeze(new SolidColorBrush(Color.FromRgb(245, 245, 247)));
    private static readonly SolidColorBrush BrushDawnInk = Freeze(new SolidColorBrush(Color.FromRgb(12, 12, 14)));

    private static readonly LinearGradientBrush PureBlackRimBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(46, 255, 255, 255), 0.0),
            new GradientStop(Color.FromArgb(18, 255, 255, 255), 0.5),
            new GradientStop(Color.FromArgb(28, 255, 255, 255), 1.0)
        }
    });

    private static readonly LinearGradientBrush LiquidGlassRimBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(1, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(184, 255, 255, 255), 0.0),
            new GradientStop(Color.FromArgb(68, 255, 255, 255), 0.32),
            new GradientStop(Color.FromArgb(24, 255, 255, 255), 0.62),
            new GradientStop(Color.FromArgb(114, 255, 255, 255), 1.0)
        }
    });

    // State
    private IntPtr _hwnd;
    private IslandState _state = IslandState.L1;
    private string _currentPanelKey = "";
    private int _panelGeneration;
    private bool _isPointerOver;
    private bool _isFullScreenHidden;
    private bool _isAutoHidden;
    private bool _hotKeyRegistered;
    private int _targetMonitorTopPx;
    private int _targetMonitorCenterXPx = 960;
    private DateTime _edgeHoverSinceUtc = DateTime.MinValue;
    private bool _isAutoFileDragPopped;
    private bool _isInternalDragOut;
    private DateTime _fileDragMissingSinceUtc = DateTime.MinValue;
    private CapturedScreen? _pendingVisionScreen;
    private System.Threading.CancellationTokenSource? _aiStreamCts;
    private bool _aiIsStreaming;
    private string _latestAiAnswer = "";
    private bool _isStartupEnabled;
    private bool _isPomoRunning;
    private DateTime _pomoEndTime;
    private bool _l1WaveRunning;
    private long _l1WaveStartTicks = Stopwatch.GetTimestamp();

    private MediaStateSnapshot _mediaState;
    private Color _currentAlbumAccent = Color.FromRgb(255, 69, 96);
    private int _currentLyricIndex = -1;
    private IslandMessage? _activeMessage;
    private int _activeMessageBurstCount;
    private DateTime _notificationShownAtUtc = DateTime.MinValue;
    private HardwareAlertEvent? _activeHwAlert;
    private bool _isOsdVisible;
    private WeatherInfo _currentWeather = new();
    private readonly List<string> _clipboardHistory = new();
    private List<ActiveAppItem> _activeApps = new();
    private string _lastAppsSignature = "";
    private bool _scanningApps;
    private bool _systemTickBusy;
    private DateTime _lastAppScanUtc = DateTime.MinValue;

    // Music panel live references
    private ProgressBar? _musicProgressBar;
    private TextBlock? _musicTimeText;
    private TextBlock? _musicPlayGlyph;
    private StackPanel? _lyricStack;
    private ScrollViewer? _lyricScroll;
    private Canvas? _visualizerCanvas;
    private ScaleTransform[]? _visualizerScales;
    private WasapiLoopbackCapture? _loopbackCapture;
    private volatile bool _visualizerActive;
    private long _lastVisualizerTicks;
    private readonly double[] _spectrumBars = new double[28];

    private WinForms.NotifyIcon? _notifyIcon;

    public MainWindow()
    {
        InitializeComponent();

        _sysMonitor = new SystemMonitorService(_iconCache);
        _fileShelf = new FileShelfService(_iconCache);
        _desktopAuto = new DesktopAutomationService(this, _sysMonitor, _media);
        _mcpServer = new IslandMcpServerService(HandleIncomingMcpToolAsync);
        _mediaState = _media.CurrentSnapshot;
        _isStartupEnabled = _config.CheckStartup();

        GlassClipHost.Clip = _glassClip;
        CrispContentLayer.Clip = _contentClip;
        _spring = new IslandSpringEngine(ApplySpringFrame, OnSpringSettled);

        BuildPanelNavigation();
        WireUiEvents();
        InitTrayIcon();

        var exeBmp = IconCacheService.GetCurrentExeBitmapSource();
        if (exeBmp != null) Icon = exeBmp;

        _leaveL2Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _leaveL2Timer.Tick += (_, _) => { _leaveL2Timer.Stop(); if (!_isPointerOver && _state == IslandState.L2) TransitionToL1(); };

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _backdropTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _backdropTimer.Tick += (_, _) => RefreshBackdropIfNeeded();

        _systemTickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _systemTickTimer.Tick += (_, _) => OnSystemTick();

        _mediaRecoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _mediaRecoveryTimer.Tick += async (_, _) => await _media.RefreshAsync();

        _lyricTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _lyricTimer.Tick += (_, _) => UpdateLyricAndWave();

        _messageDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.0) };
        _messageDismissTimer.Tick += (_, _) => DismissActiveMessage();

        _hwAlertDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.1) };
        _hwAlertDismissTimer.Tick += (_, _) => DismissHardwareAlert();

        _osdDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _osdDismissTimer.Tick += (_, _) => HideOsd();

        _pomoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pomoTimer.Tick += (_, _) => UpdatePomodoro();

        _panelToastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _panelToastTimer.Tick += (_, _) => { _panelToastTimer.Stop(); PanelInlineToast.Visibility = Visibility.Collapsed; };

        _edgeWakeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        _edgeWakeTimer.Tick += (_, _) => CheckTopEdgeWake();

        _fileDragPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _fileDragPollTimer.Tick += (_, _) => PollGlobalFileDrag();
        _fileDragPollTimer.Start();

        InitLiquidGlassPipeline();

        Loaded += OnWindowLoaded;
        Deactivated += (_, _) =>
        {
            if (_state == IslandState.L3 && !_isPointerOver && !_aiIsStreaming && _pendingApprovalTcs == null)
                ClosePanel();
            else if (_state == IslandState.L2 && !_isPointerOver && !L2AiInput.IsKeyboardFocused)
                TransitionToL1();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (_aiIsStreaming || _pendingApprovalTcs != null || _state == IslandState.AiAgent)
                {
                    CancelActiveAiRun();
                    e.Handled = true;
                }
                else if (_state == IslandState.L3)
                {
                    ClosePanel();
                    e.Handled = true;
                }
                else if (_state == IslandState.L2)
                {
                    Keyboard.ClearFocus();
                    TransitionToL1();
                    e.Handled = true;
                }
            }
        };
        SystemParameters.StaticPropertyChanged += OnDisplayMetricsChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }

    private void InitLiquidGlassPipeline()
    {
        // Procedural seamless 128x128 monochrome micro-grain noise for authentic Win11 Fluent Acrylic
        AcrylicNoiseLayer.Fill = BackdropCaptureService.CreateAcrylicNoiseBrush();
        ApplyGlassThemeSettings();
    }

    private void ApplyGlassThemeSettings()
    {
        var cfg = _config.Current;
        bool isAcrylic = cfg.ThemeMode == GlassThemeMode.Win11Acrylic;
        bool needBackdropExclusion = cfg.HideFromCapture || isAcrylic;
        if (_hwnd != IntPtr.Zero)
            _backdropCapture.SetCaptureExclusion(_hwnd, needBackdropExclusion);

        bool acrylicActive = isAcrylic && _backdropCapture.IsExclusionSupported;

        if (acrylicActive)
        {
            // Authentic Win11 Fluent Dark Acrylic: smooth Gaussian blur (ZERO refraction warp) + adaptive luminosity tint + micro-grain noise + 1px elevation rim
            LiquidGlassFilterLayer.Visibility = Visibility.Visible;
            LiquidGlassFilterLayer.Effect = null;
            FallbackBaseLayer.Background = Freeze(new SolidColorBrush(Color.FromArgb(215, 24, 25, 29)));
            AcrylicNoiseLayer.Opacity = 0.036;
            ApplyAdaptiveGlassReadability(_smoothedBackdropLuma, immediate: true);
            InnerShadowBorder.Opacity = 0.55;
            SpecularRimBorder.BorderBrush = LiquidGlassRimBrush;
            RimOverlayLayer.Opacity = 1.0;
        }
        else // PureBlack: authentic macOS / iPhone pitch black Dynamic Island with ultra-thin dark specular edge
        {
            LiquidGlassFilterLayer.Visibility = Visibility.Collapsed;
            LiquidGlassFilterLayer.Effect = null;
            FallbackBaseLayer.Background = Freeze(new SolidColorBrush(Color.FromRgb(6, 6, 8)));
            GlassTintScrim.Opacity = 0;
            AcrylicNoiseLayer.Opacity = 0;
            InnerShadowBorder.Opacity = 0;
            SpecularRimBorder.BorderBrush = PureBlackRimBrush;
            RimOverlayLayer.Opacity = 1.0;
        }

        if (acrylicActive && !_isFullScreenHidden)
        {
            if (_backdropTimer != null && !_backdropTimer.IsEnabled) _backdropTimer.Start();
            RefreshBackdropNow();
        }
        else
        {
            _backdropTimer?.Stop();
        }
    }

    private void ApplyAdaptiveGlassReadability(double measuredLuma, bool immediate)
    {
        _smoothedBackdropLuma = immediate
            ? Math.Clamp(measuredLuma, 0.0, 1.0)
            : Math.Clamp(_smoothedBackdropLuma * 0.55 + measuredLuma * 0.45, 0.0, 1.0);

        if (_config.Current.ThemeMode != GlassThemeMode.Win11Acrylic) return;

        // Authentic Win11 Dark Acrylic luminosity curve:
        // Translucent velvety charcoal over dark wallpapers, smoothly deepening
        // over pure-white webpages/documents so white Fluent text stays razor-crisp (>= 8:1).
        double brightFactor = Math.Clamp((_smoothedBackdropLuma - 0.18) / 0.70, 0.0, 1.0);
        double minAlpha = _usingPanelDisplacementMap ? 182.0 : 164.0;
        double maxAlpha = _usingPanelDisplacementMap ? 228.0 : 216.0;
        byte alpha = (byte)Math.Clamp((int)Math.Round(minAlpha + (maxAlpha - minAlpha) * brightFactor), 156, 232);

        GlassTintScrim.Background = Freeze(new SolidColorBrush(Color.FromArgb(alpha, 28, 29, 34)));
        GlassTintScrim.Opacity = 1.0;
    }

    private void SwitchGlassFilterLayer(bool expandedMenu)
    {
        if (_usingPanelDisplacementMap == expandedMenu) return;
        _usingPanelDisplacementMap = expandedMenu;
        ApplyAdaptiveGlassReadability(_smoothedBackdropLuma, immediate: true);
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        PositionHost();
        UpdateClock();
        _spring.SnapTo(L1IdleWidth, L1IdleHeight, L1IdleHeight / 2.0, 0, 0, 0);

        // Apply glass theme after HWND exclusion is active
        ApplyGlassThemeSettings();

        // Start core services
        _sysMonitor.VolumeChanged += OnSystemVolumeChanged;
        _sysMonitor.StartAudioMonitoring();

        _hwAlerts.AlertRaised += OnHardwareAlertRaised;
        _hwAlerts.GlobalEscapePressed += () => Dispatcher.BeginInvoke(CancelActiveAiRun);
        _hwAlerts.Start(_config.Current.HardwareAlertsEnabled, _sysMonitor);
        App.ExternalWakeRequested += OnExternalWakeRequested;

        _fileShelf.Changed += OnFileShelfChanged;
        OnFileShelfChanged();

        _media.StateChanged += OnMediaStateChanged;
        _media.LyricsChanged += OnLyricsChanged;

        _messages.MessageArrived += OnIslandMessageArrived;
        _messages.BadgeCountChanged += OnNotificationBadgeChanged;

        _clockTimer.Start();
        _systemTickTimer.Start();
        _mediaRecoveryTimer.Start();
        if (_config.Current.EnableMcpServer)
            _mcpServer.Start();

        await Task.WhenAll(
            _media.InitializeAsync(),
            _messages.InitializeAsync(_config.Current.WeChatQQAssistEnabled, _config.Current.NotificationInterrupt));

        FetchWeatherDataAsync();
        UpdateAutoHideVisibility();

        // Briefly pop a crisp startup confirmation capsule so the user always sees launch feedback even in Auto-Hide mode
        ShowHardwareMicroAlert(new HardwareAlertEvent(
            HardwareAlertKind.PowerPluggedIn,
            "\uE734",
            "灵动岛已就绪",
            _config.Current.AutoHideEnabled ? "移至顶边或按 Alt+Space 随时召唤" : "悬停展开快捷栏 · 按 Alt+Space 问 AI",
            Color.FromRgb(10, 132, 255)), customDurationSec: 2.6);
    }

    private void OnExternalWakeRequested()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isFullScreenHidden) _isFullScreenHidden = false;
            Visibility = Visibility.Visible;
            SummonIsland(focusAiInput: false);
            Activate();
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        SetWindowLong(_hwnd, GWL_EXSTYLE, GetWindowLong(_hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);

        // Only exclude from capture when Liquid Glass needs backdrop slicing or user explicitly enables privacy hide.
        // In Pure Black mode (default), WDA_NONE lets Windows Snipping Tool / OBS / WeChat screenshots capture the island cleanly!
        bool needExclude = _config.Current.HideFromCapture || _config.Current.ThemeMode != GlassThemeMode.PureBlack;
        _backdropCapture.SetCaptureExclusion(_hwnd, needExclude);

        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(WndProc);
        AddClipboardFormatListener(_hwnd);
        _messages.RegisterShellHook(_hwnd);
        _hotKeyRegistered = RegisterHotKey(_hwnd, HOTKEY_SUMMON_ID, MOD_ALT | MOD_NOREPEAT, VK_SPACE);
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnDisplayMetricsChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        App.ExternalWakeRequested -= OnExternalWakeRequested;
        if (_hotKeyRegistered && _hwnd != IntPtr.Zero) UnregisterHotKey(_hwnd, HOTKEY_SUMMON_ID);
        RemoveClipboardFormatListener(_hwnd);

        _leaveL2Timer.Stop();
        _clockTimer.Stop();
        _backdropTimer.Stop();
        _systemTickTimer.Stop();
        _mediaRecoveryTimer.Stop();
        _lyricTimer.Stop();
        _messageDismissTimer.Stop();
        _hwAlertDismissTimer.Stop();
        _osdDismissTimer.Stop();
        _pomoTimer.Stop();
        _edgeWakeTimer.Stop();
        _fileDragPollTimer.Stop();
        _aiStreamCts?.Cancel();

        StopAudioVisualizer();
        StopL1WaveAnimation();
        _hwAlerts.Dispose();
        _mcp.Dispose();
        _mcpServer.Dispose();
        _spring.Dispose();
        _media.Dispose();
        _messages.Dispose();
        _sysMonitor.Dispose();
        _backdropCapture.Dispose();

        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        base.OnClosed(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_SUMMON_ID)
        {
            handled = true;
            OnGlobalSummonHotkey();
            return IntPtr.Zero;
        }
        if (_messages.ShellHookMessageId != 0 && (uint)msg == _messages.ShellHookMessageId)
        {
            _messages.HandleShellHook(wParam, lParam);
            return IntPtr.Zero;
        }
        if (msg == WM_CLIPBOARDUPDATE && _config.Current.ClipboardHistory)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    string text = Clipboard.GetText().Trim();
                    if (!string.IsNullOrEmpty(text) && (_clipboardHistory.Count == 0 || _clipboardHistory[0] != text))
                    {
                        _clipboardHistory.Insert(0, text);
                        if (_clipboardHistory.Count > 20) _clipboardHistory.RemoveAt(20);
                    }
                }
            }
            catch { }
        }
        return IntPtr.Zero;
    }

    private void WireUiEvents()
    {
        Shell.MouseEnter += (_, _) => OnIslandMouseEnter();
        Shell.MouseLeave += (_, _) => OnIslandMouseLeave();

        L1MusicStrip.MouseLeftButtonDown += (_, _) => OpenPanel("音乐");
        L2MediaSourceBadge.MouseLeftButtonDown += (_, _) => OpenPanel("音乐");
        L2LyricText.MouseLeftButtonDown += (_, _) => OpenPanel("音乐");

        WeatherBtn.Click += (_, _) => OpenPanel("天气");
        MusicBtn.Click += (_, _) => OpenPanel("音乐");
        ShelfBtn.Click += (_, _) => OpenPanel("暂存");
        NotificationBtn.Click += (_, _) => OpenPanel("消息");
        ControlCenterBtn.Click += (_, _) => OpenPanel("控制");
        PanelCloseButton.Click += (_, _) => ClosePanel();

        // File Drop Shelf drag-and-drop handlers
        PreviewDragEnter += OnIslandDragEnterOrOver;
        PreviewDragOver += OnIslandDragEnterOrOver;
        PreviewDragLeave += OnIslandDragLeave;
        Drop += OnIslandDrop;

        MiniPrevBtn.Click += async (_, _) => await _media.PreviousTrackAsync();
        MiniPlayPauseBtn.Click += async (_, _) => await _media.TogglePlayPauseAsync();
        MiniNextBtn.Click += async (_, _) => await _media.NextTrackAsync();

        MessageCardHost.MouseLeftButtonDown += (_, e) => { e.Handled = true; FocusActiveMessageAndDismiss(); };
        MessageCardHost.MouseRightButtonDown += (_, e) => { e.Handled = true; DismissActiveMessage(); };
        AiAgentStopBtn.Click += (_, _) => CancelActiveAiRun();

        // L2 AI Quick Ask Bar events
        L2AiInput.TextChanged += (_, _) =>
        {
            bool empty = string.IsNullOrEmpty(L2AiInput.Text);
            L2AiPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            L2AiKeycapHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        };
        L2AiInput.GotFocus += (_, _) => { _leaveL2Timer.Stop(); Activate(); };
        L2AiInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                SubmitQuickAiPrompt(L2AiInput.Text);
                L2AiInput.Clear();
            }
        };
        L2AiSendBtn.Click += (_, _) =>
        {
            SubmitQuickAiPrompt(L2AiInput.Text);
            L2AiInput.Clear();
        };
        L2VisionBtn.Click += async (_, _) => await CaptureScreenForAiAsync(regionMode: false);
        L2VisionBtn.MouseRightButtonUp += async (_, e) => { e.Handled = true; await CaptureScreenForAiAsync(regionMode: true); };
    }

    private void SetClickThrough(bool enable)
    {
        if (_hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int next = enable ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT);
        if (next != ex) SetWindowLong(_hwnd, GWL_EXSTYLE, next);
    }

    private void UpdateAutoHideVisibility()
    {
        bool shouldHide = _config.Current.AutoHideEnabled &&
                          _state == IslandState.L1 &&
                          !_isPointerOver &&
                          !_mediaState.IsPlaying &&
                          _activeMessage == null &&
                          _activeHwAlert == null &&
                          !_isOsdVisible &&
                          !_isFullScreenHidden;

        if (shouldHide == _isAutoHidden) return;
        _isAutoHidden = shouldHide;

        if (shouldHide)
        {
            SetClickThrough(true);
            var slideOut = new System.Windows.Media.Animation.DoubleAnimation(-46, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
            };
            var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
            ShellSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideOut);
            Shell.BeginAnimation(OpacityProperty, fadeOut);
            _edgeHoverSinceUtc = DateTime.MinValue;
            if (!_edgeWakeTimer.IsEnabled) _edgeWakeTimer.Start();
        }
        else
        {
            _edgeWakeTimer.Stop();
            SetClickThrough(false);
            var slideIn = new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
            };
            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromMilliseconds(160));
            ShellSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideIn);
            Shell.BeginAnimation(OpacityProperty, fadeIn);
        }
    }

    private void CheckTopEdgeWake()
    {
        if (!_isAutoHidden || _isFullScreenHidden) { _edgeWakeTimer.Stop(); return; }
        if (!GetCursorPos(out POINT pt)) return;

        bool inTopCenter = pt.Y <= _targetMonitorTopPx + 3 && Math.Abs(pt.X - _targetMonitorCenterXPx) <= 135;
        if (!inTopCenter)
        {
            _edgeHoverSinceUtc = DateTime.MinValue;
            return;
        }

        var now = DateTime.UtcNow;
        if (_edgeHoverSinceUtc == DateTime.MinValue)
        {
            _edgeHoverSinceUtc = now;
            return;
        }

        if ((now - _edgeHoverSinceUtc).TotalMilliseconds >= 95)
        {
            _edgeHoverSinceUtc = DateTime.MinValue;
            SummonIsland(focusAiInput: false);
        }
    }

    private void PollGlobalFileDrag()
    {
        if (_isFullScreenHidden || _isInternalDragOut) return;

        bool lbtnDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        bool hasSysDragImage = lbtnDown && FindWindow("SysDragImage", null) != IntPtr.Zero;

        bool dragNearTopEdge = false;
        if (lbtnDown && !hasSysDragImage && _isAutoHidden && GetCursorPos(out POINT pt))
        {
            dragNearTopEdge = pt.Y <= _targetMonitorTopPx + 20 && Math.Abs(pt.X - _targetMonitorCenterXPx) <= 220;
        }

        bool externalFileDrag = hasSysDragImage || dragNearTopEdge;
        if (externalFileDrag)
        {
            _fileDragMissingSinceUtc = DateTime.MinValue;
            if (!_isAutoFileDragPopped && _state != IslandState.DropZone && _state != IslandState.L3)
            {
                _isAutoFileDragPopped = true;
                _leaveL2Timer.Stop();
                _hwAlertDismissTimer.Stop();
                _messageDismissTimer.Stop();
                _state = IslandState.DropZone;
                UpdateAutoHideVisibility();
                ComputeAndAnimateState(snappy: true);
            }
            return;
        }

        if (!_isAutoFileDragPopped) return;
        if (_state != IslandState.DropZone)
        {
            _isAutoFileDragPopped = false;
            _fileDragMissingSinceUtc = DateTime.MinValue;
            return;
        }

        var now = DateTime.UtcNow;
        if (_fileDragMissingSinceUtc == DateTime.MinValue)
        {
            _fileDragMissingSinceUtc = now;
            return;
        }

        if ((now - _fileDragMissingSinceUtc).TotalMilliseconds >= 220)
        {
            _isAutoFileDragPopped = false;
            _fileDragMissingSinceUtc = DateTime.MinValue;
            _state = IslandState.L1;
            ComputeAndAnimateState();
            UpdateAutoHideVisibility();
        }
    }

    private void OnGlobalSummonHotkey()
    {
        if (_isFullScreenHidden) return;
        if (_state == IslandState.L2 || _state == IslandState.L3)
        {
            if (_state == IslandState.L3) ClosePanel();
            Keyboard.ClearFocus();
            _isPointerOver = false;
            TransitionToL1();
            return;
        }
        SummonIsland(focusAiInput: true);
    }

    private void SummonIsland(bool focusAiInput)
    {
        _leaveL2Timer.Stop();
        _state = IslandState.L2;
        UpdateAutoHideVisibility();
        ComputeAndAnimateState(snappy: true);
        _ = RefreshActiveAppsAsync();

        if (focusAiInput)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                Activate();
                L2AiInput.Focus();
            });
        }
    }

    private void PositionHost()
    {
        try
        {
            var screens = WinForms.Screen.AllScreens;
            WinForms.Screen? target = null;
            if (!string.IsNullOrWhiteSpace(_config.Current.PreferredMonitor))
                target = screens.FirstOrDefault(s => string.Equals(s.DeviceName, _config.Current.PreferredMonitor, StringComparison.OrdinalIgnoreCase));
            target ??= WinForms.Screen.PrimaryScreen ?? screens.FirstOrDefault();

            if (target != null)
            {
                var work = target.WorkingArea;
                double scaleX = 1.0, scaleY = 1.0;
                try
                {
                    IntPtr hMon = MonitorFromPoint(new POINT { X = work.Left + work.Width / 2, Y = work.Top + work.Height / 2 }, 2);
                    if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, 0, out uint dx, out uint dy) == 0 && dx >= 96 && dy >= 96)
                    {
                        scaleX = dx / 96.0;
                        scaleY = dy / 96.0;
                    }
                    else
                    {
                        var src = PresentationSource.FromVisual(this);
                        scaleX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                        scaleY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
                    }
                }
                catch { }

                double dipLeft = work.Left / scaleX;
                double dipTop = work.Top / scaleY;
                double dipWidth = work.Width / scaleX;

                double topOff = Math.Clamp(_config.Current.TopOffsetPx, 0, 60);
                double maxHOff = Math.Max(0, (dipWidth - Width) * 0.5);
                double hOff = Math.Clamp(_config.Current.HorizontalOffsetPx, -maxHOff, maxHOff);

                Left = Math.Round(dipLeft + (dipWidth - Width) * 0.5 + hOff);
                Top = Math.Round(dipTop + topOff);
                _targetMonitorTopPx = work.Top;
                _targetMonitorCenterXPx = (int)Math.Round(work.Left + work.Width * 0.5 + hOff * scaleX);
                RefreshBackdropNow();
                return;
            }
        }
        catch { }

        var wa = SystemParameters.WorkArea;
        Left = Math.Round(wa.Left + (wa.Width - Width) / 2.0 + _config.Current.HorizontalOffsetPx);
        Top = Math.Round(wa.Top + Math.Clamp(_config.Current.TopOffsetPx, 0, 60));
        RefreshBackdropNow();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        => Dispatcher.BeginInvoke(PositionHost);

    private void OnDisplayMetricsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == "WorkArea")
            Dispatcher.BeginInvoke(PositionHost);
    }

    private void RefreshBackdropIfNeeded()
    {
        if (_isFullScreenHidden || _isAutoHidden || Visibility != Visibility.Visible) return;
        if (_config.Current.ThemeMode == GlassThemeMode.PureBlack) return;
        if (_spring.IsAnimating) return; // Keep spring animation locked at 60fps; Viewbox updates smoothly
        RefreshBackdropNow();
    }

    private void RefreshBackdropNow()
    {
        if (!_backdropCapture.IsExclusionSupported || _isFullScreenHidden || !IsLoaded) return;
        if (_config.Current.ThemeMode == GlassThemeMode.PureBlack) return;
        _ = RefreshBackdropAsync();
    }

    private async Task RefreshBackdropAsync()
    {
        try
        {
            var source = PresentationSource.FromVisual(this);
            double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

            int physX = (int)Math.Round(Left * scaleX);
            int physY = (int)Math.Round(Top * scaleY);
            int physW = Math.Max(16, (int)Math.Round(Width * scaleX));
            int physH = Math.Max(16, (int)Math.Round(Height * scaleY));

            // 0.5x logical resolution (~258x238): 4-9x faster BitBlt + blur, visually identical at sigma ~ 6.53
            int targetW = Math.Clamp((int)Math.Round(Width * 0.5), 64, 320);
            int targetH = Math.Clamp((int)Math.Round(Height * 0.5), 64, 320);
            double blurSigma = Math.Clamp(_config.Current.BlurSigma, 1.5, 12.0);
            Rect activeViewbox = ComputeBackdropViewboxRect(_spring.Width.Value, _spring.Height.Value);

            var frame = await _backdropCapture.CaptureBackdropOffThreadAsync(
                physX, physY, physW, physH, targetW, targetH, 18.0, activeViewbox);

            if (frame == null || _config.Current.ThemeMode == GlassThemeMode.PureBlack) return;

            var bmp = _backdropCapture.CommitFrameOnUiThread(frame);
            if (bmp == null) return;

            if (!ReferenceEquals(BackdropBrush.ImageSource, bmp))
                BackdropBrush.ImageSource = bmp;
            UpdateBackdropViewbox(_spring.Width.Value, _spring.Height.Value);
            ApplyAdaptiveGlassReadability(frame.Luminance, immediate: false);
        }
        catch { }
    }

    private Rect ComputeBackdropViewboxRect(double pillW, double pillH)
    {
        if (Width <= 0 || Height <= 0) return new Rect(0, 0, 1, 1);
        double innerAreaW = Width - HostOuterPadX * 2;
        double pillLeftInHost = HostOuterPadX + (innerAreaW - pillW) * 0.5;
        double pillTopInHost = HostOuterPadTop;

        double paddedLeft = pillLeftInHost - BackdropBlurMargin;
        double paddedTop = pillTopInHost - BackdropBlurMargin;
        double paddedW = pillW + BackdropBlurMargin * 2;
        double paddedH = pillH + BackdropBlurMargin * 2;

        double vx = Math.Clamp(paddedLeft / Width, 0.0, 0.99);
        double vy = Math.Clamp(paddedTop / Height, 0.0, 0.99);
        double vw = Math.Clamp(paddedW / Width, 0.01, 1.0 - vx);
        double vh = Math.Clamp(paddedH / Height, 0.01, 1.0 - vy);
        return new Rect(vx, vy, vw, vh);
    }

    private void UpdateBackdropViewbox(double pillW, double pillH)
    {
        BackdropBrush.Viewbox = ComputeBackdropViewboxRect(pillW, pillH);
    }

    // Core per-frame spring update: ZERO panel/content re-layout, ZERO DropShadowEffect rasterization!
    private void ApplySpringFrame()
    {
        double w = Math.Max(120, _spring.Width.Value);
        double h = Math.Max(28, _spring.Height.Value);
        double r = Math.Clamp(_spring.CornerRadius.Value, 12, Math.Min(h * 0.5, 26));

        ShellBody.Width = w;
        ShellBody.Height = h;

        var corner = new CornerRadius(r);
        OuterShadowLayer.CornerRadius = new CornerRadius(r + 1);
        OuterShadowRing2.CornerRadius = new CornerRadius(r + 3);
        OuterShadowRing3.CornerRadius = new CornerRadius(r + 5);
        InnerShadowBorder.CornerRadius = corner;
        SpecularRimBorder.CornerRadius = corner;

        _glassClip.Rect = new Rect(0, 0, w, h);
        _glassClip.RadiusX = r;
        _glassClip.RadiusY = r;

        // Clip fixed-width CrispContentLayer to the exact animated pill bounds (zero child Measure/Arrange!)
        double leftInStage = (L3Width - w) * 0.5;
        _contentClip.Rect = new Rect(leftInStage, 0, w, h);
        _contentClip.RadiusX = r;
        _contentClip.RadiusY = r;

        if (_config.Current.ThemeMode != GlassThemeMode.PureBlack)
        {
            UpdateBackdropViewbox(w, h);
        }

        double statusOp = Math.Clamp(_spring.StatusOpacity.Value, 0, 1);
        StatusBarHost.Opacity = statusOp;
        StatusBarHost.IsHitTestVisible = statusOp > 0.75;

        double panelOp = Math.Clamp(_spring.PanelOpacity.Value, 0, 1);
        PanelHost.Opacity = panelOp;
        PanelHost.Visibility = panelOp > 0.02 || _state == IslandState.L3 ? Visibility.Visible : Visibility.Collapsed;
        PanelHost.IsHitTestVisible = _state == IslandState.L3 && panelOp > 0.65;

        double msgOp = Math.Clamp(_spring.MessageOpacity.Value, 0, 1);
        MessageCardHost.Opacity = msgOp;
        MessageCardHost.Visibility = _activeMessage != null && msgOp > 0.02 && _state == IslandState.Notification
            ? Visibility.Visible
            : Visibility.Collapsed;
        MessageCardHost.IsHitTestVisible = _state == IslandState.Notification && msgOp > 0.5;

        HardwareAlertHost.Opacity = msgOp;
        HardwareAlertHost.Visibility = _activeHwAlert != null && msgOp > 0.02 && _state == IslandState.HardwareAlert
            ? Visibility.Visible
            : Visibility.Collapsed;

        DropZoneHost.Opacity = msgOp;
        DropZoneHost.Visibility = msgOp > 0.02 && _state == IslandState.DropZone
            ? Visibility.Visible
            : Visibility.Collapsed;

        AiAgentCapsuleHost.Opacity = msgOp;
        AiAgentCapsuleHost.Visibility = msgOp > 0.02 && _state == IslandState.AiAgent
            ? Visibility.Visible
            : Visibility.Collapsed;
        AiAgentCapsuleHost.IsHitTestVisible = _state == IslandState.AiAgent && msgOp > 0.5;

        bool showL1Music = _state == IslandState.L1 && _mediaState.IsPlaying && _activeMessage == null && _activeHwAlert == null && !_isOsdVisible && statusOp < 0.25 && msgOp < 0.15;
        L1MusicStrip.Visibility = showL1Music ? Visibility.Visible : Visibility.Collapsed;
        L1MusicStrip.Opacity = showL1Music ? (1.0 - Math.Max(statusOp, msgOp) * 3.5) : 0;
        UpdateL1WaveRunningState(showL1Music);

        bool showL2Ai = _state == IslandState.L2 && !_isOsdVisible && statusOp > 0.25;
        L2AiBar.Visibility = showL2Ai ? Visibility.Visible : Visibility.Collapsed;
        L2AiBar.Opacity = showL2Ai ? Math.Clamp((statusOp - 0.2) / 0.8, 0, 1) : 0;

        bool showL2Media = _state == IslandState.L2 && _mediaState.IsPlaying && !_isOsdVisible;
        L2MediaRow.Visibility = showL2Media && statusOp > 0.2 ? Visibility.Visible : Visibility.Collapsed;
        L2MediaRow.Opacity = showL2Media ? Math.Clamp((statusOp - 0.15) / 0.85, 0, 1) : 0;
    }

    private void OnSpringSettled()
    {
        if (_state == IslandState.L1 && !_isPointerOver && _config.Current.ThemeMode != GlassThemeMode.PureBlack)
            _backdropTimer.Interval = TimeSpan.FromMilliseconds(450);
    }

    private void ComputeAndAnimateState(bool snappy = false)
    {
        UpdateAutoHideVisibility();

        if (_state == IslandState.L3)
        {
            SwitchGlassFilterLayer(expandedMenu: true);
            _backdropTimer.Interval = TimeSpan.FromMilliseconds(220);
            RefreshBackdropNow();
            // Hide L2 status bar when L3 opens — single clean Apple navigation bar at top!
            _spring.SetTargets(L3Width, L3Height, 28, statusOpacity: 0, panelOpacity: 1, messageOpacity: 0, snappy);
            return;
        }

        SwitchGlassFilterLayer(expandedMenu: false);

        if (_state == IslandState.DropZone)
        {
            _spring.SetTargets(DropZoneWidth, DropZoneHeight, 26, statusOpacity: 0, panelOpacity: 0, messageOpacity: 1, snappy: true);
            return;
        }

        if (_state == IslandState.AiAgent)
        {
            _spring.SetTargets(AiAgentWidth, AiAgentHeight, AiAgentHeight * 0.5, statusOpacity: 0, panelOpacity: 0, messageOpacity: 1, snappy: true);
            return;
        }

        if (_state == IslandState.Notification && _activeMessage != null)
        {
            // Light-open dedicated notification capsule (NO status bar!)
            _spring.SetTargets(NotificationWidth, NotificationHeight, NotificationHeight * 0.5, statusOpacity: 0, panelOpacity: 0, messageOpacity: 1, snappy);
            return;
        }

        if (_state == IslandState.HardwareAlert && _activeHwAlert != null)
        {
            _spring.SetTargets(HardwareAlertWidth, HardwareAlertHeight, HardwareAlertHeight * 0.5, statusOpacity: 0, panelOpacity: 0, messageOpacity: 1, snappy: true);
            return;
        }

        if (_isOsdVisible)
        {
            // Dedicated sleek Apple/Win11 compact HUD capsule (280x44, ZERO giant empty box!)
            _spring.SetTargets(OsdCapsuleWidth, OsdCapsuleHeight, OsdCapsuleHeight * 0.5, statusOpacity: 0, panelOpacity: 0, messageOpacity: 0, snappy: true);
            return;
        }

        if (_state == IslandState.L2)
        {
            _backdropTimer.Interval = TimeSpan.FromMilliseconds(250);
            RefreshBackdropNow();
            double targetH = _mediaState.IsPlaying ? L2MediaHeight : L2CompactHeight;
            double radius = targetH <= 56 ? targetH * 0.5 : 22;
            _spring.SetTargets(L2Width, targetH, radius, statusOpacity: 1, panelOpacity: 0, messageOpacity: 0, snappy);
            return;
        }

        // L1 compact pill state
        if (_mediaState.IsPlaying)
        {
            _spring.SetTargets(L1MusicWidth, L1MusicHeight, L1MusicHeight * 0.5, statusOpacity: 0, panelOpacity: 0, messageOpacity: 0, snappy);
        }
        else
        {
            _spring.SetTargets(L1IdleWidth, L1IdleHeight, L1IdleHeight * 0.5, statusOpacity: 0, panelOpacity: 0, messageOpacity: 0, snappy);
        }
    }

    private void OnIslandDragEnterOrOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;

        if (_state != IslandState.DropZone && _state != IslandState.L3)
        {
            _leaveL2Timer.Stop();
            _hwAlertDismissTimer.Stop();
            _messageDismissTimer.Stop();
            _state = IslandState.DropZone;
            ComputeAndAnimateState(snappy: true);
        }
    }

    private void OnIslandDragLeave(object sender, DragEventArgs e)
    {
        if (_state == IslandState.DropZone && !_isAutoFileDragPopped)
        {
            _state = IslandState.L1;
            ComputeAndAnimateState();
            UpdateAutoHideVisibility();
        }
    }

    private void OnIslandDrop(object sender, DragEventArgs e)
    {
        _isAutoFileDragPopped = false;
        _fileDragMissingSinceUtc = DateTime.MinValue;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            int count = _fileShelf.AddFiles(files);
            e.Handled = true;

            if (_state == IslandState.L3)
            {
                if (_currentPanelKey == "暂存") LoadFileShelfPanel();
                else ShowPanelInlineToast($"已暂存 {count} 个文件到暂存架");
            }
            else if (count > 0)
            {
                ShowHardwareMicroAlert(new HardwareAlertEvent(
                    HardwareAlertKind.PowerPluggedIn,
                    "\uE73E",
                    $"已暂存 {count} 个文件",
                    $"暂存架共 {_fileShelf.Count} 项 · 悬停点击暂存图标拖出",
                    Color.FromRgb(48, 209, 88)));
            }
            else if (_state == IslandState.DropZone)
            {
                _state = IslandState.L1;
                ComputeAndAnimateState();
            }
        }
    }

    private void OnFileShelfChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            int count = _fileShelf.Count;
            if (count > 0)
            {
                ShelfCountText.Text = count > 9 ? "9+" : count.ToString();
                ShelfBadge.Visibility = Visibility.Visible;
            }
            else
            {
                ShelfBadge.Visibility = Visibility.Collapsed;
            }
            if (_state == IslandState.L3 && _currentPanelKey == "暂存")
                LoadFileShelfPanel();
        });
    }

    private void OnHardwareAlertRaised(HardwareAlertEvent alert)
    {
        Dispatcher.BeginInvoke(() => ShowHardwareMicroAlert(alert));
    }

    private void ShowHardwareMicroAlert(HardwareAlertEvent alert, double? customDurationSec = null)
    {
        if (_state == IslandState.L3)
        {
            ShowPanelInlineToast($"{alert.Title} · {alert.Subtitle}");
            return;
        }
        // Do not override an active WeChat/QQ notification capsule
        if (_state == IslandState.Notification && _activeMessage != null) return;

        _activeHwAlert = alert;
        HwAlertGlyph.Text = alert.Glyph;
        HwAlertTitle.Text = alert.Title;
        HwAlertSubtitle.Text = alert.Subtitle;

        var accentBrush = Freeze(new SolidColorBrush(alert.AccentColor));
        var badgeBg = Freeze(new SolidColorBrush(Color.FromArgb(44, alert.AccentColor.R, alert.AccentColor.G, alert.AccentColor.B)));
        HwAlertBadge.Background = badgeBg;
        HwAlertGlyph.Foreground = accentBrush;
        HwAlertDot.Fill = accentBrush;

        _leaveL2Timer.Stop();
        _state = IslandState.HardwareAlert;
        ComputeAndAnimateState(snappy: true);

        _hwAlertDismissTimer.Interval = TimeSpan.FromSeconds(customDurationSec.HasValue ? Math.Clamp(customDurationSec.Value, 1.5, 10.0) : 2.1);
        _hwAlertDismissTimer.Stop();
        _hwAlertDismissTimer.Start();
    }

    private async Task<(string Text, bool IsError)> HandleIncomingMcpToolAsync(string toolName, System.Text.Json.JsonElement args)
    {
        switch (toolName)
        {
            case "island_notify":
            {
                string title = args.TryGetProperty("title", out var t) ? (t.GetString() ?? "AI 通知") : "AI 通知";
                string subtitle = args.TryGetProperty("subtitle", out var s) ? (s.GetString() ?? "来自外部 AI 助手") : "来自外部 AI 助手";
                string accentStr = args.TryGetProperty("accent", out var a) ? (a.GetString() ?? "blue").ToLowerInvariant() : "blue";
                double dur = args.TryGetProperty("duration_sec", out var d) && d.TryGetDouble(out double dv) ? Math.Clamp(dv, 2.0, 10.0) : 3.8;

                Color color = accentStr switch
                {
                    "green" => Color.FromRgb(48, 209, 88),
                    "amber" => Color.FromRgb(255, 159, 10),
                    "red" => Color.FromRgb(255, 69, 58),
                    "purple" => Color.FromRgb(167, 139, 250),
                    _ => Color.FromRgb(10, 132, 255)
                };
                string glyph = accentStr switch
                {
                    "green" => "\uE73E",
                    "amber" => "\uE7BA",
                    "red" => "\uE783",
                    "purple" => "\uE734",
                    _ => "\uEA8F"
                };

                await Dispatcher.InvokeAsync(() =>
                {
                    ShowHardwareMicroAlert(new HardwareAlertEvent(HardwareAlertKind.PowerPluggedIn, glyph, title, subtitle, color), customDurationSec: dur);
                });
                return ($"已在灵动岛顶部弹出通知：{title} ({subtitle})", false);
            }

            case "island_live_activity":
            {
                bool active = args.TryGetProperty("active", out var act) && act.ValueKind == System.Text.Json.JsonValueKind.True;
                string title = args.TryGetProperty("title", out var t) ? (t.GetString() ?? "AI 任务进行中") : "AI 任务进行中";
                string status = args.TryGetProperty("status", out var s) ? (s.GetString() ?? "正在处理…") : "正在处理…";

                await Dispatcher.InvokeAsync(() =>
                {
                    if (active)
                    {
                        AiAgentTitleText.Text = title;
                        AiAgentStepText.Text = status;
                        _state = IslandState.AiAgent;
                        UpdateAutoHideVisibility();
                        ComputeAndAnimateState(snappy: true);
                    }
                    else if (_state == IslandState.AiAgent)
                    {
                        _state = IslandState.L1;
                        ComputeAndAnimateState();
                        UpdateAutoHideVisibility();
                    }
                });
                return (active ? $"已更新灵动岛实时活动胶囊：{title} · {status}" : "已关闭灵动岛实时活动胶囊", false);
            }

            case "island_open_panel":
            {
                string panel = args.TryGetProperty("panel", out var p) ? (p.GetString() ?? "AI") : "AI";
                await Dispatcher.InvokeAsync(() => { OpenPanel(panel); Activate(); });
                return ($"已打开灵动岛面板：{panel}", false);
            }

            case "island_media_control":
            {
                string action = (args.TryGetProperty("action", out var a) ? a.GetString() : "status")?.ToLowerInvariant() ?? "status";
                if (action == "play_pause") await _media.TogglePlayPauseAsync();
                else if (action == "next") await _media.NextTrackAsync();
                else if (action == "previous") await _media.PreviousTrackAsync();

                var snap = _media.CurrentSnapshot;
                string info = snap.HasTrack
                    ? $"歌曲：{snap.Title} - {snap.Artist} ({snap.SourceLabel}) | 状态：{(snap.IsPlaying ? "播放中" : "已暂停")}"
                    : "当前未在播放音乐";
                return ($"执行 {action} 完成。{info}", false);
            }

            case "island_stage_files":
            {
                var paths = new List<string>();
                if (args.TryGetProperty("paths", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        string? p = el.GetString();
                        if (!string.IsNullOrWhiteSpace(p)) paths.Add(p);
                    }
                }
                int added = _fileShelf.AddFiles(paths);
                if (added > 0)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        ShowHardwareMicroAlert(new HardwareAlertEvent(
                            HardwareAlertKind.PowerPluggedIn,
                            "\uE8F1",
                            $"AI 已暂存 {added} 个文件",
                            $"暂存架共 {_fileShelf.Count} 项 · 悬停打开即可拖出",
                            Color.FromRgb(10, 132, 255)), customDurationSec: 3.5);
                    });
                }
                return ($"已成功暂存 {added} 个文件（当前暂存架共 {_fileShelf.Count} 项）。", added == 0 && paths.Count > 0);
            }

            case "island_get_status":
            {
                var snap = _media.CurrentSnapshot;
                var summary = new
                {
                    theme = _config.Current.ThemeMode.ToString(),
                    autoHide = _config.Current.AutoHideEnabled,
                    volume = Math.Round(_sysMonitor.GetCurrentVolume()),
                    stagedFiles = _fileShelf.Count,
                    musicPlaying = snap.IsPlaying,
                    musicTitle = snap.HasTrack ? $"{snap.Title} - {snap.Artist}" : "",
                    mcpEndpoint = _mcpServer.EndpointUrl
                };
                return (System.Text.Json.JsonSerializer.Serialize(summary), false);
            }

            case "island_set_theme":
            {
                string themeStr = args.TryGetProperty("theme", out var th) ? (th.GetString() ?? "PureBlack") : "PureBlack";
                GlassThemeMode mode;
                if (themeStr.Equals("PureBlack", StringComparison.OrdinalIgnoreCase))
                    mode = GlassThemeMode.PureBlack;
                else if (themeStr.Equals("Win11Acrylic", StringComparison.OrdinalIgnoreCase) ||
                         themeStr.Equals("Acrylic", StringComparison.OrdinalIgnoreCase) ||
                         themeStr.Equals("LiquidGlass", StringComparison.OrdinalIgnoreCase) ||
                         themeStr.Equals("CrystalGlass", StringComparison.OrdinalIgnoreCase))
                    mode = GlassThemeMode.Win11Acrylic;
                else
                    return ($"不支持的主题：{themeStr}（可选 PureBlack / Win11Acrylic）", true);

                await Dispatcher.InvokeAsync(() =>
                {
                    _config.Current.ThemeMode = mode;
                    _config.Save();
                    ApplyGlassThemeSettings();
                });
                return ($"已切换灵动岛外观为：{mode}", false);
            }

            default:
                return ($"未知工具：{toolName}", true);
        }
    }

    private void DismissHardwareAlert()
    {
        _hwAlertDismissTimer.Stop();
        _activeHwAlert = null;
        if (_state == IslandState.HardwareAlert)
        {
            _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
            ComputeAndAnimateState();
        }
    }

    private void OnIslandMouseEnter()
    {
        _isPointerOver = true;
        _leaveL2Timer.Stop();

        if (_state == IslandState.Notification)
        {
            // Pause auto-retract while hovering the WeChat/QQ notification capsule
            _messageDismissTimer.Stop();
            return;
        }

        if (_state == IslandState.L1)
        {
            _state = IslandState.L2;
            ComputeAndAnimateState();
            _ = RefreshActiveAppsAsync();
        }
    }

    private void OnIslandMouseLeave()
    {
        _isPointerOver = false;
        if (_state == IslandState.Notification)
        {
            double elapsed = (DateTime.UtcNow - _notificationShownAtUtc).TotalSeconds;
            double remain = elapsed < 2.2 ? Math.Max(1.8, 4.0 - elapsed) : 1.4;
            _messageDismissTimer.Interval = TimeSpan.FromSeconds(remain);
            _messageDismissTimer.Stop();
            _messageDismissTimer.Start();
            return;
        }
        if (_state == IslandState.L2 && !_isOsdVisible && !L2AiInput.IsKeyboardFocused)
        {
            _leaveL2Timer.Stop();
            _leaveL2Timer.Start();
        }
    }

    private void TransitionToL1()
    {
        if (_state == IslandState.L3) return;
        if (_activeMessage != null || _isOsdVisible) return;
        _state = IslandState.L1;
        ComputeAndAnimateState();
    }

    private async void OnSystemTick()
    {
        if (_systemTickBusy) return;
        _systemTickBusy = true;
        try
        {
            bool checkFull = _config.Current.FullScreenHide;
            bool sampleNet = !_isFullScreenHidden && (_state != IslandState.L1 || _isPointerOver);
            IntPtr hwnd = _hwnd;

            var (shouldHide, netSpeed) = await Task.Run(() =>
            {
                bool hide = checkFull && _sysMonitor.IsForegroundFullScreen(hwnd);
                string? speed = (!hide && sampleNet) ? _sysMonitor.SampleDownloadSpeed() : null;
                return (hide, speed);
            });

            if (shouldHide && !_isFullScreenHidden)
            {
                _isFullScreenHidden = true;
                Visibility = Visibility.Hidden;
                _backdropTimer.Stop();
                StopAudioVisualizer();
                StopL1WaveAnimation();
            }
            else if (!shouldHide && _isFullScreenHidden)
            {
                _isFullScreenHidden = false;
                Visibility = Visibility.Visible;
                UpdateL1WaveRunningState(_state == IslandState.L1 && _mediaState.IsPlaying && _activeMessage == null && !_isOsdVisible);
                if (_config.Current.ThemeMode != GlassThemeMode.PureBlack)
                {
                    _backdropTimer.Start();
                    RefreshBackdropNow();
                }
            }

            if (_isFullScreenHidden) return;

            if (netSpeed != null && NetSpeedText.Text != netSpeed)
                NetSpeedText.Text = netSpeed;

            if ((_state != IslandState.L1 || _isPointerOver) && (DateTime.UtcNow - _lastAppScanUtc).TotalSeconds >= 4.0)
                _ = RefreshActiveAppsAsync();
        }
        catch { }
        finally
        {
            _systemTickBusy = false;
        }
    }

    private async Task RefreshActiveAppsAsync()
    {
        if (_scanningApps) return;
        _scanningApps = true;
        _lastAppScanUtc = DateTime.UtcNow;
        try
        {
            var apps = await _sysMonitor.GetTopActiveAppsAsync(_hwnd, _config.Current.AppLaunchCounts, maxCount: 3);
            string sig = string.Join("|", apps.Select(a => $"{a.Hwnd}:{a.Name}"));
            if (sig == _lastAppsSignature) return;
            _lastAppsSignature = sig;
            _activeApps = apps;
            WindowIconsHost.Children.Clear();
            foreach (var app in apps)
            {
                var img = new Image { Width = 17, Height = 17, Source = app.Icon, Stretch = Stretch.Uniform };
                var btn = new Button
                {
                    Style = (Style)FindResource("StatusIconButtonStyle"),
                    Width = 26,
                    Height = 26,
                    Margin = new Thickness(2, 0, 2, 0),
                    Content = img,
                    ToolTip = app.Name
                };
                var captured = app;
                btn.Click += (_, _) => LaunchOrFocusApp(captured);
                WindowIconsHost.Children.Add(btn);
            }
        }
        catch { }
        finally { _scanningApps = false; }
    }

    private void LaunchOrFocusApp(ActiveAppItem app)
    {
        _config.IncrementAppLaunch(app.Name);
        if (app.Hwnd != IntPtr.Zero)
        {
            SystemMonitorService.ActivateWindow(app.Hwnd);
        }
        else if (!string.IsNullOrEmpty(app.Path))
        {
            try { Process.Start(new ProcessStartInfo(app.Path) { UseShellExecute = true }); } catch { }
        }
    }

    private void OnSystemVolumeChanged(double volume)
    {
        Dispatcher.BeginInvoke(() => ShowOsd($"音量 {volume:F0}%", volume));
    }

    private void ShowOsd(string text, double? progressPercent = null)
    {
        if (_state == IslandState.L3)
        {
            ShowPanelInlineToast(text);
            return;
        }

        _isOsdVisible = true;
        if (progressPercent.HasValue)
        {
            double pct = Math.Clamp(progressPercent.Value, 0, 100);
            OsdIconText.Text = pct <= 0.5 ? "\uE74F" : pct < 34 ? "\uE993" : pct < 67 ? "\uE994" : "\uE995";
            OsdProgressHost.Visibility = Visibility.Visible;
            OsdBannerText.Visibility = Visibility.Collapsed;
            OsdPercentText.Visibility = Visibility.Visible;
            OsdPercentText.Text = $"{pct:F0}%";
            OsdProgressFill.Width = Math.Max(pct > 0 ? 5 : 0, 174.0 * (pct / 100.0));
        }
        else
        {
            OsdIconText.Text = "\uE946";
            OsdProgressHost.Visibility = Visibility.Collapsed;
            OsdPercentText.Visibility = Visibility.Collapsed;
            OsdBannerText.Visibility = Visibility.Visible;
            OsdBannerText.Text = text;
        }

        OsdBanner.Visibility = Visibility.Visible;
        OsdBanner.Opacity = 1;
        UpdateAutoHideVisibility();
        ComputeAndAnimateState(snappy: true);
        _osdDismissTimer.Stop();
        _osdDismissTimer.Start();
    }

    private void HideOsd()
    {
        _osdDismissTimer.Stop();
        _isOsdVisible = false;
        OsdBanner.Opacity = 0;
        OsdBanner.Visibility = Visibility.Collapsed;

        UpdateAutoHideVisibility();
        if (_state == IslandState.L2 && !_isPointerOver && _activeMessage == null)
            TransitionToL1();
        else
            ComputeAndAnimateState();
    }

    private void ShowPanelInlineToast(string text)
    {
        PanelInlineToastText.Text = text;
        PanelInlineToast.Visibility = Visibility.Visible;
        _panelToastTimer.Stop();
        _panelToastTimer.Start();
    }

    // Dedicated light-open WeChat / QQ / System notification capsule with burst merging & privacy-safe text
    private void OnIslandMessageArrived(IslandMessage msg)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_state == IslandState.L3)
            {
                if (_currentPanelKey == "消息") _ = LoadMessagesPanelAsync();
                else
                {
                    string toastSummary = msg.Source == IslandMessageSource.WeChat
                        ? $"{msg.Sender} 发来一条微信消息"
                        : msg.Source == IslandMessageSource.QQ
                            ? $"{msg.Sender} 发来一条 QQ 消息"
                            : $"[{msg.AppName}] {msg.Sender}";
                    ShowPanelInlineToast(toastSummary);
                }
                return;
            }

            // Smart burst merging: increment count if same source & sender while notification capsule is already open
            bool sameSenderBurst = _state == IslandState.Notification &&
                                   _activeMessage != null &&
                                   _activeMessage.Source == msg.Source &&
                                   string.Equals(_activeMessage.Sender, msg.Sender, StringComparison.Ordinal);

            _activeMessageBurstCount = sameSenderBurst ? _activeMessageBurstCount + 1 : 1;
            _activeMessage = msg;

            // Strict privacy mode for WeChat & QQ: show ONLY sender + count/type, never chat body!
            string line1 = string.IsNullOrWhiteSpace(msg.Sender) ? msg.AppName : msg.Sender;
            string line2 = msg.Source switch
            {
                IslandMessageSource.WeChat => string.Equals(line1, "微信", StringComparison.Ordinal)
                    ? (_activeMessageBurstCount > 1 ? $"收到 {_activeMessageBurstCount} 条新的微信消息" : "收到一条新的微信消息")
                    : (_activeMessageBurstCount > 1 ? $"发来 {_activeMessageBurstCount} 条微信消息" : "发来一条微信消息"),
                IslandMessageSource.QQ => string.Equals(line1, "QQ", StringComparison.Ordinal)
                    ? (_activeMessageBurstCount > 1 ? $"收到 {_activeMessageBurstCount} 条新的 QQ 消息" : "收到一条新的 QQ 消息")
                    : (_activeMessageBurstCount > 1 ? $"发来 {_activeMessageBurstCount} 条 QQ 消息" : "发来一条 QQ 消息"),
                _ => string.IsNullOrWhiteSpace(msg.Preview) ? $"{msg.AppName} 新通知" : msg.Preview
            };

            MessageSenderText.Text = line1;
            MessagePreviewText.Text = line2;

            var brandBrush = msg.Source switch
            {
                IslandMessageSource.WeChat => BrushWeChat,
                IslandMessageSource.QQ => BrushQQ,
                _ => BrushAccent
            };
            MessageBrandBadge.Background = brandBrush;
            MessagePulseDot.Fill = brandBrush;

            WeChatVectorIcon.Visibility = Visibility.Collapsed;
            MessageBrandGlyph.Visibility = Visibility.Collapsed;
            MessageAppIcon.Visibility = Visibility.Collapsed;

            if (msg.Source == IslandMessageSource.WeChat)
            {
                WeChatVectorIcon.Visibility = Visibility.Visible;
            }
            else if (msg.Source == IslandMessageSource.QQ)
            {
                MessageBrandGlyph.Text = "QQ";
                MessageBrandGlyph.FontSize = 12.5;
                MessageBrandGlyph.Visibility = Visibility.Visible;
            }
            else if (msg.Icon != null)
            {
                MessageAppIcon.Source = msg.Icon;
                MessageAppIcon.Visibility = Visibility.Visible;
            }
            else
            {
                MessageBrandGlyph.Text = "\uEA8F";
                MessageBrandGlyph.FontFamily = new FontFamily("Segoe MDL2 Assets");
                MessageBrandGlyph.FontSize = 15;
                MessageBrandGlyph.Visibility = Visibility.Visible;
            }

            if (msg.Source == IslandMessageSource.QQ)
                MessageBrandGlyph.FontFamily = new FontFamily("Microsoft YaHei UI");

            _leaveL2Timer.Stop();
            _notificationShownAtUtc = DateTime.UtcNow;
            _state = IslandState.Notification;
            ComputeAndAnimateState(snappy: true);

            // Quietly retract after 4 seconds (no visible countdown UI; paused if user hovers)
            _messageDismissTimer.Interval = TimeSpan.FromSeconds(4.0);
            _messageDismissTimer.Stop();
            _messageDismissTimer.Start();
        });
    }

    private void FocusActiveMessageAndDismiss()
    {
        var msg = _activeMessage;
        DismissActiveMessage();
        if (msg == null) return;

        if (msg.Source is IslandMessageSource.WeChat or IslandMessageSource.QQ)
            MessageIslandService.FocusSourceApp(msg.Source);
        else
            OpenPanel("消息");
    }

    private void DismissActiveMessage()
    {
        _messageDismissTimer.Stop();
        _activeMessage = null;
        _activeMessageBurstCount = 0;

        if (_state == IslandState.Notification)
        {
            _state = IslandState.L1;
            ComputeAndAnimateState();
        }
    }

    private void OnNotificationBadgeChanged(int count)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (count > 0)
            {
                NotificationCountText.Text = count > 99 ? "99+" : count.ToString();
                NotificationBadge.Visibility = Visibility.Visible;
            }
            else
            {
                NotificationBadge.Visibility = Visibility.Collapsed;
            }
        });
    }

    // Music state & lyric synchronization
    private void OnMediaStateChanged(MediaStateSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool playChanged = _mediaState.IsPlaying != snapshot.IsPlaying;
            bool trackChanged = _mediaState.Title != snapshot.Title || _mediaState.Artist != snapshot.Artist || !ReferenceEquals(_mediaState.AlbumArt, snapshot.AlbumArt);
            _mediaState = snapshot;

            MusicPlayingDot.Visibility = snapshot.IsPlaying ? Visibility.Visible : Visibility.Collapsed;
            MiniPlayPauseGlyph.Text = snapshot.IsPlaying ? "\uE769" : "\uE768";
            if (_musicPlayGlyph != null) _musicPlayGlyph.Text = snapshot.IsPlaying ? "\uE769" : "\uE768";

            L2MediaSourceText.Text = snapshot.SourceLabel;
            L2MediaSubText.Text = string.IsNullOrWhiteSpace(snapshot.Artist)
                ? snapshot.SourceLabel
                : $"{snapshot.Artist} · {snapshot.SourceLabel}";

            if (snapshot.AlbumArt != null)
            {
                L1CoverImage.Source = snapshot.AlbumArt;
                L1CoverImage.Visibility = Visibility.Visible;
                L1CoverFallback.Visibility = Visibility.Collapsed;
                L2CoverImage.Source = snapshot.AlbumArt;
                L2CoverImage.Visibility = Visibility.Visible;
                L2CoverFallback.Visibility = Visibility.Collapsed;
                if (trackChanged) ApplyWaveformPaletteFromCover(snapshot.AlbumArt, snapshot.SourceKind);
            }
            else
            {
                L1CoverImage.Visibility = Visibility.Collapsed;
                L1CoverFallback.Visibility = Visibility.Visible;
                L2CoverImage.Visibility = Visibility.Collapsed;
                L2CoverFallback.Visibility = Visibility.Visible;
                if (trackChanged) ApplyWaveformPaletteFromCover(null, snapshot.SourceKind);
            }

            if (snapshot.IsPlaying)
            {
                if (!_lyricTimer.IsEnabled) _lyricTimer.Start();
            }
            else
            {
                _lyricTimer.Stop();
                StopAudioVisualizer();
                StopL1WaveAnimation();
            }

            UpdateCompactLyricDisplay();

            if (playChanged && _state != IslandState.L3)
                ComputeAndAnimateState();
            UpdateL1WaveRunningState(_state == IslandState.L1 && snapshot.IsPlaying && _activeMessage == null && !_isOsdVisible);

            if (trackChanged && _state == IslandState.L3 && _currentPanelKey == "音乐")
                LoadMusicPanel();
        });
    }

    private void OnLyricsChanged(IReadOnlyList<(TimeSpan Time, string Text)> lyrics)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _currentLyricIndex = -1;
            UpdateCompactLyricDisplay();
            if (_state == IslandState.L3 && _currentPanelKey == "音乐")
                LoadMusicPanel();
        });
    }

    private void UpdateCompactLyricDisplay()
    {
        var lyrics = _media.CurrentLyrics;
        string? lyricLine = (_currentLyricIndex >= 0 && _currentLyricIndex < lyrics.Count)
            ? lyrics[_currentLyricIndex].Text?.Trim()
            : null;

        // Skip noisy LRC credit metadata lines ("作曲 :", "作词 :", "编曲 :", "制作人 :") in favor of the actual song title
        if (!string.IsNullOrEmpty(lyricLine) &&
            (lyricLine.StartsWith("作曲", StringComparison.Ordinal) ||
             lyricLine.StartsWith("作词", StringComparison.Ordinal) ||
             lyricLine.StartsWith("编曲", StringComparison.Ordinal) ||
             lyricLine.StartsWith("制作人", StringComparison.Ordinal) ||
             lyricLine.StartsWith("录音", StringComparison.Ordinal) ||
             lyricLine.StartsWith("混音", StringComparison.Ordinal)))
        {
            lyricLine = null;
        }

        string fallbackTitle = !string.IsNullOrWhiteSpace(_mediaState.Title)
            ? _mediaState.Title
            : "等待播放";

        string l1Next = !string.IsNullOrEmpty(lyricLine)
            ? lyricLine
            : (string.IsNullOrWhiteSpace(_mediaState.Artist) ? fallbackTitle : $"{fallbackTitle} · {_mediaState.Artist}");
        string l2Next = !string.IsNullOrEmpty(lyricLine) ? lyricLine : fallbackTitle;

        AnimateLyricTextChange(L1LyricText, L1LyricSlide, l1Next);
        AnimateLyricTextChange(L2LyricText, L2LyricSlide, l2Next);
    }

    /// <summary>
    /// Apple Music / iOS Dynamic Island smooth cross-slide-fade lyric transition:
    /// outgoing text glides up -7px while fading out (105ms), incoming text rises from +9px into place (240ms).
    /// </summary>
    private static void AnimateLyricTextChange(TextBlock target, TranslateTransform slide, string nextText)
    {
        if (string.Equals(target.Text, nextText, StringComparison.Ordinal)) return;

        // First populate without unnecessary fade-out delay
        if (string.IsNullOrEmpty(target.Text) || target.Text == "等待播放")
        {
            target.Text = nextText;
            slide.BeginAnimation(TranslateTransform.YProperty, null);
            target.BeginAnimation(OpacityProperty, null);
            slide.Y = 0;
            target.Opacity = 1;
            return;
        }

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        var outFade = new DoubleAnimation(target.Opacity, 0.0, TimeSpan.FromMilliseconds(105)) { EasingFunction = easeIn };
        var outSlide = new DoubleAnimation(slide.Y, -7.0, TimeSpan.FromMilliseconds(105)) { EasingFunction = easeIn };

        outFade.Completed += (_, _) =>
        {
            target.Text = nextText;
            var inFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = easeOut };
            var inSlide = new DoubleAnimation(9.0, 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = easeOut };
            target.BeginAnimation(OpacityProperty, inFade);
            slide.BeginAnimation(TranslateTransform.YProperty, inSlide);
        };

        target.BeginAnimation(OpacityProperty, outFade);
        slide.BeginAnimation(TranslateTransform.YProperty, outSlide);
    }

    private void UpdateL1WaveRunningState(bool shouldRun)
    {
        if (shouldRun && !_isFullScreenHidden)
        {
            if (!_l1WaveRunning)
            {
                _l1WaveRunning = true;
                CompositionTarget.Rendering += OnL1WaveFrame;
            }
        }
        else
        {
            StopL1WaveAnimation();
        }
    }

    private void StopL1WaveAnimation()
    {
        if (!_l1WaveRunning) return;
        _l1WaveRunning = false;
        CompositionTarget.Rendering -= OnL1WaveFrame;
    }

    // 60fps silky center-symmetric GPU ScaleTransform waveform (zero Measure/Arrange)
    private void OnL1WaveFrame(object? sender, EventArgs e)
    {
        if (!_mediaState.IsPlaying || _state != IslandState.L1 || L1MusicStrip.Visibility != Visibility.Visible)
        {
            StopL1WaveAnimation();
            return;
        }

        double t = (Stopwatch.GetTimestamp() - _l1WaveStartTicks) / (double)Stopwatch.Frequency;
        WaveScale1.ScaleY = 0.22 + 0.44 * (0.5 + 0.5 * Math.Sin(t * 4.8 + 0.0) * Math.Cos(t * 1.9 + 0.3));
        WaveScale2.ScaleY = 0.32 + 0.58 * (0.5 + 0.5 * Math.Sin(t * 5.6 + 1.1) * Math.Cos(t * 2.3 + 0.8));
        WaveScale3.ScaleY = 0.38 + 0.62 * (0.5 + 0.5 * Math.Sin(t * 6.2 + 2.2) * Math.Cos(t * 2.7 + 1.4));
        WaveScale4.ScaleY = 0.30 + 0.56 * (0.5 + 0.5 * Math.Sin(t * 5.3 + 3.4) * Math.Cos(t * 2.1 + 2.0));
        WaveScale5.ScaleY = 0.22 + 0.42 * (0.5 + 0.5 * Math.Sin(t * 4.5 + 4.5) * Math.Cos(t * 1.8 + 2.7));
    }

    private void ApplyWaveformPaletteFromCover(System.Windows.Media.Imaging.BitmapSource? cover, MediaSourceKind source)
    {
        Color accent = source switch
        {
            MediaSourceKind.QQMusic => Color.FromRgb(48, 209, 88),
            MediaSourceKind.NetEase => Color.FromRgb(255, 69, 96),
            _ => Color.FromRgb(124, 156, 255)
        };

        if (cover != null)
        {
            try
            {
                var scaled = new System.Windows.Media.Imaging.TransformedBitmap(cover, new ScaleTransform(8.0 / Math.Max(1, cover.PixelWidth), 8.0 / Math.Max(1, cover.PixelHeight)));
                int w = Math.Max(1, scaled.PixelWidth);
                int h = Math.Max(1, scaled.PixelHeight);
                int stride = w * 4;
                byte[] px = new byte[stride * h];
                var conv = new System.Windows.Media.Imaging.FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
                conv.CopyPixels(px, stride, 0);

                double bestScore = -1;
                Color best = accent;
                for (int i = 0; i + 3 < px.Length; i += 4)
                {
                    byte b = px[i], g = px[i + 1], r = px[i + 2];
                    int max = Math.Max(r, Math.Max(g, b));
                    int min = Math.Min(r, Math.Min(g, b));
                    double luma = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                    double sat = max > 0 ? (max - min) / (double)max : 0;
                    double score = sat * 2.0 + (luma is > 0.25 and < 0.85 ? 0.8 : 0.1);
                    if (score > bestScore && max > 80)
                    {
                        bestScore = score;
                        // Ensure vivid readability on pure black background
                        double boost = max < 170 ? 200.0 / Math.Max(1, max) : 1.0;
                        best = Color.FromRgb(
                            (byte)Math.Clamp((int)(r * boost), 90, 255),
                            (byte)Math.Clamp((int)(g * boost), 90, 255),
                            (byte)Math.Clamp((int)(b * boost), 90, 255));
                    }
                }
                accent = best;
            }
            catch { }
        }

        Color Mix(Color a, Color b, double t) => Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));

        Color lighter = Mix(accent, Colors.White, 0.35);
        _currentAlbumAccent = accent;
        WaveBar1.Background = Freeze(new SolidColorBrush(Mix(accent, lighter, 0.15)));
        WaveBar2.Background = Freeze(new SolidColorBrush(Mix(accent, lighter, 0.45)));
        WaveBar3.Background = Freeze(new SolidColorBrush(lighter));
        WaveBar4.Background = Freeze(new SolidColorBrush(Mix(accent, lighter, 0.45)));
        WaveBar5.Background = Freeze(new SolidColorBrush(Mix(accent, lighter, 0.15)));
    }

    private void UpdateLyricAndWave()
    {
        if (!_mediaState.IsPlaying) return;

        TimeSpan pos = _media.CurrentPosition;

        if (_state == IslandState.L3 && _currentPanelKey == "音乐" && _musicProgressBar != null && _mediaState.Duration.TotalSeconds > 0)
        {
            _musicProgressBar.Value = Math.Clamp(pos.TotalSeconds / _mediaState.Duration.TotalSeconds * 100.0, 0, 100);
            if (_musicTimeText != null)
                _musicTimeText.Text = $"{pos:mm\\:ss} / {_mediaState.Duration:mm\\:ss}";
        }

        if (!_mediaState.HasTimeline) return;

        var lyrics = _media.CurrentLyrics;
        if (lyrics.Count == 0) return;

        int idx = LyricsService.FindActiveLyricIndex(lyrics, pos);
        if (idx == _currentLyricIndex || idx < 0) return;

        _currentLyricIndex = idx;
        UpdateCompactLyricDisplay();

        if (_state == IslandState.L3 && _currentPanelKey == "音乐" && _lyricStack != null)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            for (int i = 0; i < _lyricStack.Children.Count; i++)
            {
                if (_lyricStack.Children[i] is TextBlock tb)
                {
                    bool active = i == idx;
                    tb.Foreground = active ? BrushTextPrimary : BrushTextSecondary;
                    tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                    tb.BeginAnimation(OpacityProperty, new DoubleAnimation(active ? 1.0 : 0.42, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });

                    if (tb.RenderTransform is ScaleTransform sc)
                    {
                        double targetScale = active ? 1.08 : 0.96;
                        sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
                        sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
                    }

                    if (active && _lyricScroll != null)
                    {
                        try
                        {
                            double y = tb.TranslatePoint(new Point(0, 0), _lyricStack).Y;
                            SmoothScrollLyricsTo(Math.Max(0, y - 42));
                        }
                        catch { }
                    }
                }
            }
        }
    }

    private DispatcherTimer? _lyricScrollAnimTimer;
    private double _lyricScrollTargetOffset;

    private void SmoothScrollLyricsTo(double targetOffset)
    {
        _lyricScrollTargetOffset = targetOffset;
        if (_lyricScrollAnimTimer == null)
        {
            _lyricScrollAnimTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
            _lyricScrollAnimTimer.Tick += (_, _) =>
            {
                if (_lyricScroll == null || _state != IslandState.L3 || _currentPanelKey != "音乐")
                {
                    _lyricScrollAnimTimer.Stop();
                    return;
                }
                double cur = _lyricScroll.VerticalOffset;
                double diff = _lyricScrollTargetOffset - cur;
                if (Math.Abs(diff) < 0.8)
                {
                    _lyricScroll.ScrollToVerticalOffset(_lyricScrollTargetOffset);
                    _lyricScrollAnimTimer.Stop();
                }
                else
                {
                    _lyricScroll.ScrollToVerticalOffset(cur + diff * 0.22);
                }
            };
        }
        if (!_lyricScrollAnimTimer.IsEnabled) _lyricScrollAnimTimer.Start();
    }

    private void UpdateClock()
    {
        if (_isPomoRunning) return;
        string now = DateTime.Now.ToString("HH:mm");
        if (TimeText.Text != now) TimeText.Text = now;
        if (IdleTimeText.Text != now) IdleTimeText.Text = now;
    }

    private void StartPomodoro(int minutes)
    {
        _isPomoRunning = true;
        _pomoEndTime = DateTime.Now.AddMinutes(minutes);
        string label = $"{minutes:00}:00";
        TimeText.Text = label;
        IdleTimeText.Text = label;
        _pomoTimer.Start();
    }

    private void UpdatePomodoro()
    {
        var remain = _pomoEndTime - DateTime.Now;
        if (remain.TotalSeconds <= 0)
        {
            _isPomoRunning = false;
            _pomoTimer.Stop();
            UpdateClock();
            ShowOsd("专注计时完成");
        }
        else
        {
            string label = $"{remain.Minutes:00}:{remain.Seconds:00}";
            TimeText.Text = label;
            IdleTimeText.Text = label;
        }
    }

    private void InitTrayIcon()
    {
        Drawing.Icon? icon = null;
        try
        {
            string exePath = Environment.ProcessPath ?? "";
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                icon = Drawing.Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = icon ?? Drawing.SystemIcons.Application,
            Text = "Windows Island 液态玻璃灵动岛",
            Visible = true
        };

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开控制中心", null, (_, _) => Dispatcher.BeginInvoke(() => OpenPanel("控制")));
        menu.Items.Add("外观与设置", null, (_, _) => Dispatcher.BeginInvoke(() => OpenPanel("设置")));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出 Island", null, (_, _) => Dispatcher.BeginInvoke(() => Application.Current.Shutdown()));
        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(() => OpenPanel("快捷"));
    }
}
