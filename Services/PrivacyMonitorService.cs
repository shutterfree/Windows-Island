using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Island.Services;

public sealed record PrivacyIndicatorState(
    bool MicActive,
    bool CameraActive,
    bool MicMuted,
    string ActiveAppName);

/// <summary>
/// Lightweight hardware privacy indicator monitor for Microphone & Webcam + 1-click global microphone mute.
/// Combines Windows CapabilityAccessManager ConsentStore (instant Win32 + UWP mic/camera detection)
/// with WASAPI capture endpoint mute control (0% idle overhead).
/// </summary>
public sealed class PrivacyMonitorService : IDisposable
{
    private const string MicConsentRoot = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string CamConsentRoot = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    private readonly Timer _pollTimer;
    private PrivacyIndicatorState _current = new(false, false, false, "");
    private bool _enabled = true;
    private bool _disposed;

    public event Action<PrivacyIndicatorState>? StateChanged;

    public PrivacyIndicatorState Current => _current;
    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value)
            {
                var cleared = new PrivacyIndicatorState(false, false, false, "");
                if (cleared != _current)
                {
                    _current = cleared;
                    StateChanged?.Invoke(cleared);
                }
            }
            else
            {
                PollOnce();
            }
        }
    }

    public PrivacyMonitorService()
    {
        _pollTimer = new Timer(_ => PollOnce(), null, TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(700));
    }

    public bool ToggleMicMute()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var mic = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            bool next = !mic.AudioEndpointVolume.Mute;
            mic.AudioEndpointVolume.Mute = next;

            // Also sync default Multimedia capture device if distinct
            try
            {
                using var multi = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                if (multi.ID != mic.ID) multi.AudioEndpointVolume.Mute = next;
            }
            catch { }

            PollOnce();
            return next;
        }
        catch
        {
            return _current.MicMuted;
        }
    }

    private void PollOnce()
    {
        if (_disposed || !_enabled) return;
        try
        {
            var micApp = DetectActiveCapabilityApp(MicConsentRoot);
            var camApp = DetectActiveCapabilityApp(CamConsentRoot);
            bool micActive = !string.IsNullOrEmpty(micApp) || HasActiveWasapiCaptureSession();
            bool camActive = !string.IsNullOrEmpty(camApp);
            bool micMuted = ReadDefaultMicMuted();

            string appLabel = !string.IsNullOrEmpty(camApp) ? camApp : (!string.IsNullOrEmpty(micApp) ? micApp : (micActive ? "系统应用" : ""));
            var next = new PrivacyIndicatorState(micActive, camActive, micMuted, appLabel);
            if (next != _current)
            {
                _current = next;
                StateChanged?.Invoke(next);
            }
        }
        catch { }
    }

    private static string DetectActiveCapabilityApp(string regPath)
    {
        // Check both HKCU and HKLM (UWP apps + Win32 NonPackaged + Windows FrameServer/system camera sessions)
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            string found = DetectInHive(hive, regPath);
            if (!string.IsNullOrEmpty(found)) return found;
        }
        return "";
    }

    private static string DetectInHive(RegistryKey hive, string regPath)
    {
        try
        {
            using var root = hive.OpenSubKey(regPath, false);
            if (root == null) return "";

            // 1. Check UWP / Packaged apps directly under root
            foreach (string sub in root.GetSubKeyNames())
            {
                if (sub.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase)) continue;
                using var appKey = root.OpenSubKey(sub, false);
                if (IsKeyCurrentlyInUse(appKey))
                    return CleanAppName(sub);
            }

            // 2. Check Win32 desktop apps under NonPackaged
            using var nonPkg = root.OpenSubKey("NonPackaged", false);
            if (nonPkg != null)
            {
                foreach (string sub in nonPkg.GetSubKeyNames())
                {
                    using var appKey = nonPkg.OpenSubKey(sub, false);
                    if (IsKeyCurrentlyInUse(appKey))
                        return CleanAppName(sub);
                }
            }
        }
        catch { }
        return "";
    }

    private static bool IsKeyCurrentlyInUse(RegistryKey? key)
    {
        if (key == null) return false;
        object? startObj = key.GetValue("LastUsedTimeStart");
        if (startObj is not long start || start <= 0) return false;

        object? stopObj = key.GetValue("LastUsedTimeStop");
        if (stopObj == null) return true; // First active session before stop timestamp is written
        if (stopObj is long stop)
            return stop == 0 || start > stop;
        return false;
    }

    private static string CleanAppName(string rawSubKey)
    {
        // NonPackaged uses '#' as path separator (e.g., C:#Program Files#...#WeChat.exe)
        string normalized = rawSubKey.Replace('#', '\\');
        string file = Path.GetFileNameWithoutExtension(normalized);
        if (string.IsNullOrWhiteSpace(file)) file = rawSubKey;
        int underscore = file.IndexOf('_');
        if (underscore > 2 && file.Contains('.'))
            file = file[..underscore];
        int lastDot = file.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < file.Length - 1)
            file = file[(lastDot + 1)..];
        return file.Length > 18 ? file[..18] : file;
    }

    private static bool HasActiveWasapiCaptureSession()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            var sessions = dev.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                using var s = sessions[i];
                if (s.State == AudioSessionState.AudioSessionStateActive)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool ReadDefaultMicMuted()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var mic = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            return mic.AudioEndpointVolume.Mute;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        _disposed = true;
        _pollTimer.Dispose();
    }
}
