using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services.OpenSky;

public sealed record CodexStatus(
    bool Installed,
    bool LoggedIn,
    bool Outdated,
    string UserAgent,
    IReadOnlyList<string> Models,
    string StatusText);

/// <summary>
/// Thin native .NET client for OpenAI's local `codex app-server --stdio` (port of Opensky's app/codex.js).
/// Reuses the user's ChatGPT OAuth subscription without API keys, disables Codex's built-in shell/files/web tools,
/// and registers Windows-Island's own desktop control tools via `dynamicTools`.
/// </summary>
public static class CodexAppServerClient
{
    private static readonly string[] SafetyConfigFlags =
    {
        "model_provider=\"openai\"",
        "web_search=\"disabled\"",
        "features.shell_tool=false",
        "features.apps=false",
        "features.plugins=false",
        "features.hooks=false",
        "features.multi_agent=false",
        "features.goals=false",
        "features.memories=false",
        "features.view_image=false",
        "features.image_generation=false",
        "features.sleep_tool=false",
        "skills.include_instructions=false",
        "include_permissions_instructions=false",
        "tools.experimental_request_user_input.enabled=false",
        "notify=[]"
    };

    private const int MinCodexMajor = 0;
    private const int MinCodexMinor = 114;

    public static (string Program, string[] PrefixArgs)? FindCodexCommand()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var folders = new List<string>
        {
            Path.Combine(home, ".local", "bin"),
            Path.Combine(home, ".codex", "packages", "standalone", "current", "bin"),
            Path.Combine(appData, "npm"),
            Path.Combine(localAppData, "Microsoft", "WinGet", "Links"),
            Path.Combine(home, ".bun", "bin")
        };

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            folders.Add(dir.Trim());

        foreach (string dir in folders.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string exe = Path.Combine(dir, "codex.exe");
                if (File.Exists(exe)) return (exe, Array.Empty<string>());

                string js = Path.Combine(dir, "node_modules", "@openai", "codex", "bin", "codex.js");
                if (File.Exists(js))
                {
                    string nodeBeside = Path.Combine(dir, "node.exe");
                    return (File.Exists(nodeBeside) ? nodeBeside : "node.exe", new[] { js });
                }
            }
            catch { }
        }
        return null;
    }

    public static bool IsOutdatedUserAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return false;
        var m = Regex.Match(userAgent, @"^[^/]*/(\d+)\.(\d+)");
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups[1].Value, out int major) || !int.TryParse(m.Groups[2].Value, out int minor))
            return false;
        return major < MinCodexMajor || (major == MinCodexMajor && minor < MinCodexMinor);
    }

    public static bool LaunchBrowserLogin()
    {
        var cmd = FindCodexCommand();
        if (cmd == null) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cmd.Value.Program,
                UseShellExecute = true
            };
            foreach (string a in cmd.Value.PrefixArgs) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("login");
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    public static async Task<CodexStatus> CheckStatusAsync(CancellationToken ct = default)
    {
        var cmd = FindCodexCommand();
        if (cmd == null)
            return new CodexStatus(false, false, false, "", Array.Empty<string>(), "未检测到 Codex，请先安装后再用 ChatGPT 登录");

        using var session = new AppServerSession(cmd.Value.Program, cmd.Value.PrefixArgs);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

            var initRes = await session.InitializeAsync(timeoutCts.Token);
            string ua = initRes.TryGetProperty("userAgent", out var uaEl) && uaEl.ValueKind == JsonValueKind.String
                ? uaEl.GetString() ?? ""
                : "";
            bool outdated = IsOutdatedUserAgent(ua);

            var accRes = await session.RequestAsync("account/read", new { refreshToken = false }, timeoutCts.Token);
            bool loggedIn = accRes.TryGetProperty("account", out var acc) &&
                            acc.ValueKind == JsonValueKind.Object &&
                            acc.TryGetProperty("type", out var typeEl) &&
                            string.Equals(typeEl.GetString(), "chatgpt", StringComparison.OrdinalIgnoreCase);

            var models = new List<string>();
            if (loggedIn)
            {
                try
                {
                    var listRes = await session.RequestAsync("model/list", new { }, timeoutCts.Token);
                    if (listRes.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataArr.EnumerateArray())
                        {
                            if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                            {
                                string id = idEl.GetString() ?? "";
                                if (!string.IsNullOrWhiteSpace(id)) models.Add(id);
                            }
                        }
                    }
                }
                catch { }
            }

            string text = loggedIn
                ? (outdated ? "已登录 ChatGPT（建议更新 Codex）" : "已登录 ChatGPT")
                : "已安装 Codex，点「登录 ChatGPT」完成授权";
            return new CodexStatus(true, loggedIn, outdated, ua, models, text);
        }
        catch (Exception ex)
        {
            return new CodexStatus(true, false, false, "", Array.Empty<string>(), $"检测失败：{ex.Message}");
        }
    }

    public static string MapThinkingEffort(AiThinkingEffort effort) => effort switch
    {
        AiThinkingEffort.Low => "low",
        AiThinkingEffort.Medium => "medium",
        AiThinkingEffort.High => "high",
        AiThinkingEffort.XHigh => "xhigh",
        _ => "low"
    };

    public static async Task<string> RunTurnAsync(
        string? preferredModel,
        string userPrompt,
        byte[]? initialJpeg,
        IReadOnlyList<ToolDefinition> tools,
        Func<string, string, CancellationToken, Task<ToolExecutionResult>> executeToolAsync,
        Func<string, string, string> describeTool,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken ct,
        AiThinkingEffort thinkingEffort = AiThinkingEffort.Low,
        Action<string>? onThinking = null)
    {
        var cmd = FindCodexCommand()
            ?? throw new InvalidOperationException("未检测到本机 Codex，请先在设置中安装并登录 ChatGPT");

        using var session = new AppServerSession(cmd.Program, cmd.PrefixArgs);
        await session.InitializeAsync(ct);

        var accRes = await session.RequestAsync("account/read", new { refreshToken = false }, ct);
        bool loggedIn = accRes.TryGetProperty("account", out var acc) &&
                        acc.ValueKind == JsonValueKind.Object &&
                        acc.TryGetProperty("type", out var tEl) &&
                        string.Equals(tEl.GetString(), "chatgpt", StringComparison.OrdinalIgnoreCase);
        if (!loggedIn)
            throw new InvalidOperationException("请先在设置中登录 ChatGPT 账号");

        string cwd = Path.GetTempPath();
        var modelListRes = await session.RequestAsync("model/list", new { }, ct);
        string selectedModel = preferredModel?.Trim() ?? "";
        if (string.IsNullOrEmpty(selectedModel) &&
            modelListRes.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dataArr.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    string id = idEl.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        selectedModel = id;
                        break;
                    }
                }
            }
        }
        if (string.IsNullOrEmpty(selectedModel)) selectedModel = "gpt-5.4";

        // Disable user's own Codex MCP servers so only Windows-Island's tools run
        var disabledServers = new Dictionary<string, object>();
        try
        {
            var cfgRes = await session.RequestAsync("config/read", new { cwd }, ct);
            if (cfgRes.TryGetProperty("config", out var cfgObj) &&
                cfgObj.TryGetProperty("mcp_servers", out var mcpObj) &&
                mcpObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in mcpObj.EnumerateObject())
                    disabledServers[prop.Name] = new { enabled = false };
            }
        }
        catch { }

        var dynamicTools = new List<object>();
        foreach (var t in tools)
        {
            JsonElement schema;
            try { schema = JsonSerializer.Deserialize<JsonElement>(t.ParametersSchemaJson); }
            catch { schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}"""); }

            dynamicTools.Add(new
            {
                type = "function",
                name = t.Name,
                description = t.Description,
                inputSchema = schema
            });
        }

        var threadReq = new
        {
            model = selectedModel,
            modelProvider = "openai",
            ephemeral = true,
            cwd,
            sandbox = "read-only",
            approvalPolicy = "never",
            environments = Array.Empty<string>(),
            baseInstructions = tools.Count > 0
                ? ComputerUsePrompts.BuildToolAgentSystemPrompt(visionSupported: true, isCodex: true)
                : "你是 Windows 灵动岛桌面助手。切勿使用 shell/文件/其他代理工具，回答简洁清晰。",
            developerInstructions = "",
            dynamicTools,
            config = new { mcp_servers = disabledServers }
        };

        var started = await session.RequestAsync("thread/start", threadReq, ct);
        string threadId = started.GetProperty("thread").GetProperty("id").GetString()
            ?? throw new InvalidOperationException("ChatGPT 会话初始化失败");

        var inputItems = new List<object>();
        string? lastFrameHash = null;
        if (initialJpeg != null && initialJpeg.Length > 0)
        {
            string url = "data:image/jpeg;base64," + Convert.ToBase64String(initialJpeg);
            lastFrameHash = Convert.ToHexString(SHA256.HashData(initialJpeg));
            inputItems.Add(new { type = "image", url });
        }
        inputItems.Add(new { type = "text", text = userPrompt, text_elements = Array.Empty<object>() });

        var turnDone = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyBuilder = new StringBuilder();
        int stepCount = 0;
        const int unlimitedSteps = 0;
        string? lastSig = null;
        string? lastResDigest = null;
        int trueStagnationStreak = 0;
        string? activeTurnId = null;

        session.OnNotificationOrServerRequest = async (idRaw, method, p) =>
        {
            try
            {
                if ((method == "item/reasoning/summaryTextDelta" || method == "item/reasoning/textDelta") &&
                    p.TryGetProperty("delta", out var thinkEl) && thinkEl.ValueKind == JsonValueKind.String)
                {
                    string chunk = thinkEl.GetString() ?? "";
                    if (chunk.Length > 0) onThinking?.Invoke(chunk);
                    return;
                }

                if (method == "item/agentMessage/delta" &&
                    p.TryGetProperty("delta", out var dEl) && dEl.ValueKind == JsonValueKind.String)
                {
                    string chunk = dEl.GetString() ?? "";
                    if (chunk.Length > 0)
                    {
                        replyBuilder.Append(chunk);
                        onDelta(chunk);
                    }
                    return;
                }

                if (method == "item/completed" &&
                    p.TryGetProperty("item", out var itemObj) &&
                    itemObj.TryGetProperty("type", out var tProp) &&
                    string.Equals(tProp.GetString(), "agentMessage", StringComparison.OrdinalIgnoreCase) &&
                    itemObj.TryGetProperty("text", out var txtProp) &&
                    txtProp.ValueKind == JsonValueKind.String)
                {
                    if (replyBuilder.Length == 0)
                    {
                        string full = txtProp.GetString() ?? "";
                        replyBuilder.Append(full);
                        if (full.Length > 0) onDelta(full);
                    }
                    return;
                }

                if (method == "item/tool/call" && idRaw != null)
                {
                    string toolName = p.TryGetProperty("tool", out var tn) ? tn.GetString() ?? "" : "";
                    string argsJson = p.TryGetProperty("arguments", out var argEl) ? argEl.GetRawText() : "{}";

                    stepCount++;
                    string friendly = describeTool(toolName, argsJson);
                    onAgentStep(stepCount, unlimitedSteps, friendly, OpenSkyDesktopAgent.IsBuiltInDesktopTool(toolName));

                    var res = await executeToolAsync(toolName, argsJson, ct);
                    string sig = $"{toolName}:{argsJson}";
                    string digest = AntigravityCliClient.ComputeScreenDigest(res.AttachedJpegBytes, res.TextOutput);
                    trueStagnationStreak = AntigravityCliClient.UpdateStagnationStreak(
                        trueStagnationStreak, lastSig, sig, lastResDigest, digest);
                    lastSig = sig;
                    lastResDigest = digest;

                    if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationAbortThreshold)
                    {
                        session.SendRawResponse(idRaw, new
                        {
                            success = false,
                            contentItems = new[] { new { type = "inputText", text = "连续多次相同操作后界面均无变化，已自动暂停，请简洁汇报当前进度。" } }
                        });
                        return;
                    }

                    string textOut = string.IsNullOrWhiteSpace(res.TextOutput) ? "已执行" : res.TextOutput;
                    if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationNudgeThreshold)
                        textOut += "\n【纠偏提示】连续相同操作后画面无变化，请改用其他按钮/坐标/滚动或快捷键。";

                    var items = new List<object>
                    {
                        new { type = "inputText", text = textOut }
                    };

                    if (res.AttachedJpegBytes != null && res.AttachedJpegBytes.Length > 0)
                    {
                        string hash = Convert.ToHexString(SHA256.HashData(res.AttachedJpegBytes));
                        if (!string.Equals(hash, lastFrameHash, StringComparison.Ordinal))
                        {
                            lastFrameHash = hash;
                            items.Add(new { type = "inputImage", imageUrl = "data:image/jpeg;base64," + Convert.ToBase64String(res.AttachedJpegBytes) });
                        }
                    }

                    session.SendRawResponse(idRaw, new { success = !res.IsError, contentItems = items });
                    return;
                }

                if (method == "turn/completed")
                {
                    string status = p.TryGetProperty("turn", out var turnObj) &&
                                    turnObj.TryGetProperty("status", out var stEl)
                        ? stEl.GetString() ?? "completed"
                        : "completed";
                    if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        string err = p.TryGetProperty("turn", out var tObj) &&
                                     tObj.TryGetProperty("error", out var eObj) &&
                                     eObj.TryGetProperty("message", out var mEl)
                            ? mEl.GetString() ?? "ChatGPT 请求中断"
                            : "ChatGPT 请求中断";
                        turnDone.TrySetException(new InvalidOperationException(err));
                    }
                    else
                    {
                        turnDone.TrySetResult(replyBuilder.ToString().Trim());
                    }
                }
            }
            catch (Exception ex)
            {
                turnDone.TrySetException(ex);
            }
        };

        string mappedEffort = MapThinkingEffort(thinkingEffort);
        JsonElement turnStartRes;
        try
        {
            turnStartRes = await session.RequestAsync("turn/start", new
            {
                threadId,
                input = inputItems,
                effort = mappedEffort,
                serviceTierForTurn = "default"
            }, ct);
        }
        catch (InvalidOperationException) when (mappedEffort == "xhigh")
        {
            // Older Codex models cap at "high"; smoothly retry without failing the user's turn
            turnStartRes = await session.RequestAsync("turn/start", new
            {
                threadId,
                input = inputItems,
                effort = "high",
                serviceTierForTurn = "default"
            }, ct);
        }
        activeTurnId = turnStartRes.TryGetProperty("turn", out var tNode) && tNode.TryGetProperty("id", out var tid)
            ? tid.GetString()
            : null;

        using var reg = ct.Register(() =>
        {
            if (!string.IsNullOrEmpty(activeTurnId))
                _ = session.RequestAsync("turn/interrupt", new { threadId, turnId = activeTurnId }, CancellationToken.None);
            turnDone.TrySetCanceled(ct);
        });

        return await turnDone.Task;
    }

    private sealed class AppServerSession : IDisposable
    {
        private readonly Process _proc;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly object _writeLock = new();
        private int _seq;
        private volatile bool _closed;

        public Func<string?, string, JsonElement, Task>? OnNotificationOrServerRequest { get; set; }

        public AppServerSession(string program, string[] prefixArgs)
        {
            var psi = new ProcessStartInfo
            {
                FileName = program,
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false)
            };
            foreach (string a in prefixArgs) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("app-server");
            psi.ArgumentList.Add("--stdio");
            foreach (string flag in SafetyConfigFlags)
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(flag);
            }

            _proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动本机 Codex 进程");
            _ = DrainStderrAsync();
            _ = ReadStdoutLoopAsync();
        }

        public async Task<JsonElement> InitializeAsync(CancellationToken ct)
        {
            var res = await RequestAsync("initialize", new
            {
                clientInfo = new { name = "windows-island", title = "Windows Island", version = "5.0.0" },
                capabilities = new { experimentalApi = true }
            }, ct);
            SendLine(JsonSerializer.Serialize(new { method = "initialized", @params = new { } }));
            return res;
        }

        public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
        {
            if (_closed) throw new InvalidOperationException("Codex 连接已断开");
            int id = Interlocked.Increment(ref _seq);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            using var reg = timeoutCts.Token.Register(() =>
            {
                if (_pending.TryRemove(id, out var p))
                    p.TrySetException(ct.IsCancellationRequested
                        ? new OperationCanceledException(ct)
                        : new TimeoutException($"Codex 响应超时 ({method})"));
            });

            SendLine(JsonSerializer.Serialize(new { id, method, @params = parameters }));
            return await tcs.Task;
        }

        public void SendRawResponse(string idRaw, object result)
        {
            SendLine($"{{\"id\":{idRaw},\"result\":{JsonSerializer.Serialize(result)}}}");
        }

        private void SendLine(string json)
        {
            if (_closed) return;
            lock (_writeLock)
            {
                if (_closed) return;
                _proc.StandardInput.WriteLine(json);
                _proc.StandardInput.Flush();
            }
        }

        private async Task DrainStderrAsync()
        {
            try
            {
                char[] buf = new char[1024];
                while (!_closed)
                {
                    int n = await _proc.StandardError.ReadAsync(buf, 0, buf.Length);
                    if (n <= 0) break;
                }
            }
            catch { }
        }

        private async Task ReadStdoutLoopAsync()
        {
            try
            {
                while (!_closed)
                {
                    string? line = await _proc.StandardOutput.ReadLineAsync();
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); }
                    catch { continue; }

                    using (doc)
                    {
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) continue;

                        if (root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                        {
                            string method = mEl.GetString() ?? "";
                            string? idRaw = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null
                                ? idEl.GetRawText()
                                : null;
                            if (idRaw != null && method != "item/tool/call")
                            {
                                SendLine($"{{\"id\":{idRaw},\"error\":{{\"code\":-32601,\"message\":\"Unsupported\"}}}}");
                                continue;
                            }
                            JsonElement p = root.TryGetProperty("params", out var pEl)
                                ? pEl.Clone()
                                : JsonSerializer.Deserialize<JsonElement>("{}");
                            var handler = OnNotificationOrServerRequest;
                            if (handler != null) _ = Task.Run(() => handler(idRaw, method, p));
                        }
                        else if (root.TryGetProperty("id", out var respIdEl) && respIdEl.TryGetInt32(out int respId) &&
                                 _pending.TryRemove(respId, out var tcs))
                        {
                            if (root.TryGetProperty("error", out var errObj))
                            {
                                string msg = errObj.ValueKind == JsonValueKind.Object &&
                                             errObj.TryGetProperty("message", out var msgEl)
                                    ? msgEl.GetString() ?? "Codex 请求失败"
                                    : "Codex 请求失败";
                                tcs.TrySetException(new InvalidOperationException(msg));
                            }
                            else if (root.TryGetProperty("result", out var resEl))
                            {
                                tcs.TrySetResult(resEl.Clone());
                            }
                            else
                            {
                                tcs.TrySetResult(JsonSerializer.Deserialize<JsonElement>("{}"));
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                foreach (var kv in _pending)
                    if (_pending.TryRemove(kv.Key, out var tcs))
                        tcs.TrySetException(new InvalidOperationException("Codex 进程已退出"));
            }
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            try { _proc.StandardInput.Close(); } catch { }
            try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
            try { _proc.Dispose(); } catch { }
        }
    }
}
