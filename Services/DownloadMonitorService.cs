using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;

namespace Island.Services;

public sealed record ActiveDownloadSnapshot(
    bool IsActive,
    string FileName,
    long DownloadedBytes,
    double BytesPerSecond,
    string TempPath);

/// <summary>
/// Event-driven browser download Live Activity monitor (FileSystemWatcher on Downloads folder, 0% idle CPU).
/// Tracks Chrome/Edge (.crdownload), Firefox (.part), and generic partial downloads; emits live speed & completion events.
/// </summary>
public sealed class DownloadMonitorService : IDisposable
{
    private static readonly string[] PartialExts = { ".crdownload", ".part", ".fdmdownload", ".download" };

    private readonly string _downloadsDir;
    private FileSystemWatcher? _watcher;
    private readonly Timer _sampleTimer;
    private readonly ConcurrentDictionary<string, (long LastBytes, DateTime LastAt, DateTime FirstSeen)> _tracked = new(StringComparer.OrdinalIgnoreCase);
    private ActiveDownloadSnapshot _current = new(false, "", 0, 0, "");
    private bool _enabled = true;
    private bool _disposed;

    public event Action<ActiveDownloadSnapshot>? ProgressChanged;
    public event Action<string>? DownloadCompleted;

    public ActiveDownloadSnapshot Current => _current;
    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value)
            {
                _tracked.Clear();
                Publish(new ActiveDownloadSnapshot(false, "", 0, 0, ""));
            }
        }
    }

    public DownloadMonitorService()
    {
        _downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        _sampleTimer = new Timer(_ => SampleActiveDownloads(), null, Timeout.Infinite, Timeout.Infinite);
        TryStartWatcher();
    }

    private void TryStartWatcher()
    {
        if (!Directory.Exists(_downloadsDir)) return;
        try
        {
            _watcher = new FileSystemWatcher(_downloadsDir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };
            _watcher.Created += OnFileChanged;
            _watcher.Changed += OnFileChanged;
            _watcher.Renamed += OnFileRenamed;
            _watcher.Deleted += OnFileDeleted;
        }
        catch { }
    }

    private static bool IsPartialFile(string path)
    {
        string ext = Path.GetExtension(path);
        return PartialExts.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
    }

    private static string CleanDisplayName(string partialPath)
    {
        string name = Path.GetFileName(partialPath);
        foreach (string ext in PartialExts)
        {
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                name = name[..^ext.Length];
        }
        if (name.StartsWith("Unconfirmed ", StringComparison.OrdinalIgnoreCase))
            return "浏览器下载中";
        return string.IsNullOrWhiteSpace(name) ? "正在下载" : name;
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed || !_enabled || !IsPartialFile(e.FullPath)) return;
        var now = DateTime.UtcNow;
        _tracked.TryAdd(e.FullPath, (0, now, now));
        _sampleTimer.Change(250, 900);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (_disposed || !_enabled) return;
        if (IsPartialFile(e.OldFullPath) && !IsPartialFile(e.FullPath))
        {
            _tracked.TryRemove(e.OldFullPath, out _);
            if (_tracked.IsEmpty)
            {
                _sampleTimer.Change(Timeout.Infinite, Timeout.Infinite);
                Publish(new ActiveDownloadSnapshot(false, "", 0, 0, ""));
            }
            if (File.Exists(e.FullPath))
                DownloadCompleted?.Invoke(e.FullPath);
        }
        else if (IsPartialFile(e.FullPath))
        {
            _tracked.TryRemove(e.OldFullPath, out _);
            var now = DateTime.UtcNow;
            _tracked.TryAdd(e.FullPath, (0, now, now));
            _sampleTimer.Change(250, 900);
        }
    }

    private void OnFileDeleted(object sender, FileSystemEventArgs e)
    {
        if (_tracked.TryRemove(e.FullPath, out _) && _tracked.IsEmpty)
        {
            _sampleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            Publish(new ActiveDownloadSnapshot(false, "", 0, 0, ""));
        }
    }

    private void SampleActiveDownloads()
    {
        if (_disposed || !_enabled) return;
        var now = DateTime.UtcNow;
        ActiveDownloadSnapshot? best = null;

        foreach (string path in _tracked.Keys.ToList())
        {
            try
            {
                if (!File.Exists(path))
                {
                    _tracked.TryRemove(path, out _);
                    continue;
                }
                var fi = new FileInfo(path);
                long size = fi.Length;
                if (_tracked.TryGetValue(path, out var prev))
                {
                    double dt = Math.Max(0.25, (now - prev.LastAt).TotalSeconds);
                    double speed = Math.Max(0, (size - prev.LastBytes) / dt);
                    // Drop stale partial files idle for > 25s
                    if (size == prev.LastBytes && (now - fi.LastWriteTimeUtc).TotalSeconds > 25)
                    {
                        _tracked.TryRemove(path, out _);
                        continue;
                    }
                    _tracked[path] = (size, now, prev.FirstSeen);
                    if (best == null || size > best.DownloadedBytes)
                        best = new ActiveDownloadSnapshot(true, CleanDisplayName(path), size, speed, path);
                }
            }
            catch
            {
                _tracked.TryRemove(path, out _);
            }
        }

        if (best == null)
        {
            _sampleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            Publish(new ActiveDownloadSnapshot(false, "", 0, 0, ""));
        }
        else
        {
            Publish(best);
        }
    }

    private void Publish(ActiveDownloadSnapshot snap)
    {
        bool changed = snap.IsActive != _current.IsActive ||
                       snap.FileName != _current.FileName ||
                       Math.Abs(snap.DownloadedBytes - _current.DownloadedBytes) >= 32768;
        _current = snap;
        if (changed) ProgressChanged?.Invoke(snap);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    public void Dispose()
    {
        _disposed = true;
        _sampleTimer.Dispose();
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }
}
