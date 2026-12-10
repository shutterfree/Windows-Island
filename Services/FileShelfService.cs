using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;

namespace Island.Services;

public sealed record ShelfFileItem(
    string FullPath,
    string FileName,
    string SizeText,
    bool IsDirectory,
    ImageSource? Icon);

/// <summary>
/// In-memory Drop Shelf (inspired by macOS BoringNotch / Holm):
/// drag files onto the Dynamic Island to stash them, switch windows, then drag them straight out into WeChat/browser/apps.
/// </summary>
public sealed class FileShelfService
{
    private const int MaxItems = 12;
    private readonly IconCacheService _iconCache;
    private readonly List<ShelfFileItem> _items = new();
    private readonly object _lock = new();

    public event Action? Changed;

    public FileShelfService(IconCacheService iconCache)
    {
        _iconCache = iconCache;
    }

    public int Count
    {
        get { lock (_lock) return _items.Count; }
    }

    public List<ShelfFileItem> GetSnapshot()
    {
        lock (_lock) return _items.ToList();
    }

    public string[] GetAllValidPaths()
    {
        lock (_lock)
            return _items.Select(x => x.FullPath).Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
    }

    public int AddFiles(IEnumerable<string> paths)
    {
        int added = 0;
        lock (_lock)
        {
            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                bool isDir = Directory.Exists(raw);
                bool isFile = !isDir && File.Exists(raw);
                if (!isDir && !isFile) continue;

                // Deduplicate & move existing entry to front
                int existingIdx = _items.FindIndex(x => string.Equals(x.FullPath, raw, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    var existing = _items[existingIdx];
                    _items.RemoveAt(existingIdx);
                    _items.Insert(0, existing);
                    added++;
                    continue;
                }

                string name = Path.GetFileName(raw.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(name)) name = raw;
                string sizeText = isDir ? "文件夹" : FormatFileSize(raw);
                var icon = _iconCache.GetFileIcon(raw);

                _items.Insert(0, new ShelfFileItem(raw, name, sizeText, isDir, icon));
                if (_items.Count > MaxItems) _items.RemoveAt(_items.Count - 1);
                added++;
            }
        }

        if (added > 0) Changed?.Invoke();
        return added;
    }

    public void Remove(string fullPath)
    {
        bool removed;
        lock (_lock)
            removed = _items.RemoveAll(x => string.Equals(x.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed) Changed?.Invoke();
    }

    public void Clear()
    {
        bool hadAny;
        lock (_lock)
        {
            hadAny = _items.Count > 0;
            _items.Clear();
        }
        if (hadAny) Changed?.Invoke();
    }

    private static string FormatFileSize(string path)
    {
        try
        {
            long len = new FileInfo(path).Length;
            if (len >= 1024L * 1024 * 1024) return $"{len / 1024.0 / 1024.0 / 1024.0:F1} GB";
            if (len >= 1024L * 1024) return $"{len / 1024.0 / 1024.0:F1} MB";
            if (len >= 1024L) return $"{len / 1024.0:F0} KB";
            return $"{len} B";
        }
        catch { return ""; }
    }
}
