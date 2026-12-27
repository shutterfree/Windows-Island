using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Island.Services.OpenSky;

namespace Island.Services;

public enum ToolRiskLevel
{
    Safe,        // Auto-executed read-only queries
    Interactive, // External MCP tools: prompt Allow Once / Allow This Tool For Session / Deny
    HighRisk     // High-risk actions: always prompt Allow Once / Deny
}

public sealed record ToolDefinition(
    string Name,
    string Description,
    string ParametersSchemaJson,
    ToolRiskLevel Risk,
    string SourceLabel);

public sealed record ToolExecutionResult(
    string TextOutput,
    byte[]? AttachedJpegBytes = null,
    bool IsError = false);

public enum ToolApprovalDecision
{
    AllowOnce,
    AllowTaskSession,
    Deny
}

public sealed record ToolApprovalRequest(
    string ToolName,
    string FriendlyAction,
    string ArgumentsJson,
    ToolRiskLevel Risk,
    string SourceLabel);

public sealed class AiChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "user";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("hasImage")]
    public bool HasImage { get; set; }

    [JsonPropertyName("toolSteps")]
    public List<string>? ToolSteps { get; set; }

    public AiChatMessage() { }

    public AiChatMessage(string role, string text, bool hasImage = false, List<string>? toolSteps = null)
    {
        Role = role;
        Text = text;
        HasImage = hasImage;
        ToolSteps = toolSteps;
    }
}

public sealed record AiPreset(string Name, string BaseUrl, string DefaultModel);

/// <summary>
/// Multimodal OpenAI-compatible SSE streaming client (v4.4 hardened):
/// - Idle-based stream timeout (60s per chunk) instead of 120s total timeout (supports long reasoning/tool loops)
/// - 429 / 5xx exponential backoff retry + SSE error/finish_reason handling
/// - Per-tool Interactive session allowlist (HighRisk always requires per-call approval)
/// - Preserves original user prompt on automatic text-only fallback + atomic history persistence
/// </summary>
public sealed class AiAssistantService
{
    public static readonly AiPreset[] Presets =
    {
        new("OpenAI", "https://api.openai.com/v1", "gpt-4o-mini"),
        new("Claude API", "https://api.anthropic.com", "claude-sonnet-4-5"),
        new("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash"),
        new("DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat"),
        new("通义千问 VL", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-vl-max"),
        new("智谱 GLM-4V", "https://open.bigmodel.cn/api/paas/v4", "glm-4v-flash"),
        new("本地 Ollama", "http://127.0.0.1:11434/v1", "qwen2.5vl")
    };

    private const int MaxStoredMessages = 60;
    private const int MaxContextMessages = 16;
    private const int MaxNonDesktopAgentSteps = 40;
    private const int MaxRetainedVisionFrames = 2;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(60);

    private static readonly HttpClient StreamClient = CreateStreamClient();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string _historyPath;
    private readonly object _historyLock = new();
    private readonly List<AiChatMessage> _history = new();

    public IReadOnlyList<AiChatMessage> History
    {
        get { lock (_historyLock) return _history.ToList(); }
    }

    public AiAssistantService()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget");
        _historyPath = Path.Combine(dir, "ai_history.json");
        LoadHistory();
    }

    private static HttpClient CreateStreamClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsIsland/5.0");
        return client;
    }

    public void ClearHistory()
    {
        lock (_historyLock)
            _history.Clear();
        SaveHistory();
    }

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(_historyPath)) return;
            var loaded = JsonSerializer.Deserialize<List<AiChatMessage>>(File.ReadAllText(_historyPath));
            if (loaded != null && loaded.Count > 0)
            {
                lock (_historyLock)
                {
                    _history.Clear();
                    _history.AddRange(loaded.TakeLast(MaxStoredMessages));
                }
            }
        }
        catch (Exception ex) { App.LogDiag("AiAssistant.LoadHistory", ex.Message); }
    }

    private void SaveHistory()
    {
        try
        {
            string json;
            lock (_historyLock)
                json = JsonSerializer.Serialize(_history, JsonOpts);
            Directory.CreateDirectory(Path.GetDirectoryName(_historyPath)!);
            string tmp = _historyPath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _historyPath, overwrite: true);
        }
        catch (Exception ex) { App.LogDiag("AiAssistant.SaveHistory", ex.Message); }
    }

    public sealed class AccumulatedToolCall
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
    }

    public sealed class AnthropicThinkingBlock
    {
        public bool IsRedacted { get; set; }
        public StringBuilder Thinking { get; } = new();
        public StringBuilder Signature { get; } = new();
        public string RedactedData { get; set; } = "";
    }

    public async Task<string> TranslateConfiguredAsync(IslandConfig cfg, string sourceText, CancellationToken token)
    {
        switch (cfg.AiProvider)
        {
            case AiProviderMode.ClaudeApi:
                return await TranslateViaAnthropicAsync(cfg.AnthropicBaseUrl, cfg.GetAnthropicApiKey(), cfg.AnthropicModel, sourceText, token);
            case AiProviderMode.GeminiApi:
                return await TranslateViaAiAsync("https://generativelanguage.googleapis.com/v1beta/openai", cfg.GetGeminiApiKey(), cfg.GeminiModel, sourceText, token);
            case AiProviderMode.LocalOllama:
                return await TranslateViaAiAsync(cfg.OllamaBaseUrl, "", string.IsNullOrWhiteSpace(cfg.OllamaModel) ? "qwen2.5vl" : cfg.OllamaModel, sourceText, token);
            case AiProviderMode.AntigravityCli:
                return await AntigravityCliClient.RunTurnAsync(
                    AntigravityCliClient.ApplyThinkingEffort(cfg.AntigravityModel, AiThinkingEffort.Low),
                    $"请把下面内容翻译成自然流畅的简体中文（若已是中文则译为英文），只输出译文：\n\n{sourceText}",
                    null, null, _ => { }, (_, _, _, _) => { }, token);
            case AiProviderMode.ClaudeCli:
                return await ClaudeCodeCliClient.RunTurnAsync(
                    cfg.ClaudeCliModel,
                    $"请把下面内容翻译成自然流畅的简体中文（若已是中文则译为英文），只输出译文：\n\n{sourceText}",
                    null, Array.Empty<ToolDefinition>(),
                    (_, _, _) => Task.FromResult(new ToolExecutionResult("")),
                    (n, _) => n, _ => { }, (_, _, _, _) => { }, token, AiThinkingEffort.Low);
            case AiProviderMode.ChatGptCodex:
                return await CodexAppServerClient.RunTurnAsync(
                    cfg.CodexModel,
                    $"请把下面内容翻译成自然流畅的简体中文（若已是中文则译为英文），只输出译文：\n\n{sourceText}",
                    null, Array.Empty<ToolDefinition>(),
                    (_, _, _) => Task.FromResult(new ToolExecutionResult("")),
                    (n, _) => n, _ => { }, (_, _, _, _) => { }, token, AiThinkingEffort.Low);
            default:
                if (IsAnthropicEndpoint(cfg.AiApiBaseUrl))
                    return await TranslateViaAnthropicAsync(cfg.AiApiBaseUrl, cfg.GetAiApiKey(), cfg.AiModel, sourceText, token);
                return await TranslateViaAiAsync(cfg.AiApiBaseUrl, cfg.GetAiApiKey(), cfg.AiModel, sourceText, token);
        }
    }

    public static int? ResolveAnthropicThinkingBudget(string? model, AiThinkingEffort effort)
    {
        if (effort == AiThinkingEffort.Low) return null;
        string m = (model ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(m)) return null;
        bool supportsThinking =
            m.Contains("claude-3-7", StringComparison.Ordinal) ||
            m.Contains("claude-3.7", StringComparison.Ordinal) ||
            m.Contains("claude-sonnet-4", StringComparison.Ordinal) ||
            m.Contains("claude-opus-4", StringComparison.Ordinal) ||
            m.Contains("claude-sonnet-5", StringComparison.Ordinal) ||
            m.Contains("claude-opus-5", StringComparison.Ordinal) ||
            m.Contains("claude-4", StringComparison.Ordinal) ||
            m.Contains("claude-5", StringComparison.Ordinal);
        if (!supportsThinking) return null;

        return effort switch
        {
            AiThinkingEffort.Medium => 2048,
            AiThinkingEffort.High => 6144,
            AiThinkingEffort.XHigh => 12288,
            _ => null
        };
    }

    public static string? ResolveOpenAiReasoningEffort(string? model, AiThinkingEffort effort, bool isGeminiEndpoint = false)
    {
        string m = (model ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(m)) return null;

        bool supportsReasoning =
            isGeminiEndpoint ||
            m.Contains("gemini-2.5", StringComparison.Ordinal) ||
            m.Contains("gemini-3", StringComparison.Ordinal) ||
            m.Contains("gemini-4", StringComparison.Ordinal) ||
            m.StartsWith("o1", StringComparison.Ordinal) ||
            m.StartsWith("o3", StringComparison.Ordinal) ||
            m.StartsWith("o4", StringComparison.Ordinal) ||
            m.StartsWith("gpt-5", StringComparison.Ordinal) ||
            m.Contains("reasoner", StringComparison.Ordinal) ||
            m.Contains("deepseek-r1", StringComparison.Ordinal) ||
            m.Contains("qwq", StringComparison.Ordinal) ||
            m.Contains("qwen3", StringComparison.Ordinal) ||
            m.Contains("thinking", StringComparison.Ordinal) ||
            m.Contains("grok-3-mini", StringComparison.Ordinal);

        if (!supportsReasoning) return null;

        return effort switch
        {
            AiThinkingEffort.Low => "low",
            AiThinkingEffort.Medium => "medium",
            AiThinkingEffort.High => "high",
            AiThinkingEffort.XHigh => "high",
            _ => "low"
        };
    }

    public async Task<string> RunConfiguredAgentAsync(
        IslandConfig cfg,
        string userPrompt,
        byte[]? jpegImageBytes,
        IReadOnlyList<ToolDefinition> tools,
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>> confirmToolAsync,
        Func<string, string, CancellationToken, Task<ToolExecutionResult>> executeToolAsync,
        Func<string, string, string> describeTool,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken token,
        Func<string, string, ToolRiskLevel, ToolRiskLevel>? evaluateRisk = null,
        bool computerUseMode = false,
        Action<string>? onThinking = null)
    {
        string cleanPrompt = string.IsNullOrWhiteSpace(userPrompt)
            ? "帮我看看这张截图，简洁回答要点。"
            : userPrompt.Trim();
        var effort = cfg.AiThinkingEffort;

        // 0. Local Antigravity CLI (`agy.exe` — Gemini 4 / Claude 5.5 via local login)
        if (cfg.AiProvider == AiProviderMode.AntigravityCli)
        {
            string effectiveAgyModel = cfg.GetEffectiveAntigravityModelId();
            List<AiChatMessage> historySnapshot;
            lock (_historyLock) historySnapshot = _history.TakeLast(6).ToList();
            if (computerUseMode && tools.Count > 0)
            {
                return await RunWithHistoryAsync(cleanPrompt, jpegImageBytes != null, async () =>
                    await AntigravityCliClient.RunComputerUseLoopAsync(
                        effectiveAgyModel,
                        cleanPrompt,
                        executeToolAsync,
                        describeTool,
                        onDelta,
                        onAgentStep,
                        token));
            }
            return await RunWithHistoryAsync(cleanPrompt, jpegImageBytes != null, async () =>
                await AntigravityCliClient.RunTurnAsync(
                    effectiveAgyModel,
                    cleanPrompt,
                    historySnapshot,
                    jpegImageBytes,
                    onDelta,
                    onAgentStep,
                    token,
                    onThinking));
        }

        // 1. ChatGPT Subscription via local `codex app-server --stdio`
        if (cfg.AiProvider == AiProviderMode.ChatGptCodex)
        {
            return await RunWithHistoryAsync(cleanPrompt, jpegImageBytes != null, async () =>
                await CodexAppServerClient.RunTurnAsync(
                    cfg.CodexModel,
                    cleanPrompt,
                    jpegImageBytes,
                    tools,
                    executeToolAsync,
                    describeTool,
                    onDelta,
                    onAgentStep,
                    token,
                    effort,
                    onThinking));
        }

        // 2. Claude Account via local `claude` CLI (OAuth subscription, `--tools ""` isolated)
        if (cfg.AiProvider == AiProviderMode.ClaudeCli)
        {
            return await RunWithHistoryAsync(cleanPrompt, jpegImageBytes != null, async () =>
                await ClaudeCodeCliClient.RunTurnAsync(
                    cfg.ClaudeCliModel,
                    cleanPrompt,
                    jpegImageBytes,
                    tools,
                    executeToolAsync,
                    describeTool,
                    onDelta,
                    onAgentStep,
                    token,
                    effort,
                    onThinking));
        }

        // 3. Native Anthropic Messages API (`/v1/messages`)
        if (cfg.AiProvider == AiProviderMode.ClaudeApi ||
            (cfg.AiProvider == AiProviderMode.CustomOpenAi && IsAnthropicEndpoint(cfg.AiApiBaseUrl)))
        {
            string baseUrl = cfg.AiProvider == AiProviderMode.ClaudeApi ? cfg.AnthropicBaseUrl : cfg.AiApiBaseUrl;
            string key = cfg.AiProvider == AiProviderMode.ClaudeApi ? cfg.GetAnthropicApiKey() : cfg.GetAiApiKey();
            string model = cfg.AiProvider == AiProviderMode.ClaudeApi ? cfg.AnthropicModel : cfg.AiModel;
            return await RunAnthropicAgentAsync(
                baseUrl, key, model, cleanPrompt, jpegImageBytes, tools,
                confirmToolAsync, executeToolAsync, describeTool, onDelta, onAgentStep, token, evaluateRisk,
                effort, onThinking);
        }

        // 4. Google Gemini API Key (official OpenAI-compatible endpoint)
        if (cfg.AiProvider == AiProviderMode.GeminiApi)
        {
            return await RunAgentAsync(
                "https://generativelanguage.googleapis.com/v1beta/openai",
                cfg.GetGeminiApiKey(),
                string.IsNullOrWhiteSpace(cfg.GeminiModel) ? "gemini-2.5-flash" : cfg.GeminiModel,
                cleanPrompt, jpegImageBytes, tools,
                confirmToolAsync, executeToolAsync, describeTool, onDelta, onAgentStep, token, evaluateRisk,
                visionOverride: true, thinkingEffort: effort, isGeminiEndpoint: true, onThinking: onThinking);
        }

        // 5. Local Ollama
        if (cfg.AiProvider == AiProviderMode.LocalOllama)
        {
            string ollamaModel = string.IsNullOrWhiteSpace(cfg.OllamaModel) ? "qwen2.5vl" : cfg.OllamaModel;
            return await RunAgentAsync(
                string.IsNullOrWhiteSpace(cfg.OllamaBaseUrl) ? "http://127.0.0.1:11434/v1" : cfg.OllamaBaseUrl,
                "",
                ollamaModel,
                cleanPrompt, jpegImageBytes, tools,
                confirmToolAsync, executeToolAsync, describeTool, onDelta, onAgentStep, token, evaluateRisk,
                visionOverride: null, thinkingEffort: effort, isGeminiEndpoint: false, onThinking: onThinking);
        }

        // 6. Custom OpenAI-compatible gateway (e.g. DeepSeek / Qwen / OpenAI / relay)
        return await RunAgentAsync(
            cfg.AiApiBaseUrl,
            cfg.GetAiApiKey(),
            cfg.AiModel,
            cleanPrompt, jpegImageBytes, tools,
            confirmToolAsync, executeToolAsync, describeTool, onDelta, onAgentStep, token, evaluateRisk,
            visionOverride: cfg.CustomModelSupportsVision, thinkingEffort: effort, isGeminiEndpoint: false, onThinking: onThinking);
    }

    private async Task<string> RunWithHistoryAsync(string cleanPrompt, bool hasImage, Func<Task<string>> action)
    {
        var userEntry = new AiChatMessage("user", cleanPrompt, hasImage);
        lock (_historyLock) _history.Add(userEntry);
        TrimAndSaveHistory();

        try
        {
            string answer = (await action() ?? "").Trim();
            if (answer.Length > 0)
            {
                lock (_historyLock) _history.Add(new AiChatMessage("assistant", answer));
                TrimAndSaveHistory();
            }
            return answer;
        }
        catch
        {
            lock (_historyLock)
            {
                if (_history.Count > 0 && ReferenceEquals(_history[^1], userEntry))
                    _history.RemoveAt(_history.Count - 1);
            }
            SaveHistory();
            throw;
        }
    }

    public static bool IsAnthropicEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return false;
        return baseUrl.Contains("api.anthropic.com", StringComparison.OrdinalIgnoreCase) ||
               baseUrl.TrimEnd('/').EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildAnthropicMessagesEndpoint(string? baseUrl)
    {
        string trimmed = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.anthropic.com" : baseUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase)) return trimmed;
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return trimmed + "/messages";
        return trimmed + "/v1/messages";
    }

    public static async Task<IReadOnlyList<string>> FetchOllamaModelsAsync(string? ollamaBaseUrl, CancellationToken ct = default)
    {
        try
        {
            string baseStr = string.IsNullOrWhiteSpace(ollamaBaseUrl) ? "http://127.0.0.1:11434" : ollamaBaseUrl.Trim().TrimEnd('/');
            if (baseStr.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                baseStr = baseStr[..^3];
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2.5));
            using var resp = await StreamClient.GetAsync(baseStr + "/api/tags", timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return Array.Empty<string>();

            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            using var doc = JsonDocument.Parse(body);
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                    {
                        string name = nEl.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(name)) list.Add(name);
                    }
                }
            }
            return list;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    // Minimal valid 1x1 white JPEG (125 bytes) for live model vision capability probing
    private static readonly string TinyProbeJpegBase64 =
        "/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////wgALCAABAAEBAREA/8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxA=";

    public static async Task<(bool Supported, string Message)> ProbeModelVisionAsync(
        string baseUrl, string apiKey, string model, CancellationToken ct = default)
    {
        string trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed)) return (false, "请先填写接口地址");

        if (IsAnthropicEndpoint(trimmed))
            return (true, "Claude 原生支持看屏");

        string endpoint = trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/chat/completions";

        var payload = new
        {
            model = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim(),
            max_tokens = 4,
            stream = false,
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = "ok" },
                        new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + TinyProbeJpegBase64 } }
                    }
                }
            }
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            using var resp = await StreamClient.SendAsync(req, timeoutCts.Token);
            if (resp.IsSuccessStatusCode)
                return (true, "检测通过：支持看屏");

            string err = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            if ((int)resp.StatusCode == 400 &&
                (err.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                 err.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                 err.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
                 err.Contains("unknown variant", StringComparison.OrdinalIgnoreCase) ||
                 err.Contains("expected a string", StringComparison.OrdinalIgnoreCase)))
            {
                return (false, "纯文本模型（仅支持快捷工具与文字问答）");
            }
            return (IsModelVisionCapable(model, null), $"探测返回 {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (IsModelVisionCapable(model, null), $"探测失败：{ex.Message}");
        }
    }

    private async Task<string> TranslateViaAnthropicAsync(
        string baseUrl, string apiKey, string model, string sourceText, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return "请先在「设置 → AI」连接模型后再翻译";

        string endpoint = BuildAnthropicMessagesEndpoint(baseUrl);
        var payload = new
        {
            model = string.IsNullOrWhiteSpace(model) ? "claude-sonnet-4-5" : model.Trim(),
            max_tokens = 1024,
            system = "你是简洁准确的桌面翻译助手。将用户输入翻译为自然流畅的简体中文（若输入已是中文则译为英文），只输出译文。",
            messages = new object[] { new { role = "user", content = sourceText } }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", apiKey.Trim());
        req.Headers.Add("anthropic-version", "2023-06-01");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        using var resp = await StreamClient.SendAsync(req, timeoutCts.Token);
        string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
        if (!resp.IsSuccessStatusCode)
            return $"翻译失败（{(int)resp.StatusCode}）";

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("content", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var b in arr.EnumerateArray())
            {
                if (b.TryGetProperty("type", out var t) && t.GetString() == "text" &&
                    b.TryGetProperty("text", out var txt))
                    sb.Append(txt.GetString());
            }
            if (sb.Length > 0) return sb.ToString().Trim();
        }
        return "翻译结果为空";
    }

    public async Task<string> RunAnthropicAgentAsync(
        string baseUrl,
        string apiKey,
        string model,
        string userPrompt,
        byte[]? jpegImageBytes,
        IReadOnlyList<ToolDefinition> tools,
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>> confirmToolAsync,
        Func<string, string, CancellationToken, Task<ToolExecutionResult>> executeToolAsync,
        Func<string, string, string> describeTool,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken token,
        Func<string, string, ToolRiskLevel, ToolRiskLevel>? evaluateRisk = null,
        AiThinkingEffort thinkingEffort = AiThinkingEffort.Low,
        Action<string>? onThinking = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("请先在「设置 → AI」填写 Claude API Key");

        string endpoint = BuildAnthropicMessagesEndpoint(baseUrl);
        string effectiveModel = string.IsNullOrWhiteSpace(model) ? "claude-sonnet-4-5" : model.Trim();
        bool hasDesktop = tools.Any(t => OpenSkyDesktopAgent.IsBuiltInDesktopTool(t.Name));

        string systemPrompt = hasDesktop
            ? ComputerUsePrompts.BuildToolAgentSystemPrompt(visionSupported: true)
            : "你是 Windows 灵动岛里的桌面助手。回答简洁清晰、直击重点。";

        var msgList = new List<object>();
        List<AiChatMessage> historySnapshot;
        lock (_historyLock) historySnapshot = _history.TakeLast(MaxContextMessages).ToList();
        foreach (var h in historySnapshot)
        {
            if (h.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(h.Text))
                msgList.Add(new { role = h.Role, content = h.Text });
        }

        if (jpegImageBytes != null && jpegImageBytes.Length > 0)
        {
            msgList.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new
                    {
                        type = "image",
                        source = new { type = "base64", media_type = "image/jpeg", data = Convert.ToBase64String(jpegImageBytes) }
                    },
                    new { type = "text", text = userPrompt }
                }
            });
        }
        else
        {
            msgList.Add(new { role = "user", content = userPrompt });
        }

        object[]? anthropicTools = null;
        if (tools.Count > 0)
        {
            var list = new List<object>(tools.Count);
            foreach (var t in tools)
            {
                JsonElement schema;
                try { schema = JsonSerializer.Deserialize<JsonElement>(t.ParametersSchemaJson); }
                catch { schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}"""); }
                list.Add(new { name = t.Name, description = t.Description, input_schema = schema });
            }
            anthropicTools = list.ToArray();
        }

        var pendingUserEntry = new AiChatMessage("user", userPrompt, jpegImageBytes != null);
        lock (_historyLock) _history.Add(pendingUserEntry);
        TrimAndSaveHistory();

        var toolLookup = tools.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var sessionApprovedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var executedStepLogs = new List<string>();
        var finalAnswerBuilder = new StringBuilder();
        bool receivedAnyProgress = false;
        string? lastToolSig = null;
        string? lastResultDigest = null;
        int trueStagnationStreak = 0;
        var anthropicVisionMsgIndices = new List<int>();
        int? thinkingBudget = ResolveAnthropicThinkingBudget(effectiveModel, thinkingEffort);
        bool retriedWithoutThinking = false;

        try
        {
            for (int step = 1; !token.IsCancellationRequested && (hasDesktop || step <= MaxNonDesktopAgentSteps); step++)
            {
                token.ThrowIfCancellationRequested();

                var serializedAnthropicMsgs = msgList.Select(m => m is ValueTuple<object, object> pair ? pair.Item1 : m).ToList();
                var payload = new Dictionary<string, object>
                {
                    ["model"] = effectiveModel,
                    ["max_tokens"] = thinkingBudget.HasValue ? Math.Max(4096, thinkingBudget.Value + 4096) : 4096,
                    ["stream"] = true,
                    ["system"] = systemPrompt,
                    ["messages"] = serializedAnthropicMsgs
                };
                if (thinkingBudget.HasValue)
                    payload["thinking"] = new { type = "enabled", budget_tokens = thinkingBudget.Value };
                if (anthropicTools != null) payload["tools"] = anthropicTools;

                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                req.Headers.Add("x-api-key", apiKey.Trim());
                req.Headers.Add("anthropic-version", "2023-06-01");

                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                headerCts.CancelAfter(HeaderTimeout);
                using var resp = await StreamClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    string errBody = await resp.Content.ReadAsStringAsync(token);
                    if (thinkingBudget.HasValue && !retriedWithoutThinking && (int)resp.StatusCode == 400 &&
                        (errBody.Contains("thinking", StringComparison.OrdinalIgnoreCase) ||
                         errBody.Contains("budget_tokens", StringComparison.OrdinalIgnoreCase)))
                    {
                        thinkingBudget = null;
                        retriedWithoutThinking = true;
                        step--;
                        continue;
                    }
                    if (errBody.Length > 200) errBody = errBody[..200] + "…";
                    throw new InvalidOperationException($"Claude 接口返回 {(int)resp.StatusCode}：{errBody}");
                }

                var turnText = new StringBuilder();
                var toolBlocks = new SortedDictionary<int, AccumulatedToolCall>();
                var thinkingBlocks = new SortedDictionary<int, AnthropicThinkingBlock>();
                string? streamErr = null;

                using var stream = await resp.Content.ReadAsStreamAsync(token);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                while (!token.IsCancellationRequested)
                {
                    string? line;
                    using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        idleCts.CancelAfter(StreamIdleTimeout);
                        try { line = await reader.ReadLineAsync(idleCts.Token); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        {
                            throw new TimeoutException("Claude 响应超时，请稍后再试");
                        }
                    }

                    if (line == null) break;
                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                    string data = line[5..].Trim();
                    if (string.IsNullOrEmpty(data) || data == "[DONE]") continue;

                    ParseAnthropicSseData(
                        data,
                        turnText,
                        toolBlocks,
                        chunk => { receivedAnyProgress = true; finalAnswerBuilder.Append(chunk); onDelta(chunk); },
                        err => streamErr = err,
                        onThinking,
                        thinkingBlocks);

                    if (!string.IsNullOrEmpty(streamErr))
                        throw new InvalidOperationException($"Claude 错误：{streamErr}");
                }

                if (toolBlocks.Count == 0) break;

                // Record assistant blocks: Anthropic Extended Thinking REQUIRES preserving thinking/redacted_thinking
                // blocks (with exact signature) ahead of text and tool_use blocks on subsequent tool-result turns.
                var assistantBlocks = new List<object>();
                foreach (var tb in thinkingBlocks.Values)
                {
                    if (tb.IsRedacted)
                    {
                        assistantBlocks.Add(new { type = "redacted_thinking", data = tb.RedactedData });
                    }
                    else if (tb.Signature.Length > 0)
                    {
                        assistantBlocks.Add(new { type = "thinking", thinking = tb.Thinking.ToString(), signature = tb.Signature.ToString() });
                    }
                }
                if (turnText.Length > 0)
                    assistantBlocks.Add(new { type = "text", text = turnText.ToString() });

                var calls = toolBlocks.Values.ToList();
                foreach (var tc in calls)
                {
                    string rawArgs = tc.Arguments.ToString();
                    JsonElement inputObj;
                    try { inputObj = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(rawArgs) ? "{}" : rawArgs); }
                    catch { inputObj = JsonSerializer.Deserialize<JsonElement>("{}"); }
                    assistantBlocks.Add(new { type = "tool_use", id = tc.Id, name = tc.Name, input = inputObj });
                }
                msgList.Add(new { role = "assistant", content = assistantBlocks });

                var resultBlocks = new List<object>();
                var foldedResultBlocks = new List<object>();
                bool hasVisionBlockThisTurn = false;
                bool brokeLoop = false;
                foreach (var tc in calls)
                {
                    token.ThrowIfCancellationRequested();
                    receivedAnyProgress = true;
                    string argsJson = string.IsNullOrWhiteSpace(tc.Arguments.ToString()) ? "{}" : tc.Arguments.ToString();

                    toolLookup.TryGetValue(tc.Name, out var def);
                    var baseRisk = def?.Risk ?? ToolRiskLevel.Interactive;
                    var risk = evaluateRisk != null
                        ? evaluateRisk(tc.Name, argsJson, baseRisk)
                        : ToolRiskEvaluator.Evaluate(tc.Name, argsJson, baseRisk);
                    string srcLabel = def?.SourceLabel ?? "工具";
                    string friendly = describeTool(tc.Name, argsJson);

                    bool approved = risk == ToolRiskLevel.Safe ||
                                    (risk == ToolRiskLevel.Interactive && sessionApprovedTools.Contains(tc.Name));
                    if (!approved)
                    {
                        var decision = await confirmToolAsync(new ToolApprovalRequest(tc.Name, friendly, argsJson, risk, srcLabel), token);
                        if (decision == ToolApprovalDecision.AllowTaskSession && risk == ToolRiskLevel.Interactive)
                        {
                            sessionApprovedTools.Add(tc.Name);
                            approved = true;
                        }
                        else if (decision == ToolApprovalDecision.AllowOnce)
                        {
                            approved = true;
                        }
                    }

                    ToolExecutionResult execResult;
                    if (!approved)
                    {
                        executedStepLogs.Add($"已取消：{friendly}");
                        execResult = new ToolExecutionResult("用户取消了此操作，请停止。", IsError: true);
                    }
                    else
                    {
                        onAgentStep(step, hasDesktop ? 0 : MaxNonDesktopAgentSteps, friendly, OpenSkyDesktopAgent.IsBuiltInDesktopTool(tc.Name));
                        executedStepLogs.Add(friendly);
                        execResult = await executeToolAsync(tc.Name, argsJson, token);
                    }

                    string sig = $"{tc.Name}:{argsJson}";
                    string resDigest = AntigravityCliClient.ComputeScreenDigest(execResult.AttachedJpegBytes, execResult.TextOutput);
                    trueStagnationStreak = AntigravityCliClient.UpdateStagnationStreak(
                        trueStagnationStreak, lastToolSig, sig, lastResultDigest, resDigest);
                    lastToolSig = sig;
                    lastResultDigest = resDigest;

                    string toolTextOut = execResult.TextOutput;
                    if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationAbortThreshold)
                    {
                        brokeLoop = true;
                        const string note = "\n\n连续多次相同操作后界面均无变化，已自动暂停。";
                        finalAnswerBuilder.Append(note);
                        onDelta(note);
                        break;
                    }
                    if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationNudgeThreshold)
                    {
                        toolTextOut += "\n【纠偏提示】连续相同操作后画面无变化，请换用其他按钮/调整坐标/滚动或改用快捷键。";
                    }

                    if (execResult.AttachedJpegBytes != null && execResult.AttachedJpegBytes.Length > 0)
                    {
                        hasVisionBlockThisTurn = true;
                        resultBlocks.Add(new
                        {
                            type = "tool_result",
                            tool_use_id = tc.Id,
                            is_error = execResult.IsError,
                            content = new object[]
                            {
                                new { type = "text", text = toolTextOut },
                                new
                                {
                                    type = "image",
                                    source = new { type = "base64", media_type = "image/jpeg", data = Convert.ToBase64String(execResult.AttachedJpegBytes) }
                                }
                            }
                        });
                        foldedResultBlocks.Add(new
                        {
                            type = "tool_result",
                            tool_use_id = tc.Id,
                            is_error = execResult.IsError,
                            content = toolTextOut + "\n[早期屏幕截图已自动折叠以节省上下文]"
                        });
                    }
                    else
                    {
                        var textBlock = new
                        {
                            type = "tool_result",
                            tool_use_id = tc.Id,
                            is_error = execResult.IsError,
                            content = toolTextOut
                        };
                        resultBlocks.Add(textBlock);
                        foldedResultBlocks.Add(textBlock);
                    }
                }

                if (brokeLoop) break;
                if (hasVisionBlockThisTurn)
                {
                    while (anthropicVisionMsgIndices.Count >= MaxRetainedVisionFrames)
                    {
                        int oldIdx = anthropicVisionMsgIndices[0];
                        anthropicVisionMsgIndices.RemoveAt(0);
                        if (oldIdx >= 0 && oldIdx < msgList.Count && msgList[oldIdx] is ValueTuple<object, object> pair)
                            msgList[oldIdx] = pair.Item2;
                    }
                    anthropicVisionMsgIndices.Add(msgList.Count);
                    msgList.Add(ValueTuple.Create<object, object>(
                        new { role = "user", content = resultBlocks },
                        new { role = "user", content = foldedResultBlocks }));
                }
                else
                {
                    msgList.Add(new { role = "user", content = resultBlocks });
                }
            }
        }
        catch
        {
            if (!receivedAnyProgress)
            {
                lock (_historyLock)
                {
                    if (_history.Count > 0 && ReferenceEquals(_history[^1], pendingUserEntry))
                        _history.RemoveAt(_history.Count - 1);
                }
                SaveHistory();
            }
            throw;
        }

        string finalAnswer = finalAnswerBuilder.ToString().Trim();
        if (finalAnswer.Length == 0 && executedStepLogs.Count > 0) finalAnswer = "已完成。";
        if (finalAnswer.Length > 0 || executedStepLogs.Count > 0)
        {
            lock (_historyLock)
                _history.Add(new AiChatMessage("assistant", finalAnswer, false, executedStepLogs.Count > 0 ? executedStepLogs : null));
            TrimAndSaveHistory();
        }
        return finalAnswer;
    }

    public static void ParseAnthropicSseData(
        string json,
        StringBuilder turnText,
        SortedDictionary<int, AccumulatedToolCall> toolBlocks,
        Action<string> onTextDelta,
        Action<string> onError,
        Action<string>? onThinking = null,
        SortedDictionary<int, AnthropicThinkingBlock>? thinkingBlocks = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";

            if (type == "error" && root.TryGetProperty("error", out var errObj))
            {
                string msg = errObj.TryGetProperty("message", out var mEl) ? mEl.GetString() ?? errObj.GetRawText() : errObj.GetRawText();
                onError(msg);
                return;
            }

            if (type == "content_block_start" &&
                root.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out int idx) &&
                root.TryGetProperty("content_block", out var blk) &&
                blk.TryGetProperty("type", out var bt))
            {
                string blockType = bt.GetString() ?? "";
                if (blockType == "tool_use")
                {
                    toolBlocks[idx] = new AccumulatedToolCall
                    {
                        Id = blk.TryGetProperty("id", out var idP) ? idP.GetString() ?? $"toolu_{idx}" : $"toolu_{idx}",
                        Name = blk.TryGetProperty("name", out var nP) ? nP.GetString() ?? "" : ""
                    };
                    return;
                }
                if (blockType == "thinking" && thinkingBlocks != null)
                {
                    var tb = new AnthropicThinkingBlock();
                    if (blk.TryGetProperty("thinking", out var initT) && initT.ValueKind == JsonValueKind.String)
                        tb.Thinking.Append(initT.GetString());
                    if (blk.TryGetProperty("signature", out var initS) && initS.ValueKind == JsonValueKind.String)
                        tb.Signature.Append(initS.GetString());
                    thinkingBlocks[idx] = tb;
                    return;
                }
                if (blockType == "redacted_thinking" && thinkingBlocks != null)
                {
                    thinkingBlocks[idx] = new AnthropicThinkingBlock
                    {
                        IsRedacted = true,
                        RedactedData = blk.TryGetProperty("data", out var dataP) && dataP.ValueKind == JsonValueKind.String
                            ? dataP.GetString() ?? ""
                            : ""
                    };
                    return;
                }
            }

            if (type == "content_block_delta" && root.TryGetProperty("delta", out var delta))
            {
                string dt = delta.TryGetProperty("type", out var dtEl) ? dtEl.GetString() ?? "" : "";
                if (dt == "text_delta" && delta.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    string chunk = txt.GetString() ?? "";
                    if (chunk.Length > 0)
                    {
                        turnText.Append(chunk);
                        onTextDelta(chunk);
                    }
                }
                else if (dt == "thinking_delta" && delta.TryGetProperty("thinking", out var thinkTxt) && thinkTxt.ValueKind == JsonValueKind.String)
                {
                    string chunk = thinkTxt.GetString() ?? "";
                    if (chunk.Length > 0)
                    {
                        if (thinkingBlocks != null &&
                            root.TryGetProperty("index", out var tIdxEl) && tIdxEl.TryGetInt32(out int tIdx))
                        {
                            if (!thinkingBlocks.TryGetValue(tIdx, out var tb))
                            {
                                tb = new AnthropicThinkingBlock();
                                thinkingBlocks[tIdx] = tb;
                            }
                            tb.Thinking.Append(chunk);
                        }
                        onThinking?.Invoke(chunk);
                    }
                }
                else if (dt == "signature_delta" &&
                         thinkingBlocks != null &&
                         root.TryGetProperty("index", out var sIdxEl) && sIdxEl.TryGetInt32(out int sIdx) &&
                         delta.TryGetProperty("signature", out var sigTxt) && sigTxt.ValueKind == JsonValueKind.String)
                {
                    if (!thinkingBlocks.TryGetValue(sIdx, out var tb))
                    {
                        tb = new AnthropicThinkingBlock();
                        thinkingBlocks[sIdx] = tb;
                    }
                    tb.Signature.Append(sigTxt.GetString());
                }
                else if (dt == "input_json_delta" &&
                         root.TryGetProperty("index", out var dIdxEl) && dIdxEl.TryGetInt32(out int dIdx) &&
                         toolBlocks.TryGetValue(dIdx, out var acc) &&
                         delta.TryGetProperty("partial_json", out var pj) && pj.ValueKind == JsonValueKind.String)
                {
                    acc.Arguments.Append(pj.GetString());
                }
            }
        }
        catch { }
    }

    public async Task<string> TranslateViaAiAsync(
        string baseUrl,
        string apiKey,
        string model,
        string sourceText,
        CancellationToken token)
    {
        string trimmedUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        bool isLocal = trimmedUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                       trimmedUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(trimmedUrl) || (!isLocal && string.IsNullOrWhiteSpace(apiKey)))
            return "请先在「设置 → AI · MCP」配置自有 AI API Key 后使用安全翻译（已禁用第三方公网翻译接口）";

        string endpoint = trimmedUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmedUrl
            : trimmedUrl + "/chat/completions";

        string effectiveModel = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim();
        var payload = new
        {
            model = effectiveModel,
            stream = false,
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = "你是简洁准确的桌面翻译助手。将用户输入翻译为自然流畅的简体中文（若输入已是中文则译为地道英文），只输出译文，不要解释。" },
                new { role = "user", content = sourceText }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        using var resp = await StreamClient.SendAsync(req, timeoutCts.Token);
        string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            string snippet = body.Length > 140 ? body[..140] + "…" : body;
            return $"翻译接口返回 {(int)resp.StatusCode}：{snippet}";
        }

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var msg) &&
            msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
        {
            return (content.GetString() ?? "").Trim();
        }
        return "翻译结果为空";
    }

    public async Task<string> RunAgentAsync(
        string baseUrl,
        string apiKey,
        string model,
        string userPrompt,
        byte[]? jpegImageBytes,
        IReadOnlyList<ToolDefinition> tools,
        Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>> confirmToolAsync,
        Func<string, string, CancellationToken, Task<ToolExecutionResult>> executeToolAsync,
        Func<string, string, string> describeTool,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken token,
        Func<string, string, ToolRiskLevel, ToolRiskLevel>? evaluateRisk = null,
        bool? visionOverride = null,
        AiThinkingEffort thinkingEffort = AiThinkingEffort.Low,
        bool isGeminiEndpoint = false,
        Action<string>? onThinking = null)
    {
        string trimmedUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmedUrl))
            throw new InvalidOperationException("请先在「设置 → AI」连接一个模型");

        bool isLocal = trimmedUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                       trimmedUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
        if (!isLocal && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("请先在「设置 → AI」连接模型或填写密钥");

        string endpoint = trimmedUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmedUrl
            : trimmedUrl + "/chat/completions";

        string cleanPrompt = string.IsNullOrWhiteSpace(userPrompt)
            ? "帮我看看这张截图，简洁说明要点。"
            : userPrompt.Trim();

        string effectiveModel = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim();
        bool visionSupported = IsModelVisionCapable(effectiveModel, visionOverride);
        bool hasTools = tools.Count > 0;

        bool hasDesktopControl = tools.Any(t => OpenSkyDesktopAgent.IsBuiltInDesktopTool(t.Name));
        string systemPrompt = hasDesktopControl
            ? ComputerUsePrompts.BuildToolAgentSystemPrompt(visionSupported)
            : (hasTools
                ? "你是 Windows 灵动岛里的桌面助手。回答请简洁清晰，需要时再调用工具。"
                : "你是 Windows 灵动岛里的桌面助手。回答简洁清晰、直击重点。");

        var msgList = new List<object>
        {
            new { role = "system", content = systemPrompt }
        };
        var visionMsgIndices = new List<int>();
        int initialVisionMsgIndex = -1;

        List<AiChatMessage> historySnapshot;
        lock (_historyLock)
            historySnapshot = _history.TakeLast(MaxContextMessages).ToList();

        foreach (var h in historySnapshot)
            msgList.Add(new { role = h.Role, content = h.Text });

        if (jpegImageBytes != null && jpegImageBytes.Length > 0 && visionSupported)
        {
            string dataUri = "data:image/jpeg;base64," + Convert.ToBase64String(jpegImageBytes);
            msgList.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "text", text = cleanPrompt },
                    new { type = "image_url", image_url = new { url = dataUri, detail = "auto" } }
                }
            });
            initialVisionMsgIndex = msgList.Count - 1;
            visionMsgIndices.Add(initialVisionMsgIndex);
        }
        else
        {
            string promptText = (jpegImageBytes != null && jpegImageBytes.Length > 0 && !visionSupported)
                ? cleanPrompt + "\n（提示：当前配置的模型不支持视觉识图，请在「设置 → AI · MCP」切换支持视觉的模型，如 gpt-4o-mini / qwen-vl-max / gemini-2.5-flash）"
                : cleanPrompt;
            msgList.Add(new { role = "user", content = promptText });
        }

        var pendingUserEntry = new AiChatMessage("user", cleanPrompt, jpegImageBytes != null);
        lock (_historyLock)
            _history.Add(pendingUserEntry);
        TrimAndSaveHistory();

        object[]? openAiTools = null;
        if (hasTools)
        {
            var tList = new List<object>(tools.Count);
            foreach (var t in tools)
            {
                JsonElement schemaEl;
                try { schemaEl = JsonSerializer.Deserialize<JsonElement>(t.ParametersSchemaJson); }
                catch { schemaEl = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}"""); }

                tList.Add(new
                {
                    type = "function",
                    function = new
                    {
                        name = t.Name,
                        description = t.Description,
                        parameters = schemaEl
                    }
                });
            }
            openAiTools = tList.ToArray();
        }

        var toolLookup = tools.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var executedStepLogs = new List<string>();
        // Per-tool Interactive allowlist (HighRisk is NEVER auto-approved)
        var sessionApprovedTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var finalAnswerBuilder = new StringBuilder();
        bool retriedWithoutVision = false;
        bool retriedWithoutTools = false;
        bool retriedWithoutReasoningEffort = false;
        string? reasoningEffortParam = ResolveOpenAiReasoningEffort(effectiveModel, thinkingEffort, isGeminiEndpoint);
        bool receivedAnyProgress = false;
        string? lastToolSignature = null;
        string? lastResultDigest = null;
        int trueStagnationStreak = 0;

        try
        {
            for (int step = 1; !token.IsCancellationRequested && (hasDesktopControl || step <= MaxNonDesktopAgentSteps); step++)
            {
                token.ThrowIfCancellationRequested();

                var payloadDict = new Dictionary<string, object>
                {
                    ["model"] = effectiveModel,
                    ["messages"] = msgList,
                    ["stream"] = true
                };
                if (!string.IsNullOrEmpty(reasoningEffortParam))
                {
                    payloadDict["reasoning_effort"] = reasoningEffortParam;
                }
                else
                {
                    payloadDict["temperature"] = 0.35;
                }
                if (openAiTools != null)
                {
                    payloadDict["tools"] = openAiTools;
                    payloadDict["tool_choice"] = "auto";
                }

                string jsonPayload = JsonSerializer.Serialize(payloadDict);
                using var resp = await SendWithRetryAsync(endpoint, apiKey, jsonPayload, token);

                if (!resp.IsSuccessStatusCode)
                {
                    string errBody = await resp.Content.ReadAsStringAsync(token);

                    // Auto-downgrade cleanly if an endpoint/relay rejects reasoning_effort
                    if (!string.IsNullOrEmpty(reasoningEffortParam) && !retriedWithoutReasoningEffort && (int)resp.StatusCode == 400 &&
                        (errBody.Contains("reasoning", StringComparison.OrdinalIgnoreCase) ||
                         errBody.Contains("effort", StringComparison.OrdinalIgnoreCase) ||
                         errBody.Contains("unrecognized", StringComparison.OrdinalIgnoreCase) ||
                         errBody.Contains("unknown", StringComparison.OrdinalIgnoreCase)))
                    {
                        reasoningEffortParam = null;
                        retriedWithoutReasoningEffort = true;
                        step--;
                        continue;
                    }

                    // Auto-downgrade cleanly for text-only endpoints (e.g. DeepSeek) while PRESERVING original user prompt
                    if (visionSupported && !retriedWithoutVision && (int)resp.StatusCode == 400 &&
                        (errBody.Contains("image_url", StringComparison.OrdinalIgnoreCase) ||
                         errBody.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
                         errBody.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                         errBody.Contains("expected a string", StringComparison.OrdinalIgnoreCase) ||
                         errBody.Contains("unknown variant", StringComparison.OrdinalIgnoreCase)))
                    {
                        visionSupported = false;
                        retriedWithoutVision = true;
                        foreach (int vIdx in visionMsgIndices)
                        {
                            if (vIdx >= 0 && vIdx < msgList.Count)
                            {
                                string fallbackText = vIdx == initialVisionMsgIndex
                                    ? cleanPrompt + "\n（当前模型不支持图片输入，已自动切换为纯文本模式）"
                                    : "（当前模型不支持图片输入，已切换为纯文本上下文，请继续完成任务）";
                                msgList[vIdx] = new { role = "user", content = fallbackText };
                            }
                        }
                        visionMsgIndices.Clear();
                        step--;
                        continue;
                    }

                    // If model/endpoint does not support tools parameter, retry cleanly once without tools
                    if (openAiTools != null && !retriedWithoutTools && step == 1 && (int)resp.StatusCode == 400 &&
                        (errBody.Contains("tool", StringComparison.OrdinalIgnoreCase) || errBody.Contains("function", StringComparison.OrdinalIgnoreCase)))
                    {
                        openAiTools = null;
                        retriedWithoutTools = true;
                        step = 0;
                        continue;
                    }

                    if (errBody.Length > 220) errBody = errBody[..220] + "…";
                    throw new InvalidOperationException($"接口返回 {(int)resp.StatusCode}：{errBody}");
                }

                var turnText = new StringBuilder();
                var toolCallsByIndex = new SortedDictionary<int, AccumulatedToolCall>();
                string? streamError = null;
                string? finishReason = null;

                using var stream = await resp.Content.ReadAsStreamAsync(token);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                while (true)
                {
                    if (token.IsCancellationRequested) break;

                    string? line;
                    using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        idleCts.CancelAfter(StreamIdleTimeout);
                        try
                        {
                            line = await reader.ReadLineAsync(idleCts.Token);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        {
                            throw new TimeoutException($"模型流式响应空闲超时（超过 {(int)StreamIdleTimeout.TotalSeconds} 秒未收到新数据）");
                        }
                    }

                    if (line == null) break;
                    if (line.Length == 0) continue;

                    string? jsonChunk = null;
                    if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        string data = line[5..].Trim();
                        if (data == "[DONE]") break;
                        if (!string.IsNullOrEmpty(data)) jsonChunk = data;
                    }
                    else if (line.StartsWith('{'))
                    {
                        jsonChunk = line;
                    }

                    if (jsonChunk == null) continue;

                    ParseStreamChunk(
                        jsonChunk,
                        turnText,
                        toolCallsByIndex,
                        chunk =>
                        {
                            receivedAnyProgress = true;
                            finalAnswerBuilder.Append(chunk);
                            onDelta(chunk);
                        },
                        err => streamError = err,
                        reason => finishReason = reason,
                        onThinking);

                    if (!string.IsNullOrEmpty(streamError))
                        throw new InvalidOperationException($"模型流式接口返回错误：{streamError}");
                }

                if (string.Equals(finishReason, "content_filter", StringComparison.OrdinalIgnoreCase))
                {
                    const string note = "\n\n（回答已被模型内容策略截断）";
                    finalAnswerBuilder.Append(note);
                    onDelta(note);
                }
                else if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
                {
                    const string note = "\n\n（回复达到最大长度上限，可继续提问接着生成）";
                    finalAnswerBuilder.Append(note);
                    onDelta(note);
                }

                // If no tool calls, this turn is the final assistant answer!
                if (toolCallsByIndex.Count == 0)
                    break;

                // Record assistant tool_calls message in OpenAI format
                var callsPayload = new List<object>();
                var callsOrdered = toolCallsByIndex.Values.ToList();
                for (int idx = 0; idx < callsOrdered.Count; idx++)
                {
                    var tc = callsOrdered[idx];
                    if (string.IsNullOrWhiteSpace(tc.Id)) tc.Id = $"call_{step}_{idx}";
                    callsPayload.Add(new
                    {
                        id = tc.Id,
                        type = "function",
                        function = new { name = tc.Name, arguments = tc.Arguments.ToString() }
                    });
                }

                msgList.Add(new
                {
                    role = "assistant",
                    content = turnText.Length > 0 ? turnText.ToString() : null,
                    tool_calls = callsPayload
                });

                // Execute each requested tool call with loop circuit-breaker + safety check
                byte[]? latestVisionFrame = null;
                bool loopBroken = false;
                foreach (var tc in callsOrdered)
                {
                    token.ThrowIfCancellationRequested();
                    receivedAnyProgress = true;
                    string argsJson = tc.Arguments.ToString();
                    if (string.IsNullOrWhiteSpace(argsJson)) argsJson = "{}";

                    toolLookup.TryGetValue(tc.Name, out var def);
                    var baseRisk = def?.Risk ?? ToolRiskLevel.Interactive;
                    var risk = evaluateRisk != null
                        ? evaluateRisk(tc.Name, argsJson, baseRisk)
                        : ToolRiskEvaluator.Evaluate(tc.Name, argsJson, baseRisk);
                    string srcLabel = def?.SourceLabel ?? "工具";
                    string friendly = describeTool(tc.Name, argsJson);

                    bool approved = risk == ToolRiskLevel.Safe ||
                                    (risk == ToolRiskLevel.Interactive && sessionApprovedTools.Contains(tc.Name));
                    if (!approved)
                    {
                        var decision = await confirmToolAsync(new ToolApprovalRequest(tc.Name, friendly, argsJson, risk, srcLabel), token);
                        if (decision == ToolApprovalDecision.AllowTaskSession && risk == ToolRiskLevel.Interactive)
                        {
                            sessionApprovedTools.Add(tc.Name);
                            approved = true;
                        }
                        else if (decision == ToolApprovalDecision.AllowOnce)
                        {
                            approved = true;
                        }
                    }

                    ToolExecutionResult execResult;
                    if (!approved)
                    {
                        executedStepLogs.Add($"已拒绝：{friendly}");
                        execResult = new ToolExecutionResult("用户拒绝了此操作，请停止该动作或改为文字说明。", IsError: true);
                    }
                    else
                    {
                        bool isDesktopAction = OpenSkyDesktopAgent.IsBuiltInDesktopTool(tc.Name) || tc.Name is
                            "get_window_state" or "capture_screen" or "click" or "set_value" or
                            "perform_secondary_action" or "type_text" or "press_key" or "scroll" or
                            "drag" or "launch_app" or "activate_window" or "wait" or
                            "browser_open_url" or "browser_get_page" or "browser_click" or "browser_type" or "browser_scroll" or
                            "mouse_action" or "keyboard_action" or "inspect_ui_tree" or "launch_app_or_url";

                        onAgentStep(step, hasDesktopControl ? 0 : MaxNonDesktopAgentSteps, friendly, isDesktopAction);
                        executedStepLogs.Add($"{srcLabel} · {friendly}");

                        execResult = await executeToolAsync(tc.Name, argsJson, token);
                        if (visionSupported && execResult.AttachedJpegBytes != null && execResult.AttachedJpegBytes.Length > 0)
                            latestVisionFrame = execResult.AttachedJpegBytes;
                    }

                    string sig = $"{tc.Name}:{argsJson}";
                    string resDigest = AntigravityCliClient.ComputeScreenDigest(execResult.AttachedJpegBytes, execResult.TextOutput);
                    trueStagnationStreak = AntigravityCliClient.UpdateStagnationStreak(
                        trueStagnationStreak, lastToolSignature, sig, lastResultDigest, resDigest);
                    lastToolSignature = sig;
                    lastResultDigest = resDigest;

                    string toolOut = execResult.TextOutput;
                    if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationAbortThreshold)
                    {
                        loopBroken = true;
                        const string pauseNote = "\n\n连续多次相同操作后界面均无变化，已自动暂停。可切到目标窗口后再试，或换一个支持看屏的模型。";
                        finalAnswerBuilder.Append(pauseNote);
                        onDelta(pauseNote);
                        break;
                    }
                    if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationNudgeThreshold)
                    {
                        toolOut += "\n【纠偏提示】连续相同操作后画面无变化，请立即换用其他按钮/坐标/滚动或快捷键。";
                    }

                    msgList.Add(new
                    {
                        role = "tool",
                        tool_call_id = tc.Id,
                        content = toolOut
                    });
                }

                if (loopBroken) break;

                // Sliding Vision Window: keep only the latest 2 screenshots to keep multi-step runs lean
                if (latestVisionFrame != null && visionSupported)
                {
                    while (visionMsgIndices.Count >= MaxRetainedVisionFrames)
                    {
                        int oldIdx = visionMsgIndices[0];
                        visionMsgIndices.RemoveAt(0);
                        if (oldIdx >= 0 && oldIdx < msgList.Count)
                        {
                            string folded = oldIdx == initialVisionMsgIndex
                                ? cleanPrompt + "\n[早期屏幕截图已自动折叠以节省上下文]"
                                : "[早期屏幕截图已自动折叠以节省上下文]";
                            msgList[oldIdx] = new { role = "user", content = folded };
                        }
                    }

                    string dataUri = "data:image/jpeg;base64," + Convert.ToBase64String(latestVisionFrame);
                    msgList.Add(new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = "这是刚截取的最新窗口/屏幕画面。如果用户完整目标尚未全部完成（如还有下一题/下一页/后续步骤），请继续调用工具推进下一步；仅当亲眼确认已彻底完成或需要用户亲自接手时再简洁汇报。" },
                            new { type = "image_url", image_url = new { url = dataUri, detail = "auto" } }
                        }
                    });
                    visionMsgIndices.Add(msgList.Count - 1);
                }

                if (turnText.Length > 0)
                {
                    finalAnswerBuilder.Append("\n\n");
                    onDelta("\n\n");
                }
            }
        }
        catch
        {
            if (!receivedAnyProgress)
            {
                lock (_historyLock)
                {
                    if (_history.Count > 0 && ReferenceEquals(_history[^1], pendingUserEntry))
                        _history.RemoveAt(_history.Count - 1);
                }
                SaveHistory();
            }
            throw;
        }

        string finalAnswer = finalAnswerBuilder.ToString().Trim();
        if (finalAnswer.Length == 0 && executedStepLogs.Count > 0)
            finalAnswer = "已完成连续操作。";

        if (finalAnswer.Length > 0 || executedStepLogs.Count > 0)
        {
            lock (_historyLock)
                _history.Add(new AiChatMessage("assistant", finalAnswer, hasImage: false, toolSteps: executedStepLogs.Count > 0 ? executedStepLogs : null));
            TrimAndSaveHistory();
        }
        return finalAnswer;
    }

    private static async Task<HttpResponseMessage> SendWithRetryAsync(
        string endpoint, string apiKey, string jsonPayload, CancellationToken token)
    {
        const int maxAttempts = 3;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            headerCts.CancelAfter(HeaderTimeout);

            HttpResponseMessage resp;
            try
            {
                resp = await StreamClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                if (attempt < maxAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt), token);
                    continue;
                }
                throw new TimeoutException($"连接模型接口超时（超过 {(int)HeaderTimeout.TotalSeconds} 秒无响应）");
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt), token);
                continue;
            }

            int status = (int)resp.StatusCode;
            bool retryable = status == 429 || status is 502 or 503 or 504;
            if (!retryable || attempt == maxAttempts)
                return resp;

            TimeSpan delay = TimeSpan.FromMilliseconds(1500 * attempt);
            if (resp.Headers.RetryAfter?.Delta is TimeSpan ra && ra > TimeSpan.Zero && ra <= TimeSpan.FromSeconds(10))
                delay = ra;
            resp.Dispose();
            await Task.Delay(delay, token);
        }

        throw new InvalidOperationException("模型接口重试后仍然不可用");
    }

    public static bool IsModelVisionCapable(string? model, bool? cachedProbe = null)
    {
        if (cachedProbe.HasValue) return cachedProbe.Value;
        return !IsLikelyTextOnlyModel(model ?? "");
    }

    private static bool IsLikelyTextOnlyModel(string model)
    {
        string m = (model ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(m)) return true;
        if (m.Contains("vl") || m.Contains("vision") || m.Contains("4o") || m.Contains("4.1") ||
            m.Contains("gemini") || m.Contains("claude") || m.Contains("4v") || m.Contains("llava") ||
            m.Contains("minicpm-v") || m.Contains("gemma3") || m.Contains("pixtral") ||
            m.Contains("gpt-5") || m.Contains("gpt-6") || m.Contains("o3") || m.Contains("o4"))
            return false;
        return m.StartsWith("deepseek-") ||
               m.StartsWith("qwen-turbo") || m.StartsWith("qwen-plus") || m.StartsWith("qwen-max") ||
               m.StartsWith("glm-4-flash") || m.StartsWith("llama3") || m.StartsWith("qwen2.5:");
    }

    private void TrimAndSaveHistory()
    {
        lock (_historyLock)
        {
            if (_history.Count > MaxStoredMessages)
                _history.RemoveRange(0, _history.Count - MaxStoredMessages);
        }
        SaveHistory();
    }

    private static void ParseStreamChunk(
        string json,
        StringBuilder turnText,
        SortedDictionary<int, AccumulatedToolCall> toolCalls,
        Action<string> onTextDelta,
        Action<string> onError,
        Action<string> onFinishReason,
        Action<string>? onThinking = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var errEl))
            {
                string errMsg = errEl.ValueKind == JsonValueKind.Object &&
                                errEl.TryGetProperty("message", out var msgEl) &&
                                msgEl.ValueKind == JsonValueKind.String
                    ? msgEl.GetString() ?? errEl.GetRawText()
                    : errEl.GetRawText();
                if (!string.IsNullOrWhiteSpace(errMsg))
                    onError(errMsg.Length > 200 ? errMsg[..200] + "…" : errMsg);
                return;
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return;
            var first = choices[0];

            if (first.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
            {
                string? fr = frEl.GetString();
                if (!string.IsNullOrEmpty(fr)) onFinishReason(fr);
            }

            JsonElement container;
            if (first.TryGetProperty("delta", out var delta)) container = delta;
            else if (first.TryGetProperty("message", out var msg)) container = msg;
            else return;

            if (container.TryGetProperty("reasoning_content", out var rcProp) && rcProp.ValueKind == JsonValueKind.String)
            {
                string? rc = rcProp.GetString();
                if (!string.IsNullOrEmpty(rc)) onThinking?.Invoke(rc);
            }
            else if (container.TryGetProperty("reasoning", out var rProp) && rProp.ValueKind == JsonValueKind.String)
            {
                string? rc = rProp.GetString();
                if (!string.IsNullOrEmpty(rc)) onThinking?.Invoke(rc);
            }

            if (container.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
            {
                string? chunk = contentProp.GetString();
                if (!string.IsNullOrEmpty(chunk))
                {
                    turnText.Append(chunk);
                    onTextDelta(chunk);
                }
            }

            if (container.TryGetProperty("tool_calls", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
            {
                int fallbackIdx = 0;
                foreach (var tcEl in tcArr.EnumerateArray())
                {
                    int idx = tcEl.TryGetProperty("index", out var idxProp) && idxProp.TryGetInt32(out int parsedIdx)
                        ? parsedIdx
                        : fallbackIdx++;

                    if (!toolCalls.TryGetValue(idx, out var acc))
                    {
                        acc = new AccumulatedToolCall();
                        toolCalls[idx] = acc;
                    }

                    if (tcEl.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    {
                        string? idStr = idProp.GetString();
                        if (!string.IsNullOrEmpty(idStr)) acc.Id = idStr;
                    }

                    if (tcEl.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                    {
                        if (fnEl.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                        {
                            string? nameStr = nameProp.GetString();
                            if (!string.IsNullOrEmpty(nameStr)) acc.Name += nameStr;
                        }
                        if (fnEl.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.String)
                        {
                            string? argStr = argsProp.GetString();
                            if (!string.IsNullOrEmpty(argStr)) acc.Arguments.Append(argStr);
                        }
                    }
                }
            }
        }
        catch { }
    }
}
