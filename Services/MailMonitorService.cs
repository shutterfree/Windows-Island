using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Proxy;
using MailKit.Security;
using Microsoft.Win32;
using MimeKit;

namespace Island.Services;

public sealed record MailPreset(string Key, string Label, string Host, int Port, string Hint);

public sealed record MailMessageItem(
    string AccountId,
    string AccountEmail,
    string Provider,
    uint Uid,
    string SenderName,
    string SenderAddress,
    string Subject,
    string Preview,
    string? OtpCode,
    DateTime ReceivedAt);

public sealed record MailAccountStatus(string AccountId, string Email, string Provider, bool Connected, string StatusText);

/// <summary>
/// Production-grade IMAP4rev1 + IDLE real-time push service powered by official MailKit & MimeKit.
/// - Supports QQ Mail (imap.qq.com:993), Gmail (imap.gmail.com:993), 163 (with RFC 2971 ID), Outlook, and custom IMAP.
/// - Smart Windows system proxy auto-detection (HttpProxyClient / Socks5Client) with automatic direct/proxy fallback.
/// - O(1) recent-message fetch (instant even on 100,000+ email inboxes; never runs slow SEARCH ALL).
/// - 12-minute IDLE heartbeat keepalive + automatic exponential-backoff reconnect.
/// - Strips accidental spaces from Gmail 16-char App Passwords and shows clear Chinese diagnostics.
/// </summary>
public sealed class MailMonitorService : IDisposable
{
    public static readonly MailPreset[] Presets =
    {
        new("QQ", "QQ 邮箱", "imap.qq.com", 993, "QQ 邮箱网页版 → 设置 → 账号 → 开启 IMAP/SMTP 服务 → 生成 16 位授权码（非 QQ 登录密码）"),
        new("Gmail", "Gmail", "imap.gmail.com", 993, "Google 账号开启两步验证 → 搜索「应用专用密码」生成 16 位密码（带空格可直接粘贴，自动适配代理）"),
        new("163", "网易 163", "imap.163.com", 993, "163 邮箱设置 → POP3/SMTP/IMAP → 开启 IMAP 并获取客户端授权密码"),
        new("Aliyun", "阿里邮箱", "imap.aliyun.com", 993, "使用完整阿里邮箱地址与客户端密码连接（端口 993 SSL）")
    };

    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);

    private static readonly Regex OtpCueRegex = new(
        @"(验证码|校验码|动态码|安全码|登录码|确认码|激活码|一次性密码|一次性代码|单次使用代码|单次代码|安全代码|验证代码|登录代码|确认代码|动态代码|一次性验证码|访问代码|授权代码|短信码|口令|verification\s*code|security\s*code|login\s*code|sign[\s-]*in\s*code|single[\s-]*use\s*code|one[\s-]*time\s*(?:pass)?code|one[\s-]*time\s*password|passcode|access\s*code|\botp\b|\b2fa\b|auth(?:entication)?\s*code|confirm(?:ation)?\s*code|pin\s*code|\bcode\s*(?:is|:)\s*[\dA-Z])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ExplicitCodeAfterCueRegex = new(
        @"(?:验证码|校验码|动态码|安全码|登录码|确认码|激活码|一次性密码|一次性代码|单次使用代码|单次代码|安全代码|验证代码|登录代码|确认代码|动态代码|一次性验证码|访问代码|授权代码|single[\s-]*use\s*code|one[\s-]*time\s*(?:pass)?code|security\s*code|verification\s*code|login\s*code|sign[\s-]*in\s*code|access\s*code|code|otp|passcode|pin)\s*(?:为|是|如下|:|：|is|\s){0,6}[\s:：,.\[\(【「""'\*<>-]{0,18}(?:\bG-)?\b(\d{4,8}|\d{3}[\s-]\d{3}|[A-Z0-9]{6,8})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex StandaloneDigitCodeRegex = new(
        @"(?:(?<![A-Za-z0-9#/\.\-¥￥$])|\bG-)(\d{4,8}|\d{3}[\s-]\d{3})(?![A-Za-z0-9/\.\-%:：])",
        RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, MailAccountStatus> _statuses = new();
    private readonly List<MailMessageItem> _recentEmails = new();
    private readonly HashSet<string> _dismissedMailKeys = new();
    private readonly object _mailLock = new();
    private CancellationTokenSource? _runCts;
    private bool _disposed;

    public event Action<MailMessageItem>? EmailArrived;
    public event Action<MailMessageItem>? OtpArrived;
    public event Action<MailAccountStatus>? StatusChanged;

    private static readonly object DiagLock = new();
    private static readonly string DiagLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "IslandWidget", "mail_diag.log");

    private static void LogDiag(string message)
    {
        try
        {
            lock (DiagLock)
            {
                string? dir = Path.GetDirectoryName(DiagLogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(DiagLogPath) && new FileInfo(DiagLogPath).Length > 16384)
                {
                    var lines = File.ReadAllLines(DiagLogPath);
                    File.WriteAllLines(DiagLogPath, lines.Skip(Math.Max(0, lines.Length - 40)));
                }
                File.AppendAllText(DiagLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
        }
        catch { }
    }

    private void SetStatus(string accountId, string email, string provider, bool connected, string text)
    {
        var st = new MailAccountStatus(accountId, email, provider, connected, text);
        _statuses[accountId] = st;
        StatusChanged?.Invoke(st);
    }

    static MailMonitorService()
    {
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    public IReadOnlyList<MailMessageItem> GetRecentEmails(int max = 15)
    {
        lock (_mailLock)
            return _recentEmails.Take(max).ToList();
    }

    public void DismissEmail(string accountId, uint uid)
    {
        lock (_mailLock)
        {
            _dismissedMailKeys.Add($"{accountId}:{uid}");
            _recentEmails.RemoveAll(e => e.AccountId == accountId && e.Uid == uid);
        }
    }

    public void ClearRecentEmails()
    {
        lock (_mailLock)
        {
            foreach (var e in _recentEmails)
                _dismissedMailKeys.Add($"{e.AccountId}:{e.Uid}");
            _recentEmails.Clear();
        }
    }

    public IReadOnlyList<MailAccountStatus> GetStatuses() => _statuses.Values.ToList();

    public void Restart(IReadOnlyList<EmailAccountConfig> accounts)
    {
        Stop();
        if (_disposed) return;

        var active = accounts.Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.Email) && !string.IsNullOrWhiteSpace(a.ImapHost)).ToList();
        if (active.Count == 0) return;

        _runCts = new CancellationTokenSource();
        var token = _runCts.Token;

        foreach (var acc in active)
        {
            var captured = acc;
            SetStatus(captured.Id, captured.Email, captured.Provider, false, "正在连接…");
            _ = Task.Run(() => RunAccountLoopAsync(captured, token), token);
        }
    }

    public void Stop()
    {
        try { _runCts?.Cancel(); } catch { }
        try { _runCts?.Dispose(); } catch { }
        _runCts = null;
        _statuses.Clear();
    }

    public static Task<(bool Ok, string Message)> TestConnectionAsync(string host, int port, string email, string password, CancellationToken ct)
    {
        // Always run entirely on thread-pool to avoid any WPF SynchronizationContext blocking
        return Task.Run(async () =>
        {
            try
            {
                using var client = await ConnectAndAuthenticateAsync(host, port, email, password, ct).ConfigureAwait(false);
                var inbox = client.Inbox;
                await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
                int total = inbox.Count;
                string via = client.ProxyClient != null ? "（经本地代理）" : "（直连）";
                try { await client.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false); } catch { }
                return (true, $"连接成功{via}！收件箱共 {total} 封邮件，实时推送已就绪");
            }
            catch (AuthenticationException ex)
            {
                LogDiag($"[Test] AUTH FAIL {host}:{port} ({email}): {ex.GetType().Name}: {ex.Message}");
                string hint = host.Contains("qq.com", StringComparison.OrdinalIgnoreCase)
                    ? "请确认 QQ 邮箱已开启 IMAP 且填写的是 16 位授权码（非 QQ 密码）"
                    : host.Contains("gmail.com", StringComparison.OrdinalIgnoreCase)
                        ? "Gmail 需先开启两步验证并填写 16 位「应用专用密码」（非 Google 登录密码）"
                        : "账号或客户端授权码错误";
                return (false, $"认证失败：{hint} ({ex.Message})");
            }
            catch (Exception ex)
            {
                LogDiag($"[Test] FAIL {host}:{port} ({email}): {ex.GetType().Name}: {ex.Message} | Inner={ex.InnerException?.GetType().Name}: {ex.InnerException?.Message}");
                return (false, $"连接失败：{FriendlyError(ex, host)}");
            }
        }, ct);
    }

    private async Task RunAccountLoopAsync(EmailAccountConfig acc, CancellationToken ct)
    {
        string password = ConfigService.UnprotectSecret(acc.ProtectedPasswordBase64);
        if (string.IsNullOrWhiteSpace(password))
        {
            SetStatus(acc.Id, acc.Email, acc.Provider, false, "未填写授权码");
            return;
        }

        uint lastSeenUid = 0;
        int backoffSec = 5;

        while (!ct.IsCancellationRequested)
        {
            ImapClient? client = null;
            try
            {
                SetStatus(acc.Id, acc.Email, acc.Provider, false, $"正在连接 {acc.ImapHost}…");
                client = await ConnectAndAuthenticateAsync(acc.ImapHost, acc.ImapPort, acc.Email, password, ct).ConfigureAwait(false);
                var inbox = client.Inbox;
                await inbox.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
                backoffSec = 5;

                bool supportsIdle = client.Capabilities.Contains(ImapCapability.Idle);
                string modeLabel = supportsIdle ? "IDLE 实时监听" : "轮询监听";
                string via = client.ProxyClient != null ? " · 代理" : "";
                SetStatus(acc.Id, acc.Email, acc.Provider, true, $"已连接 · {modeLabel}{via}（{inbox.Count} 封）");

                // O(1) initial seed: fetch latest 6 messages directly by sequence index (fast even on 100k+ mailboxes!)
                if (lastSeenUid == 0 && inbox.Count > 0)
                {
                    int startIdx = Math.Max(0, inbox.Count - 6);
                    var summaries = await inbox.FetchAsync(startIdx, -1, MessageSummaryItems.UniqueId, ct);
                    var ordered = summaries.Where(s => s.UniqueId.IsValid).OrderBy(s => s.UniqueId.Id).ToList();
                    if (ordered.Count > 0)
                    {
                        lastSeenUid = ordered[^1].UniqueId.Id;
                        foreach (var s in ordered)
                        {
                            var parsed = await FetchAndParseMessageAsync(inbox, acc, s.UniqueId, ct);
                            if (parsed != null) AddEmailToHistory(parsed);
                        }
                    }
                }
                else if (lastSeenUid > 0)
                {
                    lastSeenUid = await FetchNewSinceUidAsync(inbox, acc, lastSeenUid, ct);
                }

                // Event-driven IDLE monitor loop with 12-minute keepalive renewal
                while (!ct.IsCancellationRequested && client.IsConnected)
                {
                    if (supportsIdle)
                    {
                        using var doneCts = new CancellationTokenSource(TimeSpan.FromMinutes(12));
                        bool countChanged = false;
                        void OnCountChanged(object? s, EventArgs e)
                        {
                            countChanged = true;
                            try { doneCts.Cancel(); } catch { }
                        }

                        inbox.CountChanged += OnCountChanged;
                        try
                        {
                            await client.IdleAsync(doneCts.Token, ct);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // Expected: either CountChanged woke us up, or 12-minute keepalive expired
                        }
                        finally
                        {
                            inbox.CountChanged -= OnCountChanged;
                        }

                        if (ct.IsCancellationRequested) break;
                        if (countChanged)
                        {
                            lastSeenUid = await FetchNewSinceUidAsync(inbox, acc, lastSeenUid, ct);
                        }
                        else
                        {
                            await client.NoOpAsync(ct);
                            lastSeenUid = await FetchNewSinceUidAsync(inbox, acc, lastSeenUid, ct);
                        }
                    }
                    else
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15), ct);
                        await client.NoOpAsync(ct);
                        lastSeenUid = await FetchNewSinceUidAsync(inbox, acc, lastSeenUid, ct);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (AuthenticationException ex)
            {
                LogDiag($"[Loop] AUTH FAIL {acc.ImapHost}:{acc.ImapPort} ({acc.Email}): {ex.GetType().Name}: {ex.Message}");
                string friendly = FormatAuthError(acc.ImapHost, ex.Message);
                SetStatus(acc.Id, acc.Email, acc.Provider, false, friendly);
                // Do not hammer server on auth failure (QQ Mail rate-limits rapid failed logins); wait 5 min before retry
                try { await Task.Delay(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false); } catch { break; }
            }
            catch (Exception ex)
            {
                LogDiag($"[Loop] FAIL {acc.ImapHost}:{acc.ImapPort} ({acc.Email}): {ex.GetType().Name}: {ex.Message} | Inner={ex.InnerException?.GetType().Name}: {ex.InnerException?.Message}");
                SetStatus(acc.Id, acc.Email, acc.Provider, false, $"连接失败：{FriendlyError(ex, acc.ImapHost)}");
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSec), ct).ConfigureAwait(false); } catch { break; }
                backoffSec = Math.Min(backoffSec * 2, 45);
            }
            finally
            {
                if (client != null)
                {
                    try { if (client.IsConnected) await client.DisconnectAsync(true, CancellationToken.None); } catch { }
                    client.Dispose();
                }
            }
        }
    }

    private static async Task<ImapClient> ConnectAndAuthenticateAsync(string host, int port, string email, string rawPassword, CancellationToken ct)
    {
        string cleanEmail = email.Trim();
        // Strip accidental spaces from 16-char authorization codes / app passwords (QQ & Gmail)
        string cleanPass = (host.Contains("gmail.com", StringComparison.OrdinalIgnoreCase) ||
                            host.Contains("qq.com", StringComparison.OrdinalIgnoreCase))
            ? Regex.Replace(rawPassword, @"\s+", "")
            : rawPassword.Trim();

        bool isDomestic = IsDomesticImapHost(host);
        var (proxyEnabled, proxyClient) = await TryBuildSystemProxyClientAsync(ct).ConfigureAwait(false);

        // Build ordered connection attempts:
        // - Domestic (QQ / 163 / Aliyun): direct first, proxy fallback if available
        // - Overseas (Gmail / Outlook): if system proxy is enabled, try proxy first then direct; otherwise direct first then proxy fallback
        var attempts = new List<IProxyClient?>();
        if (isDomestic)
        {
            attempts.Add(null);
            if (proxyClient != null) attempts.Add(proxyClient);
        }
        else if (proxyEnabled && proxyClient != null)
        {
            attempts.Add(proxyClient);
            attempts.Add(null);
        }
        else
        {
            attempts.Add(null);
            if (proxyClient != null) attempts.Add(proxyClient);
        }

        Exception? lastEx = null;
        foreach (var proxy in attempts)
        {
            var client = new ImapClient
            {
                Timeout = 15000,
                CheckCertificateRevocation = false, // Prevents 15s OCSP/CRL stalls on Windows behind proxies/firewalls
                ProxyClient = proxy
            };
            try
            {
                var sslOpt = port == 993 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.Auto;
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connCts.CancelAfter(TimeSpan.FromSeconds(15));

                await client.ConnectAsync(host, port, sslOpt, connCts.Token).ConfigureAwait(false);
                // IMPORTANT: QQ Mail immediately drops the TCP socket after 1 failed SASL attempt.
                // If multiple SASL mechanisms (PLAIN + LOGIN) remain enabled, MailKit silently catches the first
                // AuthenticationException, tries the 2nd mechanism on the closed socket, and throws
                // "The IMAP server has unexpectedly disconnected." masking the true server error!
                // Using single-shot RFC 3501 LOGIN (or single PLAIN if LOGINDISABLED) avoids double-attempt drops.
                if (!client.Capabilities.Contains(ImapCapability.LoginDisabled))
                {
                    client.AuthenticationMechanisms.Clear();
                }
                else
                {
                    client.AuthenticationMechanisms.Remove("XOAUTH2");
                    if (client.AuthenticationMechanisms.Contains("PLAIN"))
                    {
                        client.AuthenticationMechanisms.Clear();
                        client.AuthenticationMechanisms.Add("PLAIN");
                    }
                }
                await client.AuthenticateAsync(cleanEmail, cleanPass, connCts.Token).ConfigureAwait(false);

                // NetEase 163/126 requires RFC 2971 IMAP ID before opening INBOX
                if (client.Capabilities.Contains(ImapCapability.Id) &&
                    (host.Contains("163.com", StringComparison.OrdinalIgnoreCase) || host.Contains("126.com", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        await client.IdentifyAsync(new ImapImplementation
                        {
                            Name = "WindowsIsland",
                            Version = "4.2.0",
                            Vendor = "WindowsIsland"
                        }, connCts.Token).ConfigureAwait(false);
                    }
                    catch { }
                }
                LogDiag($"[OK] Connected {host}:{port} ({cleanEmail}) via={(proxy != null ? proxy.GetType().Name : "Direct")} caps={client.Capabilities}");
                return client;
            }
            catch (AuthenticationException)
            {
                client.Dispose();
                throw; // Wrong password/auth-code won't be fixed by retrying proxy
            }
            catch (Exception ex)
            {
                LogDiag($"[Attempt] {host}:{port} via={(proxy != null ? proxy.GetType().Name : "Direct")} -> {ex.GetType().Name}: {ex.Message} | Inner={ex.InnerException?.GetType().Name}: {ex.InnerException?.Message}");
                lastEx = ex;
                client.Dispose();
            }
        }

        throw lastEx ?? new IOException($"无法连接到 {host}:{port}");
    }

    private static bool IsDomesticImapHost(string host)
    {
        return host.Contains("qq.com", StringComparison.OrdinalIgnoreCase) ||
               host.Contains("163.com", StringComparison.OrdinalIgnoreCase) ||
               host.Contains("126.com", StringComparison.OrdinalIgnoreCase) ||
               host.Contains("yeah.net", StringComparison.OrdinalIgnoreCase) ||
               host.Contains("aliyun.com", StringComparison.OrdinalIgnoreCase) ||
               host.Contains("sina.com", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(bool Enabled, IProxyClient? Client)> TryBuildSystemProxyClientAsync(CancellationToken ct)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false);
            if (key == null) return (false, null);
            bool enabled = Convert.ToInt32(key.GetValue("ProxyEnable") ?? 0) != 0;
            string raw = (key.GetValue("ProxyServer") as string ?? "").Trim();
            if (string.IsNullOrEmpty(raw)) return (enabled, null);

            // Handle formats like "127.0.0.1:17890", "http=127.0.0.1:7890;https=127.0.0.1:7890", "socks=127.0.0.1:10808"
            string? socksEntry = null;
            string? httpEntry = null;
            foreach (string part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string p = part.Trim();
                if (p.StartsWith("socks=", StringComparison.OrdinalIgnoreCase))
                    socksEntry = p[6..].Trim();
                else if (p.StartsWith("https=", StringComparison.OrdinalIgnoreCase))
                    httpEntry ??= p[6..].Trim();
                else if (p.StartsWith("http=", StringComparison.OrdinalIgnoreCase))
                    httpEntry ??= p[5..].Trim();
                else if (!p.Contains('='))
                    httpEntry ??= p;
            }

            if (TryParseHostPort(socksEntry, out string sh, out int sp) && await IsLocalPortOpenAsync(sh, sp, ct).ConfigureAwait(false))
                return (enabled, new Socks5Client(sh, sp));
            if (TryParseHostPort(httpEntry, out string hh, out int hp) && await IsLocalPortOpenAsync(hh, hp, ct).ConfigureAwait(false))
                return (enabled, new HttpProxyClient(hh, hp));
        }
        catch { }
        return (false, null);
    }

    private static async Task<bool> IsLocalPortOpenAsync(string host, int port, CancellationToken ct)
    {
        if (!host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        try
        {
            using var tcp = new TcpClient();
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(250);
            await tcp.ConnectAsync(host, port, probeCts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch { return false; }
    }

    private static bool TryParseHostPort(string? spec, out string host, out int port)
    {
        host = "";
        port = 0;
        if (string.IsNullOrWhiteSpace(spec)) return false;
        string clean = spec.Replace("http://", "", StringComparison.OrdinalIgnoreCase)
                           .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
                           .Replace("socks5://", "", StringComparison.OrdinalIgnoreCase)
                           .TrimEnd('/');
        int colon = clean.LastIndexOf(':');
        if (colon <= 0 || colon >= clean.Length - 1) return false;
        host = clean[..colon].Trim();
        return int.TryParse(clean[(colon + 1)..], out port) && port is > 0 and <= 65535;
    }

    private async Task<uint> FetchNewSinceUidAsync(IMailFolder inbox, EmailAccountConfig acc, uint lastSeenUid, CancellationToken ct)
    {
        IList<IMessageSummary> summaries;
        if (lastSeenUid > 0)
        {
            var range = new UniqueIdRange(new UniqueId(lastSeenUid + 1), UniqueId.MaxValue);
            summaries = await inbox.FetchAsync(range, MessageSummaryItems.UniqueId, ct);
        }
        else if (inbox.Count > 0)
        {
            summaries = await inbox.FetchAsync(inbox.Count - 1, -1, MessageSummaryItems.UniqueId, ct);
        }
        else
        {
            return lastSeenUid;
        }

        foreach (var s in summaries.Where(x => x.UniqueId.IsValid && x.UniqueId.Id > lastSeenUid).OrderBy(x => x.UniqueId.Id))
        {
            lastSeenUid = s.UniqueId.Id;
            var item = await FetchAndParseMessageAsync(inbox, acc, s.UniqueId, ct);
            if (item == null) continue;

            AddEmailToHistory(item);
            if (!string.IsNullOrEmpty(item.OtpCode))
                OtpArrived?.Invoke(item);
            else
                EmailArrived?.Invoke(item);
        }
        return lastSeenUid;
    }

    private static async Task<MailMessageItem?> FetchAndParseMessageAsync(IMailFolder inbox, EmailAccountConfig acc, UniqueId uid, CancellationToken ct)
    {
        try
        {
            var msg = await inbox.GetMessageAsync(uid, ct);
            string subject = string.IsNullOrWhiteSpace(msg.Subject) ? "(无主题)" : msg.Subject.Trim();
            var firstFrom = msg.From.Mailboxes.FirstOrDefault();
            string senderName = !string.IsNullOrWhiteSpace(firstFrom?.Name) ? firstFrom.Name.Trim() : (firstFrom?.Address ?? "未知发件人");
            string senderAddr = firstFrom?.Address ?? "";

            string bodyText = !string.IsNullOrWhiteSpace(msg.TextBody)
                ? msg.TextBody
                : (!string.IsNullOrWhiteSpace(msg.HtmlBody) ? StripHtml(msg.HtmlBody) : "");

            string? otp = ExtractOtpCode(subject, bodyText);
            string preview = MultiSpaceRegex.Replace(bodyText, " ").Trim();
            if (preview.Length > 110) preview = preview[..110] + "…";
            if (string.IsNullOrWhiteSpace(preview)) preview = subject;

            DateTime received = msg.Date != DateTimeOffset.MinValue ? msg.Date.LocalDateTime : DateTime.Now;
            return new MailMessageItem(acc.Id, acc.Email, acc.Provider, uid.Id, senderName, senderAddr, subject, preview, otp, received);
        }
        catch
        {
            return null;
        }
    }

    private void AddEmailToHistory(MailMessageItem item)
    {
        lock (_mailLock)
        {
            if (_dismissedMailKeys.Contains($"{item.AccountId}:{item.Uid}")) return;
            if (_recentEmails.Any(e => e.AccountId == item.AccountId && e.Uid == item.Uid)) return;
            _recentEmails.Insert(0, item);
            if (_recentEmails.Count > 24)
                _recentEmails.RemoveRange(24, _recentEmails.Count - 24);
        }
    }

    public static string? ExtractOtpCode(string subject, string body)
    {
        string combined = $"{subject}\n{body}";
        if (!OtpCueRegex.IsMatch(combined)) return null;

        // Pass 1: Explicit code immediately (or across a newline) following a verification keyword
        foreach (Match m in ExplicitCodeAfterCueRegex.Matches(combined))
        {
            string candidate = NormalizeCode(m.Groups[1].Value);
            if (IsPlausibleOtp(candidate)) return candidate;
        }

        // Pass 2: Standalone 4-8 digit code in subject first, then body
        foreach (string zone in new[] { subject, body })
        {
            foreach (Match m in StandaloneDigitCodeRegex.Matches(zone))
            {
                string candidate = NormalizeCode(m.Groups[1].Value);
                if (IsPlausibleOtp(candidate)) return candidate;
            }
        }
        return null;
    }

    private static string NormalizeCode(string raw) => raw.Replace(" ", "").Replace("-", "").Trim();

    private static bool IsPlausibleOtp(string code)
    {
        if (code.Length is < 4 or > 8) return false;
        if (!code.Any(char.IsDigit)) return false;
        // Reject common English words that sneak into alphanumeric groups or hex-like lowercase
        if (code.Any(char.IsLetter))
        {
            int digits = code.Count(char.IsDigit);
            if (digits < 2) return false; // Real alphanumeric OTPs almost always contain >= 2 digits
            if (code.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (code.Length == 4 && int.TryParse(code, out int yr) && yr is >= 2020 and <= 2035) return false;
        if (code.Distinct().Count() == 1 && code[0] == '0') return false;
        return true;
    }

    private static string StripHtml(string html)
    {
        string noStyle = Regex.Replace(html, @"<(style|script)[^>]*>[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
        string plain = HtmlTagRegex.Replace(noStyle, " ");
        return WebUtility.HtmlDecode(plain);
    }

    private static string FormatAuthError(string host, string serverMsg)
    {
        if (host.Contains("qq.com", StringComparison.OrdinalIgnoreCase))
            return $"QQ 认证失败：请确认已开启 IMAP 服务、填写的是 16 位授权码（非 QQ 登录密码），且未触发登录频率限制（{serverMsg}）";
        if (host.Contains("gmail.com", StringComparison.OrdinalIgnoreCase))
            return $"Gmail 认证失败：请确认已开启两步验证并填写 16 位「应用专用密码」（{serverMsg}）";
        return $"认证失败：账号或授权码错误（{serverMsg}）";
    }

    private static string FriendlyError(Exception ex, string host)
    {
        if (ex is OperationCanceledException or TimeoutException)
            return $"连接 {host} 超时（如为 Gmail 请确认代理已开启）";
        if (ex is SocketException se)
            return $"网络无法访问 {host} ({se.SocketErrorCode})";
        return ex.Message;
    }

    public static string GetWebmailUrl(string provider) => provider switch
    {
        "QQ" => "https://mail.qq.com",
        "Gmail" => "https://mail.google.com",
        "163" => "https://mail.163.com",
        "Aliyun" => "https://mail.aliyun.com",
        "Outlook" => "https://outlook.live.com",
        _ => "https://mail.qq.com"
    };

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
