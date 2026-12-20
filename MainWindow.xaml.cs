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
    private const double L1IdleWidth = 164;
    private const double L1IdleHeight = 30;
    private const double L1LiveWidth = 272;
    private const double L1LiveHeight = 34;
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
    private const double ApprovalWidth = 396;
    private const double ApprovalHeight = 70;
    private const double OtpWidth = 378;
    private const double OtpHeight = 58;
    private const double SmartClipWidth = 360;
    private const double SmartClipHeight = 54;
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
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const uint GUI_INMOVESIZE = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT_WIN { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT_WIN rcCaret;
    }

    private enum IslandState { L1, Notification, HardwareAlert, DropZone, AiAgent, Approval, Otp, SmartClip, L2, L3 }

    // Core modular services
    private readonly ConfigService _config = new();
    private readonly IconCacheService _iconCache = new();
    private readonly SystemMonitorService _sysMonitor;
    private readonly FileShelfService _fileShelf;
    private readonly HardwareAlertService _hwAlerts = new();
    private readonly AiAssistantService _ai = new();
    private readonly McpClientService _mcp = new();
    private readonly IslandMcpServerService _mcpServer;
    private readonly MediaCoordinator _media = new();
    private readonly MessageIslandService _messages = new();
    private readonly MailMonitorService _mailMonitor = new();
    private readonly PrivacyMonitorService _privacyMonitor = new();
    private readonly DownloadMonitorService _downloadMonitor = new();
    private readonly BackdropCaptureService _backdropCapture = new();

    // Win11 Fluent Acrylic rendering & spring animation
    private readonly RectangleGeometry _glassClip = new();
    private readonly RectangleGeometry _contentClip = new();
    private readonly IslandSpringEngine _spring;
    private bool _usingPanelDisplacementMap;
    private double _smoothedBackdropLuma = 0.25;

    // Timers (strictly demand-driven to keep idle CPU < 1%)
    private readonly DispatcherTimer _enterL2Timer;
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
    private readonly DispatcherTimer _otpDismissTimer;
    private readonly DispatcherTimer _smartClipDismissTimer;
    private readonly DispatcherTimer _otpClipClearTimer;

    // Unified modern icon font (Windows equivalent of SF Symbols) & Apple HIG Dark Mode semantic tokens
    private static readonly FontFamily IconFontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly SolidColorBrush BrushTextPrimary = Freeze(new SolidColorBrush(Color.FromRgb(245, 245, 247)));
    private static readonly SolidColorBrush BrushTextSecondary = Freeze(new SolidColorBrush(Color.FromRgb(174, 174, 182))); // rgba(235,235,245,0.66) -> 7.5:1 on #1C1C1E
    private static readonly SolidColorBrush BrushCardBg = Freeze(new SolidColorBrush(Color.FromArgb(216, 28, 28, 30)));      // Apple secondarySystemGroupedBackground dark
    private static readonly SolidColorBrush BrushCardBorder = Freeze(new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)));
    private static readonly SolidColorBrush BrushHoverBg = Freeze(new SolidColorBrush(Color.FromArgb(46, 120, 120, 128)));  // Apple fill-2 dark
    private static readonly SolidColorBrush BrushAccent = Freeze(new SolidColorBrush(Color.FromRgb(10, 132, 255)));         // Apple systemBlue dark (focus, icons, radio states)
    private static readonly SolidColorBrush BrushAccentFill = Freeze(new SolidColorBrush(Color.FromRgb(9, 116, 223)));      // Prominent CTA fill (4.71:1 with #FFFFFF)
    private static readonly SolidColorBrush BrushAccentText = Freeze(new SolidColorBrush(Color.FromRgb(110, 178, 255)));    // High-legibility blue label/badge text (8.2:1 on #1C1C1E)
    private static readonly SolidColorBrush BrushWeChat = Freeze(new SolidColorBrush(Color.FromRgb(7, 193, 96)));
    private static readonly SolidColorBrush BrushQQ = Freeze(new SolidColorBrush(Color.FromRgb(18, 183, 245)));
    private static readonly SolidColorBrush BrushDanger = Freeze(new SolidColorBrush(Color.FromRgb(255, 69, 58)));          // Apple systemRed dark
    private static readonly SolidColorBrush BrushDangerFill = Freeze(new SolidColorBrush(Color.FromRgb(215, 46, 37)));      // Destructive fill (5.1:1 with #FFFFFF)
    private static readonly SolidColorBrush BrushNavSelected = Freeze(new SolidColorBrush(Color.FromArgb(52, 255, 255, 255)));
    private static readonly SolidColorBrush BrushSegmentActiveBorder = Freeze(new SolidColorBrush(Color.FromArgb(52, 255, 255, 255)));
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
    private bool _suppressHoverUntilLeave;
    private bool _isPanelPinned;
    private bool _isFullScreenHidden;
    private bool _isAutoHidden;
    private bool _sessionSnoozed;
    private bool _hotKeyRegistered;
    private bool _isShellDragTracking;
    private bool _isShellDragging;
    private int _dragStartScreenX;
    private double _dragStartOffsetPx;
    private int _unreadNotificationCount;
    private DateTime _lastWeatherFetchUtc = DateTime.MinValue;
    private string _lastTranslationSource = "";
    private string _lastTranslationResult = "";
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
    private TaskCompletionSource<(string Decision, string Reason)>? _externalApprovalTcs;
    private string _externalApprovalSource = "Antigravity";
    private MailMessageItem? _activeOtpMail;
    private string _lastAutoCopiedOtp = "";
    private SmartClipboardSuggestion? _activeSmartClip;
    private string _ignoreNextClipboardText = "";
    private PrivacyIndicatorState _privacyState = new(false, false, false, "");
    private ActiveDownloadSnapshot _downloadState = new(false, "", 0, 0, "");
    private bool _isOsdVisible;
    private WeatherInfo _currentWeather = new();
    private readonly List<string> _clipboardHistory = new();
    private bool _systemTickBusy;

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

        _sysMonitor = new SystemMonitorService();
        _fileShelf = new FileShelfService(_iconCache);
        _mcpServer = new IslandMcpServerService(HandleIncomingMcpToolAsync, HandleIncomingApprovalRequestAsync);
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

        _enterL2Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Clamp(_config.Current.HoverDelayMs, 0, 400)) };
        _enterL2Timer.Tick += (_, _) =>
        {
            _enterL2Timer.Stop();
            if (_isPointerOver && !_suppressHoverUntilLeave && !_isShellDragging && _state == IslandState.L1)
            {
                _state = IslandState.L2;
                ComputeAndAnimateState();
            }
        };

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

        _otpDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _otpDismissTimer.Tick += (_, _) => DismissOtpCapsule();

        _smartClipDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.8) };
        _smartClipDismissTimer.Tick += (_, _) => DismissSmartClipCapsule();

        _otpClipClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _otpClipClearTimer.Tick += (_, _) =>
        {
            _otpClipClearTimer.Stop();
            try
            {
                if (!string.IsNullOrEmpty(_lastAutoCopiedOtp) && Clipboard.ContainsText() &&
                    string.Equals(Clipboard.GetText().Trim(), _lastAutoCopiedOtp, StringComparison.Ordinal))
                {
                    _ignoreNextClipboardText = "";
                    Clipboard.Clear();
                }
            }
            catch { }
            _lastAutoCopiedOtp = "";
        };

        InitLiquidGlassPipeline();

        Loaded += OnWindowLoaded;
        Deactivated += (_, _) =>
        {
            if (SystemMonitorService.IsScreenshotToolForeground())
                return; // Keep Island open & visible when user invokes Win+Shift+S / WeChat / QQ / Snipaste screenshot!

            if (_state == IslandState.L3 && !_isPointerOver && !_isPanelPinned && !_aiIsStreaming && _pendingApprovalTcs == null)
                ClosePanel();
            else if (_state == IslandState.L2 && !_isPointerOver && !L2AiInput.IsKeyboardFocused)
                TransitionToL1();
            else if (_state == IslandState.L1 && _isPointerOver)
            {
                // Another app (e.g. WeChat/QQ popped up on click) took focus and WPF missed MouseLeave;
                // reset stale pointer state so Auto-Hide retracts cleanly without needing a manual re-hover.
                _isPointerOver = false;
                UpdateAutoHideVisibility();
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
            {
                OpenPanel("设置");
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                if (_aiIsStreaming || _pendingApprovalTcs != null || _state == IslandState.AiAgent)
                {
                    CancelActiveAiRun();
                    e.Handled = true;
                }
                else if (_state == IslandState.L3)
                {
                    ClosePanel(forceToL1: true);
                    e.Handled = true;
                }
                else if (_state == IslandState.L2)
                {
                    _suppressHoverUntilLeave = _isPointerOver;
                    _enterL2Timer.Stop();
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
        // Respect user's HideFromCapture setting even in Win11Acrylic mode!
        // When HideFromCapture == false, keep WDA_NONE at rest so screenshots/OBS capture the Island cleanly,
        // and only exclude transiently for 1 DWM frame (~10ms, zero monitor flicker) during backdrop snapshots.
        if (_hwnd != IntPtr.Zero)
            _backdropCapture.SetCaptureExclusion(_hwnd, cfg.HideFromCapture);

        if (_backdropTimer != null)
            _backdropTimer.Interval = TimeSpan.FromMilliseconds(cfg.HideFromCapture ? 320 : 1600);

        bool acrylicActive = isAcrylic && _backdropCapture.IsExclusionSupported;

        if (acrylicActive)
        {
            // Authentic Win11 Fluent Dark Acrylic: smooth Gaussian blur (ZERO refraction warp) + adaptive luminosity tint + micro-grain noise + 1px elevation rim
            LiquidGlassFilterLayer.Visibility = Visibility.Visible;
            LiquidGlassFilterLayer.Effect = null;
            FallbackBaseLayer.Background = Freeze(new SolidColorBrush(Color.FromArgb(215, 24, 25, 29)));
            AcrylicNoiseLayer.Opacity = 0.036;
            TopSheenOverlay.Opacity = 1.0;
            ApplyAdaptiveGlassReadability(_smoothedBackdropLuma, immediate: true);
            InnerShadowBorder.Opacity = 0.55;
            SpecularRimBorder.BorderBrush = LiquidGlassRimBrush;
            RimOverlayLayer.Opacity = 1.0;
        }
        else // PureBlack: authentic macOS / iPhone pitch black Dynamic Island with Live Activity tinted keyline
        {
            LiquidGlassFilterLayer.Visibility = Visibility.Collapsed;
            LiquidGlassFilterLayer.Effect = null;
            FallbackBaseLayer.Background = Freeze(new SolidColorBrush(Color.FromRgb(7, 7, 9)));
            GlassTintScrim.Opacity = 0;
            AcrylicNoiseLayer.Opacity = 0;
            TopSheenOverlay.Opacity = 0.62;
            InnerShadowBorder.Opacity = 0;
            RimOverlayLayer.Opacity = 1.0;
            UpdateDynamicKeyline();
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

    /// <summary>
    /// Apple HIG Live Activities › Choosing colors:
    /// Subtly tint the Dynamic Island's 1px keyline in PureBlack mode to harmonize with the active Live Activity
    /// (album cover accent, WeChat/QQ notification, AI Computer Use, or hardware alert).
    /// </summary>
    private void UpdateDynamicKeyline()
    {
        if (_config.Current.ThemeMode == GlassThemeMode.Win11Acrylic && _backdropCapture.IsExclusionSupported)
        {
            SpecularRimBorder.BorderBrush = LiquidGlassRimBrush;
            return;
        }

        Color? tint = null;
        if (_state == IslandState.Approval)
            tint = Color.FromRgb(255, 159, 10);
        else if (_state == IslandState.Otp)
            tint = Color.FromRgb(10, 132, 255);
        else if (_state == IslandState.SmartClip && _activeSmartClip != null)
            tint = _activeSmartClip.AccentColor;
        else if (_state == IslandState.AiAgent)
            tint = Color.FromRgb(10, 132, 255);
        else if (_state == IslandState.Notification && _activeMessage != null)
            tint = _activeMessage.Source switch
            {
                IslandMessageSource.WeChat => Color.FromRgb(7, 193, 96),
                IslandMessageSource.QQ => Color.FromRgb(18, 183, 245),
                _ => null
            };
        else if (_state == IslandState.HardwareAlert && _activeHwAlert != null)
            tint = _activeHwAlert.AccentColor;
        else if (_state == IslandState.L1 && HasL1LiveActivity())
            tint = _downloadState.IsActive ? Color.FromRgb(10, 132, 255) : Color.FromRgb(255, 159, 10);
        else if (_mediaState.IsPlaying && (_state == IslandState.L1 || _state == IslandState.L2 || (_state == IslandState.L3 && _currentPanelKey == "音乐")))
            tint = _currentAlbumAccent;

        if (!tint.HasValue)
        {
            SpecularRimBorder.BorderBrush = PureBlackRimBrush;
            return;
        }

        Color c = tint.Value;
        SpecularRimBorder.BorderBrush = Freeze(new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(92, c.R, c.G, c.B), 0.0),
                new GradientStop(Color.FromArgb(36, c.R, c.G, c.B), 0.5),
                new GradientStop(Color.FromArgb(54, c.R, c.G, c.B), 1.0)
            }
        });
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
        IdleWeatherIconHost.Content = CreateWeatherVectorIcon(_currentWeather.CurrentCode, 14);
        L2WeatherIconHost.Content = CreateWeatherVectorIcon(_currentWeather.CurrentCode, 15);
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

        _messages.ForegroundSilenceEnabled = _config.Current.ForegroundSilenceEnabled;
        _messages.SuppressAntigravityDuplicateToast = _config.Current.SuppressAntigravityDuplicateToast;
        _messages.MessageArrived += OnIslandMessageArrived;
        _messages.ToastOtpDetected += OnMailOtpArrived;
        _messages.BadgeCountChanged += OnNotificationBadgeChanged;

        _mailMonitor.OtpArrived += OnMailOtpArrived;
        _mailMonitor.EmailArrived += OnMailArrived;
        _mailMonitor.StatusChanged += OnMailStatusChanged;
        _mailMonitor.Restart(_config.Current.MailAccounts);

        _privacyMonitor.Enabled = _config.Current.PrivacyIndicatorEnabled;
        _privacyMonitor.StateChanged += OnPrivacyStateChanged;
        OnPrivacyStateChanged(_privacyMonitor.Current);

        _downloadMonitor.Enabled = _config.Current.DownloadMonitorEnabled;
        _downloadMonitor.ProgressChanged += OnDownloadProgressChanged;
        _downloadMonitor.DownloadCompleted += OnDownloadCompleted;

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
            _sessionSnoozed = false;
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

        // Respect user's HideFromCapture setting strictly (WDA_NONE lets screenshots/OBS capture the Island even in Win11Acrylic mode).
        _backdropCapture.SetCaptureExclusion(_hwnd, _config.Current.HideFromCapture);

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

        _enterL2Timer.Stop();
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
        _otpDismissTimer.Stop();
        _smartClipDismissTimer.Stop();
        _otpClipClearTimer.Stop();
        _externalApprovalTcs?.TrySetResult(("fallback", "Island closed"));
        _aiStreamCts?.Cancel();

        StopAudioVisualizer();
        StopL1WaveAnimation();
        _hwAlerts.Dispose();
        _mailMonitor.Dispose();
        _privacyMonitor.Dispose();
        _downloadMonitor.Dispose();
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
        if (msg == WM_CLIPBOARDUPDATE)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    string text = Clipboard.GetText().Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        if (_config.Current.ClipboardHistory && (_clipboardHistory.Count == 0 || _clipboardHistory[0] != text))
                        {
                            _clipboardHistory.Insert(0, text);
                            if (_clipboardHistory.Count > 20) _clipboardHistory.RemoveAt(20);
                        }
                        if (_config.Current.SmartClipboardEnabled)
                        {
                            if (!string.IsNullOrEmpty(_ignoreNextClipboardText) && string.Equals(text, _ignoreNextClipboardText, StringComparison.Ordinal))
                                _ignoreNextClipboardText = "";
                            else
                                HandleSmartClipboardText(text);
                        }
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
        Shell.PreviewMouseLeftButtonDown += OnShellPreviewMouseLeftButtonDown;
        Shell.PreviewMouseMove += OnShellPreviewMouseMove;
        Shell.PreviewMouseLeftButtonUp += OnShellPreviewMouseLeftButtonUp;

        IdlePillContent.MouseLeftButtonUp += (_, e) =>
        {
            if (_isShellDragging) return;
            e.Handled = true;
            _enterL2Timer.Stop();
            SummonIsland(focusAiInput: false);
        };
        IdlePillContent.MouseRightButtonDown += (_, e) => { e.Handled = true; SnoozeIslandOnce(); };

        L1MusicStrip.MouseLeftButtonDown += (_, _) => OpenPanel("音乐");
        L1MusicStrip.MouseRightButtonDown += (_, e) => { e.Handled = true; SnoozeIslandOnce(); };
        L2MediaSourceBadge.MouseLeftButtonDown += (_, _) => OpenPanel("音乐");
        L2LyricText.MouseLeftButtonDown += (_, _) => OpenPanel("音乐");

        WeatherBtn.Click += (_, _) => OpenPanel("天气");
        MusicBtn.Click += (_, _) => OpenPanel("音乐");
        ShelfBtn.Click += (_, _) => OpenPanel("暂存");
        NotificationBtn.Click += (_, _) => OpenPanel("消息");
        SnoozeHideBtn.Click += (_, _) => SnoozeIslandOnce();
        ControlCenterBtn.Click += (_, _) => OpenPanel("控制");
        PanelPinButton.Click += (_, _) =>
        {
            _isPanelPinned = !_isPanelPinned;
            UpdatePanelPinVisual();
            ShowPanelInlineToast(_isPanelPinned ? "面板已钉住：截屏或切换窗口时不会自动收起" : "已取消钉住");
        };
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

        // Privacy 1-Click Mic Mute + L1 Live Activity Strip click
        PrivacyMuteBtn.Click += (_, _) =>
        {
            bool muted = _privacyMonitor.ToggleMicMute();
            UpdatePrivacyIndicators();
            ShowOsd(muted ? "麦克风已静音" : "麦克风已开启");
        };
        L1LiveStrip.MouseLeftButtonDown += (_, _) =>
        {
            if (_downloadState.IsActive)
            {
                try { Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")) { UseShellExecute = true }); } catch { }
            }
            else if (_isPomoRunning)
            {
                OpenPanel("控制");
            }
        };
        L1LiveStrip.MouseRightButtonDown += (_, e) => { e.Handled = true; SnoozeIslandOnce(); };
        Shell.MouseRightButtonDown += (_, e) =>
        {
            if (_state == IslandState.L1)
            {
                e.Handled = true;
                SnoozeIslandOnce();
            }
        };

        // Interactive Permission Approval Capsule buttons
        ApprovalAllowBtn.Click += (_, _) => ResolveExternalApproval("allow", "user_allowed");
        ApprovalDenyBtn.Click += (_, _) => ResolveExternalApproval("deny", "user_denied");
        ApprovalTextZone.MouseLeftButtonDown += (_, _) => SystemMonitorService.FocusProcessMainWindow(_externalApprovalSource);

        // Email OTP Capsule Copy & Close buttons
        OtpCopyBtn.Click += (_, _) =>
        {
            if (_activeOtpMail?.OtpCode is string code && !string.IsNullOrEmpty(code))
            {
                CopyOtpToClipboardWithAutoClear(code);
                OtpCopyBtnText.Text = "已复制";
                _otpDismissTimer.Interval = TimeSpan.FromSeconds(1.2);
                _otpDismissTimer.Stop();
                _otpDismissTimer.Start();
            }
        };
        OtpCloseBtn.Click += (_, _) => DismissOtpCapsule();
        OtpCapsuleHost.MouseRightButtonDown += (_, e) => { e.Handled = true; DismissOtpCapsule(); };

        // Smart Clipboard Micro-Action Capsule buttons
        SmartClipActionBtn.Click += async (_, _) => await ExecuteSmartClipActionAsync();
        SmartClipCloseBtn.Click += (_, _) => DismissSmartClipCapsule();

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

    private static bool IsInteractiveDragExcluded(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase or TextBox or System.Windows.Controls.Primitives.ScrollBar or Slider)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void OnShellPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_state is not (IslandState.L1 or IslandState.L2)) return;
        if (IsInteractiveDragExcluded(e.OriginalSource as DependencyObject)) return;
        if (!GetCursorPos(out POINT pt)) return;

        _isShellDragTracking = true;
        _isShellDragging = false;
        _dragStartScreenX = pt.X;
        _dragStartOffsetPx = _config.Current.HorizontalOffsetPx;
    }

    private void OnShellPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isShellDragTracking) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishShellDrag();
            return;
        }
        if (!GetCursorPos(out POINT pt)) return;

        var src = PresentationSource.FromVisual(this);
        double scaleX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double deltaDip = (pt.X - _dragStartScreenX) / Math.Max(0.5, scaleX);

        if (!_isShellDragging)
        {
            if (Math.Abs(deltaDip) < 6.0) return;
            _isShellDragging = true;
            _enterL2Timer.Stop();
            Mouse.Capture(Shell);
        }

        double candidate = Math.Clamp(_dragStartOffsetPx + deltaDip, -420, 420);
        // Gentle magnetic snap to exact screen center within ±12px
        if (Math.Abs(candidate) <= 12.0) candidate = 0.0;
        _config.Current.HorizontalOffsetPx = Math.Round(candidate);
        PositionHost();
    }

    private void OnShellPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isShellDragTracking) return;
        bool wasDragging = _isShellDragging;
        FinishShellDrag();
        if (wasDragging) e.Handled = true;
    }

    private void FinishShellDrag()
    {
        bool wasDragging = _isShellDragging;
        _isShellDragTracking = false;
        _isShellDragging = false;
        if (Mouse.Captured == Shell) Mouse.Capture(null);
        if (wasDragging) _config.Save();
    }

    private void SetClickThrough(bool enable)
    {
        if (_hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int next = enable ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT);
        if (next != ex) SetWindowLong(_hwnd, GWL_EXSTYLE, next);
    }

    private bool HasL1LiveActivity() => !_mediaState.IsPlaying &&
        (_downloadState.IsActive || _isPomoRunning ||
         (!_config.Current.AutoHideEnabled && _config.Current.PrivacyIndicatorEnabled && (_privacyState.CameraActive || _privacyState.MicActive)));

    /// <summary>
    /// Single-session hide ("单次关闭"): hides the Island cleanly even while music or live activities are active,
    /// without altering the user's persistent AutoHide setting. Automatically clears when the user summons the Island.
    /// </summary>
    private void SnoozeIslandOnce()
    {
        _sessionSnoozed = true;
        _isPointerOver = false;
        _suppressHoverUntilLeave = false;
        _enterL2Timer.Stop();
        _leaveL2Timer.Stop();
        if (_state == IslandState.L3)
            ClosePanel(forceToL1: true);
        if (_state != IslandState.L1)
        {
            _state = IslandState.L1;
            ComputeAndAnimateState();
        }
        UpdateAutoHideVisibility();
    }

    private void UpdateAutoHideVisibility()
    {
        bool hideRequested = _sessionSnoozed || _config.Current.AutoHideEnabled;
        bool blockedByLiveL1 = !_sessionSnoozed && (_mediaState.IsPlaying || HasL1LiveActivity());
        bool shouldHide = hideRequested &&
                          _state == IslandState.L1 &&
                          !_isPointerOver &&
                          !blockedByLiveL1 &&
                          _activeMessage == null &&
                          _activeHwAlert == null &&
                          _externalApprovalTcs == null &&
                          _activeOtpMail == null &&
                          _activeSmartClip == null &&
                          !_isOsdVisible &&
                          !_isFullScreenHidden;

        if (shouldHide != _isAutoHidden)
        {
            _isAutoHidden = shouldHide;

            if (shouldHide)
            {
                SetClickThrough(true);
                var slideOut = new DoubleAnimation(-46, TimeSpan.FromMilliseconds(210))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                };
                var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
                ShellSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideOut);
                Shell.BeginAnimation(OpacityProperty, fadeOut);
                _edgeHoverSinceUtc = DateTime.MinValue;
                if (!_edgeWakeTimer.IsEnabled) _edgeWakeTimer.Start();
            }
            else
            {
                _edgeWakeTimer.Stop();
                SetClickThrough(false);
                var slideIn = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                var fadeIn = new DoubleAnimation(1, TimeSpan.FromMilliseconds(160));
                ShellSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideIn);
                Shell.BeginAnimation(OpacityProperty, fadeIn);
            }
        }

        UpdatePrivacyIndicators();
    }

    private void OnPrivacyStateChanged(PrivacyIndicatorState state)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var prev = _privacyState;
            _privacyState = state;
            UpdatePrivacyIndicators();

            // Instant unmistakable onset capsule when Camera or Mic newly turns ON
            if (_config.Current.PrivacyIndicatorEnabled && !_isFullScreenHidden && _state is IslandState.L1 or IslandState.L2)
            {
                string app = string.IsNullOrWhiteSpace(state.ActiveAppName) ? "系统应用" : state.ActiveAppName;
                if (!prev.CameraActive && state.CameraActive)
                {
                    ShowHardwareMicroAlert(new HardwareAlertEvent(
                        HardwareAlertKind.PowerPluggedIn,
                        "\uE714",
                        "相机已开启",
                        $"{app} 正在使用摄像头",
                        Color.FromRgb(48, 209, 88)), customDurationSec: 2.8);
                }
                else if (!prev.MicActive && state.MicActive)
                {
                    ShowHardwareMicroAlert(new HardwareAlertEvent(
                        HardwareAlertKind.PowerPluggedIn,
                        "\uE720",
                        "麦克风已开启",
                        $"{app} 正在使用麦克风 · 悬停可一键闭麦",
                        Color.FromRgb(255, 159, 10)), customDurationSec: 2.8);
                }
            }
            RefreshL1LiveStrip();
        });
    }

    private void UpdatePrivacyIndicators()
    {
        bool enabled = _config.Current.PrivacyIndicatorEnabled;
        bool anyActive = enabled && (_privacyState.MicActive || _privacyState.CameraActive) && !_isFullScreenHidden;

        // 1. macOS-style Micro-Peek Privacy Capsule at top bezel when Auto-Hidden AND Mic/Cam is live
        bool showPeek = anyActive && _isAutoHidden;
        PeekCamGroup.Visibility = _privacyState.CameraActive ? Visibility.Visible : Visibility.Collapsed;
        PeekCamGroup.Margin = _privacyState.MicActive ? new Thickness(0, 0, 6, 0) : new Thickness(0);
        PeekMicGroup.Visibility = _privacyState.MicActive ? Visibility.Visible : Visibility.Collapsed;
        var micBrush = _privacyState.MicMuted ? BrushDanger : Freeze(new SolidColorBrush(Color.FromRgb(255, 159, 10)));
        PeekMicDot.Fill = micBrush;
        PeekMicGlyph.Foreground = micBrush;
        PrivacyMicroPeekPill.BorderBrush = _privacyState.CameraActive
            ? Freeze(new SolidColorBrush(Color.FromArgb(100, 48, 209, 88)))
            : (_privacyState.MicMuted
                ? Freeze(new SolidColorBrush(Color.FromArgb(110, 255, 69, 58)))
                : Freeze(new SolidColorBrush(Color.FromArgb(100, 255, 159, 10))));
        PrivacyMicroPeekPill.Visibility = showPeek ? Visibility.Visible : Visibility.Collapsed;
        PrivacyMicroPeekPill.BeginAnimation(OpacityProperty, new DoubleAnimation(showPeek ? 1.0 : 0.0, TimeSpan.FromMilliseconds(180)));

        // 2. L2 inline 1-Click Mic Mute Pill
        PrivacyMuteBtn.Visibility = anyActive ? Visibility.Visible : Visibility.Collapsed;
        if (anyActive)
        {
            L2PrivacyMicDot.Visibility = _privacyState.MicActive ? Visibility.Visible : Visibility.Collapsed;
            L2PrivacyCamDot.Visibility = _privacyState.CameraActive ? Visibility.Visible : Visibility.Collapsed;
            if (_privacyState.MicMuted)
            {
                L2PrivacyMicDot.Fill = BrushDanger;
                PrivacyMuteBtn.Background = Freeze(new SolidColorBrush(Color.FromArgb(46, 255, 69, 58)));
                PrivacyMuteBtn.BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(110, 255, 69, 58)));
                L2PrivacyLabel.Text = "麦已静音";
            }
            else
            {
                L2PrivacyMicDot.Fill = Freeze(new SolidColorBrush(Color.FromRgb(255, 159, 10)));
                PrivacyMuteBtn.Background = Freeze(new SolidColorBrush(Color.FromArgb(40, 255, 159, 10)));
                PrivacyMuteBtn.BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(95, 255, 159, 10)));
                L2PrivacyLabel.Text = _privacyState.CameraActive && !_privacyState.MicActive ? "相机占用" : "一键闭麦";
            }
            string appTip = string.IsNullOrWhiteSpace(_privacyState.ActiveAppName) ? "系统应用" : _privacyState.ActiveAppName;
            PrivacyMuteBtn.ToolTip = $"正在占用：{appTip}（点击切换全局闭麦）";
        }
    }

    private void CheckTopEdgeWake()
    {
        if (!_isAutoHidden || _isFullScreenHidden) { _edgeWakeTimer.Stop(); return; }
        // Do not wake while the user is dragging a window/scrollbar/selection across the top edge!
        if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0)
        {
            _edgeHoverSinceUtc = DateTime.MinValue;
            return;
        }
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
        if (_isFullScreenHidden || _isInternalDragOut || _isShellDragging) return;

        bool lbtnDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        bool externalFileDrag = false;

        if (lbtnDown)
        {
            // Never pop DropZone while moving or resizing any application window!
            bool inWindowMoveSize = false;
            try
            {
                var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                if (GetGUIThreadInfo(0, ref gti) && ((gti.flags & GUI_INMOVESIZE) != 0 || gti.hwndMoveSize != IntPtr.Zero))
                    inWindowMoveSize = true;
            }
            catch { }

            if (!inWindowMoveSize)
            {
                // Require an actively visible Shell SysDragImage (file drag icon) approaching the top-center Island band.
                // Completely eliminates false triggers from window dragging, browser tab dragging, or text selection!
                IntPtr dragImgHwnd = FindWindow("SysDragImage", null);
                if (dragImgHwnd != IntPtr.Zero && IsWindowVisible(dragImgHwnd) && GetCursorPos(out POINT pt))
                {
                    externalFileDrag = _isAutoFileDragPopped
                        ? (pt.Y <= _targetMonitorTopPx + 300)
                        : (pt.Y <= _targetMonitorTopPx + 200 && Math.Abs(pt.X - _targetMonitorCenterXPx) <= 360);
                }
            }
        }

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
        _sessionSnoozed = false;
        _suppressHoverUntilLeave = false;
        _enterL2Timer.Stop();
        _leaveL2Timer.Stop();
        _state = IslandState.L2;
        UpdateAutoHideVisibility();
        ComputeAndAnimateState(snappy: true);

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

    private void UpdatePanelPinVisual()
    {
        if (PanelPinButton == null || PanelPinGlyph == null) return;
        PanelPinButton.Background = _isPanelPinned
            ? Freeze(new SolidColorBrush(Color.FromArgb(64, 10, 132, 255)))
            : Freeze(new SolidColorBrush(Color.FromArgb(36, 120, 120, 128)));
        PanelPinGlyph.Foreground = _isPanelPinned
            ? Freeze(new SolidColorBrush(Color.FromRgb(64, 156, 255)))
            : Freeze(new SolidColorBrush(Color.FromRgb(184, 184, 194)));
        PanelPinButton.ToolTip = _isPanelPinned ? "已钉住（再次点击取消）" : "钉住面板（截屏或切换窗口时不自动收起）";
    }

    private void RefreshBackdropIfNeeded()
    {
        if (_isFullScreenHidden || _isAutoHidden || Visibility != Visibility.Visible) return;
        if (_config.Current.ThemeMode == GlassThemeMode.PureBlack) return;
        if (_spring.IsAnimating) return; // Keep spring animation locked at 60fps; Viewbox updates smoothly
        if (!_config.Current.HideFromCapture && SystemMonitorService.IsScreenshotToolForeground()) return;
        RefreshBackdropNow();
    }

    private void RefreshBackdropNow()
    {
        if (!_backdropCapture.IsExclusionSupported || _isFullScreenHidden || !IsLoaded) return;
        if (_config.Current.ThemeMode == GlassThemeMode.PureBlack) return;
        if (!_config.Current.HideFromCapture && SystemMonitorService.IsScreenshotToolForeground()) return;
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

            IntPtr transientHwnd = _config.Current.HideFromCapture ? IntPtr.Zero : _hwnd;
            var frame = await _backdropCapture.CaptureBackdropOffThreadAsync(
                physX, physY, physW, physH, targetW, targetH, 18.0, activeViewbox, transientHwnd);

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
        double r = Math.Clamp(_spring.CornerRadius.Value, 12, Math.Min(h * 0.5, 28));

        ShellBody.Width = w;
        ShellBody.Height = h;

        var corner = new CornerRadius(r);
        double depthT = Math.Clamp((h - 36.0) / 384.0, 0.0, 1.0);
        OuterShadowLayer.CornerRadius = new CornerRadius(r + 1);
        OuterShadowRing2.CornerRadius = new CornerRadius(r + 2 + depthT * 1.5);
        OuterShadowRing3.CornerRadius = new CornerRadius(r + 4 + depthT * 3.0);
        OuterShadowRing4.CornerRadius = new CornerRadius(r + 6 + depthT * 4.5);
        OuterShadowRing5.CornerRadius = new CornerRadius(r + 9 + depthT * 6.0);
        OuterShadowRing2.Margin = new Thickness(-(2 + depthT * 1.5), 0, -(2 + depthT * 1.5), -(4 + depthT * 2.5));
        OuterShadowRing3.Margin = new Thickness(-(4 + depthT * 3.0), 0, -(4 + depthT * 3.0), -(7 + depthT * 4.5));
        OuterShadowRing4.Margin = new Thickness(-(6 + depthT * 4.5), -1, -(6 + depthT * 4.5), -(10 + depthT * 6.5));
        OuterShadowRing5.Margin = new Thickness(-(9 + depthT * 6.0), -1, -(9 + depthT * 6.0), -(14 + depthT * 8.5));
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

        ApprovalCapsuleHost.Opacity = msgOp;
        ApprovalCapsuleHost.Visibility = msgOp > 0.02 && _state == IslandState.Approval
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApprovalCapsuleHost.IsHitTestVisible = _state == IslandState.Approval && msgOp > 0.5;

        OtpCapsuleHost.Opacity = msgOp;
        OtpCapsuleHost.Visibility = msgOp > 0.02 && _state == IslandState.Otp
            ? Visibility.Visible
            : Visibility.Collapsed;
        OtpCapsuleHost.IsHitTestVisible = _state == IslandState.Otp && msgOp > 0.5;

        SmartClipCapsuleHost.Opacity = msgOp;
        SmartClipCapsuleHost.Visibility = msgOp > 0.02 && _state == IslandState.SmartClip
            ? Visibility.Visible
            : Visibility.Collapsed;
        SmartClipCapsuleHost.IsHitTestVisible = _state == IslandState.SmartClip && msgOp > 0.5;

        bool showL1Music = _state == IslandState.L1 && _mediaState.IsPlaying && _activeMessage == null && _activeHwAlert == null && !_isOsdVisible && statusOp < 0.25 && msgOp < 0.15;
        L1MusicStrip.Visibility = showL1Music ? Visibility.Visible : Visibility.Collapsed;
        L1MusicStrip.Opacity = showL1Music ? (1.0 - Math.Max(statusOp, msgOp) * 3.5) : 0;
        UpdateL1WaveRunningState(showL1Music);

        bool showL1Live = _state == IslandState.L1 && HasL1LiveActivity() && _activeMessage == null && _activeHwAlert == null && !_isOsdVisible && statusOp < 0.25 && msgOp < 0.15;
        L1LiveStrip.Visibility = showL1Live ? Visibility.Visible : Visibility.Collapsed;
        L1LiveStrip.Opacity = showL1Live ? (1.0 - Math.Max(statusOp, msgOp) * 3.5) : 0;

        bool showL1Idle = _state == IslandState.L1 && !showL1Music && !showL1Live && _activeMessage == null && _activeHwAlert == null && !_isOsdVisible && statusOp < 0.25 && msgOp < 0.15;
        IdlePillContent.Visibility = showL1Idle ? Visibility.Visible : Visibility.Collapsed;
        IdlePillContent.Opacity = showL1Idle ? Math.Clamp(1.0 - Math.Max(statusOp, msgOp) * 3.8, 0, 1) : 0;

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
        UpdateDynamicKeyline();

        bool reduceMotion = !SystemParameters.ClientAreaAnimation;
        void ApplyTarget(double w, double h, double r, double statusOp, double panelOp, double msgOp, bool isSnappy)
        {
            if (reduceMotion) _spring.SnapTo(w, h, r, statusOp, panelOp, msgOp);
            else _spring.SetTargets(w, h, r, statusOp, panelOp, msgOp, isSnappy);
        }

        if (_state == IslandState.L3)
        {
            SwitchGlassFilterLayer(expandedMenu: true);
            _backdropTimer.Interval = TimeSpan.FromMilliseconds(220);
            RefreshBackdropNow();
            // Hide L2 status bar when L3 opens — single clean Apple navigation bar at top!
            ApplyTarget(L3Width, L3Height, 28, statusOp: 0, panelOp: 1, msgOp: 0, isSnappy: snappy);
            return;
        }

        SwitchGlassFilterLayer(expandedMenu: false);

        if (_state == IslandState.DropZone)
        {
            ApplyTarget(DropZoneWidth, DropZoneHeight, 26, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.Approval)
        {
            ApplyTarget(ApprovalWidth, ApprovalHeight, 22, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.Otp)
        {
            ApplyTarget(OtpWidth, OtpHeight, 22, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.SmartClip)
        {
            ApplyTarget(SmartClipWidth, SmartClipHeight, SmartClipHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.AiAgent)
        {
            ApplyTarget(AiAgentWidth, AiAgentHeight, AiAgentHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.Notification && _activeMessage != null)
        {
            // Light-open dedicated notification capsule (NO status bar!)
            ApplyTarget(NotificationWidth, NotificationHeight, NotificationHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: snappy);
            return;
        }

        if (_state == IslandState.HardwareAlert && _activeHwAlert != null)
        {
            ApplyTarget(HardwareAlertWidth, HardwareAlertHeight, HardwareAlertHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_isOsdVisible)
        {
            // Dedicated sleek Apple/Win11 compact HUD capsule (280x44, ZERO giant empty box!)
            ApplyTarget(OsdCapsuleWidth, OsdCapsuleHeight, OsdCapsuleHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 0, isSnappy: true);
            return;
        }

        if (_state == IslandState.L2)
        {
            _backdropTimer.Interval = TimeSpan.FromMilliseconds(250);
            RefreshBackdropNow();
            double targetH = _mediaState.IsPlaying ? L2MediaHeight : L2CompactHeight;
            double radius = targetH <= 56 ? targetH * 0.5 : 24;
            ApplyTarget(L2Width, targetH, radius, statusOp: 1, panelOp: 0, msgOp: 0, isSnappy: snappy);
            return;
        }

        // L1 compact pill state
        if (_mediaState.IsPlaying)
        {
            ApplyTarget(L1MusicWidth, L1MusicHeight, L1MusicHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 0, isSnappy: snappy);
        }
        else if (HasL1LiveActivity())
        {
            ApplyTarget(L1LiveWidth, L1LiveHeight, L1LiveHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 0, isSnappy: snappy);
        }
        else
        {
            ApplyTarget(L1IdleWidth, L1IdleHeight, L1IdleHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 0, isSnappy: snappy);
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
                ShelfBtn.Background = Freeze(new SolidColorBrush(Color.FromArgb(30, 10, 132, 255)));
            }
            else
            {
                ShelfBadge.Visibility = Visibility.Collapsed;
                ShelfBtn.Background = Brushes.Transparent;
            }
            if (_state == IslandState.L3 && _currentPanelKey == "暂存")
                LoadFileShelfPanel();
            UpdateIdleUnreadDot();
        });
    }

    private void UpdateIdleUnreadDot()
    {
        if (IdleUnreadDot == null) return;
        bool hasActivity = _unreadNotificationCount > 0 || _fileShelf.Count > 0;
        IdleUnreadDot.Visibility = hasActivity ? Visibility.Visible : Visibility.Collapsed;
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
                bool silentIfFg = args.TryGetProperty("silent_if_foreground", out var sf) && sf.ValueKind == System.Text.Json.JsonValueKind.True;
                string sourceApp = args.TryGetProperty("source_app", out var sa) ? (sa.GetString() ?? "Antigravity") : "Antigravity";

                // Always suppress duplicate Windows Toast from Antigravity right after MCP announces
                _messages.MarkMcpActivity(sourceApp, 18.0);

                // Foreground silence: if user is already staring at Antigravity, do not pop a redundant completion banner
                if (silentIfFg && _config.Current.ForegroundSilenceEnabled && SystemMonitorService.IsProcessInForeground(sourceApp))
                {
                    return ($"来源应用 {sourceApp} 当前正在前台，已按前台静默规则跳过弹窗。", false);
                }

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

            case "island_request_approval":
            {
                var (decision, reason) = await HandleIncomingApprovalRequestAsync(args, System.Threading.CancellationToken.None);
                return ($"{{\"decision\":\"{decision}\",\"reason\":\"{reason}\"}}", false);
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
                    hideFromCapture = _config.Current.HideFromCapture,
                    autoHide = _config.Current.AutoHideEnabled,
                    volume = Math.Round(_sysMonitor.GetCurrentVolume()),
                    stagedFiles = _fileShelf.Count,
                    musicPlaying = snap.IsPlaying,
                    musicTitle = snap.HasTrack ? $"{snap.Title} - {snap.Artist}" : "",
                    mailStatuses = _mailMonitor.GetStatuses(),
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
        if (_state == IslandState.Otp)
        {
            _otpDismissTimer.Stop();
            return;
        }
        if (_state == IslandState.SmartClip)
        {
            _smartClipDismissTimer.Stop();
            return;
        }
        if (_state == IslandState.Approval)
        {
            return;
        }

        if (_state == IslandState.L1 && !_suppressHoverUntilLeave && !_isShellDragging)
        {
            int delayMs = Math.Clamp(_config.Current.HoverDelayMs, 0, 400);
            if (delayMs <= 0)
            {
                _state = IslandState.L2;
                ComputeAndAnimateState();
            }
            else
            {
                _enterL2Timer.Interval = TimeSpan.FromMilliseconds(delayMs);
                _enterL2Timer.Stop();
                _enterL2Timer.Start();
            }
        }
    }

    private void OnIslandMouseLeave()
    {
        _isPointerOver = false;
        _suppressHoverUntilLeave = false;
        _enterL2Timer.Stop();
        if (_state == IslandState.Notification)
        {
            double elapsed = (DateTime.UtcNow - _notificationShownAtUtc).TotalSeconds;
            double remain = elapsed < 2.2 ? Math.Max(1.8, 4.0 - elapsed) : 1.4;
            _messageDismissTimer.Interval = TimeSpan.FromSeconds(remain);
            _messageDismissTimer.Stop();
            _messageDismissTimer.Start();
            return;
        }
        if (_state == IslandState.Otp)
        {
            _otpDismissTimer.Interval = TimeSpan.FromSeconds(4.0);
            _otpDismissTimer.Stop();
            _otpDismissTimer.Start();
            return;
        }
        if (_state == IslandState.SmartClip)
        {
            _smartClipDismissTimer.Interval = TimeSpan.FromSeconds(2.0);
            _smartClipDismissTimer.Stop();
            _smartClipDismissTimer.Start();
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
            IntPtr hwnd = _hwnd;

            bool shouldHide = await Task.Run(() => checkFull && _sysMonitor.IsForegroundFullScreen(hwnd));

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
        }
        catch { }
        finally
        {
            _systemTickBusy = false;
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
                MessageBrandGlyph.FontFamily = IconFontFamily;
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
        bool jumpExternal = msg != null && msg.Source is IslandMessageSource.WeChat or IslandMessageSource.QQ;
        if (jumpExternal)
        {
            // User clicked the WeChat/QQ capsule to switch to the app; clear hover state immediately
            // so Auto-Hide retracts the Island cleanly even when the awakened app steals MouseLeave.
            _isPointerOver = false;
            _leaveL2Timer.Stop();
        }
        DismissActiveMessage();
        if (msg == null) return;

        if (jumpExternal)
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
        UpdateAutoHideVisibility();
    }

    private void OnNotificationBadgeChanged(int count)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _unreadNotificationCount = count;
            if (count > 0)
            {
                NotificationCountText.Text = count > 99 ? "99+" : count.ToString();
                NotificationBadge.Visibility = Visibility.Visible;
                NotificationBtn.Background = Freeze(new SolidColorBrush(Color.FromArgb(30, 10, 132, 255)));
            }
            else
            {
                NotificationBadge.Visibility = Visibility.Collapsed;
                NotificationBtn.Background = Brushes.Transparent;
            }
            UpdateIdleUnreadDot();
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

        // First populate or Reduce Motion enabled: update cleanly without displacement motion
        if (string.IsNullOrEmpty(target.Text) || target.Text == "等待播放" || !SystemParameters.ClientAreaAnimation)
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
        UpdateDynamicKeyline();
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
        // Auto-refresh weather every 30 minutes
        if (_lastWeatherFetchUtc != DateTime.MinValue && (DateTime.UtcNow - _lastWeatherFetchUtc).TotalMinutes >= 30.0)
            FetchWeatherDataAsync();

        if (_isPomoRunning) return;
        string now = DateTime.Now.ToString("HH:mm");
        if (TimeText.Text != now) TimeText.Text = now;
        if (IdleTimeText.Text != now) IdleTimeText.Text = now;
    }

    private static string FormatPomodoroRemaining(TimeSpan remain)
    {
        if (remain.TotalSeconds <= 0) return "00:00";
        return remain.TotalHours >= 1.0
            ? $"{(int)remain.TotalHours}:{remain.Minutes:00}:{remain.Seconds:00}"
            : $"{(int)remain.TotalMinutes:00}:{remain.Seconds:00}";
    }

    private void StartPomodoro(int minutes)
    {
        _isPomoRunning = true;
        _pomoEndTime = DateTime.Now.AddMinutes(minutes);
        string label = FormatPomodoroRemaining(TimeSpan.FromMinutes(minutes));
        TimeText.Text = label;
        IdleTimeText.Text = label;
        _pomoTimer.Start();
        RefreshL1LiveStrip();
    }

    private void UpdatePomodoro()
    {
        var remain = _pomoEndTime - DateTime.Now;
        if (remain.TotalSeconds <= 0)
        {
            _isPomoRunning = false;
            _pomoTimer.Stop();
            UpdateClock();
            RefreshL1LiveStrip();
            ShowHardwareMicroAlert(new HardwareAlertEvent(HardwareAlertKind.PowerPluggedIn, "\uE916", "倒计时结束", "专注时间已到", Color.FromRgb(48, 209, 88)), customDurationSec: 4.5);
        }
        else
        {
            string label = FormatPomodoroRemaining(remain);
            TimeText.Text = label;
            IdleTimeText.Text = label;
            RefreshL1LiveStrip();
        }
    }

    // ==================== Interactive Approval, Mail OTP, Smart Clipboard & Download Live Activity ====================
    private async Task<(string Decision, string Reason)> HandleIncomingApprovalRequestAsync(System.Text.Json.JsonElement args, System.Threading.CancellationToken ct)
    {
        string title = args.TryGetProperty("title", out var t) ? (t.GetString() ?? "Antigravity 请求权限") : "Antigravity 请求权限";
        string detail = args.TryGetProperty("detail", out var d) ? (d.GetString() ?? "") : "";
        string source = args.TryGetProperty("source", out var s) ? (s.GetString() ?? "Antigravity") : "Antigravity";
        int timeoutSec = args.TryGetProperty("timeout_sec", out var ts) && ts.TryGetInt32(out int v) ? Math.Clamp(v, 10, 60) : 45;

        _messages.MarkMcpActivity(source, timeoutSec + 10);

        var tcs = new TaskCompletionSource<(string Decision, string Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.InvokeAsync(() =>
        {
            _externalApprovalTcs?.TrySetResult(("fallback", "superseded"));
            _externalApprovalTcs = tcs;
            _externalApprovalSource = source;
            ApprovalTitleText.Text = title;
            ApprovalDetailText.Text = string.IsNullOrWhiteSpace(detail) ? "点击允许继续执行，或拒绝中止" : detail;
            ApprovalTextZone.ToolTip = $"{title}\n{detail}\n（点击切回 {source}）";

            _leaveL2Timer.Stop();
            _hwAlertDismissTimer.Stop();
            _smartClipDismissTimer.Stop();
            _state = IslandState.Approval;
            ComputeAndAnimateState(snappy: true);
        });

        using var timeoutCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(("fallback", "timeout")));

        var result = await tcs.Task;
        await Dispatcher.InvokeAsync(() =>
        {
            if (_externalApprovalTcs == tcs)
            {
                _externalApprovalTcs = null;
                if (_state == IslandState.Approval)
                {
                    _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
                    ComputeAndAnimateState();
                }
            }
        });
        return result;
    }

    private void ResolveExternalApproval(string decision, string reason)
    {
        var tcs = _externalApprovalTcs;
        _externalApprovalTcs = null;
        tcs?.TrySetResult((decision, reason));
        if (_state == IslandState.Approval)
        {
            _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
            ComputeAndAnimateState();
        }
    }

    private void OnMailOtpArrived(MailMessageItem mail)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (string.IsNullOrWhiteSpace(mail.OtpCode)) return;
            _activeOtpMail = mail;
            string code = mail.OtpCode;
            string formatted = code.Length == 6 && code.All(char.IsDigit) ? $"{code[..3]} {code[3..]}" : code;

            OtpSourceText.Text = $"{mail.SenderName} · 验证码";
            OtpCodeText.Text = formatted;
            OtpCopyBtnText.Text = _config.Current.MailAutoCopyOtp ? "已复制" : "复制";

            if (_config.Current.MailAutoCopyOtp)
                CopyOtpToClipboardWithAutoClear(code);

            if (_state != IslandState.Approval)
            {
                _leaveL2Timer.Stop();
                _state = IslandState.Otp;
                ComputeAndAnimateState(snappy: true);
                _otpDismissTimer.Interval = TimeSpan.FromSeconds(12);
                _otpDismissTimer.Stop();
                _otpDismissTimer.Start();
            }

            if (_state == IslandState.L3 && _currentPanelKey == "消息")
                OpenPanel("消息");
        });
    }

    private void OnMailStatusChanged(MailAccountStatus st)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_mailStatusLabels.TryGetValue(st.AccountId, out var tb))
            {
                tb.Text = st.StatusText;
                tb.Foreground = st.Connected ? BrushWeChat : (st.StatusText.Contains("失败") ? BrushDanger : BrushTextSecondary);
            }
        });
    }

    private void OnMailArrived(MailMessageItem mail)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_state == IslandState.L3 && _currentPanelKey == "消息")
            {
                OpenPanel("消息");
                return;
            }
            if (_state != IslandState.Approval && _state != IslandState.Otp)
            {
                ShowHardwareMicroAlert(new HardwareAlertEvent(
                    HardwareAlertKind.PowerPluggedIn,
                    "\uE715",
                    $"{mail.SenderName} ({mail.Provider})",
                    mail.Subject,
                    Color.FromRgb(10, 132, 255)), customDurationSec: 4.5);
            }
        });
    }

    private void CopyOtpToClipboardWithAutoClear(string code)
    {
        try
        {
            _ignoreNextClipboardText = code;
            _lastAutoCopiedOtp = code;
            Clipboard.SetText(code);
            _otpClipClearTimer.Stop();
            _otpClipClearTimer.Start();
        }
        catch { }
    }

    private void DismissOtpCapsule()
    {
        _otpDismissTimer.Stop();
        _activeOtpMail = null;
        if (_state == IslandState.Otp)
        {
            _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
            ComputeAndAnimateState();
        }
        UpdateAutoHideVisibility();
    }

    private void HandleSmartClipboardText(string text)
    {
        // Never interrupt active L3 panel, Approval, OTP, Notification, or AI Agent
        if (_state is IslandState.L3 or IslandState.Approval or IslandState.Otp or IslandState.Notification or IslandState.AiAgent)
            return;

        var sug = SmartClipboardService.Analyze(text);
        if (sug == null) return;

        _activeSmartClip = sug;
        SmartClipTitleText.Text = sug.Title;
        SmartClipSubText.Text = sug.Subtitle;
        SmartClipActionText.Text = sug.ActionLabel;
        SmartClipGlyph.Text = sug.Glyph;

        var accent = Freeze(new SolidColorBrush(sug.AccentColor));
        if (sug.Kind == SmartClipboardKind.HexColor)
        {
            SmartClipBadge.Background = accent;
            SmartClipGlyph.Foreground = (sug.AccentColor.R * 0.299 + sug.AccentColor.G * 0.587 + sug.AccentColor.B * 0.114) > 150 ? Brushes.Black : Brushes.White;
        }
        else
        {
            SmartClipBadge.Background = Freeze(new SolidColorBrush(Color.FromArgb(44, sug.AccentColor.R, sug.AccentColor.G, sug.AccentColor.B)));
            SmartClipGlyph.Foreground = accent;
        }

        _leaveL2Timer.Stop();
        _state = IslandState.SmartClip;
        ComputeAndAnimateState(snappy: true);
        _smartClipDismissTimer.Stop();
        _smartClipDismissTimer.Start();
    }

    private async Task ExecuteSmartClipActionAsync()
    {
        var sug = _activeSmartClip;
        if (sug == null) return;
        DismissSmartClipCapsule();

        switch (sug.Kind)
        {
            case SmartClipboardKind.ErrorTrace:
                OpenPanel("AI");
                _ = RunAiStreamAsync($"帮我快速分析下面这段报错的原因并给出修复方案：\n\n{sug.RawText}", null);
                break;

            case SmartClipboardKind.EnglishText:
                ShowHardwareMicroAlert(new HardwareAlertEvent(HardwareAlertKind.PowerPluggedIn, "\uE774", "正在翻译…", sug.Subtitle, Color.FromRgb(48, 209, 88)), customDurationSec: 3.0);
                string translated = await TranslateTextAsync(sug.RawText);
                _lastTranslationSource = sug.RawText;
                _lastTranslationResult = translated;
                OpenPanel("控制");
                Activate();
                break;

            case SmartClipboardKind.HexColor:
                if (!string.IsNullOrEmpty(sug.AltCopyText))
                {
                    try { _ignoreNextClipboardText = sug.AltCopyText; Clipboard.SetText(sug.AltCopyText); } catch { }
                    ShowHardwareMicroAlert(new HardwareAlertEvent(HardwareAlertKind.PowerPluggedIn, "\uE790", "已复制色值", sug.AltCopyText, sug.AccentColor), customDurationSec: 2.5);
                }
                break;

            case SmartClipboardKind.Url:
                OpenQrCodePanel(sug.RawText);
                break;
        }
    }

    private void DismissSmartClipCapsule()
    {
        _smartClipDismissTimer.Stop();
        _activeSmartClip = null;
        if (_state == IslandState.SmartClip)
        {
            _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
            ComputeAndAnimateState();
        }
    }

    private void OnDownloadProgressChanged(ActiveDownloadSnapshot snap)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _downloadState = snap;
            RefreshL1LiveStrip();
        });
    }

    private void OnDownloadCompleted(string finalPath)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _downloadState = new ActiveDownloadSnapshot(false, "", 0, 0, "");
            RefreshL1LiveStrip();
            string name = System.IO.Path.GetFileName(finalPath);
            _fileShelf.AddFiles(new[] { finalPath });
            ShowHardwareMicroAlert(new HardwareAlertEvent(
                HardwareAlertKind.PowerPluggedIn,
                "\uE73E",
                "下载完成 · 已入暂存架",
                name,
                Color.FromRgb(48, 209, 88)), customDurationSec: 4.5);
        });
    }

    private void RefreshL1LiveStrip()
    {
        if (_downloadState.IsActive)
        {
            L1LiveGlyph.Text = "\uE896";
            L1LiveGlyph.Foreground = BrushAccentText;
            L1LiveBadge.Background = Freeze(new SolidColorBrush(Color.FromArgb(44, 10, 132, 255)));
            L1LiveTitleText.Text = _downloadState.FileName;
            string speed = _downloadState.BytesPerSecond >= 1024 * 1024
                ? $"{_downloadState.BytesPerSecond / (1024.0 * 1024):F1} MB/s"
                : $"{_downloadState.BytesPerSecond / 1024.0:F0} KB/s";
            L1LiveMetricText.Text = $"{DownloadMonitorService.FormatBytes(_downloadState.DownloadedBytes)} · {speed}";
            L1LiveMetricText.Foreground = BrushAccentText;
        }
        else if (_isPomoRunning)
        {
            var remain = _pomoEndTime - DateTime.Now;
            if (remain.TotalSeconds > 0)
            {
                L1LiveGlyph.Text = "\uE916";
                L1LiveGlyph.Foreground = Freeze(new SolidColorBrush(Color.FromRgb(255, 159, 10)));
                L1LiveBadge.Background = Freeze(new SolidColorBrush(Color.FromArgb(44, 255, 159, 10)));
                L1LiveTitleText.Text = "倒计时进行中";
                L1LiveMetricText.Text = FormatPomodoroRemaining(remain);
                L1LiveMetricText.Foreground = Freeze(new SolidColorBrush(Color.FromRgb(255, 159, 10)));
            }
        }
        else if (_config.Current.PrivacyIndicatorEnabled && (_privacyState.CameraActive || _privacyState.MicActive))
        {
            bool cam = _privacyState.CameraActive;
            Color c = cam ? Color.FromRgb(48, 209, 88) : (_privacyState.MicMuted ? Color.FromRgb(255, 69, 58) : Color.FromRgb(255, 159, 10));
            L1LiveGlyph.Text = cam ? "\uE714" : "\uE720";
            L1LiveGlyph.Foreground = Freeze(new SolidColorBrush(c));
            L1LiveBadge.Background = Freeze(new SolidColorBrush(Color.FromArgb(44, c.R, c.G, c.B)));
            string app = string.IsNullOrWhiteSpace(_privacyState.ActiveAppName) ? "系统应用" : _privacyState.ActiveAppName;
            L1LiveTitleText.Text = app;
            L1LiveMetricText.Text = cam ? "相机使用中" : (_privacyState.MicMuted ? "麦已静音" : "麦克风占用");
            L1LiveMetricText.Foreground = Freeze(new SolidColorBrush(c));
        }

        if (_state == IslandState.L1)
            ComputeAndAnimateState();
        else
            UpdateAutoHideVisibility();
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
            Text = "Windows Island",
            Visible = true
        };

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开控制中心", null, (_, _) => Dispatcher.BeginInvoke(() => { _sessionSnoozed = false; OpenPanel("控制"); Activate(); }));
        menu.Items.Add("外观与设置", null, (_, _) => Dispatcher.BeginInvoke(() => { _sessionSnoozed = false; OpenPanel("设置"); Activate(); }));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("本次隐藏灵动岛（暂不打扰）", null, (_, _) => Dispatcher.BeginInvoke(SnoozeIslandOnce));
        menu.Items.Add("恢复显示灵动岛", null, (_, _) => Dispatcher.BeginInvoke(() => { _sessionSnoozed = false; UpdateAutoHideVisibility(); SummonIsland(focusAiInput: false); Activate(); }));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出 Windows Island", null, (_, _) => Dispatcher.BeginInvoke(() => Application.Current.Shutdown()));
        _notifyIcon.ContextMenuStrip = menu;
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button != WinForms.MouseButtons.Left) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_isAutoHidden || _sessionSnoozed || Visibility != Visibility.Visible)
                {
                    _sessionSnoozed = false;
                    if (_isFullScreenHidden) _isFullScreenHidden = false;
                    Visibility = Visibility.Visible;
                    SummonIsland(focusAiInput: false);
                    Activate();
                }
                else if (_state == IslandState.L3 || _state == IslandState.L2)
                {
                    SnoozeIslandOnce();
                }
                else
                {
                    SummonIsland(focusAiInput: false);
                    Activate();
                }
            });
        };
        _notifyIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(() => { _sessionSnoozed = false; OpenPanel("控制"); Activate(); });
    }
}
