using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Island.Services.OpenSky;

public enum LocalCommandKind
{
    Scroll,
    OpenApp,
    OpenUrl,
    WebSearch,
    PressKey,
    TypeText,
    ClickAtPointer,
    DoubleClickAtPointer,
    RightClickAtPointer,
    LabelScreen,
    PointToControl,
    ScreenshotToClipboard
}

public enum VoiceControlIntent
{
    None,
    Stop,
    Approve,
    Deny
}

public sealed record LocalDesktopCommand(
    LocalCommandKind Kind,
    string Text = "",
    int ScrollDy = 0,
    string FriendlyDescription = "",
    string? Browser = null);

public sealed record CompoundPrefixCommand(
    LocalDesktopCommand InitialStep,
    string RemainingGoal,
    string StatusHint);

/// <summary>
/// Opensky-inspired L0 Zero-LLM Fast Command Router (Chinese + English):
/// Executes navigation, Set-of-Mark numbers, app launch, typing, shortcuts, and pointing
/// locally in &lt;10ms with 0 screenshots and 0 API tokens.
/// Also extracts L0 compound launch prefixes ("打开edge搜索github然后点开我的仓库") so multi-step
/// Computer Use starts immediately with the target app/page already open!
/// </summary>
public sealed class LocalCommandRouter
{
    private static readonly Dictionary<string, string> KnownSiteUrls = new(StringComparer.OrdinalIgnoreCase)
    {
        ["github"] = "https://github.com",
        ["bilibili"] = "https://www.bilibili.com",
        ["b站"] = "https://www.bilibili.com",
        ["哔哩哔哩"] = "https://www.bilibili.com",
        ["youtube"] = "https://www.youtube.com",
        ["baidu"] = "https://www.baidu.com",
        ["百度"] = "https://www.baidu.com",
        ["google"] = "https://www.google.com",
        ["知乎"] = "https://www.zhihu.com",
        ["zhihu"] = "https://www.zhihu.com",
        ["淘宝"] = "https://www.taobao.com",
        ["京东"] = "https://www.jd.com",
        ["微博"] = "https://weibo.com",
        ["小红书"] = "https://www.xiaohongshu.com",
        ["豆瓣"] = "https://www.douban.com",
        ["chatgpt"] = "https://chatgpt.com",
        ["deepseek"] = "https://chat.deepseek.com",
        ["claude"] = "https://claude.ai",
        ["gmail"] = "https://mail.google.com",
        ["qq邮箱"] = "https://mail.qq.com",
        ["网易云"] = "https://music.163.com",
        ["抖音"] = "https://www.douyin.com"
    };

    /// <summary>
    /// Detects a multi-step Computer Use prompt that begins with an immediate app/site/search launch
    /// (e.g. "打开edge搜索github然后点开我的仓库" or "打开微信然后发消息给张三").
    /// Lets OpenSky execute the launch in 10ms with 0 LLM tokens before Step 1 starts!
    /// </summary>
    public static CompoundPrefixCommand? TryExtractCompoundPrefix(string rawInput)
    {
        string cleaned = CleanUtterance(rawInput);
        if (string.IsNullOrWhiteSpace(cleaned)) return null;

        // Split on natural Chinese/English multi-step connectors ("然后", "再去", "再", "并且", "并", "接着", "and then", "then")
        var split = Regex.Match(cleaned, @"^(.+?)\s*(?:然后|接着|之后|并且|并(?=[点看找发搜进输打选登])|再(?=[点看找发搜进输打选登])|,?\s*and\s+then\s+|,?\s*then\s+)(.+)$", RegexOptions.IgnoreCase);
        if (!split.Success) return null;

        string head = split.Groups[1].Value.Trim().TrimEnd(',', '，', '、');
        string tail = split.Groups[2].Value.Trim();
        if (head.Length < 2 || tail.Length < 2) return null;

        // Pattern A: "打开/用 edge 搜索/打开 <target>"
        var browserSearch = Regex.Match(head,
            @"^(?:(?:打开|用|在)\s*)?(msedge|microsoft\s+edge|edge(?:\s*浏览器)?|chrome|谷歌(?:\s*浏览器)?|firefox|火狐(?:\s*浏览器)?|浏览器)\s*(?:去|里|来)?\s*(?:搜索|搜一下|搜|打开|访问|进|看|查一下|查询|search(?:\s+for)?|open)\s*(.+)$",
            RegexOptions.IgnoreCase);
        if (browserSearch.Success)
        {
            string rawBrowser = browserSearch.Groups[1].Value.Trim();
            string target = browserSearch.Groups[2].Value.Trim();
            string? canonicalBrowser = DesktopInputDriver.TryNormalizeAppTarget(rawBrowser, out string b) && b is "edge" or "chrome" or "firefox"
                ? b
                : null;
            string bLabel = canonicalBrowser ?? "浏览器";

            if (KnownSiteUrls.TryGetValue(target, out string? knownUrl))
            {
                return new CompoundPrefixCommand(
                    new LocalDesktopCommand(LocalCommandKind.OpenUrl, Text: knownUrl, FriendlyDescription: $"用 {bLabel} 打开 {target}", Browser: canonicalBrowser),
                    tail,
                    $"正在用 {bLabel} 直达 {target}");
            }
            if (Regex.IsMatch(target, @"^(?:https?://)?[a-z0-9][a-z0-9\-]*(?:\.[a-z0-9\-]+)+(?:/\S*)?$", RegexOptions.IgnoreCase))
            {
                return new CompoundPrefixCommand(
                    new LocalDesktopCommand(LocalCommandKind.OpenUrl, Text: target, FriendlyDescription: $"用 {bLabel} 打开 {target}", Browser: canonicalBrowser),
                    tail,
                    $"正在用 {bLabel} 打开 {target}");
            }
            return new CompoundPrefixCommand(
                new LocalDesktopCommand(LocalCommandKind.WebSearch, Text: target, FriendlyDescription: $"用 {bLabel} 搜索「{target}」", Browser: canonicalBrowser),
                tail,
                $"正在用 {bLabel} 搜索「{target}」");
        }

        // Pattern B: "打开/访问 <known site or domain>"
        var openSite = Regex.Match(head, @"^(?:打开|访问|去|进|open)\s*(.+)$", RegexOptions.IgnoreCase);
        if (openSite.Success)
        {
            string target = openSite.Groups[1].Value.Trim();
            if (KnownSiteUrls.TryGetValue(target, out string? knownUrl))
            {
                return new CompoundPrefixCommand(
                    new LocalDesktopCommand(LocalCommandKind.OpenUrl, Text: knownUrl, FriendlyDescription: $"打开 {target}"),
                    tail,
                    $"正在直达 {target}");
            }
            if (Regex.IsMatch(target, @"^(?:https?://)?[a-z0-9][a-z0-9\-]*(?:\.[a-z0-9\-]+)+(?:/\S*)?$", RegexOptions.IgnoreCase))
            {
                return new CompoundPrefixCommand(
                    new LocalDesktopCommand(LocalCommandKind.OpenUrl, Text: target, FriendlyDescription: $"打开 {target}"),
                    tail,
                    $"正在打开 {target}");
            }
            if (DesktopInputDriver.TryNormalizeAppTarget(target, out string appCanonical))
            {
                return new CompoundPrefixCommand(
                    new LocalDesktopCommand(LocalCommandKind.OpenApp, Text: appCanonical, FriendlyDescription: $"打开 {appCanonical}"),
                    tail,
                    $"正在打开 {appCanonical}");
            }
        }

        // Pattern C: "搜索 <query>" then do something on results
        var bareSearch = Regex.Match(head, @"^(?:搜索|搜一下|搜|百度一下|查一下|search(?:\s+for)?)\s*(.+)$", RegexOptions.IgnoreCase);
        if (bareSearch.Success)
        {
            string target = bareSearch.Groups[1].Value.Trim();
            if (KnownSiteUrls.TryGetValue(target, out string? knownUrl))
            {
                return new CompoundPrefixCommand(
                    new LocalDesktopCommand(LocalCommandKind.OpenUrl, Text: knownUrl, FriendlyDescription: $"打开 {target}"),
                    tail,
                    $"正在直达 {target}");
            }
            return new CompoundPrefixCommand(
                new LocalDesktopCommand(LocalCommandKind.WebSearch, Text: target, FriendlyDescription: $"搜索「{target}」"),
                tail,
                $"正在搜索「{target}」");
        }

        return null;
    }
    private readonly Func<DateTime> _utcNow;
    private DateTime _lastScrollAtUtc = DateTime.MinValue;
    private int _lastScrollDirection; // +1 down, -1 up

    public LocalCommandRouter(Func<DateTime>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public void RecordScroll(int dy)
    {
        if (dy == 0) return;
        _lastScrollAtUtc = _utcNow();
        _lastScrollDirection = Math.Sign(dy);
    }

    public void ResetContext()
    {
        _lastScrollAtUtc = DateTime.MinValue;
        _lastScrollDirection = 0;
    }

    public static VoiceControlIntent ParseVoiceControlIntent(string raw)
    {
        string s = CleanUtterance(raw);
        if (string.IsNullOrEmpty(s)) return VoiceControlIntent.None;

        if (Regex.IsMatch(s, @"^(?:stop|cancel|abort|停止|停下|停一下|取消操作|别动)$", RegexOptions.IgnoreCase))
            return VoiceControlIntent.Stop;

        if (Regex.IsMatch(s, @"^(?:allow|approve|yes|confirm|允许|同意|批准|可以|好的|执行|确认)$", RegexOptions.IgnoreCase))
            return VoiceControlIntent.Approve;

        if (Regex.IsMatch(s, @"^(?:deny|reject|no|don't|dont|拒绝|不要|取消|不行|算了)$", RegexOptions.IgnoreCase))
            return VoiceControlIntent.Deny;

        return VoiceControlIntent.None;
    }

    public LocalDesktopCommand? TryParse(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return null;
        string trimmed = rawInput.Trim();
        string cleaned = CleanUtterance(trimmed);
        if (string.IsNullOrEmpty(cleaned)) return null;

        // 1. Follow-up scroll within 15s ("再滚动一点" / "a little more")
        if (_lastScrollDirection != 0 && (_utcNow() - _lastScrollAtUtc).TotalSeconds <= 15.0)
        {
            if (Regex.IsMatch(cleaned, @"^(?:再滚动一点|再滾動一點|再往下一点|再往上一点|再滑一点|a\s+(?:little|bit)\s+more|scroll\s+a\s+little\s+more)$", RegexOptions.IgnoreCase))
            {
                int dy = _lastScrollDirection * 240;
                return new LocalDesktopCommand(LocalCommandKind.Scroll, ScrollDy: dy, FriendlyDescription: dy > 0 ? "继续向下滚动" : "继续向上滚动");
            }
        }

        // 3. Scroll down / up (Chinese + English)
        var scrollDown = Regex.Match(cleaned, @"^(?:向下滚动|往下滚动|往下滑|向下滑|下拉|scroll\s+down)(?:\s*(?:一点|一点点|a\s+bit|a\s+little|\d+))?$", RegexOptions.IgnoreCase);
        if (scrollDown.Success)
        {
            int amount = ExtractScrollAmount(cleaned, defaultAmount: 500);
            return new LocalDesktopCommand(LocalCommandKind.Scroll, ScrollDy: amount, FriendlyDescription: $"向下滚动 {amount}");
        }

        var scrollUp = Regex.Match(cleaned, @"^(?:向上滚动|往上滚动|往上滑|向上滑|上拉|scroll\s+up)(?:\s*(?:一点|一点点|a\s+bit|a\s+little|\d+))?$", RegexOptions.IgnoreCase);
        if (scrollUp.Success)
        {
            int amount = ExtractScrollAmount(cleaned, defaultAmount: 500);
            return new LocalDesktopCommand(LocalCommandKind.Scroll, ScrollDy: -amount, FriendlyDescription: $"向上滚动 {amount}");
        }

        // 4. Type text verbatim (preserves case; space optional after Chinese verb)
        var typeMatch = Regex.Match(trimmed, @"^(?:type\s+|(?:输入|打字)\s*)([\s\S]+)$", RegexOptions.IgnoreCase);
        if (typeMatch.Success && !string.IsNullOrWhiteSpace(typeMatch.Groups[1].Value))
        {
            string val = typeMatch.Groups[1].Value;
            return new LocalDesktopCommand(LocalCommandKind.TypeText, Text: val, FriendlyDescription: $"输入文本「{(val.Length > 20 ? val[..20] + "…" : val)}」");
        }

        // 5. Screen Label ("label Hello" / "标注这里" / "标注 这里")
        var labelMatch = Regex.Match(trimmed, @"^(?:label\s+|(?:标注|标记)\s*)([\s\S]+)$", RegexOptions.IgnoreCase);
        if (labelMatch.Success && !string.IsNullOrWhiteSpace(labelMatch.Groups[1].Value))
        {
            string lbl = labelMatch.Groups[1].Value.Trim();
            return new LocalDesktopCommand(LocalCommandKind.LabelScreen, Text: lbl, FriendlyDescription: $"屏幕标注「{lbl}」");
        }

        // 6. Point to control ("point to Mute" / "指向静音按钮" / "指给我看 设置")
        var pointMatch = Regex.Match(cleaned, @"^(?:point\s+to\s+|(?:指向|指给我看|标出|定位)\s*)(.+)$", RegexOptions.IgnoreCase);
        if (pointMatch.Success && !string.IsNullOrWhiteSpace(pointMatch.Groups[1].Value))
        {
            string target = pointMatch.Groups[1].Value.Trim();
            return new LocalDesktopCommand(LocalCommandKind.PointToControl, Text: target, FriendlyDescription: $"定位并指向「{target}」");
        }

        // 6.5 Fast direct web search & URL navigation ("打开 edge 浏览器然后搜索 github", "搜索天气", "打开 github.com")
        // Only match clean single-intent navigation without follow-up multi-step instructions
        if (!Regex.IsMatch(cleaned, @"(?:然后(?:点|看|总结|下载|登录|填|写)|并(?:点|看|总结|下载|登录))", RegexOptions.IgnoreCase))
        {
            var browserSearch = Regex.Match(cleaned,
                @"^(?:(?:打开|用|在)\s*)?(msedge|microsoft\s+edge|edge(?:\s*浏览器)?|chrome|谷歌(?:\s*浏览器)?|firefox|火狐(?:\s*浏览器)?|浏览器)\s*(?:然后|再|并|去|里)?\s*(?:搜索|搜一下|搜|查一下|查询|search(?:\s+for)?)\s*(.+)$",
                RegexOptions.IgnoreCase);
            if (browserSearch.Success)
            {
                string rawBrowser = browserSearch.Groups[1].Value.Trim();
                string query = browserSearch.Groups[2].Value.Trim();
                if (!string.IsNullOrWhiteSpace(query))
                {
                    string? canonicalBrowser = DesktopInputDriver.TryNormalizeAppTarget(rawBrowser, out string b) && b is "edge" or "chrome" or "firefox"
                        ? b
                        : null;
                    return new LocalDesktopCommand(LocalCommandKind.WebSearch, Text: query,
                        FriendlyDescription: canonicalBrowser != null ? $"用 {canonicalBrowser} 搜索「{query}」" : $"搜索「{query}」",
                        Browser: canonicalBrowser);
                }
            }

            var browserUrl = Regex.Match(cleaned,
                @"^(?:(?:打开|用)\s*(msedge|microsoft\s+edge|edge(?:\s*浏览器)?|chrome|谷歌(?:\s*浏览器)?|firefox|火狐(?:\s*浏览器)?)\s*(?:然后|再|并)?\s*)?(?:打开|访问|open)\s*((?:https?://)?[a-z0-9][a-z0-9\-]*(?:\.[a-z0-9\-]+)+(?:/\S*)?)$",
                RegexOptions.IgnoreCase);
            if (browserUrl.Success)
            {
                string rawBrowser = browserUrl.Groups[1].Value.Trim();
                string url = browserUrl.Groups[2].Value.Trim();
                string? canonicalBrowser = !string.IsNullOrEmpty(rawBrowser) &&
                                           DesktopInputDriver.TryNormalizeAppTarget(rawBrowser, out string b) &&
                                           b is "edge" or "chrome" or "firefox"
                    ? b
                    : null;
                return new LocalDesktopCommand(LocalCommandKind.OpenUrl, Text: url,
                    FriendlyDescription: $"打开 {url}",
                    Browser: canonicalBrowser);
            }
        }

        // 7. Open allowlisted app / folder (space required after English "open", optional after Chinese "打开/启动/开启")
        var openMatch = Regex.Match(cleaned, @"^(?:open(?:\s+up)?(?:\s+(?:my|the))?\s+|(?:打开|打開|启动|开启)\s*)(.+?)(?:\s*(?:应用|文件夹)|\s+(?:app|folder))?$", RegexOptions.IgnoreCase);
        if (openMatch.Success && DesktopInputDriver.TryNormalizeAppTarget(openMatch.Groups[1].Value, out string appCanonical))
            return new LocalDesktopCommand(LocalCommandKind.OpenApp, Text: appCanonical, FriendlyDescription: $"打开 {appCanonical}");

        // 8. Common spoken/typed navigation & editing shortcuts
        string? mappedChord = cleaned.ToLowerInvariant() switch
        {
            "next tab" or "下一标签页" or "下一个标签页" or "切换标签页" => "ctrl+tab",
            "previous tab" or "prev tab" or "上一标签页" or "上一个标签页" => "ctrl+shift+tab",
            "new tab" or "新建标签页" or "新标签页" => "ctrl+t",
            "close tab" or "关闭标签页" => "ctrl+w",
            "go back" or "back" or "后退" or "返回上一页" => "alt+left",
            "go forward" or "forward" or "前进" => "alt+right",
            "refresh" or "reload" or "刷新" or "刷新页面" => "ctrl+r",
            "zoom in" or "放大" => "ctrl+=",
            "zoom out" or "缩小" => "ctrl+-",
            "reset zoom" or "重置缩放" => "ctrl+0",
            "copy" or "复制" => "ctrl+c",
            "paste" or "粘贴" => "ctrl+v",
            "cut" or "剪切" => "ctrl+x",
            "select all" or "全选" => "ctrl+a",
            "undo" or "撤销" => "ctrl+z",
            "redo" or "重做" => "ctrl+y",
            "save" or "保存" => "ctrl+s",
            "find" or "查找" or "搜索页面" => "ctrl+f",
            "bold" or "bold the selection" or "加粗" => "ctrl+b",
            "page down" or "下一页" or "向下翻页" => "pagedown",
            "page up" or "上一页" or "向上翻页" => "pageup",
            "按向上键" or "向上键" => "up",
            "按向下键" or "向下键" => "down",
            "按向左键" or "向左键" => "left",
            "按向右键" or "向右键" => "right",
            _ => null
        };
        if (mappedChord != null)
            return new LocalDesktopCommand(LocalCommandKind.PressKey, Text: mappedChord, FriendlyDescription: $"按下 {mappedChord}");

        // 9. Explicit key chord ("press primary+a" / "按 ctrl+l")
        var pressMatch = Regex.Match(cleaned, @"^(?:press|按|按下)\s+(.+)$", RegexOptions.IgnoreCase);
        if (pressMatch.Success)
        {
            string candidate = NormalizeSpokenChord(pressMatch.Groups[1].Value);
            if (DesktopInputDriver.TryParseChord(candidate, out _, out _))
            {
                string norm = DesktopInputDriver.NormalizeChord(candidate);
                return new LocalDesktopCommand(LocalCommandKind.PressKey, Text: norm, FriendlyDescription: $"按下 {norm}");
            }
        }

        // 10. Pointer click / screenshot
        if (Regex.IsMatch(cleaned, @"^(?:double\s+click|双击)$", RegexOptions.IgnoreCase))
            return new LocalDesktopCommand(LocalCommandKind.DoubleClickAtPointer, FriendlyDescription: "在当前指针处双击");

        if (Regex.IsMatch(cleaned, @"^(?:right\s+click|右键|右键点击)$", RegexOptions.IgnoreCase))
            return new LocalDesktopCommand(LocalCommandKind.RightClickAtPointer, FriendlyDescription: "在当前指针处右键点击");

        if (Regex.IsMatch(cleaned, @"^(?:click|点击)$", RegexOptions.IgnoreCase))
            return new LocalDesktopCommand(LocalCommandKind.ClickAtPointer, FriendlyDescription: "在当前指针处点击");

        if (Regex.IsMatch(cleaned, @"^(?:screenshot|截屏|截图到剪贴板)$", RegexOptions.IgnoreCase))
            return new LocalDesktopCommand(LocalCommandKind.ScreenshotToClipboard, FriendlyDescription: "截取当前屏幕到剪贴板");

        return null;
    }

    private static string CleanUtterance(string input)
    {
        string s = (input ?? "").Trim();
        s = Regex.Replace(s, @"^(?:(?:hey,?\s+)?(?:open\s*sky|灵动岛|小岛)[,，\s]+)", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^(?:(?:please,?\s+)?(?:can|could)\s+you\s+|请帮我|帮我|请)", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"[。！？.!?]+$", "").Trim();
        s = Regex.Replace(s, @",?\s+please$", "", RegexOptions.IgnoreCase).Trim();
        return s;
    }

    private static int ExtractScrollAmount(string cleaned, int defaultAmount)
    {
        var numMatch = Regex.Match(cleaned, @"\b(\d{2,4})\b");
        if (numMatch.Success && int.TryParse(numMatch.Groups[1].Value, out int parsed))
            return Math.Clamp(parsed, 80, 3000);
        if (cleaned.Contains("一点") || cleaned.Contains("a bit", StringComparison.OrdinalIgnoreCase) || cleaned.Contains("a little", StringComparison.OrdinalIgnoreCase))
            return 220;
        return defaultAmount;
    }

    private static string NormalizeSpokenChord(string raw)
    {
        string s = raw.Trim();
        if (!s.Contains('+') && s.Contains(' '))
        {
            var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var mods = new List<string>();
            int idx = 0;
            while (idx < words.Length - 1 && mods.Count < 4)
            {
                string w = DesktopInputDriver.NormalizeChord(words[idx]);
                if (w is "ctrl" or "alt" or "shift" or "meta")
                {
                    mods.Add(w);
                    idx++;
                }
                else break;
            }
            if (mods.Count > 0)
            {
                string rest = string.Join("", words[idx..]);
                return string.Join("+", mods) + "+" + rest;
            }
        }
        return s;
    }
}
