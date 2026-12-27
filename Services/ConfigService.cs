using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Island.Services.OpenSky;
using Microsoft.Win32;

namespace Island.Services;

public enum GlassThemeMode
{
    PureBlack = 0,
    Win11Acrylic = 1
}

public enum AiProviderMode
{
    CustomOpenAi = 0,
    ChatGptCodex = 1,
    ClaudeCli = 2,
    ClaudeApi = 3,
    GeminiApi = 4,
    LocalOllama = 5,
    AntigravityCli = 6
}

public enum AiThinkingEffort
{
    Low = 0,
    Medium = 1,
    High = 2,
    XHigh = 3
}

public sealed class EmailAccountConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Provider { get; set; } = "QQ"; // QQ | Gmail | 163 | Outlook | Custom
    public string Email { get; set; } = "";
    public string ImapHost { get; set; } = "imap.qq.com";
    public int ImapPort { get; set; } = 993;
    public string ProtectedPasswordBase64 { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public uint LastSeenUid { get; set; }
    public uint UidValidity { get; set; }
}

public sealed class IslandConfig
{
    public int StyleVersion { get; set; } = 3;
    public GlassThemeMode ThemeMode { get; set; } = GlassThemeMode.PureBlack;
    public bool EnableGlassRefraction { get; set; } = true;
    public double BlurSigma { get; set; } = 6.53;
    public double DisplacementScale { get; set; } = 43.0;
    public double BrightnessBoost { get; set; } = 1.12;
    public string CustomLocation { get; set; } = "北京";
    public bool WeatherAutoLocateByIp { get; set; } = true;
    public bool FullScreenHide { get; set; } = true;
    public bool NotificationInterrupt { get; set; } = true;
    public bool WeChatQQAssistEnabled { get; set; } = true;
    public bool ForegroundSilenceEnabled { get; set; } = true;
    public bool SuppressAntigravityDuplicateToast { get; set; } = true;
    public bool MaskGenericSystemNotifications { get; set; } = true;
    public bool HardwareAlertsEnabled { get; set; } = true;
    public bool PrivacyIndicatorEnabled { get; set; } = true;
    public bool SmartClipboardEnabled { get; set; } = true;
    public bool DownloadMonitorEnabled { get; set; } = true;
    public bool MailAutoCopyOtp { get; set; } = false;
    public bool AutoHideEnabled { get; set; } = true;
    public bool HideFromCapture { get; set; } = false;
    public bool ClipboardHistory { get; set; } = false;
    public string PreferredMonitor { get; set; } = "";
    public double TopOffsetPx { get; set; } = 4.0;
    public double HorizontalOffsetPx { get; set; } = 0.0;
    public int HoverDelayMs { get; set; } = 180;
    public string AiApiBaseUrl { get; set; } = "https://api.openai.com/v1";
    // Legacy plaintext field retained solely for one-time automatic migration into AiApiKeyProtectedBase64.
    public string AiApiKey { get; set; } = "";
    public string AiApiKeyProtectedBase64 { get; set; } = "";
    public string AiModel { get; set; } = "gpt-4o-mini";
    public AiProviderMode AiProvider { get; set; } = AiProviderMode.CustomOpenAi;
    public AiThinkingEffort AiThinkingEffort { get; set; } = AiThinkingEffort.Low;
    public string CodexModel { get; set; } = "";
    public string ClaudeCliModel { get; set; } = "sonnet";
    public string AntigravityModel { get; set; } = AntigravityCliClient.DefaultModelId;
    public string AnthropicBaseUrl { get; set; } = "https://api.anthropic.com";
    public string AnthropicModel { get; set; } = "claude-sonnet-4-5";
    public string AnthropicApiKeyProtectedBase64 { get; set; } = "";
    public string GeminiModel { get; set; } = "gemini-2.5-flash";
    public string GeminiApiKeyProtectedBase64 { get; set; } = "";
    public string OllamaBaseUrl { get; set; } = "http://127.0.0.1:11434/v1";
    public string OllamaModel { get; set; } = "";
    public bool? CustomModelSupportsVision { get; set; }
    public bool EnableMcpServer { get; set; } = false;
    public bool RequireMcpAuthToken { get; set; } = true;
    public string McpAuthTokenProtectedBase64 { get; set; } = "";
    // v5.0 OpenSky built-in desktop control & local whisper.cpp voice engine
    public bool DesktopControlEnabled { get; set; } = true;
    public bool ComputerUseMode { get; set; } = false;
    public DesktopApprovalPolicy DesktopApprovalPolicy { get; set; } = DesktopApprovalPolicy.CostOnly;
    public bool VoiceInputEnabled { get; set; } = true;
    public VoiceSttMode VoiceSttMode { get; set; } = VoiceSttMode.Auto;
    public string WhisperModelTier { get; set; } = "base"; // base (~57MB) | small (~181MB)
    public string VoiceSttBaseUrl { get; set; } = "";
    public string VoiceSttModel { get; set; } = "whisper-1";
    public string VoiceLanguage { get; set; } = "zh-CN";
    public List<EmailAccountConfig> MailAccounts { get; set; } = new();
    public Dictionary<string, int> AppLaunchCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // In-app GitHub Releases updater preferences
    public string UpdateGitHubRepo { get; set; } = AppUpdateService.DefaultGitHubRepo;
    public bool AutoCheckUpdates { get; set; } = true;
    public long LastUpdateCheckUnixUtc { get; set; }
    public string SkippedUpdateVersion { get; set; } = "";

    public string GetAiApiKey()
    {
        if (!string.IsNullOrWhiteSpace(AiApiKeyProtectedBase64))
        {
            string decrypted = ConfigService.UnprotectSecret(AiApiKeyProtectedBase64);
            if (!string.IsNullOrEmpty(decrypted)) return decrypted;
        }
        return AiApiKey ?? "";
    }

    public void SetAiApiKey(string plainKey)
    {
        string trimmed = (plainKey ?? "").Trim();
        AiApiKey = "";
        AiApiKeyProtectedBase64 = string.IsNullOrEmpty(trimmed) ? "" : ConfigService.ProtectSecret(trimmed);
    }

    public string GetAnthropicApiKey() =>
        string.IsNullOrWhiteSpace(AnthropicApiKeyProtectedBase64)
            ? ""
            : ConfigService.UnprotectSecret(AnthropicApiKeyProtectedBase64);

    public void SetAnthropicApiKey(string plainKey)
    {
        string trimmed = (plainKey ?? "").Trim();
        AnthropicApiKeyProtectedBase64 = string.IsNullOrEmpty(trimmed) ? "" : ConfigService.ProtectSecret(trimmed);
    }

    public string GetGeminiApiKey() =>
        string.IsNullOrWhiteSpace(GeminiApiKeyProtectedBase64)
            ? ""
            : ConfigService.UnprotectSecret(GeminiApiKeyProtectedBase64);

    public void SetGeminiApiKey(string plainKey)
    {
        string trimmed = (plainKey ?? "").Trim();
        GeminiApiKeyProtectedBase64 = string.IsNullOrEmpty(trimmed) ? "" : ConfigService.ProtectSecret(trimmed);
    }

    public string GetEffectiveAntigravityModelId() =>
        AntigravityCliClient.ApplyThinkingEffort(AntigravityModel, AiThinkingEffort);

    public string GetActiveModelLabel() => AiProvider switch
    {
        AiProviderMode.AntigravityCli => $"反重力 · {AntigravityCliClient.FormatFriendlyModelName(GetEffectiveAntigravityModelId())}",
        AiProviderMode.ChatGptCodex => string.IsNullOrWhiteSpace(CodexModel) ? "ChatGPT" : $"ChatGPT · {CodexModel}",
        AiProviderMode.ClaudeCli => ClaudeCodeCliClient.GetEffectiveModelDisplay(ClaudeCliModel),
        AiProviderMode.ClaudeApi => string.IsNullOrWhiteSpace(AnthropicModel) ? "Claude API" : AnthropicModel,
        AiProviderMode.GeminiApi => string.IsNullOrWhiteSpace(GeminiModel) ? "Gemini" : GeminiModel,
        AiProviderMode.LocalOllama => string.IsNullOrWhiteSpace(OllamaModel) ? "Ollama" : OllamaModel,
        _ => string.IsNullOrWhiteSpace(AiModel) ? "未连接模型" : AiModel
    };

    public string GetCompactModelLabel() => AiProvider switch
    {
        AiProviderMode.AntigravityCli => AntigravityCliClient.FormatFamilyDisplayName(AntigravityModel),
        AiProviderMode.ChatGptCodex => string.IsNullOrWhiteSpace(CodexModel) ? "ChatGPT" : CodexModel,
        AiProviderMode.ClaudeCli => ClaudeCodeCliClient.GetCompactModelDisplay(ClaudeCliModel),
        AiProviderMode.ClaudeApi => string.IsNullOrWhiteSpace(AnthropicModel) ? "Claude API" : AnthropicModel,
        AiProviderMode.GeminiApi => string.IsNullOrWhiteSpace(GeminiModel) ? "Gemini 2.5 Flash" : GeminiModel,
        AiProviderMode.LocalOllama => string.IsNullOrWhiteSpace(OllamaModel) ? "Ollama" : OllamaModel,
        _ => string.IsNullOrWhiteSpace(AiModel) ? "选择模型" : AiModel
    };

    public static string GetThinkingEffortShortLabel(AiThinkingEffort effort) => effort switch
    {
        AiThinkingEffort.Low => "低",
        AiThinkingEffort.Medium => "中",
        AiThinkingEffort.High => "高",
        AiThinkingEffort.XHigh => "超高",
        _ => "低"
    };

    public static string GetThinkingEffortLabel(AiThinkingEffort effort) => effort switch
    {
        AiThinkingEffort.Low => "快速思考",
        AiThinkingEffort.Medium => "均衡思考",
        AiThinkingEffort.High => "深度思考",
        AiThinkingEffort.XHigh => "极致推理",
        _ => "快速思考"
    };

    public bool SupportsDistinctXHighEffort() => AiProvider switch
    {
        AiProviderMode.AntigravityCli => AntigravityCliClient.SupportsXHighEffort(AntigravityModel),
        AiProviderMode.ChatGptCodex => true,
        AiProviderMode.ClaudeCli => !ClaudeCodeCliClient.InspectLocalSettings().IsThirdPartyProxy,
        AiProviderMode.ClaudeApi => AiAssistantService.ResolveAnthropicThinkingBudget(AnthropicModel, AiThinkingEffort.XHigh).HasValue,
        _ => false
    };

    public bool IsActiveModelVisionCapable() => AiProvider switch
    {
        AiProviderMode.AntigravityCli => true,
        AiProviderMode.ChatGptCodex => true,
        AiProviderMode.ClaudeCli => ClaudeCodeCliClient.IsEffectiveModelVisionCapable(ClaudeCliModel),
        AiProviderMode.ClaudeApi => true,
        AiProviderMode.GeminiApi => true,
        AiProviderMode.LocalOllama => AiAssistantService.IsModelVisionCapable(OllamaModel, null),
        _ => AiAssistantService.IsModelVisionCapable(AiModel, CustomModelSupportsVision)
    };
}

public sealed class ConfigService
{
    private readonly string _configDir;
    private readonly string _configPath;
    private readonly string _mcpTokenPath;
    private readonly string _legacyStatsPath;
    private readonly object _saveLock = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public IslandConfig Current { get; private set; } = new();
    public string ConfigDir => _configDir;
    public string McpTokenFilePath => _mcpTokenPath;

    public ConfigService()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget"))
    {
    }

    public ConfigService(string configDir)
    {
        _configDir = configDir;
        _configPath = Path.Combine(_configDir, "config.json");
        _mcpTokenPath = Path.Combine(_configDir, "mcp_token");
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
                    bool dirty = false;
                    Current = loaded;
                    Current.AppLaunchCounts ??= new(StringComparer.OrdinalIgnoreCase);
                    Current.MailAccounts ??= new();

                    if (Current.StyleVersion < 2)
                    {
                        Current.StyleVersion = 2;
                        Current.ThemeMode = GlassThemeMode.PureBlack;
                        dirty = true;
                    }

                    // Coerce any legacy CrystalGlass (2) value cleanly to Win11Acrylic (1)
                    if (!Enum.IsDefined(typeof(GlassThemeMode), Current.ThemeMode))
                    {
                        Current.ThemeMode = GlassThemeMode.Win11Acrylic;
                        dirty = true;
                    }

                    // v4.4 security migration:
                    // 1) Migrate legacy plaintext AiApiKey into DPAPI-encrypted AiApiKeyProtectedBase64
                    if (!string.IsNullOrWhiteSpace(Current.AiApiKey))
                    {
                        if (string.IsNullOrWhiteSpace(Current.AiApiKeyProtectedBase64))
                            Current.AiApiKeyProtectedBase64 = ProtectSecret(Current.AiApiKey.Trim());
                        Current.AiApiKey = "";
                        dirty = true;
                    }

                    // 2) Smooth upgrade for pre-v4.4 configs: keep existing local MCP integrations working while
                    //    enforcing Host/Origin/Content-Type hardening; user can enable Bearer Token in 1 click.
                    using (var doc = JsonDocument.Parse(json))
                    {
                        if (Current.StyleVersion < 3)
                        {
                            if (!doc.RootElement.TryGetProperty("RequireMcpAuthToken", out _))
                                Current.RequireMcpAuthToken = false;
                            if (!doc.RootElement.TryGetProperty("EnableMcpServer", out _))
                                Current.EnableMcpServer = true;
                            if (!doc.RootElement.TryGetProperty("MailAutoCopyOtp", out _))
                                Current.MailAutoCopyOtp = true;
                            Current.StyleVersion = 3;
                            dirty = true;
                        }

                        // Preserve pre-existing Antigravity model effort suffix (e.g. -medium/-high) on upgrade
                        if (!doc.RootElement.TryGetProperty("AiThinkingEffort", out _))
                        {
                            if (AntigravityCliClient.ExtractThinkingEffortFromModelId(Current.AntigravityModel) is AiThinkingEffort inferred &&
                                inferred != AiThinkingEffort.Low)
                            {
                                Current.AiThinkingEffort = inferred;
                                dirty = true;
                            }
                        }
                    }

                    // Ensure a persisted high-entropy MCP auth token exists for copyable JSON & local hooks
                    if (string.IsNullOrWhiteSpace(Current.McpAuthTokenProtectedBase64))
                    {
                        GenerateAndStoreMcpTokenInternal();
                        dirty = true;
                    }
                    else
                    {
                        SyncMcpTokenFile(UnprotectSecret(Current.McpAuthTokenProtectedBase64));
                    }

                    if (dirty) Save();
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            App.LogDiag("ConfigService.Load", ex.Message);
        }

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
        GenerateAndStoreMcpTokenInternal();
        Save();
    }

    public string GetOrCreateMcpAuthToken()
    {
        lock (_saveLock)
        {
            if (!string.IsNullOrWhiteSpace(Current.McpAuthTokenProtectedBase64))
            {
                string existing = UnprotectSecret(Current.McpAuthTokenProtectedBase64);
                if (existing.Length >= 32)
                {
                    if (!File.Exists(_mcpTokenPath)) SyncMcpTokenFile(existing);
                    return existing;
                }
            }

            string created = GenerateAndStoreMcpTokenInternal();
            Save();
            return created;
        }
    }

    public string RotateMcpAuthToken()
    {
        lock (_saveLock)
        {
            string next = GenerateAndStoreMcpTokenInternal();
            Save();
            return next;
        }
    }

    private string GenerateAndStoreMcpTokenInternal()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        string token;
        try
        {
            token = Convert.ToHexString(bytes).ToLowerInvariant();
            Current.McpAuthTokenProtectedBase64 = ProtectSecret(token);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
        SyncMcpTokenFile(token);
        return token;
    }

    private void SyncMcpTokenFile(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        try
        {
            Directory.CreateDirectory(_configDir);
            string tmp = _mcpTokenPath + ".tmp";
            File.WriteAllText(tmp, token, new UTF8Encoding(false));
            TryRestrictFileAclToCurrentUser(tmp);
            File.Move(tmp, _mcpTokenPath, overwrite: true);
            TryRestrictFileAclToCurrentUser(_mcpTokenPath);
        }
        catch (Exception ex)
        {
            App.LogDiag("ConfigService.SyncMcpTokenFile", ex.Message);
        }
    }

    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(_configDir);
                Current.AiApiKey = ""; // Never persist plaintext AI API key
                string tempPath = _configPath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(Current, JsonOpts), new UTF8Encoding(false));
                TryRestrictFileAclToCurrentUser(tempPath);
                File.Move(tempPath, _configPath, overwrite: true);
                TryRestrictFileAclToCurrentUser(_configPath);
            }
            catch (Exception ex)
            {
                App.LogDiag("ConfigService.Save", ex.Message);
            }
        }
    }

    public sealed record StartupSyncResult(bool WasEnabled, bool Migrated, string PreviousPath, string CurrentPath);

    public bool CheckStartup()
    {
        return !string.IsNullOrWhiteSpace(GetStartupRegisteredPath());
    }

    public string? GetStartupRegisteredPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            return ExtractExecutablePath(key?.GetValue("IslandWidget")?.ToString());
        }
        catch { return null; }
    }

    public static string? ExtractExecutablePath(string? rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand)) return null;
        string s = rawCommand.Trim();
        if (s.StartsWith('"'))
        {
            int endQuote = s.IndexOf('"', 1);
            if (endQuote > 1) return s[1..endQuote].Trim();
            return s.Trim('"').Trim();
        }
        int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx >= 0) return s[..(exeIdx + 4)].Trim();
        return s;
    }

    public static Version? TryReadExeVersion(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return null;
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exePath);
            return new Version(
                Math.Max(0, vi.FileMajorPart),
                Math.Max(0, vi.FileMinorPart),
                Math.Max(0, vi.FileBuildPart),
                Math.Max(0, vi.FilePrivatePart));
        }
        catch { return null; }
    }

    /// <summary>
    /// Pure priority rule deciding whether the currently launched binary should take over an older
    /// instance or migrate an existing autostart entry pointing to another executable path.
    /// Prevents older binaries from downgrading a newer version and ignores obj/Tests build folders.
    /// </summary>
    public static bool ShouldTakeOverStartup(
        string currentPath,
        Version currentVersion,
        DateTime currentWriteUtc,
        string? existingPath,
        bool existingExists,
        Version? existingVersion,
        DateTime existingWriteUtc,
        bool force = false)
    {
        if (string.IsNullOrWhiteSpace(currentPath) || string.IsNullOrWhiteSpace(existingPath))
            return false;

        string normCur = NormalizeFilePath(currentPath);
        string normOld = NormalizeFilePath(existingPath);
        if (string.Equals(normCur, normOld, StringComparison.OrdinalIgnoreCase))
            return false;

        if (force) return true;

        // Avoid hijacking autostart when running temporary test/build artifacts
        if (normCur.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase) ||
            normCur.Contains(@"\Tests\", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!existingExists) return true;
        if (existingVersion == null) return true;

        int cmp = AppUpdateService.CompareVersions(currentVersion, existingVersion);
        if (cmp > 0) return true;
        if (cmp < 0) return false;
        return currentWriteUtc >= existingWriteUtc;
    }

    private static string NormalizeFilePath(string path)
    {
        try { return Path.GetFullPath(path.Trim().Trim('"')); }
        catch { return path.Trim().Trim('"'); }
    }

    /// <summary>
    /// If Windows autostart is already enabled for IslandWidget and points to an older/missing executable,
    /// transparently migrates the registry entry to the current running executable and cleans legacy Startup shortcuts.
    /// </summary>
    public StartupSyncResult SyncStartupPathIfEnabled(bool forceOverwrite = false)
    {
        string currentPath = Environment.ProcessPath ?? "";
        string? registeredPath = GetStartupRegisteredPath();
        if (string.IsNullOrWhiteSpace(registeredPath))
            return new StartupSyncResult(false, false, "", currentPath);

        if (string.IsNullOrWhiteSpace(currentPath))
            return new StartupSyncResult(true, false, registeredPath, "");

        bool oldExists = File.Exists(registeredPath);
        var curVer = TryReadExeVersion(currentPath) ?? AppUpdateService.CurrentVersion;
        var curWriteUtc = File.Exists(currentPath) ? File.GetLastWriteTimeUtc(currentPath) : DateTime.UtcNow;
        var oldVer = oldExists ? TryReadExeVersion(registeredPath) : null;
        var oldWriteUtc = oldExists ? File.GetLastWriteTimeUtc(registeredPath) : DateTime.MinValue;

        if (!ShouldTakeOverStartup(currentPath, curVer, curWriteUtc, registeredPath, oldExists, oldVer, oldWriteUtc, forceOverwrite))
            return new StartupSyncResult(true, false, registeredPath, currentPath);

        bool updated = SetStartup(true);
        if (updated)
        {
            CleanupLegacyStartupShortcuts();
            App.LogDiag("ConfigService.StartupSync", $"Migrated autostart from '{registeredPath}' to '{currentPath}'");
        }
        return new StartupSyncResult(true, updated, registeredPath, currentPath);
    }

    private static void CleanupLegacyStartupShortcuts()
    {
        try
        {
            string startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrWhiteSpace(startupDir) || !Directory.Exists(startupDir)) return;
            foreach (string lnk in Directory.EnumerateFiles(startupDir, "*Island*.lnk"))
            {
                try { File.Delete(lnk); } catch { }
            }
        }
        catch { }
    }

    public bool SetStartup(bool enable)
    {
        try
        {
            string exePath = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(exePath)) return false;
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (enable)
            {
                key?.SetValue("IslandWidget", $"\"{exePath}\"");
                CleanupLegacyStartupShortcuts();
            }
            else
            {
                key?.DeleteValue("IslandWidget", false);
            }
            return CheckStartup() == enable;
        }
        catch { return false; }
    }

    public static void TryRestrictFileAclToCurrentUser(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists) return;

            var identity = WindowsIdentity.GetCurrent();
            var userSid = identity.User;
            if (userSid == null) return;

            var sec = fi.GetAccessControl();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                sec.RemoveAccessRule(rule);
            }
            sec.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            fi.SetAccessControl(sec);
        }
        catch { }
    }

    // Zero-dependency Windows DPAPI (CurrentUser scope) with explicit plaintext buffer zeroization
    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static void ZeroUnmanagedMemory(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0) return;
        for (int i = 0; i < length; i++)
            Marshal.WriteByte(ptr, i, 0);
    }

    public static string ProtectSecret(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        byte[] raw = Encoding.UTF8.GetBytes(plainText);
        IntPtr inPtr = IntPtr.Zero;
        try
        {
            inPtr = Marshal.AllocHGlobal(raw.Length);
            var inBlob = new DATA_BLOB { cbData = raw.Length, pbData = inPtr };
            Marshal.Copy(raw, 0, inPtr, raw.Length);
            if (!CryptProtectData(ref inBlob, "WindowsIslandSecret", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                return "";
            try
            {
                byte[] encrypted = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, encrypted, 0, outBlob.cbData);
                return Convert.ToBase64String(encrypted);
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        catch { return ""; }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            if (inPtr != IntPtr.Zero)
            {
                ZeroUnmanagedMemory(inPtr, raw.Length);
                Marshal.FreeHGlobal(inPtr);
            }
        }
    }

    public static string UnprotectSecret(string protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64)) return "";
        byte[]? enc = null;
        IntPtr inPtr = IntPtr.Zero;
        try
        {
            enc = Convert.FromBase64String(protectedBase64);
            inPtr = Marshal.AllocHGlobal(enc.Length);
            var inBlob = new DATA_BLOB { cbData = enc.Length, pbData = inPtr };
            Marshal.Copy(enc, 0, inPtr, enc.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                return "";
            byte[] plain = new byte[outBlob.cbData];
            try
            {
                Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                if (outBlob.pbData != IntPtr.Zero)
                {
                    ZeroUnmanagedMemory(outBlob.pbData, outBlob.cbData);
                    LocalFree(outBlob.pbData);
                }
            }
        }
        catch { return ""; }
        finally
        {
            if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
        }
    }
}
