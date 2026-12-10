using System;
using System.Diagnostics;
using System.Linq;
using NAudio.CoreAudioApi;

namespace Island;

internal static class NetEasePlayback
{
    // A window title supplies identity only. Audio from that same process is also
    // required, so simply opening NetEase does not claim music is playing.
    public static (string Title, string Artist)? ReadAudibleTrack()
    {
        var processes = Process.GetProcessesByName("cloudmusic");
        try
        {
            var main = processes.FirstOrDefault(x => x.MainWindowHandle != IntPtr.Zero && x.MainWindowTitle.Contains(" - "));
            if (main == null) return null;
            string caption = main.MainWindowTitle;
            int split = caption.LastIndexOf(" - ", StringComparison.Ordinal);
            if (split <= 0) return null;
            using var enumerator = new MMDeviceEnumerator();
            bool audible = false;
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        if (processes.Any(p => p.Id == session.GetProcessID) && session.AudioMeterInformation.MasterPeakValue > 0.0001f)
                            audible = true;
                    }
                }
            }
            return audible ? (caption[..split].Trim(), caption[(split + 3)..].Trim()) : null;
        }
        catch { return null; }
        finally { foreach (var process in processes) process.Dispose(); }
    }
}
