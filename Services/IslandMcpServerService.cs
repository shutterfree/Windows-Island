using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

public sealed record IslandMcpToolSchema(string Name, string Description, string InputSchemaJson);

/// <summary>
/// Hardened, zero-dependency local MCP Streamable HTTP (2025-03-26) Server built on TcpListener (IPAddress.Loopback).
/// Security & reliability guarantees (v4.4):
/// - Loopback-only binding + strict Host allowlist (prevents DNS Rebinding).
/// - Strict rejection of browser Origin headers (blocks cross-origin fetch/CSRF attacks).
/// - Strict Content-Type: application/json enforcement on POST endpoints.
/// - Optional (default-on for fresh installs) constant-time Bearer Token verification.
/// - Bounded concurrent connections, real async read timeouts, strict Content-Length / chunked limits (413/400).
/// </summary>
public sealed class IslandMcpServerService : IDisposable
{
    public const int DefaultPort = 47825;
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxBodyBytes = 512 * 1024;
    public const int MaxConcurrentConnections = 16;

    private static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(15);

    public int Port { get; }
    public int BoundPort { get; private set; }
    public string EndpointUrl => $"http://127.0.0.1:{(BoundPort > 0 ? BoundPort : Port)}/mcp";
    public bool IsRunning => _listener != null && !_disposed;
    public bool IsAuthRequired => _requireAuthTokenProvider?.Invoke() ?? false;
    public string? LastError { get; private set; }

    private readonly Func<string, JsonElement, Task<(string Text, bool IsError)>> _toolHandler;
    private readonly Func<JsonElement, CancellationToken, Task<(string Decision, string Reason)>>? _approvalHandler;
    private readonly Func<string?>? _authTokenProvider;
    private readonly Func<bool>? _requireAuthTokenProvider;
    private readonly SemaphoreSlim _connectionSlots = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private volatile bool _disposed;

    public static readonly IslandMcpToolSchema[] Tools =
    {
        new("island_notify",
            "在 Windows 灵动岛顶部弹出一条精致胶囊提醒（适合任务完成、编译成功、报错提醒等）。",
            """{"type":"object","properties":{"title":{"type":"string","description":"主标题（简洁，如 任务已完成）"},"subtitle":{"type":"string","description":"副标题详情"},"accent":{"type":"string","enum":["blue","green","amber","red","purple"],"description":"强调色，默认 blue"},"duration_sec":{"type":"number","description":"停留秒数（2-10，默认 3.5）"},"silent_if_foreground":{"type":"boolean","description":"若来源应用当前已在前台，是否静默跳过弹窗"},"source_app":{"type":"string","description":"来源进程名提示（如 Antigravity）"}},"required":["title"]}"""),

        new("island_request_approval",
            "在 Windows 灵动岛顶部弹出交互式权限确认胶囊（允许/拒绝），阻塞等待用户点击决策并返回结果。",
            """{"type":"object","properties":{"title":{"type":"string","description":"审批标题"},"detail":{"type":"string","description":"待确认的命令或操作详情"},"source":{"type":"string","description":"来源应用名，如 Antigravity"},"timeout_sec":{"type":"number","description":"等待秒数（10-60，默认 45）"}},"required":["title","detail"]}"""),

        new("island_live_activity",
            "在 Windows 灵动岛顶部开启、更新或关闭「实时活动胶囊」（适合长任务实时进度展示）。",
            """{"type":"object","properties":{"active":{"type":"boolean","description":"true 显示/更新胶囊，false 关闭胶囊恢复常态"},"title":{"type":"string","description":"活动标题，如 Antigravity 正在构建"},"status":{"type":"string","description":"实时状态，如 步骤 2/4 · 编译中"}},"required":["active"]}"""),

        new("island_open_panel",
            "唤出并打开 Windows 灵动岛的指定功能面板。",
            """{"type":"object","properties":{"panel":{"type":"string","enum":["AI","音乐","暂存","控制","消息","天气","设置"],"description":"要打开的面板名称"}},"required":["panel"]}"""),

        new("island_media_control",
            "查询当前正在播放的音乐（网易云/QQ音乐/系统媒体）或控制播放/暂停/切歌。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["status","play_pause","next","previous"],"description":"操作类型"}},"required":["action"]}"""),

        new("island_stage_files",
            "将一个或多个本地文件路径放入灵动岛的「暂存」架，方便用户直接拖到微信/浏览器/文件夹。",
            """{"type":"object","properties":{"paths":{"type":"array","items":{"type":"string"},"description":"本地文件或文件夹绝对路径列表"}},"required":["paths"]}"""),

        new("island_get_status",
            "查询 Windows 灵动岛当前状态（主题模式、正在播放的歌曲、暂存文件数、系统音量、自动隐藏状态）。",
            """{"type":"object","properties":{},"required":[]}"""),

        new("island_set_theme",
            "切换 Windows 灵动岛的外观主题。",
            """{"type":"object","properties":{"theme":{"type":"string","enum":["PureBlack","Win11Acrylic"],"description":"PureBlack=纯黑深邃, Win11Acrylic=Win11 亚克力毛玻璃"}},"required":["theme"]}""")
    };

    public IslandMcpServerService(
        Func<string, JsonElement, Task<(string Text, bool IsError)>> toolHandler,
        Func<JsonElement, CancellationToken, Task<(string Decision, string Reason)>>? approvalHandler = null,
        int port = DefaultPort,
        Func<string?>? authTokenProvider = null,
        Func<bool>? requireAuthTokenProvider = null)
    {
        _toolHandler = toolHandler;
        _approvalHandler = approvalHandler;
        Port = port;
        BoundPort = port;
        _authTokenProvider = authTokenProvider;
        _requireAuthTokenProvider = requireAuthTokenProvider;
    }

    public bool Start()
    {
        if (_disposed || _listener != null) return IsRunning;
        LastError = null;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            App.LogDiag("McpServer.Start", ex.Message);
            return false;
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token);
                if (!_connectionSlots.Wait(0))
                {
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            try
                            {
                                using var s = client.GetStream();
                                await WriteHttpResponseAsync(s, 503, "Service Unavailable", """{"error":"Too many concurrent requests"}""", token);
                            }
                            catch { }
                        }
                    });
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(client, token); }
                    finally { _connectionSlots.Release(); }
                }, token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { App.LogDiag("McpServer.Accept", ex.Message); }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            using var stream = client.GetStream();
            var parse = await ReadHttpRequestAsync(stream, token);
            if (parse.ErrorStatusCode.HasValue)
            {
                try
                {
                    await WriteHttpResponseAsync(stream, parse.ErrorStatusCode.Value, parse.ErrorReason ?? "Bad Request",
                        JsonSerializer.Serialize(new { error = parse.ErrorMessage ?? "Invalid HTTP request" }), token);
                }
                catch { }
                return;
            }
            if (parse.Request == null) return;
            var req = parse.Request;

            // 1. Strict Host validation (prevents DNS Rebinding)
            if (!IsAllowedHostHeader(req.Host, BoundPort))
            {
                await WriteHttpResponseAsync(stream, 403, "Forbidden", """{"error":"Invalid Host header"}""", token);
                return;
            }

            // 2. Reject any browser Origin header (blocks cross-origin fetch/CSRF from webpages)
            if (!string.IsNullOrWhiteSpace(req.Origin))
            {
                await WriteHttpResponseAsync(stream, 403, "Forbidden", """{"error":"Cross-origin requests are not allowed"}""", token);
                return;
            }

            string path = req.Path.Split('?')[0].TrimEnd('/');
            if (req.Method == "OPTIONS")
            {
                await WriteHttpResponseAsync(stream, 204, "No Content", "", token, extraHeaders: "Allow: POST, GET, DELETE, OPTIONS\r\n");
                return;
            }

            if (path == "/health")
            {
                if (req.Method != "GET")
                {
                    await WriteHttpResponseAsync(stream, 405, "Method Not Allowed", "", token, extraHeaders: "Allow: GET\r\n");
                    return;
                }
                string healthJson = JsonSerializer.Serialize(new
                {
                    status = "ok",
                    server = "windows-island",
                    authRequired = IsAuthRequired
                });
                await WriteHttpResponseAsync(stream, 200, "OK", healthJson, token);
                return;
            }

            // 3. Bearer Token verification (when enabled) for /mcp and /api/approval
            if (IsAuthRequired)
            {
                string? expectedToken = _authTokenProvider?.Invoke();
                if (!VerifyBearerToken(req.Authorization, expectedToken))
                {
                    await WriteHttpResponseAsync(stream, 401, "Unauthorized", """{"error":"Missing or invalid Bearer token"}""",
                        token, extraHeaders: "WWW-Authenticate: Bearer realm=\"windows-island\"\r\n");
                    return;
                }
            }

            if (string.Equals(path, "/api/approval", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Method != "POST")
                {
                    await WriteHttpResponseAsync(stream, 405, "Method Not Allowed", "", token, extraHeaders: "Allow: POST\r\n");
                    return;
                }
                if (!IsJsonContentType(req.ContentType))
                {
                    await WriteHttpResponseAsync(stream, 415, "Unsupported Media Type", """{"error":"Content-Type must be application/json"}""", token);
                    return;
                }
                if (_approvalHandler == null)
                {
                    await WriteHttpResponseAsync(stream, 200, "OK", """{"decision":"fallback","reason":"approval handler unavailable"}""", token);
                    return;
                }
                try
                {
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
                    var (decision, reason) = await _approvalHandler(doc.RootElement.Clone(), token);
                    string respJson = JsonSerializer.Serialize(new { decision, reason });
                    await WriteHttpResponseAsync(stream, 200, "OK", respJson, token);
                }
                catch (JsonException)
                {
                    await WriteHttpResponseAsync(stream, 400, "Bad Request", """{"decision":"fallback","reason":"invalid_json"}""", token);
                }
                catch (Exception ex)
                {
                    App.LogDiag("McpServer.Approval", ex.Message);
                    await WriteHttpResponseAsync(stream, 200, "OK", """{"decision":"fallback","reason":"approval_error"}""", token);
                }
                return;
            }

            if (!string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpResponseAsync(stream, 404, "Not Found", """{"error":"Not Found"}""", token);
                return;
            }

            if (req.Method == "GET")
            {
                await WriteHttpResponseAsync(stream, 405, "Method Not Allowed", "", token, extraHeaders: "Allow: POST, DELETE, OPTIONS\r\n");
                return;
            }

            if (req.Method == "DELETE")
            {
                await WriteHttpResponseAsync(stream, 200, "OK", """{"closed":true}""", token);
                return;
            }

            if (req.Method != "POST")
            {
                await WriteHttpResponseAsync(stream, 405, "Method Not Allowed", "", token, extraHeaders: "Allow: POST, DELETE, OPTIONS\r\n");
                return;
            }

            if (!IsJsonContentType(req.ContentType))
            {
                await WriteHttpResponseAsync(stream, 415, "Unsupported Media Type", """{"error":"Content-Type must be application/json"}""", token);
                return;
            }

            var (statusCode, statusText, responseBody, sessionHeader) = await HandleJsonRpcAsync(req.Body);
            await WriteHttpResponseAsync(stream, statusCode, statusText, responseBody, token, sessionHeader);
        }
    }

    public static bool IsAllowedHostHeader(string? hostHeader, int boundPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader)) return false;
        string h = hostHeader.Trim();
        return h.Equals($"127.0.0.1:{boundPort}", StringComparison.OrdinalIgnoreCase) ||
               h.Equals($"localhost:{boundPort}", StringComparison.OrdinalIgnoreCase) ||
               h.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               h.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return false;
        string mediaType = contentType.Split(';', 2)[0].Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/json-rpc", StringComparison.OrdinalIgnoreCase);
    }

    public static bool VerifyBearerToken(string? authHeader, string? expectedToken)
    {
        if (string.IsNullOrWhiteSpace(authHeader) || string.IsNullOrWhiteSpace(expectedToken))
            return false;
        const string prefix = "Bearer ";
        if (!authHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        string supplied = authHeader[prefix.Length..].Trim();
        byte[] a = Encoding.UTF8.GetBytes(supplied);
        byte[] b = Encoding.UTF8.GetBytes(expectedToken);
        try
        {
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(a);
            CryptographicOperations.ZeroMemory(b);
        }
    }

    private async Task<(int StatusCode, string StatusText, string Body, string? ExtraHeaders)> HandleJsonRpcAsync(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (400, "Bad Request", BuildRpcError(null, -32700, "Empty request body"), null);

        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch { return (400, "Bad Request", BuildRpcError(null, -32700, "Invalid JSON payload"), null); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (400, "Bad Request", BuildRpcError(null, -32600, "JSON-RPC payload must be an object"), null);

            bool hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null && idEl.ValueKind != JsonValueKind.Undefined;
            string? idRaw = hasId ? idEl.GetRawText() : null;
            string method = root.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";

            // Notifications (no id) return 202 Accepted per MCP Streamable HTTP spec
            if (!hasId || method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
                return (202, "Accepted", "", null);

            switch (method)
            {
                case "initialize":
                {
                    string requestedProto = "2025-03-26";
                    if (root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object &&
                        p.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
                    {
                        string v = pv.GetString() ?? "";
                        if (!string.IsNullOrEmpty(v)) requestedProto = v;
                    }
                    string sessionId = Guid.NewGuid().ToString("N");
                    var result = new
                    {
                        protocolVersion = requestedProto,
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "windows-island", version = "5.0.0" }
                    };
                    return (200, "OK", BuildRpcResult(idRaw!, result), $"Mcp-Session-Id: {sessionId}\r\n");
                }

                case "ping":
                    return (200, "OK", BuildRpcResult(idRaw!, new { }), null);

                case "tools/list":
                {
                    var list = new List<object>(Tools.Length);
                    foreach (var t in Tools)
                    {
                        var schema = JsonSerializer.Deserialize<JsonElement>(t.InputSchemaJson);
                        list.Add(new { name = t.Name, description = t.Description, inputSchema = schema });
                    }
                    return (200, "OK", BuildRpcResult(idRaw!, new { tools = list }), null);
                }

                case "tools/call":
                {
                    if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object ||
                        !p.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                        return (200, "OK", BuildRpcError(idRaw, -32602, "Missing tool name"), null);

                    string toolName = nameEl.GetString() ?? "";
                    JsonElement args = p.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                        ? aEl.Clone()
                        : JsonSerializer.Deserialize<JsonElement>("{}");

                    try
                    {
                        var (text, isErr) = await _toolHandler(toolName, args);
                        var resObj = new
                        {
                            content = new[] { new { type = "text", text } },
                            isError = isErr
                        };
                        return (200, "OK", BuildRpcResult(idRaw!, resObj), null);
                    }
                    catch (Exception ex)
                    {
                        App.LogDiag($"McpServer.Tool:{toolName}", ex.Message);
                        var resObj = new
                        {
                            content = new[] { new { type = "text", text = "工具执行异常，请查看诊断日志" } },
                            isError = true
                        };
                        return (200, "OK", BuildRpcResult(idRaw!, resObj), null);
                    }
                }

                default:
                    return (200, "OK", BuildRpcError(idRaw, -32601, $"Method not found: {method}"), null);
            }
        }
    }

    private static string BuildRpcResult(string idRaw, object result)
        => $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{JsonSerializer.Serialize(result)}}}";

    private static string BuildRpcError(string? idRaw, int code, string message)
        => $"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw ?? "null"},\"error\":{{\"code\":{code},\"message\":{JsonSerializer.Serialize(message)}}}}}";

    private sealed record ParsedHttpRequest(
        string Method,
        string Path,
        string Host,
        string Origin,
        string ContentType,
        string Authorization,
        string Body);

    private sealed record HttpParseResult(
        ParsedHttpRequest? Request,
        int? ErrorStatusCode = null,
        string? ErrorReason = null,
        string? ErrorMessage = null);

    private static async Task<HttpParseResult> ReadHttpRequestAsync(Stream stream, CancellationToken token)
    {
        var raw = new MemoryStream();
        byte[] buf = new byte[4096];
        int headerEnd = -1;

        using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            headerCts.CancelAfter(HeaderReadTimeout);
            try
            {
                while (headerEnd < 0)
                {
                    if (raw.Length >= MaxHeaderBytes)
                        return new HttpParseResult(null, 431, "Request Header Fields Too Large", "Headers exceed limit");

                    int maxRead = Math.Min(buf.Length, MaxHeaderBytes - (int)raw.Length + 1);
                    int n = await stream.ReadAsync(buf.AsMemory(0, maxRead), headerCts.Token);
                    if (n <= 0) return new HttpParseResult(null);
                    raw.Write(buf, 0, n);
                    headerEnd = FindHeaderEnd(raw.GetBuffer(), (int)raw.Length);
                    if (headerEnd < 0 && raw.Length > MaxHeaderBytes)
                        return new HttpParseResult(null, 431, "Request Header Fields Too Large", "Headers exceed limit");
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return new HttpParseResult(null, 408, "Request Timeout", "Header read timed out");
            }
        }

        string headerText = Encoding.ASCII.GetString(raw.GetBuffer(), 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return new HttpParseResult(null, 400, "Bad Request", "Malformed request line");

        string[] reqLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (reqLine.Length < 3 || !reqLine[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            return new HttpParseResult(null, 400, "Bad Request", "Malformed HTTP request line");
        string method = reqLine[0].ToUpperInvariant();
        string path = reqLine[1];

        string host = "";
        string origin = "";
        string contentType = "";
        string authorization = "";
        int? contentLength = null;
        bool isChunked = false;
        bool hasTransferEncoding = false;

        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) return new HttpParseResult(null, 400, "Bad Request", "Malformed header");
            string k = lines[i][..colon].Trim();
            string v = lines[i][(colon + 1)..].Trim();

            if (k.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(host))
                    return new HttpParseResult(null, 400, "Bad Request", "Duplicate Host header");
                host = v;
            }
            else if (k.Equals("Origin", StringComparison.OrdinalIgnoreCase))
            {
                origin = v;
            }
            else if (k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                contentType = v;
            }
            else if (k.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                authorization = v;
            }
            else if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int parsedLen) || parsedLen < 0)
                    return new HttpParseResult(null, 400, "Bad Request", "Invalid Content-Length");
                if (contentLength.HasValue && contentLength.Value != parsedLen)
                    return new HttpParseResult(null, 400, "Bad Request", "Conflicting Content-Length headers");
                contentLength = parsedLen;
            }
            else if (k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                hasTransferEncoding = true;
                if (v.Equals("chunked", StringComparison.OrdinalIgnoreCase))
                    isChunked = true;
                else
                    return new HttpParseResult(null, 400, "Bad Request", "Unsupported Transfer-Encoding");
            }
        }

        if (hasTransferEncoding && contentLength.HasValue)
            return new HttpParseResult(null, 400, "Bad Request", "Cannot combine Transfer-Encoding and Content-Length");

        if (contentLength.HasValue && contentLength.Value > MaxBodyBytes)
            return new HttpParseResult(null, 413, "Payload Too Large", $"Request body exceeds {MaxBodyBytes} bytes");

        int bodyStart = headerEnd + 4;
        int initialBodyBytes = Math.Max(0, (int)raw.Length - bodyStart);

        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        bodyCts.CancelAfter(BodyReadTimeout);

        try
        {
            if (isChunked)
            {
                var (ok, decoded, errCode, errReason, errMsg) = await ReadChunkedBodyAsync(
                    stream, raw.GetBuffer(), bodyStart, initialBodyBytes, MaxBodyBytes, bodyCts.Token);
                if (!ok) return new HttpParseResult(null, errCode, errReason, errMsg);
                return new HttpParseResult(new ParsedHttpRequest(method, path, host, origin, contentType, authorization, decoded));
            }

            int expectedLen = contentLength ?? 0;
            if (expectedLen == 0)
            {
                return new HttpParseResult(new ParsedHttpRequest(method, path, host, origin, contentType, authorization, ""));
            }

            if (initialBodyBytes > expectedLen)
                initialBodyBytes = expectedLen;

            var bodyMs = new MemoryStream(expectedLen);
            if (initialBodyBytes > 0)
                bodyMs.Write(raw.GetBuffer(), bodyStart, initialBodyBytes);

            while (bodyMs.Length < expectedLen)
            {
                int toRead = Math.Min(buf.Length, expectedLen - (int)bodyMs.Length);
                int n = await stream.ReadAsync(buf.AsMemory(0, toRead), bodyCts.Token);
                if (n <= 0)
                    return new HttpParseResult(null, 400, "Bad Request", "Incomplete request body");
                bodyMs.Write(buf, 0, n);
            }

            string body = Encoding.UTF8.GetString(bodyMs.GetBuffer(), 0, (int)bodyMs.Length);
            return new HttpParseResult(new ParsedHttpRequest(method, path, host, origin, contentType, authorization, body));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new HttpParseResult(null, 408, "Request Timeout", "Body read timed out");
        }
    }

    private static async Task<(bool Ok, string Body, int ErrorCode, string ErrorReason, string ErrorMessage)> ReadChunkedBodyAsync(
        Stream stream, byte[] initialBuf, int offset, int count, int maxBytes, CancellationToken ct)
    {
        var pending = new List<byte>(Math.Max(count, 256));
        for (int i = 0; i < count; i++) pending.Add(initialBuf[offset + i]);

        int cursor = 0;
        byte[] readBuf = new byte[4096];
        var decoded = new MemoryStream();

        async Task<bool> FillMoreAsync()
        {
            if (cursor > 0 && cursor == pending.Count)
            {
                pending.Clear();
                cursor = 0;
            }
            else if (cursor > 4096)
            {
                pending.RemoveRange(0, cursor);
                cursor = 0;
            }

            int n = await stream.ReadAsync(readBuf, ct);
            if (n <= 0) return false;
            for (int i = 0; i < n; i++) pending.Add(readBuf[i]);
            return true;
        }

        async Task<string?> ReadLineAsync()
        {
            while (true)
            {
                for (int i = cursor; i <= pending.Count - 2; i++)
                {
                    if (pending[i] == '\r' && pending[i + 1] == '\n')
                    {
                        byte[] lineBytes = new byte[i - cursor];
                        pending.CopyTo(cursor, lineBytes, 0, lineBytes.Length);
                        cursor = i + 2;
                        return Encoding.ASCII.GetString(lineBytes);
                    }
                }
                if (pending.Count - cursor > 1024) return null;
                if (!await FillMoreAsync()) return null;
            }
        }

        while (true)
        {
            string? sizeLine = await ReadLineAsync();
            if (sizeLine == null)
                return (false, "", 400, "Bad Request", "Malformed chunked stream");

            string hex = sizeLine.Split(';', 2)[0].Trim();
            if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int chunkSize) || chunkSize < 0)
                return (false, "", 400, "Bad Request", "Invalid chunk size");

            if (chunkSize == 0)
            {
                // Consume optional trailer lines up to terminating empty CRLF
                while (true)
                {
                    string? trailer = await ReadLineAsync();
                    if (trailer == null) return (false, "", 400, "Bad Request", "Unterminated chunked trailer");
                    if (trailer.Length == 0) break;
                }
                return (true, Encoding.UTF8.GetString(decoded.GetBuffer(), 0, (int)decoded.Length), 0, "", "");
            }

            if (decoded.Length + chunkSize > maxBytes)
                return (false, "", 413, "Payload Too Large", $"Chunked body exceeds {maxBytes} bytes");

            while (pending.Count - cursor < chunkSize + 2)
            {
                if (!await FillMoreAsync())
                    return (false, "", 400, "Bad Request", "Truncated chunk data");
            }

            byte[] chunkData = new byte[chunkSize];
            pending.CopyTo(cursor, chunkData, 0, chunkSize);
            cursor += chunkSize;
            if (pending[cursor] != '\r' || pending[cursor + 1] != '\n')
                return (false, "", 400, "Bad Request", "Missing CRLF after chunk data");
            cursor += 2;
            decoded.Write(chunkData, 0, chunkData.Length);
        }
    }

    private static int FindHeaderEnd(byte[] data, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteHttpResponseAsync(
        Stream stream, int code, string reason, string body, CancellationToken ct, string? extraHeaders = null)
    {
        byte[] bodyBytes = string.IsNullOrEmpty(body) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {reason}\r\n");
        if (bodyBytes.Length > 0)
            sb.Append("Content-Type: application/json; charset=utf-8\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        if (!string.IsNullOrEmpty(extraHeaders))
            sb.Append(extraHeaders);
        sb.Append("\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(TimeSpan.FromSeconds(10));
        await stream.WriteAsync(headerBytes, writeCts.Token);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, writeCts.Token);
        await stream.FlushAsync(writeCts.Token);
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
        _connectionSlots.Dispose();
    }
}
