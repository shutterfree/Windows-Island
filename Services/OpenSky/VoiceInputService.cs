using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using Windows.Globalization;
using Windows.Media.SpeechRecognition;

namespace Island.Services.OpenSky;

public enum VoiceSttMode
{
    Auto = 0,          // Prefer local whisper.cpp offline engine -> custom STT API -> prompt to install whisper
    ApiEndpoint = 1,   // Always use OpenAI-compatible /audio/transcriptions
    WindowsNative = 2, // Explicit fallback: Windows SpeechRecognizer
    LocalWhisper = 3   // Always use local managed whisper.cpp offline engine
}

public sealed record VoiceRecognitionResult(
    bool Success,
    string Transcript,
    string EngineUsed,
    string? ErrorMessage = null);

/// <summary>
/// Port of Opensky's adaptive noise floor Room model (app/speech.js).
/// Tracks the quietest 5th percentile across a 3-second sliding window of 20ms PCM16 blocks so steady
/// fan/headset noise never prevents end-of-speech detection, while capping sharp single-keystroke peaks.
/// </summary>
public sealed class AdaptiveNoiseRoom
{
    public const double BaseAudiblePower = 380.0 * 380.0;
    private const double ClearSpeechCeiling = 4096.0 * 4096.0;
    private const int WindowSize = 150; // 3 seconds at 20ms/block

    private readonly List<double> _levels = new(WindowSize + 1);
    public double FloorPower { get; private set; }
    public double ThresholdPower { get; private set; } = BaseAudiblePower;

    public static double ComputePower(ReadOnlySpan<byte> pcm16, double sampleCeiling = double.PositiveInfinity)
    {
        int samples = pcm16.Length / 2;
        if (samples <= 0) return 0;
        double sum = 0;
        for (int i = 0; i + 1 < pcm16.Length; i += 2)
        {
            short s = (short)(pcm16[i] | (pcm16[i + 1] << 8));
            double sq = (double)s * s;
            sum += sq > sampleCeiling ? sampleCeiling : sq;
        }
        return sum / samples;
    }

    public bool IsLoud(ReadOnlySpan<byte> pcm16, bool limitPeaks)
    {
        double level = ComputePower(pcm16);
        _levels.Add(level);
        if (_levels.Count > WindowSize)
        {
            _levels.RemoveAt(0);
            var sorted = _levels.OrderBy(x => x).ToArray();
            FloorPower = sorted[Math.Min(7, sorted.Length - 1)];
            ThresholdPower = Math.Max(
                BaseAudiblePower,
                Math.Min(
                    FloorPower * 9.0,
                    Math.Max(ClearSpeechCeiling, FloorPower * 2.89)));
        }

        double effective = limitPeaks ? ComputePower(pcm16, ThresholdPower * 16.0) : level;
        return effective > ThresholdPower;
    }

    public double ComputeNormalizedLevel(ReadOnlySpan<byte> pcm16)
    {
        double p = ComputePower(pcm16);
        double rms = Math.Sqrt(Math.Max(0, p));
        // Map typical voice RMS (200..6500) onto smooth 0..1 visual meter
        return Math.Clamp((rms - 120.0) / 4800.0, 0.0, 1.0);
    }
}

/// <summary>
/// On-demand microphone capture + Opensky adaptive VAD + dual STT service:
/// - Reuses OpenAI-compatible /audio/transcriptions (cloud or local Whisper/Ollama HTTP server)
/// - Seamless built-in Windows SpeechRecognizer offline fallback (0 MB extra bundle)
/// Microphone stays strictly OFF unless user actively triggers listening.
/// </summary>
public sealed class VoiceInputService : IDisposable
{
    private const int SampleRate = 16000;
    private const int BlockMs = 20;
    private const int PrefixBlocks = 14;         // Keep 280ms pre-speech lead so first syllable is never clipped
    private const int OnsetBlocks = 4;           // 80ms sustained speech to open utterance
    private const int SilenceEndBlocks = 36;     // 720ms silence ends utterance naturally
    private const int MaxTotalBlocks = 900;      // 18s hard safety cap
    private const int MinSpeechBlocks = 6;       // Ignore <120ms accidental bumps

    private static readonly HttpClient SttHttpClient = CreateSttHttpClient();

    private readonly object _stateLock = new();
    private CancellationTokenSource? _listenCts;
    private bool _isListening;
    private bool _disposed;

    public WhisperLocalService LocalWhisper { get; } = new();

    public bool IsListening
    {
        get { lock (_stateLock) return _isListening; }
    }

    public event Action<bool>? ListeningChanged;
    public event Action<double>? AudioLevelChanged;
    public event Action<string>? PartialTranscriptChanged;

    private static HttpClient CreateSttHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(12),
            AutomaticDecompression = DecompressionMethods.All
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsIsland/5.0");
        return client;
    }

    public void StopListening()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _listenCts;
        }
        try { cts?.Cancel(); } catch { }
    }

    public async Task<VoiceRecognitionResult> CaptureAndTranscribeAsync(
        VoiceSttMode mode,
        string? customSttBaseUrl,
        string? sttModel,
        string? aiBaseUrl,
        string? apiKey,
        string? language,
        CancellationToken externalCt = default,
        string? whisperModelTier = "base")
    {
        CancellationTokenSource cts;
        lock (_stateLock)
        {
            if (_disposed) return new VoiceRecognitionResult(false, "", "none", "语音服务已关闭");
            if (_isListening)
            {
                try { _listenCts?.Cancel(); } catch { }
                return new VoiceRecognitionResult(false, "", "none", "已停止语音输入");
            }
            _isListening = true;
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _listenCts = cts;
        }

        ListeningChanged?.Invoke(true);
        try
        {
            bool localWhisperReady = LocalWhisper.IsReady(whisperModelTier);
            string? resolvedEndpoint = ResolveTranscriptionEndpoint(mode, customSttBaseUrl, aiBaseUrl, apiKey);

            // 1. Prefer local offline whisper.cpp (Opensky architecture: zero cloud dependency, zero WinRT privacy popups)
            if (mode == VoiceSttMode.LocalWhisper || (mode == VoiceSttMode.Auto && localWhisperReady))
            {
                if (!localWhisperReady)
                {
                    var st = LocalWhisper.GetStatus(whisperModelTier);
                    return new VoiceRecognitionResult(false, "", "whisper_missing",
                        $"离线语音未下载（约 {(st.Tier == "small" ? "188 MB" : "65 MB")}），请在「设置 → AI」一键安装");
                }

                var (pcm, hadSpeech, micErr) = await RecordUtteranceWithVadAsync(cts.Token);
                if (!string.IsNullOrEmpty(micErr))
                    return new VoiceRecognitionResult(false, "", "mic", micErr);
                if (!hadSpeech || pcm == null || pcm.Length < 1600)
                    return new VoiceRecognitionResult(false, "", "vad", "没听清，请再说一次");

                PartialTranscriptChanged?.Invoke("正在本地识别…");
                byte[] wavBytes = BuildPcm16Wav(pcm, SampleRate);
                return await LocalWhisper.TranscribeWavAsync(wavBytes, whisperModelTier, language, externalCt);
            }

            // 2. Explicit or configured remote/local HTTP Whisper API
            bool tryApi = mode == VoiceSttMode.ApiEndpoint || (mode == VoiceSttMode.Auto && !string.IsNullOrEmpty(resolvedEndpoint));
            if (tryApi && !string.IsNullOrEmpty(resolvedEndpoint))
            {
                var (pcm, hadSpeech, micErr) = await RecordUtteranceWithVadAsync(cts.Token);
                if (!string.IsNullOrEmpty(micErr))
                    return new VoiceRecognitionResult(false, "", "mic", micErr);
                if (!hadSpeech || pcm == null || pcm.Length < 1600)
                    return new VoiceRecognitionResult(false, "", "vad", "没听清，请再说一次");

                PartialTranscriptChanged?.Invoke("正在转写…");
                byte[] wavBytes = BuildPcm16Wav(pcm, SampleRate);
                var apiRes = await TranscribeViaApiAsync(
                    resolvedEndpoint,
                    apiKey,
                    string.IsNullOrWhiteSpace(sttModel) ? "whisper-1" : sttModel.Trim(),
                    language,
                    wavBytes,
                    externalCt);

                if (apiRes.Success || mode == VoiceSttMode.ApiEndpoint)
                    return apiRes;

                if (apiRes.ErrorMessage != null &&
                    (apiRes.ErrorMessage.Contains("404") || apiRes.ErrorMessage.Contains("405") || apiRes.ErrorMessage.Contains("501")))
                {
                    return new VoiceRecognitionResult(false, "", "whisper_missing",
                        "当前接口不支持语音转写，请在「设置 → AI」一键下载本地离线语音包");
                }

                return apiRes;
            }

            if (mode == VoiceSttMode.ApiEndpoint)
                return new VoiceRecognitionResult(false, "", "api", "请先在设置中填写语音接口地址");

            if (mode == VoiceSttMode.WindowsNative)
                return await RecognizeViaWindowsNativeAsync(language, cts.Token);

            // Auto mode with neither local Whisper nor STT API configured: guide cleanly instead of triggering WinRT privacy errors
            return new VoiceRecognitionResult(false, "", "whisper_missing",
                "本地离线语音尚未下载（约 65 MB），请打开「设置 → AI」一键安装");
        }
        catch (OperationCanceledException)
        {
            return new VoiceRecognitionResult(false, "", "cancelled", "已停止语音输入");
        }
        finally
        {
            lock (_stateLock)
            {
                _isListening = false;
                if (ReferenceEquals(_listenCts, cts))
                    _listenCts = null;
            }
            cts.Dispose();
            AudioLevelChanged?.Invoke(0);
            ListeningChanged?.Invoke(false);
        }
    }

    public static string? ResolveTranscriptionEndpoint(
        VoiceSttMode mode,
        string? customSttBaseUrl,
        string? aiBaseUrl,
        string? apiKey)
    {
        if (mode == VoiceSttMode.WindowsNative) return null;

        string candidate = !string.IsNullOrWhiteSpace(customSttBaseUrl)
            ? customSttBaseUrl.Trim()
            : (aiBaseUrl ?? "").Trim();

        if (string.IsNullOrEmpty(candidate)) return null;

        // In Auto mode, skip known text-only gateways (DeepSeek/Zhipu) unless user explicitly set customSttBaseUrl
        if (mode == VoiceSttMode.Auto && string.IsNullOrWhiteSpace(customSttBaseUrl))
        {
            bool isLocal = candidate.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                           candidate.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
            if (!isLocal && string.IsNullOrWhiteSpace(apiKey))
                return null;
            if (candidate.Contains("api.deepseek.com", StringComparison.OrdinalIgnoreCase))
                return null;
        }

        string trimmed = candidate.TrimEnd('/');
        if (trimmed.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/chat/completions".Length];
        return trimmed + "/audio/transcriptions";
    }

    private async Task<(byte[]? Pcm, bool HadSpeech, string? Error)> RecordUtteranceWithVadAsync(CancellationToken ct)
    {
        if (WaveInEvent.DeviceCount <= 0)
            return (null, false, "未检测到可用麦克风设备");

        var tcs = new TaskCompletionSource<(byte[]?, bool, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var room = new AdaptiveNoiseRoom();
        var prefixQueue = new Queue<byte[]>(PrefixBlocks + 2);
        using var pcmStream = new MemoryStream(SampleRate * 2 * 6);

        bool speechActive = false;
        int loudStreak = 0;
        int quietStreak = 0;
        int speechBlocks = 0;
        int totalBlocks = 0;
        int finished = 0;

        WaveInEvent? waveIn = null;
        void FinishCapture(bool hadSpeech, string? err = null)
        {
            if (Interlocked.Exchange(ref finished, 1) != 0) return;
            try { waveIn?.StopRecording(); } catch { }
            byte[]? bytes = hadSpeech && pcmStream.Length > 0 ? pcmStream.ToArray() : null;
            tcs.TrySetResult((bytes, hadSpeech, err));
        }

        try
        {
            waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = BlockMs
            };

            waveIn.DataAvailable += (_, e) =>
            {
                if (finished != 0 || e.BytesRecorded <= 0) return;
                var span = new ReadOnlySpan<byte>(e.Buffer, 0, e.BytesRecorded);
                double normLevel = room.ComputeNormalizedLevel(span);
                AudioLevelChanged?.Invoke(normLevel);

                bool loud = room.IsLoud(span, limitPeaks: !speechActive);
                byte[] copy = new byte[e.BytesRecorded];
                Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
                totalBlocks++;

                if (!speechActive)
                {
                    prefixQueue.Enqueue(copy);
                    while (prefixQueue.Count > PrefixBlocks) prefixQueue.Dequeue();

                    loudStreak = loud ? loudStreak + 1 : 0;
                    if (loudStreak >= OnsetBlocks)
                    {
                        speechActive = true;
                        speechBlocks = loudStreak;
                        quietStreak = 0;
                        while (prefixQueue.Count > 0)
                        {
                            byte[] pre = prefixQueue.Dequeue();
                            pcmStream.Write(pre, 0, pre.Length);
                        }
                    }
                    else if (totalBlocks >= 350) // 7s wait with no speech onset
                    {
                        FinishCapture(false);
                    }
                }
                else
                {
                    pcmStream.Write(copy, 0, copy.Length);
                    if (loud)
                    {
                        speechBlocks++;
                        quietStreak = 0;
                    }
                    else
                    {
                        quietStreak++;
                    }

                    if (quietStreak >= SilenceEndBlocks || totalBlocks >= MaxTotalBlocks)
                        FinishCapture(speechBlocks >= MinSpeechBlocks);
                }
            };

            waveIn.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) FinishCapture(false, $"麦克风录音失败：{e.Exception.Message}");
                else FinishCapture(speechActive && speechBlocks >= MinSpeechBlocks);
            };

            using var reg = ct.Register(() => FinishCapture(speechActive && speechBlocks >= MinSpeechBlocks));
            waveIn.StartRecording();
            return await tcs.Task;
        }
        catch (Exception ex)
        {
            return (null, false, $"无法打开麦克风：{ex.Message}");
        }
        finally
        {
            if (waveIn != null)
            {
                try { waveIn.StopRecording(); } catch { }
                waveIn.Dispose();
            }
        }
    }

    private static async Task<VoiceRecognitionResult> TranscribeViaApiAsync(
        string endpoint,
        string? apiKey,
        string model,
        string? language,
        byte[] wavBytes,
        CancellationToken ct)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            var audioContent = new ByteArrayContent(wavBytes);
            audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(audioContent, "file", "speech.wav");
            form.Add(new StringContent(model), "model");
            if (!string.IsNullOrWhiteSpace(language) && !string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
            {
                string iso = language.Split('-', '_')[0].ToLowerInvariant();
                if (iso.Length is 2 or 3)
                    form.Add(new StringContent(iso), "language");
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var resp = await SttHttpClient.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                string snippet = body.Length > 140 ? body[..140] + "…" : body;
                return new VoiceRecognitionResult(false, "", "api", $"语音转写返回 {(int)resp.StatusCode}：{snippet}");
            }

            string text = "";
            string trimmed = body.Trim();
            if (trimmed.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
                    text = (txtEl.GetString() ?? "").Trim();
            }
            else
            {
                text = trimmed;
            }

            if (string.IsNullOrWhiteSpace(text))
                return new VoiceRecognitionResult(false, "", "api", "未识别出有效语音文字");

            return new VoiceRecognitionResult(true, text, "api");
        }
        catch (OperationCanceledException)
        {
            return new VoiceRecognitionResult(false, "", "api", "已取消语音转写");
        }
        catch (Exception ex)
        {
            return new VoiceRecognitionResult(false, "", "api", $"语音转写请求失败：{ex.Message}");
        }
    }

    private async Task<VoiceRecognitionResult> RecognizeViaWindowsNativeAsync(string? language, CancellationToken ct)
    {
        SpeechRecognizer? recognizer = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(language) && !string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
            {
                try { recognizer = new SpeechRecognizer(new Language(language)); }
                catch { recognizer = new SpeechRecognizer(); }
            }
            else
            {
                recognizer = new SpeechRecognizer();
            }

            recognizer.Timeouts.InitialSilenceTimeout = TimeSpan.FromSeconds(5.5);
            recognizer.Timeouts.EndSilenceTimeout = TimeSpan.FromMilliseconds(900);
            recognizer.Timeouts.BabbleTimeout = TimeSpan.FromSeconds(14);

            recognizer.HypothesisGenerated += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Hypothesis?.Text))
                    PartialTranscriptChanged?.Invoke(args.Hypothesis.Text.Trim());
            };

            var compile = await recognizer.CompileConstraintsAsync().AsTask(ct);
            if (compile.Status != SpeechRecognitionResultStatus.Success)
                return new VoiceRecognitionResult(false, "", "windows", $"Windows 语音引擎初始化失败：{compile.Status}");

            // Subtle pulse while Windows native recognizer is listening
            AudioLevelChanged?.Invoke(0.45);
            var recTask = recognizer.RecognizeAsync().AsTask(ct);
            var result = await recTask;

            string text = (result?.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(text))
                return new VoiceRecognitionResult(false, "", "windows", "未听到清晰指令，请再试一次");

            return new VoiceRecognitionResult(true, text, "windows");
        }
        catch (OperationCanceledException)
        {
            try { if (recognizer != null) await recognizer.StopRecognitionAsync(); } catch { }
            return new VoiceRecognitionResult(false, "", "windows", "已停止聆听");
        }
        catch (Exception ex)
        {
            if ((uint)ex.HResult == 0x80045509)
            {
                return new VoiceRecognitionResult(
                    false, "", "windows",
                    "系统在线语音未开启，推荐在「设置 → AI」改用本地离线语音");
            }
            return new VoiceRecognitionResult(false, "", "windows", "系统语音当前不可用，推荐改用本地离线语音");
        }
        finally
        {
            recognizer?.Dispose();
        }
    }

    public static byte[] BuildPcm16Wav(byte[] pcmBytes, int sampleRate = SampleRate)
    {
        using var ms = new MemoryStream(44 + pcmBytes.Length);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write("RIFF"u8);
        bw.Write(36 + pcmBytes.Length);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(pcmBytes.Length);
        bw.Write(pcmBytes);
        bw.Flush();
        return ms.ToArray();
    }

    public void Dispose()
    {
        _disposed = true;
        StopListening();
        LocalWhisper.Dispose();
    }
}
