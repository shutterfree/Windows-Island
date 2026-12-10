using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Island;

internal sealed class NetEaseLogReader
{
    internal sealed record Snapshot(long SongId, string Title, string Artist, bool Playing, double Position, double Duration);
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"NetEase\CloudMusic\cloudmusic.elog");
    private long _offset, _songId, _anchorTicks;
    private double _position, _duration;
    private bool _playing;
    private int _pid;
    private string _pending = "";
    private static readonly Regex Header = new(@"^\[(\d+):\d+:\d{4}/\d{6}:(\d+):", RegexOptions.Compiled);
    private static readonly Regex Seek = new("\"setPlayingPosition\",([0-9.]+)", RegexOptions.Compiled);
    private static readonly Regex State = new("\"native[^\"]*state\",([0-9]+),", RegexOptions.Compiled);

    public Snapshot? Read()
    {
        var processes = Process.GetProcessesByName("cloudmusic");
        if (processes.Length == 0) return null;
        try
        {
            var main = processes.FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Contains(" - "));
            if (main == null || !File.Exists(_path)) return null;
            if (_pid != main.Id) { _pid = main.Id; _offset = 0; _songId = 0; _playing = false; _position = 0; _pending = ""; }
            string caption = main.MainWindowTitle;
            int separator = caption.LastIndexOf(" - ", StringComparison.Ordinal);
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length < _offset) { _offset = 0; _pending = ""; }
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
            string decoded = _pending + Encoding.UTF8.GetString(bytes, 0, read);
            int end = decoded.LastIndexOf('\n');
            if (end >= 0)
            {
                foreach (string line in decoded[..end].Split('\n')) Apply(line);
                _pending = decoded[(end + 1)..];
            }
            else _pending = decoded.Length > 65536 ? "" : decoded;
            if (_songId <= 0) return null;
            double position = PositionAt(Environment.TickCount64);
            if (_duration > 0) position = Math.Min(position, _duration);
            return new Snapshot(_songId, caption[..separator].Trim(), caption[(separator + 3)..].Trim(), _playing, position, _duration);
        }
        catch { return null; }
        finally { foreach (var p in processes) p.Dispose(); }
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
                if (!long.TryParse(root.GetProperty("songId").ToString(), out long id)) return;
                _songId = id; _position = 0; _anchorTicks = tick; _playing = false;
                _duration = double.TryParse(root.GetProperty("songDuration").ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) ? ms / 1000 : 0;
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
