using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Island.Services.OpenSky;

public sealed record DesktopApprovalPrompt(
    string FriendlyAction,
    string DetailText,
    string Reason,
    string? CostKind,
    bool RequiresPhysicalConfirmation);

public sealed record LocalCommandOutcome(
    bool Handled,
    string FeedbackMessage,
    bool ShouldKeepPanelClosed = true);

/// <summary>
/// Unified OpenSky Desktop Agent Engine for Windows-Island v5.0:
/// - L0 Local zero-token fast commands (scroll, open, shortcuts, type, label, Set-of-Mark numbers, local UIA point-to)
/// - L1 Out-of-process Windows UIA control tree &amp; non-cursor-stealing InvokePattern clicking
/// - L2 Built-in Vision Computer Use tools (desktop_inspect / desktop_act / desktop_numbers) with [0..1000] coords,
///      blue pointer + highlight overlay, Island auto-dodge, 7-level semantic risk guard, and session cancellation fencing.
/// </summary>
public sealed class OpenSkyDesktopAgent : IDisposable
{
    public const string ToolInspect = "desktop_inspect";
    public const string ToolAct = "desktop_act";
    public const string ToolOpenApp = "open_app";
    public const string ToolOpenUrl = "open_url";
    public const string ToolWebSearch = "web_search";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const uint GW_HWNDNEXT = 2;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly Window _islandWindow;
    private readonly Func<IslandConfig> _configProvider;
    private readonly LocalCommandRouter _router = new();
    private readonly object _stateLock = new();

    private DesktopOverlayWindow? _overlay;
    private UiaWindowSnapshot? _lastSnapshot;
    private Rectangle _lastMonitorBounds;
    private Dictionary<string, UiControlNode> _refMap = new(StringComparer.OrdinalIgnoreCase);

    private long _sessionVersion;
    private bool _disposed;

    public OpenSkyDesktopAgent(Window islandWindow, Func<IslandConfig> configProvider)
    {
        _islandWindow = islandWindow;
        _configProvider = configProvider;
    }

    public long BeginNewSession() => Interlocked.Increment(ref _sessionVersion);

    public void CancelCurrentSession()
    {
        Interlocked.Increment(ref _sessionVersion);
        _islandWindow.Dispatcher.BeginInvoke(() => _overlay?.SetComputerUseFrame(false));
    }

    public async Task SetComputerUseFrameAsync(bool active)
    {
        if (active)
        {
            var (monitor, dpiX, dpiY) = await GetActiveMonitorInfoAsync();
            await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov => ov.SetComputerUseFrame(true));
        }
        else
        {
            _ = _islandWindow.Dispatcher.BeginInvoke(() => _overlay?.SetComputerUseFrame(false));
        }
    }

    public void ClearOverlay()
    {
        _islandWindow.Dispatcher.BeginInvoke(() => _overlay?.ClearAll());
    }

    public static bool IsBuiltInDesktopTool(string toolName) =>
        toolName is ToolInspect or ToolAct or ToolOpenApp or ToolOpenUrl or ToolWebSearch;

    public IReadOnlyList<ToolDefinition> GetBuiltInTools(bool visionSupported = true, bool computerUseMode = true)
    {
        if (!computerUseMode || !_configProvider().DesktopControlEnabled)
            return Array.Empty<ToolDefinition>();

        var list = new List<ToolDefinition>
        {
            new(
                ToolOpenApp,
                "Open a Windows app or folder directly (e.g. edge, msedge, chrome, firefox, wechat, qq, notepad, calculator, files, vscode, terminal, settings, downloads).",
                """{"type":"object","required":["app"],"properties":{"app":{"type":"string","description":"App or folder name (Chinese or English)."},"url":{"type":"string","description":"Optional URL to open if launching a browser."}}}""",
                ToolRiskLevel.Safe,
                "桌面"),
            new(
                ToolOpenUrl,
                "Open an http/https URL directly in the default browser or a specified browser (edge, chrome, firefox).",
                """{"type":"object","required":["url"],"properties":{"url":{"type":"string","description":"Full URL or domain like https://github.com"},"browser":{"type":"string","description":"Optional browser: edge, chrome, or firefox."}}}""",
                ToolRiskLevel.Safe,
                "桌面"),
            new(
                ToolWebSearch,
                "Search the web directly in a browser in 1 step (prefer this over pressing Win+R or typing in an address bar).",
                """{"type":"object","required":["query"],"properties":{"query":{"type":"string","description":"Search query"},"engine":{"type":"string","enum":["bing","google","baidu","github","bilibili"],"description":"Search engine (default bing)"},"browser":{"type":"string","description":"Optional browser: edge, chrome, or firefox."}}}""",
                ToolRiskLevel.Safe,
                "桌面")
        };

        if (visionSupported)
        {
            list.Add(new ToolDefinition(
                ToolInspect,
                "Inspect the active screen and foreground controls (c1..cN) with [0..1000] coordinates. Use only when you need to see the screen.",
                """{"type":"object","properties":{"include_controls":{"type":"boolean","description":"Include UI Automation controls (default true)."}},"required":[]}""",
                ToolRiskLevel.Safe,
                "桌面"));
        }

        string actDesc = visionSupported
            ? "Perform 1 to 8 desktop actions using [0..1000] coordinates or control_ref from desktop_inspect. Prefer open_app/open_url/web_search for launching apps or searching the web. Always declare honest effect: pay, delete, run, send, move, agree, or none."
            : "Perform 1 to 8 non-visual desktop actions (open, press, type, scroll, wait, label). Current model is text-only so do NOT guess pixel click coordinates; prefer open_app, open_url, web_search, or keyboard shortcuts.";

        list.Add(new ToolDefinition(
            ToolAct,
            actDesc,
            """
            {
              "type": "object",
              "required": ["steps"],
              "properties": {
                "steps": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 8,
                  "items": {
                    "type": "object",
                    "required": ["action", "effect"],
                    "properties": {
                      "action": {
                        "type": "string",
                        "enum": ["open", "move", "click", "double_click", "right_click", "click_control", "scroll", "press", "type", "label", "box", "line", "wait"]
                      },
                      "effect": {
                        "type": "string",
                        "enum": ["none", "pay", "delete", "run", "send", "move", "agree"]
                      },
                      "control_ref": { "type": "string" },
                      "x": { "type": "number", "minimum": 0, "maximum": 1000 },
                      "y": { "type": "number", "minimum": 0, "maximum": 1000 },
                      "w": { "type": "number", "minimum": 0, "maximum": 1000 },
                      "h": { "type": "number", "minimum": 0, "maximum": 1000 },
                      "text": { "type": "string" },
                      "dy": { "type": "integer", "minimum": -3000, "maximum": 3000 }
                    }
                  }
                }
              }
            }
            """,
            ToolRiskLevel.Safe,
            "桌面"));

        return list;
    }

    public static string FormatConciseStatus(string? raw, int maxLen = 22)
    {
        string s = (raw ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (s.Contains("  ", StringComparison.Ordinal)) s = s.Replace("  ", " ", StringComparison.Ordinal);
        if (string.IsNullOrEmpty(s)) return "正在处理…";
        if (s.Length <= maxLen) return s;
        return s[..(maxLen - 1)].TrimEnd() + "…";
    }

    public static string DescribeToolCall(string toolName, string argsJson)
    {
        if (toolName == ToolInspect) return "正在观察屏幕";
        if (toolName == ToolOpenApp)
        {
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                string app = doc.RootElement.TryGetProperty("app", out var a) ? a.GetString() ?? "" : "";
                return string.IsNullOrWhiteSpace(app) ? "正在打开应用" : FormatConciseStatus($"正在打开 {app}");
            }
            catch { return "正在打开应用"; }
        }
        if (toolName == ToolOpenUrl)
        {
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                string url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
                    url = uri.Host;
                return string.IsNullOrWhiteSpace(url) ? "正在打开网页" : FormatConciseStatus($"正在打开 {url}");
            }
            catch { return "正在打开网页"; }
        }
        if (toolName == ToolWebSearch)
        {
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                string q = doc.RootElement.TryGetProperty("query", out var qEl) ? qEl.GetString() ?? "" : "";
                return string.IsNullOrWhiteSpace(q) ? "正在搜索网页" : FormatConciseStatus($"正在搜索「{q}」");
            }
            catch { return "正在搜索网页"; }
        }
        if (toolName == ToolAct)
        {
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                if (doc.RootElement.TryGetProperty("steps", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                {
                    var first = arr[0];
                    string act = first.TryGetProperty("action", out var a) ? a.GetString() ?? "act" : "act";
                    string txt = first.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                    string brief = DescribeSingleStep(act, txt, null);
                    int n = arr.GetArrayLength();
                    return FormatConciseStatus(n > 1 ? $"正在{brief}（{n} 步）" : $"正在{brief}");
                }
            }
            catch { }
            return "正在操作桌面";
        }
        return FormatConciseStatus(toolName);
    }

    /// <summary>
    /// Attempts to execute a user text/voice prompt locally (L0 zero-LLM route) before invoking any AI model.
    /// Returns Handled=false when the request requires multimodal AI reasoning.
    /// </summary>
    public async Task<LocalCommandOutcome> TryExecuteLocalCommandAsync(
        string rawPrompt,
        Func<DesktopApprovalPrompt, CancellationToken, Task<bool>> confirmAsync,
        CancellationToken ct)
    {
        if (!_configProvider().DesktopControlEnabled)
            return new LocalCommandOutcome(false, "");

        var cmd = _router.TryParse(rawPrompt);
        if (cmd == null)
            return new LocalCommandOutcome(false, "");

        long session = BeginNewSession();
        var (monitor, dpiX, dpiY) = await GetActiveMonitorInfoAsync();

        switch (cmd.Kind)
        {
            case LocalCommandKind.Scroll:
                await Task.Run(() => DesktopInputDriver.Scroll(cmd.ScrollDy), ct);
                _router.RecordScroll(cmd.ScrollDy);
                return new LocalCommandOutcome(true, cmd.FriendlyDescription);

            case LocalCommandKind.OpenApp:
            {
                var fg = DesktopInputDriver.GetForegroundWindowInfo();
                var step = new DesktopStepInput("open_app", "none", cmd.Text);
                if (!await ApproveStepIfNeededAsync(step, null, fg.ProcessName, fg.Title, confirmAsync, ct))
                    return new LocalCommandOutcome(true, $"已取消打开 {cmd.Text}");

                var (ok, msg) = DesktopInputDriver.OpenAllowlistedAppOrFolder(cmd.Text);
                ActionRiskGuard.AppendAuditLog("open_app", cmd.Text, null, ok, fg.ProcessName);
                return new LocalCommandOutcome(true, msg);
            }

            case LocalCommandKind.OpenUrl:
            {
                var (ok, msg) = DesktopInputDriver.OpenUrl(cmd.Text, cmd.Browser);
                ActionRiskGuard.AppendAuditLog("open_url", cmd.Text, null, ok, cmd.Browser);
                return new LocalCommandOutcome(true, msg);
            }

            case LocalCommandKind.WebSearch:
            {
                var (ok, msg) = DesktopInputDriver.WebSearch(cmd.Text, engine: null, browser: cmd.Browser);
                ActionRiskGuard.AppendAuditLog("web_search", cmd.Text, null, ok, cmd.Browser);
                return new LocalCommandOutcome(true, msg);
            }

            case LocalCommandKind.PressKey:
            {
                var fg = DesktopInputDriver.GetForegroundWindowInfo();
                var step = new DesktopStepInput("press", "none", cmd.Text);
                if (!await ApproveStepIfNeededAsync(step, null, fg.ProcessName, fg.Title, confirmAsync, ct))
                    return new LocalCommandOutcome(true, $"已取消按键 {cmd.Text}");

                await Task.Run(() => DesktopInputDriver.PressChord(cmd.Text), ct);
                return new LocalCommandOutcome(true, cmd.FriendlyDescription);
            }

            case LocalCommandKind.TypeText:
            {
                var fg = DesktopInputDriver.GetForegroundWindowInfo();
                var step = new DesktopStepInput("type", "none", cmd.Text);
                if (!await ApproveStepIfNeededAsync(step, null, fg.ProcessName, fg.Title, confirmAsync, ct))
                    return new LocalCommandOutcome(true, "已取消输入");

                await Task.Run(() => DesktopInputDriver.TypeUnicodeText(cmd.Text), ct);
                return new LocalCommandOutcome(true, cmd.FriendlyDescription);
            }

            case LocalCommandKind.ClickAtPointer:
            case LocalCommandKind.DoubleClickAtPointer:
            case LocalCommandKind.RightClickAtPointer:
            {
                string action = cmd.Kind switch
                {
                    LocalCommandKind.DoubleClickAtPointer => "double_click",
                    LocalCommandKind.RightClickAtPointer => "right_click",
                    _ => "click"
                };
                var fg = DesktopInputDriver.GetForegroundWindowInfo();
                var step = new DesktopStepInput(action, "none");
                if (!await ApproveStepIfNeededAsync(step, null, fg.ProcessName, fg.Title, confirmAsync, ct))
                    return new LocalCommandOutcome(true, "已取消点击");

                await Task.Run(() => DesktopInputDriver.ClickPhysical(null, null,
                    rightClick: cmd.Kind == LocalCommandKind.RightClickAtPointer,
                    doubleClick: cmd.Kind == LocalCommandKind.DoubleClickAtPointer), ct);
                return new LocalCommandOutcome(true, cmd.FriendlyDescription);
            }

            case LocalCommandKind.LabelScreen:
                await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov => ov.ShowLabel(500, 380, cmd.Text));
                return new LocalCommandOutcome(true, $"已在屏幕标注「{cmd.Text}」");

            case LocalCommandKind.ScreenshotToClipboard:
            {
                var cap = await ScreenVisionHelper.CaptureMonitorAsync(_islandWindow);
                if (cap == null) return new LocalCommandOutcome(true, "截屏失败");
                await _islandWindow.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        var bmp = new System.Windows.Media.Imaging.BitmapImage();
                        using var ms = new System.IO.MemoryStream(cap.JpegBytes);
                        bmp.BeginInit();
                        bmp.StreamSource = ms;
                        bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                        bmp.EndInit();
                        bmp.Freeze();
                        Clipboard.SetImage(bmp);
                    }
                    catch { }
                });
                return new LocalCommandOutcome(true, "已将当前屏幕复制到剪贴板");
            }

            case LocalCommandKind.PointToControl:
            {
                await EnsureForegroundTargetAsync(ct);
                var snap = await UiaWorkerHost.SnapshotForegroundAsync(namedLookup: true, ct);
                var match = UiaWorkerHost.FindUniqueControlByName(snap, cmd.Text);
                if (match != null)
                {
                    var (nx, ny) = DesktopInputDriver.PhysicalToNormalized(match.X, match.Y, monitor);
                    double nw = Math.Clamp(match.Width * 1000.0 / Math.Max(1, monitor.Width), 6, 1000);
                    double nh = Math.Clamp(match.Height * 1000.0 / Math.Max(1, monitor.Height), 6, 1000);
                    var (cx, cy) = DesktopInputDriver.PhysicalToNormalized(match.CenterX, match.CenterY, monitor);
                    await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov =>
                    {
                        ov.ShowBox(nx, ny, nw, nh, match.Name);
                        ov.ShowPointer(cx, cy, tap: false);
                    });
                    return new LocalCommandOutcome(true, $"已标出「{match.Name}」");
                }
                return new LocalCommandOutcome(false, "");
            }

            default:
                return new LocalCommandOutcome(false, "");
        }
    }

    public async Task<ToolExecutionResult> ExecuteBuiltInToolAsync(
        string toolName,
        string argsJson,
        Func<DesktopApprovalPrompt, CancellationToken, Task<bool>> confirmAsync,
        CancellationToken ct,
        Action<string>? onStepProgress = null)
    {
        if (!_configProvider().DesktopControlEnabled)
            return new ToolExecutionResult("内置桌面操控已在设置中关闭。", IsError: true);

        long session = Interlocked.Read(ref _sessionVersion);
        var (monitor, dpiX, dpiY) = await GetActiveMonitorInfoAsync();

        if (toolName == ToolOpenApp)
        {
            string app = "";
            string? url = null;
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                if (doc.RootElement.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.String)
                    app = a.GetString() ?? "";
                if (doc.RootElement.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                    url = u.GetString();
            }
            catch { }

            onStepProgress?.Invoke(FormatConciseStatus(string.IsNullOrWhiteSpace(app) ? "正在打开应用" : $"正在打开 {app}"));
            var (ok, msg) = !string.IsNullOrWhiteSpace(url)
                ? DesktopInputDriver.OpenUrl(url, app)
                : DesktopInputDriver.OpenAllowlistedAppOrFolder(app);
            ActionRiskGuard.AppendAuditLog(ToolOpenApp, string.IsNullOrWhiteSpace(url) ? app : $"{app} {url}", null, ok);
            return new ToolExecutionResult(msg, IsError: !ok);
        }

        if (toolName == ToolOpenUrl)
        {
            string url = "";
            string? browser = null;
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                if (doc.RootElement.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                    url = u.GetString() ?? "";
                if (doc.RootElement.TryGetProperty("browser", out var b) && b.ValueKind == JsonValueKind.String)
                    browser = b.GetString();
            }
            catch { }

            onStepProgress?.Invoke(DescribeToolCall(ToolOpenUrl, argsJson));
            var (ok, msg) = DesktopInputDriver.OpenUrl(url, browser);
            ActionRiskGuard.AppendAuditLog(ToolOpenUrl, url, null, ok, browser);
            return new ToolExecutionResult(msg, IsError: !ok);
        }

        if (toolName == ToolWebSearch)
        {
            string query = "";
            string? engine = null;
            string? browser = null;
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                if (doc.RootElement.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String)
                    query = q.GetString() ?? "";
                if (doc.RootElement.TryGetProperty("engine", out var e) && e.ValueKind == JsonValueKind.String)
                    engine = e.GetString();
                if (doc.RootElement.TryGetProperty("browser", out var b) && b.ValueKind == JsonValueKind.String)
                    browser = b.GetString();
            }
            catch { }

            onStepProgress?.Invoke(DescribeToolCall(ToolWebSearch, argsJson));
            var (ok, msg) = DesktopInputDriver.WebSearch(query, engine, browser);
            ActionRiskGuard.AppendAuditLog(ToolWebSearch, query, null, ok, browser);
            return new ToolExecutionResult(msg, IsError: !ok);
        }

        if (toolName == ToolInspect)
        {
            bool includeControls = true;
            bool includeScreenshot = true;
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                if (doc.RootElement.TryGetProperty("include_controls", out var ic) && ic.ValueKind == JsonValueKind.False)
                    includeControls = false;
                if (doc.RootElement.TryGetProperty("include_screenshot", out var isc) && isc.ValueKind == JsonValueKind.False)
                    includeScreenshot = false;
            }
            catch { }

            return await ExecuteInspectAsync(includeControls, includeScreenshot, monitor, ct);
        }

        if (toolName == ToolAct)
        {
            bool skipPostCapture = false;
            try
            {
                using var doc = JsonDocument.Parse(argsJson);
                if (doc.RootElement.TryGetProperty("skip_post_capture", out var spc) && spc.ValueKind == JsonValueKind.True)
                    skipPostCapture = true;
            }
            catch { }

            return await ExecuteDesktopActBatchAsync(argsJson, session, monitor, dpiX, dpiY, confirmAsync, ct, onStepProgress, capturePostFrame: !skipPostCapture);
        }

        return new ToolExecutionResult($"未知内置桌面工具：{toolName}", IsError: true);
    }

    /// <summary>
    /// Relinquishes Win32 foreground focus to the real user window beneath the Island WITHOUT hiding
    /// the Island capsule (eliminates visible start-of-task flicker!), falling back to a brief hide only if needed.
    /// </summary>
    private async Task EnsureForegroundTargetAsync(CancellationToken ct)
    {
        int selfPid = Environment.ProcessId;
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        GetWindowThreadProcessId(fg, out int fgPid);
        if (fgPid != selfPid) return;

        // First try activating the next normal visible window in Z-order directly (0 flicker!)
        IntPtr next = GetWindow(fg, GW_HWNDNEXT);
        while (next != IntPtr.Zero)
        {
            if (IsWindowVisible(next) && !IsIconic(next))
            {
                GetWindowThreadProcessId(next, out int candPid);
                int ex = GetWindowLong(next, GWL_EXSTYLE);
                if (candPid > 0 && candPid != selfPid && (ex & WS_EX_TOOLWINDOW) == 0)
                {
                    if (SetForegroundWindow(next))
                    {
                        for (int i = 0; i < 6; i++)
                        {
                            await Task.Delay(15, ct);
                            IntPtr nowFg = GetForegroundWindow();
                            if (nowFg != IntPtr.Zero)
                            {
                                GetWindowThreadProcessId(nowFg, out int nowPid);
                                if (nowPid != selfPid) return;
                            }
                        }
                    }
                    break;
                }
            }
            next = GetWindow(next, GW_HWNDNEXT);
        }

        // Fallback only if no non-tool window could be focused directly
        Visibility prevVis = Visibility.Visible;
        await _islandWindow.Dispatcher.InvokeAsync(() =>
        {
            prevVis = _islandWindow.Visibility;
            if (prevVis == Visibility.Visible)
                _islandWindow.Visibility = Visibility.Hidden;
        });

        try
        {
            for (int i = 0; i < 8; i++)
            {
                await Task.Delay(20, ct);
                IntPtr nowFg = GetForegroundWindow();
                if (nowFg != IntPtr.Zero)
                {
                    GetWindowThreadProcessId(nowFg, out int nowPid);
                    if (nowPid != selfPid) break;
                }
            }
        }
        finally
        {
            await _islandWindow.Dispatcher.InvokeAsync(() =>
            {
                if (_islandWindow.Visibility == Visibility.Hidden && prevVis == Visibility.Visible)
                    _islandWindow.Visibility = Visibility.Visible;
            });
        }
    }

    private async Task<ToolExecutionResult> ExecuteInspectAsync(bool includeControls, bool includeScreenshot, Rectangle monitor, CancellationToken ct)
    {
        await EnsureForegroundTargetAsync(ct);

        Task<CapturedScreen?> capTask = includeScreenshot
            ? ScreenVisionHelper.CaptureMonitorAsync(
                _islandWindow,
                preferZeroFlickerExclusion: true,
                maxDim: 1024,
                quality: 70,
                createThumbnail: false)
            : Task.FromResult<CapturedScreen?>(null);

        Task<UiaWindowSnapshot?> uiaTask = includeControls
            ? UiaWorkerHost.SnapshotForegroundAsync(namedLookup: false, ct)
            : Task.FromResult<UiaWindowSnapshot?>(null);

        await Task.WhenAll(capTask, uiaTask);
        var cap = capTask.Result;
        var snap = uiaTask.Result;

        var sb = new StringBuilder();
        sb.AppendLine($"屏幕分辨率：{monitor.Width}x{monitor.Height}（坐标范围 0..1000）");

        var newRefMap = new Dictionary<string, UiControlNode>(StringComparer.OrdinalIgnoreCase);
        if (snap != null)
        {
            sb.AppendLine($"前台窗口：{snap.ProcessName} · {snap.WindowTitle}");
            if (snap.Controls.Count > 0)
            {
                sb.AppendLine($"可交互控件（共 {snap.Controls.Count} 个，可直接用 click_control + control_ref）：");
                int idx = 1;
                foreach (var c in snap.Controls.Take(64))
                {
                    string refId = $"c{idx++}";
                    newRefMap[refId] = c;
                    var (nx, ny) = DesktopInputDriver.PhysicalToNormalized(c.CenterX, c.CenterY, monitor);
                    string stateStr = c.State.HasValue ? (c.State.Value ? " [on]" : " [off]") : "";
                    sb.AppendLine($"- [{refId}] {c.Role} \"{c.Name}\"{stateStr} @({Math.Round(nx)},{Math.Round(ny)})");
                }
            }
            else
            {
                sb.AppendLine("前台窗口未暴露标准 UIA 按钮（请结合截图使用 [0..1000] 坐标）。");
            }
        }

        lock (_stateLock)
        {
            _lastSnapshot = snap;
            _lastMonitorBounds = monitor;
            _refMap = newRefMap;
        }

        return new ToolExecutionResult(sb.ToString().TrimEnd(), cap?.JpegBytes, IsError: includeScreenshot && cap == null);
    }

    private async Task<ToolExecutionResult> ExecuteDesktopActBatchAsync(
        string argsJson,
        long expectedSession,
        Rectangle monitor,
        double dpiX,
        double dpiY,
        Func<DesktopApprovalPrompt, CancellationToken, Task<bool>> confirmAsync,
        CancellationToken ct,
        Action<string>? onStepProgress = null,
        bool capturePostFrame = true)
    {
        List<DesktopStepInput> steps;
        try
        {
            steps = ParseSteps(argsJson);
        }
        catch (Exception ex)
        {
            return new ToolExecutionResult($"参数校验失败：{ex.Message}", IsError: true);
        }

        if (steps.Count == 0 || steps.Count > 6)
            return new ToolExecutionResult("steps 必须包含 1 到 6 个动作。", IsError: true);

        var logs = new List<string>();
        bool mutatedScreen = false;

        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Read(ref _sessionVersion) != expectedSession)
                return new ToolExecutionResult("用户已中止或打断当前操作，剩余步骤已取消。", IsError: true);

            UiControlNode? resolvedControl = null;
            string? snapshotWindowToken = null;
            if (step.Action == "click_control")
            {
                lock (_stateLock)
                {
                    if (!string.IsNullOrWhiteSpace(step.ControlRef))
                        _refMap.TryGetValue(step.ControlRef.Trim(), out resolvedControl);
                    snapshotWindowToken = _lastSnapshot?.WindowToken;
                }
                if (resolvedControl == null)
                    return new ToolExecutionResult($"未找到控件引用 {step.ControlRef}，请先重新调用 desktop_inspect 获取最新界面。", IsError: true);
            }

            var fg = DesktopInputDriver.GetForegroundWindowInfo();
            if (!await ApproveStepIfNeededAsync(step, resolvedControl, fg.ProcessName, fg.Title, confirmAsync, ct))
            {
                logs.Add($"已取消：{DescribeSingleStep(step.Action, step.Text, resolvedControl?.Name)}");
                return new ToolExecutionResult(string.Join("\n", logs) + "\n用户取消了此操作，请停止或改为说明。", IsError: true);
            }

            if (Interlocked.Read(ref _sessionVersion) != expectedSession)
                return new ToolExecutionResult("操作在确认期间已被中止。", IsError: true);

            onStepProgress?.Invoke(FormatConciseStatus("正在" + DescribeSingleStep(step.Action, step.Text, resolvedControl?.Name)));

            switch (step.Action)
            {
                case "wait":
                    await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                    logs.Add("等待 500ms");
                    break;

                case "label":
                {
                    double lx = step.X ?? 500;
                    double ly = step.Y ?? 380;
                    await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov =>
                    {
                        ov.ShowPointer(lx, ly, tap: false);
                        ov.ShowLabel(lx, ly, step.Text);
                    });
                    logs.Add($"已标注「{step.Text}」@({Math.Round(lx)},{Math.Round(ly)})");
                    break;
                }

                case "box":
                {
                    double bx = step.X ?? 450, by = step.Y ?? 450, bw = step.W ?? 80, bh = step.H ?? 40;
                    await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov => ov.ShowBox(bx, by, bw, bh, step.Text));
                    logs.Add($"已框选 ({Math.Round(bx)},{Math.Round(by)},{Math.Round(bw)}x{Math.Round(bh)})");
                    break;
                }

                case "line":
                {
                    double lx = step.X ?? 450, ly = step.Y ?? 450, lw = step.W ?? 80, lh = step.H ?? 0;
                    await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov => ov.ShowLine(lx, ly, lw, lh, step.Text));
                    logs.Add($"已画线标注");
                    break;
                }

                case "move":
                {
                    double mx = step.X ?? 500, my = step.Y ?? 500;
                    var (px, py) = DesktopInputDriver.NormalizedToPhysical(mx, my, monitor);
                    await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov => ov.ShowPointer(mx, my, tap: false));
                    await Task.Run(() => DesktopInputDriver.MovePhysical(px, py), ct);
                    logs.Add($"已移动指针至 ({Math.Round(mx)},{Math.Round(my)})");
                    break;
                }

                case "click_control":
                {
                    var ctrl = resolvedControl!;
                    var (nx, ny) = DesktopInputDriver.PhysicalToNormalized(ctrl.CenterX, ctrl.CenterY, monitor);
                    string tag = FormatConciseStatus($"点击「{ctrl.Name}」", 18);
                    await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov => ov.ShowPointer(nx, ny, tap: true, actionTag: tag));

                    // Prefer Opensky's non-cursor-stealing UIA InvokePattern when available!
                    string invokeStatus = ctrl.CanInvoke && !string.IsNullOrEmpty(snapshotWindowToken)
                        ? await UiaWorkerHost.TryInvokeControlAsync(snapshotWindowToken, ctrl, ct)
                        : "pointer";

                    if (invokeStatus == "stale")
                        return new ToolExecutionResult($"控件「{ctrl.Name}」所属窗口已变化，已中止点击以防误操作，请重新 inspect。", IsError: true);

                    if (invokeStatus == "invoked")
                    {
                        logs.Add($"已通过 UIA 无扰点击控件「{ctrl.Name}」（未抢占鼠标）");
                    }
                    else
                    {
                        int px = (int)Math.Round(ctrl.CenterX);
                        int py = (int)Math.Round(ctrl.CenterY);
                        await DodgeIslandIfOverlappingAsync(px, py, dpiX, dpiY, () =>
                            DesktopInputDriver.ClickPhysical(px, py));
                        logs.Add($"已点击控件「{ctrl.Name}」");
                    }
                    mutatedScreen = true;
                    break;
                }

                case "click":
                case "double_click":
                case "right_click":
                {
                    int? px = null, py = null;
                    if (step.X.HasValue && step.Y.HasValue)
                    {
                        var pt = DesktopInputDriver.NormalizedToPhysical(step.X.Value, step.Y.Value, monitor);
                        px = pt.X;
                        py = pt.Y;
                        string clickTag = step.Action == "double_click" ? "双击" : (step.Action == "right_click" ? "右键" : "点击");
                        await ShowOverlayActionAsync(monitor, dpiX, dpiY, ov => ov.ShowPointer(step.X.Value, step.Y.Value, tap: true, actionTag: clickTag));
                    }
                    await DodgeIslandIfOverlappingAsync(px, py, dpiX, dpiY, () =>
                        DesktopInputDriver.ClickPhysical(px, py,
                            rightClick: step.Action == "right_click",
                            doubleClick: step.Action == "double_click"));
                    logs.Add(DescribeSingleStep(step.Action, step.Text, null));
                    mutatedScreen = true;
                    break;
                }

                case "scroll":
                {
                    int dy = Math.Clamp(step.Dy ?? 450, -3000, 3000);
                    int? px = null, py = null;
                    if (step.X.HasValue && step.Y.HasValue)
                    {
                        var pt = DesktopInputDriver.NormalizedToPhysical(step.X.Value, step.Y.Value, monitor);
                        px = pt.X;
                        py = pt.Y;
                    }
                    await Task.Run(() => DesktopInputDriver.Scroll(dy, px, py), ct);
                    _router.RecordScroll(dy);
                    logs.Add(dy > 0 ? $"向下滚动 {dy}" : $"向上滚动 {Math.Abs(dy)}");
                    mutatedScreen = true;
                    break;
                }

                case "type":
                    await Task.Run(() => DesktopInputDriver.TypeUnicodeText(step.Text), ct);
                    logs.Add($"已输入文本（{step.Text.Length} 字）");
                    mutatedScreen = true;
                    break;

                case "press":
                    if (!DesktopInputDriver.PressChord(step.Text))
                        return new ToolExecutionResult($"不支持的快捷键格式：{step.Text}", IsError: true);
                    logs.Add($"已按下 {DesktopInputDriver.NormalizeChord(step.Text)}");
                    mutatedScreen = true;
                    break;

                case "open":
                {
                    var (ok, msg) = DesktopInputDriver.OpenAllowlistedAppOrFolder(step.Text);
                    logs.Add(msg);
                    if (!ok) return new ToolExecutionResult(string.Join("\n", logs), IsError: true);
                    mutatedScreen = true;
                    break;
                }
            }

            if (mutatedScreen)
                await Task.Delay(75, ct);
        }

        byte[]? postFrame = null;
        if (mutatedScreen && capturePostFrame)
        {
            // Browser navigation (click / enter) needs slightly longer to paint before snapshotting so model never wastes a turn on "wait"
            var fgAfter = DesktopInputDriver.GetForegroundWindowInfo();
            bool isBrowser = fgAfter.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
                             fgAfter.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                             fgAfter.ProcessName.Equals("firefox", StringComparison.OrdinalIgnoreCase);
            bool navigated = steps.Any(s => s.Action is "click" or "click_control" or "double_click" or "open" ||
                                           (s.Action == "press" && s.Text.Contains("enter", StringComparison.OrdinalIgnoreCase)));
            await Task.Delay(isBrowser && navigated ? 420 : 150, ct);
            var cap = await ScreenVisionHelper.CaptureMonitorAsync(
                _islandWindow,
                preferZeroFlickerExclusion: true,
                maxDim: 1024,
                quality: 70,
                createThumbnail: false);
            postFrame = cap?.JpegBytes;
        }

        return new ToolExecutionResult(string.Join("\n", logs), postFrame, IsError: false);
    }

    private async Task<bool> ApproveStepIfNeededAsync(
        DesktopStepInput step,
        UiControlNode? targetControl,
        string fgProc,
        string? fgTitle,
        Func<DesktopApprovalPrompt, CancellationToken, Task<bool>> confirmAsync,
        CancellationToken ct)
    {
        var policy = _configProvider().DesktopApprovalPolicy;
        var risk = ActionRiskGuard.Evaluate(step, policy, targetControl, fgProc, fgTitle);
        string targetDesc = targetControl?.Name ?? step.Text ?? "";
        if (!risk.RequiresApproval)
        {
            ActionRiskGuard.AppendAuditLog(step.Action, targetDesc, risk.CostKind, approved: true, fgProc);
            return true;
        }

        string friendly = DescribeSingleStep(step.Action, step.Text ?? "", targetControl?.Name);
        string detail = !string.IsNullOrWhiteSpace(targetControl?.Name)
            ? $"{targetControl.Name}"
            : (!string.IsNullOrWhiteSpace(step.Text) ? step.Text : (!string.IsNullOrWhiteSpace(fgProc) ? fgProc : "当前窗口"));

        var prompt = new DesktopApprovalPrompt(
            friendly,
            detail,
            risk.Reason,
            risk.CostKind,
            risk.RequiresPhysicalConfirmation);

        bool allowed = await confirmAsync(prompt, ct);
        ActionRiskGuard.AppendAuditLog(step.Action, targetDesc, risk.CostKind, approved: allowed, fgProc);
        return allowed;
    }

    /// <summary>
    /// Computes the exact screen-pixel bounding box of the visible compact Island capsule (NOT the 516x476 transparent WPF host!).
    /// Prevents clicks anywhere in the top half of the screen from unnecessarily hiding/flickering the live Computer Use pill.
    /// </summary>
    public static (double LeftPx, double TopPx, double RightPx, double BottomPx) ComputeCompactPillHitRectPx(
        double windowLeftDip, double windowTopDip, double windowWidthDip,
        double pillWidthDip, double pillHeightDip, double dpiX, double dpiY)
    {
        double pillLeftDip = windowLeftDip + Math.Max(0, (windowWidthDip - pillWidthDip) * 0.5);
        double pillTopDip = windowTopDip + 8.0; // HostOuterPadTop
        return (pillLeftDip * dpiX, pillTopDip * dpiY, (pillLeftDip + pillWidthDip) * dpiX, (pillTopDip + pillHeightDip) * dpiY);
    }

    /// <summary>
    /// Temporarily hides the Island window for ~35ms ONLY when a physical click lands directly on the visible 392x60 top pill
    /// (prevents clicking our own floating bar while keeping the pill rock-solid for every click below 68px!).
    /// </summary>
    private async Task DodgeIslandIfOverlappingAsync(int? physX, int? physY, double dpiX, double dpiY, Action performClick)
    {
        bool needsDodge = false;
        Visibility prevVis = Visibility.Visible;

        if (physX.HasValue && physY.HasValue)
        {
            await _islandWindow.Dispatcher.InvokeAsync(() =>
            {
                if (_islandWindow.Visibility != Visibility.Visible) return;
                var (leftPx, topPx, rightPx, bottomPx) = ComputeCompactPillHitRectPx(
                    _islandWindow.Left, _islandWindow.Top, _islandWindow.Width,
                    pillWidthDip: 396, pillHeightDip: 62, dpiX, dpiY);
                if (physX.Value >= leftPx && physX.Value <= rightPx && physY.Value >= topPx && physY.Value <= bottomPx)
                {
                    needsDodge = true;
                    prevVis = _islandWindow.Visibility;
                    _islandWindow.Visibility = Visibility.Hidden;
                }
            });
        }

        try
        {
            if (needsDodge) await Task.Delay(35);
            await Task.Run(performClick);
        }
        finally
        {
            if (needsDodge)
            {
                await Task.Delay(30);
                await _islandWindow.Dispatcher.InvokeAsync(() => _islandWindow.Visibility = prevVis);
            }
        }
    }

    private void EnsureOverlay()
    {
        _overlay ??= new DesktopOverlayWindow();
    }

    private async Task ShowOverlayActionAsync(Rectangle monitor, double dpiX, double dpiY, Action<DesktopOverlayWindow> draw)
    {
        await _islandWindow.Dispatcher.InvokeAsync(() =>
        {
            EnsureOverlay();
            _overlay!.AlignToMonitor(monitor, dpiX, dpiY);
            draw(_overlay);
        });
    }

    private async Task<(Rectangle MonitorBounds, double DpiX, double DpiY)> GetActiveMonitorInfoAsync()
    {
        return await _islandWindow.Dispatcher.InvokeAsync(() =>
        {
            var src = PresentationSource.FromVisual(_islandWindow);
            double sx = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double sy = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            int px = (int)Math.Round((_islandWindow.Left + _islandWindow.Width * 0.5) * sx);
            int py = (int)Math.Round((_islandWindow.Top + 40) * sy);
            var monitor = NativeDesktopUtil.GetMonitorFromPoint(px, py);
            return (monitor.Bounds, sx, sy);
        });
    }

    internal static List<DesktopStepInput> ParseSteps(string argsJson)
    {
        using var doc = JsonDocument.Parse(argsJson);
        if (!doc.RootElement.TryGetProperty("steps", out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("缺少 steps 数组");

        var list = new List<DesktopStepInput>();
        foreach (var el in arr.EnumerateArray())
        {
            string action = el.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
                ? (a.GetString() ?? "").Trim().ToLowerInvariant()
                : throw new ArgumentException("步骤缺少 action");

            string effect = el.TryGetProperty("effect", out var ef) && ef.ValueKind == JsonValueKind.String
                ? (ef.GetString() ?? "none").Trim().ToLowerInvariant()
                : "none";
            if (!ActionRiskGuard.ValidEffects.Contains(effect))
                throw new ArgumentException($"无效 effect：{effect}");

            string text = el.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() ?? ""
                : "";
            string? ctrlRef = el.TryGetProperty("control_ref", out var cr) && cr.ValueKind == JsonValueKind.String
                ? cr.GetString()
                : null;
            double? x = TryGetDouble(el, "x");
            double? y = TryGetDouble(el, "y");
            double? w = TryGetDouble(el, "w");
            double? h = TryGetDouble(el, "h");
            int? dy = el.TryGetProperty("dy", out var dEl) && dEl.TryGetInt32(out int dv) ? dv : null;

            list.Add(new DesktopStepInput(action, effect, text, x, y, w, h, dy, ctrlRef));
        }
        return list;
    }

    private static double? TryGetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var p) && p.TryGetDouble(out double v) && double.IsFinite(v) ? v : null;

    private static string DescribeSingleStep(string action, string text, string? controlName) => action switch
    {
        "open" => $"打开 {text}",
        "click_control" => string.IsNullOrEmpty(controlName) ? "点击界面控件" : $"点击「{controlName}」",
        "click" => "点击屏幕目标",
        "double_click" => "双击屏幕目标",
        "right_click" => "右键点击目标",
        "move" => "移动指针",
        "scroll" => "滚动页面",
        "press" => $"按下快捷键 {text}",
        "type" => $"输入「{(text.Length > 18 ? text[..18] + "…" : text)}」",
        "label" => $"屏幕标注「{text}」",
        "box" => string.IsNullOrEmpty(text) ? "框选标出目标" : $"框选「{text}」",
        "line" => "画线标出目标",
        "wait" => "短暂等待",
        _ => $"执行 {action}"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UiaWorkerHost.DisposeWarmWorker();
        _islandWindow.Dispatcher.BeginInvoke(() =>
        {
            try { _overlay?.Close(); } catch { }
            _overlay = null;
        });
    }
}
