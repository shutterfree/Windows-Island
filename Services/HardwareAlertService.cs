using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using Microsoft.Win32;

namespace Island.Services;

public enum HardwareAlertKind
{
    PowerPluggedIn,
    PowerUnplugged,
    CapsLockOn,
    CapsLockOff,
    AudioDeviceConnected
}

public sealed record HardwareAlertEvent(
    HardwareAlertKind Kind,
    string Glyph,
    string Title,
    string Subtitle,
    Color AccentColor);

/// <summary>
/// Zero-polling hardware micro-alert service (v4.4 hardened):
/// - Dispatches WH_KEYBOARD_LL events asynchronously via ThreadPool so CallNextHookEx returns in microseconds
///   (prevents Windows LowLevelHooksTimeout silent unhook).
/// - Deduplicates held-key CapsLock auto-repeat and properly unsubscribes DefaultAudioDeviceChanged on Dispose.
/// </summary>
public sealed class HardwareAlertService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_CAPITAL = 0x14;
    private const int VK_ESCAPE = 0x1B;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private LowLevelKeyboardProc? _kbProc;
    private IntPtr _kbHook;
    private SystemMonitorService? _sysMonitor;
    private bool _lastAcOnline;
    private DateTime _lastAudioAlertUtc = DateTime.MinValue;
    private string _lastAudioDeviceName = "";
    private bool? _lastCapsState;
    private long _lastCapsTickMs;
    private bool _enabled = true;
    private bool _escapeMonitorActive;
    private bool _started;
    private bool _disposed;

    public event Action<HardwareAlertEvent>? AlertRaised;
    public event Action? GlobalEscapePressed;

    public bool EscapeMonitorActive
    {
        get => _escapeMonitorActive;
        set
        {
            if (_escapeMonitorActive == value) return;
            _escapeMonitorActive = value;
            if (_started)
            {
                if (_enabled || _escapeMonitorActive) InstallKeyboardHook();
                else RemoveKeyboardHook();
            }
        }
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (_started)
            {
                if (_enabled || _escapeMonitorActive) InstallKeyboardHook();
                else RemoveKeyboardHook();
            }
        }
    }

    public void Start(bool enabled, SystemMonitorService sysMonitor)
    {
        if (_started || _disposed) return;
        _started = true;
        _enabled = enabled;
        _sysMonitor = sysMonitor;
        _lastAcOnline = NativeDesktopUtil.GetPowerStatus().IsAcOnline;

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        sysMonitor.DefaultAudioDeviceChanged += OnAudioDeviceChanged;

        if (_enabled || _escapeMonitorActive)
            InstallKeyboardHook();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (!_enabled || _disposed || e.Mode != PowerModes.StatusChange) return;
        try
        {
            var status = NativeDesktopUtil.GetPowerStatus();
            if (status.IsAcOnline == _lastAcOnline) return;
            _lastAcOnline = status.IsAcOnline;

            int pct = Math.Max(0, status.BatteryPercent);
            bool hasBattery = status.HasBattery;

            if (status.IsAcOnline)
            {
                AlertRaised?.Invoke(new HardwareAlertEvent(
                    HardwareAlertKind.PowerPluggedIn,
                    "\uE83E",
                    "正在充电",
                    hasBattery ? $"当前电量 {pct}%" : "外接电源已连接",
                    Color.FromRgb(48, 209, 88)));
            }
            else
            {
                AlertRaised?.Invoke(new HardwareAlertEvent(
                    HardwareAlertKind.PowerUnplugged,
                    "\uE854",
                    "已断开电源",
                    hasBattery ? $"剩余电量 {pct}%" : "切换至电池供电",
                    Color.FromRgb(255, 159, 10)));
            }
        }
        catch { }
    }

    private void OnAudioDeviceChanged(string deviceName)
    {
        if (!_enabled || _disposed || string.IsNullOrWhiteSpace(deviceName)) return;
        var now = DateTime.UtcNow;
        if (string.Equals(deviceName, _lastAudioDeviceName, StringComparison.OrdinalIgnoreCase) &&
            (now - _lastAudioAlertUtc).TotalSeconds < 2.5)
        {
            return;
        }
        _lastAudioDeviceName = deviceName;
        _lastAudioAlertUtc = now;

        bool isHeadset =
            deviceName.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Head", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Buds", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("FreeBuds", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("耳机", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("蓝牙", StringComparison.OrdinalIgnoreCase);

        string shortName = deviceName.Length > 20 ? deviceName[..20] + "…" : deviceName;
        AlertRaised?.Invoke(new HardwareAlertEvent(
            HardwareAlertKind.AudioDeviceConnected,
            isHeadset ? "\uE7F6" : "\uE767",
            shortName,
            isHeadset ? "蓝牙 / 耳机已连接" : "已切换音频输出",
            isHeadset ? Color.FromRgb(10, 132, 255) : Color.FromRgb(148, 163, 184)));
    }

    private void InstallKeyboardHook()
    {
        if (_kbHook != IntPtr.Zero || _disposed) return;
        try
        {
            _kbProc ??= KeyboardHookCallback;
            using var curProc = Process.GetCurrentProcess();
            using var curMod = curProc.MainModule;
            _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, GetModuleHandle(curMod?.ModuleName), 0);
        }
        catch { }
    }

    private void RemoveKeyboardHook()
    {
        if (_kbHook == IntPtr.Zero) return;
        try { UnhookWindowsHookEx(_kbHook); } catch { }
        _kbHook = IntPtr.Zero;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            int vkCode = Marshal.ReadInt32(lParam);
            if (vkCode == VK_ESCAPE && _escapeMonitorActive)
            {
                var escHandler = GlobalEscapePressed;
                if (escHandler != null)
                    ThreadPool.QueueUserWorkItem(_ => { try { escHandler(); } catch { } });
            }
            else if (vkCode == VK_CAPITAL && _enabled)
            {
                bool willBeOn = (GetKeyState(VK_CAPITAL) & 1) == 0;
                long nowMs = Environment.TickCount64;
                // Deduplicate held-key auto-repeat bursts
                if (_lastCapsState != willBeOn || nowMs - _lastCapsTickMs >= 160)
                {
                    _lastCapsState = willBeOn;
                    _lastCapsTickMs = nowMs;
                    var evt = new HardwareAlertEvent(
                        willBeOn ? HardwareAlertKind.CapsLockOn : HardwareAlertKind.CapsLockOff,
                        "\uE751",
                        willBeOn ? "大写锁定 已开启" : "大写锁定 已关闭",
                        willBeOn ? "CAPS LOCK ON" : "CAPS LOCK OFF",
                        willBeOn ? Color.FromRgb(255, 255, 255) : Color.FromRgb(130, 138, 152));
                    var alertHandler = AlertRaised;
                    if (alertHandler != null)
                        ThreadPool.QueueUserWorkItem(_ => { try { alertHandler(evt); } catch { } });
                }
            }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (_sysMonitor != null)
        {
            try { _sysMonitor.DefaultAudioDeviceChanged -= OnAudioDeviceChanged; } catch { }
            _sysMonitor = null;
        }
        RemoveKeyboardHook();
    }
}
