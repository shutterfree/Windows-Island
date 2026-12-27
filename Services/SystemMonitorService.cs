using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Island.Services;

/// <summary>
/// Deadlock-free system &amp; CoreAudio monitor (v5.0 MTA Actor architecture):
/// - ALL CoreAudio COM objects (MMDeviceEnumerator / MMDevice / IMMNotificationClient)
///   are created, queried, mutated, and disposed EXCLUSIVELY on a single dedicated MTA worker thread.
/// - The WPF UI STA thread NEVER touches a CoreAudio RCW and NEVER acquires an audio lock;
///   UI reads lock-free immutable snapshots (CachedVolume) in 0ms.
/// - Brightness uses native Win32 LCD IOCTL / DDC-CI via NativeDesktopUtil (zero WMI / System.Management).
/// </summary>
public sealed class SystemMonitorService : IMMNotificationClient, IDisposable
{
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
    [DllImport("user32.dll")] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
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
    [DllImport("user32.dll", SetLastError = true)] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll", SetLastError = true)] private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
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
        finally { CloseHandle(hProc); }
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
        foreach (string rawCandidate in processNames)
        {
            if (string.IsNullOrWhiteSpace(rawCandidate)) continue;
            string candidate = Path.GetFileNameWithoutExtension(rawCandidate.Trim());
            if (fgName.Equals(candidate, StringComparison.OrdinalIgnoreCase))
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
                        if (wr.Right - wr.Left >= mw - 4 && wr.Bottom - wr.Top >= mh - 4)
                            return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    // ==================== Dedicated Single-Threaded MTA Audio Actor ====================
    private readonly BlockingCollection<Action> _actorQueue = new();
    private Thread? _actorThread;
    private MMDeviceEnumerator? _deviceEnumerator;
    private MMDevice? _volumeDevice;

    private double _cachedVolume = 50.0;
    private double _lastNotifiedVolume = -1;
    private int _pendingVolumeScaled = -1; // Coalesced slider writes (0..10000)
    private CancellationTokenSource? _brightnessDebounceCts;
    private volatile bool _disposed;

    public event Action<double>? VolumeChanged;
    public event Action<string>? DefaultAudioDeviceChanged;

    public double CachedVolume => Volatile.Read(ref _cachedVolume);

    public void StartAudioMonitoring()
    {
        if (_disposed || _actorThread != null) return;
        _actorThread = new Thread(RunAudioActorLoop)
        {
            IsBackground = true,
            Name = "IslandAudioMtaActor"
        };
        _actorThread.SetApartmentState(ApartmentState.MTA);
        _actorThread.Start();
        EnqueueActor(() =>
        {
            try
            {
                _deviceEnumerator = new MMDeviceEnumerator();
                _deviceEnumerator.RegisterEndpointNotificationCallback(this);
                AttachDefaultAudioEndpointOnActor();
            }
            catch { }
        });
    }

    private void RunAudioActorLoop()
    {
        try
        {
            foreach (var work in _actorQueue.GetConsumingEnumerable())
            {
                if (_disposed) break;
                try { work(); } catch { }
            }
        }
        catch { }
        finally
        {
            DisposeComOnActor();
        }
    }

    private void EnqueueActor(Action work)
    {
        if (_disposed) return;
        try { _actorQueue.Add(work); } catch { }
    }

    private void AttachDefaultAudioEndpointOnActor()
    {
        try
        {
            if (_deviceEnumerator == null || _disposed) return;
            var device = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (_volumeDevice?.ID == device.ID)
            {
                device.Dispose();
                return;
            }
            if (_volumeDevice != null)
            {
                try { _volumeDevice.AudioEndpointVolume.OnVolumeNotification -= OnEndpointVolumeNotification; } catch { }
                _volumeDevice.Dispose();
            }
            _volumeDevice = device;
            double vol = Math.Clamp(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100.0, 0, 100);
            Volatile.Write(ref _cachedVolume, vol);
            _lastNotifiedVolume = vol;
            device.AudioEndpointVolume.OnVolumeNotification += OnEndpointVolumeNotification;
        }
        catch { }
    }

    private void OnEndpointVolumeNotification(AudioVolumeNotificationData data)
    {
        double vol = Math.Clamp(data.MasterVolume * 100.0, 0, 100);
        Volatile.Write(ref _cachedVolume, vol);
        if (Math.Abs(vol - _lastNotifiedVolume) < 0.8) return;
        _lastNotifiedVolume = vol;
        VolumeChanged?.Invoke(vol);
    }

    /// <summary>
    /// Lock-free 0ms read of the latest cached master volume (never blocks UI STA thread).
    /// </summary>
    public double GetCurrentVolume() => Volatile.Read(ref _cachedVolume);

    /// <summary>
    /// Coalesced non-blocking volume write dispatched to the MTA audio actor (0ms on UI thread).
    /// </summary>
    public void SetVolume(double percent)
    {
        double clamped = Math.Clamp(percent, 0.0, 100.0);
        Volatile.Write(ref _cachedVolume, clamped);
        int scaled = (int)Math.Round(clamped * 100.0);
        int prev = Interlocked.Exchange(ref _pendingVolumeScaled, scaled);
        if (prev < 0)
        {
            EnqueueActor(() =>
            {
                int target = Interlocked.Exchange(ref _pendingVolumeScaled, -1);
                if (target < 0 || _disposed) return;
                try
                {
                    if (_volumeDevice == null) AttachDefaultAudioEndpointOnActor();
                    if (_volumeDevice != null)
                    {
                        float scalar = (float)Math.Clamp(target / 10000.0, 0.0, 1.0);
                        _lastNotifiedVolume = scalar * 100.0;
                        Volatile.Write(ref _cachedVolume, _lastNotifiedVolume);
                        _volumeDevice.AudioEndpointVolume.MasterVolumeLevelScalar = scalar;
                    }
                }
                catch { }
            });
        }
    }

    // ==================== Fullscreen & Window Focusing ====================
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
            string pName = GetForegroundProcessName();
            if (string.IsNullOrEmpty(pName) ||
                pName.Contains("explorer", StringComparison.OrdinalIgnoreCase) ||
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
            finally { foreach (var p in procs) p.Dispose(); }
        }

        if (pids.Count == 0) return false;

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
                if (cls.Contains(ignored, StringComparison.OrdinalIgnoreCase)) return true;

            var txtSb = new StringBuilder(128);
            GetWindowText(h, txtSb, txtSb.Capacity);
            string title = txtSb.ToString().Trim();

            if (!GetWindowRect(h, out RECT rect)) return true;
            int w = rect.Right - rect.Left;
            int ht = rect.Bottom - rect.Top;
            if (!IsIconic(h) && (w < 200 || ht < 140)) return true;

            int score = 0;
            if (cls.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase)) score += 1000;
            if (title is "微信" or "WeChat" or "QQ" or "TIM") score += 600;
            else if (title.Equals("Weixin", StringComparison.OrdinalIgnoreCase)) score += 100;
            else if (!string.IsNullOrEmpty(title)) score += 180;

            if (cls.StartsWith("Qt5", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("Qt6", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("mmui", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase))
                score += 150;

            if (w >= 360 && ht >= 260) score += 200;

            if (score > bestScore) { bestScore = score; bestVisibleHwnd = h; }
            return true;
        }, IntPtr.Zero);

        IntPtr visibleTarget = bestVisibleHwnd != IntPtr.Zero ? bestVisibleHwnd : firstVisibleMain;
        if (visibleTarget != IntPtr.Zero)
        {
            ActivateWindow(visibleTarget);
            return true;
        }

        bool isWeChat = processNames.Any(n => n.Equals("Weixin", StringComparison.OrdinalIgnoreCase) || n.Equals("WeChat", StringComparison.OrdinalIgnoreCase));
        bool isQQ = processNames.Any(n => n.Equals("QQ", StringComparison.OrdinalIgnoreCase) || n.Equals("TIM", StringComparison.OrdinalIgnoreCase));
        string[] trayKeywords = isWeChat ? new[] { "微信", "WeChat", "Weixin" }
                              : isQQ ? new[] { "QQ", "TIM" }
                              : processNames;

        if (TryInvokeTrayIcon(trayKeywords)) return true;
        if (isWeChat) { SendCtrlAltKey(0x57); return true; }
        if (isQQ) { SendCtrlAltKey(0x5A); return true; }
        return false;
    }

    private static bool TryInvokeTrayIcon(string[] keywords)
    {
        try
        {
            var root = AutomationElement.RootElement;
            var tray = root?.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_TrayWnd"));
            if (tray == null) return false;
            if (TryInvokeMatchingButton(tray, keywords)) return true;

            var chevron = FindOverflowChevron(tray);
            if (chevron != null && chevron.TryGetCurrentPattern(InvokePattern.Pattern, out object? chevPat) && chevPat is InvokePattern chevInvoke)
            {
                chevInvoke.Invoke();
                Thread.Sleep(110);
                var overflow = root!.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "TopLevelWindowForOverflowXamlIsland"))
                            ?? root.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "NotifyIconOverflowWindow"));
                if (overflow != null && TryInvokeMatchingButton(overflow, keywords)) return true;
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
                string name;
                try { name = btn.Current.Name ?? ""; } catch { continue; }
                if (string.IsNullOrWhiteSpace(name)) continue;
                foreach (string kw in keywords)
                {
                    if (name.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                        btn.TryGetCurrentPattern(InvokePattern.Pattern, out object? pat) && pat is InvokePattern inv)
                    {
                        inv.Invoke();
                        return true;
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
                string name, autoId;
                try { name = btn.Current.Name ?? ""; autoId = btn.Current.AutomationId ?? ""; } catch { continue; }
                if (name.Contains("显示隐藏的图标", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Show Hidden Icons", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Notification Chevron", StringComparison.OrdinalIgnoreCase) ||
                    (autoId.Equals("SystemTrayIcon", StringComparison.OrdinalIgnoreCase) && name.Contains("隐藏", StringComparison.OrdinalIgnoreCase)))
                    return btn;
            }
        }
        catch { }
        return null;
    }

    private static void SendCtrlAltKey(byte vk)
    {
        try
        {
            keybd_event(0x11, 0, 0, UIntPtr.Zero);
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            Thread.Sleep(25);
            keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(0x12, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(0x11, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch { }
    }

    public static bool EmptyRecycleBin() => SHEmptyRecycleBin(IntPtr.Zero, null, SHERB_NOCONFIRMATION) == 0;
    public static bool LockScreen() => LockWorkStation();
    public static bool SleepComputer() => SetSuspendState(false, false, false);

    public static Task<int> GetBrightnessAsync(CancellationToken ct = default)
        => Task.Run(() => ct.IsCancellationRequested ? -1 : NativeDesktopUtil.GetMonitorBrightness(), ct);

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
                await Task.Delay(75, cts.Token);
                NativeDesktopUtil.SetMonitorBrightness(value);
            }
            catch { }
        });
    }

    void IMMNotificationClient.OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia)
        {
            EnqueueActor(() =>
            {
                AttachDefaultAudioEndpointOnActor();
                string? name = null;
                try { name = _volumeDevice?.FriendlyName; } catch { }
                if (!string.IsNullOrWhiteSpace(name))
                    DefaultAudioDeviceChanged?.Invoke(name);
            });
        }
    }

    void IMMNotificationClient.OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    void IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId) { }
    void IMMNotificationClient.OnDeviceRemoved(string deviceId) { }
    void IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    private void DisposeComOnActor()
    {
        if (_volumeDevice != null)
        {
            try { _volumeDevice.AudioEndpointVolume.OnVolumeNotification -= OnEndpointVolumeNotification; } catch { }
            try { _volumeDevice.Dispose(); } catch { }
            _volumeDevice = null;
        }
        if (_deviceEnumerator != null)
        {
            try { _deviceEnumerator.UnregisterEndpointNotificationCallback(this); } catch { }
            try { _deviceEnumerator.Dispose(); } catch { }
            _deviceEnumerator = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _brightnessDebounceCts?.Cancel();
        _brightnessDebounceCts?.Dispose();
        try { _actorQueue.CompleteAdding(); } catch { }
        try { _actorThread?.Join(600); } catch { }
        _actorQueue.Dispose();
    }
}
