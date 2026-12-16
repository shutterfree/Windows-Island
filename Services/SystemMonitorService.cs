using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Media;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Island.Services;

public sealed record ActiveAppItem(string Name, string Path, IntPtr Hwnd, ImageSource? Icon);
public sealed record InstalledAppItem(string Name, string Path);
public sealed record PlaybackDeviceItem(string Id, string Name, string FullName, bool IsDefault);

public sealed class SystemMonitorService : IMMNotificationClient, IDisposable
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint GW_OWNER = 4;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;
    private const uint SHERB_NOCONFIRMATION = 0x00000001;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    private enum QUERY_USER_NOTIFICATION_STATE
    {
        QUNS_NOT_PRESENT = 1, QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3,
        QUNS_PRESENTATION_MODE = 4, QUNS_ACCEPTS_NOTIFICATIONS = 5, QUNS_QUIET_TIME = 6, QUNS_APP = 7
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    private const uint KEYEVENTF_KEYUP = 0x0002;
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE pquns);
    [DllImport("shell32.dll")] private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr hObject);
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private static string TryGetProcessPathFast(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(260);
            int size = sb.Capacity;
            return QueryFullProcessImageName(hProc, 0, sb, ref size) ? sb.ToString() : "";
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    public static string GetForegroundProcessName()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return "";
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0) return "";
            string path = TryGetProcessPathFast(pid);
            if (!string.IsNullOrEmpty(path))
                return Path.GetFileNameWithoutExtension(path);
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch { return ""; }
    }

    public static bool IsProcessInForeground(params string[] processNames)
    {
        if (processNames == null || processNames.Length == 0) return false;
        string fgName = GetForegroundProcessName();
        if (string.IsNullOrEmpty(fgName)) return false;
        foreach (string candidate in processNames)
        {
            if (fgName.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
                fgName.Contains(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static readonly string[] ScreenshotProcessNames =
    {
        "ScreenClippingHost", "SnippingTool", "ScreenSketch", "Snipaste", "PixPin",
        "ShareX", "FSCapture", "PicPick", "Greenshot", "Lightshot", "Flameshot", "Shottr"
    };

    private static readonly string[] ScreenshotClassKeywords =
    {
        "Snapshot", "ScreenShot", "Screenshot", "WXCapture", "ScreenClip",
        "CaptureOverlay", "Snip", "QQScreen", "WeChatScreen", "ScreenCapture"
    };

    /// <summary>
    /// Detects whether a screenshot/screen-clipping overlay (Win+Shift+S, WeChat Alt+A, QQ Ctrl+Alt+A, Snipaste, PixPin, etc.)
    /// currently owns foreground focus so the Island avoids collapsing or hiding itself right as the user takes a screenshot.
    /// </summary>
    public static bool IsScreenshotToolForeground()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;

            string fgProc = GetForegroundProcessName();
            foreach (string sp in ScreenshotProcessNames)
            {
                if (fgProc.Equals(sp, StringComparison.OrdinalIgnoreCase) ||
                    fgProc.Contains(sp, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            var clsSb = new StringBuilder(128);
            if (GetClassName(fg, clsSb, clsSb.Capacity) > 0)
            {
                string cls = clsSb.ToString();
                foreach (string kw in ScreenshotClassKeywords)
                {
                    if (cls.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            // WeChat / QQ screenshot overlays are fullscreen windows owned by Weixin/WeChat/QQ/WeChatAppEx
            if (fgProc.Contains("Weixin", StringComparison.OrdinalIgnoreCase) ||
                fgProc.Contains("WeChat", StringComparison.OrdinalIgnoreCase) ||
                fgProc.Equals("QQ", StringComparison.OrdinalIgnoreCase) ||
                fgProc.Equals("TIM", StringComparison.OrdinalIgnoreCase))
            {
                if (GetWindowRect(fg, out RECT wr))
                {
                    IntPtr hMon = MonitorFromWindow(fg, 2);
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
                    {
                        int mw = Math.Max(1, mi.rcMonitor.Right - mi.rcMonitor.Left);
                        int mh = Math.Max(1, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                        int ww = wr.Right - wr.Left;
                        int wh = wr.Bottom - wr.Top;
                        if (ww >= mw - 4 && wh >= mh - 4)
                            return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private readonly IconCacheService _iconCache;
    private MMDeviceEnumerator? _deviceEnumerator;
    private MMDevice? _volumeDevice;
    private readonly object _audioLock = new();
    private double _lastVolume = -1;
    private long _lastBytesReceived;
    private DateTime _lastNetSampleTime = DateTime.MinValue;
    private CancellationTokenSource? _brightnessDebounceCts;
    private bool _disposed;

    public event Action<double>? VolumeChanged;
    public event Action<string>? DefaultAudioDeviceChanged;

    public SystemMonitorService(IconCacheService iconCache)
    {
        _iconCache = iconCache;
    }

    public void StartAudioMonitoring()
    {
        lock (_audioLock)
        {
            if (_disposed) return;
            try
            {
                _deviceEnumerator ??= new MMDeviceEnumerator();
                _deviceEnumerator.RegisterEndpointNotificationCallback(this);
                AttachDefaultAudioEndpoint();
            }
            catch { }
        }
    }

    private void AttachDefaultAudioEndpoint()
    {
        lock (_audioLock)
        {
            try
            {
                if (_deviceEnumerator == null) return;
                var device = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (_volumeDevice?.ID == device.ID)
                {
                    device.Dispose();
                    return;
                }
                if (_volumeDevice != null)
                {
                    _volumeDevice.AudioEndpointVolume.OnVolumeNotification -= OnEndpointVolumeNotification;
                    _volumeDevice.Dispose();
                }
                _volumeDevice = device;
                _lastVolume = device.AudioEndpointVolume.MasterVolumeLevelScalar * 100.0;
                device.AudioEndpointVolume.OnVolumeNotification += OnEndpointVolumeNotification;
            }
            catch { }
        }
    }

    private void OnEndpointVolumeNotification(AudioVolumeNotificationData data)
    {
        double vol = data.MasterVolume * 100.0;
        if (Math.Abs(vol - _lastVolume) < 0.8) return;
        _lastVolume = vol;
        VolumeChanged?.Invoke(vol);
    }

    public double GetCurrentVolume()
    {
        lock (_audioLock)
        {
            try
            {
                if (_volumeDevice == null) AttachDefaultAudioEndpoint();
                return _volumeDevice != null ? _volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar * 100.0 : 50.0;
            }
            catch { return 50.0; }
        }
    }

    public void SetVolume(double percent)
    {
        lock (_audioLock)
        {
            try
            {
                if (_volumeDevice == null) AttachDefaultAudioEndpoint();
                if (_volumeDevice != null)
                {
                    float scalar = (float)Math.Clamp(percent / 100.0, 0.0, 1.0);
                    _lastVolume = scalar * 100.0;
                    _volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar = scalar;
                }
            }
            catch { }
        }
    }

    public string SampleDownloadSpeed()
    {
        try
        {
            long bytesReceived = 0;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                {
                    bytesReceived += ni.GetIPStatistics().BytesReceived;
                }
            }

            var now = DateTime.UtcNow;
            if (_lastNetSampleTime == DateTime.MinValue || bytesReceived < _lastBytesReceived)
            {
                _lastBytesReceived = bytesReceived;
                _lastNetSampleTime = now;
                return "0K↓";
            }

            double seconds = Math.Max(0.5, (now - _lastNetSampleTime).TotalSeconds);
            long bps = (long)((bytesReceived - _lastBytesReceived) / seconds);
            _lastBytesReceived = bytesReceived;
            _lastNetSampleTime = now;
            return $"{FormatSpeed(bps)}↓";
        }
        catch
        {
            return "0K↓";
        }
    }

    private static string FormatSpeed(long bytesPerSec)
    {
        if (bytesPerSec >= 1024 * 1024) return $"{bytesPerSec / 1024.0 / 1024.0:F1}M";
        if (bytesPerSec >= 1024) return $"{bytesPerSec / 1024.0:F0}K";
        return $"{bytesPerSec}B";
    }

    public bool IsForegroundFullScreen(IntPtr selfHwnd)
    {
        try
        {
            if (SHQueryUserNotificationState(out var state) == 0 &&
                (state == QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY ||
                 state == QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN ||
                 state == QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE))
            {
                return true;
            }
        }
        catch { }

        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == selfHwnd) return false;

        try
        {
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0) return false;
            using var proc = Process.GetProcessById((int)pid);
            string pName = proc.ProcessName;
            if (pName.Contains("explorer", StringComparison.OrdinalIgnoreCase) ||
                pName.Contains("wallpaper", StringComparison.OrdinalIgnoreCase) ||
                pName.Contains("desktop", StringComparison.OrdinalIgnoreCase) ||
                pName.Contains("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                pName.Contains("ShellExperienceHost", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (GetWindowRect(fg, out RECT appRect))
            {
                IntPtr hMonitor = MonitorFromWindow(fg, 2);
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref mi))
                {
                    return appRect.Left <= mi.rcMonitor.Left &&
                           appRect.Top <= mi.rcMonitor.Top &&
                           appRect.Right >= mi.rcMonitor.Right &&
                           appRect.Bottom >= mi.rcMonitor.Bottom;
                }
            }
        }
        catch { }

        return false;
    }

    public Task<List<ActiveAppItem>> GetTopActiveAppsAsync(IntPtr selfHwnd, IReadOnlyDictionary<string, int> launchCounts, int maxCount = 4)
    {
        var countsSnapshot = new Dictionary<string, int>(launchCounts, StringComparer.OrdinalIgnoreCase);
        return Task.Run(() =>
        {
            var running = new List<(string Name, string Path, IntPtr Hwnd)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            EnumWindows((hWnd, _) =>
            {
                if (hWnd == selfHwnd || !IsWindowVisible(hWnd) || GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;
                if ((GetWindowLong(hWnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;

                var sb = new StringBuilder(128);
                if (GetWindowText(hWnd, sb, sb.Capacity) == 0) return true;

                try
                {
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    using var proc = Process.GetProcessById((int)pid);
                    string pName = proc.ProcessName;
                    if (pName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                        pName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                        pName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ||
                        pName.Equals("SearchApp", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (seen.Add(pName))
                    {
                        string path = TryGetProcessPathFast(pid);
                        running.Add((pName, path, hWnd));
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);

            var sorted = running
                .OrderByDescending(x => countsSnapshot.TryGetValue(x.Name, out int c) ? c : 0)
                .ToList();

            if (sorted.Count < maxCount)
            {
                string pinnedPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
                if (Directory.Exists(pinnedPath))
                {
                    try
                    {
                        var pinned = Directory.GetFiles(pinnedPath, "*.lnk")
                            .Select(f => (Name: Path.GetFileNameWithoutExtension(f), Path: f))
                            .OrderByDescending(x => countsSnapshot.TryGetValue(x.Name, out int c) ? c : 0);
                        foreach (var p in pinned)
                        {
                            if (seen.Add(p.Name))
                                sorted.Add((p.Name, p.Path, IntPtr.Zero));
                            if (sorted.Count >= maxCount) break;
                        }
                    }
                    catch { }
                }
            }

            return sorted.Take(maxCount)
                .Select(a => new ActiveAppItem(a.Name, a.Path, a.Hwnd, _iconCache.GetWindowIcon(a.Hwnd, a.Path)))
                .ToList();
        });
    }

    public static Task<List<InstalledAppItem>> ScanInstalledAppsAsync(CancellationToken token = default)
    {
        return Task.Run(() =>
        {
            var list = new List<InstalledAppItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] dirs =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            };

            foreach (string dir in dirs)
            {
                if (token.IsCancellationRequested) break;
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (string f in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
                    {
                        if (token.IsCancellationRequested) break;
                        if (f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".url", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            string name = Path.GetFileNameWithoutExtension(f);
                            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.')) continue;
                            if (seen.Add(name)) list.Add(new InstalledAppItem(name, f));
                        }
                    }
                }
                catch { }
            }

            return list.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Take(120).ToList();
        }, token);
    }

    public static void ActivateWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);

            IntPtr fg = GetForegroundWindow();
            uint curTid = GetCurrentThreadId();
            uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            uint targetTid = GetWindowThreadProcessId(hwnd, out _);
            bool attachedFg = fgTid != 0 && fgTid != curTid && AttachThreadInput(curTid, fgTid, true);
            bool attachedTarget = targetTid != 0 && targetTid != curTid && targetTid != fgTid && AttachThreadInput(curTid, targetTid, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
                if (attachedFg) AttachThreadInput(curTid, fgTid, false);
            }
        }
        catch { }
    }

    private static readonly string[] IgnoredHelperWindowClasses =
    {
        "IME", "MSCTFIME", "TrayIcon", "MessageWindow", "Hotplug", "DisplayICC",
        "Chrome_SystemMessageWindow", "Tooltip", "Shadow"
    };

    public static bool FocusProcessMainWindow(params string[] processNames)
    {
        var pids = new HashSet<uint>();
        IntPtr firstVisibleMain = IntPtr.Zero;

        foreach (string name in processNames)
        {
            var procs = Process.GetProcessesByName(name);
            try
            {
                foreach (var p in procs)
                {
                    pids.Add((uint)p.Id);
                    if (firstVisibleMain == IntPtr.Zero && p.MainWindowHandle != IntPtr.Zero && IsWindowVisible(p.MainWindowHandle))
                        firstVisibleMain = p.MainWindowHandle;
                }
            }
            catch { }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }

        if (pids.Count == 0)
            return false;

        // Tier 1: Strictly match VISIBLE top-level windows only!
        // IMPORTANT: Never call ShowWindow(SW_SHOW) on a tray-hidden WeChat 4.0 Qt5 window (WS_VISIBLE == 0),
        // because Qt's BackingStore is suspended while hidden and forcing SW_SHOW produces a frozen white blank window!
        IntPtr bestVisibleHwnd = IntPtr.Zero;
        int bestScore = int.MinValue;

        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (!pids.Contains(pid)) return true;

            var clsSb = new StringBuilder(128);
            GetClassName(h, clsSb, clsSb.Capacity);
            string cls = clsSb.ToString();
            foreach (string ignored in IgnoredHelperWindowClasses)
            {
                if (cls.Contains(ignored, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            var txtSb = new StringBuilder(128);
            GetWindowText(h, txtSb, txtSb.Capacity);
            string title = txtSb.ToString().Trim();

            if (!GetWindowRect(h, out RECT rect)) return true;
            int w = rect.Right - rect.Left;
            int ht = rect.Bottom - rect.Top;
            // Allow minimized-to-taskbar windows (IsIconic has tiny rect around -32000)
            if (!IsIconic(h) && (w < 200 || ht < 140)) return true;

            int score = 0;
            if (cls.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase)) score += 1000;
            if (title.Equals("微信", StringComparison.Ordinal) ||
                title.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("QQ", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("TIM", StringComparison.OrdinalIgnoreCase))
                score += 600;
            else if (title.Equals("Weixin", StringComparison.OrdinalIgnoreCase))
                score += 100;
            else if (!string.IsNullOrEmpty(title))
                score += 180;

            if (cls.StartsWith("Qt5", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("Qt6", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("mmui", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase))
                score += 150;

            if (w >= 360 && ht >= 260) score += 200;

            if (score > bestScore)
            {
                bestScore = score;
                bestVisibleHwnd = h;
            }
            return true;
        }, IntPtr.Zero);

        IntPtr visibleTarget = bestVisibleHwnd != IntPtr.Zero ? bestVisibleHwnd : firstVisibleMain;
        if (visibleTarget != IntPtr.Zero)
        {
            ActivateWindow(visibleTarget);
            return true;
        }

        // Tier 2 & 3: App is minimized to system tray (no visible window).
        // Wake via Windows Shell native UIA tray icon Invoke (triggers Qt's own BackingStore restore -> zero white screen, zero multi-open!).
        bool isWeChat = processNames.Any(n => n.Equals("Weixin", StringComparison.OrdinalIgnoreCase) || n.Equals("WeChat", StringComparison.OrdinalIgnoreCase));
        bool isQQ = processNames.Any(n => n.Equals("QQ", StringComparison.OrdinalIgnoreCase) || n.Equals("TIM", StringComparison.OrdinalIgnoreCase));
        string[] trayKeywords = isWeChat ? new[] { "微信", "WeChat", "Weixin" }
                              : isQQ ? new[] { "QQ", "TIM" }
                              : processNames;

        if (TryInvokeTrayIcon(trayKeywords))
            return true;

        // Tier 4: Safe default global wake hotkey (Ctrl+Alt+W for WeChat, Ctrl+Alt+Z for QQ)
        if (isWeChat)
        {
            SendCtrlAltKey(0x57); // 'W'
            return true;
        }
        if (isQQ)
        {
            SendCtrlAltKey(0x5A); // 'Z'
            return true;
        }
        return false;
    }

    private static bool TryInvokeTrayIcon(string[] keywords)
    {
        try
        {
            var root = AutomationElement.RootElement;
            if (root == null) return false;

            var tray = root.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_TrayWnd"));
            if (tray == null) return false;

            // Tier 2: Check pinned tray icons and running taskbar buttons on Shell_TrayWnd directly
            if (TryInvokeMatchingButton(tray, keywords))
                return true;

            // Tier 3: Open Windows 11/10 hidden tray overflow ("显示隐藏的图标" / "Show Hidden Icons") and invoke matching icon
            var chevron = FindOverflowChevron(tray);
            if (chevron != null && chevron.TryGetCurrentPattern(InvokePattern.Pattern, out object? chevPat) && chevPat is InvokePattern chevInvoke)
            {
                chevInvoke.Invoke();
                Thread.Sleep(110);

                var overflow = root.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "TopLevelWindowForOverflowXamlIsland"))
                            ?? root.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "NotifyIconOverflowWindow"));
                if (overflow != null && TryInvokeMatchingButton(overflow, keywords))
                    return true;

                // Close overflow popup if nothing matched so we leave taskbar tidy
                try { chevInvoke.Invoke(); } catch { }
            }
        }
        catch { }
        return false;
    }

    private static bool TryInvokeMatchingButton(AutomationElement container, string[] keywords)
    {
        try
        {
            var buttons = container.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            if (buttons == null) return false;
            foreach (AutomationElement btn in buttons)
            {
                string name = "";
                try { name = btn.Current.Name ?? ""; } catch { continue; }
                if (string.IsNullOrWhiteSpace(name)) continue;

                foreach (string kw in keywords)
                {
                    if (name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out object? pat) && pat is InvokePattern inv)
                        {
                            inv.Invoke();
                            return true;
                        }
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static AutomationElement? FindOverflowChevron(AutomationElement tray)
    {
        try
        {
            var buttons = tray.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            if (buttons == null) return null;
            foreach (AutomationElement btn in buttons)
            {
                string name = "";
                string autoId = "";
                try { name = btn.Current.Name ?? ""; autoId = btn.Current.AutomationId ?? ""; } catch { continue; }
                if (name.Contains("显示隐藏的图标", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Show Hidden Icons", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Notification Chevron", StringComparison.OrdinalIgnoreCase) ||
                    (autoId.Equals("SystemTrayIcon", StringComparison.OrdinalIgnoreCase) && name.Contains("隐藏", StringComparison.OrdinalIgnoreCase)))
                {
                    return btn;
                }
            }
        }
        catch { }
        return null;
    }

    private static void SendCtrlAltKey(byte vk)
    {
        try
        {
            const byte VK_CONTROL = 0x11;
            const byte VK_MENU = 0x12;
            keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            Thread.Sleep(25);
            keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch { }
    }

    [ComImport, Guid("294935CE-F637-4E7C-A41B-AB255460B862")]
    private class PolicyConfigVistaClient { }

    [ComImport, Guid("568b9108-44bf-40b4-9006-86afe5b5a620"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfigVista
    {
        int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        int GetDeviceFormat(string pszDeviceName, int bDefault, IntPtr ppFormat);
        int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        int GetProcessingPeriod(string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        int GetShareMode(string pszDeviceName, IntPtr pMode);
        int SetShareMode(string pszDeviceName, IntPtr mode);
        int GetPropertyValue(string pszDeviceName, IntPtr key, IntPtr pv);
        int SetPropertyValue(string pszDeviceName, IntPtr key, IntPtr pv);
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int role);
        int SetEndpointVisibility(string pszDeviceName, int bVisible);
    }

    public static List<PlaybackDeviceItem> GetActivePlaybackDevices(int max = 4)
    {
        var result = new List<PlaybackDeviceItem>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string defaultId = "";
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = def?.ID ?? "";
            }
            catch { }

            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            if (devices == null) return result;
            foreach (var d in devices)
            {
                try
                {
                    string full = d.FriendlyName ?? "音频设备";
                    string name = !string.IsNullOrWhiteSpace(d.DeviceFriendlyName) ? d.DeviceFriendlyName : full;
                    result.Add(new PlaybackDeviceItem(d.ID, name, full, string.Equals(d.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
                    if (result.Count >= max) break;
                }
                catch { }
                finally
                {
                    try { d.Dispose(); } catch { }
                }
            }
        }
        catch { }
        return result;
    }

    public static bool SetDefaultPlaybackDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        try
        {
            var policy = (IPolicyConfigVista)new PolicyConfigVistaClient();
            policy.SetDefaultEndpoint(deviceId, 0); // eConsole
            policy.SetDefaultEndpoint(deviceId, 1); // eMultimedia
            policy.SetDefaultEndpoint(deviceId, 2); // eCommunications
            return true;
        }
        catch { return false; }
    }

    public static bool EmptyRecycleBin() => SHEmptyRecycleBin(IntPtr.Zero, null, SHERB_NOCONFIRMATION) == 0;

    public static Task<int> GetBrightnessAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
                foreach (ManagementObject obj in searcher.Get())
                {
                    using (obj)
                        return Convert.ToInt32(obj["CurrentBrightness"]);
                }
            }
            catch { }
            return -1;
        });
    }

    public void SetBrightnessDebounced(int value)
    {
        _brightnessDebounceCts?.Cancel();
        _brightnessDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _brightnessDebounceCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(90, cts.Token);
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
                foreach (ManagementObject obj in searcher.Get())
                {
                    using (obj)
                        obj.InvokeMethod("WmiSetBrightness", new object[] { 1, Math.Clamp(value, 0, 100) });
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        });
    }

    // IMMNotificationClient callbacks: rebind volume watcher automatically when user switches default speaker/headset.
    void IMMNotificationClient.OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia)
        {
            Task.Run(() =>
            {
                AttachDefaultAudioEndpoint();
                try
                {
                    lock (_audioLock)
                    {
                        string? name = _volumeDevice?.FriendlyName;
                        if (!string.IsNullOrWhiteSpace(name))
                            DefaultAudioDeviceChanged?.Invoke(name);
                    }
                }
                catch { }
            });
        }
    }
    void IMMNotificationClient.OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    void IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId) { }
    void IMMNotificationClient.OnDeviceRemoved(string deviceId) { }
    void IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        lock (_audioLock)
        {
            _disposed = true;
            _brightnessDebounceCts?.Cancel();
            _brightnessDebounceCts?.Dispose();
            if (_volumeDevice != null)
            {
                try { _volumeDevice.AudioEndpointVolume.OnVolumeNotification -= OnEndpointVolumeNotification; } catch { }
                _volumeDevice.Dispose();
                _volumeDevice = null;
            }
            if (_deviceEnumerator != null)
            {
                try { _deviceEnumerator.UnregisterEndpointNotificationCallback(this); } catch { }
                _deviceEnumerator.Dispose();
                _deviceEnumerator = null;
            }
        }
    }
}
