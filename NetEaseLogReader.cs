using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Island;

internal sealed class NetEaseLogReader
{
    internal sealed record Snapshot(long SongId, string Title, string Artist, bool Playing, double Position, double Duration);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"NetEase\CloudMusic\cloudmusic.elog");
    private long _offset, _songId, _anchorTicks;
    private double _position, _duration;
    private bool _playing;
    private int _pid;
    private readonly List<byte> _pendingBytes = new();
    private static readonly Regex Header = new(@"^\[(\d+):\d+:\d{4}/\d{6}:(\d+):", RegexOptions.Compiled);
    private static readonly Regex Seek = new("\"setPlayingPosition\",([0-9.]+)", RegexOptions.Compiled);
    private static readonly Regex State = new("\"native[^\"]*state\",([0-9]+),", RegexOptions.Compiled);

    public Snapshot? Read()
    {
        var processes = Process.GetProcessesByName("cloudmusic");
        if (processes.Length == 0) return null;
        try
        {
            if (!File.Exists(_path)) return null;

            int resolvedPid = 0;
            string caption = "";
            var main = processes.FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Contains(" - ", StringComparison.Ordinal));
            if (main != null)
            {
                resolvedPid = main.Id;
                caption = main.MainWindowTitle;
            }
            else
            {
                // Tray-minimized fallback: search all top-level windows owned by cloudmusic processes
                var pids = processes.Select(p => (uint)p.Id).ToHashSet();
                EnumWindows((h, _) =>
                {
                    GetWindowThreadProcessId(h, out uint pid);
                    if (!pids.Contains(pid)) return true;
                    var sb = new StringBuilder(256);
                    if (GetWindowText(h, sb, sb.Capacity) > 0)
                    {
                        string t = sb.ToString().Trim();
                        if (t.Contains(" - ", StringComparison.Ordinal))
                        {
                            resolvedPid = (int)pid;
                            caption = t;
                            return false;
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            }

            if (resolvedPid == 0 || string.IsNullOrWhiteSpace(caption)) return null;
            int separator = caption.LastIndexOf(" - ", StringComparison.Ordinal);
            if (separator <= 0) return null;

            if (_pid != resolvedPid)
            {
                _pid = resolvedPid;
                _offset = 0;
                _songId = 0;
                _playing = false;
                _position = 0;
                _pendingBytes.Clear();
            }

            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length < _offset) { _offset = 0; _pendingBytes.Clear(); }
            if (_offset == 0) _offset = Math.Max(0, file.Length - 2 * 1024 * 1024);
            file.Position = _offset;
            byte[] bytes = new byte[(int)Math.Min(file.Length - _offset, 2 * 1024 * 1024)];
            int read = file.Read(bytes, 0, bytes.Length);
            _offset += read;

            // Byte transform compatible with Coooookies/netease-cloudmusic-detector (MIT).
            for (int i = 0; i < read; i++)
            {
                int b = bytes[i];
                bytes[i] = (byte)((((b / 16) ^ ((b % 16) + 8)) % 16) * 16 + b / 64 * 4 + (~(b / 16) & 3));
            }

            foreach (string line in ExtractCompleteUtf8Lines(_pendingBytes, bytes, read))
                Apply(line);

            if (_songId <= 0) return null;
            double position = PositionAt(Environment.TickCount64);
            if (_duration > 0) position = Math.Min(position, _duration);
            return new Snapshot(_songId, caption[..separator].Trim(), caption[(separator + 3)..].Trim(), _playing, position, _duration);
        }
        catch { return null; }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    /// <summary>
    /// Splits raw byte chunks on 0x0A ('\n') BEFORE UTF-8 decoding so multi-byte CJK characters split
    /// across read boundaries are preserved intact rather than corrupted into U+FFFD.
    /// </summary>
    internal static List<string> ExtractCompleteUtf8Lines(List<byte> pendingBytes, byte[] chunk, int count)
    {
        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < count; i++)
        {
            if (chunk[i] == (byte)'\n')
            {
                int segLen = i - start;
                if (pendingBytes.Count > 0)
                {
                    if (segLen > 0)
                    {
                        for (int k = start; k < i; k++) pendingBytes.Add(chunk[k]);
                    }
                    int len = pendingBytes.Count;
                    if (len > 0 && pendingBytes[len - 1] == (byte)'\r') len--;
                    byte[] merged = new byte[len];
                    pendingBytes.CopyTo(0, merged, 0, len);
                    lines.Add(Encoding.UTF8.GetString(merged));
                    pendingBytes.Clear();
                }
                else
                {
                    int len = segLen;
                    if (len > 0 && chunk[start + len - 1] == (byte)'\r') len--;
                    lines.Add(Encoding.UTF8.GetString(chunk, start, len));
                }
                start = i + 1;
            }
        }

        int rem = count - start;
        if (rem > 0)
        {
            if (pendingBytes.Count + rem > 65536)
                pendingBytes.Clear();
            else
            {
                for (int k = start; k < count; k++) pendingBytes.Add(chunk[k]);
            }
        }
        return lines;
    }

    private double PositionAt(long tick) => Math.Max(0, _position + (_playing ? Math.Max(0, tick - _anchorTicks) / 1000.0 : 0));

    private void Apply(string line)
    {
        var header = Header.Match(line);
        if (!header.Success || !int.TryParse(header.Groups[1].Value, out int pid) || pid != _pid) return;
        if (!long.TryParse(header.Groups[2].Value, out long tick)) return;
        if (line.Contains("\"songDuration\"") && line.Contains("\"songId\""))
        {
            int jsonStart = line.IndexOf('{');
            if (jsonStart < 0) return;
            try
            {
                using var doc = JsonDocument.Parse(line[jsonStart..]);
                var root = doc.RootElement;
                if (!root.TryGetProperty("songId", out var songIdEl) || !long.TryParse(songIdEl.ToString(), out long id)) return;
                _songId = id; _position = 0; _anchorTicks = tick; _playing = false;
                _duration = root.TryGetProperty("songDuration", out var durEl) &&
                            double.TryParse(durEl.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms)
                    ? ms / 1000
                    : 0;
            }
            catch { }
            return;
        }
        var seek = Seek.Match(line);
        if (seek.Success && double.TryParse(seek.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
        { _position = value; _anchorTicks = tick; return; }
        var state = State.Match(line);
        if (state.Success)
        {
            _position = PositionAt(tick);
            _anchorTicks = tick;
            _playing = state.Groups[1].Value == "1";
        }
    }
}
