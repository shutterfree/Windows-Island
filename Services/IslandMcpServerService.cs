using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

public sealed record IslandMcpToolSchema(string Name, string Description, string InputSchemaJson);

/// <summary>
/// Lightweight, zero-dependency local MCP Streamable HTTP (2025-03-26) Server built on TcpListener (IPAddress.Loopback).
/// Works without Administrator / netsh URLACL on every Windows 10/11 machine, 0% idle CPU.
/// Exposes Windows-Island controls & live capsules to Antigravity, Cursor, Claude, and Codex at http://127.0.0.1:47825/mcp.
/// </summary>
public sealed class IslandMcpServerService : IDisposable
{
    public const int DefaultPort = 47825;
    public string EndpointUrl => $"http://127.0.0.1:{Port}/mcp";
    public int Port { get; }
    public bool IsRunning => _listener != null && !_disposed;
    public string? LastError { get; private set; }

    private readonly Func<string, JsonElement, Task<(string Text, bool IsError)>> _toolHandler;
    private readonly Func<JsonElement, CancellationToken, Task<(string Decision, string Reason)>>? _approvalHandler;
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
            """{"type":"object","properties":{"panel":{"type":"string","enum":["AI","音乐","暂存","控制","消息","应用","天气","设置"],"description":"要打开的面板名称"}},"required":["panel"]}"""),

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
        int port = DefaultPort)
    {
        _toolHandler = toolHandler;
        _approvalHandler = approvalHandler;
        Port = port;
    }

    public bool Start()
    {
        if (_disposed || _listener != null) return IsRunning;
        LastError = null;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            _listener = listener;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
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
                _ = Task.Run(() => HandleClientAsync(client, token), token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            client.ReceiveTimeout = 10000;
            client.SendTimeout = 10000;
            using var stream = client.GetStream();

            var req = await ReadHttpRequestAsync(stream, token);
            if (req == null) return;

            string path = req.Path.Split('?')[0].TrimEnd('/');
            if (req.Method == "OPTIONS")
            {
                await WriteHttpResponseAsync(stream, 204, "No Content", "", extraHeaders: "Allow: POST, GET, DELETE, OPTIONS\r\n");
                return;
            }

            if (path == "/health")
            {
                await WriteHttpResponseAsync(stream, 200, "OK", """{"status":"ok","server":"windows-island","mcp":"/mcp","approval":"/api/approval"}""");
                return;
            }

            if (string.Equals(path, "/api/approval", StringComparison.OrdinalIgnoreCase) && req.Method == "POST")
            {
                if (_approvalHandler == null)
                {
                    await WriteHttpResponseAsync(stream, 200, "OK", """{"decision":"fallback","reason":"approval handler unavailable"}""");
                    return;
                }
                client.ReceiveTimeout = 65000;
                client.SendTimeout = 65000;
                try
                {
                    using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(req.Body) ? "{}" : req.Body);
                    var (decision, reason) = await _approvalHandler(doc.RootElement.Clone(), token);
                    string respJson = JsonSerializer.Serialize(new { decision, reason });
                    await WriteHttpResponseAsync(stream, 200, "OK", respJson);
                }
                catch (Exception ex)
                {
                    string errJson = JsonSerializer.Serialize(new { decision = "fallback", reason = ex.Message });
                    await WriteHttpResponseAsync(stream, 200, "OK", errJson);
                }
                return;
            }

            if (!string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpResponseAsync(stream, 404, "Not Found", """{"error":"Use POST /mcp for MCP Streamable HTTP"}""");
                return;
            }

            if (req.Method == "GET")
            {
                // Valid Streamable HTTP stateless server response when server-initiated SSE stream is not offered
                await WriteHttpResponseAsync(stream, 405, "Method Not Allowed", "", extraHeaders: "Allow: POST, DELETE, OPTIONS\r\n");
                return;
            }

            if (req.Method == "DELETE")
            {
                await WriteHttpResponseAsync(stream, 200, "OK", """{"closed":true}""");
                return;
            }

            if (req.Method != "POST")
            {
                await WriteHttpResponseAsync(stream, 405, "Method Not Allowed", "");
                return;
            }

            var (statusCode, statusText, responseBody, sessionHeader) = await HandleJsonRpcAsync(req.Body);
            await WriteHttpResponseAsync(stream, statusCode, statusText, responseBody, sessionHeader);
        }
    }

    private async Task<(int StatusCode, string StatusText, string Body, string? ExtraHeaders)> HandleJsonRpcAsync(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return (400, "Bad Request", BuildRpcError(null, -32700, "Empty request body"), null);

        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (Exception ex) { return (400, "Bad Request", BuildRpcError(null, -32700, $"Parse error: {ex.Message}"), null); }

        using (doc)
        {
            var root = doc.RootElement;
            bool hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null && idEl.ValueKind != JsonValueKind.Undefined;
            string? idRaw = hasId ? idEl.GetRawText() : null;
            string method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "" : "";

            // Notifications (no id) return 202 Accepted per MCP Streamable HTTP spec
            if (!hasId || method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
                return (202, "Accepted", "", null);

            switch (method)
            {
                case "initialize":
                {
                    string requestedProto = "2025-03-26";
                    if (root.TryGetProperty("params", out var p) && p.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String)
                    {
                        string v = pv.GetString() ?? "";
                        if (!string.IsNullOrEmpty(v)) requestedProto = v;
                    }
                    string sessionId = Guid.NewGuid().ToString("N");
                    var result = new
                    {
                        protocolVersion = requestedProto,
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "windows-island", version = "4.1.0" }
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
                    if (!root.TryGetProperty("params", out var p) || !p.TryGetProperty("name", out var nameEl))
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
                        var resObj = new
                        {
                            content = new[] { new { type = "text", text = $"工具执行异常：{ex.Message}" } },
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

    private sealed record ParsedHttpRequest(string Method, string Path, string Body);

    private static async Task<ParsedHttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var raw = new MemoryStream();
        byte[] buf = new byte[4096];
        int headerEnd = -1;

        while (headerEnd < 0 && raw.Length < 65536)
        {
            int n = await stream.ReadAsync(buf, token);
            if (n <= 0) return null;
            raw.Write(buf, 0, n);
            headerEnd = FindHeaderEnd(raw.GetBuffer(), (int)raw.Length);
        }
        if (headerEnd < 0) return null;

        string headerText = Encoding.ASCII.GetString(raw.GetBuffer(), 0, headerEnd);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return null;

        string[] reqLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (reqLine.Length < 2) return null;
        string method = reqLine[0].ToUpperInvariant();
        string path = reqLine[1];

        int contentLength = 0;
        bool isChunked = false;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string k = lines[i][..colon].Trim();
            string v = lines[i][(colon + 1)..].Trim();
            if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                int.TryParse(v, out contentLength);
            else if (k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && v.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                isChunked = true;
        }

        int bodyStart = headerEnd + 4;
        var bodyMs = new MemoryStream();
        if ((int)raw.Length > bodyStart)
            bodyMs.Write(raw.GetBuffer(), bodyStart, (int)raw.Length - bodyStart);

        if (isChunked)
        {
            while (!Encoding.ASCII.GetString(bodyMs.GetBuffer(), 0, (int)bodyMs.Length).Contains("0\r\n\r\n"))
            {
                int n = await stream.ReadAsync(buf, token);
                if (n <= 0) break;
                bodyMs.Write(buf, 0, n);
                if (bodyMs.Length > 1024 * 1024) break;
            }
            string decoded = DecodeChunked(bodyMs.ToArray());
            return new ParsedHttpRequest(method, path, decoded);
        }

        while (bodyMs.Length < contentLength && contentLength <= 1024 * 1024)
        {
            int toRead = Math.Min(buf.Length, contentLength - (int)bodyMs.Length);
            int n = await stream.ReadAsync(buf.AsMemory(0, toRead), token);
            if (n <= 0) break;
            bodyMs.Write(buf, 0, n);
        }

        string body = contentLength > 0
            ? Encoding.UTF8.GetString(bodyMs.GetBuffer(), 0, Math.Min((int)bodyMs.Length, contentLength))
            : Encoding.UTF8.GetString(bodyMs.GetBuffer(), 0, (int)bodyMs.Length);
        return new ParsedHttpRequest(method, path, body);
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

    private static string DecodeChunked(byte[] raw)
    {
        var result = new MemoryStream();
        int idx = 0;
        while (idx < raw.Length)
        {
            int lineEnd = -1;
            for (int i = idx; i <= raw.Length - 2; i++)
            {
                if (raw[i] == '\r' && raw[i + 1] == '\n') { lineEnd = i; break; }
            }
            if (lineEnd < 0) break;
            string hex = Encoding.ASCII.GetString(raw, idx, lineEnd - idx).Split(';')[0].Trim();
            if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int chunkSize) || chunkSize <= 0)
                break;
            idx = lineEnd + 2;
            int avail = Math.Min(chunkSize, raw.Length - idx);
            result.Write(raw, idx, avail);
            idx += avail + 2;
        }
        return Encoding.UTF8.GetString(result.ToArray());
    }

    private static async Task WriteHttpResponseAsync(NetworkStream stream, int code, string reason, string body, string? extraHeaders = null)
    {
        byte[] bodyBytes = string.IsNullOrEmpty(body) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {reason}\r\n");
        if (bodyBytes.Length > 0)
            sb.Append("Content-Type: application/json; charset=utf-8\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        sb.Append("Connection: close\r\n");
        if (!string.IsNullOrEmpty(extraHeaders))
            sb.Append(extraHeaders);
        sb.Append("\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes);
        await stream.FlushAsync();
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
