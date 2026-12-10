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
using System.Windows.Media;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Island.Services;

public sealed record ActiveAppItem(string Name, string Path, IntPtr Hwnd, ImageSource? Icon);
public sealed record InstalledAppItem(string Name, string Path);

public sealed class SystemMonitorService : IMMNotificationClient, IDisposable
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint GW_OWNER = 4;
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
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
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
            SetForegroundWindow(hwnd);
        }
        catch { }
    }

    public static bool FocusProcessMainWindow(params string[] processNames)
    {
        string? fallbackExePath = null;
        foreach (string name in processNames)
        {
            var procs = Process.GetProcessesByName(name);
            try
            {
                foreach (var p in procs)
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        ActivateWindow(p.MainWindowHandle);
                        return true;
                    }
                    if (string.IsNullOrEmpty(fallbackExePath))
                    {
                        string path = TryGetProcessPathFast((uint)p.Id);
                        if (!string.IsNullOrEmpty(path)) fallbackExePath = path;
                    }
                }
            }
            catch { }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }

        // WeChat 4.0 (Weixin.exe) and QQ NT hide in the system tray with MainWindowHandle == 0.
        // Re-launching their single-instance executable cleanly wakes and focuses the main window.
        if (!string.IsNullOrEmpty(fallbackExePath) && File.Exists(fallbackExePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo(fallbackExePath) { UseShellExecute = true });
                return true;
            }
            catch { }
        }
        return false;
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
