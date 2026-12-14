using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

/// <summary>
/// Zero-dependency native C# Edge/Chrome Browser Automation Engine via Chrome DevTools Protocol (CDP):
/// - Connects to local Edge/Chrome debugging endpoint (9222/9223) or auto-launches a clean persistent AI browser profile
/// - Extracts numbered interactive DOM elements ([0], [1], ...) + clean readable page text
/// - Dispatches real CDP Input mouse/keyboard/scroll events + React/Vue-safe value injection
/// - Automatically refreshes page DOM summary after every interaction (Act & Refresh)
/// </summary>
public sealed class BrowserAutomationService
{
    private const int DefaultCdpPort = 9222;
    private static readonly int[] CandidatePorts = { 9222, 9223, 9229 };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private sealed record CdpTab(string Id, string Title, string Url, string WsUrl);
    private sealed record IndexedDomElement(int Index, string Tag, string Role, string Text, string Selector, double Cx, double Cy, bool IsInput);

    private int _activePort = DefaultCdpPort;
    private string? _activeTabId;
    private List<IndexedDomElement> _lastDomElements = new();

    public static IReadOnlyList<ToolDefinition> GetToolDefinitions() => BrowserTools;

    public static bool IsBrowserTool(string toolName)
        => BrowserTools.Any(t => string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase));

    public string DescribeActionFriendly(string toolName, string argsJson)
    {
        try
        {
            using var doc = string.IsNullOrWhiteSpace(argsJson) ? JsonDocument.Parse("{}") : JsonDocument.Parse(argsJson);
            var r = doc.RootElement;
            return toolName switch
            {
                "browser_list_tabs" => "查看浏览器标签页",
                "browser_open_url" => $"浏览器打开 {Truncate(r.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "", 30)}",
                "browser_get_page" => "读取网页内容与可点击元素",
                "browser_click" => r.TryGetProperty("element_index", out var ci) && ci.TryGetInt32(out int idx)
                    ? DescribeDomTarget("网页点击", idx)
                    : "点击网页元素",
                "browser_type" => r.TryGetProperty("element_index", out var ti) && ti.TryGetInt32(out int tidx)
                    ? $"{DescribeDomTarget("网页输入", tidx)} \"{Truncate(r.TryGetProperty("text", out var tt) ? tt.GetString() ?? "" : "", 16)}\""
                    : "在网页中输入文本",
                "browser_scroll" => $"网页滚动 ({(r.TryGetProperty("direction", out var d) ? d.GetString() : "down")})",
                "browser_navigate_history" => $"浏览器 {(r.TryGetProperty("action", out var a) ? a.GetString() : "back")}",
                _ => $"浏览器操作 {toolName}"
            };
        }
        catch
        {
            return $"浏览器操作 {toolName}";
        }
    }

    private string DescribeDomTarget(string verb, int idx)
    {
        var el = _lastDomElements.FirstOrDefault(e => e.Index == idx);
        return el != null && !string.IsNullOrWhiteSpace(el.Text)
            ? $"{verb} [{idx}] {Truncate(el.Text, 16)}"
            : $"{verb} [{idx}]";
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
                "browser_list_tabs" => await ExecuteListTabsAsync(token),
                "browser_open_url" => await ExecuteOpenUrlAsync(args, token),
                "browser_get_page" => await ExecuteGetPageAsync(args, token),
                "browser_click" => await ExecuteBrowserClickAsync(args, token),
                "browser_type" => await ExecuteBrowserTypeAsync(args, token),
                "browser_scroll" => await ExecuteBrowserScrollAsync(args, token),
                "browser_navigate_history" => await ExecuteHistoryAsync(args, token),
                _ => new ToolExecutionResult($"未知浏览器工具：{toolName}", IsError: true)
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ToolExecutionResult($"浏览器工具 {toolName} 执行失败：{ex.Message}", IsError: true);
        }
    }

    /// <summary>
    /// Launches a dedicated persistent Edge/Chrome instance with remote debugging enabled
    /// so AI browser control works cleanly without disrupting user's other browser sessions.
    /// </summary>
    public async Task<(bool Ok, string Message)> EnsureDebugBrowserRunningAsync(CancellationToken token)
    {
        int? existingPort = await FindRunningCdpPortAsync(token);
        if (existingPort.HasValue)
        {
            _activePort = existingPort.Value;
            return (true, $"已连接本机浏览器调试端口 {_activePort}");
        }

        string? browserExe = FindBrowserExecutable();
        if (browserExe == null)
            return (false, "未在本机找到 Microsoft Edge 或 Google Chrome。");

        string profileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "IslandWidget", "ai-browser-profile");
        Directory.CreateDirectory(profileDir);

        var psi = new ProcessStartInfo(browserExe)
        {
            UseShellExecute = true,
            Arguments = $"--remote-debugging-port={DefaultCdpPort} --user-data-dir=\"{profileDir}\" --no-first-run --no-default-browser-check about:blank"
        };
        Process.Start(psi);

        for (int i = 0; i < 18; i++)
        {
            await Task.Delay(250, token);
            int? port = await FindRunningCdpPortAsync(token);
            if (port.HasValue)
            {
                _activePort = port.Value;
                return (true, $"已启动 AI 专用浏览器（端口 {_activePort}，支持自动保留登录状态）");
            }
        }

        return (false, "已尝试启动浏览器，但 9222 调试端口未就绪。如果已有同配置窗口占用，请关闭后重试。");
    }

    private static string? FindBrowserExecutable()
    {
        string[] candidates =
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Edge\Application\msedge.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task<int?> FindRunningCdpPortAsync(CancellationToken token)
    {
        foreach (int port in CandidatePorts)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(600);
                using var resp = await Http.GetAsync($"http://127.0.0.1:{port}/json/version", cts.Token);
                if (resp.IsSuccessStatusCode) return port;
            }
            catch { }
        }
        return null;
    }

    private async Task<List<CdpTab>> FetchTabsAsync(CancellationToken token)
    {
        string json = await Http.GetStringAsync($"http://127.0.0.1:{_activePort}/json/list", token);
        using var doc = JsonDocument.Parse(json);
        var tabs = new List<CdpTab>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            string type = el.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            if (!string.Equals(type, "page", StringComparison.OrdinalIgnoreCase)) continue;
            string ws = el.TryGetProperty("webSocketDebuggerUrl", out var w) ? w.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(ws)) continue;
            string id = el.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
            string title = el.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "";
            string url = el.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
            if (url.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase)) continue;
            tabs.Add(new CdpTab(id, title, url, ws));
        }
        return tabs;
    }

    private async Task<CdpTab?> ResolveTabAsync(JsonElement args, CancellationToken token)
    {
        var (ok, _) = await EnsureDebugBrowserRunningAsync(token);
        if (!ok) return null;

        var tabs = await FetchTabsAsync(token);
        if (tabs.Count == 0) return null;

        if (args.TryGetProperty("tab_id", out var tidProp) && tidProp.ValueKind == JsonValueKind.String)
        {
            string reqId = tidProp.GetString() ?? "";
            var exact = tabs.FirstOrDefault(t => string.Equals(t.Id, reqId, StringComparison.OrdinalIgnoreCase));
            if (exact != null) { _activeTabId = exact.Id; return exact; }
        }

        if (!string.IsNullOrEmpty(_activeTabId))
        {
            var cur = tabs.FirstOrDefault(t => t.Id == _activeTabId);
            if (cur != null) return cur;
        }

        var chosen = tabs.FirstOrDefault(t => !t.Url.StartsWith("edge://", StringComparison.OrdinalIgnoreCase) && !t.Url.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase)) ?? tabs[0];
        _activeTabId = chosen.Id;
        return chosen;
    }

    private async Task<ToolExecutionResult> ExecuteListTabsAsync(CancellationToken token)
    {
        var (ok, msg) = await EnsureDebugBrowserRunningAsync(token);
        if (!ok) return new ToolExecutionResult(msg, IsError: true);

        var tabs = await FetchTabsAsync(token);
        if (tabs.Count == 0)
            return new ToolExecutionResult($"{msg}\n当前无打开的网页标签，可调用 browser_open_url 打开目标网址。");

        var sb = new StringBuilder();
        sb.AppendLine($"=== 浏览器标签页 ({msg}) ===");
        foreach (var t in tabs)
        {
            string active = t.Id == _activeTabId ? "[当前]" : "";
            sb.AppendLine($"- tab_id=\"{t.Id}\" {active} \"{Truncate(t.Title, 44)}\" | {Truncate(t.Url, 90)}");
        }
        return new ToolExecutionResult(sb.ToString().TrimEnd());
    }

    private async Task<ToolExecutionResult> ExecuteOpenUrlAsync(JsonElement args, CancellationToken token)
    {
        string url = args.TryGetProperty("url", out var u) ? (u.GetString() ?? "").Trim() : "";
        if (string.IsNullOrEmpty(url))
            return new ToolExecutionResult("请提供要打开的 url。", IsError: true);

        if (!url.Contains("://", StringComparison.Ordinal))
            url = "https://" + url;

        bool newTab = args.TryGetProperty("new_tab", out var nt) && nt.ValueKind == JsonValueKind.True;

        var (ok, msg) = await EnsureDebugBrowserRunningAsync(token);
        if (!ok) return new ToolExecutionResult(msg, IsError: true);

        CdpTab? tab = null;
        if (newTab)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{_activePort}/json/new?{Uri.EscapeDataString(url)}");
                using var resp = await Http.SendAsync(req, token);
                if (resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync(token);
                    using var doc = JsonDocument.Parse(body);
                    string id = doc.RootElement.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                    string ws = doc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var w) ? w.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(ws))
                        tab = new CdpTab(id, "", url, ws);
                }
            }
            catch { }
        }

        if (tab == null)
        {
            tab = await ResolveTabAsync(args, token);
            if (tab == null) return new ToolExecutionResult("未能找到可用浏览器标签页。", IsError: true);
            await SendCdpCommandAsync(tab.WsUrl, "Page.navigate", new { url }, token);
        }

        _activeTabId = tab.Id;
        await SendCdpCommandAsync(tab.WsUrl, "Page.bringToFront", new { }, token);
        await Task.Delay(1400, token);

        var refreshed = await InspectTabDomAsync(tab, includeScreenshot: false, token);
        return new ToolExecutionResult($"已在浏览器打开：{url}\n\n{refreshed.TextOutput}", refreshed.AttachedJpegBytes);
    }

    private async Task<ToolExecutionResult> ExecuteGetPageAsync(JsonElement args, CancellationToken token)
    {
        var tab = await ResolveTabAsync(args, token);
        if (tab == null)
            return new ToolExecutionResult("未能连接到浏览器，请先调用 browser_open_url 启动并打开网页。", IsError: true);

        bool includeShot = args.TryGetProperty("include_screenshot", out var ishot) && ishot.ValueKind == JsonValueKind.True;
        return await InspectTabDomAsync(tab, includeShot, token);
    }

    private async Task<ToolExecutionResult> ExecuteBrowserClickAsync(JsonElement args, CancellationToken token)
    {
        if (!args.TryGetProperty("element_index", out var ip) || !ip.TryGetInt32(out int idx))
            return new ToolExecutionResult("browser_click 需要提供 element_index。", IsError: true);

        var tab = await ResolveTabAsync(args, token);
        if (tab == null) return new ToolExecutionResult("浏览器未连接。", IsError: true);

        string js = $$"""
            (() => {
              const el = document.querySelector('[data-island-idx="{{idx}}"]');
              if (!el) return JSON.stringify({ ok: false, error: '未找到编号 [{{idx}}] 的元素，请先调用 browser_get_page 刷新。' });
              el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
              const r = el.getBoundingClientRect();
              return JSON.stringify({ ok: true, cx: r.left + r.width / 2, cy: r.top + r.height / 2, tag: el.tagName, text: (el.innerText || el.value || el.getAttribute('aria-label') || '').trim().slice(0, 40) });
            })()
            """;

        string evalRes = await EvalJsStringAsync(tab.WsUrl, js, token);
        using var parsed = JsonDocument.Parse(evalRes);
        if (!parsed.RootElement.GetProperty("ok").GetBoolean())
            return new ToolExecutionResult(parsed.RootElement.GetProperty("error").GetString() ?? "点击失败", IsError: true);

        double cx = parsed.RootElement.GetProperty("cx").GetDouble();
        double cy = parsed.RootElement.GetProperty("cy").GetDouble();
        string label = parsed.RootElement.GetProperty("text").GetString() ?? "";

        await SendCdpCommandAsync(tab.WsUrl, "Page.bringToFront", new { }, token);
        await SendCdpCommandAsync(tab.WsUrl, "Input.dispatchMouseEvent", new { type = "mouseMoved", x = cx, y = cy }, token);
        await SendCdpCommandAsync(tab.WsUrl, "Input.dispatchMouseEvent", new { type = "mousePressed", x = cx, y = cy, button = "left", clickCount = 1 }, token);
        await SendCdpCommandAsync(tab.WsUrl, "Input.dispatchMouseEvent", new { type = "mouseReleased", x = cx, y = cy, button = "left", clickCount = 1 }, token);

        await Task.Delay(550, token);
        var refreshed = await InspectTabDomAsync(tab, includeScreenshot: false, token);
        return new ToolExecutionResult($"已点击网页元素 [{idx}] \"{label}\"\n\n{refreshed.TextOutput}");
    }

    private async Task<ToolExecutionResult> ExecuteBrowserTypeAsync(JsonElement args, CancellationToken token)
    {
        if (!args.TryGetProperty("element_index", out var ip) || !ip.TryGetInt32(out int idx))
            return new ToolExecutionResult("browser_type 需要提供 element_index。", IsError: true);

        string text = args.TryGetProperty("text", out var tp) ? (tp.GetString() ?? "") : "";
        bool pressEnter = args.TryGetProperty("press_enter", out var pe) && pe.ValueKind == JsonValueKind.True;

        var tab = await ResolveTabAsync(args, token);
        if (tab == null) return new ToolExecutionResult("浏览器未连接。", IsError: true);

        string jsonText = JsonSerializer.Serialize(text);
        string js = $$"""
            (() => {
              const el = document.querySelector('[data-island-idx="{{idx}}"]');
              if (!el) return JSON.stringify({ ok: false, error: '未找到编号 [{{idx}}] 的输入框。' });
              el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
              el.focus();
              const val = {{jsonText}};
              if (el.isContentEditable) {
                el.textContent = val;
                el.dispatchEvent(new InputEvent('input', { bubbles: true, data: val }));
              } else {
                const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                if (setter) setter.call(el, val);
                else el.value = val;
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
              }
              return JSON.stringify({ ok: true });
            })()
            """;

        string evalRes = await EvalJsStringAsync(tab.WsUrl, js, token);
        using var parsed = JsonDocument.Parse(evalRes);
        if (!parsed.RootElement.GetProperty("ok").GetBoolean())
            return new ToolExecutionResult(parsed.RootElement.GetProperty("error").GetString() ?? "输入失败", IsError: true);

        if (pressEnter)
        {
            await SendCdpCommandAsync(tab.WsUrl, "Input.dispatchKeyEvent", new { type = "keyDown", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, text = "\r" }, token);
            await SendCdpCommandAsync(tab.WsUrl, "Input.dispatchKeyEvent", new { type = "keyUp", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13 }, token);
        }

        await Task.Delay(pressEnter ? 850 : 350, token);
        var refreshed = await InspectTabDomAsync(tab, includeScreenshot: false, token);
        return new ToolExecutionResult($"已在网页输入框 [{idx}] 填入 \"{Truncate(text, 30)}\"{(pressEnter ? " 并提交回车" : "")}\n\n{refreshed.TextOutput}");
    }

    private async Task<ToolExecutionResult> ExecuteBrowserScrollAsync(JsonElement args, CancellationToken token)
    {
        var tab = await ResolveTabAsync(args, token);
        if (tab == null) return new ToolExecutionResult("浏览器未连接。", IsError: true);

        string dir = (args.TryGetProperty("direction", out var dp) ? dp.GetString() : "down")?.ToLowerInvariant() ?? "down";
        int amount = args.TryGetProperty("amount", out var ap) && ap.TryGetInt32(out int av) ? Math.Clamp(av, 120, 3000) : 650;

        string js = dir switch
        {
            "up" => $"window.scrollBy(0, -{amount}); 'ok'",
            "top" => "window.scrollTo(0, 0); 'ok'",
            "bottom" => "window.scrollTo(0, document.body.scrollHeight); 'ok'",
            _ => $"window.scrollBy(0, {amount}); 'ok'"
        };
        await EvalJsStringAsync(tab.WsUrl, js, token);
        await Task.Delay(350, token);

        var refreshed = await InspectTabDomAsync(tab, includeScreenshot: false, token);
        return new ToolExecutionResult($"已滚动网页 ({dir})\n\n{refreshed.TextOutput}");
    }

    private async Task<ToolExecutionResult> ExecuteHistoryAsync(JsonElement args, CancellationToken token)
    {
        var tab = await ResolveTabAsync(args, token);
        if (tab == null) return new ToolExecutionResult("浏览器未连接。", IsError: true);

        string action = (args.TryGetProperty("action", out var ap) ? ap.GetString() : "back")?.ToLowerInvariant() ?? "back";
        if (action == "reload")
            await SendCdpCommandAsync(tab.WsUrl, "Page.reload", new { }, token);
        else if (action == "forward")
            await EvalJsStringAsync(tab.WsUrl, "history.forward(); 'ok'", token);
        else
            await EvalJsStringAsync(tab.WsUrl, "history.back(); 'ok'", token);

        await Task.Delay(900, token);
        var refreshed = await InspectTabDomAsync(tab, includeScreenshot: false, token);
        return new ToolExecutionResult($"浏览器已执行 {action}\n\n{refreshed.TextOutput}");
    }

    private async Task<ToolExecutionResult> InspectTabDomAsync(CdpTab tab, bool includeScreenshot, CancellationToken token)
    {
        const string extractJs = """
            (() => {
              document.querySelectorAll('[data-island-idx]').forEach(e => e.removeAttribute('data-island-idx'));
              const selectors = 'a[href], button, input, textarea, select, [role="button"], [role="link"], [role="tab"], [role="menuitem"], [role="textbox"], [contenteditable="true"]';
              const nodes = Array.from(document.querySelectorAll(selectors));
              const vw = window.innerWidth, vh = window.innerHeight;
              const items = [];
              let idx = 0;
              for (const el of nodes) {
                if (idx >= 85) break;
                const style = window.getComputedStyle(el);
                if (style.display === 'none' || style.visibility === 'hidden' || parseFloat(style.opacity) === 0) continue;
                const r = el.getBoundingClientRect();
                if (r.width < 6 || r.height < 6) continue;
                if (r.bottom < -40 || r.top > vh + 120 || r.right < 0 || r.left > vw) continue;
                const tag = el.tagName.toLowerCase();
                const type = (el.getAttribute('type') || '').toLowerCase();
                if (tag === 'input' && type === 'hidden') continue;
                const label = (
                  el.getAttribute('aria-label') ||
                  el.getAttribute('placeholder') ||
                  (tag === 'input' || tag === 'textarea' ? el.value : el.innerText) ||
                  el.getAttribute('title') ||
                  ''
                ).replace(/\s+/g, ' ').trim().slice(0, 48);
                const isInput = tag === 'input' || tag === 'textarea' || tag === 'select' || el.isContentEditable || el.getAttribute('role') === 'textbox';
                if (!label && !isInput) continue;
                el.setAttribute('data-island-idx', String(idx));
                items.push({
                  i: idx,
                  tag,
                  role: el.getAttribute('role') || type || '',
                  text: label,
                  val: isInput ? String(el.value ?? el.textContent ?? '').slice(0, 36) : '',
                  cx: Math.round(r.left + r.width / 2),
                  cy: Math.round(r.top + r.height / 2),
                  inp: isInput
                });
                idx++;
              }
              const bodyText = (document.body?.innerText || '').replace(/\n{3,}/g, '\n\n').trim().slice(0, 1400);
              return JSON.stringify({
                title: document.title || '',
                url: location.href || '',
                scrollY: Math.round(window.scrollY),
                scrollH: Math.round(document.body?.scrollHeight || 0),
                items,
                bodyText
              });
            })()
            """;

        string raw = await EvalJsStringAsync(tab.WsUrl, extractJs, token);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        string title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : tab.Title;
        string url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : tab.Url;
        int scrollY = root.TryGetProperty("scrollY", out var sy) ? sy.GetInt32() : 0;
        int scrollH = root.TryGetProperty("scrollH", out var sh) ? sh.GetInt32() : 0;
        string bodyText = root.TryGetProperty("bodyText", out var bt) ? bt.GetString() ?? "" : "";

        var domList = new List<IndexedDomElement>();
        var sb = new StringBuilder();
        sb.AppendLine($"网页：\"{Truncate(title, 60)}\" | URL: {Truncate(url, 110)} | scroll={scrollY}/{scrollH}");
        sb.AppendLine("可交互网页元素（传 element_index 给 browser_click / browser_type）：");

        if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in arr.EnumerateArray())
            {
                int i = it.GetProperty("i").GetInt32();
                string tag = it.GetProperty("tag").GetString() ?? "";
                string role = it.GetProperty("role").GetString() ?? "";
                string text = it.GetProperty("text").GetString() ?? "";
                string val = it.GetProperty("val").GetString() ?? "";
                double cx = it.GetProperty("cx").GetDouble();
                double cy = it.GetProperty("cy").GetDouble();
                bool isInp = it.GetProperty("inp").GetBoolean();

                domList.Add(new IndexedDomElement(i, tag, role, text, $"[data-island-idx=\"{i}\"]", cx, cy, isInp));
                string tagInfo = string.IsNullOrEmpty(role) ? tag : $"{tag}:{role}";
                string valInfo = !string.IsNullOrEmpty(val) && val != text ? $" val=\"{val}\"" : "";
                sb.AppendLine($"[{i}] <{tagInfo}> \"{text}\"{valInfo}");
            }
        }
        _lastDomElements = domList;

        if (!string.IsNullOrWhiteSpace(bodyText))
        {
            sb.AppendLine();
            sb.AppendLine("页面正文摘要：");
            sb.AppendLine(bodyText);
        }

        byte[]? shotBytes = null;
        if (includeScreenshot)
        {
            try
            {
                var shotResp = await SendCdpCommandAsync(tab.WsUrl, "Page.captureScreenshot", new { format = "jpeg", quality = 75 }, token);
                if (shotResp.RootElement.TryGetProperty("result", out var res) && res.TryGetProperty("data", out var dataProp))
                {
                    string? b64 = dataProp.GetString();
                    if (!string.IsNullOrEmpty(b64))
                        shotBytes = Convert.FromBase64String(b64);
                }
            }
            catch { }
        }

        return new ToolExecutionResult(sb.ToString().TrimEnd(), AttachedJpegBytes: shotBytes);
    }

    private static async Task<string> EvalJsStringAsync(string wsUrl, string expression, CancellationToken token)
    {
        using var resp = await SendCdpCommandAsync(wsUrl, "Runtime.evaluate", new
        {
            expression,
            returnByValue = true,
            awaitPromise = true
        }, token);

        if (resp.RootElement.TryGetProperty("result", out var res) &&
            res.TryGetProperty("result", out var inner) &&
            inner.TryGetProperty("value", out var val))
        {
            return val.ValueKind == JsonValueKind.String ? val.GetString() ?? "" : val.GetRawText();
        }
        return "{}";
    }

    private static async Task<JsonDocument> SendCdpCommandAsync(string wsUrl, string method, object parameters, CancellationToken token)
    {
        using var ws = new ClientWebSocket();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(12));

        await ws.ConnectAsync(new Uri(wsUrl), cts.Token);

        int reqId = Random.Shared.Next(1, 900000);
        string payload = JsonSerializer.Serialize(new { id = reqId, method, @params = parameters });
        byte[] sendBuf = Encoding.UTF8.GetBytes(payload);
        await ws.SendAsync(sendBuf, WebSocketMessageType.Text, true, cts.Token);

        var recvBuf = new byte[16384];
        while (!cts.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(recvBuf, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new IOException("浏览器调试连接已关闭");
                ms.Write(recvBuf, 0, result.Count);
            } while (!result.EndOfMessage);

            string msgStr = Encoding.UTF8.GetString(ms.ToArray());
            var doc = JsonDocument.Parse(msgStr);
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out int gotId) && gotId == reqId)
                return doc;
            doc.Dispose();
        }

        throw new TimeoutException($"CDP 命令 {method} 超时");
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static readonly ToolDefinition[] BrowserTools =
    {
        new("browser_list_tabs",
            "列出 AI 浏览器（Edge/Chrome CDP）中当前打开的所有网页标签页。",
            """{"type":"object","properties":{},"required":[]}""",
            ToolRiskLevel.Safe, "浏览器 CDP"),

        new("browser_open_url",
            "在浏览器中直接打开指定网址（如首次调用会自动启动独立 AI 专用 Edge/Chrome 并保留登录态），打开后自动返回页面正文与带编号可交互元素。",
            """{"type":"object","properties":{"url":{"type":"string","description":"目标网址，如 https://www.baidu.com 或 github.com"},"new_tab":{"type":"boolean","description":"是否在新标签页打开，默认 false"}},"required":["url"]}""",
            ToolRiskLevel.Safe, "浏览器 CDP"),

        new("browser_get_page",
            "读取当前浏览器标签页的可交互 DOM 元素编号 [0],[1]... 以及页面正文摘要（纯文本模型也能精准操作网页）。",
            """{"type":"object","properties":{"tab_id":{"type":"string","description":"可选标签页 tab_id"},"include_screenshot":{"type":"boolean","description":"是否附带网页截图，默认 false"}},"required":[]}""",
            ToolRiskLevel.Safe, "浏览器 CDP"),

        new("browser_click",
            "点击当前网页中编号为 [element_index] 的链接、按钮或标签，点击后自动刷新返回最新网页内容与元素编号。",
            """{"type":"object","properties":{"element_index":{"type":"integer","description":"browser_get_page 返回的网页元素编号"},"tab_id":{"type":"string"}},"required":["element_index"]}""",
            ToolRiskLevel.Interactive, "浏览器 CDP"),

        new("browser_type",
            "在当前网页编号为 [element_index] 的搜索框或输入框中填入文本（支持 React/Vue 现代网页），可选回车提交，执行后自动刷新网页状态。",
            """{"type":"object","properties":{"element_index":{"type":"integer","description":"输入框编号"},"text":{"type":"string","description":"要填入的内容"},"press_enter":{"type":"boolean","description":"填入后是否按回车提交，默认 false"},"tab_id":{"type":"string"}},"required":["element_index","text"]}""",
            ToolRiskLevel.Interactive, "浏览器 CDP"),

        new("browser_scroll",
            "滚动当前浏览器网页（down/up/top/bottom）并自动刷新可见元素与内容。",
            """{"type":"object","properties":{"direction":{"type":"string","enum":["down","up","top","bottom"],"description":"滚动方向，默认 down"},"amount":{"type":"integer","description":"滚动像素(120-3000)，默认 650"},"tab_id":{"type":"string"}},"required":[]}""",
            ToolRiskLevel.Interactive, "浏览器 CDP"),

        new("browser_navigate_history",
            "浏览器后退(back)、前进(forward)或刷新(reload)当前页面。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["back","forward","reload"]},"tab_id":{"type":"string"}},"required":["action"]}""",
            ToolRiskLevel.Interactive, "浏览器 CDP")
    };
}
