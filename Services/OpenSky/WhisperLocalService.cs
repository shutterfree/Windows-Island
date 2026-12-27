using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services.OpenSky;

public sealed record WhisperLocalStatus(
    bool EngineReady,
    bool ModelReady,
    string Tier,
    string ModelFileName,
    string SizeLabel,
    string StatusText);

/// <summary>
/// Managed local offline speech-to-text powered by whisper.cpp (inspired by Opensky's app/whisper.js):
/// - Downloads official whisper.cpp x64 engine + verified GGML model (base ~57MB or small ~181MB) on demand into %APPDATA%\IslandWidget\whisper\.
/// - Verifies SHA-256 integrity before accepting downloaded models; supports HuggingFace + hf-mirror fallback and cancellation.
/// - Lazy-starts `whisper-server.exe` on a random loopback port with a secret request path and auto-exits after 60s idle.
/// - Also supports `whisper-cli.exe` automatically if only CLI binary is present.
/// </summary>
public sealed class WhisperLocalService : IDisposable
{
    public const string BaseModelFile = "ggml-base-q5_1.bin";
    public const string BaseModelSha256 = "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898";
    public const string SmallModelFile = "ggml-small-q5_1.bin";
    public const string SmallModelSha256 = "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb";

    public const string EngineZipUrl = "https://github.com/ggml-org/whisper.cpp/releases/latest/download/whisper-bin-x64.zip";

    private static readonly TimeSpan IdleShutdownTimeout = TimeSpan.FromSeconds(60);
    private static readonly HttpClient DownloadClient = CreateHttpClient(TimeSpan.FromMinutes(10));
    private static readonly HttpClient LocalClient = CreateHttpClient(TimeSpan.FromSeconds(40));

    private readonly string _whisperDir;
    private readonly SemaphoreSlim _serverLock = new(1, 1);
    private readonly Timer _idleTimer;

    private Process? _serverProc;
    private string? _serverUrl;
    private string? _loadedModelFile;
    private DateTime _lastUsedUtc = DateTime.MinValue;
    private volatile bool _disposed;

    public string WhisperDir => _whisperDir;

    public WhisperLocalService()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget", "whisper"))
    {
    }

    public WhisperLocalService(string whisperDir)
    {
        _whisperDir = whisperDir;
        _idleTimer = new Timer(_ => CheckIdleShutdown(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = true
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsIsland/5.0");
        return client;
    }

    public static (string FileName, string ExpectedSha256, string SizeLabel) ResolveModelSpec(string? tier)
    {
        bool isSmall = string.Equals(tier?.Trim(), "small", StringComparison.OrdinalIgnoreCase);
        return isSmall
            ? (SmallModelFile, SmallModelSha256, "181 MB")
            : (BaseModelFile, BaseModelSha256, "57 MB");
    }

    public static string[] BuildModelUrls(string modelFileName) => new[]
    {
        $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{modelFileName}",
        $"https://hf-mirror.com/ggerganov/whisper.cpp/resolve/main/{modelFileName}"
    };

    public WhisperLocalStatus GetStatus(string? tier = "base")
    {
        var (fileName, _, sizeLabel) = ResolveModelSpec(tier);
        string serverExe = Path.Combine(_whisperDir, "whisper-server.exe");
        string cliExe = Path.Combine(_whisperDir, "whisper-cli.exe");
        string modelPath = Path.Combine(_whisperDir, fileName);

        bool engineOk = File.Exists(serverExe) || File.Exists(cliExe);
        bool modelOk = File.Exists(modelPath) && new FileInfo(modelPath).Length > 10_000_000;
        string activeTier = fileName == SmallModelFile ? "small" : "base";

        string statusText = (engineOk, modelOk) switch
        {
            (true, true) => activeTier == "small" ? "本地离线语音就绪（中文增强）" : "本地离线语音就绪",
            (true, false) => $"缺少语音模型（约 {sizeLabel}）",
            _ => $"未下载离线语音包（约 {(activeTier == "small" ? "188 MB" : "65 MB")}）"
        };

        return new WhisperLocalStatus(engineOk, modelOk, activeTier, fileName, sizeLabel, statusText);
    }

    public bool IsReady(string? tier = "base")
    {
        var st = GetStatus(tier);
        return st.EngineReady && st.ModelReady;
    }

    public async Task<(bool Ok, string Message)> DownloadAndInstallAsync(
        string? tier,
        Action<double, string>? onProgress,
        CancellationToken ct)
    {
        var (modelFile, expectedSha, sizeLabel) = ResolveModelSpec(tier);
        Directory.CreateDirectory(_whisperDir);

        try
        {
            // 1. Download whisper.cpp Windows x64 binaries if missing
            bool hasEngine = File.Exists(Path.Combine(_whisperDir, "whisper-server.exe")) ||
                             File.Exists(Path.Combine(_whisperDir, "whisper-cli.exe"));
            if (!hasEngine)
            {
                onProgress?.Invoke(0.05, "正在下载语音引擎（约 6 MB）…");
                string zipTmp = Path.Combine(_whisperDir, $"whisper-bin-{Guid.NewGuid():N}.zip.tmp");
                try
                {
                    await DownloadFileAsync(EngineZipUrl, zipTmp, (p, _) =>
                        onProgress?.Invoke(0.05 + p * 0.25, $"下载语音引擎 {(int)(p * 100)}%"), ct);

                    onProgress?.Invoke(0.32, "正在解压语音引擎…");
                    ExtractBinariesSafely(zipTmp, _whisperDir);
                }
                finally
                {
                    try { File.Delete(zipTmp); } catch { }
                }

                if (!File.Exists(Path.Combine(_whisperDir, "whisper-server.exe")) &&
                    !File.Exists(Path.Combine(_whisperDir, "whisper-cli.exe")))
                {
                    return (false, "语音引擎解压后未找到可执行文件，请重试");
                }
            }

            // 2. Download & SHA-256 verify GGML model if missing
            string modelPath = Path.Combine(_whisperDir, modelFile);
            bool modelAlreadyValid = File.Exists(modelPath) && await VerifySha256Async(modelPath, expectedSha, ct);
            if (!modelAlreadyValid)
            {
                string tmpModel = modelPath + ".tmp";
                Exception? lastErr = null;
                bool downloaded = false;

                foreach (string url in BuildModelUrls(modelFile))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        string sourceLabel = url.Contains("hf-mirror", StringComparison.OrdinalIgnoreCase) ? "国内镜像" : "官方源";
                        onProgress?.Invoke(0.35, $"从{sourceLabel}下载语音模型（{sizeLabel}）…");
                        await DownloadFileAsync(url, tmpModel, (p, mbText) =>
                            onProgress?.Invoke(0.35 + p * 0.58, $"下载模型 {mbText} ({(int)(p * 100)}%)"), ct);

                        onProgress?.Invoke(0.95, "正在校验文件完整性…");
                        if (!await VerifySha256Async(tmpModel, expectedSha, ct))
                        {
                            try { File.Delete(tmpModel); } catch { }
                            lastErr = new InvalidOperationException("模型文件 SHA-256 校验未通过");
                            continue;
                        }

                        File.Move(tmpModel, modelPath, overwrite: true);
                        downloaded = true;
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        try { File.Delete(tmpModel); } catch { }
                        throw;
                    }
                    catch (Exception ex)
                    {
                        try { File.Delete(tmpModel); } catch { }
                        lastErr = ex;
                    }
                }

                if (!downloaded)
                    return (false, $"语音模型下载失败，请检查网络或代理后重试（{lastErr?.Message ?? "连接失败"}）");
            }

            onProgress?.Invoke(1.0, "本地离线语音已就绪");
            return (true, "本地离线语音已安装完成");
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消下载");
        }
        catch (Exception ex)
        {
            return (false, $"下载失败：{ex.Message}");
        }
    }

    public async Task<VoiceRecognitionResult> TranscribeWavAsync(
        byte[] wavBytes,
        string? tier,
        string? language,
        CancellationToken ct)
    {
        var (modelFile, _, _) = ResolveModelSpec(tier);
        string modelPath = Path.Combine(_whisperDir, modelFile);
        if (!File.Exists(modelPath))
            return new VoiceRecognitionResult(false, "", "whisper", "尚未下载本地语音模型，请先在设置中下载");

        string serverExe = Path.Combine(_whisperDir, "whisper-server.exe");
        if (File.Exists(serverExe))
            return await TranscribeViaServerAsync(wavBytes, modelFile, language, ct);

        string cliExe = Path.Combine(_whisperDir, "whisper-cli.exe");
        if (File.Exists(cliExe))
            return await TranscribeViaCliAsync(cliExe, modelFile, wavBytes, language, ct);

        return new VoiceRecognitionResult(false, "", "whisper", "尚未安装本地语音引擎，请先在设置中下载");
    }

    private async Task<VoiceRecognitionResult> TranscribeViaServerAsync(
        byte[] wavBytes,
        string modelFile,
        string? language,
        CancellationToken ct)
    {
        try
        {
            string baseUrl = await EnsureServerRunningAsync(modelFile, ct);
            _lastUsedUtc = DateTime.UtcNow;

            using var form = new MultipartFormDataContent();
            var audioContent = new ByteArrayContent(wavBytes);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(audioContent, "file", "speech.wav");
            form.Add(new StringContent("json"), "response_format");
            string langCode = NormalizeWhisperLanguage(language);
            if (!string.IsNullOrEmpty(langCode))
                form.Add(new StringContent(langCode), "language");

            using var resp = await LocalClient.PostAsync(baseUrl + "/inference", form, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            _lastUsedUtc = DateTime.UtcNow;

            if (!resp.IsSuccessStatusCode)
                return new VoiceRecognitionResult(false, "", "whisper", $"本地识别失败（{(int)resp.StatusCode}）");

            string text = ParseWhisperJsonText(body);
            if (string.IsNullOrWhiteSpace(text))
                return new VoiceRecognitionResult(false, "", "whisper", "没听清，请再说一次");

            return new VoiceRecognitionResult(true, text, "whisper");
        }
        catch (OperationCanceledException)
        {
            return new VoiceRecognitionResult(false, "", "cancelled", "已停止语音输入");
        }
        catch (Exception ex)
        {
            StopServer();
            return new VoiceRecognitionResult(false, "", "whisper", $"本地语音启动失败：{ex.Message}");
        }
    }

    private async Task<string> EnsureServerRunningAsync(string modelFile, CancellationToken ct)
    {
        await _serverLock.WaitAsync(ct);
        try
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WhisperLocalService));
            if (_serverProc != null && !_serverProc.HasExited &&
                !string.IsNullOrEmpty(_serverUrl) &&
                string.Equals(_loadedModelFile, modelFile, StringComparison.OrdinalIgnoreCase))
            {
                return _serverUrl;
            }

            StopServerLocked();

            int port = GetFreeLoopbackPort();
            string secretPath = "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            string url = $"http://127.0.0.1:{port}{secretPath}";

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(_whisperDir, "whisper-server.exe"),
                WorkingDirectory = _whisperDir, // Relative model path avoids non-ASCII Windows username issues
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(port.ToString());
            psi.ArgumentList.Add("--request-path");
            psi.ArgumentList.Add(secretPath);
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(modelFile);

            var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 whisper-server.exe");
            _ = DrainStreamAsync(proc.StandardOutput);
            _ = DrainStreamAsync(proc.StandardError);
            _serverProc = proc;
            _loadedModelFile = modelFile;
            _lastUsedUtc = DateTime.UtcNow;

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(25));

            while (!waitCts.IsCancellationRequested)
            {
                if (proc.HasExited)
                    throw new InvalidOperationException($"语音引擎意外退出（代码 {proc.ExitCode}）");

                try
                {
                    using var health = await LocalClient.GetAsync(url + "/health", waitCts.Token);
                    if (health.IsSuccessStatusCode)
                    {
                        _serverUrl = url;
                        return url;
                    }
                }
                catch { }
                await Task.Delay(80, waitCts.Token);
            }

            StopServerLocked();
            throw new TimeoutException("本地语音引擎启动超时");
        }
        finally
        {
            _serverLock.Release();
        }
    }

    private async Task<VoiceRecognitionResult> TranscribeViaCliAsync(
        string cliExe,
        string modelFile,
        byte[] wavBytes,
        string? language,
        CancellationToken ct)
    {
        string tmpWav = Path.Combine(Path.GetTempPath(), $"island_voice_{Guid.NewGuid():N}.wav");
        Process? proc = null;
        try
        {
            await File.WriteAllBytesAsync(tmpWav, wavBytes, ct);
            var psi = new ProcessStartInfo
            {
                FileName = cliExe,
                WorkingDirectory = _whisperDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false)
            };
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(modelFile);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(tmpWav);
            psi.ArgumentList.Add("-nt");
            psi.ArgumentList.Add("-np");
            string langCode = NormalizeWhisperLanguage(language);
            if (!string.IsNullOrEmpty(langCode))
            {
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add(langCode);
            }

            proc = Process.Start(psi);
            if (proc == null) return new VoiceRecognitionResult(false, "", "whisper", "无法启动本地语音识别");
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(outTask, errTask);
            await proc.WaitForExitAsync(ct);

            string text = CleanTranscript(outTask.Result);
            if (string.IsNullOrWhiteSpace(text))
                return new VoiceRecognitionResult(false, "", "whisper", "没听清，请再说一次");

            return new VoiceRecognitionResult(true, text, "whisper");
        }
        catch (OperationCanceledException)
        {
            return new VoiceRecognitionResult(false, "", "cancelled", "已停止语音输入");
        }
        catch (Exception ex)
        {
            return new VoiceRecognitionResult(false, "", "whisper", $"本地语音识别失败：{ex.Message}");
        }
        finally
        {
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
            try { File.Delete(tmpWav); } catch { }
        }
    }

    public static string ParseWhisperJsonText(string json)
    {
        string trimmed = (json ?? "").Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    return CleanTranscript(t.GetString() ?? "");
            }
            catch { }
        }
        return CleanTranscript(trimmed);
    }

    private static string CleanTranscript(string raw)
    {
        string s = (raw ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        // Filter Whisper silence/music hallucination markers
        if (s is "[BLANK_AUDIO]" or "(blank audio)" or "[音乐]" or "[Music]" or "Thank you." or "谢谢观看" or "字幕由")
            return "";
        return s;
    }

    private static string NormalizeWhisperLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
            return "auto";
        string iso = language.Split('-', '_')[0].ToLowerInvariant();
        return iso.Length is 2 or 3 ? iso : "auto";
    }

    private static async Task DownloadFileAsync(string url, string destPath, Action<double, string>? onProgress, CancellationToken ct)
    {
        using var resp = await DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long totalBytes = resp.Content.Headers.ContentLength ?? -1;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        byte[] buffer = new byte[65536];
        long readTotal = 0;
        long lastReportMs = 0;
        while (true)
        {
            int n = await src.ReadAsync(buffer, ct);
            if (n <= 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            readTotal += n;

            long now = Environment.TickCount64;
            if (now - lastReportMs >= 160)
            {
                lastReportMs = now;
                double pct = totalBytes > 0 ? Math.Clamp((double)readTotal / totalBytes, 0, 1) : 0.5;
                string mbText = totalBytes > 0
                    ? $"{readTotal / 1048576.0:F1}/{totalBytes / 1048576.0:F0} MB"
                    : $"{readTotal / 1048576.0:F1} MB";
                onProgress?.Invoke(pct, mbText);
            }
        }
        await dst.FlushAsync(ct);
    }

    public static async Task<bool> VerifySha256Async(string filePath, string expectedHex, CancellationToken ct = default)
    {
        if (!File.Exists(filePath)) return false;
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        string actual = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actual, expectedHex.Trim().ToLowerInvariant(), StringComparison.Ordinal);
    }

    private static void ExtractBinariesSafely(string zipPath, string destDir)
    {
        string fullDest = Path.GetFullPath(destDir);
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (ext is not (".exe" or ".dll")) continue;

            // Flatten into _whisperDir (whisper-bin-x64.zip puts binaries under Release/ or root)
            string safeName = Path.GetFileName(entry.Name);
            string targetPath = Path.GetFullPath(Path.Combine(fullDest, safeName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase)) continue;
            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static async Task DrainStreamAsync(StreamReader reader)
    {
        try
        {
            char[] buf = new char[512];
            while (await reader.ReadAsync(buf, 0, buf.Length) > 0) { }
        }
        catch { }
    }

    private void CheckIdleShutdown()
    {
        if (_disposed || _serverProc == null) return;
        if ((DateTime.UtcNow - _lastUsedUtc) < IdleShutdownTimeout) return;
        StopServer();
    }

    public void StopServer()
    {
        if (!_serverLock.Wait(200)) return;
        try { StopServerLocked(); }
        finally { _serverLock.Release(); }
    }

    private void StopServerLocked()
    {
        _serverUrl = null;
        _loadedModelFile = null;
        if (_serverProc != null)
        {
            try { _serverProc.StandardInput.Close(); } catch { }
            try { if (!_serverProc.HasExited) _serverProc.Kill(entireProcessTree: true); } catch { }
            try { _serverProc.Dispose(); } catch { }
            _serverProc = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleTimer.Dispose();
        StopServerLocked();
        _serverLock.Dispose();
    }
}
