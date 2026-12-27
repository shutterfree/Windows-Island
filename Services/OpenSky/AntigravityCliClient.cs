using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services.OpenSky;

public sealed record AntigravityModelInfo(string Id, string DisplayName);

public sealed record AntigravityCliStatus(
    bool Installed,
    string? ExePath,
    bool LoggedIn,
    IReadOnlyList<AntigravityModelInfo> Models,
    string StatusText);

public sealed record AntigravityStreamEvent(
    string? TextDelta = null,
    string? ResultText = null,
    string? ErrorMessage = null,
    string? ReportedModel = null,
    string? ToolName = null,
    string? ToolState = null,
    string? ThinkingDelta = null);

public sealed record AntigravityComputerUsePlan(
    bool Done,
    string Reply,
    string? OpenApp,
    string? OpenUrl,
    string? WebSearch,
    string? StepsArgsJson,
    string? Status = null,
    string? Browser = null);

public sealed record AntigravityAcpEvent(
    int? ResponseId = null,
    string? SessionId = null,
    string? TextDelta = null,
    string? ThinkingDelta = null,
    string? ToolTitle = null,
    string? StopReason = null,
    string? ErrorMessage = null,
    string? PermissionRequestIdRaw = null);

/// <summary>
/// Thin native wrapper around the user's local Antigravity CLI (`agy.exe`).
/// Uses strictly documented headless CLI flags (`--output-format stream-json`, `--model`,
/// `--disable-slash-commands`, `--sandbox`, `--print-timeout`, `--print`) and `agy models` / `agy acp --login`.
/// </summary>
public static class AntigravityCliClient
{
    public const string DefaultModelId = "gemini-4-neon-low";

    public static readonly (string Id, string Label)[] CuratedModels =
    {
        ("gemini-4-neon-low", "Gemini 4 Neon（推荐）"),
        ("gemini-4-neon-medium", "Gemini 4 Neon 中"),
        ("gemini-4-hydrogen-low", "Gemini 4 Hydrogen"),
        ("claude-sonnet-5-5-low", "Claude Sonnet 5.5"),
        ("claude-opus-5-5-low", "Claude Opus 5.5")
    };

    public static readonly (string FamilyId, string Label, string Badge, bool SupportsXHigh)[] CuratedModelFamilies =
    {
        ("gemini-4-neon", "Gemini 4 Neon", "推荐 · 看屏", true),
        ("gemini-4-hydrogen", "Gemini 4 Hydrogen", "快速 · 看屏", true),
        ("gemini-4-carbon", "Gemini 4 Carbon", "稳定 · 看屏", false),
        ("gemini-helium", "Gemini Helium", "轻量 · 看屏", true),
        ("claude-sonnet-5-5", "Claude 5.5 Sonnet", "编程 · 看屏", false),
        ("claude-opus-5-5", "Claude 5.5 Opus", "旗舰 · 看屏", false)
    };

    public static string ExtractBaseModelFamily(string? modelId)
    {
        string id = string.IsNullOrWhiteSpace(modelId) ? DefaultModelId : modelId.Trim();
        foreach (string suffix in new[] { "-xhigh", "-medium", "-high", "-low" })
        {
            if (id.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && id.Length > suffix.Length)
                return id[..^suffix.Length];
        }
        return id;
    }

    public static AiThinkingEffort? ExtractThinkingEffortFromModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        string id = modelId.Trim();
        if (id.EndsWith("-xhigh", StringComparison.OrdinalIgnoreCase)) return AiThinkingEffort.XHigh;
        if (id.EndsWith("-high", StringComparison.OrdinalIgnoreCase)) return AiThinkingEffort.High;
        if (id.EndsWith("-medium", StringComparison.OrdinalIgnoreCase)) return AiThinkingEffort.Medium;
        if (id.EndsWith("-low", StringComparison.OrdinalIgnoreCase)) return AiThinkingEffort.Low;
        return null;
    }

    public static bool SupportsXHighEffort(string? modelId)
    {
        string fam = ExtractBaseModelFamily(modelId).ToLowerInvariant();
        return fam is "gemini-4-neon" or "gemini-4-hydrogen" or "gemini-helium";
    }

    public static bool SupportsThinkingSuffix(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return true;
        string trimmed = modelId.Trim().ToLowerInvariant();
        if (trimmed.Contains("orchestrator", StringComparison.Ordinal)) return false;
        if (ExtractThinkingEffortFromModelId(trimmed).HasValue) return true;
        return CuratedModelFamilies.Any(f => f.FamilyId.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static string ApplyThinkingEffort(string? modelId, AiThinkingEffort effort)
    {
        string id = string.IsNullOrWhiteSpace(modelId) ? DefaultModelId : modelId.Trim();
        if (!SupportsThinkingSuffix(id)) return id;

        string family = ExtractBaseModelFamily(id);
        string suffix = effort switch
        {
            AiThinkingEffort.Low => "-low",
            AiThinkingEffort.Medium => "-medium",
            AiThinkingEffort.High => "-high",
            AiThinkingEffort.XHigh => SupportsXHighEffort(family) ? "-xhigh" : "-high",
            _ => "-low"
        };
        return family + suffix;
    }

    public static string FormatFamilyDisplayName(string? modelId)
    {
        string fam = ExtractBaseModelFamily(modelId).ToLowerInvariant();
        return fam switch
        {
            "gemini-4-neon" => "Gemini 4 Neon",
            "gemini-4-hydrogen" => "Gemini 4 Hydrogen",
            "gemini-4-carbon" => "Gemini 4 Carbon",
            "gemini-helium" => "Gemini Helium",
            "claude-sonnet-5-5" => "Claude 5.5 Sonnet",
            "claude-opus-5-5" => "Claude 5.5 Opus",
            "gemini-pro-orchestrator-neon" => "Orchestrator Neon",
            "gemini-pro-orchestrator" => "Orchestrator Carbon",
            _ => FormatFriendlyModelName(modelId)
        };
    }

    public static string? FindAgyExecutable()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var candidates = new List<string>
        {
            Path.Combine(localAppData, "agy", "bin", "agy.exe"),
            Path.Combine(home, ".local", "bin", "agy.exe"),
            Path.Combine(localAppData, "Programs", "Antigravity", "bin", "agy.exe")
        };

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = dir.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            candidates.Add(Path.Combine(trimmed, "agy.exe"));
            candidates.Add(Path.Combine(trimmed, "agy.cmd"));
        }

        foreach (string c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    public static bool LaunchLogin()
    {
        string? exe = FindAgyExecutable();
        if (string.IsNullOrEmpty(exe)) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "acp --login",
                UseShellExecute = true
            };
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    public static string FormatFriendlyModelName(string? modelId)
    {
        string id = string.IsNullOrWhiteSpace(modelId) ? DefaultModelId : modelId.Trim();
        return id.ToLowerInvariant() switch
        {
            "gemini-4-neon-low" => "Gemini 4 Neon",
            "gemini-4-neon-medium" => "Gemini 4 Neon (中)",
            "gemini-4-neon-high" => "Gemini 4 Neon (高)",
            "gemini-4-neon-xhigh" => "Gemini 4 Neon (超高)",
            "gemini-4-hydrogen-low" => "Gemini 4 Hydrogen",
            "gemini-4-hydrogen-medium" => "Gemini 4 Hydrogen (中)",
            "gemini-4-hydrogen-high" => "Gemini 4 Hydrogen (高)",
            "gemini-4-hydrogen-xhigh" => "Gemini 4 Hydrogen (超高)",
            "gemini-4-carbon-low" => "Gemini 4 Carbon",
            "gemini-4-carbon-medium" => "Gemini 4 Carbon (中)",
            "gemini-4-carbon-high" => "Gemini 4 Carbon (高)",
            "gemini-helium-low" => "Gemini Helium",
            "gemini-helium-medium" => "Gemini Helium (中)",
            "gemini-helium-high" => "Gemini Helium (高)",
            "gemini-helium-xhigh" => "Gemini Helium (超高)",
            "claude-sonnet-5-5-low" => "Claude 5.5 Sonnet",
            "claude-sonnet-5-5-medium" => "Claude 5.5 Sonnet (中)",
            "claude-sonnet-5-5-high" => "Claude 5.5 Sonnet (高)",
            "claude-opus-5-5-low" => "Claude 5.5 Opus",
            "claude-opus-5-5-medium" => "Claude 5.5 Opus (中)",
            "claude-opus-5-5-high" => "Claude 5.5 Opus (高)",
            _ => id
        };
    }

    public static IReadOnlyList<AntigravityModelInfo> ParseModelsOutput(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return Array.Empty<AntigravityModelInfo>();

        var result = new List<AntigravityModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawLine in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (line.StartsWith("Fetching ", StringComparison.OrdinalIgnoreCase)) continue;

            string id;
            string display;
            int tabIdx = line.IndexOf('\t');
            if (tabIdx > 0)
            {
                id = line[..tabIdx].Trim();
                display = line[(tabIdx + 1)..].Trim();
            }
            else
            {
                int spIdx = line.IndexOf(' ');
                id = spIdx > 0 ? line[..spIdx].Trim() : line;
                display = spIdx > 0 ? line[(spIdx + 1)..].Trim() : id;
            }

            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            result.Add(new AntigravityModelInfo(id, string.IsNullOrWhiteSpace(display) ? FormatFriendlyModelName(id) : display));
        }
        return result;
    }

    public static async Task<AntigravityCliStatus> CheckStatusAsync(CancellationToken ct = default)
    {
        string? exe = FindAgyExecutable();
        if (string.IsNullOrEmpty(exe))
            return new AntigravityCliStatus(false, null, false, Array.Empty<AntigravityModelInfo>(), "未检测到本机反重力 CLI（agy.exe）");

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
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            psi.ArgumentList.Add("models");

            proc = Process.Start(psi);
            if (proc == null)
                return new AntigravityCliStatus(true, exe, false, Array.Empty<AntigravityModelInfo>(), "无法启动本机反重力 CLI");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(outTask, errTask);
            try { await proc.WaitForExitAsync(timeoutCts.Token); } catch { }

            var models = ParseModelsOutput(outTask.Result);
            if (proc.ExitCode == 0 && models.Count > 0)
            {
                return new AntigravityCliStatus(
                    true, exe, true, models,
                    $"已连接本机反重力（可用 {models.Count} 个模型，免 API Key）");
            }

            string errHint = ExtractAgyErrorSummary(errTask.Result);
            return new AntigravityCliStatus(
                true, exe, false, Array.Empty<AntigravityModelInfo>(),
                string.IsNullOrEmpty(errHint)
                    ? "已检测到本机反重力，点「登录反重力」完成授权"
                    : $"未就绪：{errHint}");
        }
        catch (Exception ex)
        {
            return new AntigravityCliStatus(true, exe, false, Array.Empty<AntigravityModelInfo>(), $"检测超时：{ex.Message}");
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

    public static AntigravityStreamEvent ParseStreamJsonLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
            return new AntigravityStreamEvent();

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string evType = root.TryGetProperty("event", out var evEl) && evEl.ValueKind == JsonValueKind.String
                ? evEl.GetString() ?? ""
                : "";

            if (evType == "init" && root.TryGetProperty("init", out var initObj) && initObj.ValueKind == JsonValueKind.Object)
            {
                string? model = initObj.TryGetProperty("model", out var mEl) && mEl.ValueKind == JsonValueKind.String
                    ? mEl.GetString()?.Trim()
                    : null;
                return new AntigravityStreamEvent(ReportedModel: model);
            }

            if (evType == "step_update" && root.TryGetProperty("step_update", out var stepObj) && stepObj.ValueKind == JsonValueKind.Object)
            {
                string stepType = stepObj.TryGetProperty("step_type", out var stEl) && stEl.ValueKind == JsonValueKind.String
                    ? stEl.GetString() ?? ""
                    : "";
                string state = stepObj.TryGetProperty("state", out var stateEl) && stateEl.ValueKind == JsonValueKind.String
                    ? stateEl.GetString() ?? ""
                    : "";

                if (stepType == "agent_response" &&
                    stepObj.TryGetProperty("text_delta", out var deltaEl) &&
                    deltaEl.ValueKind == JsonValueKind.String)
                {
                    return new AntigravityStreamEvent(TextDelta: deltaEl.GetString());
                }

                if ((stepType.Contains("think", StringComparison.OrdinalIgnoreCase) ||
                     stepType.Contains("thought", StringComparison.OrdinalIgnoreCase) ||
                     stepType.Contains("reason", StringComparison.OrdinalIgnoreCase)) &&
                    stepObj.TryGetProperty("text_delta", out var thinkEl) &&
                    thinkEl.ValueKind == JsonValueKind.String)
                {
                    return new AntigravityStreamEvent(ThinkingDelta: thinkEl.GetString());
                }

                if (stepType == "tool")
                {
                    string? toolName = stepObj.TryGetProperty("tool_name", out var tnEl) && tnEl.ValueKind == JsonValueKind.String
                        ? tnEl.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(toolName))
                        return new AntigravityStreamEvent(ToolName: toolName, ToolState: state);
                }
            }

            if (evType == "result" && root.TryGetProperty("result", out var resObj) && resObj.ValueKind == JsonValueKind.Object)
            {
                string status = resObj.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.String
                    ? sEl.GetString() ?? ""
                    : "";
                string? resp = resObj.TryGetProperty("response", out var rEl) && rEl.ValueKind == JsonValueKind.String
                    ? rEl.GetString()
                    : null;
                string? err = resObj.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String
                    ? eEl.GetString()
                    : null;

                if (status.Equals("ERROR", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(err))
                    return new AntigravityStreamEvent(ResultText: resp, ErrorMessage: FriendlyAgyError(err ?? "反重力执行失败"));

                return new AntigravityStreamEvent(ResultText: resp);
            }
        }
        catch { }

        return new AntigravityStreamEvent();
    }

    public static string ExtractAgyErrorSummary(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "";
        foreach (string rawLine in stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            string line = rawLine.Trim();
            if (line.StartsWith("AGY_ERROR:", StringComparison.OrdinalIgnoreCase))
            {
                string json = line["AGY_ERROR:".Length..].Trim();
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("short_error", out var se) && se.ValueKind == JsonValueKind.String)
                        return FriendlyAgyError(se.GetString() ?? "");
                }
                catch { }
            }
        }

        string cleaned = stderr.Trim();
        if (cleaned.Length > 180) cleaned = cleaned[..180] + "…";
        return FriendlyAgyError(cleaned);
    }

    private static string FriendlyAgyError(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "反重力调用失败";
        if (raw.Contains("usage limit", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("quota", StringComparison.OrdinalIgnoreCase))
            return "当前反重力模型额度已达上限，请切换其他模型（如 Gemini 4 Neon）";
        if (raw.Contains("print timeout", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("DEADLINE_EXCEEDED", StringComparison.OrdinalIgnoreCase))
            return "反重力响应超时，请重试或换更快的模型";
        if (raw.Contains("UNAUTHENTICATED", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("login", StringComparison.OrdinalIgnoreCase))
            return "本机反重力未登录，请前往「设置 → AI → 反重力」完成登录";
        return raw;
    }

    private static string DescribeAgyTool(string toolName) => toolName.ToLowerInvariant() switch
    {
        "read_file" or "view_file" => "查看截图",
        "search_web" => "联网搜索",
        "read_url_content" => "读取网页",
        _ => $"使用 {toolName}"
    };

    public static AntigravityAcpEvent ParseAcpJsonLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
            return new AntigravityAcpEvent();

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            string method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
                ? mEl.GetString() ?? ""
                : "";

            // Server -> client permission prompt: return raw id so caller cancels immediately instead of blocking
            if (method == "session/request_permission" && root.TryGetProperty("id", out var permIdEl))
                return new AntigravityAcpEvent(PermissionRequestIdRaw: permIdEl.GetRawText());

            if (method == "session/update" &&
                root.TryGetProperty("params", out var pObj) && pObj.ValueKind == JsonValueKind.Object &&
                pObj.TryGetProperty("update", out var uObj) && uObj.ValueKind == JsonValueKind.Object)
            {
                string kind = uObj.TryGetProperty("sessionUpdate", out var suEl) && suEl.ValueKind == JsonValueKind.String
                    ? suEl.GetString() ?? ""
                    : "";

                if (kind == "agent_message_chunk" &&
                    uObj.TryGetProperty("content", out var cObj) && cObj.ValueKind == JsonValueKind.Object &&
                    cObj.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
                {
                    return new AntigravityAcpEvent(TextDelta: txtEl.GetString());
                }

                if (kind == "agent_thought_chunk" &&
                    uObj.TryGetProperty("content", out var tcObj) && tcObj.ValueKind == JsonValueKind.Object &&
                    tcObj.TryGetProperty("text", out var thEl) && thEl.ValueKind == JsonValueKind.String)
                {
                    return new AntigravityAcpEvent(ThinkingDelta: thEl.GetString());
                }

                if (kind is "tool_call" or "tool_call_update")
                {
                    string? title = uObj.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                        ? tEl.GetString()
                        : (uObj.TryGetProperty("toolCallId", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null);
                    if (!string.IsNullOrWhiteSpace(title))
                        return new AntigravityAcpEvent(ToolTitle: title);
                }

                return new AntigravityAcpEvent();
            }

            if (root.TryGetProperty("id", out var respIdEl) && respIdEl.TryGetInt32(out int respId))
            {
                if (root.TryGetProperty("error", out var errObj) && errObj.ValueKind == JsonValueKind.Object)
                {
                    string msg = errObj.TryGetProperty("message", out var emEl) && emEl.ValueKind == JsonValueKind.String
                        ? emEl.GetString() ?? "反重力执行失败"
                        : "反重力执行失败";
                    return new AntigravityAcpEvent(ResponseId: respId, ErrorMessage: FriendlyAgyError(msg));
                }

                if (root.TryGetProperty("result", out var resObj) && resObj.ValueKind == JsonValueKind.Object)
                {
                    string? sid = resObj.TryGetProperty("sessionId", out var sEl) && sEl.ValueKind == JsonValueKind.String
                        ? sEl.GetString()
                        : null;
                    string? stop = resObj.TryGetProperty("stopReason", out var srEl) && srEl.ValueKind == JsonValueKind.String
                        ? srEl.GetString()
                        : null;
                    return new AntigravityAcpEvent(ResponseId: respId, SessionId: sid, StopReason: stop);
                }

                return new AntigravityAcpEvent(ResponseId: respId);
            }
        }
        catch { }

        return new AntigravityAcpEvent();
    }

    // ==================== Persistent Warm ACP Daemon (Eliminates ~6.5s cold start + extra read_file round-trip) ====================
    private static readonly SemaphoreSlim AcpGate = new(1, 1);
    private static Process? _acpProc;
    private static StreamWriter? _acpWriter;
    private static StreamReader? _acpReader;
    private static string? _acpWorkDir;
    private static string? _acpStandbySessionId;
    private static int _acpNextId = 10;
    private static long _acpLastUsedTicks;
    private static Timer? _acpIdleTimer;
    private static readonly object AcpTimerLock = new();

    public static void PrewarmAsync(string? preferredModelId = null)
    {
        if (string.IsNullOrEmpty(FindAgyExecutable())) return;
        _ = Task.Run(async () =>
        {
            if (!await AcpGate.WaitAsync(0)) return;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
                if (!await EnsureAcpProcessLockedAsync(cts.Token)) return;
                if (string.IsNullOrEmpty(_acpStandbySessionId))
                    _acpStandbySessionId = await CreateAcpSessionLockedAsync(cts.Token);
                if (!string.IsNullOrEmpty(_acpStandbySessionId) && !string.IsNullOrWhiteSpace(preferredModelId))
                    await SetAcpModelLockedAsync(_acpStandbySessionId, preferredModelId.Trim(), cts.Token);
                TouchAcpIdleTimer();
            }
            catch { }
            finally
            {
                AcpGate.Release();
            }
        });
    }

    public static void DisposeWarmSession()
    {
        lock (AcpTimerLock)
        {
            try { _acpIdleTimer?.Dispose(); } catch { }
            _acpIdleTimer = null;
        }
        bool taken = AcpGate.Wait(400);
        try { ResetAcpProcessLocked(); }
        finally { if (taken) AcpGate.Release(); }
    }

    private static void TouchAcpIdleTimer()
    {
        Volatile.Write(ref _acpLastUsedTicks, Environment.TickCount64);
        lock (AcpTimerLock)
        {
            _acpIdleTimer ??= new Timer(_ =>
            {
                if (Environment.TickCount64 - Volatile.Read(ref _acpLastUsedTicks) < 240_000) return;
                if (!AcpGate.Wait(0)) return;
                try
                {
                    if (Environment.TickCount64 - Volatile.Read(ref _acpLastUsedTicks) >= 240_000)
                        ResetAcpProcessLocked();
                }
                finally { AcpGate.Release(); }
            }, null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
        }
    }

    private static void ResetAcpProcessLocked()
    {
        _acpStandbySessionId = null;
        try { _acpWriter?.Dispose(); } catch { }
        try { _acpReader?.Dispose(); } catch { }
        if (_acpProc != null)
        {
            try { if (!_acpProc.HasExited) _acpProc.Kill(entireProcessTree: true); } catch { }
            try { _acpProc.Dispose(); } catch { }
        }
        _acpWriter = null;
        _acpReader = null;
        _acpProc = null;
        if (!string.IsNullOrEmpty(_acpWorkDir))
        {
            string dir = _acpWorkDir;
            _acpWorkDir = null;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static async Task<bool> EnsureAcpProcessLockedAsync(CancellationToken ct)
    {
        if (_acpProc != null && !_acpProc.HasExited && _acpWriter != null && _acpReader != null)
            return true;

        ResetAcpProcessLocked();
        string? exe = FindAgyExecutable();
        if (string.IsNullOrEmpty(exe)) return false;

        string workDir = Path.Combine(Path.GetTempPath(), $"island_agy_acp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        _acpWorkDir = workDir;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        psi.ArgumentList.Add("acp");
        psi.ArgumentList.Add("--stdio");
        psi.ArgumentList.Add("--sandbox");
        psi.ArgumentList.Add("--include-default-customizations=false");

        var proc = Process.Start(psi);
        if (proc == null)
        {
            ResetAcpProcessLocked();
            return false;
        }

        _acpProc = proc;
        _acpWriter = proc.StandardInput;
        _acpWriter.AutoFlush = true;
        _acpReader = proc.StandardOutput;

        // Drain stderr so child never deadlocks on pipe fill
        _ = Task.Run(async () =>
        {
            try
            {
                char[] buf = new char[1024];
                while (await proc.StandardError.ReadAsync(buf, 0, buf.Length) > 0) { }
            }
            catch { }
        });

        int initId = Interlocked.Increment(ref _acpNextId);
        await WriteAcpRpcLockedAsync(new
        {
            jsonrpc = "2.0",
            id = initId,
            method = "initialize",
            @params = new { protocolVersion = 1, clientCapabilities = new { } }
        }, ct);

        using var initTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        initTimeout.CancelAfter(TimeSpan.FromSeconds(12));
        var initResp = await ReadUntilResponseLockedAsync(initId, null, null, null, initTimeout.Token);
        if (initResp == null || !string.IsNullOrEmpty(initResp.ErrorMessage))
        {
            ResetAcpProcessLocked();
            return false;
        }
        return true;
    }

    private static async Task<string?> CreateAcpSessionLockedAsync(CancellationToken ct)
    {
        if (_acpWriter == null || _acpReader == null || string.IsNullOrEmpty(_acpWorkDir)) return null;
        int reqId = Interlocked.Increment(ref _acpNextId);
        await WriteAcpRpcLockedAsync(new
        {
            jsonrpc = "2.0",
            id = reqId,
            method = "session/new",
            @params = new { cwd = _acpWorkDir, mcpServers = Array.Empty<object>() }
        }, ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        var resp = await ReadUntilResponseLockedAsync(reqId, null, null, null, timeout.Token);
        return resp != null && string.IsNullOrEmpty(resp.ErrorMessage) ? resp.SessionId : null;
    }

    private static async Task SetAcpModelLockedAsync(string sessionId, string modelId, CancellationToken ct)
    {
        if (_acpWriter == null || _acpReader == null || string.IsNullOrWhiteSpace(modelId)) return;
        int reqId = Interlocked.Increment(ref _acpNextId);
        await WriteAcpRpcLockedAsync(new
        {
            jsonrpc = "2.0",
            id = reqId,
            method = "session/set_model",
            @params = new { sessionId, modelId }
        }, ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        _ = await ReadUntilResponseLockedAsync(reqId, null, null, null, timeout.Token);
    }

    private static async Task WriteAcpRpcLockedAsync(object payload, CancellationToken ct)
    {
        if (_acpWriter == null) throw new InvalidOperationException("ACP writer unavailable");
        string json = JsonSerializer.Serialize(payload);
        await _acpWriter.WriteLineAsync(json.AsMemory(), ct);
    }

    private static async Task<AntigravityAcpEvent?> ReadUntilResponseLockedAsync(
        int targetId,
        Action<string>? onDelta,
        Action<string>? onThinking,
        Action<string>? onToolTitle,
        CancellationToken ct)
    {
        if (_acpReader == null) return null;
        while (!ct.IsCancellationRequested)
        {
            string? line = await _acpReader.ReadLineAsync(ct);
            if (line == null) return null;

            var ev = ParseAcpJsonLine(line);
            if (!string.IsNullOrEmpty(ev.PermissionRequestIdRaw) && _acpWriter != null)
            {
                // Auto-cancel any unexpected tool permission request so headless turns never stall
                try
                {
                    await _acpWriter.WriteLineAsync(
                        $"{{\"jsonrpc\":\"2.0\",\"id\":{ev.PermissionRequestIdRaw},\"result\":{{\"outcome\":{{\"outcome\":\"cancelled\"}}}}}}".AsMemory(),
                        ct);
                }
                catch { }
                continue;
            }

            if (!string.IsNullOrEmpty(ev.ThinkingDelta))
                onThinking?.Invoke(ev.ThinkingDelta);

            if (!string.IsNullOrEmpty(ev.TextDelta))
                onDelta?.Invoke(ev.TextDelta);

            if (!string.IsNullOrEmpty(ev.ToolTitle))
                onToolTitle?.Invoke(ev.ToolTitle);

            if (ev.ResponseId == targetId)
                return ev;
        }
        return null;
    }

    private static async Task<(bool TransportOk, string SessionId, string Text, string? Error)> RunAcpPromptAsync(
        string modelId,
        string? existingSessionId,
        string promptText,
        byte[]? jpegImageBytes,
        Action<string>? onDelta,
        Action<string>? onThinking,
        Action<string>? onToolTitle,
        int timeoutSec,
        CancellationToken ct)
    {
        await AcpGate.WaitAsync(ct);
        string activeSessionId = existingSessionId ?? "";
        try
        {
            if (!await EnsureAcpProcessLockedAsync(ct))
                return (false, "", "", null);

            if (string.IsNullOrEmpty(activeSessionId))
            {
                if (!string.IsNullOrEmpty(_acpStandbySessionId))
                {
                    activeSessionId = _acpStandbySessionId;
                    _acpStandbySessionId = null;
                }
                else
                {
                    activeSessionId = await CreateAcpSessionLockedAsync(ct) ?? "";
                }
                if (string.IsNullOrEmpty(activeSessionId))
                {
                    ResetAcpProcessLocked();
                    return (false, "", "", null);
                }
                await SetAcpModelLockedAsync(activeSessionId, modelId, ct);
            }

            var promptParts = new List<object>(2);
            if (jpegImageBytes != null && jpegImageBytes.Length > 0)
            {
                promptParts.Add(new
                {
                    type = "image",
                    mimeType = "image/jpeg",
                    data = Convert.ToBase64String(jpegImageBytes)
                });
            }
            promptParts.Add(new { type = "text", text = promptText });

            int reqId = Interlocked.Increment(ref _acpNextId);
            await WriteAcpRpcLockedAsync(new
            {
                jsonrpc = "2.0",
                id = reqId,
                method = "session/prompt",
                @params = new { sessionId = activeSessionId, prompt = promptParts }
            }, ct);

            var acc = new StringBuilder();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));

            using var cancelReg = ct.Register(() =>
            {
                try
                {
                    _acpWriter?.WriteLine($"{{\"jsonrpc\":\"2.0\",\"method\":\"session/cancel\",\"params\":{{\"sessionId\":{JsonSerializer.Serialize(activeSessionId)}}}}}");
                }
                catch { }
            });

            AntigravityAcpEvent? resp;
            try
            {
                resp = await ReadUntilResponseLockedAsync(
                    reqId,
                    chunk => { acc.Append(chunk); onDelta?.Invoke(chunk); },
                    onThinking,
                    onToolTitle,
                    timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                // Kill ACP worker if cancelled or timed out so next turn starts cleanly without trailing chunks
                ResetAcpProcessLocked();
                if (ct.IsCancellationRequested) throw;
                throw new TimeoutException("反重力响应超时，请重试或切换到更快的模型");
            }

            if (resp == null)
            {
                ResetAcpProcessLocked();
                return (false, "", acc.ToString(), null);
            }

            TouchAcpIdleTimer();
            if (!string.IsNullOrEmpty(resp.ErrorMessage))
                return (true, activeSessionId, acc.ToString(), resp.ErrorMessage);

            return (true, activeSessionId, acc.ToString(), null);
        }
        finally
        {
            AcpGate.Release();
        }
    }

    public static async Task<string> RunTurnAsync(
        string modelId,
        string userPrompt,
        IReadOnlyList<AiChatMessage>? recentHistory,
        byte[]? jpegImageBytes,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken ct,
        Action<string>? onThinking = null)
    {
        string exe = FindAgyExecutable()
            ?? throw new InvalidOperationException("未检测到本机反重力 CLI（agy.exe），请先安装或切换其他模型");

        string effectiveModel = string.IsNullOrWhiteSpace(modelId) ? DefaultModelId : modelId.Trim();

        // Fast path: persistent warm `agy acp --stdio` with inline JPEG vision (eliminates ~6.5s cold start + read_file round-trip!)
        bool emittedAny = false;
        int toolStep = 0;
        string acpPrompt = BuildPromptWithContext(userPrompt, recentHistory, imagePath: null, inlineImageAttached: jpegImageBytes != null && jpegImageBytes.Length > 0);
        var (ok, _, acpText, acpErr) = await RunAcpPromptAsync(
            effectiveModel,
            existingSessionId: null,
            acpPrompt,
            jpegImageBytes,
            onDelta: chunk => { emittedAny = true; onDelta(chunk); },
            onThinking: onThinking,
            onToolTitle: title =>
            {
                toolStep++;
                onAgentStep(toolStep, 8, OpenSkyDesktopAgent.FormatConciseStatus(title), false);
            },
            timeoutSec: 150,
            ct: ct);

        if (ok)
        {
            // Quietly prepare the next standby ACP session in background so subsequent turns have 0ms init
            PrewarmAsync(effectiveModel);
            string output = acpText.Trim();
            if (!string.IsNullOrEmpty(acpErr))
            {
                if (string.IsNullOrEmpty(output))
                    throw new InvalidOperationException(acpErr);
                return output + $"\n\n（{acpErr}）";
            }
            return output;
        }

        // Transparent fallback to single-shot `--print` if ACP failed before emitting text
        if (emittedAny) return acpText.Trim();
        return await RunTurnViaPrintAsync(exe, effectiveModel, userPrompt, recentHistory, jpegImageBytes, onDelta, onAgentStep, ct, onThinking);
    }

    private static async Task<string> RunTurnViaPrintAsync(
        string exe,
        string effectiveModel,
        string userPrompt,
        IReadOnlyList<AiChatMessage>? recentHistory,
        byte[]? jpegImageBytes,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken ct,
        Action<string>? onThinking = null)
    {
        string turnDir = Path.Combine(Path.GetTempPath(), $"island_agy_{Guid.NewGuid():N}");
        Process? proc = null;

        try
        {
            Directory.CreateDirectory(turnDir);
            string? imagePath = null;
            if (jpegImageBytes != null && jpegImageBytes.Length > 0)
            {
                imagePath = Path.Combine(turnDir, "screen.jpg");
                await File.WriteAllBytesAsync(imagePath, jpegImageBytes, ct);
                ConfigService.TryRestrictFileAclToCurrentUser(imagePath);
            }

            string fullPrompt = BuildPromptWithContext(userPrompt, recentHistory, imagePath);

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = turnDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };

            psi.ArgumentList.Add("--output-format");
            psi.ArgumentList.Add("stream-json");
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(effectiveModel);
            psi.ArgumentList.Add("--disable-slash-commands");
            psi.ArgumentList.Add("--sandbox");
            psi.ArgumentList.Add("--print-timeout");
            psi.ArgumentList.Add("150s");
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add(fullPrompt);

            proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动本机反重力进程");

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

            var streamed = new StringBuilder();
            string? finalResult = null;
            string? streamError = null;
            int toolStep = 0;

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

                if (!string.IsNullOrEmpty(ev.ToolName) &&
                    string.Equals(ev.ToolState, "ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    toolStep++;
                    onAgentStep(toolStep, 8, DescribeAgyTool(ev.ToolName), false);
                }

                if (!string.IsNullOrEmpty(ev.ThinkingDelta))
                    onThinking?.Invoke(ev.ThinkingDelta);

                if (!string.IsNullOrEmpty(ev.TextDelta))
                {
                    streamed.Append(ev.TextDelta);
                    onDelta(ev.TextDelta);
                }

                if (!string.IsNullOrEmpty(ev.ResultText))
                    finalResult = ev.ResultText;
            }

            try { await proc.WaitForExitAsync(ct); } catch { }
            try { await Task.WhenAny(stderrTask, Task.Delay(300)); } catch { }

            string output = streamed.ToString().Trim();
            if (string.IsNullOrEmpty(output) && !string.IsNullOrEmpty(finalResult))
            {
                output = finalResult.Trim();
                if (!string.IsNullOrEmpty(output)) onDelta(output);
            }

            if (!string.IsNullOrEmpty(streamError))
            {
                if (string.IsNullOrEmpty(output))
                    throw new InvalidOperationException(streamError);
                return output + $"\n\n（{streamError}）";
            }

            if (string.IsNullOrEmpty(output) && proc.ExitCode != 0)
            {
                string err;
                lock (stderrTail) err = ExtractAgyErrorSummary(stderrTail.ToString());
                throw new InvalidOperationException(string.IsNullOrEmpty(err)
                    ? $"本机反重力退出（代码 {proc.ExitCode}），请确认登录状态或模型额度"
                    : err);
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
            try { if (Directory.Exists(turnDir)) Directory.Delete(turnDir, recursive: true); } catch { }
        }
    }

    private static string BuildPromptWithContext(
        string userPrompt,
        IReadOnlyList<AiChatMessage>? recentHistory,
        string? imagePath,
        bool inlineImageAttached = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是 Windows 灵动岛里的桌面助手。回答简洁清晰、直击重点，适合紧凑浮窗阅读。除非用户明确要求，不要调用工具、不要运行终端命令或修改本机文件。");

        if (recentHistory != null && recentHistory.Count > 0)
        {
            var tail = recentHistory
                .Where(m => m.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(m.Text))
                .TakeLast(6)
                .ToList();
            if (tail.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("最近对话参考：");
                foreach (var m in tail)
                {
                    string role = m.Role == "user" ? "用户" : "助手";
                    string txt = m.Text.Trim();
                    if (txt.Length > 320) txt = txt[..320] + "…";
                    sb.AppendLine($"{role}：{txt}");
                }
            }
        }

        sb.AppendLine();
        if (inlineImageAttached)
        {
            sb.AppendLine("用户已直接附带当前屏幕截图（无需调用任何读文件工具），请直接看图简洁回答下面问题：");
        }
        else if (!string.IsNullOrEmpty(imagePath))
        {
            sb.AppendLine($"用户附带了一张当前屏幕截图，文件路径为：{imagePath}");
            sb.AppendLine("请先使用 read_file 查看该截图，再直接回答下面问题（不要执行终端命令）：");
        }
        sb.Append(userPrompt.Trim());
        return sb.ToString();
    }

    private const string ComputerUseSchemaJson = """
    {
      "type": "object",
      "required": ["done", "reply", "steps"],
      "properties": {
        "done": { "type": "boolean" },
        "status": { "type": "string", "description": "6-14字简短中文说明当前正在干什么，如：用Edge打开GitHub、点击我的仓库、输入关键词" },
        "reply": { "type": "string" },
        "browser": { "type": "string", "description": "可选浏览器名称：edge / chrome / firefox，可与 open_url 或 web_search 搭配" },
        "open_app": { "type": "string" },
        "open_url": { "type": "string" },
        "web_search": { "type": "string" },
        "steps": {
          "type": "array",
          "items": {
            "type": "object",
            "required": ["action", "effect"],
            "properties": {
              "action": { "type": "string", "enum": ["open", "move", "click", "double_click", "right_click", "click_control", "scroll", "press", "type", "label", "box", "wait"] },
              "effect": { "type": "string", "enum": ["none", "pay", "delete", "run", "send", "move", "agree"] },
              "control_ref": { "type": "string" },
              "x": { "type": "number" },
              "y": { "type": "number" },
              "w": { "type": "number" },
              "h": { "type": "number" },
              "text": { "type": "string" },
              "dy": { "type": "integer" }
            }
          }
        }
      }
    }
    """;

    public static AntigravityComputerUsePlan? ParseComputerUsePlan(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        string trimmed = rawText.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNl = trimmed.IndexOf('\n');
            if (firstNl > 0) trimmed = trimmed[(firstNl + 1)..];
            int lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence > 0) trimmed = trimmed[..lastFence];
            trimmed = trimmed.Trim();
        }

        int objStart = trimmed.IndexOf('{');
        int objEnd = trimmed.LastIndexOf('}');
        if (objStart < 0 || objEnd <= objStart) return null;
        string json = trimmed[objStart..(objEnd + 1)];

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            bool done = root.TryGetProperty("done", out var dEl) && dEl.ValueKind == JsonValueKind.True;
            string reply = root.TryGetProperty("reply", out var rEl) && rEl.ValueKind == JsonValueKind.String
                ? (rEl.GetString() ?? "").Trim()
                : "";
            string? status = root.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(stEl.GetString())
                ? OpenSkyDesktopAgent.FormatConciseStatus(stEl.GetString(), 18) : null;
            string? browser = root.TryGetProperty("browser", out var brEl) && brEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(brEl.GetString())
                ? brEl.GetString()!.Trim() : null;
            string? openApp = root.TryGetProperty("open_app", out var oa) && oa.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(oa.GetString())
                ? oa.GetString()!.Trim() : null;
            string? openUrl = root.TryGetProperty("open_url", out var ou) && ou.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ou.GetString())
                ? ou.GetString()!.Trim() : null;
            string? webSearch = root.TryGetProperty("web_search", out var ws) && ws.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ws.GetString())
                ? ws.GetString()!.Trim() : null;

            string? stepsArgsJson = null;
            if (root.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array && stepsEl.GetArrayLength() > 0)
                stepsArgsJson = $"{{\"steps\":{stepsEl.GetRawText()}}}";

            return new AntigravityComputerUsePlan(done, reply, openApp, openUrl, webSearch, stepsArgsJson, status, browser);
        }
        catch
        {
            return null;
        }
    }

    internal static string ComputeScreenDigest(byte[]? frameBytes, string? screenSummary)
    {
        using var sha = SHA256.Create();
        if (frameBytes != null && frameBytes.Length > 0)
            sha.TransformBlock(frameBytes, 0, frameBytes.Length, null, 0);
        byte[] txt = Encoding.UTF8.GetBytes(screenSummary ?? "");
        sha.TransformFinalBlock(txt, 0, txt.Length);
        return Convert.ToHexString(sha.Hash ?? Array.Empty<byte>());
    }

    /// <summary>
    /// Evaluates whether repeated identical actions are truly stuck (screen did not change at all)
    /// vs. legitimate repeated navigation (e.g. scrolling down multiple times or clicking "Next" across pages).
    /// </summary>
    public static int UpdateStagnationStreak(
        int currentStreak,
        string? prevActionSig,
        string actionSig,
        string? prevScreenDigest,
        string currentScreenDigest)
    {
        bool sameAction = string.Equals(prevActionSig, actionSig, StringComparison.Ordinal);
        bool sameScreen = !string.IsNullOrEmpty(prevScreenDigest) &&
                          string.Equals(prevScreenDigest, currentScreenDigest, StringComparison.Ordinal);
        return (sameAction && sameScreen) ? currentStreak + 1 : 0;
    }

    /// <summary>
    /// OpenSky-native visual Computer Use loop backed by local Antigravity (`agy.exe` — Gemini 4 / Claude 5.5):
    /// - NO artificial 10-step limit: runs continuously until the goal is genuinely complete or user presses Esc / Stop.
    /// - Sliding-window ACP session rotation every 8 steps prevents screenshot context bloat and random mid-task drops.
    /// - Screen-aware stagnation detection never falsely aborts consecutive scrolls or multi-page Next clicks.
    /// - Self-recovers on empty non-done plans, malformed JSON, or transient ACP connection drops.
    /// </summary>
    public static async Task<string> RunComputerUseLoopAsync(
        string modelId,
        string userGoal,
        Func<string, string, CancellationToken, Task<ToolExecutionResult>> executeToolAsync,
        Func<string, string, string> describeTool,
        Action<string> onDelta,
        Action<int, int, string, bool> onAgentStep,
        CancellationToken ct)
    {
        string exe = FindAgyExecutable()
            ?? throw new InvalidOperationException("未检测到本机反重力 CLI（agy.exe），无法执行 Computer Use");

        string effectiveModel = string.IsNullOrWhiteSpace(modelId) ? DefaultModelId : modelId.Trim();
        const int unlimitedSteps = 0; // 0 signals unbounded continuous mode to UI badge ("第 N 步")
        var historyLog = new List<string>();
        string? lastSig = null;
        string? lastScreenDigest = null;
        int trueStagnationStreak = 0;
        int parseFailStreak = 0;
        int emptyPlanStreak = 0;
        int acpRecoveryAttempts = 0;

        string? acpSessionId = null;
        int acpTurnsInSession = 0;
        bool useAcp = true;
        byte[]? carriedScreenshot = null;
        string? lastStepSummary = null;
        string? lastCompletedBrief = null;
        string? recoveryHint = null;
        bool highEffort = effectiveModel.EndsWith("-high", StringComparison.OrdinalIgnoreCase) ||
                          effectiveModel.EndsWith("-xhigh", StringComparison.OrdinalIgnoreCase);
        int turnTimeoutSec = highEffort ? 120 : 80;

        try
        {
            for (int step = 1; !ct.IsCancellationRequested; step++)
            {
                ct.ThrowIfCancellationRequested();
                string inspectLabel = string.IsNullOrEmpty(lastCompletedBrief)
                    ? "正在观察屏幕与按钮…"
                    : $"已{lastCompletedBrief} · 正在识别界面…";
                onAgentStep(step, unlimitedSteps, inspectLabel, true);

                // Reuse fresh post-action screenshot from previous desktop_act step to avoid redundant capture!
                string inspectArgs = carriedScreenshot != null
                    ? """{"include_controls":true,"include_screenshot":false}"""
                    : """{"include_controls":true,"include_screenshot":true}""";
                var inspect = await executeToolAsync(OpenSkyDesktopAgent.ToolInspect, inspectArgs, ct);
                byte[]? frameBytes = inspect.AttachedJpegBytes ?? carriedScreenshot;
                carriedScreenshot = null;
                string currentScreenDigest = ComputeScreenDigest(frameBytes, inspect.TextOutput);

                string planLabel = string.IsNullOrEmpty(lastCompletedBrief)
                    ? $"正在规划第 {step} 步操作…"
                    : $"已{lastCompletedBrief} · 规划下一步…";
                onAgentStep(step, unlimitedSteps, planLabel, true);

                // Rotate ACP session cleanly every N steps so long 20~100+ step runs stay fast with zero image context bloat
                if (useAcp && acpSessionId != null && acpTurnsInSession >= ComputerUsePrompts.AntigravitySessionRotationInterval)
                {
                    acpSessionId = null;
                    acpTurnsInSession = 0;
                }

                string planRaw = "";
                if (useAcp)
                {
                    bool isFreshTurn = string.IsNullOrEmpty(acpSessionId);
                    string acpPrompt = ComputerUsePrompts.BuildAntigravityAcpPrompt(
                        step,
                        isFreshTurn,
                        userGoal,
                        inspect.TextOutput,
                        lastStepSummary,
                        historyLog,
                        recoveryHint);

                    var (ok, sid, text, err) = await RunAcpPromptAsync(
                        effectiveModel,
                        acpSessionId,
                        acpPrompt,
                        frameBytes,
                        onDelta: null,
                        onThinking: null,
                        onToolTitle: null,
                        timeoutSec: turnTimeoutSec,
                        ct: ct);

                    if (ok && (string.IsNullOrEmpty(err) || !string.IsNullOrWhiteSpace(text)))
                    {
                        acpSessionId = sid;
                        acpTurnsInSession++;
                        planRaw = text;
                        acpRecoveryAttempts = 0;
                    }
                    else
                    {
                        // Self-heal transient ACP drop/timeout once or twice with a fresh session before falling back
                        acpSessionId = null;
                        acpTurnsInSession = 0;
                        if (acpRecoveryAttempts < 2 && !ct.IsCancellationRequested)
                        {
                            acpRecoveryAttempts++;
                            DisposeWarmSession();
                            onAgentStep(step, unlimitedSteps, "连接波动，正在自动重连继续…", true);
                            await Task.Delay(300, ct);
                            string retryPrompt = ComputerUsePrompts.BuildAntigravityAcpPrompt(
                                step,
                                isFreshSessionTurn: true,
                                userGoal,
                                inspect.TextOutput,
                                lastStepSummary,
                                historyLog,
                                recoveryHint);
                            var retry = await RunAcpPromptAsync(
                                effectiveModel,
                                null,
                                retryPrompt,
                                frameBytes,
                                onDelta: null,
                                onThinking: null,
                                onToolTitle: null,
                                timeoutSec: turnTimeoutSec,
                                ct: ct);
                            if (retry.TransportOk && (string.IsNullOrEmpty(retry.Error) || !string.IsNullOrWhiteSpace(retry.Text)))
                            {
                                acpSessionId = retry.SessionId;
                                acpTurnsInSession = 1;
                                planRaw = retry.Text;
                            }
                            else if (!string.IsNullOrEmpty(retry.Error) && retry.Error.Contains("额度"))
                            {
                                throw new InvalidOperationException(retry.Error);
                            }
                            else
                            {
                                useAcp = false;
                            }
                        }
                        else if (!string.IsNullOrEmpty(err) && err.Contains("额度"))
                        {
                            throw new InvalidOperationException(err);
                        }
                        else
                        {
                            useAcp = false;
                        }
                    }
                }

                if (!useAcp)
                {
                    planRaw = await RunSinglePlannedTurnAsync(
                        exe, effectiveModel, step, userGoal, inspect.TextOutput, frameBytes, historyLog, recoveryHint, ct);
                }

                recoveryHint = null;
                var plan = ParseComputerUsePlan(planRaw);
                if (plan == null)
                {
                    parseFailStreak++;
                    if (parseFailStreak >= 4)
                    {
                        const string errNote = "本机反重力连续多次未返回合法的电脑操控 JSON 指令，已暂停。";
                        onDelta(errNote);
                        return errNote;
                    }
                    recoveryHint = "上一次输出格式无效，请严格只输出一个合法 JSON 对象，不要包含额外说明文字。";
                    lastStepSummary = "第 " + step + " 步回复格式无效，重试中。";
                    // Reset session on repeated parse drift so bad assistant history doesn't poison subsequent turns
                    if (parseFailStreak >= 2) { acpSessionId = null; acpTurnsInSession = 0; }
                    continue;
                }
                parseFailStreak = 0;

                bool hasAction = !string.IsNullOrEmpty(plan.OpenApp) ||
                                 !string.IsNullOrEmpty(plan.OpenUrl) ||
                                 !string.IsNullOrEmpty(plan.WebSearch) ||
                                 !string.IsNullOrEmpty(plan.StepsArgsJson);

                if (!hasAction)
                {
                    // Guard against mysterious early exit: if model said done=false yet omitted steps, nudge it instead of quitting!
                    if (!plan.Done)
                    {
                        emptyPlanStreak++;
                        if (emptyPlanStreak < 3)
                        {
                            recoveryHint = "你设置了 done=false 但没有输出任何动作。请立即给出下一步具体的 steps / open_app / open_url / web_search；只有在最新截图里确认全部目标已完成或需要人工介入时，才将 done 设为 true。";
                            lastStepSummary = "未提供动作，已提示模型继续规划。";
                            continue;
                        }
                    }

                    string finalReply = string.IsNullOrWhiteSpace(plan.Reply) ? "已完成桌面操作。" : plan.Reply;
                    onDelta(finalReply);
                    return finalReply;
                }
                emptyPlanStreak = 0;

                // Prefer direct URL/search over bare open_app when model sets both (e.g. browser="edge" + open_url="https://github.com")
                string toolName;
                string argsJson;
                if (!string.IsNullOrEmpty(plan.OpenUrl))
                {
                    toolName = OpenSkyDesktopAgent.ToolOpenUrl;
                    string? br = !string.IsNullOrEmpty(plan.Browser) ? plan.Browser : plan.OpenApp;
                    argsJson = string.IsNullOrWhiteSpace(br)
                        ? JsonSerializer.Serialize(new { url = plan.OpenUrl })
                        : JsonSerializer.Serialize(new { url = plan.OpenUrl, browser = br });
                }
                else if (!string.IsNullOrEmpty(plan.WebSearch))
                {
                    toolName = OpenSkyDesktopAgent.ToolWebSearch;
                    string? br = !string.IsNullOrEmpty(plan.Browser) ? plan.Browser : plan.OpenApp;
                    argsJson = string.IsNullOrWhiteSpace(br)
                        ? JsonSerializer.Serialize(new { query = plan.WebSearch })
                        : JsonSerializer.Serialize(new { query = plan.WebSearch, browser = br });
                }
                else if (!string.IsNullOrEmpty(plan.OpenApp))
                {
                    toolName = OpenSkyDesktopAgent.ToolOpenApp;
                    argsJson = JsonSerializer.Serialize(new { app = plan.OpenApp });
                }
                else
                {
                    toolName = OpenSkyDesktopAgent.ToolAct;
                    argsJson = plan.Done
                        ? plan.StepsArgsJson!.Insert(1, "\"skip_post_capture\":true,")
                        : plan.StepsArgsJson!;
                }

                // Screen-aware stagnation guard:
                // Consecutive scrolls or Next-page clicks change the screen every time and will NEVER be falsely aborted!
                string sig = $"{toolName}:{argsJson}";
                trueStagnationStreak = UpdateStagnationStreak(
                    trueStagnationStreak, lastSig, sig, lastScreenDigest, currentScreenDigest);
                lastSig = sig;
                lastScreenDigest = currentScreenDigest;

                if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationAbortThreshold)
                {
                    string pauseMsg = string.IsNullOrWhiteSpace(plan.Reply)
                        ? "连续多次相同操作后界面均无变化，已自动暂停，请检查目标窗口。"
                        : plan.Reply + "\n\n（连续多次相同操作界面无变化，已自动暂停）";
                    onDelta(pauseMsg);
                    return pauseMsg;
                }
                if (trueStagnationStreak >= ComputerUsePrompts.TrueStagnationNudgeThreshold)
                {
                    recoveryHint = "注意：你刚才执行的相同操作后屏幕画面和控件树没有任何变化！请立刻换一种策略（例如调整点击坐标、先点击页面聚焦、向下滚动、或改用键盘快捷键），不要重复无效点击。";
                }

                string rawBrief = !string.IsNullOrWhiteSpace(plan.Status)
                    ? plan.Status.Trim()
                    : describeTool(toolName, argsJson);
                string conciseStatus = rawBrief.StartsWith("正在", StringComparison.Ordinal) ? rawBrief : $"正在{rawBrief}";
                onAgentStep(step, unlimitedSteps, conciseStatus, true);

                var execRes = await executeToolAsync(toolName, argsJson, ct);
                carriedScreenshot = execRes.AttachedJpegBytes;
                lastCompletedBrief = OpenSkyDesktopAgent.FormatConciseStatus(
                    rawBrief.StartsWith("正在", StringComparison.Ordinal) ? rawBrief[2..] : rawBrief, 10);
                lastStepSummary = $"[{conciseStatus}] -> {(execRes.IsError ? "失败" : "成功")}：{execRes.TextOutput}";
                historyLog.Add($"第 {step} 步 {lastStepSummary}");
                if (historyLog.Count > 24) historyLog.RemoveAt(0);

                if (plan.Done)
                {
                    string finalReply = string.IsNullOrWhiteSpace(plan.Reply) ? $"已完成：{lastCompletedBrief}" : plan.Reply;
                    onDelta(finalReply);
                    return finalReply;
                }

                // After launching an app or webpage, give it a smart brief load window so Step N+1 sees the painted page instead of wasting a "wait" turn!
                if (toolName is OpenSkyDesktopAgent.ToolOpenApp or OpenSkyDesktopAgent.ToolOpenUrl or OpenSkyDesktopAgent.ToolWebSearch)
                {
                    onAgentStep(step, unlimitedSteps, $"已{lastCompletedBrief} · 等待页面加载…", true);
                    await Task.Delay(900, ct);
                }
            }

            ct.ThrowIfCancellationRequested();
            return "已停止当前任务。";
        }
        finally
        {
            if (useAcp) PrewarmAsync(effectiveModel);
        }
    }

    private static async Task<string> RunSinglePlannedTurnAsync(
        string exe,
        string modelId,
        int step,
        string userGoal,
        string screenSummary,
        byte[]? jpegImageBytes,
        IReadOnlyList<string> historyLog,
        string? recoveryHint,
        CancellationToken ct)
    {
        string turnDir = Path.Combine(Path.GetTempPath(), $"island_agy_cu_{Guid.NewGuid():N}");
        Process? proc = null;
        try
        {
            Directory.CreateDirectory(turnDir);
            string schemaPath = Path.Combine(turnDir, "cu_schema.json");
            await File.WriteAllTextAsync(schemaPath, ComputerUseSchemaJson, new UTF8Encoding(false), ct);

            string? imagePath = null;
            if (jpegImageBytes != null && jpegImageBytes.Length > 0)
            {
                imagePath = Path.Combine(turnDir, "screen.jpg");
                await File.WriteAllBytesAsync(imagePath, jpegImageBytes, ct);
                ConfigService.TryRestrictFileAclToCurrentUser(imagePath);
            }

            string promptText = ComputerUsePrompts.BuildAntigravityPrintFallbackPrompt(
                step, userGoal, imagePath, screenSummary, historyLog, recoveryHint);

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = turnDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            psi.ArgumentList.Add("--output-format");
            psi.ArgumentList.Add("stream-json");
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(modelId);
            psi.ArgumentList.Add("--disable-slash-commands");
            psi.ArgumentList.Add("--sandbox");
            psi.ArgumentList.Add("--json-schema");
            psi.ArgumentList.Add(schemaPath);
            psi.ArgumentList.Add("--print-timeout");
            bool highEffort = modelId.EndsWith("-high", StringComparison.OrdinalIgnoreCase) ||
                              modelId.EndsWith("-xhigh", StringComparison.OrdinalIgnoreCase);
            psi.ArgumentList.Add(highEffort ? "115s" : "75s");
            psi.ArgumentList.Add("--print");
            psi.ArgumentList.Add(promptText);

            proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动本机反重力规划进程");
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
                            if (stderrTail.Length > 4096) stderrTail.Remove(0, stderrTail.Length - 4096);
                        }
                    }
                }
                catch { }
            });

            var streamed = new StringBuilder();
            string? finalResult = null;
            string? streamError = null;
            using var reg = ct.Register(() => { try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });

            while (!ct.IsCancellationRequested)
            {
                string? line = await proc.StandardOutput.ReadLineAsync(ct);
                if (line == null) break;
                var ev = ParseStreamJsonLine(line);
                if (!string.IsNullOrEmpty(ev.ErrorMessage)) streamError = ev.ErrorMessage;
                if (!string.IsNullOrEmpty(ev.TextDelta)) streamed.Append(ev.TextDelta);
                if (!string.IsNullOrEmpty(ev.ResultText)) finalResult = ev.ResultText;
            }

            try { await proc.WaitForExitAsync(ct); } catch { }
            try { await Task.WhenAny(stderrTask, Task.Delay(250)); } catch { }

            string raw = !string.IsNullOrWhiteSpace(finalResult) ? finalResult : streamed.ToString();
            if (string.IsNullOrWhiteSpace(raw) && !string.IsNullOrEmpty(streamError))
                throw new InvalidOperationException(streamError);
            if (string.IsNullOrWhiteSpace(raw) && proc.ExitCode != 0)
            {
                string err;
                lock (stderrTail) err = ExtractAgyErrorSummary(stderrTail.ToString());
                throw new InvalidOperationException(string.IsNullOrEmpty(err) ? $"反重力规划失败（代码 {proc.ExitCode}）" : err);
            }
            return raw;
        }
        finally
        {
            if (proc != null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
            try { if (Directory.Exists(turnDir)) Directory.Delete(turnDir, recursive: true); } catch { }
        }
    }
}
