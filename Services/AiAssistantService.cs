using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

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
/// Multimodal OpenAI-compatible SSE streaming client with:
/// - Persistent multi-turn conversation history (local JSON, 16-message context window)
/// - Full streaming tool_calls accumulation + up to 12-step L3 Computer Use / MCP Agent loop
/// - Closed-loop vision feedback (tool screenshots fed directly into next turn)
/// - Three-tier safety approval hook (Safe / Interactive / HighRisk)
/// </summary>
public sealed class AiAssistantService
{
    public static readonly AiPreset[] Presets =
    {
        new("OpenAI", "https://api.openai.com/v1", "gpt-4o-mini"),
        new("DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat"),
        new("通义千问 VL", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-vl-max"),
        new("智谱 GLM-4V", "https://open.bigmodel.cn/api/paas/v4", "glm-4v-flash"),
        new("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash"),
        new("本地 Ollama", "http://localhost:11434/v1", "llava")
    };

    private const int MaxStoredMessages = 60;
    private const int MaxContextMessages = 16;
    private const int MaxAgentSteps = 30;
    private const int MaxRetainedVisionFrames = 2;

    private static readonly HttpClient StreamClient = CreateStreamClient();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string _historyPath;
    private readonly List<AiChatMessage> _history = new();

    public IReadOnlyList<AiChatMessage> History => _history;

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
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsIsland/4.0");
        return client;
    }

    public void ClearHistory()
    {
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
                _history.Clear();
                _history.AddRange(loaded.TakeLast(MaxStoredMessages));
            }
        }
        catch { }
    }

    private void SaveHistory()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_historyPath)!);
            File.WriteAllText(_historyPath, JsonSerializer.Serialize(_history, JsonOpts));
        }
        catch { }
    }

    private sealed class AccumulatedToolCall
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public StringBuilder Arguments { get; } = new();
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
        Func<string, string, ToolRiskLevel, ToolRiskLevel>? evaluateRisk = null)
    {
        string trimmedUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmedUrl))
            throw new InvalidOperationException("请先在「设置 → AI · MCP」中填写 API 地址");

        bool isLocal = trimmedUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                       trimmedUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
        if (!isLocal && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("请先在「设置 → AI · MCP」中填写 API Key");

        string endpoint = trimmedUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmedUrl
            : trimmedUrl + "/chat/completions";

        string cleanPrompt = string.IsNullOrWhiteSpace(userPrompt)
            ? "请帮我看看这张屏幕截图的内容，简洁清晰地解答或总结要点。"
            : userPrompt.Trim();

        string effectiveModel = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim();
        bool visionSupported = !IsLikelyTextOnlyModel(effectiveModel);
        bool hasTools = tools.Count > 0;

        string systemPrompt = hasTools
            ? "你是 Windows 灵动岛中的原生桌面 Computer Use AI 智能体（v4.0），具备类似 Codex 的连续电脑操作与浏览器控制能力。\n" +
              "【连续操作工作流（严格遵守）】\n" +
              "1. 网页任务（查资料、逛网站、填表、点击网页）：优先使用 browser_open_url / browser_get_page / browser_click / browser_type / browser_scroll，直接按网页元素编号 [0],[1]... 连续操作。\n" +
              "2. 桌面软件任务：先用 list_apps 或 list_windows 定位目标应用与 window_id → 用 launch_app 打开或切到前台 → 用 get_window_state 获取带编号 [0],[1]... 的无障碍控件树与焦点 → 优先用 element_index 调用 click / set_value / perform_secondary_action（比猜像素坐标准得多），需要输入文本优先用 set_value 或 type_text，快捷键用 press_key。\n" +
              "3. 自动刷新闭环（Act & Refresh）：每次 click / set_value / type_text / press_key / browser_click 等操作后，工具结果里会自动附带最新窗口/网页状态与更新后的编号，请直接根据新编号继续下一步，不要重复无意义的观察。\n" +
              "4. 连续完成：复杂任务支持最多 30 步连续执行，请一路执行到目标真正完成并验证结果后再向用户简洁汇报；普通闲聊或知识问答请直接文字回答，不要无故调用工具。" +
              (visionSupported ? "" : "\n5. 当前为纯文本模型模式：调用 get_window_state 时请设 include_screenshot=false，完全依赖编号无障碍树、document_text 和 browser_get_page 同样可以精准完成连续操作。")
            : "你是 Windows 灵动岛里的桌面 AI 助手。回答请尽量简洁、清晰、直击重点，适合在紧凑浮窗中快速阅读。";

        var msgList = new List<object>
        {
            new { role = "system", content = systemPrompt }
        };
        var visionMsgIndices = new List<int>();

        int skip = Math.Max(0, _history.Count - MaxContextMessages);
        for (int i = skip; i < _history.Count; i++)
            msgList.Add(new { role = _history[i].Role, content = _history[i].Text });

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
            visionMsgIndices.Add(msgList.Count - 1);
        }
        else
        {
            string promptText = (jpegImageBytes != null && jpegImageBytes.Length > 0 && !visionSupported)
                ? cleanPrompt + "\n（提示：当前模型不支持直接读图，请优先通过 get_window_state(include_screenshot=false) 读取当前窗口控件与文本）"
                : cleanPrompt;
            msgList.Add(new { role = "user", content = promptText });
        }

        _history.Add(new AiChatMessage("user", cleanPrompt, jpegImageBytes != null));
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
        bool sessionAutoApprove = false;
        var finalAnswerBuilder = new StringBuilder();
        bool retriedWithoutVision = false;

        for (int step = 1; step <= MaxAgentSteps; step++)
        {
            token.ThrowIfCancellationRequested();

            var payloadDict = new Dictionary<string, object>
            {
                ["model"] = effectiveModel,
                ["messages"] = msgList,
                ["stream"] = true,
                ["temperature"] = 0.35
            };
            if (openAiTools != null)
            {
                payloadDict["tools"] = openAiTools;
                payloadDict["tool_choice"] = "auto";
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payloadDict), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var resp = await StreamClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(token);

                // Auto-downgrade cleanly for text-only endpoints (e.g. DeepSeek) that reject image_url arrays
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
                            msgList[vIdx] = new { role = "user", content = "（已自动切换为纯无障碍树/DOM模式，请继续基于控件编号完成任务）" };
                    }
                    visionMsgIndices.Clear();
                    step--;
                    continue;
                }

                // If model/endpoint does not support tools parameter, retry cleanly once without tools
                if (openAiTools != null && step == 1 && (int)resp.StatusCode == 400 &&
                    (errBody.Contains("tool", StringComparison.OrdinalIgnoreCase) || errBody.Contains("function", StringComparison.OrdinalIgnoreCase)))
                {
                    openAiTools = null;
                    step = 0;
                    continue;
                }
                if (errBody.Length > 220) errBody = errBody[..220] + "…";
                throw new InvalidOperationException($"接口返回 {(int)resp.StatusCode}：{errBody}");
            }

            var turnText = new StringBuilder();
            var toolCallsByIndex = new SortedDictionary<int, AccumulatedToolCall>();

            using var stream = await resp.Content.ReadAsStreamAsync(token);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            string? line;
            while ((line = await reader.ReadLineAsync(token)) != null)
            {
                if (token.IsCancellationRequested) break;
                if (line.Length == 0) continue;

                if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    string data = line[5..].Trim();
                    if (data == "[DONE]") break;
                    if (string.IsNullOrEmpty(data)) continue;
                    ParseStreamChunk(data, turnText, toolCallsByIndex, chunk =>
                    {
                        finalAnswerBuilder.Append(chunk);
                        onDelta(chunk);
                    });
                }
                else if (line.StartsWith('{'))
                {
                    ParseStreamChunk(line, turnText, toolCallsByIndex, chunk =>
                    {
                        finalAnswerBuilder.Append(chunk);
                        onDelta(chunk);
                    });
                }
            }

            // If no tool calls, this turn is the final assistant answer!
            if (toolCallsByIndex.Count == 0)
            {
                break;
            }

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

            // Execute each requested tool call with 3-tier safety check + dynamic risk escalation
            byte[]? latestVisionFrame = null;
            foreach (var tc in callsOrdered)
            {
                token.ThrowIfCancellationRequested();
                string argsJson = tc.Arguments.ToString();
                if (string.IsNullOrWhiteSpace(argsJson)) argsJson = "{}";

                toolLookup.TryGetValue(tc.Name, out var def);
                var baseRisk = def?.Risk ?? ToolRiskLevel.Interactive;
                var risk = evaluateRisk != null ? evaluateRisk(tc.Name, argsJson, baseRisk) : baseRisk;
                string srcLabel = def?.SourceLabel ?? "工具";
                string friendly = describeTool(tc.Name, argsJson);

                bool approved = risk == ToolRiskLevel.Safe || (risk == ToolRiskLevel.Interactive && sessionAutoApprove);
                if (!approved)
                {
                    var decision = await confirmToolAsync(new ToolApprovalRequest(tc.Name, friendly, argsJson, risk, srcLabel), token);
                    if (decision == ToolApprovalDecision.AllowTaskSession && risk == ToolRiskLevel.Interactive)
                    {
                        sessionAutoApprove = true;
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
                    bool isDesktopAction = tc.Name is
                        "get_window_state" or "capture_screen" or "click" or "set_value" or
                        "perform_secondary_action" or "type_text" or "press_key" or "scroll" or
                        "drag" or "launch_app" or "activate_window" or "wait" or
                        "browser_open_url" or "browser_get_page" or "browser_click" or "browser_type" or "browser_scroll" or
                        "mouse_action" or "keyboard_action" or "inspect_ui_tree" or "launch_app_or_url";

                    onAgentStep(step, MaxAgentSteps, friendly, isDesktopAction);
                    executedStepLogs.Add($"{srcLabel} · {friendly}");

                    execResult = await executeToolAsync(tc.Name, argsJson, token);
                    if (visionSupported && execResult.AttachedJpegBytes != null && execResult.AttachedJpegBytes.Length > 0)
                        latestVisionFrame = execResult.AttachedJpegBytes;
                }

                msgList.Add(new
                {
                    role = "tool",
                    tool_call_id = tc.Id,
                    content = execResult.TextOutput
                });
            }

            // Sliding Vision Window: keep only the latest 2 screenshots to keep 30-step runs fast & lean
            if (latestVisionFrame != null && visionSupported)
            {
                while (visionMsgIndices.Count >= MaxRetainedVisionFrames)
                {
                    int oldIdx = visionMsgIndices[0];
                    visionMsgIndices.RemoveAt(0);
                    if (oldIdx >= 0 && oldIdx < msgList.Count)
                        msgList[oldIdx] = new { role = "user", content = "[早期屏幕截图已自动折叠以节省上下文]" };
                }

                string dataUri = "data:image/jpeg;base64," + Convert.ToBase64String(latestVisionFrame);
                msgList.Add(new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = "这是刚截取的最新窗口/屏幕画面（如有编号角标则与控件树的 [index] 一一对应），请继续执行下一步；若任务已全部完成请简洁汇报结果。" },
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

        string finalAnswer = finalAnswerBuilder.ToString().Trim();
        if (finalAnswer.Length == 0 && executedStepLogs.Count > 0)
            finalAnswer = "已完成连续操作。";

        if (finalAnswer.Length > 0 || executedStepLogs.Count > 0)
        {
            _history.Add(new AiChatMessage("assistant", finalAnswer, hasImage: false, toolSteps: executedStepLogs.Count > 0 ? executedStepLogs : null));
            TrimAndSaveHistory();
        }
        return finalAnswer;
    }

    private static bool IsLikelyTextOnlyModel(string model)
    {
        string m = (model ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(m)) return false;
        if (m.Contains("vl") || m.Contains("vision") || m.Contains("4o") || m.Contains("gemini") ||
            m.Contains("claude-3") || m.Contains("claude-sonnet") || m.Contains("claude-opus") ||
            m.Contains("4v") || m.Contains("llava") || m.Contains("gpt-5") || m.Contains("o3") || m.Contains("o4"))
            return false;
        return m.StartsWith("deepseek-") || m is "qwen-turbo" or "qwen-plus" or "qwen-max" or "glm-4-flash";
    }

    private void TrimAndSaveHistory()
    {
        if (_history.Count > MaxStoredMessages)
            _history.RemoveRange(0, _history.Count - MaxStoredMessages);
        SaveHistory();
    }

    private static void ParseStreamChunk(
        string json,
        StringBuilder turnText,
        SortedDictionary<int, AccumulatedToolCall> toolCalls,
        Action<string> onTextDelta)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return;
            var first = choices[0];

            JsonElement container;
            if (first.TryGetProperty("delta", out var delta)) container = delta;
            else if (first.TryGetProperty("message", out var msg)) container = msg;
            else return;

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
