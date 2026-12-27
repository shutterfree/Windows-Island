using System;
using System.Collections.Concurrent;
using System.IO;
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
/// Deadlock-free hardware privacy indicator &amp; 1-click mic mute service (v5.0 MTA Actor):
/// - Dedicated single-threaded MTA actor owns MMDeviceEnumerator and runs periodic polls + mic mute commands serially.
/// - UI thread NEVER acquires a COM lock or invokes CoreAudio synchronously; ToggleMicMute returns immediately.
/// </summary>
public sealed class PrivacyMonitorService : IDisposable
{
    private const string MicConsentRoot = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string CamConsentRoot = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    private readonly BlockingCollection<Action> _actorQueue = new();
    private readonly Thread _actorThread;
    private readonly Timer _pollTimer;
    private MMDeviceEnumerator? _enumerator;
    private volatile PrivacyIndicatorState _current = new(false, false, false, "");
    private int _pollQueued;
    private volatile bool _enabled = true;
    private volatile bool _disposed;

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
                QueuePollOnce();
            }
        }
    }

    public PrivacyMonitorService()
    {
        _actorThread = new Thread(RunActorLoop)
        {
            IsBackground = true,
            Name = "IslandPrivacyMtaActor"
        };
        _actorThread.SetApartmentState(ApartmentState.MTA);
        _actorThread.Start();

        _pollTimer = new Timer(_ => QueuePollOnce(), null, TimeSpan.FromMilliseconds(2200), TimeSpan.FromMilliseconds(3200));
    }

    private void RunActorLoop()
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
            ResetEnumeratorOnActor();
        }
    }

    private void EnqueueActor(Action work)
    {
        if (_disposed) return;
        try { _actorQueue.Add(work); } catch { }
    }

    private void QueuePollOnce()
    {
        if (_disposed || !_enabled) return;
        if (Interlocked.CompareExchange(ref _pollQueued, 1, 0) != 0) return;
        EnqueueActor(() =>
        {
            try { PollOnActor(); }
            finally { Interlocked.Exchange(ref _pollQueued, 0); }
        });
    }

    /// <summary>
    /// Non-blocking 0ms toggle for the UI button: returns optimistic state immediately and executes
    /// the COM mute operation on the dedicated MTA actor thread, broadcasting confirmed state afterward.
    /// </summary>
    public bool ToggleMicMute()
    {
        bool optimistic = !_current.MicMuted;
        var optimisticState = _current with { MicMuted = optimistic };
        _current = optimisticState;
        StateChanged?.Invoke(optimisticState);

        EnqueueActor(() =>
        {
            try
            {
                _enumerator ??= new MMDeviceEnumerator();
                using var mic = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                bool next = !mic.AudioEndpointVolume.Mute;
                mic.AudioEndpointVolume.Mute = next;

                try
                {
                    using var multi = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                    if (multi.ID != mic.ID) multi.AudioEndpointVolume.Mute = next;
                }
                catch { }

                var confirmed = _current with { MicMuted = next };
                if (confirmed != _current)
                {
                    _current = confirmed;
                    StateChanged?.Invoke(confirmed);
                }
            }
            catch
            {
                ResetEnumeratorOnActor();
            }
        });
        return optimistic;
    }

    private void PollOnActor()
    {
        if (_disposed || !_enabled) return;
        try
        {
            var micApp = DetectActiveCapabilityApp(MicConsentRoot);
            var camApp = DetectActiveCapabilityApp(CamConsentRoot);
            var (wasapiMicActive, micMuted) = InspectCaptureEndpointOnActor(checkSessions: string.IsNullOrEmpty(micApp));

            bool micActive = !string.IsNullOrEmpty(micApp) || wasapiMicActive;
            bool camActive = !string.IsNullOrEmpty(camApp);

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

    private (bool HasActiveSession, bool IsMuted) InspectCaptureEndpointOnActor(bool checkSessions)
    {
        if (_disposed) return (false, false);
        try
        {
            _enumerator ??= new MMDeviceEnumerator();
            using var dev = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            bool muted = false;
            try { muted = dev.AudioEndpointVolume.Mute; } catch { }

            bool active = false;
            if (checkSessions)
            {
                var sessions = dev.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    if (s.State == AudioSessionState.AudioSessionStateActive)
                    {
                        active = true;
                        break;
                    }
                }
            }
            return (active, muted);
        }
        catch
        {
            ResetEnumeratorOnActor();
            return (false, false);
        }
    }

    private void ResetEnumeratorOnActor()
    {
        try { _enumerator?.Dispose(); } catch { }
        _enumerator = null;
    }

    private static string DetectActiveCapabilityApp(string regPath)
    {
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

            foreach (string sub in root.GetSubKeyNames())
            {
                if (sub.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase)) continue;
                using var appKey = root.OpenSubKey(sub, false);
                if (IsKeyCurrentlyInUse(appKey))
                    return CleanAppName(sub);
            }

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
        if (stopObj == null) return true;
        return stopObj is long stop && (stop == 0 || start > stop);
    }

    private static string CleanAppName(string rawSubKey)
    {
        string normalized = rawSubKey.Replace('#', '\\');
        string file = Path.GetFileNameWithoutExtension(normalized);
        if (string.IsNullOrWhiteSpace(file)) file = rawSubKey;
        int underscore = file.IndexOf('_');
        if (underscore > 2 && file.Contains('.')) file = file[..underscore];
        int lastDot = file.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < file.Length - 1) file = file[(lastDot + 1)..];
        return file.Length > 18 ? file[..18] : file;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Dispose();
        try { _actorQueue.CompleteAdding(); } catch { }
        try { _actorThread.Join(600); } catch { }
        _actorQueue.Dispose();
    }
}
