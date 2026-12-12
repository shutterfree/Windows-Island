using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using WinForms = System.Windows.Forms;

namespace Island.Services;

public enum ToolRiskLevel
{
    Safe,        // Auto-executed (capture screen, inspect UI, read clipboard, set volume, launch app)
    Interactive, // Mouse/keyboard/clipboard write/external MCP: prompt Allow Once / Allow Task / Deny
    HighRisk     // PowerShell/shell execution: ALWAYS prompt Allow Once / Deny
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
/// Built-in zero-dependency native C# L3 Computer Use Engine:
/// Combines ScreenVision capture + Windows UI Automation tree + Win32 SendInput mouse/keyboard
/// + window/app/media/clipboard control + guarded PowerShell execution.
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
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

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
    private static extern bool IsWindowVisible(IntPtr hWnd);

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
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private readonly Window _islandWindow;
    private readonly SystemMonitorService _sysMonitor;
    private readonly MediaCoordinator _media;

    public DesktopAutomationService(Window islandWindow, SystemMonitorService sysMonitor, MediaCoordinator media)
    {
        _islandWindow = islandWindow;
        _sysMonitor = sysMonitor;
        _media = media;
    }

    public static IReadOnlyList<ToolDefinition> GetToolDefinitions() => BuiltInTools;

    public static ToolDefinition? FindTool(string name)
        => BuiltInTools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    public static string DescribeActionFriendly(string toolName, string argsJson)
    {
        try
        {
            using var doc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
            var root = doc.RootElement;
            return toolName switch
            {
                "capture_screen" => "截取当前屏幕画面",
                "list_windows" => "查看当前打开的窗口列表",
                "inspect_ui_tree" => "读取当前窗口的界面控件与坐标",
                "launch_app_or_url" => $"打开 {(root.TryGetProperty("target", out var t) ? t.GetString() : "应用/网址")}",
                "control_system" => $"系统控制 ({(root.TryGetProperty("action", out var a) ? a.GetString() : "")})",
                "mouse_action" => $"鼠标 {(root.TryGetProperty("action", out var ma) ? ma.GetString() : "click")} ({(root.TryGetProperty("x", out var mx) ? mx.ToString() : "?")}, {(root.TryGetProperty("y", out var my) ? my.ToString() : "?")})",
                "keyboard_action" => root.TryGetProperty("text", out var kt) && !string.IsNullOrEmpty(kt.GetString())
                    ? $"键盘输入 \"{Truncate(kt.GetString()!, 24)}\""
                    : $"按下快捷键 {(root.TryGetProperty("hotkey", out var kh) ? kh.GetString() : "")}",
                "set_clipboard" => "写入系统剪贴板",
                "run_powershell" => $"执行命令：{Truncate(root.TryGetProperty("command", out var cmd) ? cmd.GetString() ?? "" : "", 36)}",
                _ => $"调用工具 {toolName}"
            };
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
                "capture_screen" => await ExecuteCaptureScreenAsync(),
                "list_windows" => await Task.Run(ExecuteListWindows, token),
                "inspect_ui_tree" => await Task.Run(() => ExecuteInspectUiTree(args), token),
                "launch_app_or_url" => ExecuteLaunchAppOrUrl(args),
                "control_system" => await ExecuteControlSystemAsync(args),
                "mouse_action" => await Task.Run(() => ExecuteMouseAction(args), token),
                "keyboard_action" => await Task.Run(() => ExecuteKeyboardAction(args), token),
                "set_clipboard" => await ExecuteSetClipboardAsync(args),
                "run_powershell" => await ExecutePowerShellAsync(args, token),
                _ => new ToolExecutionResult($"未知内置工具：{toolName}", IsError: true)
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ToolExecutionResult($"工具 {toolName} 执行失败：{ex.Message}", IsError: true);
        }
    }

    private async Task<ToolExecutionResult> ExecuteCaptureScreenAsync()
    {
        var screen = await _islandWindow.Dispatcher.InvokeAsync(() => ScreenVisionHelper.CaptureMonitorAsync(_islandWindow)).Task.Unwrap();
        if (screen == null)
            return new ToolExecutionResult("截屏失败，请稍后重试。", IsError: true);

        var bounds = (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens[0]).Bounds;
        string msg = $"已截取屏幕。物理屏幕分辨率：{bounds.Width}x{bounds.Height}（坐标范围 x: 0..{bounds.Width - 1}, y: 0..{bounds.Height - 1}；或使用 normalized=true 传 0..1000 归一化坐标）。";
        return new ToolExecutionResult(msg, AttachedJpegBytes: screen.JpegBytes);
    }

    private ToolExecutionResult ExecuteListWindows()
    {
        var list = new List<string>();
        IntPtr fg = GetForegroundWindow();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var sb = new StringBuilder(256);
            int len = GetWindowText(hwnd, sb, sb.Capacity);
            if (len <= 0) return true;
            string title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title) || title == "灵动岛" || title == "Program Manager") return true;

            GetWindowRect(hwnd, out RECT r);
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w < 60 || h < 40) return true;

            string procName = "";
            try
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
            }
            catch { }

            string activeTag = hwnd == fg ? "[当前激活] " : "";
            list.Add($"{activeTag}{title} ({procName}) rect=({r.Left},{r.Top},{w}x{h})");
            return list.Count < 25;
        }, IntPtr.Zero);

        return new ToolExecutionResult(list.Count == 0 ? "未检测到可见窗口。" : string.Join("\n", list));
    }

    private ToolExecutionResult ExecuteInspectUiTree(JsonElement args)
    {
        string? windowKeyword = args.TryGetProperty("window_title", out var wt) ? wt.GetString() : null;
        int maxNodes = args.TryGetProperty("max_nodes", out var mn) && mn.TryGetInt32(out int m) ? Math.Clamp(m, 10, 80) : 55;

        IntPtr targetHwnd = GetForegroundWindow();
        if (!string.IsNullOrWhiteSpace(windowKeyword))
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                var sb = new StringBuilder(256);
                if (GetWindowText(hwnd, sb, sb.Capacity) > 0 &&
                    sb.ToString().Contains(windowKeyword, StringComparison.OrdinalIgnoreCase))
                {
                    found = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero) targetHwnd = found;
        }

        if (targetHwnd == IntPtr.Zero)
            return new ToolExecutionResult("未找到目标窗口。", IsError: true);

        try
        {
            var root = AutomationElement.FromHandle(targetHwnd);
            if (root == null) return new ToolExecutionResult("无法读取该窗口的 UI 树。", IsError: true);

            var lines = new List<string> { $"窗口：{root.Current.Name}" };
            var sw = Stopwatch.StartNew();
            var queue = new Queue<(AutomationElement El, int Depth)>();
            queue.Enqueue((root, 0));

            while (queue.Count > 0 && lines.Count < maxNodes && sw.ElapsedMilliseconds < 400)
            {
                var (el, depth) = queue.Dequeue();
                if (depth > 7) continue;

                AutomationElement? child = null;
                try { child = TreeWalker.ControlViewWalker.GetFirstChild(el); } catch { }
                while (child != null && lines.Count < maxNodes && sw.ElapsedMilliseconds < 400)
                {
                    try
                    {
                        var cur = child.Current;
                        if (!cur.IsOffscreen)
                        {
                            var rect = cur.BoundingRectangle;
                            if (!rect.IsEmpty && rect.Width >= 6 && rect.Height >= 6)
                            {
                                var ct = cur.ControlType;
                                bool interesting = ct == ControlType.Button || ct == ControlType.Edit ||
                                                   ct == ControlType.MenuItem || ct == ControlType.TabItem ||
                                                   ct == ControlType.Hyperlink || ct == ControlType.CheckBox ||
                                                   ct == ControlType.ComboBox || ct == ControlType.ListItem ||
                                                   ct == ControlType.Text;
                                string name = (cur.Name ?? "").Trim();
                                if (interesting && (!string.IsNullOrEmpty(name) || ct == ControlType.Edit))
                                {
                                    int cx = (int)Math.Round(rect.Left + rect.Width * 0.5);
                                    int cy = (int)Math.Round(rect.Top + rect.Height * 0.5);
                                    string typeShort = ct.ProgrammaticName.Replace("ControlType.", "");
                                    lines.Add($"- [{typeShort}] \"{Truncate(name, 40)}\" center=({cx},{cy})");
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

            return new ToolExecutionResult(string.Join("\n", lines));
        }
        catch (Exception ex)
        {
            return new ToolExecutionResult($"读取 UI 控件树失败：{ex.Message}", IsError: true);
        }
    }

    private ToolExecutionResult ExecuteLaunchAppOrUrl(JsonElement args)
    {
        string target = args.TryGetProperty("target", out var t) ? (t.GetString() ?? "").Trim() : "";
        if (string.IsNullOrEmpty(target))
            return new ToolExecutionResult("请提供要打开的应用名称、路径或网址。", IsError: true);

        // If a matching window is already open, try activating it first
        if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            IntPtr existing = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                var sb = new StringBuilder(256);
                if (GetWindowText(hwnd, sb, sb.Capacity) > 0 &&
                    sb.ToString().Contains(target, StringComparison.OrdinalIgnoreCase))
                {
                    existing = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            if (existing != IntPtr.Zero)
            {
                ShowWindow(existing, 9);
                SetForegroundWindow(existing);
                return new ToolExecutionResult($"已切换到已打开的窗口：{target}");
            }
        }

        string mapped = target.ToLowerInvariant() switch
        {
            "记事本" or "notepad" => "notepad.exe",
            "计算器" or "calc" => "calc.exe",
            "画图" or "mspaint" => "mspaint.exe",
            "设置" or "settings" => "ms-settings:",
            "文件资源管理器" or "资源管理器" or "explorer" => "explorer.exe",
            "浏览器" or "edge" => "msedge.exe",
            "终端" or "cmd" => "cmd.exe",
            "powershell" => "powershell.exe",
            _ => target
        };

        Process.Start(new ProcessStartInfo(mapped) { UseShellExecute = true });
        return new ToolExecutionResult($"已启动：{target}");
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

    private ToolExecutionResult ExecuteMouseAction(JsonElement args)
    {
        string action = (args.TryGetProperty("action", out var a) ? a.GetString() : "click")?.ToLowerInvariant() ?? "click";
        bool normalized = args.TryGetProperty("normalized", out var n) && n.ValueKind == JsonValueKind.True;
        double rawX = args.TryGetProperty("x", out var xv) && xv.TryGetDouble(out double xd) ? xd : 500;
        double rawY = args.TryGetProperty("y", out var yv) && yv.TryGetDouble(out double yd) ? yd : 500;

        var primary = (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.AllScreens[0]).Bounds;
        int physX = normalized ? primary.Left + (int)Math.Round(Math.Clamp(rawX, 0, 1000) / 1000.0 * primary.Width) : (int)Math.Round(rawX);
        int physY = normalized ? primary.Top + (int)Math.Round(Math.Clamp(rawY, 0, 1000) / 1000.0 * primary.Height) : (int)Math.Round(rawY);

        var (absX, absY) = ToAbsoluteVirtualCoords(physX, physY);

        switch (action)
        {
            case "move":
                SendMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                return new ToolExecutionResult($"已移动鼠标到 ({physX}, {physY})");

            case "click":
                SendMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(30);
                SendMouse(absX, absY, MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                return new ToolExecutionResult($"已在 ({physX}, {physY}) 单击左键");

            case "double_click":
                SendMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(30);
                SendMouse(absX, absY, MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(60);
                SendMouse(absX, absY, MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                return new ToolExecutionResult($"已在 ({physX}, {physY}) 双击左键");

            case "right_click":
                SendMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(30);
                SendMouse(absX, absY, MOUSEEVENTF_RIGHTDOWN | MOUSEEVENTF_RIGHTUP | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                return new ToolExecutionResult($"已在 ({physX}, {physY}) 单击右键");

            case "scroll":
                int delta = args.TryGetProperty("scroll_delta", out var sv) && sv.TryGetInt32(out int sd) ? sd : -360;
                SendMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(25);
                SendMouse(absX, absY, MOUSEEVENTF_WHEEL, unchecked((uint)delta));
                return new ToolExecutionResult($"已在 ({physX}, {physY}) 滚动滚轮 {delta}");

            case "drag":
                double rawX2 = args.TryGetProperty("to_x", out var x2v) && x2v.TryGetDouble(out double x2d) ? x2d : rawX;
                double rawY2 = args.TryGetProperty("to_y", out var y2v) && y2v.TryGetDouble(out double y2d) ? y2d : rawY;
                int physX2 = normalized ? primary.Left + (int)Math.Round(Math.Clamp(rawX2, 0, 1000) / 1000.0 * primary.Width) : (int)Math.Round(rawX2);
                int physY2 = normalized ? primary.Top + (int)Math.Round(Math.Clamp(rawY2, 0, 1000) / 1000.0 * primary.Height) : (int)Math.Round(rawY2);
                var (absX2, absY2) = ToAbsoluteVirtualCoords(physX2, physY2);
                SendMouse(absX, absY, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(30);
                SendMouse(absX, absY, MOUSEEVENTF_LEFTDOWN | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(60);
                SendMouse(absX2, absY2, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                Thread.Sleep(50);
                SendMouse(absX2, absY2, MOUSEEVENTF_LEFTUP | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);
                return new ToolExecutionResult($"已从 ({physX},{physY}) 拖拽到 ({physX2},{physY2})");

            default:
                return new ToolExecutionResult($"不支持的鼠标动作：{action}", IsError: true);
        }
    }

    private ToolExecutionResult ExecuteKeyboardAction(JsonElement args)
    {
        if (args.TryGetProperty("text", out var txtProp) && txtProp.ValueKind == JsonValueKind.String)
        {
            string text = txtProp.GetString() ?? "";
            if (!string.IsNullOrEmpty(text))
            {
                SendUnicodeText(text);
                if (args.TryGetProperty("press_enter", out var pe) && pe.ValueKind == JsonValueKind.True)
                {
                    Thread.Sleep(40);
                    SendHotkey("Enter");
                }
                return new ToolExecutionResult($"已输入文本：{Truncate(text, 40)}");
            }
        }

        if (args.TryGetProperty("hotkey", out var hkProp) && hkProp.ValueKind == JsonValueKind.String)
        {
            string hk = hkProp.GetString() ?? "";
            if (!string.IsNullOrWhiteSpace(hk))
            {
                SendHotkey(hk);
                return new ToolExecutionResult($"已发送快捷键：{hk}");
            }
        }

        return new ToolExecutionResult("请提供 text 或 hotkey 参数。", IsError: true);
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
        var vks = new List<ushort>();
        foreach (string p in parts)
        {
            ushort vk = MapKeyToVk(p);
            if (vk != 0) vks.Add(vk);
        }
        if (vks.Count == 0) return;

        var inputs = new List<INPUT>(vks.Count * 2);
        foreach (ushort vk in vks)
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk } } });
        for (int i = vks.Count - 1; i >= 0; i--)
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vks[i], dwFlags = KEYEVENTF_KEYUP } } });

        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static ushort MapKeyToVk(string token)
    {
        string k = token.Trim().ToLowerInvariant();
        if (k.Length == 1)
        {
            char c = char.ToUpperInvariant(k[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return c;
        }
        return k switch
        {
            "ctrl" or "control" => 0x11,
            "alt" or "menu" => 0x12,
            "shift" => 0x10,
            "win" or "meta" or "cmd" => 0x5B,
            "enter" or "return" => 0x0D,
            "esc" or "escape" => 0x1B,
            "tab" => 0x09,
            "space" => 0x20,
            "backspace" or "back" => 0x08,
            "delete" or "del" => 0x2E,
            "up" => 0x26,
            "down" => 0x28,
            "left" => 0x25,
            "right" => 0x27,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
            "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
            "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
            _ => 0
        };
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static readonly ToolDefinition[] BuiltInTools =
    {
        new("capture_screen",
            "截取当前主屏幕画面并返回给视觉模型查看，同时返回屏幕物理分辨率。执行鼠标点击前建议先调用此工具或 inspect_ui_tree 确认位置。",
            """{"type":"object","properties":{},"required":[]}""",
            ToolRiskLevel.Safe, "L3 桌面"),

        new("list_windows",
            "列出当前 Windows 桌面上所有可见窗口的标题、进程名和位置尺寸。",
            """{"type":"object","properties":{},"required":[]}""",
            ToolRiskLevel.Safe, "L3 桌面"),

        new("inspect_ui_tree",
            "读取当前激活窗口（或指定标题关键字窗口）的 Windows UI Automation 控件树，返回按钮、输入框、菜单项的名称和精确中心像素坐标 (cx, cy)。",
            """{"type":"object","properties":{"window_title":{"type":"string","description":"可选，目标窗口标题关键字"},"max_nodes":{"type":"integer","description":"可选，最大返回节点数(10-80)"}},"required":[]}""",
            ToolRiskLevel.Safe, "L3 桌面"),

        new("launch_app_or_url",
            "打开指定 Windows 应用（如记事本、计算器、edge、微信等）或网页 URL；若窗口已打开则直接切换到前台。",
            """{"type":"object","properties":{"target":{"type":"string","description":"应用名、程序路径或 https:// 网址"}},"required":["target"]}""",
            ToolRiskLevel.Safe, "L3 桌面"),

        new("control_system",
            "控制系统音量、媒体播放控制或读取剪贴板内容。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["set_volume","get_volume","media_play_pause","media_next","media_previous","get_clipboard"]},"value":{"type":"number","description":"当 action=set_volume 时传入 0-100"}},"required":["action"]}""",
            ToolRiskLevel.Safe, "L3 桌面"),

        new("mouse_action",
            "执行鼠标移动、左键单击、双击、右键、滚轮或拖拽操作。默认使用屏幕物理像素坐标，若设置 normalized=true 则 x/y 使用 0..1000 归一化坐标。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["move","click","double_click","right_click","scroll","drag"]},"x":{"type":"number"},"y":{"type":"number"},"to_x":{"type":"number","description":"drag 终点 x"},"to_y":{"type":"number","description":"drag 终点 y"},"scroll_delta":{"type":"integer","description":"滚轮增量，负数向下滚、正数向上滚，如 -360"},"normalized":{"type":"boolean","description":"是否为 0..1000 归一化坐标"}},"required":["action","x","y"]}""",
            ToolRiskLevel.Interactive, "L3 键鼠"),

        new("keyboard_action",
            "向当前焦点输入框键入文本（支持中英文）或发送组合快捷键（如 Ctrl+C、Alt+Tab、Enter、Win+D）。",
            """{"type":"object","properties":{"text":{"type":"string","description":"要输入的文本"},"hotkey":{"type":"string","description":"快捷键组合，如 Ctrl+V、Enter、Alt+F4"},"press_enter":{"type":"boolean","description":"输入文本后是否按回车"}},"required":[]}""",
            ToolRiskLevel.Interactive, "L3 键鼠"),

        new("set_clipboard",
            "将指定文本写入 Windows 剪贴板。",
            """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""",
            ToolRiskLevel.Interactive, "L3 桌面"),

        new("run_powershell",
            "在本地运行一条 PowerShell 命令并返回输出结果（高风险，始终需要用户确认）。",
            """{"type":"object","properties":{"command":{"type":"string","description":"PowerShell 命令"}},"required":["command"]}""",
            ToolRiskLevel.HighRisk, "L3 终端")
    };
}
