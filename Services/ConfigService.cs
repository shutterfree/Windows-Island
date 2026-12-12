using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Island.Services;

public enum GlassThemeMode
{
    PureBlack,
    LiquidGlass,
    CrystalGlass
}

public sealed class IslandConfig
{
    public int StyleVersion { get; set; } = 2;
    public GlassThemeMode ThemeMode { get; set; } = GlassThemeMode.PureBlack;
    public bool EnableGlassRefraction { get; set; } = true;
    public double BlurSigma { get; set; } = 6.53;
    public double DisplacementScale { get; set; } = 43.0;
    public double BrightnessBoost { get; set; } = 1.12;
    public string CustomLocation { get; set; } = "北京";
    public bool FullScreenHide { get; set; } = true;
    public bool NotificationInterrupt { get; set; } = true;
    public bool WeChatQQAssistEnabled { get; set; } = true;
    public bool HardwareAlertsEnabled { get; set; } = true;
    public bool AutoHideEnabled { get; set; } = true;
    public bool HideFromCapture { get; set; } = false;
    public bool ClipboardHistory { get; set; } = false;
    public string PreferredMonitor { get; set; } = "";
    public double TopOffsetPx { get; set; } = 4.0;
    public double HorizontalOffsetPx { get; set; } = 0.0;
    public string AiApiBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string AiApiKey { get; set; } = "";
    public string AiModel { get; set; } = "gpt-4o-mini";
    public bool EnableBuiltInL3Control { get; set; } = true;
    public bool EnableMcpServer { get; set; } = true;
    public Dictionary<string, int> AppLaunchCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ConfigService
{
    private readonly string _configDir;
    private readonly string _configPath;
    private readonly string _legacyStatsPath;
    private readonly object _saveLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public IslandConfig Current { get; private set; } = new();

    public ConfigService()
    {
        _configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget");
        _configPath = Path.Combine(_configDir, "config.json");
        _legacyStatsPath = Path.Combine(_configDir, "app_stats.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                string json = File.ReadAllText(_configPath);
                var loaded = JsonSerializer.Deserialize<IslandConfig>(json);
                if (loaded != null)
                {
                    Current = loaded;
                    Current.AppLaunchCounts ??= new(StringComparer.OrdinalIgnoreCase);
                    if (Current.StyleVersion < 2)
                    {
                        Current.StyleVersion = 2;
                        Current.ThemeMode = GlassThemeMode.PureBlack;
                        Save();
                    }
                    return;
                }
            }
        }
        catch { }

        // Migrate legacy Registry settings and app_stats.json on first run.
        var migrated = new IslandConfig();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\IslandWidget", false);
            if (key != null)
            {
                if (key.GetValue("CustomLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                    migrated.CustomLocation = loc;
                if (key.GetValue("FullScreenHide") is int fs)
                    migrated.FullScreenHide = fs != 0;
                if (key.GetValue("NotificationInterrupt") is int notif)
                    migrated.NotificationInterrupt = notif != 0;
                if (key.GetValue("ClipboardHistory") is int clip)
                    migrated.ClipboardHistory = clip != 0;
            }
        }
        catch { }

        try
        {
            if (File.Exists(_legacyStatsPath))
            {
                var stats = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(_legacyStatsPath));
                if (stats != null) migrated.AppLaunchCounts = new(stats, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { }

        Current = migrated;
        Save();
    }

    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(_configDir);
                string tempPath = _configPath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(Current, JsonOpts));
                File.Move(tempPath, _configPath, overwrite: true);
            }
            catch { }
        }
    }

    public void IncrementAppLaunch(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return;
        lock (_saveLock)
        {
            Current.AppLaunchCounts.TryGetValue(appName, out int count);
            Current.AppLaunchCounts[appName] = count + 1;
        }
        Save();
    }

    public bool CheckStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            return key?.GetValue("IslandWidget") != null;
        }
        catch { return false; }
    }

    public bool SetStartup(bool enable)
    {
        try
        {
            string exePath = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(exePath)) return false;
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (enable) key?.SetValue("IslandWidget", $"\"{exePath}\"");
            else key?.DeleteValue("IslandWidget", false);
            return CheckStartup() == enable;
        }
        catch { return false; }
    }
}
