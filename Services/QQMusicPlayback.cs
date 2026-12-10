using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Island.Services;

public static class QQMusicPlayback
{
    public const byte VK_MEDIA_NEXT_TRACK = 0xB0;
    public const byte VK_MEDIA_PREV_TRACK = 0xB1;
    public const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public static void SendMediaKey(byte vk)
    {
        try
        {
            keybd_event(vk, 0, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            keybd_event(vk, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch { }
    }

    /// <summary>
    /// Detects currently playing QQ Music track via window caption ("Song - Artist")
    /// verified against active WASAPI audio session meter peak so idle QQMusic windows don't false-trigger.
    /// </summary>
    public static (string Title, string Artist)? ReadAudibleTrack()
    {
        var processes = Process.GetProcessesByName("QQMusic");
        if (processes.Length == 0) return null;

        try
        {
            var main = processes.FirstOrDefault(p =>
                p.MainWindowHandle != IntPtr.Zero &&
                !string.IsNullOrWhiteSpace(p.MainWindowTitle) &&
                p.MainWindowTitle.Contains(" - ", StringComparison.Ordinal));
            if (main == null) return null;

            string caption = main.MainWindowTitle.Trim();
            // Strip trailing app title if present (e.g., "Song - Artist - QQ音乐")
            if (caption.EndsWith(" - QQ音乐", StringComparison.OrdinalIgnoreCase))
                caption = caption[..^" - QQ音乐".Length].Trim();

            int split = caption.LastIndexOf(" - ", StringComparison.Ordinal);
            if (split <= 0) return null;

            string title = caption[..split].Trim();
            string artist = caption[(split + 3)..].Trim();
            if (string.IsNullOrWhiteSpace(title)) return null;

            var pids = processes.Select(p => (uint)p.Id).ToHashSet();
            bool audible = IsAnyProcessAudible(pids);
            return audible ? (title, artist) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    public static bool IsAnyProcessAudible(System.Collections.Generic.HashSet<uint> pids)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        if (pids.Contains(session.GetProcessID) && session.AudioMeterInformation.MasterPeakValue > 0.0001f)
                            return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }
}
