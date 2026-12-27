using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Island;
using Island.Rendering;
using Island.Services;
using Island.Services.OpenSky;

int passed = 0;
int failed = 0;

async Task RunTestAsync(string name, Func<Task> body)
{
    try
    {
        await body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task<(int StatusCode, string RawResponse)> SendRawHttpAsync(int port, string rawRequest)
{
    using var tcp = new TcpClient();
    await tcp.ConnectAsync("127.0.0.1", port);
    using var stream = tcp.GetStream();
    byte[] reqBytes = Encoding.UTF8.GetBytes(rawRequest);
    await stream.WriteAsync(reqBytes);
    await stream.FlushAsync();

    using var ms = new MemoryStream();
    byte[] buf = new byte[4096];
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (true)
    {
        int n = await stream.ReadAsync(buf, cts.Token);
        if (n <= 0) break;
        ms.Write(buf, 0, n);
    }

    string resp = Encoding.UTF8.GetString(ms.ToArray());
    var firstLine = resp.Split("\r\n", 2)[0];
    var parts = firstLine.Split(' ');
    int code = parts.Length >= 2 && int.TryParse(parts[1], out int parsed) ? parsed : -1;
    return (code, resp);
}

Console.WriteLine("=== Windows-Island v5.0 Automated Test Suite ===");

// ==================== Suite 1: Hardened Local MCP HTTP Server ====================
const string testToken = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
using (var server = new IslandMcpServerService(
    toolHandler: (tool, _) => Task.FromResult(($"ok:{tool}", false)),
    approvalHandler: (_, _) => Task.FromResult(("allow", "test_allowed")),
    port: 0,
    authTokenProvider: () => testToken,
    requireAuthTokenProvider: () => true))
{
    Assert(server.Start(), "Server failed to start on ephemeral loopback port");
    int port = server.BoundPort;
    Assert(port > 0, "BoundPort should be assigned");

    await RunTestAsync("MCP.Health_AllowsNoTokenAndMinimalPayload", async () =>
    {
        var (code, raw) = await SendRawHttpAsync(port,
            $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");
        Assert(code == 200, $"Expected 200, got {code}");
        Assert(raw.Contains("\"authRequired\":true"), $"Expected authRequired:true, got: {raw}");
    });

    await RunTestAsync("MCP.RejectsInvalidHostHeader_DnsRebinding", async () =>
    {
        var (code, _) = await SendRawHttpAsync(port,
            "POST /mcp HTTP/1.1\r\nHost: evil.example.com\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{}");
        Assert(code == 403, $"Expected 403 for invalid Host, got {code}");
    });

    await RunTestAsync("MCP.RejectsBrowserOriginHeader_Csrf", async () =>
    {
        var (code, _) = await SendRawHttpAsync(port,
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: https://malicious.site\r\nAuthorization: Bearer {testToken}\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{{}}");
        Assert(code == 403, $"Expected 403 for Origin header, got {code}");
    });

    await RunTestAsync("MCP.RejectsMissingAndInvalidBearerToken", async () =>
    {
        var (code1, raw1) = await SendRawHttpAsync(port,
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{{}}");
        Assert(code1 == 401 && raw1.Contains("WWW-Authenticate: Bearer"), $"Expected 401 with WWW-Authenticate, got {code1}");

        var (code2, _) = await SendRawHttpAsync(port,
            $"POST /api/approval HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer wrong_token\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{{}}");
        Assert(code2 == 401, $"Expected 401 for wrong token on /api/approval, got {code2}");
    });

    await RunTestAsync("MCP.RejectsNonJsonContentType", async () =>
    {
        var (code, _) = await SendRawHttpAsync(port,
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {testToken}\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\n{{}}");
        Assert(code == 415, $"Expected 415 for text/plain, got {code}");
    });

    await RunTestAsync("MCP.RejectsOversizedPayloadAndMalformedHeaders", async () =>
    {
        var (code413, _) = await SendRawHttpAsync(port,
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {testToken}\r\nContent-Type: application/json\r\nContent-Length: 999999\r\n\r\n");
        Assert(code413 == 413, $"Expected 413 for >512KB Content-Length, got {code413}");

        var (code400Dup, _) = await SendRawHttpAsync(port,
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Length: 2\r\nContent-Length: 5\r\n\r\n{{}}");
        Assert(code400Dup == 400, $"Expected 400 for conflicting Content-Length, got {code400Dup}");

        var (code400TeCl, _) = await SendRawHttpAsync(port,
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nTransfer-Encoding: chunked\r\nContent-Length: 2\r\n\r\n0\r\n\r\n");
        Assert(code400TeCl == 400, $"Expected 400 for TE+CL smuggling, got {code400TeCl}");
    });

    await RunTestAsync("MCP.AcceptsValidJsonRpcAndChunkedRequest", async () =>
    {
        string body = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"island_get_status","arguments":{}}}""";
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        var (code, raw) = await SendRawHttpAsync(port,
            $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {testToken}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\n\r\n{body}");
        Assert(code == 200 && raw.Contains("ok:island_get_status"), $"Expected 200 with tool output, got {code}: {raw}");

        string chunkedReq =
            $"POST /api/approval HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {testToken}\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\n\r\n" +
            $"2\r\n{{}}\r\n0\r\n\r\n";
        var (cCode, cRaw) = await SendRawHttpAsync(port, chunkedReq);
        Assert(cCode == 200 && cRaw.Contains("\"decision\":\"allow\""), $"Expected chunked 200 allow, got {cCode}: {cRaw}");
    });
}

// ==================== Suite 2: ConfigService DPAPI & Migration ====================
await RunTestAsync("Config.DpapiRoundTripAndLegacyMigration", () =>
{
    string tmpDir = Path.Combine(Path.GetTempPath(), "island_test_cfg_" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        Directory.CreateDirectory(tmpDir);
        string plainSecret = "sk-test-super-secret-key-987654321";
        string enc = ConfigService.ProtectSecret(plainSecret);
        Assert(!string.IsNullOrEmpty(enc) && !enc.Contains("sk-test"), "Encrypted blob must not contain plaintext");
        Assert(ConfigService.UnprotectSecret(enc) == plainSecret, "DPAPI round-trip mismatch");

        // Write a legacy v4.3 config with plaintext AiApiKey and StyleVersion=2
        string cfgPath = Path.Combine(tmpDir, "config.json");
        File.WriteAllText(cfgPath, """
{
  "StyleVersion": 2,
  "AiApiKey": "sk-legacy-plaintext-12345",
  "EnableMcpServer": true
}
""");

        var svc = new ConfigService(tmpDir);
        Assert(svc.Current.StyleVersion == 3, "StyleVersion should upgrade to 3");
        Assert(svc.Current.GetAiApiKey() == "sk-legacy-plaintext-12345", "Migrated AI key must still decrypt cleanly");
        Assert(svc.Current.RequireMcpAuthToken == false, "Upgraded legacy config should preserve compatibility");
        string onDisk = File.ReadAllText(cfgPath);
        Assert(!onDisk.Contains("sk-legacy-plaintext-12345"), "Plaintext AI key must be scrubbed from disk after migration");

        string tok1 = svc.GetOrCreateMcpAuthToken();
        Assert(tok1.Length == 64 && File.Exists(svc.McpTokenFilePath), "Persisted 64-hex token file must exist");
        string tok2 = svc.RotateMcpAuthToken();
        Assert(tok2.Length == 64 && tok2 != tok1, "Rotated token must differ");
        Assert(File.ReadAllText(svc.McpTokenFilePath).Trim() == tok2, "Token file must match rotated token");
    }
    finally
    {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
    return Task.CompletedTask;
});

await RunTestAsync("Config.FreshInstallSecureDefaults", () =>
{
    string tmpDir = Path.Combine(Path.GetTempPath(), "island_test_fresh_" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        var svc = new ConfigService(tmpDir);
        Assert(svc.Current.EnableMcpServer == false, "Fresh install must default EnableMcpServer=false");
        Assert(svc.Current.RequireMcpAuthToken == true, "Fresh install must default RequireMcpAuthToken=true");
        Assert(svc.Current.MailAutoCopyOtp == false, "Fresh install must default MailAutoCopyOtp=false");
        Assert(svc.Current.MaskGenericSystemNotifications == true, "Fresh install must default MaskGenericSystemNotifications=true");
    }
    finally
    {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
    return Task.CompletedTask;
});

// ==================== Suite 3: ApprovalQueueService FIFO & Cancel ====================
await RunTestAsync("ApprovalQueue.FifoOrderingAndCancellation", async () =>
{
    using var queue = new ApprovalQueueService();
    var seenActive = new List<string>();
    queue.ActiveChanged += (item, _) => { if (item != null) seenActive.Add(item.Title); };

    using var cts2 = new CancellationTokenSource();
    var t1 = queue.EnqueueAsync("Task 1", "cmd 1", "AppA", 30, CancellationToken.None);
    var t2 = queue.EnqueueAsync("Task 2", "cmd 2", "AppB", 30, cts2.Token);
    var t3 = queue.EnqueueAsync("Task 3", "cmd 3", "AppC", 30, CancellationToken.None);

    Assert(queue.PendingCount == 3, $"Expected 3 pending, got {queue.PendingCount}");
    Assert(queue.CurrentActive?.Title == "Task 1", "Task 1 should be active first");

    // Cancel queued Task 2 before it becomes active
    cts2.Cancel();
    var r2 = await t2;
    Assert(r2.Decision == "fallback" && r2.Reason == "cancelled", $"Expected cancelled fallback for Task 2, got {r2}");
    Assert(queue.PendingCount == 2, $"Expected 2 remaining, got {queue.PendingCount}");

    // Resolve Task 1 -> promotes Task 3
    Assert(queue.ResolveCurrent("allow", "user_allowed"), "Should resolve Task 1");
    var r1 = await t1;
    Assert(r1.Decision == "allow", "Task 1 should be allowed");
    Assert(queue.CurrentActive?.Title == "Task 3", "Task 3 should now be active");

    // Resolve Task 3 -> queue empty
    Assert(queue.ResolveCurrent("deny", "user_denied"), "Should resolve Task 3");
    var r3 = await t3;
    Assert(r3.Decision == "deny", "Task 3 should be denied");
    Assert(queue.PendingCount == 0 && queue.CurrentActive == null, "Queue should be empty");
});

// ==================== Suite 4: ToolRiskEvaluator & Safe Tool Naming ====================
await RunTestAsync("ToolRisk.ClassifiesHighRiskAndSafeNames", () =>
{
    Assert(ToolRiskEvaluator.Evaluate("mcp__fs_12345678__write_file", """{"path":"a.txt"}""", ToolRiskLevel.Interactive) == ToolRiskLevel.HighRisk, "write_file must be HighRisk");
    Assert(ToolRiskEvaluator.Evaluate("mcp__win_12345678__click", """{"x":10}""", ToolRiskLevel.Interactive) == ToolRiskLevel.HighRisk, "click must be HighRisk");
    Assert(ToolRiskEvaluator.Evaluate("mcp__sh_12345678__custom_tool", """{"cmd":"rm -rf /tmp/x"}""", ToolRiskLevel.Interactive) == ToolRiskLevel.HighRisk, "dangerous args must escalate to HighRisk");
    Assert(ToolRiskEvaluator.Evaluate("mcp__fs_12345678__read_file", """{"path":"README.md"}""", ToolRiskLevel.Interactive) == ToolRiskLevel.Interactive, "read_file should stay Interactive");

    string preview = ToolRiskEvaluator.FormatArgumentsPreview("""{"path":"C:\\test.txt","content":"hello"}""");
    Assert(preview.Contains("\"path\"") && preview.Contains("hello"), "Arguments preview should include JSON contents");

    // CJK collision test + 60-char max length test
    string n1 = McpClientService.BuildSafeToolName("本地服务", "读取文件");
    string n2 = McpClientService.BuildSafeToolName("本地服务", "写入文件");
    Assert(n1 != n2, $"CJK tools must not collide: {n1} vs {n2}");
    Assert(Regex.IsMatch(n1, @"^[a-zA-Z0-9_-]{1,60}$"), $"Tool name must be <=60 ASCII chars: {n1}");

    string longName = McpClientService.BuildSafeToolName("very_long_server_name_exceeding_limits", "extremely_long_tool_name_that_would_normally_break_openai_64_char_limit_immediately");
    Assert(longName.Length <= 60, $"Long tool name exceeded 60 chars ({longName.Length}): {longName}");
    return Task.CompletedTask;
});

// ==================== Suite 5: MailMonitorService OTP Precision ====================
await RunTestAsync("MailOtp.ExtractsTrueOtpsAndRejectsPromoAndDates", () =>
{
    // True positives
    Assert(MailMonitorService.ExtractOtpCode("【GitHub】登录验证码", "您的验证码为 482910，10分钟内有效。") == "482910", "Chinese OTP failed");
    Assert(MailMonitorService.ExtractOtpCode("Microsoft account security code", "Your single-use code is: 739104") == "739104", "Microsoft single-use code failed");
    Assert(MailMonitorService.ExtractOtpCode("Google Verification", "Your Google verification code is G-654321") == "654321", "Google G-code failed");
    Assert(MailMonitorService.ExtractOtpCode("Sign-in code", "Use 512 839 to finish signing in.") == "512839", "Spaced 6-digit OTP failed");

    // True negatives (must NOT false-positive)
    Assert(MailMonitorService.ExtractOtpCode("Big Sale!", "Use promo code SAVE20 to get 20% off today!") == null, "Promo code SAVE20 false-positived");
    Assert(MailMonitorService.ExtractOtpCode("双十二专属福利", "您的优惠码为 VIP888，满200减50") == null, "Chinese coupon VIP888 false-positived");
    Assert(MailMonitorService.ExtractOtpCode("发货通知", "您的订单号 20261223 已发出，请注意查收") == null, "Date/order number 20261223 false-positived");
    Assert(MailMonitorService.ExtractOtpCode("验证码安全提示", "20261223 系统维护公告，无验证码发送") == null, "8-digit calendar date 20261223 false-positived");
    return Task.CompletedTask;
});

// ==================== Suite 6: NetEaseLogReader Multi-byte UTF-8 Chunk Boundary ====================
await RunTestAsync("NetEaseLog.PreservesMultiByteUtf8AcrossChunkSplits", () =>
{
    string line1 = "[1234:1:1223/145500:999:INFO] {\"songId\":123456,\"title\":\"青花瓷·周杰伦\",\"songDuration\":239000}\n";
    string line2 = "[1234:1:1223/145505:1005:INFO] \"native_state\",1,\n";
    byte[] allBytes = Encoding.UTF8.GetBytes(line1 + line2);

    // Split right in the middle of the 3-byte UTF-8 Chinese character '青'
    int splitIdx = Encoding.UTF8.GetBytes("[1234:1:1223/145500:999:INFO] {\"songId\":123456,\"title\":\"").Length + 1;
    var pending = new List<byte>();
    var firstBatch = NetEaseLogReader.ExtractCompleteUtf8Lines(pending, allBytes[..splitIdx], splitIdx);
    Assert(firstBatch.Count == 0 && pending.Count == splitIdx, "Incomplete line should stay in pending byte buffer");

    byte[] tail = allBytes[splitIdx..];
    var secondBatch = NetEaseLogReader.ExtractCompleteUtf8Lines(pending, tail, tail.Length);
    Assert(secondBatch.Count == 2, $"Expected 2 complete lines, got {secondBatch.Count}");
    Assert(secondBatch[0].Contains("青花瓷·周杰伦") && !secondBatch[0].Contains('\uFFFD'), $"Corrupted UTF-8 line: {secondBatch[0]}");
    Assert(secondBatch[1].Contains("\"native_state\",1,"), "Second line mismatch");
    return Task.CompletedTask;
});

// ==================== Suite 7: McpClientService DPAPI Secret Protection ====================
await RunTestAsync("McpClient.EncryptsSensitiveHeadersAndEnvOnDisk", () =>
{
    string tmpPath = Path.Combine(Path.GetTempPath(), $"island_mcp_test_{Guid.NewGuid():N}.json");
    try
    {
        using (var svc = new McpClientService(tmpPath))
        {
            svc.AddOrUpdateServer("demo", new McpServerEntry
            {
                Enabled = true,
                Url = "http://127.0.0.1:9999/mcp",
                Headers = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer secret-header-xyz",
                    ["X-Client"] = "plain-visible"
                },
                Env = new Dictionary<string, string>
                {
                    ["API_TOKEN"] = "tok-secret-999",
                    ["MODE"] = "production"
                }
            });
        }

        string diskJson = File.ReadAllText(tmpPath);
        Assert(!diskJson.Contains("secret-header-xyz"), "Authorization header must be encrypted on disk");
        Assert(!diskJson.Contains("tok-secret-999"), "API_TOKEN env must be encrypted on disk");
        Assert(diskJson.Contains("dpapi:"), "Disk JSON must contain dpapi: encrypted entries");
        Assert(diskJson.Contains("plain-visible"), "Non-sensitive headers should remain readable");

        using (var reloaded = new McpClientService(tmpPath))
        {
            var entry = reloaded.GetConfiguredServers()["demo"];
            Assert(entry.Headers?["Authorization"] == "Bearer secret-header-xyz", "Reloaded Authorization header mismatch");
            Assert(entry.Env?["API_TOKEN"] == "tok-secret-999", "Reloaded API_TOKEN env mismatch");
        }
    }
    finally
    {
        try { File.Delete(tmpPath); } catch { }
    }
    return Task.CompletedTask;
});

// ==================== Suite 6: v5.0 Rendering Performance, Copy & Motion Guards ====================
await RunTestAsync("Perf.NoIdleForeverNoOpacityMaskNoYieldAndZeroJiTing", () =>
{
    string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    string xamlPath = Path.Combine(repoRoot, "MainWindow.xaml");
    string mainCsPath = Path.Combine(repoRoot, "MainWindow.xaml.cs");
    string csprojPath = Path.Combine(repoRoot, "Island.csproj");
    string sysMonPath = Path.Combine(repoRoot, "Services", "SystemMonitorService.cs");
    string backdropPath = Path.Combine(repoRoot, "Rendering", "BackdropCaptureService.cs");
    string panelsDir = Path.Combine(repoRoot, "Panels");
    string readmePath = Path.Combine(repoRoot, "README.md");

    Assert(File.Exists(xamlPath) && Directory.Exists(panelsDir), "MainWindow / Panels files missing");
    var panelFiles = Directory.EnumerateFiles(panelsDir, "*.cs").ToList();
    Assert(panelFiles.Count >= 4, "Panels should be cleanly split into modular files");

    string xaml = File.ReadAllText(xamlPath);
    string panels = string.Join("\n", panelFiles.Select(File.ReadAllText));
    string mainCs = File.ReadAllText(mainCsPath);
    string csproj = File.ReadAllText(csprojPath);
    string sysMon = File.ReadAllText(sysMonPath);
    string backdrop = File.ReadAllText(backdropPath);
    string readme = File.ReadAllText(readmePath);

    Assert(!xaml.Contains("RepeatBehavior=\"Forever\"", StringComparison.OrdinalIgnoreCase),
        "MainWindow.xaml must not contain idle RepeatBehavior=\"Forever\" storyboards");
    Assert(xaml.Contains("PanelNavIndicator", StringComparison.Ordinal),
        "Sliding PanelNavIndicator missing in MainWindow.xaml");
    Assert(xaml.Contains("L2ComputerUseBtn", StringComparison.Ordinal),
        "Dedicated L2 Computer Use toggle missing in MainWindow.xaml");
    Assert(!xaml.Contains("ScrollViewer.OpacityMask", StringComparison.Ordinal),
        "PanelScroll must NOT use OpacityMask inside AllowsTransparency layered window (causes severe lag)");
    Assert(!panels.Contains("OpacityMask =", StringComparison.Ordinal),
        "Panels must NOT set OpacityMask on ScrollViewers");
    Assert(!panels.Contains("Dispatcher.Yield", StringComparison.Ordinal),
        "OpenPanel must NOT call Dispatcher.Yield(Loaded) which starves panel rendering");
    Assert(!panels.Contains("Dispatcher.Invoke(", StringComparison.Ordinal),
        "Panels must NOT make blocking Dispatcher.Invoke calls");
    Assert(!csproj.Contains("UseWindowsForms", StringComparison.OrdinalIgnoreCase),
        "Island.csproj must stay WinForms-free for slim binary size");
    Assert(!csproj.Contains("System.Management", StringComparison.OrdinalIgnoreCase),
        "Island.csproj must not depend on System.Management WMI");
    Assert(!sysMon.Contains("_audioLock", StringComparison.Ordinal),
        "SystemMonitorService must use lock-free MTA actor instead of _audioLock");
    Assert(!backdrop.Contains("DwmFlush(", StringComparison.Ordinal),
        "BackdropCaptureService must not call cross-thread DwmFlush");
    Assert(xaml.Contains("x:Name=\"GlassClipHost\" Width=\"164\" Height=\"30\"", StringComparison.Ordinal),
        "GlassClipHost must start compact (164x30) to prevent 460x420 L1 idle overdraw");

    // Global zero-occurrence check for forbidden term "急停"
    string forbidden = "\u6025\u505c";
    Assert(!xaml.Contains(forbidden, StringComparison.Ordinal), "Found forbidden term in MainWindow.xaml");
    Assert(!mainCs.Contains(forbidden, StringComparison.Ordinal), "Found forbidden term in MainWindow.xaml.cs");
    Assert(!panels.Contains(forbidden, StringComparison.Ordinal), "Found forbidden term in Panels/*.cs");
    Assert(!readme.Contains(forbidden, StringComparison.Ordinal), "Found forbidden term in README.md");
    foreach (string cs in Directory.EnumerateFiles(Path.Combine(repoRoot, "Services", "OpenSky"), "*.cs"))
    {
        Assert(!File.ReadAllText(cs).Contains(forbidden, StringComparison.Ordinal), $"Found forbidden term in {Path.GetFileName(cs)}");
    }
    return Task.CompletedTask;
});

await RunTestAsync("Perf.SpringChannel_ConvergesQuicklyWithoutDivergence", () =>
{
    var widthSpring = new IslandSpringEngine.SpringChannel(164, stiffness: 430, damping: 35.5, epsilon: 0.25)
    {
        Target = 460
    };
    bool stillActive = true;
    int frames = 0;
    double dt = 1.0 / 60.0;
    for (int f = 0; f < 40; f++)
    {
        frames++;
        bool a = widthSpring.Step(dt * 0.5);
        bool b = widthSpring.Step(dt * 0.5);
        stillActive = a || b;
        Assert(widthSpring.Value >= 150 && widthSpring.Value <= 500, $"Spring diverged at frame {f}: {widthSpring.Value}");
        if (!stillActive) break;
    }
    Assert(!stillActive, $"Spring failed to settle within 40 frames (val={widthSpring.Value}, vel={widthSpring.Velocity})");
    Assert(Math.Abs(widthSpring.Value - 460) < 0.01, $"Expected exact target 460, got {widthSpring.Value}");
    Assert(frames >= 6 && frames <= 35, $"Unexpected settle frame count: {frames}");
    return Task.CompletedTask;
});

await RunTestAsync("Perf.SpringChannel_AnalyticalFrameRateInvariantAndAsymmetric", () =>
{
    // Analytical closed-form spring MUST reach the exact same position at t=0.125s on 60Hz, 120Hz, and 240Hz
    double RunAtHz(int hz, double seconds)
    {
        var ch = new IslandSpringEngine.SpringChannel(164, 430, 35.5, 0.01) { Target = 460 };
        ch.ConfigureFromResponse(0.31, 0.83);
        int steps = (int)Math.Round(hz * seconds);
        double dt = seconds / steps;
        for (int i = 0; i < steps; i++) ch.Step(dt);
        return ch.Value;
    }

    double v60 = RunAtHz(60, 0.125);
    double v120 = RunAtHz(120, 0.125);
    double v240 = RunAtHz(240, 0.125);
    Assert(Math.Abs(v60 - v120) < 0.001 && Math.Abs(v120 - v240) < 0.001,
        $"Analytical spring should be frame-rate invariant: 60Hz={v60:F4}, 120Hz={v120:F4}, 240Hz={v240:F4}");

    // Collapse spring (dampingRatio=0.98) must retract decisively with ZERO undershoot below target 164
    var retract = new IslandSpringEngine.SpringChannel(396, 430, 35.5, 0.2) { Target = 164 };
    retract.ConfigureFromResponse(0.25, 0.98);
    double minVal = retract.Value;
    for (int f = 0; f < 45; f++)
    {
        retract.Step(1.0 / 60.0);
        if (retract.Value < minVal) minVal = retract.Value;
    }
    Assert(minVal >= 163.95, $"Collapse spring bounced below target 164: min={minVal:F3}");
    Assert(Math.Abs(retract.Value - 164) < 0.05, $"Collapse spring failed to settle at 164: {retract.Value:F3}");

    // Critical (zeta=1.0) and overdamped (zeta=1.25) branches must converge cleanly
    var crit = new IslandSpringEngine.SpringChannel(0, 100, 20, 0.005) { Target = 1.0 };
    crit.ConfigureFromResponse(0.18, 1.0);
    for (int f = 0; f < 40; f++) crit.Step(1.0 / 60.0);
    Assert(!double.IsNaN(crit.Value) && Math.Abs(crit.Value - 1.0) < 0.01, $"Critical spring mismatch: {crit.Value}");

    var over = new IslandSpringEngine.SpringChannel(0, 100, 25, 0.005) { Target = 1.0 };
    over.ConfigureFromResponse(0.20, 1.25);
    for (int f = 0; f < 60; f++) over.Step(1.0 / 60.0);
    Assert(!double.IsNaN(over.Value) && Math.Abs(over.Value - 1.0) < 0.01, $"Overdamped spring mismatch: {over.Value}");
    // Axis-aware asymmetric spring test: mixed Width-shrink + Height-expand must NOT overshoot shrinking Width
    var engine = new IslandSpringEngine(() => { });
    engine.SnapTo(296, 36, 18, 0, 0, 0);
    engine.SetTargets(268, 46, 23, 0, 0, 1, snappy: true);
    double minW = 296;
    for (int f = 0; f < 45; f++)
    {
        engine.Width.Step(1.0 / 60.0);
        if (engine.Width.Value < minW) minW = engine.Width.Value;
    }
    Assert(minW >= 267.95, $"Shrinking width overshot inward during mixed transition: minW={minW:F3}");
    // Collapse Height must lead Width slightly (higher stiffness on Height than Width during L3->L1 collapse)
    engine.SnapTo(460, 420, 28, 0, 1, 0);
    engine.SetTargets(164, 30, 15, 0, 0, 0, snappy: false);
    Assert(engine.Height.Stiffness > engine.Width.Stiffness,
        $"Expected Height stiffness ({engine.Height.Stiffness:F1}) > Width stiffness ({engine.Width.Stiffness:F1}) on collapse");
    engine.Dispose();
    return Task.CompletedTask;
});

await RunTestAsync("Ai.ThinkingEffort_ModelResolutionAndProviderMapping", () =>
{
    // Antigravity family + effort suffix resolution (including clamping max-High models)
    Assert(AntigravityCliClient.ApplyThinkingEffort("gemini-4-neon-low", AiThinkingEffort.Low) == "gemini-4-neon-low", "Neon Low mismatch");
    Assert(AntigravityCliClient.ApplyThinkingEffort("gemini-4-neon-low", AiThinkingEffort.Medium) == "gemini-4-neon-medium", "Neon Medium mismatch");
    Assert(AntigravityCliClient.ApplyThinkingEffort("gemini-4-neon-low", AiThinkingEffort.High) == "gemini-4-neon-high", "Neon High mismatch");
    Assert(AntigravityCliClient.ApplyThinkingEffort("gemini-4-neon-low", AiThinkingEffort.XHigh) == "gemini-4-neon-xhigh", "Neon XHigh mismatch");
    Assert(AntigravityCliClient.ApplyThinkingEffort("claude-sonnet-5-5-low", AiThinkingEffort.XHigh) == "claude-sonnet-5-5-high", "Claude 5.5 must clamp XHigh -> high");
    Assert(AntigravityCliClient.ApplyThinkingEffort("gemini-4-carbon-low", AiThinkingEffort.XHigh) == "gemini-4-carbon-high", "Carbon must clamp XHigh -> high");
    Assert(AntigravityCliClient.ApplyThinkingEffort("gemini-pro-orchestrator-neon", AiThinkingEffort.High) == "gemini-pro-orchestrator-neon", "Orchestrator must remain unsuffixed");
    Assert(AntigravityCliClient.ExtractBaseModelFamily("gemini-4-neon-xhigh") == "gemini-4-neon", "Base family extraction failed");
    Assert(AntigravityCliClient.ExtractThinkingEffortFromModelId("claude-opus-5-5-high") == AiThinkingEffort.High, "Effort extraction failed");
    Assert(AntigravityCliClient.FormatFamilyDisplayName("gemini-4-neon-high") == "Gemini 4 Neon", "Family display name failed");

    // Thinking delta stream parsing (Antigravity CLI, Claude CLI, and Anthropic SSE with signature/redacted_thinking preservation)
    var agyThink = AntigravityCliClient.ParseStreamJsonLine("""{"event":"step_update","step_update":{"step_type":"thinking","state":"ACTIVE","text_delta":"分析中"}}""");
    Assert(agyThink.ThinkingDelta == "分析中", "Agy thinking delta parse failed");

    var claudeThink = ClaudeCodeCliClient.ParseStreamJsonLine("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"推理步骤"}}}""");
    Assert(claudeThink.ThinkingDelta == "推理步骤", "Claude CLI thinking delta parse failed");

    var antText = new StringBuilder();
    var antTools = new SortedDictionary<int, AiAssistantService.AccumulatedToolCall>();
    var antThink = new SortedDictionary<int, AiAssistantService.AnthropicThinkingBlock>();
    var streamedThinking = new StringBuilder();
    AiAssistantService.ParseAnthropicSseData("""{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""", antText, antTools, _ => { }, _ => { }, s => streamedThinking.Append(s), antThink);
    AiAssistantService.ParseAnthropicSseData("""{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"step1"}}""", antText, antTools, _ => { }, _ => { }, s => streamedThinking.Append(s), antThink);
    AiAssistantService.ParseAnthropicSseData("""{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig_abc123"}}""", antText, antTools, _ => { }, _ => { }, s => streamedThinking.Append(s), antThink);
    AiAssistantService.ParseAnthropicSseData("""{"type":"content_block_start","index":1,"content_block":{"type":"redacted_thinking","data":"enc_blob"}}""", antText, antTools, _ => { }, _ => { }, null, antThink);
    Assert(streamedThinking.ToString() == "step1", "Anthropic SSE thinking callback mismatch");
    Assert(antThink.Count == 2 && antThink[0].Thinking.ToString() == "step1" && antThink[0].Signature.ToString() == "sig_abc123",
        "Anthropic SSE thinking + signature block preservation failed");
    Assert(antThink[1].IsRedacted && antThink[1].RedactedData == "enc_blob",
        "Anthropic SSE redacted_thinking preservation failed");

    // Codex & Claude CLI effort maps
    Assert(CodexAppServerClient.MapThinkingEffort(AiThinkingEffort.Medium) == "medium", "Codex effort map failed");
    Assert(CodexAppServerClient.MapThinkingEffort(AiThinkingEffort.XHigh) == "xhigh", "Codex XHigh map failed");
    Assert(ClaudeCodeCliClient.MapThinkingEffort(AiThinkingEffort.High) == "high", "Claude CLI effort map failed");

    // Anthropic API thinking budgets & OpenAI/Gemini reasoning_effort gating
    Assert(AiAssistantService.ResolveAnthropicThinkingBudget("claude-sonnet-4-5", AiThinkingEffort.Low) == null, "Anthropic Low should omit thinking");
    Assert(AiAssistantService.ResolveAnthropicThinkingBudget("claude-sonnet-4-5", AiThinkingEffort.High) == 6144, "Anthropic High budget mismatch");
    Assert(AiAssistantService.ResolveAnthropicThinkingBudget("claude-3-haiku", AiThinkingEffort.High) == null, "Haiku 3 should not send thinking budget");
    Assert(AiAssistantService.ResolveOpenAiReasoningEffort("gpt-4o-mini", AiThinkingEffort.High) == null, "Non-reasoning gpt-4o-mini must not send reasoning_effort");
    Assert(AiAssistantService.ResolveOpenAiReasoningEffort("deepseek-chat", AiThinkingEffort.High) == null, "Non-reasoning deepseek-chat must not send reasoning_effort");
    Assert(AiAssistantService.ResolveOpenAiReasoningEffort("gemini-2.5-flash", AiThinkingEffort.Medium, isGeminiEndpoint: true) == "medium", "Gemini 2.5 Medium effort mismatch");
    Assert(AiAssistantService.ResolveOpenAiReasoningEffort("o3-mini", AiThinkingEffort.High) == "high", "o3-mini High effort mismatch");

    // Config persistence round-trip + legacy suffix migration for AiThinkingEffort
    string tmpDir = Path.Combine(Path.GetTempPath(), "island_test_effort_" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        Directory.CreateDirectory(tmpDir);
        File.WriteAllText(Path.Combine(tmpDir, "config.json"), """
{
  "StyleVersion": 3,
  "AiProvider": 6,
  "AntigravityModel": "gemini-4-neon-medium"
}
""");
        var migrated = new ConfigService(tmpDir);
        Assert(migrated.Current.AiThinkingEffort == AiThinkingEffort.Medium,
            $"Legacy AntigravityModel suffix should migrate AiThinkingEffort=Medium, got {migrated.Current.AiThinkingEffort}");

        migrated.Current.AiThinkingEffort = AiThinkingEffort.High;
        Assert(migrated.Current.GetEffectiveAntigravityModelId() == "gemini-4-neon-high", "Effective Agy model mismatch");
        Assert(migrated.Current.GetCompactModelLabel() == "Gemini 4 Neon", $"Unexpected compact label: {migrated.Current.GetCompactModelLabel()}");
        migrated.Save();

        var reloaded = new ConfigService(tmpDir);
        Assert(reloaded.Current.AiThinkingEffort == AiThinkingEffort.High, "AiThinkingEffort failed to persist");
    }
    finally
    {
        try { Directory.Delete(tmpDir, true); } catch { }
    }
    return Task.CompletedTask;
});

await RunTestAsync("Mcp.ApprovalCompletion_RetractsDirectlyWithoutDetourToL2", () =>
{
    // Case 1: Stays visible in L1 (AutoHide off OR live music/activity active) while pointer over Allow/Deny -> L1 + SuppressHover
    var doneStayVisibleHover = MainWindow.ComputeApprovalCompletionTransition(hasNextPendingApproval: false, isPointerOver: true, willAutoHide: false);
    Assert(!doneStayVisibleHover.StayInApproval && doneStayVisibleHover.RetractDirectlyToL1 && doneStayVisibleHover.SuppressHover && !doneStayVisibleHover.SuppressEdgeWake,
        $"Expected direct L1 retraction + hover suppression when staying visible, got {doneStayVisibleHover}");

    // Case 2: AutoHide will tuck Island away -> L1 + SuppressEdgeWake (no stale SuppressHover)
    var doneAutoHide = MainWindow.ComputeApprovalCompletionTransition(hasNextPendingApproval: false, isPointerOver: true, willAutoHide: true);
    Assert(!doneAutoHide.StayInApproval && doneAutoHide.RetractDirectlyToL1 && !doneAutoHide.SuppressHover && doneAutoHide.SuppressEdgeWake,
        $"Expected direct L1 retraction + edge-wake cooldown when auto-hiding, got {doneAutoHide}");

    var doneAway = MainWindow.ComputeApprovalCompletionTransition(hasNextPendingApproval: false, isPointerOver: false, willAutoHide: false);
    Assert(!doneAway.StayInApproval && doneAway.RetractDirectlyToL1 && !doneAway.SuppressHover,
        $"Expected direct L1 retraction when pointer away, got {doneAway}");

    var queuedNext = MainWindow.ComputeApprovalCompletionTransition(hasNextPendingApproval: true, isPointerOver: true, willAutoHide: true);
    Assert(queuedNext.StayInApproval && !queuedNext.RetractDirectlyToL1,
        $"Expected to remain in Approval while more requests are queued, got {queuedNext}");

    // Regression guard: MainWindow.xaml.cs OnExternalApprovalQueueChanged & DismissHardwareAlert must never bounce back to L2
    string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    string mainCs = File.ReadAllText(Path.Combine(repoRoot, "MainWindow.xaml.cs"));
    int idx = mainCs.IndexOf("OnExternalApprovalQueueChanged(", StringComparison.Ordinal);
    Assert(idx > 0, "OnExternalApprovalQueueChanged not found");
    string body = mainCs.Substring(idx, Math.Min(2100, mainCs.Length - idx));
    Assert(!body.Contains("IslandState.L2", StringComparison.Ordinal),
        "OnExternalApprovalQueueChanged must NEVER transition to IslandState.L2");
    return Task.CompletedTask;
});

// ==================== Suite 7: v5.0 OpenSky Desktop Control & Voice Engine ====================
await RunTestAsync("OpenSky.LocalCommandRouter_ChineseAndEnglishFastCommands", () =>
{
    var fakeNow = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    var router = new LocalCommandRouter(() => fakeNow);

    // Removed buggy numbers commands must no longer route locally
    Assert(router.TryParse("显示编号") == null, "ShowNumbers was removed and must return null");

    var scrollDown = router.TryParse("向下滚动");
    Assert(scrollDown?.Kind == LocalCommandKind.Scroll && scrollDown.ScrollDy > 0, "Expected scroll down");
    router.RecordScroll(scrollDown!.ScrollDy);

    fakeNow = fakeNow.AddSeconds(5);
    var more = router.TryParse("再滚动一点");
    Assert(more?.Kind == LocalCommandKind.Scroll && more.ScrollDy > 0, "Expected 15s scroll follow-up");

    fakeNow = fakeNow.AddSeconds(20);
    Assert(router.TryParse("再滚动一点") == null, "Scroll follow-up should expire after 15s");

    var openDl = router.TryParse("请帮我打开下载");
    Assert(openDl?.Kind == LocalCommandKind.OpenApp && openDl.Text == "downloads", "Expected open downloads");
    var openCalc = router.TryParse("打开计算器应用");
    Assert(openCalc?.Kind == LocalCommandKind.OpenApp && openCalc.Text == "calculator", "Expected open calculator without space");
    var pointNoSpace = router.TryParse("指向静音按钮");
    Assert(pointNoSpace?.Kind == LocalCommandKind.PointToControl && pointNoSpace.Text == "静音按钮", "Expected PointToControl without space");
    var labelNoSpace = router.TryParse("标注这里");
    Assert(labelNoSpace?.Kind == LocalCommandKind.LabelScreen && labelNoSpace.Text == "这里", "Expected LabelScreen without space");

    var nextTab = router.TryParse("下一标签页");
    Assert(nextTab?.Kind == LocalCommandKind.PressKey && nextTab.Text == "ctrl+tab", "Expected ctrl+tab");

    var press = router.TryParse("press primary+l");
    Assert(press?.Kind == LocalCommandKind.PressKey && press.Text == "ctrl+l", "Expected ctrl+l");

    var typed = router.TryParse("输入 Hello 灵动岛");
    Assert(typed?.Kind == LocalCommandKind.TypeText && typed.Text == "Hello 灵动岛", "Expected verbatim TypeText");

    var point = router.TryParse("指给我看 静音按钮");
    Assert(point?.Kind == LocalCommandKind.PointToControl && point.Text == "静音按钮", "Expected PointToControl");

    // Fast browser search & URL commands (1-step zero-token routing)
    var edgeSearch = router.TryParse("打开edge浏览器然后搜索github");
    Assert(edgeSearch?.Kind == LocalCommandKind.WebSearch && edgeSearch.Browser == "edge" && edgeSearch.Text == "github",
        $"Expected direct Edge search for github, got {edgeSearch}");
    var openUrl = router.TryParse("用 edge 打开 github.com");
    Assert(openUrl?.Kind == LocalCommandKind.OpenUrl && openUrl.Browser == "edge" && openUrl.Text == "github.com",
        $"Expected direct OpenUrl for github.com, got {openUrl}");
    // Complex multi-step prompt must NOT be short-circuited locally
    Assert(router.TryParse("打开edge浏览器然后搜索github并点击第一个") == null,
        "Multi-step browser prompt should route to AI");

    Assert(LocalCommandRouter.ParseVoiceControlIntent("停止！") == VoiceControlIntent.Stop, "Expected Stop intent");
    Assert(LocalCommandRouter.ParseVoiceControlIntent("允许") == VoiceControlIntent.Approve, "Expected Approve intent");
    Assert(LocalCommandRouter.ParseVoiceControlIntent("不要") == VoiceControlIntent.Deny, "Expected Deny intent");
    return Task.CompletedTask;
});

await RunTestAsync("OpenSky.ActionRiskGuard_DefaultAllowAndHighCostBlocklist", () =>
{
    // Everyday actions MUST NOT ask under CostOnly (fixes "asks on mouse move / Win+R / browser Enter")
    Assert(!ActionRiskGuard.Evaluate(new DesktopStepInput("move", "none", "", 500, 500), DesktopApprovalPolicy.CostOnly, null, "msedge").RequiresApproval,
        "Mouse move must never prompt");
    Assert(!ActionRiskGuard.Evaluate(new DesktopStepInput("click", "none", "", 500, 500), DesktopApprovalPolicy.CostOnly, null, "msedge").RequiresApproval,
        "Normal browser click must not prompt");
    Assert(!ActionRiskGuard.Evaluate(new DesktopStepInput("press", "none", "win+r"), DesktopApprovalPolicy.CostOnly, null, "msedge").RequiresApproval,
        "Win+R shortcut must not prompt under CostOnly");
    Assert(!ActionRiskGuard.Evaluate(new DesktopStepInput("press", "none", "enter"), DesktopApprovalPolicy.CostOnly, null, "msedge").RequiresApproval,
        "Browser Enter must not prompt");
    Assert(!ActionRiskGuard.Evaluate(new DesktopStepInput("press", "none", "enter"), DesktopApprovalPolicy.CostOnly, null, "").RequiresApproval,
        "Empty foreground process must NOT be treated as unknown danger");
    Assert(!ActionRiskGuard.Evaluate(new DesktopStepInput("open_app", "none", "msedge"), DesktopApprovalPolicy.CostOnly).RequiresApproval,
        "Direct open_app must not prompt");

    // Local facts MUST override model claiming effect="none" for genuinely high-cost actions
    var payCtrl = new UiControlNode { Role = "button", Name = "确认支付 ¥99" };
    var payEval = ActionRiskGuard.Evaluate(new DesktopStepInput("click_control", "none"), DesktopApprovalPolicy.CostOnly, payCtrl, "chrome");
    Assert(payEval.RequiresApproval && payEval.RequiresPhysicalConfirmation && payEval.CostKind == "pay",
        $"Expected physical pay block, got {payEval}");

    // Terminal Enter / Ctrl+V -> run + physical confirmation required
    var termEnter = ActionRiskGuard.Evaluate(new DesktopStepInput("press", "none", "enter"), DesktopApprovalPolicy.CostOnly, null, "pwsh");
    Assert(termEnter.RequiresApproval && termEnter.RequiresPhysicalConfirmation && termEnter.CostKind == "run",
        $"Expected terminal run guard, got {termEnter}");

    // UAC & password prompts MUST require physical confirmation
    var uacEval = ActionRiskGuard.Evaluate(new DesktopStepInput("click", "none"), DesktopApprovalPolicy.CostOnly, null, "consent", "用户账户控制");
    Assert(uacEval.RequiresApproval && uacEval.RequiresPhysicalConfirmation && uacEval.CostKind == "uac",
        $"Expected UAC block, got {uacEval}");
    var pwdEval = ActionRiskGuard.Evaluate(new DesktopStepInput("type", "none", "secret"), DesktopApprovalPolicy.CostOnly, null, "msedge", "输入密码");
    Assert(pwdEval.RequiresApproval && pwdEval.RequiresPhysicalConfirmation && pwdEval.CostKind == "password",
        $"Expected password field block, got {pwdEval}");

    // WeChat Enter -> send
    var wxSend = ActionRiskGuard.Evaluate(new DesktopStepInput("press", "none", "enter"), DesktopApprovalPolicy.CostOnly, null, "Weixin");
    Assert(wxSend.RequiresApproval && wxSend.CostKind == "send", $"Expected WeChat send guard, got {wxSend}");

    // Explorer Delete -> delete + physical confirmation
    var delFile = ActionRiskGuard.Evaluate(new DesktopStepInput("press", "none", "delete"), DesktopApprovalPolicy.CostOnly, null, "explorer");
    Assert(delFile.RequiresApproval && delFile.RequiresPhysicalConfirmation && delFile.CostKind == "delete",
        $"Expected explorer delete guard, got {delFile}");

    // Harmless buttons & read-only labels pass smoothly under CostOnly
    var harmlessCtrl = new UiControlNode { Role = "button", Name = "我的订单" };
    var harmlessEval = ActionRiskGuard.Evaluate(new DesktopStepInput("click_control", "none"), DesktopApprovalPolicy.CostOnly, harmlessCtrl, "chrome");
    Assert(!harmlessEval.RequiresApproval, $"Harmless '我的订单' should not block under CostOnly, got {harmlessEval}");

    var labelEval = ActionRiskGuard.Evaluate(new DesktopStepInput("label", "none", "这里"), DesktopApprovalPolicy.EveryAction);
    Assert(!labelEval.RequiresApproval, "Read-only label must never require approval even in EveryAction mode");

    var strictClick = ActionRiskGuard.Evaluate(new DesktopStepInput("click_control", "none"), DesktopApprovalPolicy.EveryAction, harmlessCtrl, "chrome");
    Assert(strictClick.RequiresApproval, "EveryAction policy must require approval for clicks");
    return Task.CompletedTask;
});

await RunTestAsync("OpenSky.DesktopInputDriver_ChordValidationAndAppAllowlist", () =>
{
    Assert(DesktopInputDriver.NormalizeChord("Primary + Shift + T") == "ctrl+shift+t", "Chord normalization failed");
    Assert(DesktopInputDriver.NormalizeChord("Win + R") == "meta+r", "Win+R normalization failed");
    Assert(DesktopInputDriver.TryParseChord("ctrl+c", out var mods, out var key) && mods.Count == 1 && key.Vk == 'C', "Valid chord rejected");
    Assert(DesktopInputDriver.TryParseChord("win+r", out var wMods, out var wKey) && wMods.Count == 1 && wKey.Vk == 'R', "Win+R chord rejected");
    Assert(!DesktopInputDriver.TryParseChord("ctrl", out _, out _), "Bare modifier must be rejected");
    Assert(!DesktopInputDriver.TryParseChord("+delete", out _, out _), "Malformed leading + must be rejected");
    Assert(!DesktopInputDriver.TryParseChord("ctrl++a", out _, out _), "Double + must be rejected");

    Assert(DesktopInputDriver.TryNormalizeAppTarget("msedge", out string cEdge1) && cEdge1 == "edge", "msedge alias must map to edge");
    Assert(DesktopInputDriver.TryNormalizeAppTarget("edge浏览器", out string cEdge2) && cEdge2 == "edge", "edge浏览器 alias must map to edge");
    Assert(DesktopInputDriver.TryNormalizeAppTarget("计算器", out string c1) && c1 == "calculator", "Expected calculator");
    Assert(DesktopInputDriver.TryNormalizeAppTarget("下载文件夹", out string c2) && c2 == "downloads", "Expected downloads");
    Assert(!DesktopInputDriver.TryNormalizeAppTarget("cmd /c whoami", out _), "Arbitrary shell command must be rejected");
    return Task.CompletedTask;
});

await RunTestAsync("OpenSky.MultiProvider_VisionCatalog_ClaudeCodexAndWhisper", () =>
{
    // Vision catalog prevents text-only models from looping on screenshots
    Assert(!AiAssistantService.IsModelVisionCapable("deepseek-chat"), "deepseek-chat must be detected as text-only");
    Assert(AiAssistantService.IsModelVisionCapable("claude-sonnet-4-5"), "Claude Sonnet must be vision-capable");
    Assert(AiAssistantService.IsModelVisionCapable("gemini-2.5-flash"), "Gemini 2.5 Flash must be vision-capable");
    Assert(AiAssistantService.IsModelVisionCapable("gpt-4o-mini"), "gpt-4o-mini must be vision-capable");
    Assert(AiAssistantService.IsModelVisionCapable("deepseek-chat", cachedProbe: true), "Explicit probe override must apply");

    // Anthropic endpoint builder & Claude CLI stream-json + proxy settings inspection
    Assert(AiAssistantService.BuildAnthropicMessagesEndpoint("https://api.anthropic.com") == "https://api.anthropic.com/v1/messages",
        "Anthropic endpoint mismatch");
    var deltaEv = ClaudeCodeCliClient.ParseStreamJsonLine("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"你好"}}}""");
    Assert(deltaEv.TextDelta == "你好", $"Expected text delta, got {deltaEv}");
    var initEv = ClaudeCodeCliClient.ParseStreamJsonLine("""{"type":"system","subtype":"init","model":"deepseek-flash"}""");
    Assert(initEv.ReportedModel == "deepseek-flash", $"Expected reported model deepseek-flash, got {initEv}");
    var errEv = ClaudeCodeCliClient.ParseStreamJsonLine("""{"type":"result","is_error":true,"result":"quota exceeded"}""");
    Assert(errEv.ErrorMessage == "quota exceeded", $"Expected error result, got {errEv}");

    var proxyInfo = ClaudeCodeCliClient.InspectSettingsJson("""{"env":{"ANTHROPIC_BASE_URL":"https://api.deepseek.com/anthropic","ANTHROPIC_DEFAULT_SONNET_MODEL":"deepseek-flash"}}""");
    Assert(proxyInfo.IsThirdPartyProxy && proxyInfo.BaseHost == "api.deepseek.com", "DeepSeek proxy must be detected");
    Assert(proxyInfo.ResolveEffectiveModel("sonnet") == "deepseek-flash", "Effective model must resolve to deepseek-flash");
    Assert(!AiAssistantService.IsModelVisionCapable(proxyInfo.ResolveEffectiveModel("sonnet")), "Proxied deepseek-flash must be text-only");
    var officialInfo = ClaudeCodeCliClient.InspectSettingsJson("""{"env":{"ANTHROPIC_BASE_URL":"https://api.anthropic.com"}}""");
    Assert(!officialInfo.IsThirdPartyProxy && officialInfo.ResolveEffectiveModel("sonnet") == "sonnet", "Official Anthropic must not be flagged proxy");

    // Local Antigravity CLI (`agy.exe`) model list & stream-json parser
    var agyModels = AntigravityCliClient.ParseModelsOutput("Fetching available models...\ngemini-4-neon-low\tGemini Neon (Low)\nclaude-sonnet-5-5-low\tClaude Sonnet 5.5 (Low)\n");
    Assert(agyModels.Count == 2 && agyModels[0].Id == "gemini-4-neon-low" && agyModels[1].Id == "claude-sonnet-5-5-low", "Agy models parse failed");
    Assert(AntigravityCliClient.FormatFriendlyModelName("gemini-4-neon-low") == "Gemini 4 Neon", "Friendly Gemini name mismatch");
    Assert(AntigravityCliClient.FormatFriendlyModelName("claude-sonnet-5-5-low") == "Claude 5.5 Sonnet", "Friendly Claude 5.5 name mismatch");
    var agyInit = AntigravityCliClient.ParseStreamJsonLine("""{"event":"init","init":{"model":"gemini-4-neon-low"}}""");
    Assert(agyInit.ReportedModel == "gemini-4-neon-low", "Agy init model parse failed");
    var agyDelta = AntigravityCliClient.ParseStreamJsonLine("""{"event":"step_update","step_update":{"step_type":"agent_response","state":"ACTIVE","text_delta":"你好"}}""");
    Assert(agyDelta.TextDelta == "你好", "Agy text delta parse failed");
    var agyTool = AntigravityCliClient.ParseStreamJsonLine("""{"event":"step_update","step_update":{"step_type":"tool","state":"ACTIVE","tool_name":"read_file"}}""");
    Assert(agyTool.ToolName == "read_file" && agyTool.ToolState == "ACTIVE", "Agy tool event parse failed");
    var agyRes = AntigravityCliClient.ParseStreamJsonLine("""{"event":"result","result":{"status":"SUCCESS","response":"OK"}}""");
    Assert(agyRes.ResultText == "OK" && agyRes.ErrorMessage == null, "Agy result parse failed");
    var agyErr = AntigravityCliClient.ParseStreamJsonLine("""{"event":"result","result":{"status":"ERROR","error":"usage limit reached"}}""");
    Assert(!string.IsNullOrEmpty(agyErr.ErrorMessage) && agyErr.ErrorMessage.Contains("额度"), "Agy error mapping failed");
    var agyCfg = new IslandConfig { AiProvider = AiProviderMode.AntigravityCli, AntigravityModel = "gemini-4-neon-low" };
    Assert(agyCfg.GetActiveModelLabel() == "反重力 · Gemini 4 Neon" && agyCfg.IsActiveModelVisionCapable(), "Agy config label/vision mismatch");

    // Antigravity structured Computer Use plan parser (direct JSON + markdown-fenced JSON + invalid rejection)
    var cuPlan1 = AntigravityCliClient.ParseComputerUsePlan("""{"done":false,"reply":"打开 Edge","open_app":"edge","steps":[]}""");
    Assert(cuPlan1 != null && !cuPlan1.Done && cuPlan1.OpenApp == "edge" && cuPlan1.StepsArgsJson == null, "Agy CU open_app parse failed");
    var cuPlan2 = AntigravityCliClient.ParseComputerUsePlan("```json\n{\"done\":false,\"reply\":\"点击按钮\",\"steps\":[{\"action\":\"click_control\",\"effect\":\"none\",\"control_ref\":\"c3\"}]}\n```");
    Assert(cuPlan2 != null && cuPlan2.StepsArgsJson != null && cuPlan2.StepsArgsJson.Contains("click_control"), "Agy CU fenced steps parse failed");
    Assert(AntigravityCliClient.ParseComputerUsePlan("not json at all") == null, "Malformed CU plan must return null");

    // Zero-WinForms native monitor & power helpers
    var mons = NativeDesktopUtil.GetAllMonitors();
    Assert(mons.Count >= 1 && mons[0].Bounds.Width > 0 && mons[0].Bounds.Height > 0, "NativeDesktopUtil.GetAllMonitors failed");
    _ = NativeDesktopUtil.GetPowerStatus();

    // Codex user-agent version check
    Assert(CodexAppServerClient.IsOutdatedUserAgent("codex/0.99.0"), "Old Codex should be flagged outdated");
    Assert(!CodexAppServerClient.IsOutdatedUserAgent("codex/0.180.0"), "Recent Codex should be valid");

    // Whisper local model specs, mirrors & JSON parsing
    var baseSpec = WhisperLocalService.ResolveModelSpec("base");
    var smallSpec = WhisperLocalService.ResolveModelSpec("small");
    Assert(baseSpec.FileName == "ggml-base-q5_1.bin" && baseSpec.ExpectedSha256.StartsWith("422f1ae4"), "Base whisper spec mismatch");
    Assert(smallSpec.FileName == "ggml-small-q5_1.bin" && smallSpec.ExpectedSha256.StartsWith("ae85e4a9"), "Small whisper spec mismatch");
    var urls = WhisperLocalService.BuildModelUrls(baseSpec.FileName);
    Assert(urls.Length == 2 && urls[0].Contains("huggingface.co") && urls[1].Contains("hf-mirror.com"), "Expected HF + mirror URLs");
    Assert(WhisperLocalService.ParseWhisperJsonText("""{"text":" 打开 GitHub "}""") == "打开 GitHub", "Whisper JSON parse failed");
    Assert(WhisperLocalService.ParseWhisperJsonText("""{"text":"[BLANK_AUDIO]"}""") == "", "Blank audio hallucination must be filtered");

    // Multi-provider DPAPI secret round-trip
    var cfg = new IslandConfig();
    cfg.SetAnthropicApiKey("sk-ant-test-12345");
    cfg.SetGeminiApiKey("AIzaTestKey67890");
    Assert(cfg.GetAnthropicApiKey() == "sk-ant-test-12345", "Anthropic key DPAPI mismatch");
    Assert(cfg.GetGeminiApiKey() == "AIzaTestKey67890", "Gemini key DPAPI mismatch");
    return Task.CompletedTask;
});

await RunTestAsync("OpenSky.OverlayLayout_And_UiaUniqueMatch", () =>
{
    var controls = new List<UiControlNode>
    {
        new() { Id = "1", Role = "button", Name = "静音", X = 100, Y = 100, Width = 80, Height = 32 },
        new() { Id = "2", Role = "button", Name = "关闭", X = 200, Y = 100, Width = 80, Height = 32 },
        new() { Id = "3", Role = "button", Name = "关闭", X = 300, Y = 100, Width = 80, Height = 32 }
    };
    var snap = new UiaWindowSnapshot { WindowToken = "tok", Controls = controls };
    var unique = UiaWorkerHost.FindUniqueControlByName(snap, "静音按钮");
    Assert(unique != null && unique.Id == "1", "Expected unique match for 静音按钮");
    Assert(UiaWorkerHost.FindUniqueControlByName(snap, "关闭") == null, "Ambiguous duplicate control name must return null");
    return Task.CompletedTask;
});

await RunTestAsync("OpenSky.VoiceVad_AdaptiveFloorAndWavBuilder", () =>
{
    var room = new AdaptiveNoiseRoom();
    // Feed 160 quiet blocks (~amplitude 200) to establish noise floor
    byte[] quietBlock = new byte[640];
    for (int i = 0; i < quietBlock.Length; i += 2)
    {
        short sample = (short)(i % 4 == 0 ? 180 : -180);
        quietBlock[i] = (byte)(sample & 0xFF);
        quietBlock[i + 1] = (byte)((sample >> 8) & 0xFF);
    }
    for (int b = 0; b < 160; b++)
        Assert(!room.IsLoud(quietBlock, limitPeaks: true), "Quiet room noise must not trigger loud");

    // Loud speech block (amplitude 3200) must trigger loud
    byte[] loudBlock = new byte[640];
    for (int i = 0; i < loudBlock.Length; i += 2)
    {
        short sample = (short)(i % 4 == 0 ? 3200 : -3200);
        loudBlock[i] = (byte)(sample & 0xFF);
        loudBlock[i + 1] = (byte)((sample >> 8) & 0xFF);
    }
    Assert(room.IsLoud(loudBlock, limitPeaks: true), "Clear speech must trigger loud");

    byte[] wav = VoiceInputService.BuildPcm16Wav(loudBlock, 16000);
    Assert(wav.Length == 44 + loudBlock.Length && Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" && Encoding.ASCII.GetString(wav, 8, 4) == "WAVE",
        "WAV header invalid");

    // DeepSeek text-only endpoint in Auto mode should fall back to null (Windows Native offline)
    Assert(VoiceInputService.ResolveTranscriptionEndpoint(VoiceSttMode.Auto, "", "https://api.deepseek.com/v1", "sk-xxx") == null,
        "DeepSeek endpoint in Auto mode should fallback to Windows Native");
    string? openaiStt = VoiceInputService.ResolveTranscriptionEndpoint(VoiceSttMode.Auto, "", "https://api.openai.com/v1", "sk-xxx");
    Assert(openaiStt == "https://api.openai.com/v1/audio/transcriptions", $"Unexpected OpenAI STT endpoint: {openaiStt}");
    return Task.CompletedTask;
});

await RunTestAsync("OpenSky.AcpProtocolAndConciseLiveStatus", () =>
{
    // Verify ACP NDJSON event parsing (chunks, thoughts, sessionId, permission cancel, error)
    var msgEv = AntigravityCliClient.ParseAcpJsonLine("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"你好"}}}}""");
    Assert(msgEv.TextDelta == "你好", $"Expected ACP text delta, got {msgEv}");

    var thEv = AntigravityCliClient.ParseAcpJsonLine("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"分析屏幕"}}}}""");
    Assert(thEv.ThinkingDelta == "分析屏幕", $"Expected ACP thought delta, got {thEv}");

    var sessEv = AntigravityCliClient.ParseAcpJsonLine("""{"jsonrpc":"2.0","id":11,"result":{"sessionId":"sess-abc"}}""");
    Assert(sessEv.ResponseId == 11 && sessEv.SessionId == "sess-abc", $"Expected session id, got {sessEv}");

    var permEv = AntigravityCliClient.ParseAcpJsonLine("""{"jsonrpc":"2.0","id":77,"method":"session/request_permission","params":{"toolCall":{"title":"run"}}}""");
    Assert(permEv.PermissionRequestIdRaw == "77", $"Expected permission request id 77, got {permEv}");

    var errEv = AntigravityCliClient.ParseAcpJsonLine("""{"jsonrpc":"2.0","id":12,"error":{"code":-32000,"message":"RESOURCE_EXHAUSTED"}}""");
    Assert(errEv.ResponseId == 12 && !string.IsNullOrEmpty(errEv.ErrorMessage) && errEv.ErrorMessage.Contains("额度"), $"Expected friendly quota error, got {errEv}");

    // Verify Computer Use JSON plan parses concise Chinese live status + browser field
    var plan = AntigravityCliClient.ParseComputerUsePlan("""{"done":false,"status":"用Edge打开GitHub","browser":"edge","open_url":"https://github.com","reply":"","steps":[]}""");
    Assert(plan != null && !plan.Done && plan.Status == "用Edge打开GitHub" && plan.Browser == "edge" && plan.OpenUrl == "https://github.com",
        $"Expected concise status + browser in plan, got {plan}");

    // Verify L0 compound launch prefix extraction ("打开edge搜索github然后点开我的仓库" -> instant direct GitHub launch + remaining goal)
    var comp1 = LocalCommandRouter.TryExtractCompoundPrefix("打开edge搜索github然后点开我的仓库");
    Assert(comp1 != null && comp1.InitialStep.Kind == LocalCommandKind.OpenUrl &&
           comp1.InitialStep.Text == "https://github.com" && comp1.InitialStep.Browser == "edge" &&
           comp1.RemainingGoal == "点开我的仓库",
        $"Expected instant edge->github compound prefix, got {comp1}");

    var comp2 = LocalCommandRouter.TryExtractCompoundPrefix("打开微信然后给张三发消息");
    Assert(comp2 != null && comp2.InitialStep.Kind == LocalCommandKind.OpenApp &&
           comp2.InitialStep.Text == "wechat" && comp2.RemainingGoal == "给张三发消息",
        $"Expected instant wechat compound prefix, got {comp2}");

    Assert(LocalCommandRouter.TryExtractCompoundPrefix("帮我总结一下当前页面内容") == null,
        "Pure non-launch prompt must not extract compound prefix");

    // Verify compact pill dodge box only covers the ~396x62 top pill, NOT the 516x476 transparent WPF window host
    var rect = OpenSkyDesktopAgent.ComputeCompactPillHitRectPx(462, 4, 516, 396, 62, 1.0, 1.0);
    Assert(rect.BottomPx <= 80 && rect.RightPx - rect.LeftPx == 396,
        $"Expected compact top pill bounds, got {rect}");

    // Verify concise live status formatting & simplified tool descriptions
    string shortTxt = OpenSkyDesktopAgent.FormatConciseStatus("  正在打开一个特别长特别长的网页标题测试截断逻辑  ", 12);
    Assert(shortTxt.Length <= 12 && shortTxt.EndsWith("…"), $"Concise status should truncate cleanly: {shortTxt}");
    string urlDesc = OpenSkyDesktopAgent.DescribeToolCall(OpenSkyDesktopAgent.ToolOpenUrl, """{"url":"https://github.com/saadkamal/opensky"}""");
    Assert(urlDesc == "正在打开 github.com", $"Expected clean host-only URL description, got {urlDesc}");
    string appDesc = OpenSkyDesktopAgent.DescribeToolCall(OpenSkyDesktopAgent.ToolOpenApp, """{"app":"微信"}""");
    Assert(appDesc == "正在打开 微信", $"Expected concise app description, got {appDesc}");
    return Task.CompletedTask;
});

// ==================== Suite 8: Autostart Migration, Updater & UI Cleanup Guards ====================
await RunTestAsync("Startup.AutoMigrationPriorityRules", () =>
{
    var tOld = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    var tNew = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    Assert(ConfigService.ExtractExecutablePath("\"D:\\app\\Island.exe\" --minimized") == @"D:\app\Island.exe",
        "ExtractExecutablePath must unwrap quoted path");
    Assert(ConfigService.ExtractExecutablePath(@"D:\app\Island.exe") == @"D:\app\Island.exe",
        "ExtractExecutablePath must parse bare path");

    // Newer version must take over older autostart path
    Assert(ConfigService.ShouldTakeOverStartup(
        @"D:\new\Island.exe", new Version(5, 0, 0, 0), tNew,
        @"D:\old\Island.exe", true, new Version(4, 3, 0, 0), tOld),
        "v5.0 must take over v4.3 autostart");

    // Older version must NOT downgrade newer autostart path
    Assert(!ConfigService.ShouldTakeOverStartup(
        @"D:\old\Island.exe", new Version(4, 3, 0, 0), tNew,
        @"D:\new\Island.exe", true, new Version(5, 0, 0, 0), tOld),
        "v4.3 must NOT downgrade v5.0 autostart");

    // Missing old exe must be repaired automatically
    Assert(ConfigService.ShouldTakeOverStartup(
        @"D:\new\Island.exe", new Version(5, 0, 0, 0), tOld,
        @"D:\deleted\Island.exe", false, null, DateTime.MinValue),
        "Missing legacy target should migrate to current exe");

    // Exact same path needs no rewrite
    Assert(!ConfigService.ShouldTakeOverStartup(
        @"D:\app\Island.exe", new Version(5, 0, 0, 0), tNew,
        @"d:\app\island.exe", true, new Version(5, 0, 0, 0), tOld),
        "Same path must return false");

    // Same version but newer build timestamp takes over
    Assert(ConfigService.ShouldTakeOverStartup(
        @"D:\v5-slim\Island.exe", new Version(5, 0, 0, 0), tNew,
        @"D:\v5-old\Island.exe", true, new Version(5, 0, 0, 0), tOld),
        "Newer same-version build should migrate autostart");

    // Forced overwrite (post-update) always migrates different path
    Assert(ConfigService.ShouldTakeOverStartup(
        @"D:\new\Island.exe", new Version(5, 0, 0, 0), tOld,
        @"D:\old\Island.exe", true, new Version(5, 1, 0, 0), tNew, force: true),
        "Force flag must allow migration");

    return Task.CompletedTask;
});

await RunTestAsync("Update.SemVerRepoAndAssetSelection", () =>
{
    Assert(AppUpdateService.TryNormalizeGitHubRepo("shutterfree/Windows-Island", out string r1) && r1 == "shutterfree/Windows-Island", "Plain slug failed");
    Assert(AppUpdateService.TryNormalizeGitHubRepo("https://github.com/shutterfree/Windows-Island.git", out string r2) && r2 == "shutterfree/Windows-Island", "Git URL failed");
    Assert(AppUpdateService.TryNormalizeGitHubRepo("https://github.com/shutterfree/Windows-Island/releases", out string r3) && r3 == "shutterfree/Windows-Island", "Releases URL failed");
    Assert(!AppUpdateService.TryNormalizeGitHubRepo("https://evil.example.com/a/b", out _), "Non-GitHub host must be rejected");
    Assert(!AppUpdateService.TryNormalizeGitHubRepo("../../etc/passwd", out _), "Path traversal must be rejected");

    Assert(AppUpdateService.TryParseSemVer("v5.1.2", out var v512) && v512 == new Version(5, 1, 2, 0), "v5.1.2 parse failed");
    Assert(AppUpdateService.TryParseSemVer("5.0", out var v50) && AppUpdateService.CompareVersions(v50, new Version(5, 0, 0, 0)) == 0, "5.0 == 5.0.0.0 failed");
    Assert(AppUpdateService.CompareVersions(v512, v50) > 0, "5.1.2 must be > 5.0");

    var assets = new List<GitHubReleaseAsset>
    {
        new("Island.exe", "https://github.com/shutterfree/Windows-Island/releases/download/v5.1.0/Island.exe", 70_000_000),
        new("Island-slim.exe", "https://github.com/shutterfree/Windows-Island/releases/download/v5.1.0/Island-slim.exe", 28_000_000)
    };
    Assert(AppUpdateService.SelectBestAsset(assets, preferSlim: true)?.Name == "Island-slim.exe", "Slim preference mismatch");
    Assert(AppUpdateService.SelectBestAsset(assets, preferSlim: false)?.Name == "Island.exe", "Standalone preference mismatch");

    Assert(AppUpdateService.IsAllowedDownloadUrl("https://github.com/shutterfree/Windows-Island/releases/download/v5.1/Island.exe"), "GitHub URL must be allowed");
    Assert(!AppUpdateService.IsAllowedDownloadUrl("http://github.com/a/b/Island.exe"), "Insecure HTTP must be rejected");
    Assert(!AppUpdateService.IsAllowedDownloadUrl("https://evil.example.com/Island.exe"), "Untrusted download host must be rejected");

    Assert(AppUpdateService.IsValidPeHeader(new byte[] { 0x4D, 0x5A, 0x90 }), "MZ header must validate");
    Assert(!AppUpdateService.IsValidPeHeader(Encoding.ASCII.GetBytes("<!DOCTYPE html>")), "HTML error page must fail PE check");

    string sampleSums = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  Island.exe\n" +
                        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb  Island-slim.exe";
    Assert(AppUpdateService.TryExtractSha256FromText(sampleSums, "Island-slim.exe") == new string('b', 64), "SHA256 extraction mismatch");
    return Task.CompletedTask;
});

await RunTestAsync("Regression.RemovedNumbersAndAudioOutputSwitcher", () =>
{
    string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    string aiPanel = File.ReadAllText(Path.Combine(repoRoot, "Panels", "MainWindow.AiPanel.cs"));
    string ctrlPanel = File.ReadAllText(Path.Combine(repoRoot, "Panels", "MainWindow.ControlPanel.cs"));
    string sysMon = File.ReadAllText(Path.Combine(repoRoot, "Services", "SystemMonitorService.cs"));

    Assert(!aiPanel.Contains("显示编号", StringComparison.Ordinal) && !aiPanel.Contains("标注前台窗口按钮", StringComparison.Ordinal),
        "Numbers UI must be completely removed from MainWindow.AiPanel.cs");
    Assert(!ctrlPanel.Contains("SetDefaultPlaybackDeviceAsync", StringComparison.Ordinal) && !ctrlPanel.Contains("RenderAudioDevices", StringComparison.Ordinal),
        "Audio output switcher UI must be completely removed from MainWindow.ControlPanel.cs");
    Assert(!sysMon.Contains("PolicyConfigVista", StringComparison.Ordinal) && !sysMon.Contains("PlaybackDeviceItem", StringComparison.Ordinal),
        "Audio output PolicyConfig COM code must be completely removed from SystemMonitorService.cs");
    return Task.CompletedTask;
});

await RunTestAsync("OpenSky.UnlimitedSteps_StagnationGuard_And_BuiltinPrompt", () =>
{
    // 1) Consecutive identical scroll / Next-page actions MUST NOT trigger stagnation when screen changes!
    string scrollSig = """desktop_act:{"steps":[{"action":"scroll","dy":500}]}""";
    int streak = 0;
    streak = AntigravityCliClient.UpdateStagnationStreak(streak, null, scrollSig, null, "FRAME_HASH_1");
    Assert(streak == 0, "First scroll must have 0 stagnation");
    streak = AntigravityCliClient.UpdateStagnationStreak(streak, scrollSig, scrollSig, "FRAME_HASH_1", "FRAME_HASH_2");
    Assert(streak == 0, "Second scroll with new screen must keep 0 stagnation");
    streak = AntigravityCliClient.UpdateStagnationStreak(streak, scrollSig, scrollSig, "FRAME_HASH_2", "FRAME_HASH_3");
    Assert(streak == 0, "Third scroll with new screen must keep 0 stagnation");

    // 2) Truly stuck identical action on identical frozen screen increments up to TrueStagnationAbortThreshold
    for (int i = 1; i <= ComputerUsePrompts.TrueStagnationAbortThreshold; i++)
    {
        streak = AntigravityCliClient.UpdateStagnationStreak(streak, scrollSig, scrollSig, "FROZEN_HASH", "FROZEN_HASH");
        Assert(streak == i, $"Expected stagnation streak {i}, got {streak}");
    }
    Assert(ComputerUsePrompts.TrueStagnationAbortThreshold >= 5, "True stagnation threshold must allow self-recovery before pausing");

    // 3) Built-in Computer Use system & ACP prompts must enforce continuous execution and visual verification
    string toolSys = ComputerUsePrompts.BuildToolAgentSystemPrompt(visionSupported: true);
    Assert(toolSys.Contains("严禁半途而废") && toolSys.Contains("先亲眼验证再宣告完成") && toolSys.Contains("无固定步数上限"),
        "Built-in tool Computer Use prompt missing anti-early-exit rules");

    string acpFresh = ComputerUsePrompts.BuildAntigravityAcpPrompt(
        step: 9, isFreshSessionTurn: true, userGoal: "做完所有阅读理解题",
        screenSummary: "Window: Chrome", lastStepResult: null,
        recentHistory: new[] { "第 8 步 [正在点下一题] -> 成功" });
    Assert(acpFresh.Contains("严禁半途而废") && acpFresh.Contains("已接续长任务上下文") && acpFresh.Contains("第 8 步"),
        "Rotated ACP prompt must carry goal, anti-early-exit rules, and recent progress");

    // 4) Regression guard: ZERO hardcoded 10-step / 12-step caps in any Computer Use runner
    string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    string agyCs = File.ReadAllText(Path.Combine(repoRoot, "Services", "OpenSky", "AntigravityCliClient.cs"));
    string claudeCs = File.ReadAllText(Path.Combine(repoRoot, "Services", "OpenSky", "ClaudeCodeCliClient.cs"));
    string codexCs = File.ReadAllText(Path.Combine(repoRoot, "Services", "OpenSky", "CodexAppServerClient.cs"));
    Assert(!agyCs.Contains("maxSteps = 10", StringComparison.Ordinal) && !agyCs.Contains("步数上限（10 步）", StringComparison.Ordinal),
        "AntigravityCliClient must not hardcode a 10-step Computer Use cap");
    Assert(!claudeCs.Contains("maxSteps = 12", StringComparison.Ordinal), "ClaudeCodeCliClient must not hardcode a 12-step cap");
    Assert(!codexCs.Contains("maxSteps = 12", StringComparison.Ordinal), "CodexAppServerClient must not hardcode a 12-step cap");
    return Task.CompletedTask;
});

Console.WriteLine($"=== Summary: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;
