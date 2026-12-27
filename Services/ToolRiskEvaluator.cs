using System;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Island.Services;

/// <summary>
/// Evaluates effective risk level of external MCP / agent tools so write/exec/UI-control actions
/// always require explicit per-call HighRisk approval and cannot be bypassed via session auto-approve.
/// </summary>
public static class ToolRiskEvaluator
{
    private static readonly Regex HighRiskToolNameRegex = new(
        @"(^|[_\-\.])(exec|execute|run|shell|bash|cmd|powershell|command|terminal|spawn|kill|delete|remove|rm|unlink|rmdir|write|edit|patch|modify|create|move|rename|copy|chmod|chown|reg|registry|install|uninstall|launch|click|double_click|type|press|key|hotkey|drag|mouse|keyboard|submit|upload|eval|evaluate|script|post|put|patch|send|email|mail|pay|transfer|shutdown|reboot)($|[_\-\.])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex HighRiskArgsRegex = new(
        @"(\brm\s+-[a-z]*[rf]|\bRemove-Item\b|\bdel\s+\/[sfq]|\bformat\s+[a-z]:|\btaskkill\b|\bshutdown\b|\breg\s+(add|delete)\b|\bgit\s+(push\s+.*(-f|--force)|reset\s+--hard)|Invoke-Expression|\biex\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SafeReadOnlyNameRegex = new(
        @"(^|[_\-\.])(read|get|list|search|find|query|status|info|inspect|snapshot|tree|stat|head|tail|ping|health)($|[_\-\.])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static ToolRiskLevel Evaluate(string toolName, string argsJson, ToolRiskLevel baseRisk)
    {
        if (baseRisk == ToolRiskLevel.HighRisk) return ToolRiskLevel.HighRisk;

        string normalized = ExtractOriginalToolToken(toolName);
        if (HighRiskToolNameRegex.IsMatch(normalized))
            return ToolRiskLevel.HighRisk;

        if (!string.IsNullOrWhiteSpace(argsJson) && HighRiskArgsRegex.IsMatch(argsJson))
            return ToolRiskLevel.HighRisk;

        if (baseRisk == ToolRiskLevel.Safe && SafeReadOnlyNameRegex.IsMatch(normalized))
            return ToolRiskLevel.Safe;

        return ToolRiskLevel.Interactive;
    }

    public static string DescribeRiskReason(string toolName, ToolRiskLevel risk)
    {
        return risk switch
        {
            ToolRiskLevel.HighRisk => "涉及命令执行、文件修改或桌面/网页操作，每次均需人工确认",
            ToolRiskLevel.Interactive => "外部 MCP 工具调用，可单次允许或仅对本工具本次会话放行",
            _ => "只读安全查询"
        };
    }

    public static string FormatArgumentsPreview(string? argsJson, int maxLength = 280)
    {
        if (string.IsNullOrWhiteSpace(argsJson) || argsJson.Trim() == "{}")
            return "(无参数)";

        string formatted;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            formatted = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            formatted = argsJson.Trim();
        }

        if (formatted.Length > maxLength)
            formatted = formatted[..maxLength] + "\n…（已截断）";
        return formatted;
    }

    private static string ExtractOriginalToolToken(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return "";
        // Strip mcp__<serverHash>__ prefix when evaluating tool intent
        string[] parts = toolName.Split("__", StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? string.Join("_", parts[2..]) : toolName;
    }
}
