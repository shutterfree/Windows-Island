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
using Island.Services.OpenSky;
using NAudio.Wave;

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
    private const double AiAgentWidth = 388;
    private const double AiAgentHeight = 56;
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
    private const int HOTKEY_VOICE_ID = 0x4954;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_SPACE = 0x20;
    private const int VK_LBUTTON = 0x01;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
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
    private readonly ApprovalQueueService _approvalQueue = new();
    private readonly MediaCoordinator _media = new();
    private readonly MessageIslandService _messages = new();
    private readonly MailMonitorService _mailMonitor = new();
    private readonly PrivacyMonitorService _privacyMonitor = new();
    private readonly DownloadMonitorService _downloadMonitor = new();
    private readonly BackdropCaptureService _backdropCapture = new();
    private readonly OpenSkyDesktopAgent _openSky;
    private readonly VoiceInputService _voiceInput = new();

    // Zero-layout-thrash GPU geometry morphing & spring animation
    private readonly RectangleGeometry _shadowAmbientGeo = new();
    private readonly RectangleGeometry _shadowContactGeo = new();
    private readonly RectangleGeometry _hitGeo = new();
    private readonly RectangleGeometry _glassClip = new();
    private readonly RectangleGeometry _rimGeo = new();
    private readonly RectangleGeometry _innerRimGeo = new();
    private readonly RectangleGeometry _contentClip = new();
    private double _glassHostW = L1IdleWidth;
    private double _glassHostH = L1IdleHeight;
    private readonly IslandSpringEngine _spring;
    private bool _usingPanelDisplacementMap;
    private double _smoothedBackdropLuma = 0.25;
    private bool _dawnBeaconAnimating;
    private bool _lastPrivacyPeekShown;
    private int _cachedBatteryPct = -1;
    private bool _cachedBatteryCharging;
    private double _cachedVolumePct = 50;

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
    private readonly DispatcherTimer _aiAgentDoneTimer;
    private bool _aiAgentIsDoneBanner;
    private string _aiAgentCurrentStepText = "";

    // Unified modern icon font (Windows equivalent of SF Symbols) & Apple HIG Dark Mode semantic tokens
    private static readonly FontFamily IconFontFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly SolidColorBrush BrushTextPrimary = Freeze(new SolidColorBrush(Color.FromRgb(245, 245, 247)));
    private static readonly SolidColorBrush BrushTextSecondary = Freeze(new SolidColorBrush(Color.FromRgb(174, 174, 182))); // rgba(235,235,245,0.66) -> 7.5:1 on #1C1C1E
    private static readonly SolidColorBrush BrushCardBg = Freeze(new SolidColorBrush(Color.FromArgb(16, 255, 255, 255)));        // Subtle elevated dark tint (~6% white)
    private static readonly SolidColorBrush BrushCardBorder = Freeze(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)));    // Whisper hairline (~7% white)
    private static readonly SolidColorBrush BrushHoverBg = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)));       // Calm translucent hover
    private static readonly SolidColorBrush BrushAccent = Freeze(new SolidColorBrush(Color.FromRgb(10, 132, 255)));              // Apple systemBlue dark (focus, icons, radio states)
    private static readonly SolidColorBrush BrushAccentFill = Freeze(new SolidColorBrush(Color.FromRgb(9, 116, 223)));           // Prominent CTA fill (4.71:1 with #FFFFFF)
    private static readonly SolidColorBrush BrushAccentText = Freeze(new SolidColorBrush(Color.FromRgb(110, 178, 255)));         // High-legibility blue label/badge text (8.2:1 on #1C1C1E)
    private static readonly SolidColorBrush BrushWeChat = Freeze(new SolidColorBrush(Color.FromRgb(7, 193, 96)));
    private static readonly SolidColorBrush BrushQQ = Freeze(new SolidColorBrush(Color.FromRgb(18, 183, 245)));
    private static readonly SolidColorBrush BrushDanger = Freeze(new SolidColorBrush(Color.FromRgb(255, 69, 58)));               // Apple systemRed dark
    private static readonly SolidColorBrush BrushDangerFill = Freeze(new SolidColorBrush(Color.FromRgb(215, 46, 37)));           // Destructive fill (5.1:1 with #FFFFFF)
    private static readonly SolidColorBrush BrushNavSelected = Freeze(new SolidColorBrush(Color.FromArgb(38, 255, 255, 255)));
    private static readonly SolidColorBrush BrushSegmentActiveBorder = Freeze(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)));
    private static readonly SolidColorBrush BrushDawnChalkPill = Freeze(new SolidColorBrush(Color.FromRgb(245, 245, 247)));
    private static readonly SolidColorBrush BrushDawnInk = Freeze(new SolidColorBrush(Color.FromRgb(12, 12, 14)));

    private static readonly LinearGradientBrush PureBlackRimBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(34, 255, 255, 255), 0.0),
            new GradientStop(Color.FromArgb(12, 255, 255, 255), 0.5),
            new GradientStop(Color.FromArgb(20, 255, 255, 255), 1.0)
        }
    });

    private static readonly LinearGradientBrush LiquidGlassRimBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(1, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(108, 255, 255, 255), 0.0),
            new GradientStop(Color.FromArgb(36, 255, 255, 255), 0.34),
            new GradientStop(Color.FromArgb(16, 255, 255, 255), 0.65),
            new GradientStop(Color.FromArgb(62, 255, 255, 255), 1.0)
        }
    });

    private static readonly LinearGradientBrush InnerGlassRimBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new GradientStop(Color.FromArgb(38, 255, 255, 255), 0.0),
            new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.22),
            new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.78),
            new GradientStop(Color.FromArgb(46, 0, 0, 0), 1.0)
        }
    });

    // State
    private IntPtr _hwnd;
    private IslandState _state = IslandState.L1;
    private IslandState _activeCapsuleOwner = IslandState.L1;
    private bool _hadL2MediaVisible;
    private long _suppressEdgeWakeUntilMs;
    private string _currentPanelKey = "";
    private int _panelGeneration;
    private bool _isPointerOver;
    private bool _suppressHoverUntilLeave;
    private bool _isPanelPinned;
    private bool _isFullScreenHidden;
    private bool _isAutoHidden;
    private bool _sessionSnoozed;
    private bool _hotKeyRegistered;
    private bool _voiceHotKeyRegistered;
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
    private ConfigService.StartupSyncResult? _startupSyncResult;
    private Action? _hwAlertClickAction;
    private bool _isPomoRunning;
    private DateTime _pomoEndTime;
    private bool _l1WaveRunning;
    private long _l1WaveStartTicks = Stopwatch.GetTimestamp();
    private DispatcherTimer? _l1WaveTimer;

    private MediaStateSnapshot _mediaState;
    private Color _currentAlbumAccent = Color.FromRgb(255, 69, 96);
    private int _currentLyricIndex = -1;
    private IslandMessage? _activeMessage;
    private int _activeMessageBurstCount;
    private DateTime _notificationShownAtUtc = DateTime.MinValue;
    private HardwareAlertEvent? _activeHwAlert;
    private string _externalApprovalSource = "Antigravity";
    private bool _approvalResolvedByUser;
    private MailMessageItem? _activeOtpMail;
    private string _lastAutoCopiedOtp = "";
    private string? _savedClipboardBeforeOtp;
    private int _otpClipClearRetries;
    private SmartClipboardSuggestion? _activeSmartClip;
    private string _ignoreNextClipboardText = "";
    private PrivacyIndicatorState _privacyState = new(false, false, false, "");
    private ActiveDownloadSnapshot _downloadState = new(false, "", 0, 0, "");
    private bool _isOsdVisible;
    private WeatherInfo _currentWeather = new();
    private readonly List<string> _clipboardHistory = new();
    private bool _systemTickBusy;
    private long _lastPanelInteractionMs;
    private int _backdropTransientBusy;

    // Music panel live references (support in-place incremental updates without full rebuild flash)
    private ProgressBar? _musicProgressBar;
    private TextBlock? _musicTimeText;
    private TextBlock? _musicTotalTimeText;
    private TextBlock? _musicPlayGlyph;
    private TextBlock? _musicTitleText;
    private TextBlock? _musicArtistText;
    private Border? _musicCoverBorder;
    private Border? _musicTrackCard;
    private StackPanel? _lyricStack;
    private ScrollViewer? _lyricScroll;
    private Canvas? _visualizerCanvas;
    private ScaleTransform[]? _visualizerScales;
    private WasapiLoopbackCapture? _loopbackCapture;
    private volatile bool _visualizerActive;
    private long _lastVisualizerTicks;
    private readonly double[] _spectrumBars = new double[28];

    private NativeTrayIcon? _trayIcon;

    public MainWindow()
    {
        InitializeComponent();

        _sysMonitor = new SystemMonitorService();
        _fileShelf = new FileShelfService(_iconCache);
        _openSky = new OpenSkyDesktopAgent(this, () => _config.Current);
        _mcpServer = new IslandMcpServerService(
            HandleIncomingMcpToolAsync,
            HandleIncomingApprovalRequestAsync,
            IslandMcpServerService.DefaultPort,
            () => _config.GetOrCreateMcpAuthToken(),
            () => _config.Current.RequireMcpAuthToken);
        _mediaState = _media.CurrentSnapshot;
        _startupSyncResult = _config.SyncStartupPathIfEnabled(forceOverwrite: App.ForceSyncStartup);
        _isStartupEnabled = _config.CheckStartup();

        OuterShadowAmbient.Data = _shadowAmbientGeo;
        OuterShadowContact.Data = _shadowContactGeo;
        ShellHitPath.Data = _hitGeo;
        GlassClipHost.Clip = _glassClip;
        InnerShadowPath.Data = _innerRimGeo;
        InnerShadowPath.Stroke = InnerGlassRimBrush;
        SpecularRimPath.Data = _rimGeo;
        CrispContentLayer.Clip = _contentClip;
        ResizeGlassClipHost(L1IdleWidth, L1IdleHeight);
        _spring = new IslandSpringEngine(ApplySpringFrame, OnSpringSettled);

        BuildPanelNavigation();
        WireUiEvents();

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

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _backdropTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _backdropTimer.Tick += (_, _) => RefreshBackdropIfNeeded();

        _systemTickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _systemTickTimer.Tick += (_, _) => _ = OnSystemTickAsync();

        _mediaRecoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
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

        _edgeWakeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _edgeWakeTimer.Tick += (_, _) => CheckTopEdgeWake();

        _fileDragPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        _fileDragPollTimer.Tick += (_, _) => PollGlobalFileDrag();
        _fileDragPollTimer.Start();

        _otpDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _otpDismissTimer.Tick += (_, _) => DismissOtpCapsule();

        _smartClipDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.8) };
        _smartClipDismissTimer.Tick += (_, _) => DismissSmartClipCapsule();

        _otpClipClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _otpClipClearTimer.Tick += (_, _) => TryClearAutoCopiedOtp();

        _aiAgentDoneTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.0) };
        _aiAgentDoneTimer.Tick += (_, _) => DismissCompletedAiAgentCapsule();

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
                if (DismissAiPopoverIfOpen())
                {
                    e.Handled = true;
                }
                else if (_voiceInput.IsListening)
                {
                    _voiceInput.StopListening();
                    e.Handled = true;
                }
                else if (_state == IslandState.AiAgent && _aiAgentIsDoneBanner && !_aiIsStreaming)
                {
                    DismissCompletedAiAgentCapsule();
                    e.Handled = true;
                }
                else if (_aiIsStreaming || _pendingApprovalTcs != null || _state == IslandState.AiAgent)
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

    private bool IsLiveAcrylicActiveNow =>
        _config.Current.ThemeMode == GlassThemeMode.Win11Acrylic &&
        _backdropCapture.IsExclusionSupported &&
        _state != IslandState.L1 &&
        _state != IslandState.AiAgent &&
        !_isAutoHidden &&
        !_isFullScreenHidden;

    private bool IsActiveComputerUseCapsule => _state == IslandState.AiAgent && !_aiAgentIsDoneBanner;

    private void EnsureTopmostNoActivate()
    {
        if (_hwnd == IntPtr.Zero) return;
        try { SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW); } catch { }
    }

    private void ResizeGlassClipHost(double width, double height)
    {
        double w = Math.Clamp(Math.Ceiling(width), 120, L3Width);
        double h = Math.Clamp(Math.Ceiling(height), 28, L3Height);
        if (Math.Abs(_glassHostW - w) < 0.5 && Math.Abs(_glassHostH - h) < 0.5 &&
            Math.Abs(GlassClipHost.Width - w) < 0.5 && Math.Abs(GlassClipHost.Height - h) < 0.5)
            return;

        _glassHostW = w;
        _glassHostH = h;
        GlassClipHost.Width = w;
        GlassClipHost.Height = h;

        double hostW = Width > 0 ? Width : 516.0;
        double hostH = Height > 0 ? Height : 476.0;
        double leftInWin = HostOuterPadX + (L3Width - w) * 0.5;
        BackdropBrush.Viewbox = new Rect(leftInWin / hostW, HostOuterPadTop / hostH, w / hostW, h / hostH);
    }

    private void ApplyGlassThemeSettings()
    {
        var cfg = _config.Current;
        if (_hwnd != IntPtr.Zero)
            _backdropCapture.SetCaptureExclusion(_hwnd, cfg.HideFromCapture);

        SyncAcrylicSurfaceForCurrentState(triggerRefresh: true);
    }

    private void SyncAcrylicSurfaceForCurrentState(bool triggerRefresh = false)
    {
        var cfg = _config.Current;
        bool isAcrylicTheme = cfg.ThemeMode == GlassThemeMode.Win11Acrylic;
        bool liveAcrylic = IsLiveAcrylicActiveNow;

        if (_backdropTimer != null)
            _backdropTimer.Interval = GetBackdropRefreshInterval();

        if (liveAcrylic)
        {
            // Enable live Win11 Acrylic ONLY when expanded (L2/L3/capsules) so L1 idle stays <1% CPU
            LiquidGlassFilterLayer.Visibility = Visibility.Visible;
            LiquidGlassFilterLayer.Effect = null;
            FallbackBaseLayer.Background = Freeze(new SolidColorBrush(Color.FromArgb(215, 24, 25, 29)));
            AcrylicNoiseLayer.Visibility = Visibility.Visible;
            AcrylicNoiseLayer.Opacity = 0.028;
            TopSheenOverlay.Opacity = 0.85;
            ApplyAdaptiveGlassReadability(_smoothedBackdropLuma, immediate: true);
            InnerShadowPath.Opacity = 0.48;
            SpecularRimPath.Stroke = LiquidGlassRimBrush;
            RimOverlayLayer.Opacity = 1.0;

            if (_backdropTimer != null && !_backdropTimer.IsEnabled) _backdropTimer.Start();
            if (triggerRefresh) RefreshBackdropNow();
        }
        else
        {
            // PureBlack OR collapsed L1 in Acrylic mode: crisp dark surface, zero backdrop capture or noise tiling
            LiquidGlassFilterLayer.Visibility = Visibility.Collapsed;
            LiquidGlassFilterLayer.Effect = null;
            FallbackBaseLayer.Background = Freeze(new SolidColorBrush(
                isAcrylicTheme ? Color.FromArgb(234, 18, 19, 23) : Color.FromRgb(6, 6, 8)));
            GlassTintScrim.Opacity = 0;
            AcrylicNoiseLayer.Opacity = 0;
            AcrylicNoiseLayer.Visibility = Visibility.Collapsed;
            TopSheenOverlay.Opacity = isAcrylicTheme ? 0.65 : 0.52;
            InnerShadowPath.Opacity = 0;
            RimOverlayLayer.Opacity = 1.0;
            _backdropTimer?.Stop();
            UpdateDynamicKeyline();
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
            SpecularRimPath.Stroke = LiquidGlassRimBrush;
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
            tint = _aiAgentIsDoneBanner ? Color.FromRgb(48, 209, 88) : Color.FromRgb(255, 159, 10);
        else if (_config.Current.ComputerUseMode && ((_state == IslandState.L3 && _currentPanelKey == "AI") || _state == IslandState.L2))
            tint = Color.FromRgb(255, 159, 10);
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
            SpecularRimPath.Stroke = PureBlackRimBrush;
            return;
        }

        Color c = tint.Value;
        SpecularRimPath.Stroke = Freeze(new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(68, c.R, c.G, c.B), 0.0),
                new GradientStop(Color.FromArgb(24, c.R, c.G, c.B), 0.5),
                new GradientStop(Color.FromArgb(40, c.R, c.G, c.B), 1.0)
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
        SyncL2ComputerUseVisual();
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
        _mailMonitor.WatermarkUpdated += OnMailWatermarkUpdated;
        _mailMonitor.Restart(_config.Current.MailAccounts);
        _approvalQueue.ActiveChanged += OnExternalApprovalQueueChanged;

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
        string startupTitle = "灵动岛已就绪";
        string startupSubtitle = _config.Current.AutoHideEnabled ? "移到顶边或按 Alt+Space 唤出" : "按 Alt+Space 随时问 AI";
        Color startupAccent = Color.FromRgb(10, 132, 255);
        if (!string.IsNullOrWhiteSpace(App.UpdatedFromVersion))
        {
            startupTitle = $"已更新至 v{AppUpdateService.CurrentVersionDisplay}";
            startupSubtitle = _startupSyncResult?.Migrated == true ? "已同步更新开机自启动" : "新版本已无缝启动";
            startupAccent = Color.FromRgb(48, 209, 88);
        }
        else if (App.TookOverOlderInstance || _startupSyncResult?.Migrated == true)
        {
            startupTitle = $"灵动岛 v{AppUpdateService.CurrentVersionDisplay}";
            startupSubtitle = _startupSyncResult?.Migrated == true ? "已接管旧版并更新开机自启动" : "已接管旧版运行实例";
            startupAccent = Color.FromRgb(48, 209, 88);
        }

        ShowHardwareMicroAlert(new HardwareAlertEvent(
            HardwareAlertKind.PowerPluggedIn,
            "\uE734",
            startupTitle,
            startupSubtitle,
            startupAccent), customDurationSec: 2.6);

        // Gently pre-warm UIA worker & local Antigravity ACP daemon in background after startup settles
        _ = Task.Delay(1800).ContinueWith(_ =>
        {
            var c = _config.Current;
            if (c.ComputerUseMode && c.DesktopControlEnabled)
                UiaWorkerHost.PrewarmWorker();
            if (c.AiProvider == AiProviderMode.AntigravityCli)
                AntigravityCliClient.PrewarmAsync(c.GetEffectiveAntigravityModelId());
        });

        // Optional silent daily update check (runs 8s after launch, max once per 24h, never auto-downloads)
        _ = RunSilentDailyUpdateCheckAsync();
    }

    private async Task RunSilentDailyUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(8000);
            if (!_config.Current.AutoCheckUpdates) return;
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (nowUnix - _config.Current.LastUpdateCheckUnixUtc < 86_400) return;

            var result = await AppUpdateService.CheckForUpdateAsync(_config.Current.UpdateGitHubRepo);
            if (!result.Success) return;

            _config.Current.LastUpdateCheckUnixUtc = nowUnix;
            _config.Save();

            if (result.HasUpdate && result.Latest != null &&
                !string.Equals(result.Latest.TagName, _config.Current.SkippedUpdateVersion, StringComparison.OrdinalIgnoreCase))
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    _lastUpdateCheck = result;
                    ShowHardwareMicroAlert(new HardwareAlertEvent(
                        HardwareAlertKind.PowerPluggedIn,
                        "\uE896",
                        $"发现新版本 {result.Latest.TagName}",
                        "点击前往设置下载更新",
                        Color.FromRgb(10, 132, 255)),
                        customDurationSec: 5.5,
                        onClick: OpenSettingsUpdateSection);
                });
            }
        }
        catch { }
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
        InitTrayIcon();
        AddClipboardFormatListener(_hwnd);
        _messages.RegisterShellHook(_hwnd);
        _hotKeyRegistered = RegisterHotKey(_hwnd, HOTKEY_SUMMON_ID, MOD_ALT | MOD_NOREPEAT, VK_SPACE);
        _voiceHotKeyRegistered = RegisterHotKey(_hwnd, HOTKEY_VOICE_ID, MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_SPACE);
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnDisplayMetricsChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        App.ExternalWakeRequested -= OnExternalWakeRequested;
        if (_hotKeyRegistered && _hwnd != IntPtr.Zero) UnregisterHotKey(_hwnd, HOTKEY_SUMMON_ID);
        if (_voiceHotKeyRegistered && _hwnd != IntPtr.Zero) UnregisterHotKey(_hwnd, HOTKEY_VOICE_ID);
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
        _aiAgentDoneTimer.Stop();
        _approvalQueue.ActiveChanged -= OnExternalApprovalQueueChanged;
        _mailMonitor.WatermarkUpdated -= OnMailWatermarkUpdated;
        _approvalQueue.Dispose();
        _aiStreamCts?.Cancel();
        _whisperDownloadCts?.Cancel();
        _whisperDownloadCts?.Dispose();

        StopAudioVisualizer();
        StopL1WaveAnimation();
        StopAiThinkingDotsAnimation();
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
        _voiceInput.Dispose();
        CancelUpdateDownload();
        _openSky.Dispose();
        AntigravityCliClient.DisposeWarmSession();
        UiaWorkerHost.DisposeWarmWorker();
        _backdropCapture.Dispose();

        _trayIcon?.Dispose();
        _trayIcon = null;
        base.OnClosed(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeTrayIcon.WmTrayIcon && _trayIcon != null && _trayIcon.HandleWindowMessage(msg, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_SUMMON_ID)
        {
            handled = true;
            OnGlobalSummonHotkey();
            return IntPtr.Zero;
        }
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_VOICE_ID)
        {
            handled = true;
            OnGlobalVoiceHotkey();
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
                        // Check internal/OTP ignore marker BEFORE recording clipboard history so OTPs never leak into history
                        if (!string.IsNullOrEmpty(_ignoreNextClipboardText) && string.Equals(text, _ignoreNextClipboardText, StringComparison.Ordinal))
                        {
                            _ignoreNextClipboardText = "";
                            return IntPtr.Zero;
                        }
                        if (_config.Current.ClipboardHistory && (_clipboardHistory.Count == 0 || _clipboardHistory[0] != text))
                        {
                            _clipboardHistory.Insert(0, text);
                            if (_clipboardHistory.Count > 20) _clipboardHistory.RemoveAt(20);
                        }
                        if (_config.Current.SmartClipboardEnabled)
                        {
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
        HardwareAlertHost.MouseLeftButtonDown += (_, e) =>
        {
            var action = _hwAlertClickAction;
            if (action == null) return;
            e.Handled = true;
            DismissHardwareAlert();
            action();
        };
        AiAgentStopBtn.Click += (_, _) => CancelActiveAiRun();
        AiAgentTextZone.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _aiAgentDoneTimer.Stop();
            _aiAgentIsDoneBanner = false;
            OpenPanel("AI");
            Activate();
        };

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
        OtpCloseBtn.Click += (_, _) => DismissOtpCapsule(forceToL1: true);
        OtpCapsuleHost.MouseRightButtonDown += (_, e) => { e.Handled = true; DismissOtpCapsule(forceToL1: true); };

        // Smart Clipboard Micro-Action Capsule buttons
        SmartClipActionBtn.Click += async (_, _) => await ExecuteSmartClipActionAsync();
        SmartClipCloseBtn.Click += (_, _) => DismissSmartClipCapsule(forceToL1: true);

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
        L2VoiceBtn.Click += async (_, _) => await ToggleVoiceInputAsync();
        L2ComputerUseBtn.Click += (_, _) => ToggleComputerUseMode();
        _voiceInput.ListeningChanged += OnVoiceListeningChanged;
        _voiceInput.AudioLevelChanged += OnVoiceAudioLevelChanged;
        _voiceInput.PartialTranscriptChanged += OnVoicePartialTranscriptChanged;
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

    private bool ShouldAutoHideInL1(bool ignorePointerOver = false)
    {
        bool hideRequested = _sessionSnoozed || _config.Current.AutoHideEnabled;
        bool blockedByLiveL1 = !_sessionSnoozed && (_mediaState.IsPlaying || HasL1LiveActivity());
        return hideRequested &&
               !blockedByLiveL1 &&
               (ignorePointerOver || !_isPointerOver) &&
               _activeMessage == null &&
               _activeHwAlert == null &&
               _approvalQueue.CurrentActive == null &&
               _activeOtpMail == null &&
               _activeSmartClip == null &&
               !_isOsdVisible &&
               !_isFullScreenHidden;
    }

    private void UpdateAutoHideVisibility()
    {
        bool shouldHide = _state == IslandState.L1 && ShouldAutoHideInL1();

        if (shouldHide != _isAutoHidden)
        {
            _isAutoHidden = shouldHide;
            bool animate = SystemParameters.ClientAreaAnimation;

            if (shouldHide)
            {
                SetClickThrough(true);
                _backdropTimer.Stop();
                StopL1WaveAnimation();
                StopAudioVisualizer();
                UpdateDawnBeaconState(false);
                if (animate)
                {
                    var tuckEase = new QuinticEase { EasingMode = EasingMode.EaseIn };
                    ShellSlideTransform.BeginAnimation(TranslateTransform.YProperty,
                        new DoubleAnimation(-42, TimeSpan.FromMilliseconds(195)) { EasingFunction = tuckEase });
                    ShellScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty,
                        new DoubleAnimation(0.90, TimeSpan.FromMilliseconds(195)) { EasingFunction = tuckEase });
                    ShellScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty,
                        new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(195)) { EasingFunction = tuckEase });
                    Shell.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)) { EasingFunction = tuckEase });
                }
                else
                {
                    ShellSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                    ShellScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    ShellScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    Shell.BeginAnimation(OpacityProperty, null);
                    ShellSlideTransform.Y = -42;
                    ShellScaleTransform.ScaleY = 1.0;
                    ShellScaleTransform.ScaleX = 1.0;
                    Shell.Opacity = 0;
                }
                _edgeHoverSinceUtc = DateTime.MinValue;
                if (!_edgeWakeTimer.IsEnabled) _edgeWakeTimer.Start();
            }
            else
            {
                _edgeWakeTimer.Stop();
                SetClickThrough(false);
                SyncAcrylicSurfaceForCurrentState(triggerRefresh: true);
                if (animate)
                {
                    var wakeEase = new QuinticEase { EasingMode = EasingMode.EaseOut };
                    ShellSlideTransform.BeginAnimation(TranslateTransform.YProperty,
                        new DoubleAnimation(0, TimeSpan.FromMilliseconds(240)) { EasingFunction = wakeEase });
                    ShellScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty,
                        new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = wakeEase });
                    ShellScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty,
                        new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = wakeEase });
                    Shell.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)) { EasingFunction = wakeEase });
                }
                else
                {
                    ShellSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                    ShellScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    ShellScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    Shell.BeginAnimation(OpacityProperty, null);
                    ShellSlideTransform.Y = 0;
                    ShellScaleTransform.ScaleY = 1.0;
                    ShellScaleTransform.ScaleX = 1.0;
                    Shell.Opacity = 1;
                }
                UpdateL1WaveRunningState(_state == IslandState.L1 && _mediaState.IsPlaying && _activeMessage == null && !_isOsdVisible);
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
        if (showPeek != _lastPrivacyPeekShown)
        {
            _lastPrivacyPeekShown = showPeek;
            PrivacyMicroPeekPill.BeginAnimation(OpacityProperty, new DoubleAnimation(showPeek ? 1.0 : 0.0, TimeSpan.FromMilliseconds(180)));
        }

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
        // Respect brief post-retract cooldown (e.g. immediately after approving/denying an MCP request)
        if (Environment.TickCount64 < _suppressEdgeWakeUntilMs)
        {
            _edgeHoverSinceUtc = DateTime.MinValue;
            return;
        }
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
            if (!_isAutoFileDragPopped && _state != IslandState.DropZone && _state != IslandState.L3 && !IsActiveComputerUseCapsule)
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
            var screens = NativeDesktopUtil.GetAllMonitors();
            MonitorDescriptor? target = null;
            if (!string.IsNullOrWhiteSpace(_config.Current.PreferredMonitor))
                target = screens.FirstOrDefault(s => string.Equals(s.DeviceName, _config.Current.PreferredMonitor, StringComparison.OrdinalIgnoreCase));
            target ??= NativeDesktopUtil.GetPrimaryMonitor();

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
            ? Freeze(new SolidColorBrush(Color.FromArgb(52, 10, 132, 255)))
            : Freeze(new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)));
        PanelPinGlyph.Foreground = _isPanelPinned
            ? Freeze(new SolidColorBrush(Color.FromRgb(64, 156, 255)))
            : Freeze(new SolidColorBrush(Color.FromRgb(184, 184, 194)));
        PanelPinButton.ToolTip = _isPanelPinned ? "已钉住（再次点击取消）" : "钉住面板（截屏或切换窗口时不自动收起）";
    }

    private void RefreshBackdropIfNeeded()
    {
        if (!IsLiveAcrylicActiveNow || Visibility != Visibility.Visible) return;
        if (_spring.IsAnimating) return; // Keep spring animation locked at 60fps
        if (Environment.TickCount64 - _lastPanelInteractionMs < 450) return; // Never capture during rapid clicks
        if (!_config.Current.HideFromCapture && SystemMonitorService.IsScreenshotToolForeground()) return;
        RefreshBackdropNow();
    }

    private void RefreshBackdropNow()
    {
        if (!IsLiveAcrylicActiveNow || !IsLoaded) return;
        if (_spring.IsAnimating || Environment.TickCount64 - _lastPanelInteractionMs < 220) return;
        if (!_config.Current.HideFromCapture && SystemMonitorService.IsScreenshotToolForeground()) return;
        _ = RefreshBackdropAsync();
    }

    private async Task RefreshBackdropAsync()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _backdropTransientBusy, 1, 0) != 0)
            return;

        bool appliedTransientExclude = false;
        try
        {
            var source = PresentationSource.FromVisual(this);
            double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

            int physX = (int)Math.Round(Left * scaleX);
            int physY = (int)Math.Round(Top * scaleY);
            int physW = Math.Max(16, (int)Math.Round(Width * scaleX));
            int physH = Math.Max(16, (int)Math.Round(Height * scaleY));

            int targetW = Math.Clamp((int)Math.Round(Width * 0.5), 64, 320);
            int targetH = Math.Clamp((int)Math.Round(Height * 0.5), 64, 320);
            double effectiveSigma = Math.Clamp(_config.Current.BlurSigma * 2.4, 6.0, 24.0);
            Rect activeViewbox = ComputeBackdropViewboxRect(_spring.Width.Value, _spring.Height.Value);

            // Manage SetWindowDisplayAffinity STRICTLY on the UI thread (zero cross-thread DWM stalls!)
            if (!_config.Current.HideFromCapture && _hwnd != IntPtr.Zero)
            {
                if (!_backdropCapture.SetCaptureExclusion(_hwnd, true))
                    return;
                appliedTransientExclude = true;
                await Task.Delay(24);
                if (!IsLiveAcrylicActiveNow || _spring.IsAnimating) return;
            }

            var frame = await _backdropCapture.CaptureBackdropOffThreadAsync(
                physX, physY, physW, physH, targetW, targetH, effectiveSigma, activeViewbox);

            if (frame == null || _config.Current.ThemeMode == GlassThemeMode.PureBlack) return;

            var bmp = _backdropCapture.CommitFrameOnUiThread(frame);
            if (bmp == null) return;

            if (!ReferenceEquals(BackdropBrush.ImageSource, bmp))
                BackdropBrush.ImageSource = bmp;
            ApplyAdaptiveGlassReadability(frame.Luminance, immediate: false);
        }
        catch { }
        finally
        {
            if (appliedTransientExclude && _hwnd != IntPtr.Zero && !_config.Current.HideFromCapture)
                _backdropCapture.SetCaptureExclusion(_hwnd, false);
            System.Threading.Interlocked.Exchange(ref _backdropTransientBusy, 0);
        }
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

    private void UpdateDawnBeaconState(bool shouldRun)
    {
        bool active = shouldRun && !_isAutoHidden && !_isFullScreenHidden && SystemParameters.ClientAreaAnimation;
        if (active == _dawnBeaconAnimating) return;
        _dawnBeaconAnimating = active;

        if (active)
        {
            var animX = new DoubleAnimation(0.84, 1.24, TimeSpan.FromMilliseconds(950))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };
            var animY = new DoubleAnimation(0.84, 1.24, TimeSpan.FromMilliseconds(950))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };
            DawnBeaconScale.BeginAnimation(ScaleTransform.ScaleXProperty, animX);
            DawnBeaconScale.BeginAnimation(ScaleTransform.ScaleYProperty, animY);
        }
        else
        {
            DawnBeaconScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            DawnBeaconScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            DawnBeaconScale.ScaleX = 1.0;
            DawnBeaconScale.ScaleY = 1.0;
        }
    }

    // Core per-frame spring update: 100% GPU geometry & clip morphing, ZERO Measure/Arrange layout thrash!
    private void ApplySpringFrame()
    {
        double w = Math.Max(120, _spring.Width.Value);
        double h = Math.Max(28, _spring.Height.Value);
        double r = Math.Clamp(_spring.CornerRadius.Value, 12, Math.Min(h * 0.5, 28));
        double leftInStage = (L3Width - w) * 0.5;
        double depthT = Math.Clamp((h - 36.0) / 384.0, 0.0, 1.0);

        // 2-layer calibrated shadow (diffuse ambient + tight contact) updated purely on GPU RectangleGeometry
        double ambPadX = 3.5 + depthT * 5.0;
        double ambPadBottom = 6.0 + depthT * 7.5;
        _shadowAmbientGeo.Rect = new Rect(leftInStage - ambPadX, 1.0, w + ambPadX * 2.0, h + ambPadBottom);
        _shadowAmbientGeo.RadiusX = _shadowAmbientGeo.RadiusY = r + ambPadX * 0.85;

        double conPadX = 1.0 + depthT * 1.2;
        double conPadBottom = 2.0 + depthT * 2.5;
        _shadowContactGeo.Rect = new Rect(leftInStage - conPadX, 0.5, w + conPadX * 2.0, h + conPadBottom);
        _shadowContactGeo.RadiusX = _shadowContactGeo.RadiusY = r + conPadX;

        // Shape exact pill hit-test region in 460x420 stage coordinates
        _hitGeo.Rect = new Rect(leftInStage, 0, w, h);
        _hitGeo.RadiusX = r;
        _hitGeo.RadiusY = r;

        // Clip per-state-sized GlassClipHost in its local coordinates (zero 460x420 idle overdraw!)
        if (w > _glassHostW + 0.5 || h > _glassHostH + 0.5)
            ResizeGlassClipHost(Math.Max(_glassHostW, w), Math.Max(_glassHostH, h));
        double leftInGlass = (_glassHostW - w) * 0.5;
        _glassClip.Rect = new Rect(leftInGlass, 0, w, h);
        _glassClip.RadiusX = r;
        _glassClip.RadiusY = r;

        _rimGeo.Rect = new Rect(leftInStage + 0.5, 0.5, Math.Max(1.0, w - 1.0), Math.Max(1.0, h - 1.0));
        _rimGeo.RadiusX = _rimGeo.RadiusY = Math.Max(1.0, r - 0.5);

        _innerRimGeo.Rect = new Rect(leftInStage + 1.5, 1.5, Math.Max(1.0, w - 3.0), Math.Max(1.0, h - 3.0));
        _innerRimGeo.RadiusX = _innerRimGeo.RadiusY = Math.Max(1.0, r - 1.5);

        // Clip fixed-width CrispContentLayer to the exact animated pill bounds
        _contentClip.Rect = new Rect(leftInStage, 0, w, h);
        _contentClip.RadiusX = r;
        _contentClip.RadiusY = r;

        static double SmoothStep01(double x)
        {
            double t = Math.Clamp(x, 0.0, 1.0);
            return t * t * (3.0 - 2.0 * t);
        }

        bool animateMotion = SystemParameters.ClientAreaAnimation;

        double statusOp = Math.Clamp(_spring.StatusOpacity.Value, 0, 1);
        double statusVis = SmoothStep01((statusOp - 0.14) / 0.86);
        StatusBarHost.Opacity = statusVis;
        StatusBarHost.IsHitTestVisible = statusOp > 0.72;
        if (animateMotion)
        {
            double sScale = 0.97 + 0.03 * statusVis;
            StatusBarScale.ScaleX = sScale;
            StatusBarScale.ScaleY = sScale;
            StatusBarSlide.Y = (1.0 - statusVis) * -3.5;
        }
        else
        {
            StatusBarScale.ScaleX = StatusBarScale.ScaleY = 1.0;
            StatusBarSlide.Y = 0;
        }

        double panelOp = Math.Clamp(_spring.PanelOpacity.Value, 0, 1);
        double panelVis = SmoothStep01((panelOp - 0.16) / 0.84);
        PanelHost.Opacity = panelVis;
        PanelHost.Visibility = panelOp > 0.02 || _state == IslandState.L3 ? Visibility.Visible : Visibility.Collapsed;
        PanelHost.IsHitTestVisible = _state == IslandState.L3 && panelOp > 0.65;
        if (animateMotion)
        {
            double pScale = 0.968 + 0.032 * panelVis;
            PanelHostScale.ScaleX = pScale;
            PanelHostScale.ScaleY = pScale;
            PanelHostSlide.Y = (1.0 - panelVis) * -5.0;
        }
        else
        {
            PanelHostScale.ScaleX = PanelHostScale.ScaleY = 1.0;
            PanelHostSlide.Y = 0;
        }

        double msgOp = Math.Clamp(_spring.MessageOpacity.Value, 0, 1);
        double msgVis = SmoothStep01((msgOp - 0.12) / 0.88);
        if (msgOp <= 0.02 && _state is IslandState.L1 or IslandState.L2 or IslandState.L3)
            _activeCapsuleOwner = IslandState.L1;

        bool IsCapsuleRendered(IslandState capsuleState) =>
            msgOp > 0.02 && (_state == capsuleState || (_state is IslandState.L1 or IslandState.L2 or IslandState.L3 && _activeCapsuleOwner == capsuleState));

        MessageCardHost.Opacity = msgVis;
        MessageCardHost.Visibility = IsCapsuleRendered(IslandState.Notification) && (_activeMessage != null || _state != IslandState.Notification)
            ? Visibility.Visible
            : Visibility.Collapsed;
        MessageCardHost.IsHitTestVisible = _state == IslandState.Notification && msgOp > 0.5;

        HardwareAlertHost.Opacity = msgVis;
        HardwareAlertHost.Visibility = IsCapsuleRendered(IslandState.HardwareAlert) && (_activeHwAlert != null || _state != IslandState.HardwareAlert)
            ? Visibility.Visible
            : Visibility.Collapsed;

        DropZoneHost.Opacity = msgVis;
        DropZoneHost.Visibility = IsCapsuleRendered(IslandState.DropZone)
            ? Visibility.Visible
            : Visibility.Collapsed;

        AiAgentCapsuleHost.Opacity = msgVis;
        bool showAiAgent = IsCapsuleRendered(IslandState.AiAgent);
        AiAgentCapsuleHost.Visibility = showAiAgent ? Visibility.Visible : Visibility.Collapsed;
        AiAgentCapsuleHost.IsHitTestVisible = _state == IslandState.AiAgent && msgOp > 0.5;
        UpdateDawnBeaconState(_state == IslandState.AiAgent && showAiAgent && !_aiAgentIsDoneBanner);

        ApprovalCapsuleHost.Opacity = msgVis;
        ApprovalCapsuleHost.Visibility = IsCapsuleRendered(IslandState.Approval)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApprovalCapsuleHost.IsHitTestVisible = _state == IslandState.Approval && msgOp > 0.5;
        if (animateMotion)
        {
            double aScale = 0.96 + 0.04 * msgVis;
            ApprovalCapsuleScale.ScaleX = aScale;
            ApprovalCapsuleScale.ScaleY = aScale;
        }
        else
        {
            ApprovalCapsuleScale.ScaleX = ApprovalCapsuleScale.ScaleY = 1.0;
        }

        OtpCapsuleHost.Opacity = msgVis;
        OtpCapsuleHost.Visibility = IsCapsuleRendered(IslandState.Otp)
            ? Visibility.Visible
            : Visibility.Collapsed;
        OtpCapsuleHost.IsHitTestVisible = _state == IslandState.Otp && msgOp > 0.5;

        SmartClipCapsuleHost.Opacity = msgVis;
        SmartClipCapsuleHost.Visibility = IsCapsuleRendered(IslandState.SmartClip)
            ? Visibility.Visible
            : Visibility.Collapsed;
        SmartClipCapsuleHost.IsHitTestVisible = _state == IslandState.SmartClip && msgOp > 0.5;

        bool canShowL1Content = _state == IslandState.L1 && !_isAutoHidden && _activeMessage == null && _activeHwAlert == null && !_isOsdVisible && statusOp < 0.25 && msgOp < 0.15;
        bool showL1Music = canShowL1Content && _mediaState.IsPlaying;
        L1MusicStrip.Visibility = showL1Music ? Visibility.Visible : Visibility.Collapsed;
        L1MusicStrip.Opacity = showL1Music ? SmoothStep01(1.0 - Math.Max(statusOp, msgOp) * 3.5) : 0;
        UpdateL1WaveRunningState(showL1Music);

        bool showL1Live = canShowL1Content && !showL1Music && HasL1LiveActivity();
        L1LiveStrip.Visibility = showL1Live ? Visibility.Visible : Visibility.Collapsed;
        L1LiveStrip.Opacity = showL1Live ? SmoothStep01(1.0 - Math.Max(statusOp, msgOp) * 3.5) : 0;

        bool showL1Idle = canShowL1Content && !showL1Music && !showL1Live;
        IdlePillContent.Visibility = showL1Idle ? Visibility.Visible : Visibility.Collapsed;
        IdlePillContent.Opacity = showL1Idle ? SmoothStep01(1.0 - Math.Max(statusOp, msgOp) * 3.8) : 0;

        bool showL2Ai = !_isOsdVisible && statusOp > 0.14;
        double l2ContentVis = SmoothStep01((statusOp - 0.16) / 0.84);
        L2AiBar.Visibility = showL2Ai ? Visibility.Visible : Visibility.Collapsed;
        L2AiBar.Opacity = showL2Ai ? l2ContentVis : 0;
        L2AiBar.IsHitTestVisible = _state == IslandState.L2 && statusOp > 0.72;

        bool showL2Media = !_isOsdVisible && statusOp > 0.14 && (_state == IslandState.L2 ? _mediaState.IsPlaying : _hadL2MediaVisible);
        L2MediaRow.Visibility = showL2Media ? Visibility.Visible : Visibility.Collapsed;
        L2MediaRow.Opacity = showL2Media ? l2ContentVis : 0;
        L2MediaRow.IsHitTestVisible = _state == IslandState.L2 && _mediaState.IsPlaying && statusOp > 0.72;

        if (animateMotion)
        {
            double l2Scale = 0.97 + 0.03 * l2ContentVis;
            double l2SlideY = (1.0 - l2ContentVis) * -4.0;
            L2AiBarScale.ScaleX = L2AiBarScale.ScaleY = l2Scale;
            L2AiBarSlide.Y = l2SlideY;
            L2MediaRowScale.ScaleX = L2MediaRowScale.ScaleY = l2Scale;
            L2MediaRowSlide.Y = l2SlideY;
        }
        else
        {
            L2AiBarScale.ScaleX = L2AiBarScale.ScaleY = 1.0;
            L2AiBarSlide.Y = 0;
            L2MediaRowScale.ScaleX = L2MediaRowScale.ScaleY = 1.0;
            L2MediaRowSlide.Y = 0;
        }
    }

    private TimeSpan GetBackdropRefreshInterval()
    {
        // Conservative cadence keeps idle & expanded CPU low; L1 collapsed never runs this timer.
        if (!_config.Current.HideFromCapture)
            return TimeSpan.FromMilliseconds(2200);

        return _state switch
        {
            IslandState.L3 => TimeSpan.FromMilliseconds(480),
            IslandState.L2 => TimeSpan.FromMilliseconds(560),
            _ => TimeSpan.FromMilliseconds(1000)
        };
    }

    private void OnSpringSettled()
    {
        // Shrink GlassClipHost down to exact settled bounds (164x30 at L1 idle = 39x smaller raster area!)
        ResizeGlassClipHost(_spring.Width.Value, _spring.Height.Value);
        double w = Math.Max(120, _spring.Width.Value);
        double h = Math.Max(28, _spring.Height.Value);
        double r = Math.Clamp(_spring.CornerRadius.Value, 12, Math.Min(h * 0.5, 28));
        _glassClip.Rect = new Rect((_glassHostW - w) * 0.5, 0, w, h);
        _glassClip.RadiusX = r;
        _glassClip.RadiusY = r;
        SyncAcrylicSurfaceForCurrentState(triggerRefresh: false);
    }

    private void ComputeAndAnimateState(bool snappy = false)
    {
        UpdateAutoHideVisibility();
        UpdateDynamicKeyline();
        SyncAcrylicSurfaceForCurrentState(triggerRefresh: false);

        bool reduceMotion = !SystemParameters.ClientAreaAnimation;
        void ApplyTarget(double w, double h, double r, double statusOp, double panelOp, double msgOp, bool isSnappy)
        {
            // Pre-size GlassClipHost ONCE to cover transition bounding box -> 0 layout thrash during spring!
            ResizeGlassClipHost(Math.Max(_spring.Width.Value, w), Math.Max(_spring.Height.Value, h));
            if (reduceMotion)
            {
                _spring.SnapTo(w, h, r, statusOp, panelOp, msgOp);
                OnSpringSettled();
            }
            else
            {
                _spring.SetTargets(w, h, r, statusOp, panelOp, msgOp, isSnappy);
            }
        }

        if (_state == IslandState.L3)
        {
            SwitchGlassFilterLayer(expandedMenu: true);
            _backdropTimer.Interval = GetBackdropRefreshInterval();
            RefreshBackdropNow();
            // Hide L2 status bar when L3 opens — single clean Apple navigation bar at top!
            ApplyTarget(L3Width, L3Height, 28, statusOp: 0, panelOp: 1, msgOp: 0, isSnappy: snappy);
            return;
        }

        SwitchGlassFilterLayer(expandedMenu: false);

        if (_state == IslandState.DropZone)
        {
            _activeCapsuleOwner = IslandState.DropZone;
            ApplyTarget(DropZoneWidth, DropZoneHeight, 26, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.Approval)
        {
            _activeCapsuleOwner = IslandState.Approval;
            ApplyTarget(ApprovalWidth, ApprovalHeight, 22, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.Otp)
        {
            _activeCapsuleOwner = IslandState.Otp;
            ApplyTarget(OtpWidth, OtpHeight, 22, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.SmartClip)
        {
            _activeCapsuleOwner = IslandState.SmartClip;
            ApplyTarget(SmartClipWidth, SmartClipHeight, SmartClipHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.AiAgent)
        {
            _activeCapsuleOwner = IslandState.AiAgent;
            ApplyTarget(AiAgentWidth, AiAgentHeight, AiAgentHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: true);
            return;
        }

        if (_state == IslandState.Notification && _activeMessage != null)
        {
            _activeCapsuleOwner = IslandState.Notification;
            // Light-open dedicated notification capsule (NO status bar!)
            ApplyTarget(NotificationWidth, NotificationHeight, NotificationHeight * 0.5, statusOp: 0, panelOp: 0, msgOp: 1, isSnappy: snappy);
            return;
        }

        if (_state == IslandState.HardwareAlert && _activeHwAlert != null)
        {
            _activeCapsuleOwner = IslandState.HardwareAlert;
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
            _hadL2MediaVisible = _mediaState.IsPlaying;
            _backdropTimer.Interval = GetBackdropRefreshInterval();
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

    private void ShowHardwareMicroAlert(HardwareAlertEvent alert, double? customDurationSec = null, Action? onClick = null)
    {
        if (_state == IslandState.L3)
        {
            ShowPanelInlineToast($"{alert.Title} · {alert.Subtitle}");
            return;
        }
        // Do not override an active Computer Use session, Approval, or WeChat/QQ notification capsule
        if (IsActiveComputerUseCapsule || _state == IslandState.Approval) return;
        if (_state == IslandState.Notification && _activeMessage != null) return;

        _activeHwAlert = alert;
        _hwAlertClickAction = onClick;
        HardwareAlertHost.Cursor = onClick != null ? Cursors.Hand : Cursors.Arrow;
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
                        _aiAgentDoneTimer.Stop();
                        _aiAgentIsDoneBanner = false;
                        ApplyAiAgentCapsuleTheme(completed: false);
                        AiAgentTitleText.Text = OpenSkyDesktopAgent.FormatConciseStatus(title, 12);
                        AiAgentStepBadge.Text = "实时状态";
                        AiAgentStepText.Text = OpenSkyDesktopAgent.FormatConciseStatus(status, 24);
                        AiAgentStopBtn.Visibility = Visibility.Collapsed;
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
        _hwAlertClickAction = null;
        HardwareAlertHost.Cursor = Cursors.Arrow;
        if (_state == IslandState.HardwareAlert)
        {
            _state = IslandState.L1;
            ComputeAndAnimateState();
        }
        UpdateAutoHideVisibility();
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
        if (_state is IslandState.Approval or IslandState.AiAgent)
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

    private async Task OnSystemTickAsync()
    {
        if (_systemTickBusy) return;
        _systemTickBusy = true;
        try
        {
            // Never hide the Island via FullScreenHide while actively executing Computer Use or waiting for Approval!
            bool protectVisible = IsActiveComputerUseCapsule || _aiIsStreaming || _state == IslandState.Approval;
            bool checkFull = _config.Current.FullScreenHide && !protectVisible;
            IntPtr hwnd = _hwnd;

            bool shouldHide = await Task.Run(() => checkFull && _sysMonitor.IsForegroundFullScreen(hwnd));

            if (shouldHide && !_isFullScreenHidden)
            {
                _isFullScreenHidden = true;
                Visibility = Visibility.Hidden;
                _backdropTimer.Stop();
                StopAudioVisualizer();
                StopL1WaveAnimation();
                UpdateDawnBeaconState(false);
            }
            else if (!shouldHide && _isFullScreenHidden)
            {
                _isFullScreenHidden = false;
                Visibility = Visibility.Visible;
                UpdateL1WaveRunningState(_state == IslandState.L1 && _mediaState.IsPlaying && _activeMessage == null && !_isOsdVisible);
                SyncAcrylicSurfaceForCurrentState(triggerRefresh: true);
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
        if (IsActiveComputerUseCapsule) return;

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
            if (IsActiveComputerUseCapsule || _state == IslandState.Approval) return;

            // Smart burst merging: increment count if same source & sender while notification capsule is already open
            bool sameSenderBurst = _state == IslandState.Notification &&
                                   _activeMessage != null &&
                                   _activeMessage.Source == msg.Source &&
                                   string.Equals(_activeMessage.Sender, msg.Sender, StringComparison.Ordinal);

            _activeMessageBurstCount = sameSenderBurst ? _activeMessageBurstCount + 1 : 1;
            _activeMessage = msg;

            // Strict privacy mode for WeChat & QQ, plus optional masking for generic system notifications
            string line1 = msg.Source == IslandMessageSource.System && _config.Current.MaskGenericSystemNotifications
                ? (string.IsNullOrWhiteSpace(msg.AppName) ? "系统通知" : msg.AppName)
                : (string.IsNullOrWhiteSpace(msg.Sender) ? msg.AppName : msg.Sender);
            string line2 = msg.Source switch
            {
                IslandMessageSource.WeChat => string.Equals(line1, "微信", StringComparison.Ordinal)
                    ? (_activeMessageBurstCount > 1 ? $"收到 {_activeMessageBurstCount} 条新的微信消息" : "收到一条新的微信消息")
                    : (_activeMessageBurstCount > 1 ? $"发来 {_activeMessageBurstCount} 条微信消息" : "发来一条微信消息"),
                IslandMessageSource.QQ => string.Equals(line1, "QQ", StringComparison.Ordinal)
                    ? (_activeMessageBurstCount > 1 ? $"收到 {_activeMessageBurstCount} 条新的 QQ 消息" : "收到一条新的 QQ 消息")
                    : (_activeMessageBurstCount > 1 ? $"发来 {_activeMessageBurstCount} 条 QQ 消息" : "发来一条 QQ 消息"),
                _ => _config.Current.MaskGenericSystemNotifications
                    ? "收到新通知 · 点击查看详情"
                    : (string.IsNullOrWhiteSpace(msg.Preview) ? $"{msg.AppName} 新通知" : msg.Preview)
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
            bool prevHasTrack = _mediaState.HasTrack;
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
            {
                if (prevHasTrack == snapshot.HasTrack && snapshot.HasTrack && _musicTitleText != null)
                    UpdateMusicPanelInPlace();
                else
                    LoadMusicPanel();
            }
        });
    }

    private void OnLyricsChanged(IReadOnlyList<(TimeSpan Time, string Text)> lyrics)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _currentLyricIndex = -1;
            UpdateCompactLyricDisplay();
            if (_state == IslandState.L3 && _currentPanelKey == "音乐")
            {
                if (_lyricStack != null) RebuildMusicLyricsOnly();
                else LoadMusicPanel();
            }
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
        if (shouldRun && !_isFullScreenHidden && !_isAutoHidden)
        {
            if (!_l1WaveRunning)
            {
                _l1WaveRunning = true;
                _l1WaveTimer ??= CreateL1WaveTimer();
                _l1WaveTimer.Start();
            }
        }
        else
        {
            StopL1WaveAnimation();
        }
    }

    private DispatcherTimer CreateL1WaveTimer()
    {
        var t = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(55) };
        t.Tick += OnL1WaveFrame;
        return t;
    }

    private void StopL1WaveAnimation()
    {
        if (!_l1WaveRunning) return;
        _l1WaveRunning = false;
        _l1WaveTimer?.Stop();
    }

    // ~18fps DispatcherTimer waveform (avoids forcing WPF 144Hz/240Hz CompositionTarget.Rendering redraw storms)
    private void OnL1WaveFrame(object? sender, EventArgs e)
    {
        if (!_mediaState.IsPlaying || _state != IslandState.L1 || _isAutoHidden || _isFullScreenHidden || L1MusicStrip.Visibility != Visibility.Visible)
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
                _musicTimeText.Text = $"{pos:mm\\:ss}";
            if (_musicTotalTimeText != null)
                _musicTotalTimeText.Text = $"{_mediaState.Duration:mm\\:ss}";
        }

        if (!_mediaState.HasTimeline) return;

        var lyrics = _media.CurrentLyrics;
        if (lyrics.Count == 0) return;

        int idx = LyricsService.FindActiveLyricIndex(lyrics, pos);
        if (idx == _currentLyricIndex || idx < 0) return;

        int prevIdx = _currentLyricIndex;
        _currentLyricIndex = idx;
        UpdateCompactLyricDisplay();

        if (_state == IslandState.L3 && _currentPanelKey == "音乐" && _lyricStack != null)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            void StyleLyricLine(int lineIdx, bool active)
            {
                if (lineIdx < 0 || lineIdx >= _lyricStack.Children.Count) return;
                if (_lyricStack.Children[lineIdx] is not TextBlock tb) return;
                tb.Foreground = active ? BrushTextPrimary : BrushTextSecondary;
                tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                if (SystemParameters.ClientAreaAnimation)
                {
                    tb.BeginAnimation(OpacityProperty, new DoubleAnimation(active ? 1.0 : 0.40, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
                    if (tb.RenderTransform is ScaleTransform sc)
                    {
                        double targetScale = active ? 1.07 : 0.96;
                        sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
                        sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
                    }
                }
                else
                {
                    tb.Opacity = active ? 1.0 : 0.40;
                    if (tb.RenderTransform is ScaleTransform sc) sc.ScaleX = sc.ScaleY = active ? 1.07 : 0.96;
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

            if (prevIdx >= 0) StyleLyricLine(prevIdx, active: false);
            StyleLyricLine(idx, active: true);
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

    // ==================== Interactive Approval Queue, Mail OTP, Smart Clipboard & Download Live Activity ====================
    private Task<(string Decision, string Reason)> HandleIncomingApprovalRequestAsync(System.Text.Json.JsonElement args, System.Threading.CancellationToken ct)
    {
        string title = args.TryGetProperty("title", out var t) ? (t.GetString() ?? "Antigravity 请求权限") : "Antigravity 请求权限";
        string detail = args.TryGetProperty("detail", out var d) ? (d.GetString() ?? "") : "";
        string source = args.TryGetProperty("source", out var s) ? (s.GetString() ?? "Antigravity") : "Antigravity";
        int timeoutSec = args.TryGetProperty("timeout_sec", out var ts) && ts.TryGetInt32(out int v) ? Math.Clamp(v, 10, 60) : 45;

        _messages.MarkMcpActivity(source, timeoutSec + 10);
        return _approvalQueue.EnqueueAsync(title, detail, source, timeoutSec, ct);
    }

    /// <summary>
    /// Pure decision rule for MCP external permission approval completion:
    /// when no further approval item is queued, the Island MUST retract directly to L1 / Auto-Hide
    /// and NEVER detour through L2 even while the cursor is still over the Allow/Deny button
    /// (including when AutoHide is enabled but live music/activity keeps L1 visible).
    /// </summary>
    public static (bool StayInApproval, bool RetractDirectlyToL1, bool SuppressHover, bool SuppressEdgeWake) ComputeApprovalCompletionTransition(
        bool hasNextPendingApproval,
        bool isPointerOver,
        bool willAutoHide = false)
    {
        if (hasNextPendingApproval)
            return (StayInApproval: true, RetractDirectlyToL1: false, SuppressHover: false, SuppressEdgeWake: false);
        if (willAutoHide)
            return (StayInApproval: false, RetractDirectlyToL1: true, SuppressHover: false, SuppressEdgeWake: true);
        return (StayInApproval: false, RetractDirectlyToL1: true, SuppressHover: isPointerOver, SuppressEdgeWake: false);
    }

    private void OnExternalApprovalQueueChanged(ExternalApprovalItem? active, int waitingCount)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool willAutoHide = active == null && ShouldAutoHideInL1(ignorePointerOver: true);
            var transition = ComputeApprovalCompletionTransition(active != null, _isPointerOver, willAutoHide);
            if (transition.StayInApproval && active != null)
            {
                // Clean up any active L3 panel resources cleanly before morphing into Approval capsule
                if (_state == IslandState.L3)
                {
                    try { _panelLoadCts?.Cancel(); } catch { }
                    _panelGeneration++;
                    StopAudioVisualizer();
                    StopAiThinkingDotsAnimation();
                    DismissAiPopoverIfOpen();
                    PanelInlineToast.Visibility = Visibility.Collapsed;
                    _isPanelPinned = false;
                    UpdatePanelPinVisual();
                    _currentPanelKey = "";
                }
                _approvalResolvedByUser = false;
                _externalApprovalSource = active.Source;
                ApprovalTitleText.Text = waitingCount > 0 ? $"{active.Title} (+{waitingCount})" : active.Title;
                ApprovalDetailText.Text = string.IsNullOrWhiteSpace(active.Detail) ? "点击允许继续执行，或拒绝中止" : active.Detail;
                ApprovalTextZone.ToolTip = $"{active.Title}\n{active.Detail}\n（来源：{active.Source} · 待审队列：{waitingCount + 1} 项）";

                _enterL2Timer.Stop();
                _leaveL2Timer.Stop();
                _hwAlertDismissTimer.Stop();
                _smartClipDismissTimer.Stop();
                _state = IslandState.Approval;
                ComputeAndAnimateState(snappy: true);
            }
            else if (_state == IslandState.Approval && transition.RetractDirectlyToL1)
            {
                // Retract directly to L1 / Auto-Hide — NEVER detour through L2 ("主界面")!
                _enterL2Timer.Stop();
                _leaveL2Timer.Stop();
                _suppressHoverUntilLeave = transition.SuppressHover;
                if (transition.SuppressEdgeWake)
                {
                    _isPointerOver = false;
                    _suppressEdgeWakeUntilMs = Environment.TickCount64 + 500;
                }
                else if (_approvalResolvedByUser)
                {
                    // When staying visible as L1 (AutoHide off or music/live activity active),
                    // keep hover suppressed until pointer leaves to guarantee zero bounce to L2.
                    _suppressHoverUntilLeave = true;
                }
                _approvalResolvedByUser = false;

                _state = IslandState.L1;
                ComputeAndAnimateState(snappy: true);
            }
            UpdateAutoHideVisibility();
        });
    }

    private void ResolveExternalApproval(string decision, string reason)
    {
        _approvalResolvedByUser = true;
        _approvalQueue.ResolveCurrent(decision, reason);
    }

    private void OnMailWatermarkUpdated(string accountId, uint lastSeenUid, uint uidValidity)
    {
        var acc = _config.Current.MailAccounts.FirstOrDefault(a => a.Id == accountId);
        if (acc == null) return;
        if (acc.LastSeenUid == lastSeenUid && acc.UidValidity == uidValidity) return;
        acc.LastSeenUid = lastSeenUid;
        acc.UidValidity = uidValidity;
        _config.Save();
    }

    private void OnMailOtpArrived(MailMessageItem mail)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (string.IsNullOrWhiteSpace(mail.OtpCode)) return;
            _activeOtpMail = mail;
            string code = mail.OtpCode;
            string formatted = code.Length == 6 && code.All(char.IsDigit) ? $"{code[..3]} {code[3..]}" : code;

            if (_config.Current.MailAutoCopyOtp)
                CopyOtpToClipboardWithAutoClear(code);

            // Never abruptly kill an active L3 panel or Approval capsule!
            if (_state == IslandState.L3)
            {
                ShowPanelInlineToast($"{mail.SenderName} 验证码：{formatted}{(_config.Current.MailAutoCopyOtp ? "（已复制）" : "")}");
                if (_currentPanelKey == "消息")
                    _ = LoadMessagesPanelAsync();
                return;
            }

            if (_state != IslandState.Approval && !IsActiveComputerUseCapsule)
            {
                OtpSourceText.Text = $"{mail.SenderName} · 验证码";
                OtpCodeText.Text = formatted;
                OtpCopyBtnText.Text = _config.Current.MailAutoCopyOtp ? "已复制" : "复制";

                _leaveL2Timer.Stop();
                _state = IslandState.Otp;
                ComputeAndAnimateState(snappy: true);
                _otpDismissTimer.Interval = TimeSpan.FromSeconds(12);
                _otpDismissTimer.Stop();
                _otpDismissTimer.Start();
            }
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
            // Snapshot previous clipboard text so auto-clear restores user's workflow instead of wiping it
            if (Clipboard.ContainsText())
            {
                string existing = Clipboard.GetText();
                if (!string.Equals(existing.Trim(), code, StringComparison.Ordinal))
                    _savedClipboardBeforeOtp = existing;
            }
            else
            {
                _savedClipboardBeforeOtp = null;
            }

            _ignoreNextClipboardText = code;
            _lastAutoCopiedOtp = code;
            _otpClipClearRetries = 0;
            Clipboard.SetText(code);
            _otpClipClearTimer.Interval = TimeSpan.FromSeconds(45);
            _otpClipClearTimer.Stop();
            _otpClipClearTimer.Start();
        }
        catch { }
    }

    private void TryClearAutoCopiedOtp()
    {
        _otpClipClearTimer.Stop();
        if (string.IsNullOrEmpty(_lastAutoCopiedOtp)) return;
        try
        {
            if (Clipboard.ContainsText() &&
                string.Equals(Clipboard.GetText().Trim(), _lastAutoCopiedOtp, StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(_savedClipboardBeforeOtp))
                {
                    _ignoreNextClipboardText = _savedClipboardBeforeOtp.Trim();
                    Clipboard.SetText(_savedClipboardBeforeOtp);
                }
                else
                {
                    _ignoreNextClipboardText = "";
                    Clipboard.Clear();
                }
            }
            _lastAutoCopiedOtp = "";
            _savedClipboardBeforeOtp = null;
            _otpClipClearRetries = 0;
        }
        catch
        {
            if (++_otpClipClearRetries <= 3)
            {
                _otpClipClearTimer.Interval = TimeSpan.FromMilliseconds(350);
                _otpClipClearTimer.Start();
            }
            else
            {
                _lastAutoCopiedOtp = "";
                _savedClipboardBeforeOtp = null;
                _otpClipClearRetries = 0;
            }
        }
    }

    private void DismissOtpCapsule(bool forceToL1 = false)
    {
        _otpDismissTimer.Stop();
        _activeOtpMail = null;
        if (_state == IslandState.Otp)
        {
            if (forceToL1)
            {
                _enterL2Timer.Stop();
                _leaveL2Timer.Stop();
                _suppressHoverUntilLeave = _isPointerOver && !_config.Current.AutoHideEnabled;
                if (_config.Current.AutoHideEnabled) _isPointerOver = false;
                _state = IslandState.L1;
            }
            else
            {
                _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
            }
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

    private void DismissSmartClipCapsule(bool forceToL1 = false)
    {
        _smartClipDismissTimer.Stop();
        _activeSmartClip = null;
        if (_state == IslandState.SmartClip)
        {
            if (forceToL1)
            {
                _enterL2Timer.Stop();
                _leaveL2Timer.Stop();
                _suppressHoverUntilLeave = _isPointerOver && !_config.Current.AutoHideEnabled;
                if (_config.Current.AutoHideEnabled) _isPointerOver = false;
                _state = IslandState.L1;
            }
            else
            {
                _state = _isPointerOver ? IslandState.L2 : IslandState.L1;
            }
            ComputeAndAnimateState();
            UpdateAutoHideVisibility();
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
        if (_hwnd == IntPtr.Zero || _trayIcon != null) return;
        _trayIcon = new NativeTrayIcon(_hwnd, "Windows Island");
        _trayIcon.AddMenuItem("打开控制中心", () => Dispatcher.BeginInvoke(() => { _sessionSnoozed = false; OpenPanel("控制"); Activate(); }));
        _trayIcon.AddMenuItem("外观与设置", () => Dispatcher.BeginInvoke(() => { _sessionSnoozed = false; OpenPanel("设置"); Activate(); }));
        _trayIcon.AddSeparator();
        _trayIcon.AddMenuItem("本次隐藏灵动岛（暂不打扰）", () => Dispatcher.BeginInvoke(SnoozeIslandOnce));
        _trayIcon.AddMenuItem("恢复显示灵动岛", () => Dispatcher.BeginInvoke(() => { _sessionSnoozed = false; UpdateAutoHideVisibility(); SummonIsland(focusAiInput: false); Activate(); }));
        _trayIcon.AddSeparator();
        _trayIcon.AddMenuItem("退出 Windows Island", () => Dispatcher.BeginInvoke(() => Application.Current.Shutdown()));

        _trayIcon.LeftClick += () => Dispatcher.BeginInvoke(() =>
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
        _trayIcon.DoubleClick += () => Dispatcher.BeginInvoke(() => { _sessionSnoozed = false; OpenPanel("控制"); Activate(); });
    }
}
