using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

public sealed record GitHubReleaseAsset(string Name, string DownloadUrl, long SizeBytes);

public sealed record UpdateReleaseInfo(
    string Repo,
    string TagName,
    Version Version,
    string ReleaseUrl,
    string ReleaseNotes,
    string? AssetName,
    string? DownloadUrl,
    long AssetSizeBytes,
    string? ExpectedSha256);

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    Version CurrentVersion,
    UpdateReleaseInfo? Latest,
    string Message,
    bool RateLimited = false);

public sealed record UpdateApplyResult(
    bool Success,
    bool NeedsShutdown,
    string Message,
    string? FallbackReleaseUrl = null);

/// <summary>
/// Self-contained GitHub Releases updater for Windows Island single-file executables:
/// - Queries GitHub Releases API (with zero-quota HTML redirect fallback on 403/429 rate-limit)
/// - Matches slim vs standalone .exe (or .zip) assets automatically
/// - Verifies Windows PE ('MZ') header, reasonable size, and optional SHA-256 digest
/// - Performs same-volume atomic in-place replacement (Island.exe -> Island.exe.old -> new Island.exe)
///   with instant rollback on error, then relaunches with --replace-existing and --cleanup-old.
/// </summary>
public static class AppUpdateService
{
    public const string DefaultGitHubRepo = "shutterfree/Windows-Island";
    private const long MinValidExeBytes = 1_000_000;
    private const long SlimExeThresholdBytes = 45_000_000;

    private static readonly Regex RepoSlugRegex = new(@"^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$", RegexOptions.Compiled);
    private static readonly Regex SemVerRegex = new(@"(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.Compiled);
    private static readonly Regex Sha256Regex = new(@"\b([0-9a-fA-F]{64})\b", RegexOptions.Compiled);

    public static Version CurrentVersion { get; } = ResolveCurrentVersion();

    public static string CurrentVersionDisplay
    {
        get
        {
            var v = CurrentVersion ?? new Version(5, 0, 0, 0);
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    private static readonly HttpClient ApiClient = CreateHttpClient(TimeSpan.FromSeconds(12), allowAutoRedirect: true);
    private static readonly HttpClient NoRedirectClient = CreateHttpClient(TimeSpan.FromSeconds(10), allowAutoRedirect: false);
    private static readonly HttpClient DownloadClient = CreateHttpClient(TimeSpan.FromMinutes(8), allowAutoRedirect: true);

    private static Version ResolveCurrentVersion()
    {
        try
        {
            var v = typeof(AppUpdateService).Assembly.GetName().Version;
            if (v != null && (v.Major > 0 || v.Minor > 0))
                return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }
        catch { }
        return new Version(5, 0, 0, 0);
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout, bool allowAutoRedirect)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(12),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = allowAutoRedirect
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"WindowsIsland/{CurrentVersionDisplay}");
        return client;
    }

    public static bool TryNormalizeGitHubRepo(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
                return false;

            var segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length < 2) return false;
            s = $"{segs[0]}/{segs[1]}";
        }
        else
        {
            s = s.Trim('/');
        }

        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];

        if (!RepoSlugRegex.IsMatch(s)) return false;
        normalized = s;
        return true;
    }

    public static bool TryParseSemVer(string? tag, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;

        var m = SemVerRegex.Match(tag.Trim());
        if (!m.Success) return false;

        if (!int.TryParse(m.Groups[1].Value, out int major)) return false;
        if (!int.TryParse(m.Groups[2].Value, out int minor)) return false;
        int build = m.Groups[3].Success && int.TryParse(m.Groups[3].Value, out int b) ? b : 0;
        int rev = m.Groups[4].Success && int.TryParse(m.Groups[4].Value, out int r) ? r : 0;
        version = new Version(major, minor, build, rev);
        return true;
    }

    public static int CompareVersions(Version a, Version b)
    {
        int c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        if (c != 0) return c;
        c = Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
        if (c != 0) return c;
        return Math.Max(0, a.Revision).CompareTo(Math.Max(0, b.Revision));
    }

    public static bool IsAllowedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;
        string host = uri.Host.ToLowerInvariant();
        return host == "github.com" ||
               host.EndsWith(".githubusercontent.com", StringComparison.Ordinal) ||
               host == "ghfast.top" ||
               host == "gh-proxy.com";
    }

    public static bool IsCurrentBuildSlim()
    {
        try
        {
            string? path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return new FileInfo(path).Length < SlimExeThresholdBytes;
        }
        catch { }
        return false;
    }

    public static GitHubReleaseAsset? SelectBestAsset(IReadOnlyList<GitHubReleaseAsset> assets, bool preferSlim)
    {
        if (assets == null || assets.Count == 0) return null;

        var valid = assets.Where(a => !string.IsNullOrWhiteSpace(a.Name) && IsAllowedDownloadUrl(a.DownloadUrl)).ToList();
        var exes = valid
            .Where(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                        !a.Name.Contains("unins", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (exes.Count == 1) return exes[0];
        if (exes.Count > 1)
        {
            static bool IsSlimName(string n) =>
                n.Contains("slim", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("lite", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("framework", StringComparison.OrdinalIgnoreCase);

            var islandExes = exes.Where(a => a.Name.Contains("island", StringComparison.OrdinalIgnoreCase)).ToList();
            var pool = islandExes.Count > 0 ? islandExes : exes;

            var matched = preferSlim
                ? pool.FirstOrDefault(a => IsSlimName(a.Name))
                : pool.FirstOrDefault(a => !IsSlimName(a.Name));
            return matched ?? pool[0];
        }

        // Fallback: zip package containing Island.exe
        var zips = valid.Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
        if (zips.Count > 0)
        {
            return zips.FirstOrDefault(a => a.Name.Contains("island", StringComparison.OrdinalIgnoreCase)) ?? zips[0];
        }

        return null;
    }

    public static string? TryExtractSha256FromText(string? text, string? assetName)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (!string.IsNullOrWhiteSpace(assetName))
        {
            foreach (string line in lines)
            {
                if (line.Contains(assetName, StringComparison.OrdinalIgnoreCase))
                {
                    var m = Sha256Regex.Match(line);
                    if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
                }
            }
        }
        // Single-line .sha256 file containing just one digest
        if (lines.Length <= 2)
        {
            var m = Sha256Regex.Match(text);
            if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
        }
        return null;
    }

    public static bool IsValidPeHeader(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 2 && bytes[0] == 0x4D && bytes[1] == 0x5A; // 'M', 'Z'

    public static bool IsValidPeExecutable(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length < MinValidExeBytes) return false;
            Span<byte> header = stackalloc byte[2];
            using var fs = File.OpenRead(filePath);
            int read = fs.Read(header);
            return read == 2 && IsValidPeHeader(header);
        }
        catch { return false; }
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        byte[] hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(string? repoInput, CancellationToken ct = default)
    {
        string rawRepo = string.IsNullOrWhiteSpace(repoInput) ? DefaultGitHubRepo : repoInput;
        if (!TryNormalizeGitHubRepo(rawRepo, out string repo))
        {
            return new UpdateCheckResult(false, false, CurrentVersion, null,
                "仓库地址格式无效（请填 owner/repo，例如 shutterfree/Windows-Island）");
        }

        string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await ApiClient.SendAsync(req, ct);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(true, false, CurrentVersion, null,
                    $"仓库 {repo} 暂无已发布的 Release 版本");
            }

            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var fallback = await TryCheckViaRedirectFallbackAsync(repo, ct);
                if (fallback != null) return fallback;
                return new UpdateCheckResult(false, false, CurrentVersion, null,
                    "GitHub API 访问频率受限，请稍后再试或直接打开发布页", RateLimited: true);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(false, false, CurrentVersion, null,
                    $"检查更新失败（HTTP {(int)resp.StatusCode}）");
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            var release = await ParseReleaseJsonAsync(repo, json, ct);
            if (release == null)
            {
                return new UpdateCheckResult(false, false, CurrentVersion, null,
                    "未解析到有效的版本号标签");
            }

            bool hasUpdate = CompareVersions(release.Version, CurrentVersion) > 0;
            string msg = hasUpdate
                ? $"发现新版本 {release.TagName}"
                : $"当前已是最新版本（v{CurrentVersionDisplay}）";

            return new UpdateCheckResult(true, hasUpdate, CurrentVersion, release, msg);
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(false, false, CurrentVersion, null, "已取消检查更新");
        }
        catch (Exception ex)
        {
            var fallback = await TryCheckViaRedirectFallbackAsync(repo, ct);
            if (fallback != null) return fallback;
            App.LogDiag("AppUpdateService.Check", ex.Message);
            return new UpdateCheckResult(false, false, CurrentVersion, null,
                "无法连接 GitHub（请检查网络或代理设置）");
        }
    }

    private static async Task<UpdateReleaseInfo?> ParseReleaseJsonAsync(string repo, string json, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string tag = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "").Trim() : "";
        if (!TryParseSemVer(tag, out var parsedVer)) return null;

        string htmlUrl = root.TryGetProperty("html_url", out var u) && !string.IsNullOrWhiteSpace(u.GetString())
            ? u.GetString()!
            : $"https://github.com/{repo}/releases/tag/{tag}";
        string notes = root.TryGetProperty("body", out var b) ? (b.GetString() ?? "").Trim() : "";

        var assets = new List<GitHubReleaseAsset>();
        if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string name = item.TryGetProperty("name", out var n) ? (n.GetString() ?? "").Trim() : "";
                string dl = item.TryGetProperty("browser_download_url", out var d) ? (d.GetString() ?? "").Trim() : "";
                long size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out long sv) ? sv : 0;
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(dl))
                    assets.Add(new GitHubReleaseAsset(name, dl, size));
            }
        }

        var chosen = SelectBestAsset(assets, IsCurrentBuildSlim());
        string? sha256 = TryExtractSha256FromText(notes, chosen?.Name);

        // Optional SHA256SUMS / *.sha256 sidecar verification
        if (sha256 == null && chosen != null)
        {
            var sumAsset = assets.FirstOrDefault(a =>
                a.SizeBytes is > 0 and <= 65536 &&
                (a.Name.Equals($"{chosen.Name}.sha256", StringComparison.OrdinalIgnoreCase) ||
                 a.Name.Contains("sha256", StringComparison.OrdinalIgnoreCase)));
            if (sumAsset != null && IsAllowedDownloadUrl(sumAsset.DownloadUrl))
            {
                try
                {
                    string sumText = await ApiClient.GetStringAsync(sumAsset.DownloadUrl, ct);
                    sha256 = TryExtractSha256FromText(sumText, chosen.Name);
                }
                catch { }
            }
        }

        return new UpdateReleaseInfo(
            repo,
            string.IsNullOrEmpty(tag) ? $"v{parsedVer}" : tag,
            parsedVer,
            htmlUrl,
            notes,
            chosen?.Name,
            chosen?.DownloadUrl,
            chosen?.SizeBytes ?? 0,
            sha256);
    }

    private static async Task<UpdateCheckResult?> TryCheckViaRedirectFallbackAsync(string repo, CancellationToken ct)
    {
        try
        {
            string latestPage = $"https://github.com/{repo}/releases/latest";
            using var resp = await NoRedirectClient.GetAsync(latestPage, ct);
            string? loc = resp.Headers.Location?.ToString();
            if (string.IsNullOrWhiteSpace(loc)) return null;

            const string marker = "/releases/tag/";
            int idx = loc.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            string tag = Uri.UnescapeDataString(loc[(idx + marker.Length)..].Split('?', '#')[0].Trim('/'));
            if (!TryParseSemVer(tag, out var ver)) return null;

            string releaseUrl = loc.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? loc
                : $"https://github.com/{repo}/releases/tag/{tag}";
            string defaultDl = $"https://github.com/{repo}/releases/download/{tag}/Island.exe";
            var info = new UpdateReleaseInfo(repo, tag, ver, releaseUrl, "", "Island.exe", defaultDl, 0, null);
            bool hasUpdate = CompareVersions(ver, CurrentVersion) > 0;
            return new UpdateCheckResult(
                true,
                hasUpdate,
                CurrentVersion,
                info,
                hasUpdate ? $"发现新版本 {tag}" : $"当前已是最新版本（v{CurrentVersionDisplay}）");
        }
        catch { return null; }
    }

    public static async Task<UpdateApplyResult> DownloadAndApplyUpdateAsync(
        UpdateReleaseInfo release,
        Action<double, string>? onProgress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.DownloadUrl) || !IsAllowedDownloadUrl(release.DownloadUrl))
        {
            return new UpdateApplyResult(false, false,
                "此版本未附带可自动下载的 Island.exe，请打开发布页手动下载",
                release.ReleaseUrl);
        }

        string updatesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "IslandWidget",
            "updates");
        Directory.CreateDirectory(updatesDir);

        string safeTag = Regex.Replace(release.TagName, @"[^A-Za-z0-9._-]", "_");
        bool isZip = (release.AssetName ?? release.DownloadUrl).EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        string partPath = Path.Combine(updatesDir, $"Island-{safeTag}.part");
        string stagedExePath = Path.Combine(updatesDir, $"Island-{safeTag}.exe");

        try
        {
            TryDeleteQuietly(partPath);
            TryDeleteQuietly(stagedExePath);

            // Try official GitHub download first; fallback to mirror only if direct connection fails
            string[] candidates =
            {
                release.DownloadUrl,
                $"https://ghfast.top/{release.DownloadUrl}"
            };

            Exception? lastEx = null;
            bool downloaded = false;
            for (int i = 0; i < candidates.Length; i++)
            {
                string url = candidates[i];
                if (!IsAllowedDownloadUrl(url)) continue;
                try
                {
                    onProgress?.Invoke(0.02, i == 0 ? "正在连接下载源…" : "直连超时，切换备用镜像下载…");
                    await DownloadToFileAsync(url, partPath, release.AssetSizeBytes, onProgress, ct);
                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastEx = ex;
                    TryDeleteQuietly(partPath);
                }
            }

            if (!downloaded)
            {
                return new UpdateApplyResult(false, false,
                    $"下载失败（{lastEx?.Message ?? "网络异常"}），可点击发布页手动下载",
                    release.ReleaseUrl);
            }

            onProgress?.Invoke(0.92, "正在校验安装包完整性…");

            if (!string.IsNullOrWhiteSpace(release.ExpectedSha256))
            {
                string actualSha = ComputeFileSha256Hex(partPath);
                if (!string.Equals(actualSha, release.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteQuietly(partPath);
                    return new UpdateApplyResult(false, false, "文件 SHA-256 校验未通过，已取消安装", release.ReleaseUrl);
                }
            }

            if (isZip)
            {
                if (!TryExtractIslandExeFromZip(partPath, stagedExePath))
                {
                    TryDeleteQuietly(partPath);
                    return new UpdateApplyResult(false, false, "压缩包中未找到 Island.exe", release.ReleaseUrl);
                }
                TryDeleteQuietly(partPath);
            }
            else
            {
                File.Move(partPath, stagedExePath, overwrite: true);
            }

            if (!IsValidPeExecutable(stagedExePath))
            {
                TryDeleteQuietly(stagedExePath);
                return new UpdateApplyResult(false, false, "下载文件不是有效的 Windows 可执行程序，已中止", release.ReleaseUrl);
            }

            onProgress?.Invoke(0.97, "正在应用更新并准备重启…");
            return ApplyStagedExecutableAndRelaunch(stagedExePath, release.ReleaseUrl);
        }
        catch (OperationCanceledException)
        {
            TryDeleteQuietly(partPath);
            TryDeleteQuietly(stagedExePath);
            return new UpdateApplyResult(false, false, "已取消下载");
        }
        catch (Exception ex)
        {
            TryDeleteQuietly(partPath);
            TryDeleteQuietly(stagedExePath);
            App.LogDiag("AppUpdateService.Apply", ex.Message);
            return new UpdateApplyResult(false, false, $"更新安装失败：{ex.Message}", release.ReleaseUrl);
        }
    }

    private static async Task DownloadToFileAsync(
        string url,
        string destinationPath,
        long expectedBytes,
        Action<double, string>? onProgress,
        CancellationToken ct)
    {
        using var resp = await DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? expectedBytes;
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        byte[] buffer = new byte[81920];
        long downloaded = 0;
        long lastReportTick = 0;

        while (true)
        {
            int n = await netStream.ReadAsync(buffer, ct);
            if (n == 0) break;
            await fileStream.WriteAsync(buffer.AsMemory(0, n), ct);
            downloaded += n;

            long now = Environment.TickCount64;
            if (now - lastReportTick >= 120)
            {
                lastReportTick = now;
                double mbDone = downloaded / (1024.0 * 1024.0);
                if (totalBytes > 0)
                {
                    double ratio = Math.Clamp((double)downloaded / totalBytes, 0.0, 0.90);
                    double mbTotal = totalBytes / (1024.0 * 1024.0);
                    int pct = (int)Math.Round((double)downloaded * 100.0 / totalBytes);
                    onProgress?.Invoke(ratio, $"正在下载 {pct}% · {mbDone:F1} / {mbTotal:F1} MB");
                }
                else
                {
                    onProgress?.Invoke(0.5, $"正在下载 · {mbDone:F1} MB");
                }
            }
        }
        await fileStream.FlushAsync(ct);
    }

    private static bool TryExtractIslandExeFromZip(string zipPath, string destinationExePath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.Entries.FirstOrDefault(e =>
                e.Name.Equals("Island.exe", StringComparison.OrdinalIgnoreCase))
                ?? archive.Entries.FirstOrDefault(e =>
                    e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && e.Length >= MinValidExeBytes);
            if (entry == null) return false;
            entry.ExtractToFile(destinationExePath, overwrite: true);
            return true;
        }
        catch { return false; }
    }

    private static UpdateApplyResult ApplyStagedExecutableAndRelaunch(string stagedExePath, string fallbackReleaseUrl)
    {
        string currentExe = Environment.ProcessPath ?? "";
        string? currentDir = string.IsNullOrWhiteSpace(currentExe) ? null : Path.GetDirectoryName(currentExe);
        bool canReplaceInPlace = !string.IsNullOrWhiteSpace(currentDir) && IsDirectoryWritable(currentDir);

        string targetExe;
        string? backupPath = null;

        if (canReplaceInPlace && !string.IsNullOrWhiteSpace(currentExe))
        {
            targetExe = currentExe;
            backupPath = currentExe + ".old";
            string sameVolumeNew = currentExe + ".new";

            TryDeleteQuietly(sameVolumeNew);
            TryDeleteQuietly(backupPath);

            // Stage onto the same volume first so the swap is an atomic same-volume NTFS rename
            File.Copy(stagedExePath, sameVolumeNew, overwrite: true);
            TryDeleteQuietly(stagedExePath);

            try
            {
                File.Move(currentExe, backupPath, overwrite: true);
                try
                {
                    File.Move(sameVolumeNew, currentExe, overwrite: true);
                }
                catch
                {
                    // Instant rollback if placing the new binary fails
                    try { if (File.Exists(backupPath) && !File.Exists(currentExe)) File.Move(backupPath, currentExe); } catch { }
                    TryDeleteQuietly(sameVolumeNew);
                    throw;
                }
            }
            catch (Exception ex)
            {
                TryDeleteQuietly(sameVolumeNew);
                App.LogDiag("AppUpdateService.InPlaceSwap", ex.Message);
                return new UpdateApplyResult(false, false,
                    "无法替换当前程序文件（可能被权限或安全软件锁定），请打开发布页手动覆盖",
                    fallbackReleaseUrl);
            }
        }
        else
        {
            // Read-only install dir (e.g. Program Files): install into per-user LocalAppData and auto-migrate autostart
            string localDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WindowsIsland");
            Directory.CreateDirectory(localDir);
            targetExe = Path.Combine(localDir, "Island.exe");
            File.Copy(stagedExePath, targetExe, overwrite: true);
            TryDeleteQuietly(stagedExePath);
        }

        var args = new List<string>
        {
            "--replace-existing",
            $"--updated-from={CurrentVersionDisplay}"
        };
        if (!string.IsNullOrWhiteSpace(backupPath))
            args.Add($"--cleanup-old=\"{backupPath}\"");

        var psi = new ProcessStartInfo
        {
            FileName = targetExe,
            Arguments = string.Join(" ", args),
            WorkingDirectory = Path.GetDirectoryName(targetExe) ?? Environment.CurrentDirectory,
            UseShellExecute = false
        };
        Process.Start(psi);

        return new UpdateApplyResult(true, NeedsShutdown: true, "更新已安装，正在重启灵动岛…");
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".island_write_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    private static void TryDeleteQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
