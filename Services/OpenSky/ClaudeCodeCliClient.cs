using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services.OpenSky;

public sealed record ClaudeLocalSettingsInfo(
    string? BaseUrl,
    string? BaseHost,
    bool IsThirdPartyProxy,
    string? DefaultModel,
    string? SonnetModel,
    string? OpusModel,
    string? HaikuModel)
{
    public static readonly ClaudeLocalSettingsInfo Empty = new(null, null, false, null, null, null, null);

    public string ResolveEffectiveModel(string? requestedAlias)
    {
        string req = string.IsNullOrWhiteSpace(requestedAlias) ? "sonnet" : requestedAlias.Trim();
        if (req.Equals("sonnet", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(SonnetModel))
            return SonnetModel!;
        if (req.Equals("opus", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(OpusModel))
            return OpusModel!;
        if (req.Equals("haiku", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(HaikuModel))
            return HaikuModel!;
        if (IsThirdPartyProxy && !string.IsNullOrWhiteSpace(DefaultModel))
            return DefaultModel!;
        return req;
    }
}

public sealed record ClaudeCliStatus(
    bool Installed,
    string? ExePath,
    bool LoggedIn,
    string AuthMethod,
    string StatusText,
    bool IsThirdPartyProxy = false,
    string? ProxyHost = null,
    string? EffectiveModel = null);

public sealed record ClaudeStreamEvent(
    string? TextDelta = null,
    string? AssistantFallbackText = null,
    string? ResultText = null,
    string? ErrorMessage = null,
    string? ReportedModel = null,
    string? ThinkingDelta = null);

/// <summary>
/// Thin native wrapper around the user's local `claude` CLI (Claude Code OAuth subscription).
/// Security isolation:
/// - Passes `--tools ""` so Claude Code's built-in Bash/Read/Write/Edit tools are completely disabled.
/// - Passes `--strict-mcp-config` with an ephemeral per-turn loopback MCP server (random port + 256-bit Bearer token)
///   that ONLY exposes Windows-Island's own OpenSky desktop tools guarded by ActionRiskGuard.
/// </summary>
public static class ClaudeCodeCliClient
{
    private static readonly object SettingsCacheLock = new();
    private static DateTime _cachedSettingsMtimeUtc = DateTime.MinValue;
    private static bool _cachedSettingsExisted;
    private static ClaudeLocalSettingsInfo _cachedSettings = ClaudeLocalSettingsInfo.Empty;

    public static ClaudeLocalSettingsInfo InspectSettingsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return ClaudeLocalSettingsInfo.Empty;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ClaudeLocalSettingsInfo.Empty;

            string? topModel = ReadNonEmptyString(root, "model");
            string? baseUrl = null;
            string? envModel = null;
            string? sonnet = null;
            string? opus = null;
            string? haiku = null;

            // Read ONLY non-secret routing/model keys; never inspect auth tokens or API keys.
            if (root.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
            {
                baseUrl = ReadNonEmptyString(envEl, "ANTHROPIC_BASE_URL");
                envModel = ReadNonEmptyString(envEl, "ANTHROPIC_MODEL");
                sonnet = ReadNonEmptyString(envEl, "ANTHROPIC_DEFAULT_SONNET_MODEL");
                opus = ReadNonEmptyString(envEl, "ANTHROPIC_DEFAULT_OPUS_MODEL");
                haiku = ReadNonEmptyString(envEl, "ANTHROPIC_DEFAULT_HAIKU_MODEL");
            }

            string? baseHost = null;
            bool isProxy = false;
            if (!string.IsNullOrWhiteSpace(baseUrl) && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            {
                baseHost = uri.Host;
                isProxy = !string.IsNullOrWhiteSpace(baseHost) &&
                          !baseHost.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase) &&
                          !baseHost.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase);
            }

            string? defaultModel = envModel ?? topModel;
            return new ClaudeLocalSettingsInfo(baseUrl, baseHost, isProxy, defaultModel, sonnet, opus, haiku);
        }
        catch
        {
            return ClaudeLocalSettingsInfo.Empty;
        }
    }

    private static string? ReadNonEmptyString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
        {
            string? val = el.GetString()?.Trim();
            if (!string.IsNullOrEmpty(val)) return val;
        }
        return null;
    }

    public static ClaudeLocalSettingsInfo InspectLocalSettings()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string path = Path.Combine(home, ".claude", "settings.json");
            bool exists = File.Exists(path);
            DateTime mtime = exists ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

            lock (SettingsCacheLock)
            {
                if (exists == _cachedSettingsExisted && mtime == _cachedSettingsMtimeUtc)
                    return _cachedSettings;
            }

            var parsed = exists ? InspectSettingsJson(File.ReadAllText(path)) : ClaudeLocalSettingsInfo.Empty;
            lock (SettingsCacheLock)
            {
                _cachedSettingsExisted = exists;
                _cachedSettingsMtimeUtc = mtime;
                _cachedSettings = parsed;
            }
            return parsed;
        }
        catch
        {
            return ClaudeLocalSettingsInfo.Empty;
        }
    }

    public static string GetEffectiveModelDisplay(string? requestedAlias)
    {
        var info = InspectLocalSettings();
        string effective = info.ResolveEffectiveModel(requestedAlias);
        if (info.IsThirdPartyProxy)
            return $"{effective}（经 Claude CLI）";
        if (effective.StartsWith("claude", StringComparison.OrdinalIgnoreCase))
            return effective;
        return $"Claude · {effective}";
    }

    public static string GetCompactModelDisplay(string? requestedAlias)
    {
        var info = InspectLocalSettings();
        string effective = info.ResolveEffectiveModel(requestedAlias);
        if (info.IsThirdPartyProxy)
            return effective;
        return effective.ToLowerInvariant() switch
        {
            "sonnet" => "Claude Sonnet",
            "opus" => "Claude Opus",
            "haiku" => "Claude Haiku",
            _ => effective.StartsWith("claude", StringComparison.OrdinalIgnoreCase) ? effective : $"Claude {effective}"
        };
    }

    public static string MapThinkingEffort(AiThinkingEffort effort) => effort switch
    {
        AiThinkingEffort.Low => "low",
        AiThinkingEffort.Medium => "medium",
        AiThinkingEffort.High => "high",
        AiThinkingEffort.XHigh => "xhigh",
        _ => "low"
    };

    public static bool IsEffectiveModelVisionCapable(string? requestedAlias)
    {
        var info = InspectLocalSettings();
        string effective = info.ResolveEffectiveModel(requestedAlias);
        if (!info.IsThirdPartyProxy)
            return true;
        return AiAssistantService.IsModelVisionCapable(effective, null);
    }

    public static string? FindClaudeExecutable()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new List<string>
        {
            Path.Combine(home, ".local", "bin", "claude.exe"),
            Path.Combine(appData, "npm", "claude.cmd"),
            Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "claude.exe")
        };

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = dir.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            candidates.Add(Path.Combine(trimmed, "claude.exe"));
            candidates.Add(Path.Combine(trimmed, "claude.cmd"));
        }

        foreach (string c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    public static bool LaunchBrowserLogin()
    {
        string? exe = FindClaudeExecutable();
        if (string.IsNullOrEmpty(exe)) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "auth login",
                UseShellExecute = true
            };
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    public static async Task<ClaudeCliStatus> CheckStatusAsync(string? requestedAlias = null, CancellationToken ct = default)
    {
        string? exe = FindClaudeExecutable();
        if (string.IsNullOrEmpty(exe))
            return new ClaudeCliStatus(false, null, false, "", "未检测到本机 Claude CLI");

        var localSettings = InspectLocalSettings();
        string effectiveModel = localSettings.ResolveEffectiveModel(requestedAlias);

        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false)
            };
            psi.ArgumentList.Add("auth");
            psi.ArgumentList.Add("status");

            proc = Process.Start(psi);
            if (proc == null)
                return new ClaudeCliStatus(true, exe, false, "", "无法启动 Claude CLI");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));

            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(outTask, errTask);
            string stdout = outTask.Result.Trim();

            if (stdout.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(stdout);
                bool loggedIn = doc.RootElement.TryGetProperty("loggedIn", out var li) && li.ValueKind == JsonValueKind.True;
                string method = doc.RootElement.TryGetProperty("authMethod", out var am) && am.ValueKind == JsonValueKind.String
                    ? am.GetString() ?? ""
                    : "";
                string text;
                if (!loggedIn)
                    text = "未登录，点「登录 Claude」完成授权";
                else if (localSettings.IsThirdPartyProxy)
                    text = $"本机 Claude CLI 当前经 ~/.claude/settings.json 转发至 {localSettings.BaseHost}（实际模型：{effectiveModel}）";
                else
                    text = "已登录 Claude 账号（免 API Key）";

                return new ClaudeCliStatus(
                    true, exe, loggedIn, method, text,
                    localSettings.IsThirdPartyProxy, localSettings.BaseHost, effectiveModel);
            }

            return new ClaudeCliStatus(
                true, exe, false, "", "未登录 Claude 账号",
                localSettings.IsThirdPartyProxy, localSettings.BaseHost, effectiveModel);
        }
        catch (Exception ex)
        {
            return new ClaudeCliStatus(
                true, exe, false, "", $"检测超时：{ex.Message}",
                localSettings.IsThirdPartyProxy, localSettings.BaseHost, effectiveModel);
        }
        finally
        {
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
        }
    }

    public static ClaudeStreamEvent ParseStreamJsonLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
            return new ClaudeStreamEvent();

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? ""
                : "";

            // Partial streaming chunk (--include-partial-messages)
            if (type == "stream_event" && root.TryGetProperty("event", out var ev) && ev.ValueKind == JsonValueKind.Object)
            {
                string evType = ev.TryGetProperty("type", out var et) ? et.GetString() ?? "" : "";
                if (evType == "content_block_delta" &&
                    ev.TryGetProperty("delta", out var delta) &&
                    delta.TryGetProperty("type", out var dt))
                {
                    string deltaType = dt.GetString() ?? "";
                    if (deltaType == "text_delta" &&
                        delta.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    {
                        return new ClaudeStreamEvent(TextDelta: txt.GetString());
                    }
                    if (deltaType == "thinking_delta" &&
                        delta.TryGetProperty("thinking", out var thinkTxt) && thinkTxt.ValueKind == JsonValueKind.String)
                    {
                        return new ClaudeStreamEvent(ThinkingDelta: thinkTxt.GetString());
                    }
                }
                if (evType == "error" && ev.TryGetProperty("error", out var errObj))
                {
                    string em = errObj.TryGetProperty("message", out var mEl) ? mEl.GetString() ?? "Claude 返回错误" : errObj.GetRawText();
                    return new ClaudeStreamEvent(ErrorMessage: em);
                }
            }

            // Session init line reports the actual runtime model ID resolved by Claude CLI
            if (type == "system" && root.TryGetProperty("model", out var initModelEl) && initModelEl.ValueKind == JsonValueKind.String)
            {
                string? reported = initModelEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(reported))
                    return new ClaudeStreamEvent(ReportedModel: reported);
            }

            // Full assistant message block
            if (type == "assistant" &&
                root.TryGetProperty("message", out var msgObj) &&
                msgObj.TryGetProperty("content", out var contentArr) &&
                contentArr.ValueKind == JsonValueKind.Array)
            {
                string? msgModel = msgObj.TryGetProperty("model", out var mm) && mm.ValueKind == JsonValueKind.String
                    ? mm.GetString()?.Trim()
                    : null;
                var sb = new StringBuilder();
                foreach (var block in contentArr.EnumerateArray())
                {
                    if (block.TryGetProperty("type", out var bt) && bt.GetString() == "text" &&
                        block.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(txt.GetString());
                    }
                }
                if (sb.Length > 0 || !string.IsNullOrEmpty(msgModel))
                    return new ClaudeStreamEvent(AssistantFallbackText: sb.Length > 0 ? sb.ToString() : null, ReportedModel: msgModel);
            }

            // Terminal result object
            if (type == "result")
            {
                bool isErr = root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
                string res = root.TryGetProperty("result", out var rEl) && rEl.ValueKind == JsonValueKind.String
                    ? rEl.GetString() ?? ""
                    : "";
                if (isErr)
                    return new ClaudeStreamEvent(ErrorMessage: string.IsNullOrWhiteSpace(res) ? "Claude 执行失败" : res);
                return new ClaudeStreamEvent(ResultText: res);
            }
        }
        catch { }

        return new ClaudeStreamEvent();
    }

    public static async Task<string> RunTurnAsync(
        string modelAlias,
        string userPrompt,
        byte[]? jpegImageBytes,
        IReadOnlyList<ToolDefinition> tools,
        Func<string, string, CancellationToken, Task<ToolExecutionResult>> executeToolAsync,
        Func<string, string, string> describeTool,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken ct,
        AiThinkingEffort thinkingEffort = AiThinkingEffort.Low,
        Action<string>? onThinking = null)
    {
        try
        {
            return await RunTurnInternalAsync(
                modelAlias, userPrompt, jpegImageBytes, tools,
                executeToolAsync, describeTool, onDelta, onAgentStep, ct,
                thinkingEffort, onThinking);
        }
        catch (InvalidOperationException ex) when (thinkingEffort == AiThinkingEffort.XHigh &&
            (ex.Message.Contains("effort", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("xhigh", StringComparison.OrdinalIgnoreCase)))
        {
            // Older Claude CLI builds may not support `--effort xhigh`; gracefully fall back to `high`.
            return await RunTurnInternalAsync(
                modelAlias, userPrompt, jpegImageBytes, tools,
                executeToolAsync, describeTool, onDelta, onAgentStep, ct,
                AiThinkingEffort.High, onThinking);
        }
    }

    private static async Task<string> RunTurnInternalAsync(
        string modelAlias,
        string userPrompt,
        byte[]? jpegImageBytes,
        IReadOnlyList<ToolDefinition> tools,
        Func<string, string, CancellationToken, Task<ToolExecutionResult>> executeToolAsync,
        Func<string, string, string> describeTool,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken ct,
        AiThinkingEffort thinkingEffort,
        Action<string>? onThinking)
    {
        string exe = FindClaudeExecutable()
            ?? throw new InvalidOperationException("未检测到本机 Claude CLI，请先安装或改用 Claude API Key");

        string model = string.IsNullOrWhiteSpace(modelAlias) ? "sonnet" : modelAlias.Trim();
        string? tempMcpConfigPath = null;
        EphemeralDesktopMcpHost? mcpHost = null;
        Process? proc = null;

        try
        {
            int stepCount = 0;
            const int unlimitedSteps = 0;
            string? lastSig = null;
            string? lastResDigest = null;
            int trueStagnationStreak = 0;

            if (tools.Count > 0)
            {
                mcpHost = new EphemeralDesktopMcpHost(tools, async (toolName, argsJson, callCt) =>
                {
                    stepCount++;
                    string friendly = describeTool(toolName, argsJson);
                    onAgentStep(stepCount, unlimitedSteps, friendly, OpenSkyDesktopAgent.IsBuiltInDesktopTool(toolName));

                    var res = await executeToolAsync(toolName, argsJson, callCt);
                    string sig = $"{toolName}:{argsJson}";
                    string digest = AntigravityCliClient.ComputeScreenDigest(res.AttachedJpegBytes, res.TextOutput);
                    trueStagnationStreak = AntigravityCliClient.UpdateStagnationStreak(
                        trueStagnationStreak, lastSig, sig, lastResDigest, digest);
                    lastSig = sig;
                    lastResDigest = digest;

                    if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationAbortThreshold)
                        return new ToolExecutionResult("连续多次相同操作后界面均无变化，已自动暂停，请简洁告知用户当前进度。", IsError: true);
                    if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationNudgeThreshold)
                        return new ToolExecutionResult(res.TextOutput + "\n【纠偏提示】连续相同操作后画面无变化，请换用其他按钮/坐标/滚动或快捷键。", res.AttachedJpegBytes, res.IsError);
                    return res;
                });
                mcpHost.Start();

                tempMcpConfigPath = Path.Combine(Path.GetTempPath(), $"island_claude_mcp_{Guid.NewGuid():N}.json");
                var mcpCfg = new
                {
                    mcpServers = new Dictionary<string, object>
                    {
                        ["island_desktop"] = new
                        {
                            type = "http",
                            url = mcpHost.EndpointUrl,
                            headers = new Dictionary<string, string>
                            {
                                ["Authorization"] = $"Bearer {mcpHost.Token}"
                            }
                        }
                    }
                };
                File.WriteAllText(tempMcpConfigPath, JsonSerializer.Serialize(mcpCfg), new UTF8Encoding(false));
                ConfigService.TryRestrictFileAclToCurrentUser(tempMcpConfigPath);
            }

            var localSettings = InspectLocalSettings();
            string effectiveModel = localSettings.ResolveEffectiveModel(model);
            string proxyIdentityNote = localSettings.IsThirdPartyProxy
                ? $" 当前底层模型实际由 {localSettings.BaseHost} 路由至 {effectiveModel}，请如实说明实际模型名，不要冒充 Anthropic 官方 Claude。"
                : "";

            bool supportsImage = !localSettings.IsThirdPartyProxy || AiAssistantService.IsModelVisionCapable(effectiveModel, null);
            string sysPrompt = (tools.Count > 0
                ? ComputerUsePrompts.BuildToolAgentSystemPrompt(visionSupported: supportsImage)
                : "你是 Windows 灵动岛里的桌面助手。回答请简洁清晰、直击重点。") + proxyIdentityNote;

            bool hasImage = supportsImage && jpegImageBytes != null && jpegImageBytes.Length > 0;
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };

            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add("--output-format");
            psi.ArgumentList.Add("stream-json");
            psi.ArgumentList.Add("--verbose");
            psi.ArgumentList.Add("--include-partial-messages");
            psi.ArgumentList.Add("--no-session-persistence");
            psi.ArgumentList.Add("--tools");
            psi.ArgumentList.Add(""); // Strictly disable all built-in Claude Code Bash/File/Web tools!
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
            if (!localSettings.IsThirdPartyProxy)
            {
                psi.ArgumentList.Add("--effort");
                psi.ArgumentList.Add(MapThinkingEffort(thinkingEffort));
            }
            psi.ArgumentList.Add("--system-prompt");
            psi.ArgumentList.Add(sysPrompt);

            if (hasImage)
            {
                psi.ArgumentList.Add("--input-format");
                psi.ArgumentList.Add("stream-json");
            }

            if (tempMcpConfigPath != null)
            {
                psi.ArgumentList.Add("--strict-mcp-config");
                psi.ArgumentList.Add("--mcp-config");
                psi.ArgumentList.Add(tempMcpConfigPath);
                psi.ArgumentList.Add("--allowedTools");
                psi.ArgumentList.Add("mcp__island_desktop__*");
            }

            proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动本机 Claude 进程");

            // Drain stderr into bounded ring buffer so child never deadlocks on pipe fill
            var stderrTail = new StringBuilder();
            var stderrTask = Task.Run(async () =>
            {
                try
                {
                    char[] buf = new char[1024];
                    while (true)
                    {
                        int n = await proc.StandardError.ReadAsync(buf, 0, buf.Length);
                        if (n <= 0) break;
                        lock (stderrTail)
                        {
                            stderrTail.Append(buf, 0, n);
                            if (stderrTail.Length > 4096)
                                stderrTail.Remove(0, stderrTail.Length - 4096);
                        }
                    }
                }
                catch { }
            });

            // Write user prompt (+ optional base64 vision frame) via stdin and close stdin
            if (hasImage)
            {
                var inputMsg = new
                {
                    type = "user",
                    message = new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = userPrompt },
                            new
                            {
                                type = "image",
                                source = new
                                {
                                    type = "base64",
                                    media_type = "image/jpeg",
                                    data = Convert.ToBase64String(jpegImageBytes!)
                                }
                            }
                        }
                    }
                };
                await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(inputMsg).AsMemory(), ct);
            }
            else
            {
                await proc.StandardInput.WriteAsync(userPrompt.AsMemory(), ct);
            }
            proc.StandardInput.Close();

            var streamed = new StringBuilder();
            string? fallbackAssistant = null;
            string? finalResult = null;
            string? streamError = null;

            using var reg = ct.Register(() =>
            {
                try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            while (!ct.IsCancellationRequested)
            {
                string? line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line == null) break;
                var ev = ParseStreamJsonLine(line);
                if (!string.IsNullOrEmpty(ev.ErrorMessage))
                    streamError = ev.ErrorMessage;
                if (!string.IsNullOrEmpty(ev.ThinkingDelta))
                    onThinking?.Invoke(ev.ThinkingDelta);
                if (!string.IsNullOrEmpty(ev.TextDelta))
                {
                    streamed.Append(ev.TextDelta);
                    onDelta(ev.TextDelta);
                }
                if (!string.IsNullOrEmpty(ev.AssistantFallbackText))
                    fallbackAssistant = ev.AssistantFallbackText;
                if (!string.IsNullOrEmpty(ev.ResultText))
                    finalResult = ev.ResultText;
            }

            try { await proc.WaitForExitAsync(ct); } catch { }
            try { await Task.WhenAny(stderrTask, Task.Delay(300)); } catch { }

            if (!string.IsNullOrEmpty(streamError))
                throw new InvalidOperationException(streamError);

            string output = streamed.ToString().Trim();
            if (string.IsNullOrEmpty(output))
            {
                output = (finalResult ?? fallbackAssistant ?? "").Trim();
                if (!string.IsNullOrEmpty(output)) onDelta(output);
            }

            if (string.IsNullOrEmpty(output) && proc.ExitCode != 0)
            {
                string err;
                lock (stderrTail) err = stderrTail.ToString().Trim();
                if (err.Length > 200) err = err[..200] + "…";
                throw new InvalidOperationException(string.IsNullOrEmpty(err)
                    ? $"Claude 进程退出（代码 {proc.ExitCode}），请确认登录状态或额度"
                    : $"Claude 错误：{err}");
            }

            return output;
        }
        finally
        {
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
            mcpHost?.Dispose();
            if (tempMcpConfigPath != null)
            {
                try { File.Delete(tempMcpConfigPath); } catch { }
            }
        }
    }

    /// <summary>
    /// Ephemeral per-turn loopback HTTP MCP host bound to 127.0.0.1:0 with a random 256-bit Bearer token.
    /// Exposes only Windows-Island's OpenSky tools to the child `claude.exe` process.
    /// </summary>
    private sealed class EphemeralDesktopMcpHost : IDisposable
    {
        private readonly IReadOnlyList<ToolDefinition> _tools;
        private readonly Func<string, string, CancellationToken, Task<ToolExecutionResult>> _execute;
        private readonly CancellationTokenSource _cts = new();
        private TcpListener? _listener;

        public string Token { get; }
        public int BoundPort { get; private set; }
        public string EndpointUrl => $"http://127.0.0.1:{BoundPort}/mcp";

        public EphemeralDesktopMcpHost(
            IReadOnlyList<ToolDefinition> tools,
            Func<string, string, CancellationToken, Task<ToolExecutionResult>> execute)
        {
            _tools = tools;
            _execute = execute;
            Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        }

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
                catch { break; }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    var ms = new MemoryStream();
                    byte[] buf = new byte[4096];
                    int headerEnd = -1;
                    while (headerEnd < 0 && ms.Length < 16384)
                    {
                        int n = await stream.ReadAsync(buf, ct);
                        if (n <= 0) return;
                        ms.Write(buf, 0, n);
                        byte[] raw = ms.GetBuffer();
                        int len = (int)ms.Length;
                        for (int i = 0; i <= len - 4; i++)
                        {
                            if (raw[i] == '\r' && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
                            {
                                headerEnd = i;
                                break;
                            }
                        }
                    }
                    if (headerEnd < 0) return;

                    string headerText = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd);
                    string[] lines = headerText.Split("\r\n");
                    string[] reqLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    string method = reqLine.Length > 0 ? reqLine[0].ToUpperInvariant() : "";

                    string auth = "";
                    int contentLen = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int c = lines[i].IndexOf(':');
                        if (c <= 0) continue;
                        string k = lines[i][..c].Trim();
                        string v = lines[i][(c + 1)..].Trim();
                        if (k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = v;
                        else if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(v, out contentLen);
                    }

                    if (!IslandMcpServerService.VerifyBearerToken(auth, Token))
                    {
                        await WriteRespAsync(stream, 401, "Unauthorized", """{"error":"Unauthorized"}""", ct);
                        return;
                    }

                    if (method != "POST")
                    {
                        await WriteRespAsync(stream, 200, "OK", "{}", ct);
                        return;
                    }

                    int bodyStart = headerEnd + 4;
                    var bodyMs = new MemoryStream(Math.Max(contentLen, 256));
                    int initBytes = Math.Min(contentLen, (int)ms.Length - bodyStart);
                    if (initBytes > 0) bodyMs.Write(ms.GetBuffer(), bodyStart, initBytes);
                    while (bodyMs.Length < contentLen)
                    {
                        int n = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, contentLen - (int)bodyMs.Length)), ct);
                        if (n <= 0) break;
                        bodyMs.Write(buf, 0, n);
                    }

                    string body = Encoding.UTF8.GetString(bodyMs.GetBuffer(), 0, (int)bodyMs.Length);
                    var (code, text, respBody) = await HandleRpcAsync(body, ct);
                    await WriteRespAsync(stream, code, text, respBody, ct);
                }
                catch { }
            }
        }

        private async Task<(int Code, string Reason, string Body)> HandleRpcAsync(string body, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            bool hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null;
            string? idRaw = hasId ? idEl.GetRawText() : null;
            string rpcMethod = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "" : "";

            if (!hasId || rpcMethod.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
                return (202, "Accepted", "");

            switch (rpcMethod)
            {
                case "initialize":
                {
                    var res = new
                    {
                        protocolVersion = "2025-03-26",
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "island-desktop", version = "5.0.0" }
                    };
                    return (200, "OK", $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{JsonSerializer.Serialize(res)}}}");
                }
                case "ping":
                    return (200, "OK", $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{{}}}}");
                case "tools/list":
                {
                    var list = _tools.Select(t => new
                    {
                        name = t.Name,
                        description = t.Description,
                        inputSchema = JsonSerializer.Deserialize<JsonElement>(t.ParametersSchemaJson)
                    }).ToList();
                    return (200, "OK", $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{JsonSerializer.Serialize(new { tools = list })}}}");
                }
                case "tools/call":
                {
                    var p = root.GetProperty("params");
                    string name = p.GetProperty("name").GetString() ?? "";
                    string argsJson = p.TryGetProperty("arguments", out var aEl) ? aEl.GetRawText() : "{}";
                    var result = await _execute(name, argsJson, ct);
                    var content = new List<object> { new { type = "text", text = result.TextOutput } };
                    if (result.AttachedJpegBytes != null && result.AttachedJpegBytes.Length > 0)
                    {
                        content.Add(new
                        {
                            type = "image",
                            data = Convert.ToBase64String(result.AttachedJpegBytes),
                            mimeType = "image/jpeg"
                        });
                    }
                    var payload = new { content, isError = result.IsError };
                    return (200, "OK", $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{JsonSerializer.Serialize(payload)}}}");
                }
                default:
                    return (200, "OK", $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"error\":{{\"code\":-32601,\"message\":\"Method not found\"}}}}");
            }
        }

        private static async Task WriteRespAsync(Stream stream, int code, string reason, string body, CancellationToken ct)
        {
            byte[] bytes = string.IsNullOrEmpty(body) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
            string hdr = $"HTTP/1.1 {code} {reason}\r\n" +
                         (bytes.Length > 0 ? "Content-Type: application/json; charset=utf-8\r\n" : "") +
                         $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct);
            if (bytes.Length > 0) await stream.WriteAsync(bytes, ct);
            await stream.FlushAsync(ct);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _cts.Dispose();
        }
    }
}
