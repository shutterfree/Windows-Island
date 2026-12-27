using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Island.Services.OpenSky;

public enum DesktopApprovalPolicy
{
    CostOnly = 0,    // Default-allow: only ask for genuinely high-cost / irreversible actions
    EveryAction = 1  // Strict mode: ask before every mutating click, keystroke, or typing step
}

public sealed record DesktopStepInput(
    string Action,
    string Effect = "none",
    string Text = "",
    double? X = null,
    double? Y = null,
    double? W = null,
    double? H = null,
    int? Dy = null,
    string? ControlRef = null);

public sealed record ActionRiskAssessment(
    bool RequiresApproval,
    bool RequiresPhysicalConfirmation,
    string? CostKind,
    string Reason);

/// <summary>
/// Default-allow + high-cost semantic blocklist risk guard (v5.0):
/// - Everyday navigation (mouse moves, normal clicks, scrolling, Win/Ctrl shortcuts, browser Enter,
///   opening apps/URLs, normal typing) executes immediately without interrupting the user.
/// - Only genuinely costly / irreversible operations (payment, deletion, terminal execution,
///   sending messages/emails, granting permissions, system settings changes, password/UAC prompts)
///   pause for confirmation.
/// - Local facts always override model-declared effect="none".
/// </summary>
public static class ActionRiskGuard
{
    public static readonly string[] ValidEffects = { "none", "pay", "delete", "run", "send", "move", "agree" };
    private static readonly string[] OrderedCosts = { "pay", "delete", "run", "password", "uac", "send", "settings", "record", "move", "agree" };
    private static readonly object AuditLock = new();

    private static readonly Regex HarmlessButtonRegex = new(
        @"^(?:orders|order\s+(?:by|history)|posts$|bookings$|payments?$|shared|move\s+(?:up|down)|订单列表|我的订单|已发送|已分享|搜索|search|google\s+search|bing\s+search)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly (string Kind, Regex Latin, Regex Cjk)[] ButtonCostPatterns =
    {
        ("pay",
            new Regex(@"(?<![\p{L}\p{N}])(?:pay(?:ment)?|buy|purchase|check ?out|subscribe|donate|transfer|withdraw|bid|reserve|order(?: now)?$|(?:place|complete|submit|confirm) (?:your |my |the )?(?:order|booking|payment|purchase))(?![\p{L}\p{N}])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"支付|付款|购买|購買|下单|下單|订购|訂購|结账|結帳|結賬|充值|转账|提现|立即购买|确认支付", RegexOptions.Compiled)),
        ("delete",
            new Regex(@"(?<![\p{L}\p{N}])(?:delete|remove|erase|trash|discard|uninstall|wipe|destroy|don[’']?t save|clear (?:all|history|data)|empty (?:trash|bin|recycle bin)|(?:close|deactivate) account|reset (?:all|everything|settings|device|this pc)|format (?:disk|drive|card))(?![\p{L}\p{N}])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"删除|刪除|移除|清空|卸载|解除安裝|彻底删除|格式化|注销账号|重置此电脑", RegexOptions.Compiled)),
        ("send",
            new Regex(@"(?<![\p{L}\p{N}])(?:send|post|publish|share|tweet|invite|submit (?:form|application|order|review))(?![\p{L}\p{N}])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"发送|發送|傳送|发布|發佈|發布|分享|回复并发送|群发|提交订单|提交表单", RegexOptions.Compiled)),
        ("move",
            new Regex(@"(?<![\p{L}\p{N}])(?:move to|rename|replace all|overwrite)(?![\p{L}\p{N}])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"重命名|重新命名|全部替换|覆盖文件", RegexOptions.Compiled)),
        ("agree",
            new Regex(@"(?<![\p{L}\p{N}])(?:allow|authori[sz]e|approve|grant|install|sign(?: (?:now|here|document))?$|deploy|merge|i agree|accept terms)(?![\p{L}\p{N}])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"授权|授權|批准|安装|安裝|同意并继续|确认授权|合并|部署", RegexOptions.Compiled))
    };

    private static readonly Regex UacOrCredentialProcessRegex = new(
        @"^(?:consent|credentialuibroker|secinit|smartscreen|mmc|regedit|gpedit|diskmgmt|taskmgr)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SystemSettingsProcessRegex = new(
        @"^(?:systemsettings|control)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SensitiveTitleRegex = new(
        @"(?:用户账户控制|user account control|windows\s*安全中心|windows\s*security|输入密码|enter password|登录验证|sign in|收银台|确认支付|checkout|payment)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PasswordControlRegex = new(
        @"(?:password|passcode|pin\s*code|secret|密码|口令|支付密码|安全码)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TerminalProcessRegex = new(
        @"^(?:cmd|powershell|pwsh|conhost|wsl|bash|putty|mintty|openconsole|windowsterminal|wt|wezterm-gui|alacritty|hyper|tabby)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MessengerProcessRegex = new(
        @"^(?:wechat|weixin|xinwechat|qq|qqnt|feishu|lark|dingtalk|slack|discord|teams|ms-teams|telegram|whatsapp|signal|line|skype|zoom)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MailProcessRegex = new(
        @"^(?:outlook|olk|thunderbird|foxmail|hxoutlook)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex FilesProcessRegex = new(
        @"^explorer$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SafeEditingKeyRegex = new(
        @"^(?:shift\+)?(?:tab|escape|left|right|up|down|home|end|pageup|pagedown|backspace|f(?:[1-9]|1[0-2])|[a-z0-9,./=[\]-])$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Includes meta (Windows key) so Win+R / Win+D / Win+E / Ctrl+L / Ctrl+T / Alt+Tab pass smoothly!
    private static readonly Regex StandardShortcutRegex = new(
        @"^(?:ctrl|alt|shift|meta)(?:\+(?:ctrl|alt|shift|meta))*\+(?:tab|left|right|up|down|home|end|pageup|pagedown|enter|space|escape|f(?:[1-9]|1[0-2])|[a-z0-9,./=[\]-])$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string? ClassifyButtonName(string? controlName)
    {
        if (string.IsNullOrWhiteSpace(controlName)) return null;
        string name = controlName.Trim();
        if (HarmlessButtonRegex.IsMatch(name)) return null;

        foreach (var (kind, latin, cjk) in ButtonCostPatterns)
        {
            if (latin.IsMatch(name) || cjk.IsMatch(name))
                return kind;
        }
        return null;
    }

    public static ActionRiskAssessment Evaluate(
        DesktopStepInput step,
        DesktopApprovalPolicy policy,
        UiControlNode? targetControl = null,
        string? foregroundProcessName = null,
        string? foregroundWindowTitle = null)
    {
        string action = (step.Action ?? "").Trim().ToLowerInvariant();
        string effect = (step.Effect ?? "none").Trim().ToLowerInvariant();
        string proc = (foregroundProcessName ?? "").Trim();
        string title = (foregroundWindowTitle ?? "").Trim();

        // Read-only guidance, movement, waiting, and safe direct app/web navigation NEVER require approval
        if (action is "label" or "box" or "line" or "wait" or "move" or "scroll" or "open" or "open_app" or "open_url" or "web_search")
        {
            // Only escalate if the model itself explicitly declared a high-cost effect
            if (effect != "none" && OrderedCosts.Contains(effect))
                return new ActionRiskAssessment(true, effect is "pay" or "delete" or "run", effect, DescribeCostReason(effect, policy, targetControl?.Name, proc));
            return new ActionRiskAssessment(false, false, null, "常规操作");
        }

        // List items carry content (e.g. a file or chat preview), not button semantics
        UiControlNode? semanticTarget = targetControl?.Role == "listitem" ? null : targetControl;
        var found = new List<string>();

        if (action == "record") found.Add("record");
        if (effect != "none" && OrderedCosts.Contains(effect)) found.Add(effect);

        // Always guard UAC / Credential / Admin prompts
        if ((!string.IsNullOrEmpty(proc) && UacOrCredentialProcessRegex.IsMatch(proc)) ||
            (!string.IsNullOrEmpty(title) && (title.Contains("用户账户控制", StringComparison.OrdinalIgnoreCase) ||
                                              title.Contains("User Account Control", StringComparison.OrdinalIgnoreCase) ||
                                              title.Contains("Windows 安全中心", StringComparison.OrdinalIgnoreCase) ||
                                              title.Contains("Windows Security", StringComparison.OrdinalIgnoreCase))))
        {
            found.Add("uac");
        }

        // Password fields always require manual confirmation
        if ((semanticTarget?.Name != null && PasswordControlRegex.IsMatch(semanticTarget.Name)) ||
            (action == "type" && !string.IsNullOrEmpty(title) && PasswordControlRegex.IsMatch(title)))
        {
            found.Add("password");
        }

        if (action is "click" or "double_click" or "right_click" or "click_control")
        {
            string? namedKind = ClassifyButtonName(semanticTarget?.Name);
            if (namedKind != null) found.Add(namedKind);

            // Clicking inside Windows Settings on toggles/buttons asks confirmation
            if (!string.IsNullOrEmpty(proc) && SystemSettingsProcessRegex.IsMatch(proc) &&
                semanticTarget?.Role is "button" or "switch" or "checkbox")
            {
                found.Add("settings");
            }

            // Clicking inside checkout/payment window without safe button name asks confirmation
            if (!string.IsNullOrEmpty(title) &&
                (title.Contains("收银台", StringComparison.OrdinalIgnoreCase) ||
                 title.Contains("确认支付", StringComparison.OrdinalIgnoreCase) ||
                 title.Contains("checkout", StringComparison.OrdinalIgnoreCase)) &&
                semanticTarget == null)
            {
                found.Add("pay");
            }
        }
        else if (action == "press")
        {
            string? keyKind = ClassifyKeyChord(step.Text, effect, proc, title);
            if (keyKind != null) found.Add(keyKind);
        }
        else if (action == "type" && (step.Text.Contains('\n') || step.Text.Contains('\r')))
        {
            string? sub = ClassifySubmitInApp(effect, proc);
            if (sub != null) found.Add(sub);
        }

        string? costKind = OrderedCosts.FirstOrDefault(k => found.Contains(k));

        // Strict "EveryAction" policy prompts on mutating actions; CostOnly prompts ONLY on high-cost hits!
        bool requiresApproval = costKind != null || policy == DesktopApprovalPolicy.EveryAction;

        // Money, deletion, terminal execution, UAC, and password actions require physical click (no voice bypass)
        bool requiresPhysical = costKind is "pay" or "delete" or "run" or "uac" or "password";

        string reason = DescribeCostReason(costKind, policy, semanticTarget?.Name, proc);
        return new ActionRiskAssessment(requiresApproval, requiresPhysical, costKind, reason);
    }

    private static string? ClassifySubmitInApp(string effect, string proc)
    {
        // Unknown/empty foreground process is NO LONGER treated as dangerous!
        if (string.IsNullOrEmpty(proc)) return effect == "none" ? null : effect;
        if (TerminalProcessRegex.IsMatch(proc)) return "run";
        if (MessengerProcessRegex.IsMatch(proc)) return "send";
        return effect == "none" ? null : effect;
    }

    private static string? ClassifyKeyChord(string rawChord, string effect, string proc, string title)
    {
        string chord = DesktopInputDriver.NormalizeChord(rawChord);
        if (string.IsNullOrEmpty(chord)) return null;

        if (chord is "enter" or "space")
        {
            if (!string.IsNullOrEmpty(title) && SensitiveTitleRegex.IsMatch(title))
                return title.Contains("支付", StringComparison.OrdinalIgnoreCase) || title.Contains("pay", StringComparison.OrdinalIgnoreCase)
                    ? "pay"
                    : "agree";
            return ClassifySubmitInApp(effect, proc);
        }

        if (chord == "shift+enter") return null;
        if (chord.EndsWith("+enter", StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(proc) && (MessengerProcessRegex.IsMatch(proc) || MailProcessRegex.IsMatch(proc)))
                return "send";
            return null;
        }

        if (chord == "backspace") return null;
        if (chord == "delete" || chord.EndsWith("+delete", StringComparison.Ordinal))
        {
            // Only file deletion in Explorer (or Shift+Delete anywhere) is high-cost
            if (chord == "shift+delete" || (!string.IsNullOrEmpty(proc) && FilesProcessRegex.IsMatch(proc)))
                return "delete";
            return null;
        }

        if (!StandardShortcutRegex.IsMatch(chord))
            return SafeEditingKeyRegex.IsMatch(chord) ? null : null; // Default-allow normal keys

        string[] parts = chord.Split('+');
        string key = parts[^1];
        bool hasCtrl = parts.Take(parts.Length - 1).Contains("ctrl");
        bool hasShift = parts.Take(parts.Length - 1).Contains("shift");
        bool hasAlt = parts.Take(parts.Length - 1).Contains("alt");

        // Pasting into a terminal can immediately execute multi-line commands
        if (key == "v" && hasCtrl && !hasAlt && !string.IsNullOrEmpty(proc) && TerminalProcessRegex.IsMatch(proc))
            return "run";

        if (key == "d" && hasCtrl && hasShift && !string.IsNullOrEmpty(proc) && MailProcessRegex.IsMatch(proc))
            return "send";

        return null;
    }

    public static string DescribeCostReason(string? costKind, DesktopApprovalPolicy policy, string? controlName, string? proc)
    {
        string target = !string.IsNullOrWhiteSpace(controlName) ? $"「{controlName}」" : "";
        return costKind switch
        {
            "pay" => $"涉及付款或下单{target}",
            "delete" => $"涉及删除或清空{target}",
            "run" => "将在终端执行命令",
            "uac" => "涉及系统安全授权",
            "password" => "涉及密码输入",
            "send" => $"将发送消息或内容{target}",
            "settings" => $"将修改系统设置{target}",
            "move" => $"将重命名或覆盖{target}",
            "agree" => $"将授权或安装{target}",
            "record" => "将开始录屏",
            _ => policy == DesktopApprovalPolicy.EveryAction ? "已开启每步确认" : "常规操作"
        };
    }

    public static void AppendAuditLog(string action, string target, string? costKind, bool approved, string? proc = null)
    {
        try
        {
            lock (AuditLock)
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget");
                Directory.CreateDirectory(dir);
                string logPath = Path.Combine(dir, "action_audit.log");
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 131072)
                {
                    var lines = File.ReadAllLines(logPath);
                    File.WriteAllLines(logPath, lines[^Math.Min(lines.Length, 200)..]);
                }
                string cleanTarget = (target ?? "").Replace('\r', ' ').Replace('\n', ' ');
                if (cleanTarget.Length > 120) cleanTarget = cleanTarget[..120] + "…";
                string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {(approved ? "ALLOW" : "DENY ")} action={action} cost={costKind ?? "none"} proc={proc ?? ""} target={cleanTarget}{Environment.NewLine}";
                File.AppendAllText(logPath, entry, new UTF8Encoding(false));
            }
        }
        catch { }
    }
}
