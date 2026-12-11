using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

public sealed record AiChatMessage(string Role, string Text, bool HasImage = false);
public sealed record AiPreset(string Name, string BaseUrl, string DefaultModel);

/// <summary>
/// Lightweight OpenAI-compatible multimodal SSE streaming client.
/// Supports text & vision (JPEG base64 image_url) across OpenAI, DeepSeek, Qwen-VL, GLM-4V, Gemini, Ollama, etc.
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

    private static readonly HttpClient StreamClient = CreateStreamClient();
    private readonly List<AiChatMessage> _history = new();

    public IReadOnlyList<AiChatMessage> History => _history;

    private static HttpClient CreateStreamClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsIsland/3.5");
        return client;
    }

    public void ClearHistory() => _history.Clear();

    public async Task<string> StreamAskAsync(
        string baseUrl,
        string apiKey,
        string model,
        string userPrompt,
        byte[]? jpegImageBytes,
        Action<string> onDelta,
        CancellationToken token)
    {
        string trimmedUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmedUrl))
            throw new InvalidOperationException("请先在「设置 → AI 助手」中填写 API 地址");

        bool isLocal = trimmedUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                       trimmedUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase);
        if (!isLocal && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("请先在「设置 → AI 助手」中填写 API Key");

        string endpoint = trimmedUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? trimmedUrl
            : trimmedUrl + "/chat/completions";

        string cleanPrompt = string.IsNullOrWhiteSpace(userPrompt)
            ? "请帮我看看这张屏幕截图的内容，简洁清晰地解答或总结要点。"
            : userPrompt.Trim();

        // Build messages payload (system + last 6 history turns + current turn with optional vision image)
        var msgList = new List<object>
        {
            new { role = "system", content = "你是 Windows 灵动岛里的桌面 AI 助手。回答请尽量简洁、清晰、直击重点，适合在紧凑浮窗中快速阅读。" }
        };

        int skip = Math.Max(0, _history.Count - 6);
        for (int i = skip; i < _history.Count; i++)
            msgList.Add(new { role = _history[i].Role, content = _history[i].Text });

        if (jpegImageBytes != null && jpegImageBytes.Length > 0)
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
        }
        else
        {
            msgList.Add(new { role = "user", content = cleanPrompt });
        }

        _history.Add(new AiChatMessage("user", cleanPrompt, jpegImageBytes != null));

        var payload = new
        {
            model = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim(),
            messages = msgList,
            stream = true,
            temperature = 0.6
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

        using var resp = await StreamClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await resp.Content.ReadAsStringAsync(token);
            if (errBody.Length > 200) errBody = errBody[..200] + "…";
            throw new InvalidOperationException($"接口返回 {(int)resp.StatusCode}：{errBody}");
        }

        var full = new StringBuilder();
        using var stream = await resp.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? line;
        while ((line = await reader.ReadLineAsync(token)) != null)
        {
            if (token.IsCancellationRequested) break;
            if (line.Length == 0) continue;

            // Handle both SSE ("data: {...}") and non-streaming JSON fallback
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                string data = line[5..].Trim();
                if (data == "[DONE]") break;
                if (string.IsNullOrEmpty(data)) continue;
                TryExtractDelta(data, full, onDelta);
            }
            else if (line.StartsWith('{'))
            {
                TryExtractDelta(line, full, onDelta);
            }
        }

        string answer = full.ToString().Trim();
        if (answer.Length > 0)
        {
            _history.Add(new AiChatMessage("assistant", answer));
            if (_history.Count > 12) _history.RemoveRange(0, _history.Count - 12);
        }
        return answer;
    }

    private static void TryExtractDelta(string json, StringBuilder full, Action<string> onDelta)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return;
            var first = choices[0];

            string? chunk = null;
            if (first.TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var dc))
                chunk = dc.GetString();
            else if (first.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var mc))
                chunk = mc.GetString();

            if (!string.IsNullOrEmpty(chunk))
            {
                full.Append(chunk);
                onDelta(chunk);
            }
        }
        catch { }
    }
}
