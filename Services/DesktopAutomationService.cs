using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using WinForms = System.Windows.Forms;

namespace Island.Services;

public enum ToolRiskLevel
{
    Safe,        // Auto-executed (observe, list apps/windows, get window state, launch/activate app, wait)
    Interactive, // Mouse/keyboard/UI input/external MCP: prompt Allow Once / Allow Task Session / Deny
    HighRisk     // PowerShell or destructive/payment UI clicks: ALWAYS prompt Allow Once / Deny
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

/// <summary>
/// Native C# Codex-style (window2) Computer Use Engine:
/// - App discovery (running windows + Start Menu installed apps) & reliable window binding by window_id (HWND)
/// - Unified get_window_state: indexed UI Automation tree + focused_element + selected_text + document_text
///   + high-clarity window-specific capture with optional Set-of-Mark [index] badges
/// - Native element_index interaction (click, set_value, perform_secondary_action) + window-relative coordinates
/// - Act & Refresh: automatically waits briefly after each UI action and appends fresh window/focus/tree state
///   so the AI can chain 20-30 continuous actions smoothly without wasting turns.
/// </summary>
public sealed class DesktopAutomationService
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private sealed record IndexedElement(
        int Index,
        AutomationElement Element,
        string TypeShort,
        string Name,
        string ValuePreview,
        System.Drawing.Rectangle ScreenRect,
        int RelCenterX,
        int RelCenterY,
        List<string> Actions);

    private sealed record WindowSnapshot(
        long WindowId,
        string Title,
        string ProcessName,
        RECT WindowRect,
        List<IndexedElement> Elements,
        string FocusedSummary,
        string SelectedText,
        string DocumentText,
        string FormattedTree,
        DateTime CapturedUtc);

    private sealed record InstalledAppEntry(string DisplayName, string LaunchTarget, string LowerName);

    private sealed record OpenWindowInfo(
        IntPtr Hwnd,
        string Title,
        string ProcessName,
        string ExecutablePath,
        RECT Rect,
        bool IsForeground);

    private readonly Window _islandWindow;
    private readonly SystemMonitorService _sysMonitor;
    private readonly MediaCoordinator _media;

    private readonly object _snapshotLock = new();
    private WindowSnapshot? _lastSnapshot;
    private IntPtr _lastTargetHwnd = IntPtr.Zero;

    private readonly object _appsCacheLock = new();
    private List<InstalledAppEntry>? _installedAppsCache;
    private DateTime _installedAppsCachedUtc = DateTime.MinValue;

    private static readonly string[] DestructiveElementKeywords =
    {
        "永久删除", "彻底删除", "格式化", "卸载", "清空回收站", "确认付款", "立即支付", "确认支付", "删除账户", "注销账号",
        "permanently delete", "format drive", "uninstall", "empty recycle", "pay now", "confirm payment", "delete account"
    };

    public DesktopAutomationService(Window islandWindow, SystemMonitorService sysMonitor, MediaCoordinator media)
    {
        _islandWindow = islandWindow;
        _sysMonitor = sysMonitor;
        _media = media;
    }

    public static IReadOnlyList<ToolDefinition> GetToolDefinitions() => BuiltInTools;

    public static ToolDefinition? FindTool(string name)
        => BuiltInTools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Codex confirmations.md inspired dynamic risk escalation:
    /// even when user clicked "本次全程允许", clicking a destructive/payment element
    /// or running PowerShell still pauses for explicit confirmation.
    /// </summary>
    public ToolRiskLevel EvaluateRisk(string toolName, string argsJson, ToolRiskLevel defaultRisk)
    {
        if (defaultRisk == ToolRiskLevel.HighRisk) return ToolRiskLevel.HighRisk;

        try
        {
            if (string.Equals(toolName, "click", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(toolName, "perform_secondary_action", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
                if (doc.RootElement.TryGetProperty("element_index", out var idxEl) && idxEl.TryGetInt32(out int idx))
                {
                    var el = LookupCachedElement(idx);
                    if (el != null && !string.IsNullOrWhiteSpace(el.Name))
                    {
                        string lower = el.Name.ToLowerInvariant();
                        if (DestructiveElementKeywords.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)))
                            return ToolRiskLevel.HighRisk;
                    }
                }
            }
        }
        catch { }

        return defaultRisk;
    }

    public string DescribeActionFriendly(string toolName, string argsJson)
    {
        try
        {
            using var doc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
            var root = doc.RootElement;
            switch (toolName)
            {
                case "list_apps":
                    return root.TryGetProperty("query", out var q) && !string.IsNullOrWhiteSpace(q.GetString())
                        ? $"搜索应用 \"{Truncate(q.GetString()!, 18)}\""
                        : "扫描已安装应用与运行窗口";
                case "list_windows":
                    return "查看当前打开的窗口";
                case "launch_app":
                case "launch_app_or_url":
                    return $"打开 {(root.TryGetProperty("target", out var t) ? Truncate(t.GetString() ?? "应用", 24) : "应用/网址")}";
                case "activate_window":
                    return $"切换窗口 {(root.TryGetProperty("window_title", out var awt) && !string.IsNullOrWhiteSpace(awt.GetString()) ? awt.GetString() : (root.TryGetProperty("window_id", out var awi) ? $"#{awi}" : ""))}";
                case "get_window_state":
                    return "观察窗口控件树与画面";
                case "inspect_ui_tree":
                    return "读取窗口无障碍控件树";
                case "capture_screen":
                    return "截取完整桌面画面";
                case "click":
                    if (root.TryGetProperty("element_index", out var ci) && ci.TryGetInt32(out int cIdx))
                    {
                        var el = LookupCachedElement(cIdx);
                        string label = el != null && !string.IsNullOrWhiteSpace(el.Name) ? $"[{cIdx}] {Truncate(el.Name, 18)}" : $"元素 [{cIdx}]";
                        return $"点击 {label}";
                    }
                    return $"点击坐标 ({(root.TryGetProperty("x", out var cx) ? cx.ToString() : "?")}, {(root.TryGetProperty("y", out var cy) ? cy.ToString() : "?")})";
                case "set_value":
                    if (root.TryGetProperty("element_index", out var si) && si.TryGetInt32(out int sIdx))
                    {
                        var el = LookupCachedElement(sIdx);
                        string label = el != null && !string.IsNullOrWhiteSpace(el.Name) ? $"[{sIdx}] {Truncate(el.Name, 14)}" : $"[{sIdx}]";
                        string val = root.TryGetProperty("value", out var sv) ? Truncate(sv.GetString() ?? "", 18) : "";
                        return $"在 {label} 填入 \"{val}\"";
                    }
                    return "填充输入框内容";
                case "perform_secondary_action":
                    return $"执行元素动作 {(root.TryGetProperty("action", out var sa) ? sa.GetString() : "")} [{(root.TryGetProperty("element_index", out var sai) ? sai.ToString() : "?")}]";
                case "type_text":
                    return $"输入文本 \"{(root.TryGetProperty("text", out var tt) ? Truncate(tt.GetString() ?? "", 22) : "")}\"";
                case "press_key":
                    return $"按下按键 {(root.TryGetProperty("key", out var pk) ? pk.GetString() : "")}";
                case "scroll":
                    return "滚动页面内容";
                case "drag":
                    return "鼠标拖拽操作";
                case "wait":
                    return $"等待 {(root.TryGetProperty("seconds", out var ws) ? ws.ToString() : "1.5")} 秒";
                case "control_system":
                    return $"系统控制 ({(root.TryGetProperty("action", out var a) ? a.GetString() : "")})";
                case "mouse_action":
                    return $"鼠标 {(root.TryGetProperty("action", out var ma) ? ma.GetString() : "click")} ({(root.TryGetProperty("x", out var mx) ? mx.ToString() : "?")}, {(root.TryGetProperty("y", out var my) ? my.ToString() : "?")})";
                case "keyboard_action":
                    return root.TryGetProperty("text", out var kt) && !string.IsNullOrEmpty(kt.GetString())
                        ? $"键盘输入 \"{Truncate(kt.GetString()!, 22)}\""
                        : $"按下快捷键 {(root.TryGetProperty("hotkey", out var kh) ? kh.GetString() : "")}";
                case "set_clipboard":
                    return "写入系统剪贴板";
                case "run_powershell":
                    return $"执行命令：{Truncate(root.TryGetProperty("command", out var cmd) ? cmd.GetString() ?? "" : "", 34)}";
                default:
                    return $"调用工具 {toolName}";
            }
        }
        catch
        {
            return $"调用工具 {toolName}";
        }
    }

    public async Task<ToolExecutionResult> ExecuteAsync(string toolName, string argsJson, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var doc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
            var args = doc.RootElement;

            return toolName switch
            {
                "list_apps" => await Task.Run(() => ExecuteListApps(args), token),
                "list_windows" => await Task.Run(ExecuteListWindows, token),
                "launch_app" or "launch_app_or_url" => await ExecuteLaunchAppAsync(args, token),
                "activate_window" => await Task.Run(() => ExecuteActivateWindow(args), token),
                "get_window_state" => await ExecuteGetWindowStateAsync(args, token),
                "inspect_ui_tree" => await ExecuteGetWindowStateAsync(args, token, forceNoScreenshot: true),
                "capture_screen" => await ExecuteCaptureScreenAsync(),
                "click" => await ExecuteClickAsync(args, token),
                "set_value" => await ExecuteSetValueAsync(args, token),
                "perform_secondary_action" => await ExecuteSecondaryActionAsync(args, token),
                "type_text" => await ExecuteTypeTextAsync(args, token),
                "press_key" => await ExecutePressKeyAsync(args, token),
                "scroll" => await ExecuteScrollAsync(args, token),
                "drag" => await ExecuteDragAsync(args, token),
                "wait" => await ExecuteWaitAsync(args, token),
                "control_system" => await ExecuteControlSystemAsync(args),
                "set_clipboard" => await ExecuteSetClipboardAsync(args),
                "run_powershell" => await ExecutePowerShellAsync(args, token),
                // Legacy aliases kept for compatibility
                "mouse_action" => await ExecuteLegacyMouseActionAsync(args, token),
                "keyboard_action" => await ExecuteLegacyKeyboardActionAsync(args, token),
                _ => new ToolExecutionResult($"未知内置工具：{toolName}", IsError: true)
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ToolExecutionResult($"工具 {toolName} 执行失败：{ex.Message}", IsError: true);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Window & App Discovery (Codex sky.list_apps / sky.list_windows / launch_app)
    // ═══════════════════════════════════════════════════════════════════════════

    private IntPtr GetIslandHwnd()
    {
        try
        {
            return _islandWindow.Dispatcher.Invoke(() => new WindowInteropHelper(_islandWindow).Handle);
        }
        catch { return IntPtr.Zero; }
    }

    private List<OpenWindowInfo> EnumerateVisibleWindows()
    {
        var list = new List<OpenWindowInfo>();
        IntPtr fg = GetForegroundWindow();
        IntPtr islandHwnd = GetIslandHwnd();
        int selfPid = Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == islandHwnd || !IsWindowVisible(hwnd)) return true;

            var sb = new StringBuilder(256);
            if (GetWindowText(hwnd, sb, sb.Capacity) <= 0) return true;
            string title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title) || title == "灵动岛" || title == "Program Manager" || title == "Windows Input Experience")
                return true;

            GetWindowRect(hwnd, out RECT r);
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (!IsIconic(hwnd) && (w < 60 || h < 40)) return true;

            string procName = "";
            string exePath = "";
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == selfPid) return true;
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
                try { exePath = p.MainModule?.FileName ?? ""; } catch { }
            }
            catch { }

            list.Add(new OpenWindowInfo(hwnd, title, procName, exePath, r, hwnd == fg));
            return list.Count < 45;
        }, IntPtr.Zero);

        return list;
    }

    private List<InstalledAppEntry> GetInstalledApps()
    {
        lock (_appsCacheLock)
        {
            if (_installedAppsCache != null && (DateTime.UtcNow - _installedAppsCachedUtc).TotalSeconds < 90)
                return _installedAppsCache;
        }

        var map = new Dictionary<string, InstalledAppEntry>(StringComparer.OrdinalIgnoreCase);

        void AddBuiltin(string name, string target)
        {
            if (!map.ContainsKey(name))
                map[name] = new InstalledAppEntry(name, target, name.ToLowerInvariant());
        }

        AddBuiltin("记事本 (Notepad)", "notepad.exe");
        AddBuiltin("计算器 (Calculator)", "calc.exe");
        AddBuiltin("画图 (Paint)", "mspaint.exe");
        AddBuiltin("文件资源管理器 (Explorer)", "explorer.exe");
        AddBuiltin("Microsoft Edge", "msedge.exe");
        AddBuiltin("Windows 设置 (Settings)", "ms-settings:");
        AddBuiltin("任务管理器 (Task Manager)", "taskmgr.exe");

        string[] startDirs =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs")
        };

        foreach (string dir in startDirs)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    string lower = name.ToLowerInvariant();
                    if (lower.Contains("uninstall") || lower.Contains("卸载") || lower.Contains("readme") || lower.Contains("help") || lower.Contains("帮助"))
                        continue;
                    if (!map.ContainsKey(name))
                        map[name] = new InstalledAppEntry(name, lnk, lower);
                }
            }
            catch { }
        }

        var list = map.Values.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        lock (_appsCacheLock)
        {
            _installedAppsCache = list;
            _installedAppsCachedUtc = DateTime.UtcNow;
        }
        return list;
    }

    private ToolExecutionResult ExecuteListApps(JsonElement args)
    {
        string query = args.TryGetProperty("query", out var q) ? (q.GetString() ?? "").Trim() : "";
        var openWindows = EnumerateVisibleWindows();
        var installed = GetInstalledApps();

        var sb = new StringBuilder();
        sb.AppendLine("=== 正在运行的窗口 (可直接用 window_id 绑定操作) ===");
        int openCount = 0;
        foreach (var w in openWindows)
        {
            if (!string.IsNullOrEmpty(query) &&
                !w.Title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !w.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            string tag = w.IsForeground ? "[前台]" : "";
            int width = w.Rect.Right - w.Rect.Left;
            int height = w.Rect.Bottom - w.Rect.Top;
            sb.AppendLine($"- window_id={w.Hwnd.ToInt64()} {tag} \"{Truncate(w.Title, 48)}\" ({w.ProcessName}) rect=({w.Rect.Left},{w.Rect.Top},{width}x{height})");
            openCount++;
        }
        if (openCount == 0) sb.AppendLine("(无匹配的运行中窗口)");

        sb.AppendLine();
        sb.AppendLine("=== 已安装的常用/开始菜单应用 (可用 launch_app 启动) ===");
        var matchedApps = string.IsNullOrEmpty(query)
            ? installed.Take(45).ToList()
            : installed.Where(a => a.LowerName.Contains(query.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase)).Take(30).ToList();

        if (matchedApps.Count == 0)
        {
            sb.AppendLine("(无匹配的开始菜单应用，也可直接传程序名/路径/网址给 launch_app)");
        }
        else
        {
            foreach (var app in matchedApps)
                sb.AppendLine($"- {app.DisplayName} => \"{app.LaunchTarget}\"");
        }

        return new ToolExecutionResult(sb.ToString().TrimEnd());
    }

    private ToolExecutionResult ExecuteListWindows()
    {
        var openWindows = EnumerateVisibleWindows();
        if (openWindows.Count == 0) return new ToolExecutionResult("未检测到可见桌面窗口。");

        var sb = new StringBuilder();
        foreach (var w in openWindows)
        {
            string tag = w.IsForeground ? "[前台] " : "";
            int width = w.Rect.Right - w.Rect.Left;
            int height = w.Rect.Bottom - w.Rect.Top;
            sb.AppendLine($"- window_id={w.Hwnd.ToInt64()} {tag}\"{Truncate(w.Title, 52)}\" ({w.ProcessName}) rect=({w.Rect.Left},{w.Rect.Top},{width}x{height})");
        }
        return new ToolExecutionResult(sb.ToString().TrimEnd());
    }

    private async Task<ToolExecutionResult> ExecuteLaunchAppAsync(JsonElement args, CancellationToken token)
    {
        string target = args.TryGetProperty("target", out var t) ? (t.GetString() ?? "").Trim() : "";
        if (string.IsNullOrEmpty(target))
            return new ToolExecutionResult("请提供要打开的应用名称、快捷方式路径或网址。", IsError: true);

        bool isUrl = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        // If non-URL and a matching visible window is already open, bring it to foreground directly
        if (!isUrl)
        {
            var open = EnumerateVisibleWindows();
            var existing = open.FirstOrDefault(w =>
                w.Title.Contains(target, StringComparison.OrdinalIgnoreCase) ||
                w.ProcessName.Equals(Path.GetFileNameWithoutExtension(target), StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                ForceActivateWindow(existing.Hwnd);
                _lastTargetHwnd = existing.Hwnd;
                await Task.Delay(250, token);
                string summary = BuildCompactRefreshText(existing.Hwnd, maxNodes: 45);
                return new ToolExecutionResult($"已切换到已打开的窗口：{existing.Title} (window_id={existing.Hwnd.ToInt64()})\n\n{summary}");
            }
        }

        string resolved = ResolveLaunchTarget(target);
        var beforeHwnds = EnumerateVisibleWindows().Select(w => w.Hwnd).ToHashSet();

        Process.Start(new ProcessStartInfo(resolved) { UseShellExecute = true });

        // Poll briefly for the newly spawned / activated window
        IntPtr newHwnd = IntPtr.Zero;
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(200, token);
            var after = EnumerateVisibleWindows();
            var newlyOpened = after.FirstOrDefault(w => !beforeHwnds.Contains(w.Hwnd));
            if (newlyOpened != null)
            {
                newHwnd = newlyOpened.Hwnd;
                break;
            }
            var fg = GetTargetForegroundWindow();
            if (fg != IntPtr.Zero && !beforeHwnds.Contains(fg))
            {
                newHwnd = fg;
                break;
            }
        }

        if (newHwnd == IntPtr.Zero)
            newHwnd = GetTargetForegroundWindow();

        if (newHwnd != IntPtr.Zero)
        {
            ForceActivateWindow(newHwnd);
            _lastTargetHwnd = newHwnd;
            await Task.Delay(220, token);
            string summary = BuildCompactRefreshText(newHwnd, maxNodes: 45);
            return new ToolExecutionResult($"已启动：{target} (window_id={newHwnd.ToInt64()})\n\n{summary}");
        }

        return new ToolExecutionResult($"已发起启动：{target}（窗口仍在加载中，可调用 wait 或 list_windows 查看）。");
    }

    private string ResolveLaunchTarget(string target)
    {
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ||
            File.Exists(target) || Directory.Exists(target))
            return target;

        string lower = target.ToLowerInvariant();
        string? builtin = lower switch
        {
            "记事本" or "notepad" => "notepad.exe",
            "计算器" or "calc" or "calculator" => "calc.exe",
            "画图" or "mspaint" or "paint" => "mspaint.exe",
            "设置" or "settings" => "ms-settings:",
            "文件资源管理器" or "资源管理器" or "explorer" => "explorer.exe",
            "浏览器" or "edge" or "microsoft edge" => "msedge.exe",
            "chrome" or "谷歌浏览器" => "chrome.exe",
            "终端" or "cmd" => "cmd.exe",
            "powershell" => "powershell.exe",
            _ => null
        };
        if (builtin != null) return builtin;

        var installed = GetInstalledApps();
        var exact = installed.FirstOrDefault(a => a.DisplayName.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact.LaunchTarget;

        var fuzzy = installed.FirstOrDefault(a => a.LowerName.Contains(lower, StringComparison.OrdinalIgnoreCase));
        if (fuzzy != null) return fuzzy.LaunchTarget;

        return target;
    }

    private ToolExecutionResult ExecuteActivateWindow(JsonElement args)
    {
        IntPtr hwnd = ResolveTargetWindow(args);
        if (hwnd == IntPtr.Zero)
            return new ToolExecutionResult("未找到匹配的目标窗口，请先调用 list_windows 获取正确的 window_id。", IsError: true);

        ForceActivateWindow(hwnd);
        _lastTargetHwnd = hwnd;
        Thread.Sleep(180);
        string summary = BuildCompactRefreshText(hwnd, maxNodes: 40);
        return new ToolExecutionResult($"已激活窗口 window_id={hwnd.ToInt64()}\n\n{summary}");
    }

    private IntPtr GetTargetForegroundWindow()
    {
        IntPtr islandHwnd = GetIslandHwnd();
        IntPtr fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && fg != islandHwnd && IsWindow(fg) && IsWindowVisible(fg))
            return fg;

        if (_lastTargetHwnd != IntPtr.Zero && _lastTargetHwnd != islandHwnd && IsWindow(_lastTargetHwnd) && IsWindowVisible(_lastTargetHwnd))
            return _lastTargetHwnd;

        var first = EnumerateVisibleWindows().FirstOrDefault();
        return first?.Hwnd ?? IntPtr.Zero;
    }

    private IntPtr ResolveTargetWindow(JsonElement args)
    {
        if (args.TryGetProperty("window_id", out var widProp))
        {
            long wid = 0;
            if (widProp.ValueKind == JsonValueKind.Number && widProp.TryGetInt64(out long parsed)) wid = parsed;
            else if (widProp.ValueKind == JsonValueKind.String && long.TryParse(widProp.GetString(), out long parsedStr)) wid = parsedStr;

            if (wid != 0)
            {
                IntPtr h = new IntPtr(wid);
                if (IsWindow(h)) return h;
            }
        }

        if (args.TryGetProperty("window_title", out var wtProp) && wtProp.ValueKind == JsonValueKind.String)
        {
            string kw = (wtProp.GetString() ?? "").Trim();
            if (!string.IsNullOrEmpty(kw))
            {
                var found = EnumerateVisibleWindows().FirstOrDefault(w =>
                    w.Title.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    w.ProcessName.Contains(kw, StringComparison.OrdinalIgnoreCase));
                if (found != null) return found.Hwnd;
            }
        }

        return GetTargetForegroundWindow();
    }

    private static void ForceActivateWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        try
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            else ShowWindow(hwnd, SW_SHOW);

            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd) return;

            uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            uint targetThread = GetWindowThreadProcessId(hwnd, out _);
            uint curThread = GetCurrentThreadId();

            bool attachedFg = false, attachedTarget = false;
            try
            {
                if (fgThread != 0 && fgThread != curThread)
                    attachedFg = AttachThreadInput(curThread, fgThread, true);
                if (targetThread != 0 && targetThread != curThread)
                    attachedTarget = AttachThreadInput(curThread, targetThread, true);

                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
                if (attachedFg) AttachThreadInput(curThread, fgThread, false);
            }
        }
        catch
        {
            try { SetForegroundWindow(hwnd); } catch { }
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Unified Window State Observation (Codex sky.get_window_state)
    // ═══════════════════════════════════════════════════════════════════════════

    private async Task<ToolExecutionResult> ExecuteGetWindowStateAsync(JsonElement args, CancellationToken token, bool forceNoScreenshot = false)
    {
        IntPtr hwnd = ResolveTargetWindow(args);
        if (hwnd == IntPtr.Zero)
            return new ToolExecutionResult("未找到可观测的桌面窗口，请先调用 list_apps 或 launch_app 打开目标应用。", IsError: true);

        _lastTargetHwnd = hwnd;

        bool includeText = !args.TryGetProperty("include_text", out var it) || it.ValueKind != JsonValueKind.False;
        bool includeShot = !forceNoScreenshot && (!args.TryGetProperty("include_screenshot", out var ishot) || ishot.ValueKind != JsonValueKind.False);
        bool annotate = !args.TryGetProperty("annotate_elements", out var ann) || ann.ValueKind != JsonValueKind.False;
        int maxNodes = args.TryGetProperty("max_nodes", out var mn) && mn.TryGetInt32(out int m) ? Math.Clamp(m, 20, 140) : 95;

        WindowSnapshot? snap = null;
        if (includeText)
        {
            snap = await Task.Run(() => CaptureWindowAccessibilitySnapshot(hwnd, maxNodes), token);
            if (snap != null)
            {
                lock (_snapshotLock) _lastSnapshot = snap;
            }
        }

        WindowCaptureResult? shot = null;
        if (includeShot)
        {
            IReadOnlyList<ElementOverlayBox>? overlays = null;
            if (annotate && snap != null && snap.Elements.Count > 0)
            {
                // Draw crisp Set-of-Mark badges for up to 55 interactive controls so image stays clean & readable
                overlays = snap.Elements
                    .Where(e => e.TypeShort != "Text")
                    .Take(55)
                    .Select(e => new ElementOverlayBox(e.Index, e.ScreenRect))
                    .ToList();
            }

            shot = await ScreenVisionHelper.CaptureWindowAsync(hwnd, _islandWindow, overlays);
        }

        var sb = new StringBuilder();
        if (snap != null)
        {
            sb.AppendLine(snap.FormattedTree);
        }
        else
        {
            GetWindowRect(hwnd, out var r);
            var titleSb = new StringBuilder(256);
            GetWindowText(hwnd, titleSb, titleSb.Capacity);
            sb.AppendLine($"窗口：\"{titleSb}\" (window_id={hwnd.ToInt64()}) rect=({r.Left},{r.Top},{r.Right - r.Left}x{r.Bottom - r.Top})");
        }

        if (shot != null)
        {
            sb.AppendLine();
            sb.AppendLine($"[窗口截图] 已截取目标窗口画面（窗口物理尺寸 {shot.PhysicalWidth}x{shot.PhysicalHeight}，左上角坐标 origin=({shot.OriginX},{shot.OriginY})；传 window_id={hwnd.ToInt64()} 时 x/y 使用窗口相对坐标 0..{shot.PhysicalWidth}, 0..{shot.PhysicalHeight}）。");
        }

        return new ToolExecutionResult(sb.ToString().TrimEnd(), AttachedJpegBytes: shot?.JpegBytes);
    }

    private WindowSnapshot? CaptureWindowAccessibilitySnapshot(IntPtr hwnd, int maxNodes)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;

        GetWindowRect(hwnd, out RECT winRect);
        int winW = Math.Max(1, winRect.Right - winRect.Left);
        int winH = Math.Max(1, winRect.Bottom - winRect.Top);

        var titleSb = new StringBuilder(256);
        GetWindowText(hwnd, titleSb, titleSb.Capacity);
        string title = titleSb.ToString().Trim();

        string procName = "";
        uint targetPid = 0;
        try
        {
            GetWindowThreadProcessId(hwnd, out targetPid);
            using var p = Process.GetProcessById((int)targetPid);
            procName = p.ProcessName;
        }
        catch { }

        var elements = new List<IndexedElement>(maxNodes);
        var treeLines = new List<string>(maxNodes + 12);
        string focusedSummary = "(无焦点或焦点在其它窗口)";
        string selectedText = "";
        string documentText = "";

        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root != null)
            {
                if (string.IsNullOrEmpty(title)) title = root.Current.Name ?? "";

                // 1. Capture focused element + selected text + focused document text
                try
                {
                    var focused = AutomationElement.FocusedElement;
                    if (focused != null)
                    {
                        var fc = focused.Current;
                        if (targetPid == 0 || fc.ProcessId == (int)targetPid)
                        {
                            string fType = fc.ControlType.ProgrammaticName.Replace("ControlType.", "");
                            string fName = Truncate((fc.Name ?? "").Trim(), 42);
                            string fVal = TryReadElementValue(focused, 120);
                            focusedSummary = string.IsNullOrEmpty(fVal)
                                ? $"[{fType}] \"{fName}\""
                                : $"[{fType}] \"{fName}\" val=\"{fVal}\"";

                            selectedText = TryReadSelectedText(focused, 240);
                            documentText = TryReadDocumentText(focused, 1000);
                        }
                    }
                }
                catch { }

                // 2. Breadth-first scan of visible controls within time budget
                var sw = Stopwatch.StartNew();
                var queue = new Queue<(AutomationElement El, int Depth)>();
                queue.Enqueue((root, 0));

                while (queue.Count > 0 && elements.Count < maxNodes && sw.ElapsedMilliseconds < 650)
                {
                    var (el, depth) = queue.Dequeue();
                    if (depth > 9) continue;

                    AutomationElement? child = null;
                    try { child = TreeWalker.ControlViewWalker.GetFirstChild(el); } catch { }

                    while (child != null && elements.Count < maxNodes && sw.ElapsedMilliseconds < 650)
                    {
                        try
                        {
                            var cur = child.Current;
                            if (!cur.IsOffscreen)
                            {
                                var ct = cur.ControlType;
                                var rect = cur.BoundingRectangle;

                                if (string.IsNullOrEmpty(documentText) && (ct == ControlType.Document || ct == ControlType.Edit))
                                {
                                    string dt = TryReadDocumentText(child, 900);
                                    if (!string.IsNullOrWhiteSpace(dt)) documentText = dt;
                                }

                                bool hasValidRect = !rect.IsEmpty && !double.IsNaN(rect.Left) && !double.IsInfinity(rect.Left) && rect.Width >= 5 && rect.Height >= 5;
                                bool isInteractive = ct == ControlType.Button || ct == ControlType.Edit ||
                                                     ct == ControlType.MenuItem || ct == ControlType.TabItem ||
                                                     ct == ControlType.Hyperlink || ct == ControlType.CheckBox ||
                                                     ct == ControlType.RadioButton || ct == ControlType.ComboBox ||
                                                     ct == ControlType.ListItem || ct == ControlType.TreeItem ||
                                                     ct == ControlType.Slider || ct == ControlType.Document ||
                                                     ct == ControlType.SplitButton || ct == ControlType.DataItem;

                                string name = (cur.Name ?? "").Trim();
                                bool keep = hasValidRect && (isInteractive || (ct == ControlType.Text && !string.IsNullOrEmpty(name)));

                                if (keep)
                                {
                                    string val = (ct == ControlType.Edit || ct == ControlType.ComboBox || ct == ControlType.Slider)
                                        ? TryReadElementValue(child, 50)
                                        : "";

                                    if (!string.IsNullOrEmpty(name) || isInteractive)
                                    {
                                        var actions = DetectSupportedActions(child, ct);
                                        int sx = (int)Math.Round(rect.Left);
                                        int sy = (int)Math.Round(rect.Top);
                                        int swPx = Math.Max(4, (int)Math.Round(rect.Width));
                                        int shPx = Math.Max(4, (int)Math.Round(rect.Height));
                                        int relCx = Math.Clamp((int)Math.Round(rect.Left + rect.Width * 0.5) - winRect.Left, 0, winW);
                                        int relCy = Math.Clamp((int)Math.Round(rect.Top + rect.Height * 0.5) - winRect.Top, 0, winH);
                                        string typeShort = ct.ProgrammaticName.Replace("ControlType.", "");

                                        int idx = elements.Count;
                                        var item = new IndexedElement(
                                            idx, child, typeShort, name, val,
                                            new System.Drawing.Rectangle(sx, sy, swPx, shPx),
                                            relCx, relCy, actions);
                                        elements.Add(item);
                                    }
                                }

                                queue.Enqueue((child, depth + 1));
                            }
                        }
                        catch { }

                        try { child = TreeWalker.ControlViewWalker.GetNextSibling(child); }
                        catch { child = null; }
                    }
                }
            }
        }
        catch { }

        treeLines.Add($"窗口：\"{Truncate(title, 60)}\" ({procName}) | window_id={hwnd.ToInt64()} | size={winW}x{winH}");
        treeLines.Add($"当前焦点 (focused_element)：{focusedSummary}");
        if (!string.IsNullOrWhiteSpace(selectedText))
            treeLines.Add($"当前选中文本 (selected_text)：\"{selectedText}\"");
        if (!string.IsNullOrWhiteSpace(documentText))
            treeLines.Add($"文档/编辑区内容 (document_text)：\n{documentText}");

        treeLines.Add($"可见控件（共 {elements.Count} 项，可直接传 element_index 操作）：");
        foreach (var el in elements)
        {
            string valPart = string.IsNullOrEmpty(el.ValuePreview) ? "" : $" val=\"{el.ValuePreview}\"";
            string actPart = el.Actions.Count > 0 ? $" {{{string.Join(",", el.Actions)}}}" : "";
            string namePart = string.IsNullOrEmpty(el.Name) ? "\"\"" : $"\"{Truncate(el.Name, 44)}\"";
            treeLines.Add($"[{el.Index}] [{el.TypeShort}] {namePart}{valPart} rel=({el.RelCenterX},{el.RelCenterY}){actPart}");
        }

        if (elements.Count <= 3)
            treeLines.Add("(提示：该窗口无障碍控件较少，可结合窗口截图与相对坐标 rel=(x,y) 进行精确操作)");

        return new WindowSnapshot(
            hwnd.ToInt64(),
            title,
            procName,
            winRect,
            elements,
            focusedSummary,
            selectedText,
            documentText,
            string.Join("\n", treeLines),
            DateTime.UtcNow);
    }

    private string BuildCompactRefreshText(IntPtr preferredHwnd, int maxNodes = 48)
    {
        IntPtr fg = GetTargetForegroundWindow();
        IntPtr hwnd = (fg != IntPtr.Zero && IsWindow(fg)) ? fg : preferredHwnd;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return "[操作后状态] 当前无可见前台窗口。";

        var snap = CaptureWindowAccessibilitySnapshot(hwnd, maxNodes);
        if (snap == null) return "[操作后状态] 无法读取窗口状态。";

        lock (_snapshotLock) _lastSnapshot = snap;
        _lastTargetHwnd = hwnd;
        return "[操作后最新窗口状态 (已自动刷新，编号已更新)]\n" + snap.FormattedTree;
    }

    private IndexedElement? LookupCachedElement(int index, long? expectedWindowId = null)
    {
        lock (_snapshotLock)
        {
            if (_lastSnapshot == null) return null;
            if (expectedWindowId.HasValue && expectedWindowId.Value != 0 && _lastSnapshot.WindowId != expectedWindowId.Value)
                return null;
            return _lastSnapshot.Elements.FirstOrDefault(e => e.Index == index);
        }
    }

    private static List<string> DetectSupportedActions(AutomationElement el, ControlType ct)
    {
        var actions = new List<string>(3);
        try
        {
            if (ct == ControlType.Button || ct == ControlType.MenuItem || ct == ControlType.Hyperlink || ct == ControlType.SplitButton)
                actions.Add("Invoke");
            if (ct == ControlType.Edit || ct == ControlType.ComboBox)
                actions.Add("Value");
            if (ct == ControlType.CheckBox)
            {
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp) && tp is TogglePattern toggle)
                    actions.Add($"Toggle:{toggle.Current.ToggleState}");
                else
                    actions.Add("Toggle");
            }
            if (ct == ControlType.TabItem || ct == ControlType.ListItem || ct == ControlType.RadioButton || ct == ControlType.TreeItem)
            {
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp) && sp is SelectionItemPattern sel)
                    actions.Add(sel.Current.IsSelected ? "Selected" : "Select");
            }
            if (ct == ControlType.ComboBox || ct == ControlType.TreeItem || ct == ControlType.MenuItem)
            {
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep) && ep is ExpandCollapsePattern exp)
                {
                    var st = exp.Current.ExpandCollapseState;
                    if (st == ExpandCollapseState.Collapsed) actions.Add("Expand");
                    else if (st == ExpandCollapseState.Expanded) actions.Add("Collapse");
                }
            }
        }
        catch { }
        return actions;
    }

    private static string TryReadElementValue(AutomationElement el, int maxChars)
    {
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) && vp is ValuePattern valPat)
            {
                string s = (valPat.Current.Value ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
                return Truncate(s, maxChars);
            }
        }
        catch { }
        return "";
    }

    private static string TryReadSelectedText(AutomationElement el, int maxChars)
    {
        try
        {
            if (el.TryGetCurrentPattern(TextPattern.Pattern, out var tp) && tp is TextPattern textPat)
            {
                var ranges = textPat.GetSelection();
                if (ranges != null && ranges.Length > 0)
                {
                    string s = (ranges[0].GetText(maxChars) ?? "").Trim();
                    return Truncate(s, maxChars);
                }
            }
        }
        catch { }
        return "";
    }

    private static string TryReadDocumentText(AutomationElement el, int maxChars)
    {
        try
        {
            if (el.TryGetCurrentPattern(TextPattern.Pattern, out var tp) && tp is TextPattern textPat)
            {
                string s = (textPat.DocumentRange.GetText(maxChars) ?? "").Trim();
                return Truncate(s, maxChars);
            }
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) && vp is ValuePattern valPat)
            {
                string s = (valPat.Current.Value ?? "").Trim();
                return Truncate(s, maxChars);
            }
        }
        catch { }
        return "";
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Act & Refresh UI Interaction Tools
    // ═══════════════════════════════════════════════════════════════════════════

    private async Task<ToolExecutionResult> ExecuteClickAsync(JsonElement args, CancellationToken token)
    {
        IntPtr hwnd = ResolveTargetWindow(args);
        bool autoRefresh = !args.TryGetProperty("auto_refresh", out var ar) || ar.ValueKind != JsonValueKind.False;
        string button = (args.TryGetProperty("button", out var bp) ? bp.GetString() : "left")?.ToLowerInvariant() ?? "left";
        int clickCount = args.TryGetProperty("click_count", out var cc) && cc.TryGetInt32(out int cVal) ? Math.Clamp(cVal, 1, 3) : 1;

        if (hwnd != IntPtr.Zero)
        {
            ForceActivateWindow(hwnd);
            _lastTargetHwnd = hwnd;
            await Task.Delay(70, token);
        }

        int physX, physY;
        string targetDesc;

        if (args.TryGetProperty("element_index", out var idxProp) && idxProp.TryGetInt32(out int elemIdx))
        {
            var cached = LookupCachedElement(elemIdx);
            if (cached == null)
                return new ToolExecutionResult($"未找到缓存的元素编号 [{elemIdx}]，请先调用 get_window_state 获取最新编号。", IsError: true);

            // Re-read live bounding rect from AutomationElement in case layout shifted
            var liveRect = cached.ScreenRect;
            try
            {
                if (cached.Element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var sip) && sip is ScrollItemPattern scrollItem)
                {
                    var curRectCheck = cached.Element.Current.BoundingRectangle;
                    if (curRectCheck.IsEmpty || cached.Element.Current.IsOffscreen)
                        scrollItem.ScrollIntoView();
                }

                var fresh = cached.Element.Current.BoundingRectangle;
                if (!fresh.IsEmpty && fresh.Width >= 4 && fresh.Height >= 4)
                    liveRect = new System.Drawing.Rectangle((int)Math.Round(fresh.Left), (int)Math.Round(fresh.Top), (int)Math.Round(fresh.Width), (int)Math.Round(fresh.Height));
            }
            catch { }

            physX = liveRect.Left + liveRect.Width / 2;
            physY = liveRect.Top + liveRect.Height / 2;
            targetDesc = $"元素 [{elemIdx}] \"{Truncate(cached.Name, 26)}\" ({physX},{physY})";
        }
        else
        {
            if (!args.TryGetProperty("x", out var xv) || !xv.TryGetDouble(out double rawX) ||
                !args.TryGetProperty("y", out var yv) || !yv.TryGetDouble(out double rawY))
            {
                return new ToolExecutionResult("click 需要提供 element_index 或 (x, y) 坐标。", IsError: true);
            }

            (physX, physY) = ResolveCoords(args, hwnd, rawX, rawY);
            targetDesc = $"坐标 ({physX},{physY})";
        }

        await Task.Run(() => PerformMouseClick(physX, physY, button, clickCount), token);

        string header = $"已{(clickCount == 2 ? "双击" : "点击")}{(button == "right" ? "右键" : button == "middle" ? "中键" : "")} {targetDesc}";
        if (!autoRefresh) return new ToolExecutionResult(header);

        await Task.Delay(280, token);
        string refresh = await Task.Run(() => BuildCompactRefreshText(hwnd), token);
        return new ToolExecutionResult($"{header}\n\n{refresh}");
    }

    private async Task<ToolExecutionResult> ExecuteSetValueAsync(JsonElement args, CancellationToken token)
    {
        if (!args.TryGetProperty("element_index", out var idxProp) || !idxProp.TryGetInt32(out int elemIdx))
            return new ToolExecutionResult("set_value 需要提供 element_index。", IsError: true);

        string value = args.TryGetProperty("value", out var vp) ? (vp.GetString() ?? "") : "";
        bool pressEnter = args.TryGetProperty("press_enter", out var pe) && pe.ValueKind == JsonValueKind.True;
        bool autoRefresh = !args.TryGetProperty("auto_refresh", out var ar) || ar.ValueKind != JsonValueKind.False;

        IntPtr hwnd = ResolveTargetWindow(args);
        if (hwnd != IntPtr.Zero)
        {
            ForceActivateWindow(hwnd);
            _lastTargetHwnd = hwnd;
            await Task.Delay(70, token);
        }

        var cached = LookupCachedElement(elemIdx);
        if (cached == null)
            return new ToolExecutionResult($"未找到元素编号 [{elemIdx}]，请先调用 get_window_state 获取最新编号。", IsError: true);

        bool appliedViaUia = false;
        try
        {
            if (cached.Element.TryGetCurrentPattern(ValuePattern.Pattern, out var pat) && pat is ValuePattern valPat && !valPat.Current.IsReadOnly)
            {
                cached.Element.SetFocus();
                valPat.SetValue(value);
                Thread.Sleep(50);
                string readBack = valPat.Current.Value ?? "";
                if (string.Equals(readBack, value, StringComparison.Ordinal))
                    appliedViaUia = true;
            }
        }
        catch { }

        if (!appliedViaUia)
        {
            // Universal fallback: click element center -> Ctrl+A -> Backspace -> type/paste text
            var liveRect = cached.ScreenRect;
            try
            {
                var fresh = cached.Element.Current.BoundingRectangle;
                if (!fresh.IsEmpty && fresh.Width >= 4 && fresh.Height >= 4)
                    liveRect = new System.Drawing.Rectangle((int)Math.Round(fresh.Left), (int)Math.Round(fresh.Top), (int)Math.Round(fresh.Width), (int)Math.Round(fresh.Height));
            }
            catch { }

            int cx = liveRect.Left + liveRect.Width / 2;
            int cy = liveRect.Top + liveRect.Height / 2;
            await Task.Run(() =>
            {
                PerformMouseClick(cx, cy, "left", 1);
                Thread.Sleep(70);
                SendHotkey("Ctrl+A");
                Thread.Sleep(40);
                SendHotkey("Backspace");
                Thread.Sleep(35);
            }, token);

            if (!string.IsNullOrEmpty(value))
                await TypeTextSmartAsync(value, token);
        }

        if (pressEnter)
        {
            await Task.Delay(50, token);
            await Task.Run(() => SendHotkey("Enter"), token);
        }

        string header = $"已向 [{elemIdx}] \"{Truncate(cached.Name, 20)}\" 填入 \"{Truncate(value, 36)}\"{(pressEnter ? " 并回车" : "")}";
        if (!autoRefresh) return new ToolExecutionResult(header);

        await Task.Delay(280, token);
        string refresh = await Task.Run(() => BuildCompactRefreshText(hwnd), token);
        return new ToolExecutionResult($"{header}\n\n{refresh}");
    }

    private async Task<ToolExecutionResult> ExecuteSecondaryActionAsync(JsonElement args, CancellationToken token)
    {
        if (!args.TryGetProperty("element_index", out var idxProp) || !idxProp.TryGetInt32(out int elemIdx))
            return new ToolExecutionResult("perform_secondary_action 需要提供 element_index。", IsError: true);

        string action = (args.TryGetProperty("action", out var ap) ? ap.GetString() : "Invoke")?.Trim() ?? "Invoke";
        bool autoRefresh = !args.TryGetProperty("auto_refresh", out var ar) || ar.ValueKind != JsonValueKind.False;

        IntPtr hwnd = ResolveTargetWindow(args);
        if (hwnd != IntPtr.Zero)
        {
            ForceActivateWindow(hwnd);
            _lastTargetHwnd = hwnd;
            await Task.Delay(60, token);
        }

        var cached = LookupCachedElement(elemIdx);
        if (cached == null)
            return new ToolExecutionResult($"未找到元素编号 [{elemIdx}]，请先调用 get_window_state 获取最新编号。", IsError: true);

        string outcome = await Task.Run(() =>
        {
            string actLower = action.ToLowerInvariant();
            var el = cached.Element;
            switch (actLower)
            {
                case "invoke":
                    if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var inv) && inv is InvokePattern ip) { ip.Invoke(); return "Invoke 成功"; }
                    PerformMouseClick(cached.ScreenRect.Left + cached.ScreenRect.Width / 2, cached.ScreenRect.Top + cached.ScreenRect.Height / 2, "left", 1);
                    return "通过点击触发";
                case "expand":
                    if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ex) && ex is ExpandCollapsePattern ep) { ep.Expand(); return "已展开"; }
                    return "该控件不支持 Expand";
                case "collapse":
                    if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var co) && co is ExpandCollapsePattern cp) { cp.Collapse(); return "已折叠"; }
                    return "该控件不支持 Collapse";
                case "toggle":
                    if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tg) && tg is TogglePattern tp) { tp.Toggle(); return $"已切换状态为 {tp.Current.ToggleState}"; }
                    PerformMouseClick(cached.ScreenRect.Left + cached.ScreenRect.Width / 2, cached.ScreenRect.Top + cached.ScreenRect.Height / 2, "left", 1);
                    return "通过点击切换";
                case "select":
                    if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sl) && sl is SelectionItemPattern sp) { sp.Select(); return "已选中"; }
                    PerformMouseClick(cached.ScreenRect.Left + cached.ScreenRect.Width / 2, cached.ScreenRect.Top + cached.ScreenRect.Height / 2, "left", 1);
                    return "通过点击选中";
                case "focus":
                    el.SetFocus();
                    return "已聚焦";
                case "scrollintoview":
                case "scroll_into_view":
                    if (el.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var sc) && sc is ScrollItemPattern scp) { scp.ScrollIntoView(); return "已滚动至可见区域"; }
                    return "该控件不支持 ScrollIntoView";
                default:
                    return $"不支持的动作：{action}";
            }
        }, token);

        string header = $"元素 [{elemIdx}] \"{Truncate(cached.Name, 22)}\" {action}：{outcome}";
        if (!autoRefresh) return new ToolExecutionResult(header);

        await Task.Delay(250, token);
        string refresh = await Task.Run(() => BuildCompactRefreshText(hwnd), token);
        return new ToolExecutionResult($"{header}\n\n{refresh}");
    }

    private async Task<ToolExecutionResult> ExecuteTypeTextAsync(JsonElement args, CancellationToken token)
    {
        string text = args.TryGetProperty("text", out var tp) ? (tp.GetString() ?? "") : "";
        if (string.IsNullOrEmpty(text))
            return new ToolExecutionResult("text 不能为空。", IsError: true);

        bool clearFirst = args.TryGetProperty("clear_first", out var cf) && cf.ValueKind == JsonValueKind.True;
        bool pressEnter = args.TryGetProperty("press_enter", out var pe) && pe.ValueKind == JsonValueKind.True;
        bool autoRefresh = !args.TryGetProperty("auto_refresh", out var ar) || ar.ValueKind != JsonValueKind.False;

        IntPtr hwnd = ResolveTargetWindow(args);
        if (hwnd != IntPtr.Zero)
        {
            ForceActivateWindow(hwnd);
            _lastTargetHwnd = hwnd;
            await Task.Delay(70, token);
        }

        if (clearFirst)
        {
            await Task.Run(() =>
            {
                SendHotkey("Ctrl+A");
                Thread.Sleep(40);
                SendHotkey("Backspace");
                Thread.Sleep(35);
            }, token);
        }

        await TypeTextSmartAsync(text, token);

        if (pressEnter)
        {
            await Task.Delay(50, token);
            await Task.Run(() => SendHotkey("Enter"), token);
        }

        string header = $"已输入文本 \"{Truncate(text, 40)}\"{(pressEnter ? " 并回车" : "")}";
        if (!autoRefresh) return new ToolExecutionResult(header);

        await Task.Delay(260, token);
        string refresh = await Task.Run(() => BuildCompactRefreshText(hwnd), token);
        return new ToolExecutionResult($"{header}\n\n{refresh}");
    }

    private async Task TypeTextSmartAsync(string text, CancellationToken token)
    {
        // For longer or multiline text, atomic clipboard paste (saving & restoring original text) is faster and 100% IME-proof
        if (text.Length > 45 || text.Contains('\n'))
        {
            string? savedClip = null;
            bool hadText = false;
            await _islandWindow.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        hadText = true;
                        savedClip = Clipboard.GetText();
                    }
                    Clipboard.SetText(text);
                }
                catch { }
            });

            await Task.Delay(35, token);
            await Task.Run(() => SendHotkey("Ctrl+V"), token);
            await Task.Delay(90, token);

            if (hadText && savedClip != null)
            {
                _ = _islandWindow.Dispatcher.BeginInvoke(() =>
                {
                    try { Clipboard.SetText(savedClip); } catch { }
                });
            }
            return;
        }

        await Task.Run(() => SendUnicodeText(text), token);
    }

    private async Task<ToolExecutionResult> ExecutePressKeyAsync(JsonElement args, CancellationToken token)
    {
        string key = args.TryGetProperty("key", out var kp) ? (kp.GetString() ?? "").Trim() : "";
        if (string.IsNullOrEmpty(key))
            return new ToolExecutionResult("key 不能为空。", IsError: true);

        int repeat = args.TryGetProperty("repeat", out var rp) && rp.TryGetInt32(out int rv) ? Math.Clamp(rv, 1, 10) : 1;
        bool autoRefresh = !args.TryGetProperty("auto_refresh", out var ar) || ar.ValueKind != JsonValueKind.False;

        IntPtr hwnd = ResolveTargetWindow(args);
        if (hwnd != IntPtr.Zero)
        {
            ForceActivateWindow(hwnd);
            _lastTargetHwnd = hwnd;
            await Task.Delay(60, token);
        }

        await Task.Run(() =>
        {
            for (int i = 0; i < repeat; i++)
            {
                SendHotkey(key);
                if (i + 1 < repeat) Thread.Sleep(55);
            }
        }, token);

        string header = repeat > 1 ? $"已连按 {repeat} 次快捷键 {key}" : $"已发送按键 {key}";
        if (!autoRefresh) return new ToolExecutionResult(header);

        await Task.Delay(250, token);
        string refresh = await Task.Run(() => BuildCompactRefreshText(hwnd), token);
        return new ToolExecutionResult($"{header}\n\n{refresh}");
    }

    private async Task<ToolExecutionResult> ExecuteScrollAsync(JsonElement args, CancellationToken token)
    {
        IntPtr hwnd = ResolveTargetWindow(args);
        bool autoRefresh = !args.TryGetProperty("auto_refresh", out var ar) || ar.ValueKind != JsonValueKind.False;

        if (hwnd != IntPtr.Zero)
        {
            ForceActivateWindow(hwnd);
            _lastTargetHwnd = hwnd;
            await Task.Delay(60, token);
        }

        int scrollY = args.TryGetProperty("scroll_y", out var sy) && sy.TryGetInt32(out int syVal) ? syVal : 480;
        int scrollX = args.TryGetProperty("scroll_x", out var sx) && sx.TryGetInt32(out int sxVal) ? sxVal : 0;

        int physX, physY;
        if (args.TryGetProperty("x", out var xv) && xv.TryGetDouble(out double rx) &&
            args.TryGetProperty("y", out var yv) && yv.TryGetDouble(out double ry))
        {
            (physX, physY) = ResolveCoords(args, hwnd, rx, ry);
        }
        else if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT r))
        {
            physX = (r.Left + r.Right) / 2;
            physY = (r.Top + r.Bottom) / 2;
        }
        else
        {
            var b = (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens[0]).Bounds;
            physX = b.Left + b.Width / 2;
            physY = b.Top + b.Height / 2;
        }

        await Task.Run(() =>
        {
            var (absX, absY) = ToAbsoluteVirtualCoords(physX, physY);
            SendMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
            Thread.Sleep(25);
            // Positive scroll_y = scroll down (Windows WHEEL uses negative delta for down)
            if (scrollY != 0)
                SendMouse(absX, absY, MOUSEEVENTF_WHEEL, unchecked((uint)(-scrollY)));
            if (scrollX != 0)
                SendMouse(absX, absY, MOUSEEVENTF_HWHEEL, unchecked((uint)scrollX));
        }, token);

        string header = $"已在 ({physX},{physY}) 滚动 (scroll_y={scrollY}, scroll_x={scrollX})";
        if (!autoRefresh) return new ToolExecutionResult(header);

        await Task.Delay(260, token);
        string refresh = await Task.Run(() => BuildCompactRefreshText(hwnd), token);
        return new ToolExecutionResult($"{header}\n\n{refresh}");
    }

    private async Task<ToolExecutionResult> ExecuteDragAsync(JsonElement args, CancellationToken token)
    {
        if (!args.TryGetProperty("from_x", out var fx) || !fx.TryGetDouble(out double fromX) ||
            !args.TryGetProperty("from_y", out var fy) || !fy.TryGetDouble(out double fromY) ||
            !args.TryGetProperty("to_x", out var tx) || !tx.TryGetDouble(out double toX) ||
            !args.TryGetProperty("to_y", out var ty) || !ty.TryGetDouble(out double toY))
            return new ToolExecutionResult("drag 需要提供 from_x, from_y, to_x, to_y。", IsError: true);

        bool autoRefresh = !args.TryGetProperty("auto_refresh", out var ar) || ar.ValueKind != JsonValueKind.False;
        IntPtr hwnd = ResolveTargetWindow(args);
        if (hwnd != IntPtr.Zero)
        {
            ForceActivateWindow(hwnd);
            _lastTargetHwnd = hwnd;
            await Task.Delay(60, token);
        }

        var (p1x, p1y) = ResolveCoords(args, hwnd, fromX, fromY);
        var (p2x, p2y) = ResolveCoords(args, hwnd, toX, toY);

        await Task.Run(() =>
        {
            var (a1x, a1y) = ToAbsoluteVirtualCoords(p1x, p1y);
            SendMouse(a1x, a1y, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
            Thread.Sleep(30);
            SendMouse(a1x, a1y, MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
            Thread.Sleep(50);

            const int steps = 12;
            for (int i = 1; i <= steps; i++)
            {
                int ix = p1x + (int)Math.Round((p2x - p1x) * (i / (double)steps));
                int iy = p1y + (int)Math.Round((p2y - p1y) * (i / (double)steps));
                var (ax, ay) = ToAbsoluteVirtualCoords(ix, iy);
                SendMouse(ax, ay, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(14);
            }

            var (a2x, a2y) = ToAbsoluteVirtualCoords(p2x, p2y);
            SendMouse(a2x, a2y, MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
        }, token);

        string header = $"已从 ({p1x},{p1y}) 拖拽到 ({p2x},{p2y})";
        if (!autoRefresh) return new ToolExecutionResult(header);

        await Task.Delay(250, token);
        string refresh = await Task.Run(() => BuildCompactRefreshText(hwnd), token);
        return new ToolExecutionResult($"{header}\n\n{refresh}");
    }

    private async Task<ToolExecutionResult> ExecuteWaitAsync(JsonElement args, CancellationToken token)
    {
        double sec = args.TryGetProperty("seconds", out var sp) && sp.TryGetDouble(out double sv) ? Math.Clamp(sv, 0.2, 8.0) : 1.5;
        await Task.Delay(TimeSpan.FromSeconds(sec), token);

        IntPtr hwnd = ResolveTargetWindow(args);
        if (hwnd != IntPtr.Zero)
        {
            string refresh = await Task.Run(() => BuildCompactRefreshText(hwnd), token);
            return new ToolExecutionResult($"已等待 {sec:0.#} 秒。\n\n{refresh}");
        }
        return new ToolExecutionResult($"已等待 {sec:0.#} 秒。");
    }

    private async Task<ToolExecutionResult> ExecuteCaptureScreenAsync()
    {
        var screen = await _islandWindow.Dispatcher.InvokeAsync(() => ScreenVisionHelper.CaptureMonitorAsync(_islandWindow)).Task.Unwrap();
        if (screen == null)
            return new ToolExecutionResult("截屏失败，请稍后重试。", IsError: true);

        var bounds = (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens[0]).Bounds;
        string msg = $"已截取完整主屏幕。物理分辨率：{bounds.Width}x{bounds.Height}（坐标范围 x: 0..{bounds.Width - 1}, y: 0..{bounds.Height - 1}；传 coordinate_space=\"screen\" 或 \"normalized\"）。";
        return new ToolExecutionResult(msg, AttachedJpegBytes: screen.JpegBytes);
    }

    private async Task<ToolExecutionResult> ExecuteControlSystemAsync(JsonElement args)
    {
        string action = (args.TryGetProperty("action", out var a) ? a.GetString() : "")?.ToLowerInvariant() ?? "";
        switch (action)
        {
            case "set_volume":
                if (args.TryGetProperty("value", out var v) && v.TryGetDouble(out double vol))
                {
                    _sysMonitor.SetVolume(Math.Clamp(vol, 0, 100));
                    return new ToolExecutionResult($"已将系统音量设置为 {Math.Clamp(vol, 0, 100):F0}%");
                }
                return new ToolExecutionResult("缺少音量参数 value (0-100)", IsError: true);
            case "get_volume":
                return new ToolExecutionResult($"当前系统音量：{_sysMonitor.GetCurrentVolume():F0}%");
            case "media_play_pause":
                await _media.TogglePlayPauseAsync();
                return new ToolExecutionResult("已切换媒体播放/暂停状态");
            case "media_next":
                await _media.NextTrackAsync();
                return new ToolExecutionResult("已切换到下一曲");
            case "media_previous":
                await _media.PreviousTrackAsync();
                return new ToolExecutionResult("已切换到上一曲");
            case "get_clipboard":
                string clip = await _islandWindow.Dispatcher.InvokeAsync(() =>
                {
                    try { return Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
                    catch { return ""; }
                });
                return new ToolExecutionResult(string.IsNullOrEmpty(clip) ? "剪贴板当前为空或非文本。" : Truncate(clip, 1500));
            default:
                return new ToolExecutionResult($"不支持的系统控制动作：{action}", IsError: true);
        }
    }

    private async Task<ToolExecutionResult> ExecuteSetClipboardAsync(JsonElement args)
    {
        string text = args.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        await _islandWindow.Dispatcher.InvokeAsync(() => Clipboard.SetText(text));
        return new ToolExecutionResult($"已写入剪贴板（{text.Length} 字符）。");
    }

    private static async Task<ToolExecutionResult> ExecutePowerShellAsync(JsonElement args, CancellationToken token)
    {
        string command = args.TryGetProperty("command", out var c) ? (c.GetString() ?? "").Trim() : "";
        if (string.IsNullOrEmpty(command))
            return new ToolExecutionResult("命令不能为空。", IsError: true);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        using var proc = Process.Start(psi);
        if (proc == null) return new ToolExecutionResult("无法启动 PowerShell。", IsError: true);

        var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
        await proc.WaitForExitAsync(cts.Token);

        string stdout = (await outTask).Trim();
        string stderr = (await errTask).Trim();
        string combined = string.IsNullOrEmpty(stderr) ? stdout : $"{stdout}\n[stderr]\n{stderr}".Trim();
        if (string.IsNullOrEmpty(combined)) combined = $"(执行完成，退出码 {proc.ExitCode})";
        return new ToolExecutionResult(Truncate(combined, 2000), IsError: proc.ExitCode != 0);
    }

    // Legacy compatibility wrappers if an older model or prompt emits mouse_action / keyboard_action
    private async Task<ToolExecutionResult> ExecuteLegacyMouseActionAsync(JsonElement args, CancellationToken token)
    {
        string action = (args.TryGetProperty("action", out var a) ? a.GetString() : "click")?.ToLowerInvariant() ?? "click";
        if (action == "scroll") return await ExecuteScrollAsync(args, token);
        if (action == "drag") return await ExecuteDragAsync(args, token);

        bool normalized = args.TryGetProperty("normalized", out var n) && n.ValueKind == JsonValueKind.True;
        double rx = args.TryGetProperty("x", out var xv) && xv.TryGetDouble(out double xd) ? xd : 500;
        double ry = args.TryGetProperty("y", out var yv) && yv.TryGetDouble(out double yd) ? yd : 500;
        var primary = (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens[0]).Bounds;
        int px = normalized ? primary.Left + (int)Math.Round(Math.Clamp(rx, 0, 1000) / 1000.0 * primary.Width) : (int)Math.Round(rx);
        int py = normalized ? primary.Top + (int)Math.Round(Math.Clamp(ry, 0, 1000) / 1000.0 * primary.Height) : (int)Math.Round(ry);

        await Task.Run(() =>
        {
            if (action == "move")
            {
                var (ax, ay) = ToAbsoluteVirtualCoords(px, py);
                SendMouse(ax, ay, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
            }
            else if (action == "double_click") PerformMouseClick(px, py, "left", 2);
            else if (action == "right_click") PerformMouseClick(px, py, "right", 1);
            else PerformMouseClick(px, py, "left", 1);
        }, token);

        await Task.Delay(250, token);
        string refresh = await Task.Run(() => BuildCompactRefreshText(GetTargetForegroundWindow()), token);
        return new ToolExecutionResult($"已执行鼠标 {action} ({px},{py})\n\n{refresh}");
    }

    private async Task<ToolExecutionResult> ExecuteLegacyKeyboardActionAsync(JsonElement args, CancellationToken token)
    {
        if (args.TryGetProperty("text", out var txt) && !string.IsNullOrEmpty(txt.GetString()))
            return await ExecuteTypeTextAsync(args, token);
        if (args.TryGetProperty("hotkey", out var hk) && !string.IsNullOrEmpty(hk.GetString()))
        {
            string fake = JsonSerializer.Serialize(new { key = hk.GetString() });
            using var doc = JsonDocument.Parse(fake);
            return await ExecutePressKeyAsync(doc.RootElement, token);
        }
        return new ToolExecutionResult("请提供 text 或 hotkey 参数。", IsError: true);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Low-Level Input Primitives
    // ═══════════════════════════════════════════════════════════════════════════

    private static (int PhysX, int PhysY) ResolveCoords(JsonElement args, IntPtr hwnd, double rawX, double rawY)
    {
        string space = (args.TryGetProperty("coordinate_space", out var cs) ? cs.GetString() : "")?.ToLowerInvariant() ?? "";
        bool normalized = space == "normalized" || (args.TryGetProperty("normalized", out var n) && n.ValueKind == JsonValueKind.True);

        if (normalized)
        {
            if (hwnd != IntPtr.Zero && space != "screen" && GetWindowRect(hwnd, out RECT wr))
            {
                int w = Math.Max(1, wr.Right - wr.Left);
                int h = Math.Max(1, wr.Bottom - wr.Top);
                return (wr.Left + (int)Math.Round(Math.Clamp(rawX, 0, 1000) / 1000.0 * w),
                        wr.Top + (int)Math.Round(Math.Clamp(rawY, 0, 1000) / 1000.0 * h));
            }
            var primary = (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens[0]).Bounds;
            return (primary.Left + (int)Math.Round(Math.Clamp(rawX, 0, 1000) / 1000.0 * primary.Width),
                    primary.Top + (int)Math.Round(Math.Clamp(rawY, 0, 1000) / 1000.0 * primary.Height));
        }

        if (space == "screen")
            return ((int)Math.Round(rawX), (int)Math.Round(rawY));

        // Default when window_id is active: window-relative coordinates (matching Codex window2 API!)
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT winR))
            return (winR.Left + (int)Math.Round(rawX), winR.Top + (int)Math.Round(rawY));

        return ((int)Math.Round(rawX), (int)Math.Round(rawY));
    }

    private static void PerformMouseClick(int physX, int physY, string button, int clickCount)
    {
        var (absX, absY) = ToAbsoluteVirtualCoords(physX, physY);
        uint downFlag = button switch
        {
            "right" or "r" => MOUSEEVENTF_RIGHTDOWN,
            "middle" or "m" => MOUSEEVENTF_MIDDLEDOWN,
            _ => MOUSEEVENTF_LEFTDOWN
        };
        uint upFlag = button switch
        {
            "right" or "r" => MOUSEEVENTF_RIGHTUP,
            "middle" or "m" => MOUSEEVENTF_MIDDLEUP,
            _ => MOUSEEVENTF_LEFTUP
        };

        SendMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
        Thread.Sleep(28);
        for (int i = 0; i < clickCount; i++)
        {
            SendMouse(absX, absY, downFlag | upFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
            if (i + 1 < clickCount) Thread.Sleep(55);
        }
    }

    private static (int AbsX, int AbsY) ToAbsoluteVirtualCoords(int physX, int physY)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        int ax = (int)Math.Round((physX - vx) * 65535.0 / Math.Max(1, vw - 1));
        int ay = (int)Math.Round((physY - vy) * 65535.0 / Math.Max(1, vh - 1));
        return (Math.Clamp(ax, 0, 65535), Math.Clamp(ay, 0, 65535));
    }

    private static void SendMouse(int absX, int absY, uint flags, uint mouseData)
    {
        var input = new INPUT[]
        {
            new()
            {
                type = INPUT_MOUSE,
                u = new InputUnion
                {
                    mi = new MOUSEINPUT { dx = absX, dy = absY, dwFlags = flags, mouseData = mouseData }
                }
            }
        };
        SendInput(1, input, Marshal.SizeOf<INPUT>());
    }

    private static void SendUnicodeText(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = 0x0D } } });
                inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = 0x0D, dwFlags = KEYEVENTF_KEYUP } } });
                continue;
            }
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } } });
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } });
        }
        if (inputs.Count > 0)
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static void SendHotkey(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var keys = new List<(ushort Vk, bool Extended)>();
        foreach (string p in parts)
        {
            var mapped = MapKeyToVk(p);
            if (mapped.Vk != 0) keys.Add(mapped);
        }
        if (keys.Count == 0) return;

        var inputs = new List<INPUT>(keys.Count * 2);
        foreach (var (vk, ext) in keys)
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = ext ? KEYEVENTF_EXTENDEDKEY : 0 } } });
        for (int i = keys.Count - 1; i >= 0; i--)
        {
            var (vk, ext) = keys[i];
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_KEYUP | (ext ? KEYEVENTF_EXTENDEDKEY : 0) } } });
        }

        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static (ushort Vk, bool Extended) MapKeyToVk(string token)
    {
        string k = token.Trim().ToLowerInvariant();
        if (k.Length == 1)
        {
            char c = char.ToUpperInvariant(k[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return (c, false);
        }
        return k switch
        {
            "ctrl" or "control" or "control_l" => (0xA2, false),
            "control_r" => (0xA3, true),
            "alt" or "menu" or "alt_l" => (0xA4, false),
            "alt_r" => (0xA5, true),
            "shift" or "shift_l" => (0xA0, false),
            "shift_r" => (0xA1, false),
            "win" or "meta" or "super" or "cmd" => (0x5B, true),
            "enter" or "return" or "kp_enter" or "numpad_enter" => (0x0D, false),
            "esc" or "escape" => (0x1B, false),
            "tab" => (0x09, false),
            "space" => (0x20, false),
            "backspace" or "back" => (0x08, false),
            "delete" or "del" => (0x2E, true),
            "insert" => (0x2D, true),
            "up" => (0x26, true),
            "down" => (0x28, true),
            "left" => (0x25, true),
            "right" => (0x27, true),
            "home" => (0x24, true),
            "end" => (0x23, true),
            "pageup" or "pgup" or "prior" => (0x21, true),
            "pagedown" or "pgdn" or "next" => (0x22, true),
            "period" or "." => (0xBE, false),
            "comma" or "," => (0xBC, false),
            "slash" or "/" => (0xBF, false),
            "minus" or "-" => (0xBD, false),
            "equal" or "=" => (0xBB, false),
            "semicolon" or ";" => (0xBA, false),
            "kp_0" or "numpad_0" => (0x60, false),
            "kp_1" or "numpad_1" => (0x61, false),
            "kp_2" or "numpad_2" => (0x62, false),
            "kp_3" or "numpad_3" => (0x63, false),
            "kp_4" or "numpad_4" => (0x64, false),
            "kp_5" or "numpad_5" => (0x65, false),
            "kp_6" or "numpad_6" => (0x66, false),
            "kp_7" or "numpad_7" => (0x67, false),
            "kp_8" or "numpad_8" => (0x68, false),
            "kp_9" or "numpad_9" => (0x69, false),
            "f1" => (0x70, false), "f2" => (0x71, false), "f3" => (0x72, false), "f4" => (0x73, false),
            "f5" => (0x74, false), "f6" => (0x75, false), "f7" => (0x76, false), "f8" => (0x77, false),
            "f9" => (0x78, false), "f10" => (0x79, false), "f11" => (0x7A, false), "f12" => (0x7B, false),
            _ => (0, false)
        };
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ═══════════════════════════════════════════════════════════════════════════
    // Codex-Style Window2 Tool Schemas
    // ═══════════════════════════════════════════════════════════════════════════

    private static readonly ToolDefinition[] BuiltInTools =
    {
        new("list_apps",
            "扫描当前运行中的窗口（含 window_id）以及电脑上已安装的开始菜单/系统应用。操作某个软件前优先调用此工具定位应用或 window_id。",
            """{"type":"object","properties":{"query":{"type":"string","description":"可选关键字，用于过滤应用名或窗口标题（如 微信、Edge、记事本、网易云）"}},"required":[]}""",
            ToolRiskLevel.Safe, "Computer Use"),

        new("list_windows",
            "列出当前所有可见桌面窗口的 window_id、标题、进程名和位置尺寸。",
            """{"type":"object","properties":{},"required":[]}""",
            ToolRiskLevel.Safe, "Computer Use"),

        new("launch_app",
            "启动指定应用（支持开始菜单应用名、程序路径、常见中文名或 https:// 网址）；若该应用窗口已打开则直接激活并自动返回最新窗口状态。",
            """{"type":"object","properties":{"target":{"type":"string","description":"应用名、快捷方式/exe 路径或 https:// 网址"}},"required":["target"]}""",
            ToolRiskLevel.Safe, "Computer Use"),

        new("activate_window",
            "将指定 window_id 或标题关键字的窗口切换到前台激活并返回最新窗口状态。",
            """{"type":"object","properties":{"window_id":{"type":"integer","description":"目标窗口句柄 window_id"},"window_title":{"type":"string","description":"可选，按标题关键字匹配窗口"}},"required":[]}""",
            ToolRiskLevel.Safe, "Computer Use"),

        new("get_window_state",
            "【核心观测工具】读取目标窗口的结构化状态：包含带编号 [0],[1],[2]... 的无障碍控件树、当前焦点 focused_element、选中文本、文档正文 document_text，以及窗口级高清截图（自动带编号标注）。",
            """{"type":"object","properties":{"window_id":{"type":"integer","description":"目标窗口 window_id（省略则观测当前活动窗口）"},"window_title":{"type":"string","description":"可选窗口标题关键字"},"include_text":{"type":"boolean","description":"是否读取编号无障碍控件树与焦点/文档内容，默认 true"},"include_screenshot":{"type":"boolean","description":"是否截取窗口高清截图，默认 true；纯文本模型或只需控件树时可设 false"},"annotate_elements":{"type":"boolean","description":"是否在截图上叠加编号角标，默认 true"},"max_nodes":{"type":"integer","description":"最大控件节点数(20-140)，默认 95"}},"required":[]}""",
            ToolRiskLevel.Safe, "Computer Use"),

        new("click",
            "在目标窗口中点击控件或坐标（自动激活窗口，并在点击后自动等待并回传最新窗口状态）。强烈优先使用 get_window_state 返回的 element_index；若控件树缺失再使用窗口相对坐标 (x, y)。",
            """{"type":"object","properties":{"window_id":{"type":"integer","description":"目标窗口 window_id"},"element_index":{"type":"integer","description":"推荐：最新窗口状态中的控件编号 [index]"},"x":{"type":"number","description":"窗口相对 X 坐标（仅当不传 element_index 时使用）"},"y":{"type":"number","description":"窗口相对 Y 坐标（仅当不传 element_index 时使用）"},"button":{"type":"string","enum":["left","right","middle"],"description":"鼠标按键，默认 left"},"click_count":{"type":"integer","description":"点击次数，1=单击，2=双击，默认 1"},"coordinate_space":{"type":"string","enum":["window","screen","normalized"],"description":"坐标空间，默认 window（窗口相对像素）"},"auto_refresh":{"type":"boolean","description":"操作后是否自动回传最新窗口状态，默认 true"}},"required":[]}""",
            ToolRiskLevel.Interactive, "Computer Use"),

        new("set_value",
            "直接向指定 element_index 的输入框/搜索框填入文本（自动清空旧内容并支持中英文，不受输入法干扰），执行后自动回传最新窗口状态。",
            """{"type":"object","properties":{"window_id":{"type":"integer","description":"目标窗口 window_id"},"element_index":{"type":"integer","description":"目标输入框的控件编号"},"value":{"type":"string","description":"要填入的完整文本"},"press_enter":{"type":"boolean","description":"填入后是否按回车提交，默认 false"},"auto_refresh":{"type":"boolean","description":"是否自动回传最新窗口状态，默认 true"}},"required":["element_index","value"]}""",
            ToolRiskLevel.Interactive, "Computer Use"),

        new("perform_secondary_action",
            "对指定 element_index 执行原生无障碍动作（Expand 展开、Collapse 折叠、Toggle 切换勾选、Select 选中、Invoke 触发、Focus 聚焦、ScrollIntoView 滚动到可见）。",
            """{"type":"object","properties":{"window_id":{"type":"integer"},"element_index":{"type":"integer"},"action":{"type":"string","enum":["Invoke","Expand","Collapse","Toggle","Select","Focus","ScrollIntoView"]},"auto_refresh":{"type":"boolean"}},"required":["element_index","action"]}""",
            ToolRiskLevel.Interactive, "Computer Use"),

        new("type_text",
            "向目标窗口当前焦点直接输入文本（支持中英文及长文本，不受输入法干扰），执行后自动回传最新窗口状态。",
            """{"type":"object","properties":{"window_id":{"type":"integer"},"text":{"type":"string","description":"要输入的文本"},"clear_first":{"type":"boolean","description":"输入前是否先全选删除原有内容，默认 false"},"press_enter":{"type":"boolean","description":"输入后是否按回车，默认 false"},"auto_refresh":{"type":"boolean"}},"required":["text"]}""",
            ToolRiskLevel.Interactive, "Computer Use"),

        new("press_key",
            "向目标窗口发送按键或组合快捷键（如 Enter、Tab、Escape、Ctrl+C、Ctrl+V、Ctrl+S、Ctrl+L、Alt+F4、Down），支持连按 repeat 次，执行后自动回传最新窗口状态。",
            """{"type":"object","properties":{"window_id":{"type":"integer"},"key":{"type":"string","description":"按键或 + 连接的快捷键组合"},"repeat":{"type":"integer","description":"连按次数(1-10)，默认 1"},"auto_refresh":{"type":"boolean"}},"required":["key"]}""",
            ToolRiskLevel.Interactive, "Computer Use"),

        new("scroll",
            "在目标窗口中滚动鼠标滚轮（scroll_y 正数向下滚、负数向上滚；如 480 或 -480），执行后自动回传最新窗口状态。",
            """{"type":"object","properties":{"window_id":{"type":"integer"},"x":{"type":"number","description":"可选，窗口相对 X 坐标，省略则从窗口中心滚动"},"y":{"type":"number","description":"可选，窗口相对 Y 坐标"},"scroll_y":{"type":"integer","description":"垂直滚动量：正数向下、负数向上，默认 480"},"scroll_x":{"type":"integer","description":"水平滚动量，默认 0"},"auto_refresh":{"type":"boolean"}},"required":[]}""",
            ToolRiskLevel.Interactive, "Computer Use"),

        new("drag",
            "在目标窗口内平滑拖拽鼠标（从 from_x,from_y 拖到 to_x,to_y），适用于滑块、列表排序、画布绘图等。",
            """{"type":"object","properties":{"window_id":{"type":"integer"},"from_x":{"type":"number"},"from_y":{"type":"number"},"to_x":{"type":"number"},"to_y":{"type":"number"},"coordinate_space":{"type":"string","enum":["window","screen","normalized"]},"auto_refresh":{"type":"boolean"}},"required":["from_x","from_y","to_x","to_y"]}""",
            ToolRiskLevel.Interactive, "Computer Use"),

        new("wait",
            "等待网页/应用加载完成（0.2~8 秒），等待结束后自动刷新并返回当前窗口最新状态。",
            """{"type":"object","properties":{"seconds":{"type":"number","description":"等待秒数(0.2-8.0)，默认 1.5"},"window_id":{"type":"integer","description":"可选，等待后刷新该窗口状态"}},"required":[]}""",
            ToolRiskLevel.Safe, "Computer Use"),

        new("capture_screen",
            "截取完整主屏幕画面（当需要查看整个桌面、任务栏或多窗口布局时使用；操作单个软件优先用 get_window_state）。",
            """{"type":"object","properties":{},"required":[]}""",
            ToolRiskLevel.Safe, "Computer Use"),

        new("control_system",
            "控制系统音量、媒体播放控制或读取剪贴板内容。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["set_volume","get_volume","media_play_pause","media_next","media_previous","get_clipboard"]},"value":{"type":"number","description":"当 action=set_volume 时传入 0-100"}},"required":["action"]}""",
            ToolRiskLevel.Safe, "系统控制"),

        new("set_clipboard",
            "将指定文本写入 Windows 剪贴板。",
            """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
            ToolRiskLevel.Interactive, "系统控制"),

        new("run_powershell",
            "在本地运行一条 PowerShell 命令并返回输出结果（高风险，始终需要用户确认）。",
            """{"type":"object","properties":{"command":{"type":"string","description":"PowerShell 命令"}},"required":["command"]}""",
            ToolRiskLevel.HighRisk, "高危终端")
    };
}
