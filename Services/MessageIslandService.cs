using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Island.Services;

public enum IslandMessageSource
{
    System,
    WeChat,
    QQ
}

public sealed record IslandMessage(
    IslandMessageSource Source,
    string AppName,
    string Sender,
    string Preview,
    DateTime Timestamp,
    ImageSource? Icon,
    uint NotificationId = 0);

/// <summary>
/// 3-channel non-invasive message island service for WeChat 4.0 (Weixin.exe), WeChat 3.9, QQ/TIM, and Windows Toasts:
/// - Channel 1 (Primary): Windows UserNotificationListener event + 1.2s lightweight diff poller
///   (works reliably on unpackaged Win32/WPF EXEs and handles AppInfo NotImplementedException safely).
/// - Channel 2 (Window/Shell Assist): Win32 HSHELL_FLASH taskbar flash + SetWinEventHook for WeChat 4.0/3.9/QQ.
/// - Channel 3 (Tray Chime Assist): Detects brief WeChat/QQ notification sound burst when minimized to tray
///   with Windows Toast disabled (ignores continuous voice/video calls).
/// </summary>
public sealed class MessageIslandService : IDisposable
{
    private const int HSHELL_REDRAW = 6;
    private const int HSHELL_FLASH = 0x8006;

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool RegisterShellHookWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool DeregisterShellHookWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string lpString);

    private readonly ConcurrentDictionary<uint, (IslandMessageSource? Source, DateTime CachedAt)> _pidSourceCache = new();
    private readonly ConcurrentDictionary<IslandMessageSource, DateTime> _lastPrimaryToastUtc = new();
    private readonly ConcurrentDictionary<IslandMessageSource, DateTime> _lastAssistPopupUtc = new();
    private readonly ConcurrentDictionary<IslandMessageSource, DateTime> _lastAudibleUtc = new();
    private readonly ConcurrentDictionary<IslandMessageSource, DateTime> _lastSilentSinceUtc = new();
    private readonly ConcurrentDictionary<IslandMessageSource, Dictionary<string, (int Count, string Raw)>> _uiaUnreadBaseline = new();
    private HashSet<uint> _cachedWeChatPids = new();
    private HashSet<uint> _cachedQqPids = new();
    private DateTime _pidRefreshUtc = DateTime.MinValue;
    private readonly HashSet<uint> _seenNotificationIds = new();
    private readonly HashSet<uint> _dismissedNotificationIds = new();
    private readonly List<IslandMessage> _recentMessages = new();
    private readonly object _historyLock = new();
    private readonly object _audioEnumLock = new();
    private MMDeviceEnumerator? _audioEnumerator;

    private IntPtr _shellHookHwnd;
    private uint _shellHookMessageId;
    private Timer? _pollTimer;
    private int _polling;
    private bool _listenerAttached;
    private bool _initialSeedDone;
    private int _lastBadgeCount = -1;
    private bool _assistEnabled = true;
    private bool _interruptEnabled = true;
    private bool _foregroundSilenceEnabled = true;
    private bool _suppressAntigravityDuplicateToast = true;
    private DateTime _mcpAntigravitySuppressUntilUtc = DateTime.MinValue;
    private bool _disposed;

    public event Action<IslandMessage>? MessageArrived;
    public event Action<MailMessageItem>? ToastOtpDetected;
    public event Action<int>? BadgeCountChanged;

    public bool IsListenerAttached => _listenerAttached;
    public uint ShellHookMessageId => _shellHookMessageId;
    public bool InterruptEnabled { get => _interruptEnabled; set => _interruptEnabled = value; }
    public bool ForegroundSilenceEnabled { get => _foregroundSilenceEnabled; set => _foregroundSilenceEnabled = value; }
    public bool SuppressAntigravityDuplicateToast { get => _suppressAntigravityDuplicateToast; set => _suppressAntigravityDuplicateToast = value; }

    public void MarkMcpActivity(string sourceHint = "antigravity", double suppressSeconds = 18.0)
    {
        if (sourceHint.Contains("antigravity", StringComparison.OrdinalIgnoreCase))
            _mcpAntigravitySuppressUntilUtc = DateTime.UtcNow.AddSeconds(Math.Clamp(suppressSeconds, 4.0, 60.0));
    }

    private static bool IsAntigravityToast(IslandMessage msg)
    {
        return msg.AppName.Contains("Antigravity", StringComparison.OrdinalIgnoreCase) ||
               msg.Sender.Contains("Antigravity", StringComparison.OrdinalIgnoreCase) ||
               msg.AppName.Contains("反重力", StringComparison.OrdinalIgnoreCase) ||
               msg.Sender.Contains("反重力", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsSourceInForeground(IslandMessageSource source)
    {
        if (!_foregroundSilenceEnabled) return false;
        return source switch
        {
            IslandMessageSource.WeChat => SystemMonitorService.IsProcessInForeground("Weixin", "WeChat"),
            IslandMessageSource.QQ => SystemMonitorService.IsProcessInForeground("QQ", "TIM"),
            _ => false
        };
    }

    public bool AssistEnabled
    {
        get => _assistEnabled;
        set
        {
            if (_assistEnabled == value) return;
            _assistEnabled = value;
            if (_assistEnabled) InstallWinEventHooks();
            else RemoveWinEventHooks();
        }
    }

    public void RegisterShellHook(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _shellHookHwnd != IntPtr.Zero) return;
        try
        {
            _shellHookMessageId = RegisterWindowMessage("SHELLHOOK");
            if (_shellHookMessageId != 0 && RegisterShellHookWindow(hwnd))
                _shellHookHwnd = hwnd;
        }
        catch { }
    }

    public void HandleShellHook(IntPtr wParam, IntPtr lParam)
    {
        if (_disposed || !_assistEnabled || !_interruptEnabled) return;
        int code = wParam.ToInt32();
        if (code != HSHELL_FLASH && code != HSHELL_REDRAW) return;
        if (lParam == IntPtr.Zero) return;

        try
        {
            GetWindowThreadProcessId(lParam, out uint pid);
            if (pid == 0) return;
            var source = ResolveChatProcessSource(pid);
            if (source == null) return;

            // Only treat HSHELL_FLASH (or non-foreground redraw with unread count) as incoming message
            if (code == HSHELL_FLASH)
            {
                if (IsSuppressedByRecentToast(source.Value) || IsSourceInForeground(source.Value)) return;
                var titleSb = new StringBuilder(256);
                GetWindowText(lParam, titleSb, titleSb.Capacity);
                string t = titleSb.ToString().Trim();
                string preview = !string.IsNullOrWhiteSpace(t) && t != "微信" && t != "QQ"
                    ? $"{t} · 点击查看消息"
                    : "收到新消息，点击打开查看";
                EmitAssistMessage(source.Value, preview);
            }
        }
        catch { }
    }

    public async Task InitializeAsync(bool enableAssist, bool enableInterrupt)
    {
        _interruptEnabled = enableInterrupt;
        _assistEnabled = enableAssist;

        // Avoid global WinEventHook(EVENT_OBJECT_NAMECHANGE/SHOW, pid=0) which floods WPF's UI thread message pump
        // across every app on Windows, and avoid eager startup UIA FindAll walks.
        // WeChat/QQ coverage relies on UserNotificationListener + zero-overhead HSHELL_FLASH + cached audio chime.

        try
        {
            var listener = UserNotificationListener.Current;
            if (listener.GetAccessStatus() == UserNotificationListenerAccessStatus.Allowed)
            {
                AttachNotificationListener(listener);
                await SeedExistingNotificationsAsync(listener);
            }
        }
        catch { }

        // Lightweight 2.2s background diff poller (UserNotificationListener also pushes immediately via event)
        _pollTimer ??= new Timer(_ => _ = PollTickAsync(), null, TimeSpan.FromMilliseconds(2200), TimeSpan.FromMilliseconds(2200));
    }

    public async Task<bool> EnsureNotificationAccessAsync()
    {
        try
        {
            var listener = UserNotificationListener.Current;
            var status = listener.GetAccessStatus();
            if (status == UserNotificationListenerAccessStatus.Unspecified)
                status = await listener.RequestAccessAsync();

            if (status == UserNotificationListenerAccessStatus.Allowed)
            {
                AttachNotificationListener(listener);
                if (!_initialSeedDone)
                    await SeedExistingNotificationsAsync(listener);
                return true;
            }
        }
        catch { }
        return false;
    }

    public void TriggerTestMessage(IslandMessageSource source)
    {
        string app = source == IslandMessageSource.WeChat ? "微信" : "QQ";
        var msg = new IslandMessage(
            source,
            app,
            source == IslandMessageSource.WeChat ? "文件传输助手" : "QQ 好友",
            "这是一条灵动岛测试消息，点击卡片可直接唤醒窗口",
            DateTime.Now,
            null,
            0);
        RecordAndEmit(msg);
    }

    public async Task<List<IslandMessage>> LoadSystemNotificationsAsync(int maxCount = 10)
    {
        var output = new List<IslandMessage>();
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener.GetAccessStatus() == UserNotificationListenerAccessStatus.Allowed)
            {
                var notifications = await listener.GetNotificationsAsync(NotificationKinds.Toast);
                foreach (var n in notifications.OrderByDescending(x => x.CreationTime).Take(maxCount * 2))
                {
                    bool dismissed;
                    lock (_historyLock) dismissed = _dismissedNotificationIds.Contains(n.Id);
                    if (dismissed) continue;

                    var msg = await ParseUserNotificationAsync(n);
                    if (msg != null)
                    {
                        output.Add(msg);
                        if (output.Count >= maxCount) break;
                    }
                }
            }
        }
        catch { }

        lock (_historyLock)
        {
            foreach (var m in _recentMessages)
            {
                if (output.Count >= maxCount) break;
                if (m.NotificationId == 0 && !output.Any(o => o.Source == m.Source && o.Preview == m.Preview))
                    output.Add(m);
            }
        }

        return output.OrderByDescending(m => m.Timestamp).Take(maxCount).ToList();
    }

    public void DismissMessage(IslandMessage msg)
    {
        if (msg == null) return;
        lock (_historyLock)
        {
            if (msg.NotificationId != 0) _dismissedNotificationIds.Add(msg.NotificationId);
            _recentMessages.RemoveAll(m =>
                (msg.NotificationId != 0 && m.NotificationId == msg.NotificationId) ||
                (m.Source == msg.Source && m.Sender == msg.Sender && m.Preview == msg.Preview && m.Timestamp == msg.Timestamp));
        }
        if (msg.NotificationId != 0)
        {
            try { UserNotificationListener.Current.RemoveNotification(msg.NotificationId); } catch { }
        }
        EmitBadgeIfChanged(Math.Max(0, _lastBadgeCount - 1));
    }

    public async Task ClearAllMessagesAsync()
    {
        lock (_historyLock)
        {
            foreach (var m in _recentMessages)
            {
                if (m.NotificationId != 0) _dismissedNotificationIds.Add(m.NotificationId);
            }
            _recentMessages.Clear();
        }
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener.GetAccessStatus() == UserNotificationListenerAccessStatus.Allowed)
            {
                var notifications = await listener.GetNotificationsAsync(NotificationKinds.Toast);
                foreach (var n in notifications)
                {
                    lock (_historyLock) _dismissedNotificationIds.Add(n.Id);
                    try { listener.RemoveNotification(n.Id); } catch { }
                }
            }
        }
        catch { }
        EmitBadgeIfChanged(0);
    }

    public static void FocusSourceApp(IslandMessageSource source)
    {
        // Run off UI thread so UIA tray lookup & wake never stall WPF animations
        _ = Task.Run(() =>
        {
            switch (source)
            {
                case IslandMessageSource.WeChat:
                    SystemMonitorService.FocusProcessMainWindow("Weixin", "WeChat");
                    break;
                case IslandMessageSource.QQ:
                    SystemMonitorService.FocusProcessMainWindow("QQ", "TIM");
                    break;
            }
        });
    }

    private async Task SeedExistingNotificationsAsync(UserNotificationListener listener)
    {
        try
        {
            var existing = await listener.GetNotificationsAsync(NotificationKinds.Toast);
            lock (_historyLock)
            {
                foreach (var n in existing)
                    _seenNotificationIds.Add(n.Id);
            }
            _initialSeedDone = true;
            EmitBadgeIfChanged(existing.Count);
        }
        catch { }
    }

    private async Task PollTickAsync()
    {
        if (_disposed || Interlocked.Exchange(ref _polling, 1) == 1) return;
        try
        {
            // Channel 1 diff poll: reliably catches all Windows Toasts on unpackaged EXEs
            await PollWindowsToastsOnceAsync();

            // Channel 3: Tray-minimized WeChat 4.0 / QQ notification chime detector
            if (_assistEnabled && _interruptEnabled)
                CheckTrayChatAudioChime();
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private async Task PollWindowsToastsOnceAsync()
    {
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed) return;
            if (!_listenerAttached) AttachNotificationListener(listener);

            var notifications = await listener.GetNotificationsAsync(NotificationKinds.Toast);
            EmitBadgeIfChanged(notifications.Count);

            if (!_initialSeedDone)
            {
                lock (_historyLock)
                {
                    foreach (var n in notifications) _seenNotificationIds.Add(n.Id);
                }
                _initialSeedDone = true;
            }
            else if (_interruptEnabled)
            {
                var fresh = new List<UserNotification>();
                lock (_historyLock)
                {
                    if (_seenNotificationIds.Count > 512) _seenNotificationIds.Clear();
                    foreach (var n in notifications)
                    {
                        if (_seenNotificationIds.Add(n.Id) && (DateTimeOffset.Now - n.CreationTime).TotalSeconds <= 15)
                            fresh.Add(n);
                    }
                }

                foreach (var n in fresh.OrderBy(x => x.CreationTime))
                {
                    var msg = await ParseUserNotificationAsync(n);
                    if (msg == null) continue;
                    if (msg.Source is IslandMessageSource.WeChat or IslandMessageSource.QQ)
                        _lastPrimaryToastUtc[msg.Source] = DateTime.UtcNow;

                    // Dedupe duplicate Antigravity Windows Toast when MCP bridge already owns it
                    if (IsAntigravityToast(msg) &&
                        (_suppressAntigravityDuplicateToast || DateTime.UtcNow < _mcpAntigravitySuppressUntilUtc))
                    {
                        RecordOnly(msg);
                        continue;
                    }

                    // Foreground silence: if user is already chatting in WeChat/QQ or staring at Antigravity, do not interrupt!
                    if (IsSourceInForeground(msg.Source) ||
                        (_foregroundSilenceEnabled && IsAntigravityToast(msg) && SystemMonitorService.IsProcessInForeground("Antigravity")))
                    {
                        RecordOnly(msg);
                        continue;
                    }

                    // Windows Toast OTP extraction (zero-config fallback for Outlook / Hotmail / Edge / Mail notifications!)
                    if (msg.Source == IslandMessageSource.System)
                    {
                        string? toastOtp = MailMonitorService.ExtractOtpCode($"{msg.AppName} {msg.Sender}", msg.Preview);
                        if (!string.IsNullOrEmpty(toastOtp))
                        {
                            RecordOnly(msg);
                            ToastOtpDetected?.Invoke(new MailMessageItem(
                                "toast",
                                msg.AppName,
                                string.IsNullOrWhiteSpace(msg.AppName) ? "系统通知" : msg.AppName,
                                msg.NotificationId,
                                string.IsNullOrWhiteSpace(msg.Sender) ? msg.AppName : msg.Sender,
                                "",
                                msg.Sender,
                                msg.Preview,
                                toastOtp,
                                msg.Timestamp));
                            continue;
                        }
                    }

                    RecordAndEmit(msg);
                }
            }
        }
        catch { }
    }

    private void CheckTrayChatAudioChime()
    {
        try
        {
            // Refresh WeChat/QQ PIDs at most once every 15 seconds (avoids 4 OS process-table snapshots every tick!)
            var now = DateTime.UtcNow;
            if ((now - _pidRefreshUtc).TotalSeconds >= 15.0)
            {
                _pidRefreshUtc = now;
                _cachedWeChatPids = CollectPids("Weixin", "WeChat");
                _cachedQqPids = CollectPids("QQ", "TIM");
            }

            var weixinPids = _cachedWeChatPids;
            var qqPids = _cachedQqPids;
            if (weixinPids.Count == 0 && qqPids.Count == 0) return;

            bool wechatAudible = false;
            bool qqAudible = false;

            lock (_audioEnumLock)
            {
                if (_disposed) return;
                try
                {
                    _audioEnumerator ??= new MMDeviceEnumerator();
                    using var device = _audioEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        uint pid = session.GetProcessID;
                        if (pid == 0) continue;

                        bool isWeChat = weixinPids.Contains(pid);
                        bool isQQ = !isWeChat && qqPids.Contains(pid);
                        if (!isWeChat && !isQQ) continue;

                        if (session.AudioMeterInformation.MasterPeakValue > 0.002f)
                        {
                            if (isWeChat) wechatAudible = true;
                            else qqAudible = true;
                        }
                    }
                }
                catch
                {
                    try { _audioEnumerator?.Dispose(); } catch { }
                    _audioEnumerator = null;
                    return;
                }
            }

            EvaluateChimeTrigger(IslandMessageSource.WeChat, weixinPids, wechatAudible);
            EvaluateChimeTrigger(IslandMessageSource.QQ, qqPids, qqAudible);
        }
        catch { }
    }

    private void EvaluateChimeTrigger(IslandMessageSource source, HashSet<uint> pids, bool isAudible)
    {
        if (pids.Count == 0) return;
        var now = DateTime.UtcNow;

        if (!isAudible)
        {
            _lastSilentSinceUtc.TryAdd(source, now);
            return;
        }

        // Check if foreground window already belongs to WeChat/QQ (user is already chatting inside the app)
        IntPtr fg = GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fg, out uint fgPid);
            if (pids.Contains(fgPid))
            {
                _lastSilentSinceUtc.TryRemove(source, out _);
                _lastAudibleUtc[source] = now;
                return;
            }
        }

        bool wasSilentLongEnough = _lastSilentSinceUtc.TryGetValue(source, out var silentSince) &&
                                   (now - silentSince).TotalSeconds >= 2.2;
        bool hadRecentSound = _lastAudibleUtc.TryGetValue(source, out var lastSound) &&
                              (now - lastSound).TotalSeconds < 2.2;

        _lastAudibleUtc[source] = now;
        _lastSilentSinceUtc.TryRemove(source, out _);

        // Trigger only on fresh sound onset after >= 2.2s silence (prevents voice/video call spam)
        if (wasSilentLongEnough && !hadRecentSound && !IsSuppressedByRecentToast(source))
        {
            string app = source == IslandMessageSource.WeChat ? "微信" : "QQ";
            EmitAssistMessage(source, $"收到新的{app}消息，点击打开查看");
        }
    }

    private static HashSet<uint> CollectPids(params string[] names)
    {
        var set = new HashSet<uint>();
        foreach (string name in names)
        {
            var procs = Process.GetProcessesByName(name);
            try
            {
                foreach (var p in procs) set.Add((uint)p.Id);
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        return set;
    }

    private bool IsSuppressedByRecentToast(IslandMessageSource source)
    {
        return _lastPrimaryToastUtc.TryGetValue(source, out var lastToast) &&
               (DateTime.UtcNow - lastToast).TotalSeconds < 4.0;
    }

    private void EmitBadgeIfChanged(int count)
    {
        if (count == _lastBadgeCount) return;
        _lastBadgeCount = count;
        BadgeCountChanged?.Invoke(count);
    }

    private void AttachNotificationListener(UserNotificationListener listener)
    {
        if (_listenerAttached) return;
        try
        {
            listener.NotificationChanged += OnNotificationChanged;
            _listenerAttached = true;
        }
        catch { }
    }

    private void OnNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        if (_disposed) return;
        _ = PollTickAsync();
    }

    private static async Task<IslandMessage?> ParseUserNotificationAsync(UserNotification n)
    {
        try
        {
            // Wrap AppInfo calls individually: unpackaged Win32 toasts often throw NotImplementedException here!
            string appName = "通知";
            string aumid = "";
            try { appName = n.AppInfo?.DisplayInfo?.DisplayName ?? "通知"; } catch { }
            try { aumid = n.AppInfo?.AppUserModelId ?? ""; } catch { }

            string title = "";
            string body = "";
            try
            {
                var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding != null)
                {
                    var texts = binding.GetTextElements();
                    if (texts != null)
                    {
                        if (texts.Count > 0) title = (texts[0].Text ?? "").Trim();
                        if (texts.Count > 1)
                            body = string.Join(" ", texts.Skip(1).Select(t => (t.Text ?? "").Trim()).Where(s => s.Length > 0));
                    }
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
                return null;

            var source = ClassifyApp(appName, aumid);
            string sender = ExtractChatSender(source, appName, title, body);
            string preview = string.IsNullOrWhiteSpace(body) ? title : body;
            preview = preview.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (preview.Length > 48) preview = preview[..48] + "…";

            ImageSource? icon = null;
            try
            {
                var logo = n.AppInfo?.DisplayInfo?.GetLogo(new Windows.Foundation.Size(24, 24));
                if (logo != null)
                {
                    using var stream = await logo.OpenReadAsync();
                    using var ms = new MemoryStream();
                    await stream.AsStreamForRead().CopyToAsync(ms);
                    ms.Position = 0;

                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.StreamSource = ms;
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 32;
                    bmp.EndInit();
                    bmp.Freeze();
                    icon = bmp;
                }
            }
            catch { }

            string displayApp = source switch
            {
                IslandMessageSource.WeChat => "微信",
                IslandMessageSource.QQ => "QQ",
                _ => appName
            };

            return new IslandMessage(source, displayApp, sender, preview, n.CreationTime.LocalDateTime, icon, n.Id);
        }
        catch
        {
            return null;
        }
    }

    private static IslandMessageSource ClassifyApp(string appName, string aumid)
    {
        string combined = $"{appName} {aumid}";
        if (combined.Contains("QQ音乐", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("QQMusic", StringComparison.OrdinalIgnoreCase))
        {
            return IslandMessageSource.System;
        }

        if (combined.Contains("微信", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("WeChat", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Weixin", StringComparison.OrdinalIgnoreCase))
        {
            return IslandMessageSource.WeChat;
        }

        if (combined.Contains("Tencent.QQ", StringComparison.OrdinalIgnoreCase) ||
            combined.Equals("QQ", StringComparison.OrdinalIgnoreCase) ||
            combined.StartsWith("QQ ", StringComparison.OrdinalIgnoreCase) ||
            combined.EndsWith(" QQ", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("TIM", StringComparison.OrdinalIgnoreCase))
        {
            return IslandMessageSource.QQ;
        }

        return IslandMessageSource.System;
    }

    // Global WinEventHooks (EVENT_OBJECT_NAMECHANGE / EVENT_OBJECT_SHOW across all PIDs) intentionally omitted:
    // hooking pid=0 floods the WPF UI thread with cross-app messages/sec and causes UI lag.
    private void InstallWinEventHooks() { }
    private void RemoveWinEventHooks() { }

    private static readonly Regex ToastBodySenderRegex = new(
        @"^(?:\[\d+条\]\s*)?([^:：\r\n]{1,24})\s*[:：]",
        RegexOptions.Compiled);

    private static readonly Regex ToastSentMsgRegex = new(
        @"^([^\s:：\r\n]{1,20})\s*发来",
        RegexOptions.Compiled);

    private static readonly Regex LeadingCountPrefixRegex = new(
        @"^(?:\[\d+条\]|\(\d+\)|（\d+）)\s*",
        RegexOptions.Compiled);

    private static string ExtractChatSender(IslandMessageSource source, string appName, string title, string body)
    {
        string cleanTitle = LeadingCountPrefixRegex.Replace((title ?? "").Trim(), "").Trim();
        if (source is not (IslandMessageSource.WeChat or IslandMessageSource.QQ))
            return string.IsNullOrWhiteSpace(cleanTitle) ? appName : cleanTitle;

        bool isGenericTitle = string.IsNullOrWhiteSpace(cleanTitle) ||
                              cleanTitle.Equals("微信", StringComparison.OrdinalIgnoreCase) ||
                              cleanTitle.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                              cleanTitle.Equals("Weixin", StringComparison.OrdinalIgnoreCase) ||
                              cleanTitle.Equals("QQ", StringComparison.OrdinalIgnoreCase) ||
                              cleanTitle.Equals("TIM", StringComparison.OrdinalIgnoreCase) ||
                              cleanTitle.Contains("新消息", StringComparison.Ordinal);

        if (!isGenericTitle)
            return cleanTitle.Length > 24 ? cleanTitle[..24] + "…" : cleanTitle;

        // WeChat 4.0 / 3.9 sometimes puts generic "微信" in title and "张三: 你好" or "张三发来一条消息" in body
        string cleanBody = (body ?? "").Trim();
        if (!string.IsNullOrEmpty(cleanBody))
        {
            var m1 = ToastBodySenderRegex.Match(cleanBody);
            if (m1.Success)
            {
                string cand = m1.Groups[1].Value.Trim();
                if (cand.Length is > 0 and <= 24 && !IsIgnoredWeChatRow(cand))
                    return cand;
            }
            var m2 = ToastSentMsgRegex.Match(cleanBody);
            if (m2.Success)
            {
                string cand = m2.Groups[1].Value.Trim();
                if (cand.Length is > 0 and <= 24 && !IsIgnoredWeChatRow(cand))
                    return cand;
            }
        }

        return source == IslandMessageSource.WeChat ? "微信" : "QQ";
    }

    private void EmitAssistMessage(IslandMessageSource source, string preview)
    {
        var now = DateTime.UtcNow;
        if (_lastAssistPopupUtc.TryGetValue(source, out var last) && (now - last).TotalSeconds < 3.5)
            return;
        _lastAssistPopupUtc[source] = now;

        string appName = source == IslandMessageSource.WeChat ? "微信" : "QQ";
        string cleanPreview = preview.Length > 44 ? preview[..44] + "…" : preview;

        // Wait briefly (500ms) & poll Windows Toast first so official exact sender name wins over fallback
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            await PollWindowsToastsOnceAsync();
            if (IsSuppressedByRecentToast(source))
                return;

            // Use strict Diff-based UIA unread detector: ONLY reports a contact whose unread count/row actually increased!
            string? sender = TryDetectNewlyChangedUnreadSenderViaUia(source);
            string finalSender = !string.IsNullOrWhiteSpace(sender) ? sender : appName;
            RecordAndEmit(new IslandMessage(source, appName, finalSender, cleanPreview, DateTime.Now, null, 0));
        });
    }

    private static readonly Regex UiaUnreadRowRegex = new(
        @"^(.+?)\s+(?:\[(\d+)条\]|(\d+)条新消息|(\d+)条未读|(有新消息|未读))",
        RegexOptions.Compiled);

    private static bool IsIgnoredWeChatRow(string name)
    {
        return name.Contains("折叠", StringComparison.Ordinal) ||
               name.Contains("订阅号", StringComparison.Ordinal) ||
               name.Contains("服务号", StringComparison.Ordinal) ||
               name.Contains("公众号", StringComparison.Ordinal) ||
               name.Equals("微信运动", StringComparison.Ordinal) ||
               name.Equals("微信", StringComparison.Ordinal) ||
               name.Equals("QQ", StringComparison.Ordinal);
    }

    private void RefreshUiaUnreadBaseline(IslandMessageSource source)
    {
        var snap = ScanUiaUnreadMap(source);
        if (snap != null)
            _uiaUnreadBaseline[source] = snap;
    }

    /// <summary>
    /// Diff-based UIA unread sender detection:
    /// Compares current unread rows against previous baseline and ONLY returns a contact whose
    /// unread count strictly increased (or newly became unread / changed raw preview).
    /// NEVER blindly returns the top pinned old unread row!
    /// </summary>
    private string? TryDetectNewlyChangedUnreadSenderViaUia(IslandMessageSource source)
    {
        var current = ScanUiaUnreadMap(source);
        if (current == null) return null;

        _uiaUnreadBaseline.TryGetValue(source, out var prev);
        _uiaUnreadBaseline[source] = current;

        if (prev == null)
        {
            // No baseline yet: only trust if there is exactly ONE unread contact total
            return current.Count == 1 ? current.Keys.First() : null;
        }

        var changed = new List<(string Name, int Delta)>();
        foreach (var (name, info) in current)
        {
            if (!prev.TryGetValue(name, out var oldInfo))
            {
                changed.Add((name, info.Count));
            }
            else if (info.Count > oldInfo.Count)
            {
                changed.Add((name, info.Count - oldInfo.Count));
            }
            else if (!string.Equals(info.Raw, oldInfo.Raw, StringComparison.Ordinal))
            {
                changed.Add((name, 1));
            }
        }

        if (changed.Count == 1)
            return changed[0].Name;

        // If multiple changed at the exact same tick, pick the one with largest unread jump if unambiguous
        if (changed.Count > 1)
        {
            var ordered = changed.OrderByDescending(c => c.Delta).ToList();
            if (ordered[0].Delta > ordered[1].Delta)
                return ordered[0].Name;
        }

        return null;
    }

    private static Dictionary<string, (int Count, string Raw)>? ScanUiaUnreadMap(IslandMessageSource source)
    {
        try
        {
            string[] procNames = source == IslandMessageSource.WeChat
                ? new[] { "Weixin", "WeChat" }
                : new[] { "QQ", "TIM" };

            IntPtr targetHwnd = IntPtr.Zero;
            foreach (string name in procNames)
            {
                var procs = Process.GetProcessesByName(name);
                try
                {
                    foreach (var p in procs)
                    {
                        if (p.MainWindowHandle != IntPtr.Zero)
                        {
                            targetHwnd = p.MainWindowHandle;
                            break;
                        }
                    }
                }
                finally
                {
                    foreach (var p in procs) p.Dispose();
                }
                if (targetHwnd != IntPtr.Zero) break;
            }

            if (targetHwnd == IntPtr.Zero) return null;

            var root = AutomationElement.FromHandle(targetHwnd);
            if (root == null) return null;

            // Bounded TreeWalker scan (max 160 nodes / 120ms budget) instead of unbounded FindAll(Descendants)
            var map = new Dictionary<string, (int Count, string Raw)>(StringComparer.Ordinal);
            var walker = TreeWalker.ControlViewWalker;
            var sw = Stopwatch.StartNew();
            int visited = 0;
            var stack = new Stack<(AutomationElement El, int Depth)>();
            stack.Push((root, 0));

            while (stack.Count > 0 && visited < 160 && sw.ElapsedMilliseconds < 120 && map.Count < 24)
            {
                var (el, depth) = stack.Pop();
                visited++;
                try
                {
                    if (el.Current.ControlType == ControlType.ListItem)
                    {
                        string itemName = (el.Current.Name ?? "").Trim();
                        if (!string.IsNullOrWhiteSpace(itemName))
                        {
                            var m = UiaUnreadRowRegex.Match(itemName);
                            if (m.Success)
                            {
                                string candidate = m.Groups[1].Value.Trim();
                                if (candidate.Length is > 0 and <= 24 && !IsIgnoredWeChatRow(candidate))
                                {
                                    int count = 1;
                                    for (int g = 2; g <= 4; g++)
                                    {
                                        if (m.Groups[g].Success && int.TryParse(m.Groups[g].Value, out int parsed) && parsed > 0)
                                        {
                                            count = parsed;
                                            break;
                                        }
                                    }
                                    map[candidate] = (count, itemName);
                                }
                            }
                        }
                        continue;
                    }

                    if (depth >= 8) continue;
                    var child = walker.GetFirstChild(el);
                    int childCount = 0;
                    while (child != null && childCount < 40 && sw.ElapsedMilliseconds < 120)
                    {
                        stack.Push((child, depth + 1));
                        child = walker.GetNextSibling(child);
                        childCount++;
                    }
                }
                catch { }
            }
            return map;
        }
        catch
        {
            return null;
        }
    }

    private IslandMessageSource? ResolveChatProcessSource(uint pid)
    {
        var now = DateTime.UtcNow;
        if (_pidSourceCache.TryGetValue(pid, out var cached) && (now - cached.CachedAt).TotalSeconds < 15)
            return cached.Source;

        IslandMessageSource? result = null;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            string name = proc.ProcessName;
            if (name.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Weixin", StringComparison.OrdinalIgnoreCase))
            {
                result = IslandMessageSource.WeChat;
            }
            else if (name.Equals("QQ", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("TIM", StringComparison.OrdinalIgnoreCase))
            {
                result = IslandMessageSource.QQ;
            }
        }
        catch { }

        if (_pidSourceCache.Count > 256) _pidSourceCache.Clear();
        _pidSourceCache[pid] = (result, now);
        return result;
    }

    private void RecordOnly(IslandMessage msg)
    {
        lock (_historyLock)
        {
            _recentMessages.Insert(0, msg);
            if (_recentMessages.Count > 25) _recentMessages.RemoveAt(_recentMessages.Count - 1);
        }
    }

    private void RecordAndEmit(IslandMessage msg)
    {
        RecordOnly(msg);
        MessageArrived?.Invoke(msg);
    }

    public void Dispose()
    {
        _disposed = true;
        _pollTimer?.Dispose();
        _pollTimer = null;
        lock (_audioEnumLock)
        {
            try { _audioEnumerator?.Dispose(); } catch { }
            _audioEnumerator = null;
        }
        RemoveWinEventHooks();
        if (_shellHookHwnd != IntPtr.Zero)
        {
            try { DeregisterShellHookWindow(_shellHookHwnd); } catch { }
            _shellHookHwnd = IntPtr.Zero;
        }
        if (_listenerAttached)
        {
            try { UserNotificationListener.Current.NotificationChanged -= OnNotificationChanged; } catch { }
            _listenerAttached = false;
        }
    }
}
