using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services.OpenSky;

/// <summary>
/// Zero-dependency native Win32 SendInput desktop driver + safe allowlisted app/folder launcher.
/// Handles multi-monitor DPI virtual desktop coordinates, Unicode text typing (no clipboard clobber),
/// normalized keyboard chords (primary -> Ctrl on Windows), and smooth pointer movement.
/// </summary>
public static class DesktopInputDriver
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

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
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
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    private static readonly Dictionary<string, string> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["control"] = "ctrl",
        ["ctl"] = "ctrl",
        ["cmd"] = "ctrl",
        ["command"] = "ctrl",
        ["primary"] = "ctrl",
        ["win"] = "meta",
        ["windows"] = "meta",
        ["super"] = "meta",
        ["os"] = "meta",
        ["gui"] = "meta",
        ["option"] = "alt",
        ["opt"] = "alt",
        ["return"] = "enter",
        ["cr"] = "enter",
        ["esc"] = "escape",
        ["del"] = "delete",
        ["bs"] = "backspace",
        ["spacebar"] = "space",
        ["arrowup"] = "up",
        ["arrow_up"] = "up",
        ["arrowdown"] = "down",
        ["arrow_down"] = "down",
        ["arrowleft"] = "left",
        ["arrow_left"] = "left",
        ["arrowright"] = "right",
        ["arrow_right"] = "right",
        ["pgup"] = "pageup",
        ["page_up"] = "pageup",
        ["pgdn"] = "pagedown",
        ["page_down"] = "pagedown",
        ["equal"] = "=",
        ["equals"] = "=",
        ["plus"] = "=",
        ["minus"] = "-",
        ["dash"] = "-",
        ["comma"] = ",",
        ["period"] = ".",
        ["dot"] = ".",
        ["slash"] = "/"
    };

    private static readonly Dictionary<string, (ushort Vk, bool Extended)> SpecialVkMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = (0x11, false),
        ["alt"] = (0x12, false),
        ["shift"] = (0x10, false),
        ["meta"] = (0x5B, true),
        ["enter"] = (0x0D, false),
        ["tab"] = (0x09, false),
        ["space"] = (0x20, false),
        ["escape"] = (0x1B, false),
        ["backspace"] = (0x08, false),
        ["delete"] = (0x2E, true),
        ["home"] = (0x24, true),
        ["end"] = (0x23, true),
        ["pageup"] = (0x21, true),
        ["pagedown"] = (0x22, true),
        ["left"] = (0x25, true),
        ["up"] = (0x26, true),
        ["right"] = (0x27, true),
        ["down"] = (0x28, true),
        ["="] = (0xBB, false),
        ["-"] = (0xBD, false),
        [","] = (0xBC, false),
        ["."] = (0xBE, false),
        ["/"] = (0xBF, false),
        ["["] = (0xDB, false),
        ["]"] = (0xDD, false),
        ["f1"] = (0x70, false),
        ["f2"] = (0x71, false),
        ["f3"] = (0x72, false),
        ["f4"] = (0x73, false),
        ["f5"] = (0x74, false),
        ["f6"] = (0x75, false),
        ["f7"] = (0x76, false),
        ["f8"] = (0x77, false),
        ["f9"] = (0x78, false),
        ["f10"] = (0x79, false),
        ["f11"] = (0x7A, false),
        ["f12"] = (0x7B, false)
    };

    public static (IntPtr Hwnd, int Pid, string ProcessName, string Title) GetForegroundWindowInfo()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return (IntPtr.Zero, 0, "", "");
            GetWindowThreadProcessId(hwnd, out int pid);
            string procName = "";
            if (pid > 0)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    procName = p.ProcessName ?? "";
                }
                catch { }
            }
            string title = "";
            int len = GetWindowTextLength(hwnd);
            if (len > 0 && len < 512)
            {
                var sb = new System.Text.StringBuilder(len + 1);
                if (GetWindowText(hwnd, sb, sb.Capacity) > 0)
                    title = sb.ToString().Trim();
            }
            return (hwnd, pid, procName, title);
        }
        catch
        {
            return (IntPtr.Zero, 0, "", "");
        }
    }

    public static string GetForegroundProcessName() => GetForegroundWindowInfo().ProcessName;

    public static (int X, int Y) NormalizedToPhysical(double normX, double normY, Rectangle monitorBounds)
    {
        double cx = Math.Clamp(normX, 0, 1000) / 1000.0;
        double cy = Math.Clamp(normY, 0, 1000) / 1000.0;
        int px = monitorBounds.Left + (int)Math.Round(cx * Math.Max(1, monitorBounds.Width - 1));
        int py = monitorBounds.Top + (int)Math.Round(cy * Math.Max(1, monitorBounds.Height - 1));
        return (px, py);
    }

    public static (double NormX, double NormY) PhysicalToNormalized(double physX, double physY, Rectangle monitorBounds)
    {
        double nx = Math.Clamp((physX - monitorBounds.Left) * 1000.0 / Math.Max(1, monitorBounds.Width), 0, 1000);
        double ny = Math.Clamp((physY - monitorBounds.Top) * 1000.0 / Math.Max(1, monitorBounds.Height), 0, 1000);
        return (nx, ny);
    }

    public static void MovePhysical(int physX, int physY)
    {
        var (ax, ay) = PhysicalToAbsolute(physX, physY);
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        dx = ax,
                        dy = ay,
                        dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                    }
                }
            }
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public static void ClickPhysical(int? physX, int? physY, bool rightClick = false, bool doubleClick = false)
    {
        if (physX.HasValue && physY.HasValue)
            MovePhysical(physX.Value, physY.Value);

        uint down = rightClick ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
        uint up = rightClick ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;

        int count = doubleClick ? 2 : 1;
        for (int i = 0; i < count; i++)
        {
            var click = new[]
            {
                new INPUT { type = INPUT_MOUSE, u = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = down } } },
                new INPUT { type = INPUT_MOUSE, u = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = up } } }
            };
            SendInput((uint)click.Length, click, Marshal.SizeOf<INPUT>());
            if (doubleClick && i == 0) Thread.Sleep(45);
        }
    }

    /// <summary>
    /// Scrolls vertically at current cursor (or specified physical point). Positive dy scrolls DOWN (Opensky convention).
    /// </summary>
    public static void Scroll(int dy, int? physX = null, int? physY = null)
    {
        if (physX.HasValue && physY.HasValue)
            MovePhysical(physX.Value, physY.Value);

        int clamped = Math.Clamp(dy, -3000, 3000);
        if (clamped == 0) return;

        // Win32 WHEEL_DELTA = 120 per notch; positive wheel scrolls UP, so negate Opensky's positive-down dy.
        int notches = Math.Max(1, (int)Math.Round(Math.Abs(clamped) / 100.0));
        int deltaPerStep = clamped > 0 ? -120 : 120;

        for (int i = 0; i < notches; i++)
        {
            var inputs = new[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new INPUTUNION
                    {
                        mi = new MOUSEINPUT
                        {
                            mouseData = unchecked((uint)deltaPerStep),
                            dwFlags = MOUSEEVENTF_WHEEL
                        }
                    }
                }
            };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            if (notches > 1 && i < notches - 1) Thread.Sleep(12);
        }
    }

    public static void TypeUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var batch = new List<INPUT>(text.Length * 2);

        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                batch.Add(MakeVkInput(0x0D, keyUp: false, extended: false));
                batch.Add(MakeVkInput(0x0D, keyUp: true, extended: false));
                continue;
            }
            if (ch == '\t')
            {
                batch.Add(MakeVkInput(0x09, keyUp: false, extended: false));
                batch.Add(MakeVkInput(0x09, keyUp: true, extended: false));
                continue;
            }
            batch.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE }
                }
            });
            batch.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP }
                }
            });
        }

        if (batch.Count == 0) return;
        // Send in reasonable chunks so target app input queues never drop events
        const int chunk = 64;
        for (int i = 0; i < batch.Count; i += chunk)
        {
            var slice = batch.Skip(i).Take(chunk).ToArray();
            SendInput((uint)slice.Length, slice, Marshal.SizeOf<INPUT>());
            if (i + chunk < batch.Count) Thread.Sleep(8);
        }
    }

    public static string NormalizeChord(string rawChord)
    {
        if (string.IsNullOrWhiteSpace(rawChord)) return "";
        string cleaned = rawChord.Trim().ToLowerInvariant();
        string[] parts = cleaned.Split('+', StringSplitOptions.TrimEntries);
        var normalized = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (string.IsNullOrEmpty(part)) return ""; // Reject malformed "+delete" or "ctrl++a"
            string mapped = KeyAliases.TryGetValue(part, out string? alias) ? alias : part;
            normalized.Add(mapped);
        }
        return string.Join("+", normalized);
    }

    public static bool TryParseChord(string rawChord, out List<(ushort Vk, bool Extended)> modifiers, out (ushort Vk, bool Extended) mainKey)
    {
        modifiers = new List<(ushort, bool)>();
        mainKey = default;
        string norm = NormalizeChord(rawChord);
        if (string.IsNullOrEmpty(norm)) return false;

        string[] parts = norm.Split('+');
        if (parts.Length == 0 || parts.Length > 5) return false;

        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (parts[i] is not ("ctrl" or "alt" or "shift" or "meta"))
                return false;
            modifiers.Add(SpecialVkMap[parts[i]]);
        }

        string last = parts[^1];
        if (last is "ctrl" or "alt" or "shift" or "meta")
            return false; // Modifiers cannot be pressed alone

        if (SpecialVkMap.TryGetValue(last, out var sp))
        {
            mainKey = sp;
            return true;
        }

        if (last.Length == 1)
        {
            char c = char.ToUpperInvariant(last[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                mainKey = ((ushort)c, false);
                return true;
            }
        }
        return false;
    }

    public static bool PressChord(string rawChord)
    {
        if (!TryParseChord(rawChord, out var mods, out var mainKey))
            return false;

        var list = new List<INPUT>(mods.Count * 2 + 2);
        foreach (var m in mods)
            list.Add(MakeVkInput(m.Vk, keyUp: false, extended: m.Extended));

        list.Add(MakeVkInput(mainKey.Vk, keyUp: false, extended: mainKey.Extended));
        list.Add(MakeVkInput(mainKey.Vk, keyUp: true, extended: mainKey.Extended));

        for (int i = mods.Count - 1; i >= 0; i--)
            list.Add(MakeVkInput(mods[i].Vk, keyUp: true, extended: mods[i].Extended));

        SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<INPUT>());
        return true;
    }

    private static readonly Dictionary<string, string> AppAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["计算器"] = "calculator", ["calc"] = "calculator", ["calc.exe"] = "calculator",
        ["记事本"] = "notepad", ["notepad.exe"] = "notepad", ["备忘录"] = "notepad", ["notes"] = "notepad", ["textedit"] = "notepad",
        ["文件"] = "files", ["资源管理器"] = "files", ["我的电脑"] = "files", ["此电脑"] = "files", ["finder"] = "files", ["explorer"] = "files", ["explorer.exe"] = "files", ["file explorer"] = "files",
        ["浏览器"] = "browser", ["网页"] = "browser", ["safari"] = "browser", ["web browser"] = "browser", ["默认浏览器"] = "browser",
        ["设置"] = "settings", ["系统设置"] = "settings", ["system settings"] = "settings",
        ["相机"] = "camera", ["摄像头"] = "camera",
        ["画图"] = "paint", ["mspaint"] = "paint", ["mspaint.exe"] = "paint",
        ["终端"] = "terminal", ["命令行"] = "terminal", ["wt"] = "terminal", ["wt.exe"] = "terminal", ["windows terminal"] = "terminal",
        ["邮件"] = "mail", ["邮箱"] = "mail",
        ["日历"] = "calendar",
        ["微信"] = "wechat", ["weixin"] = "wechat", ["weixin.exe"] = "wechat", ["wechat.exe"] = "wechat",
        ["qq.exe"] = "qq", ["qqnt"] = "qq",
        ["飞书"] = "feishu", ["lark"] = "feishu",
        ["钉钉"] = "dingtalk",
        ["网易云"] = "cloudmusic", ["网易云音乐"] = "cloudmusic", ["cloudmusic.exe"] = "cloudmusic",
        ["qq音乐"] = "qqmusic", ["qqmusic.exe"] = "qqmusic",
        ["谷歌浏览器"] = "chrome", ["google chrome"] = "chrome", ["chrome.exe"] = "chrome", ["谷歌"] = "chrome",
        ["microsoft edge"] = "edge", ["msedge"] = "edge", ["msedge.exe"] = "edge", ["edge浏览器"] = "edge", ["edge 浏览器"] = "edge",
        ["火狐"] = "firefox", ["火狐浏览器"] = "firefox", ["firefox.exe"] = "firefox",
        ["visual studio code"] = "vscode", ["vs code"] = "vscode", ["code"] = "vscode", ["code.exe"] = "vscode",
        ["cursor"] = "cursor",
        ["steam"] = "steam",
        ["obsidian"] = "obsidian",
        ["notion"] = "notion",
        ["word"] = "word", ["winword"] = "word",
        ["excel"] = "excel",
        ["ppt"] = "powerpoint", ["powerpoint"] = "powerpoint",
        ["wps"] = "wps",
        ["桌面"] = "desktop",
        ["下载"] = "downloads", ["下载文件夹"] = "downloads",
        ["文档"] = "documents", ["我的文档"] = "documents",
        ["图片"] = "pictures", ["相册"] = "pictures",
        ["视频"] = "videos"
    };

    private static readonly System.Text.RegularExpressions.Regex UnsafeAppCharsRegex = new(
        @"[&|;<>`$\r\n""']|(?:\s|^)(?:/c|/k|-enc|-command|--eval)\b",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static bool TryNormalizeAppTarget(string rawName, out string canonical)
    {
        canonical = "";
        string cleaned = (rawName ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(cleaned) || cleaned.Length > 64) return false;
        if (UnsafeAppCharsRegex.IsMatch(cleaned)) return false;

        if (AppAliases.TryGetValue(cleaned, out string? mapped)) cleaned = mapped;

        if (cleaned is "desktop" or "downloads" or "documents" or "pictures" or "videos"
            or "calculator" or "notepad" or "files" or "browser" or "settings" or "camera"
            or "paint" or "terminal" or "mail" or "calendar" or "chrome" or "edge" or "firefox"
            or "vscode" or "cursor" or "wechat" or "qq" or "feishu" or "dingtalk"
            or "cloudmusic" or "qqmusic" or "spotify" or "slack" or "discord"
            or "steam" or "obsidian" or "notion" or "word" or "excel" or "powerpoint" or "wps")
        {
            canonical = cleaned;
            return true;
        }
        return false;
    }

    public static (bool Ok, string Message) OpenAllowlistedAppOrFolder(string rawName)
    {
        string input = (rawName ?? "").Trim();
        if (string.IsNullOrEmpty(input) || UnsafeAppCharsRegex.IsMatch(input))
            return (false, "应用名称无效，请直接提供应用名，如 edge、chrome、wechat、notepad。");

        if (TryNormalizeAppTarget(input, out string canonical))
        {
            try
            {
                string target = ResolveCanonicalAppTarget(canonical);
                if (string.IsNullOrEmpty(target))
                    return (false, $"未在本机找到 {canonical}");

                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                return (true, $"已打开 {canonical}");
            }
            catch (Exception ex)
            {
                return (false, $"打开 {canonical} 失败：{ex.Message}");
            }
        }

        // Dynamic fallback: search Windows App Paths & Start Menu shortcuts safely (zero shell command execution)
        string? dynamicTarget = ResolveFromAppPathsOrStartMenu(input);
        if (!string.IsNullOrEmpty(dynamicTarget))
        {
            try
            {
                Process.Start(new ProcessStartInfo(dynamicTarget) { UseShellExecute = true });
                return (true, $"已打开 {input}");
            }
            catch (Exception ex)
            {
                return (false, $"打开 {input} 失败：{ex.Message}");
            }
        }

        return (false, $"未找到「{input}」。常用名称：edge、chrome、firefox、wechat、qq、notepad、calculator、files、vscode、terminal、settings。");
    }

    public static (bool Ok, string Message) OpenUrl(string rawUrl, string? browser = null)
    {
        string url = (rawUrl ?? "").Trim();
        if (string.IsNullOrEmpty(url))
            return (false, "网址不能为空");

        if (!url.Contains("://", StringComparison.Ordinal) && url.Contains('.') && !url.Contains(' '))
            url = "https://" + url;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return (false, "仅支持打开 http/https 网址");
        }

        string normalizedUrl = uri.AbsoluteUri;
        try
        {
            string? browserExe = ResolveBrowserExecutable(browser);
            if (!string.IsNullOrEmpty(browserExe))
            {
                var psi = new ProcessStartInfo(browserExe) { UseShellExecute = true };
                psi.ArgumentList.Add(normalizedUrl);
                Process.Start(psi);
                return (true, $"已用 {browser} 打开 {uri.Host}");
            }

            Process.Start(new ProcessStartInfo(normalizedUrl) { UseShellExecute = true });
            return (true, $"已打开 {uri.Host}");
        }
        catch (Exception ex)
        {
            // Fallback to default browser if specific browser failed to spawn
            try
            {
                Process.Start(new ProcessStartInfo(normalizedUrl) { UseShellExecute = true });
                return (true, $"已打开 {uri.Host}");
            }
            catch
            {
                return (false, $"打开网址失败：{ex.Message}");
            }
        }
    }

    public static (bool Ok, string Message) WebSearch(string query, string? engine = null, string? browser = null)
    {
        string q = (query ?? "").Trim();
        if (string.IsNullOrEmpty(q))
            return (false, "搜索关键词不能为空");

        string enc = Uri.EscapeDataString(q);
        string eng = (engine ?? "bing").Trim().ToLowerInvariant();
        string url = eng switch
        {
            "google" or "谷歌" => $"https://www.google.com/search?q={enc}",
            "baidu" or "百度" => $"https://www.baidu.com/s?wd={enc}",
            "github" => $"https://github.com/search?q={enc}",
            "bilibili" or "b站" => $"https://search.bilibili.com/all?keyword={enc}",
            _ => $"https://www.bing.com/search?q={enc}"
        };

        var (ok, _) = OpenUrl(url, browser);
        return ok
            ? (true, string.IsNullOrWhiteSpace(browser) ? $"已搜索「{q}」" : $"已用 {browser} 搜索「{q}」")
            : (false, $"搜索「{q}」失败");
    }

    private static string? ResolveBrowserExecutable(string? browser)
    {
        if (string.IsNullOrWhiteSpace(browser)) return null;
        if (!TryNormalizeAppTarget(browser, out string canonical)) return null;
        return canonical switch
        {
            "edge" => ResolveInstalledExe("msedge.exe", @"Microsoft\Edge\Application\msedge.exe") ?? "msedge.exe",
            "chrome" => ResolveInstalledExe("chrome.exe", @"Google\Chrome\Application\chrome.exe") ?? "chrome.exe",
            "firefox" => ResolveInstalledExe("firefox.exe", @"Mozilla Firefox\firefox.exe") ?? "firefox.exe",
            _ => null
        };
    }

    private static string ResolveCanonicalAppTarget(string canonical) => canonical switch
    {
        "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        "downloads" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "calculator" => "calc.exe",
        "notepad" => "notepad.exe",
        "files" => "explorer.exe",
        "browser" => "https://www.bing.com",
        "settings" => "ms-settings:",
        "camera" => "microsoft.windows.camera:",
        "paint" => "mspaint.exe",
        "terminal" => "wt.exe",
        "mail" => "mailto:",
        "calendar" => "outlookcal:",
        "chrome" => ResolveInstalledExe("chrome.exe", @"Google\Chrome\Application\chrome.exe") ?? "chrome.exe",
        "edge" => ResolveInstalledExe("msedge.exe", @"Microsoft\Edge\Application\msedge.exe") ?? "msedge.exe",
        "firefox" => ResolveInstalledExe("firefox.exe", @"Mozilla Firefox\firefox.exe") ?? "firefox.exe",
        "vscode" => ResolveInstalledExe("Code.exe", @"Programs\Microsoft VS Code\Code.exe") ?? "code",
        "cursor" => ResolveInstalledExe("Cursor.exe", @"Programs\cursor\Cursor.exe") ?? "cursor",
        "wechat" => ResolveInstalledExe("Weixin.exe", @"Tencent\Weixin\Weixin.exe")
                    ?? ResolveInstalledExe("WeChat.exe", @"Tencent\WeChat\WeChat.exe")
                    ?? "weixin:",
        "qq" => ResolveInstalledExe("QQ.exe", @"Tencent\QQNT\QQ.exe") ?? "tencent://",
        "feishu" => ResolveInstalledExe("Feishu.exe", @"Feishu\Feishu.exe") ?? "feishu:",
        "dingtalk" => ResolveInstalledExe("DingtalkLauncher.exe", @"DingDing\DingtalkLauncher.exe") ?? "dingtalk:",
        "cloudmusic" => ResolveInstalledExe("cloudmusic.exe", @"Netease\CloudMusic\cloudmusic.exe") ?? "orpheus://",
        "qqmusic" => ResolveInstalledExe("QQMusic.exe", @"Tencent\QQMusic\QQMusic.exe") ?? "qqmusic://",
        "spotify" => "spotify:",
        "slack" => "slack:",
        "discord" => "discord:",
        "steam" => ResolveInstalledExe("steam.exe", @"Steam\steam.exe") ?? "steam://",
        "obsidian" => ResolveInstalledExe("Obsidian.exe", @"Programs\obsidian\Obsidian.exe") ?? "obsidian://",
        "notion" => ResolveInstalledExe("Notion.exe", @"Programs\Notion\Notion.exe") ?? "notion://",
        "word" => "winword.exe",
        "excel" => "excel.exe",
        "powerpoint" => "powerpnt.exe",
        "wps" => "wps.exe",
        _ => ""
    };

    private static string? ResolveFromAppPathsOrStartMenu(string rawQuery)
    {
        string q = rawQuery.Trim();
        if (q.Length < 2) return null;

        // 1. Check Registry App Paths (HKCU / HKLM)
        string exeKey = q.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? q : q + ".exe";
        foreach (var root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            try
            {
                using var k = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeKey}", false);
                if (k?.GetValue(null) is string pathVal && !string.IsNullOrWhiteSpace(pathVal))
                {
                    string clean = pathVal.Trim().Trim('"');
                    if (File.Exists(clean)) return clean;
                }
            }
            catch { }
        }

        // 2. Check Start Menu .lnk shortcuts (exact or contains match, safe .lnk files only)
        string[] startDirs =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
        };
        string? partialMatch = null;
        foreach (string dir in startDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (string.Equals(name, q, StringComparison.OrdinalIgnoreCase))
                        return lnk;
                    if (partialMatch == null && name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("卸载", StringComparison.OrdinalIgnoreCase))
                    {
                        partialMatch = lnk;
                    }
                }
            }
            catch { }
        }
        return partialMatch;
    }

    private static string? ResolveInstalledExe(string exeName, string relativeSubPath)
    {
        string[] roots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string full = Path.Combine(root, relativeSubPath);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static (int AbsX, int AbsY) PhysicalToAbsolute(int physX, int physY)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        int ax = (int)Math.Round(((physX - vx) * 65535.0) / Math.Max(1, vw - 1));
        int ay = (int)Math.Round(((physY - vy) * 65535.0) / Math.Max(1, vh - 1));
        return (Math.Clamp(ax, 0, 65535), Math.Clamp(ay, 0, 65535));
    }

    private static INPUT MakeVkInput(ushort vk, bool keyUp, bool extended) => new()
    {
        type = INPUT_KEYBOARD,
        u = new INPUTUNION
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                dwFlags = (keyUp ? KEYEVENTF_KEYUP : 0u) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u)
            }
        }
    };
}
