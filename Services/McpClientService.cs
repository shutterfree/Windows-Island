using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

public sealed class McpServerEntry
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("args")]
    public List<string>? Args { get; set; }

    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    [JsonIgnore]
    public bool IsHttp => !string.IsNullOrWhiteSpace(Url);
}

public sealed class McpConfigFile
{
    [JsonPropertyName("mcpServers")]
    public Dictionary<string, McpServerEntry> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record McpServerStatus(string Name, bool Enabled, bool Connected, string Transport, int ToolCount, string? LastError);

/// <summary>
/// Standard Model Context Protocol (MCP) Client supporting both stdio and Streamable HTTP / SSE transports.
/// Compatible with Claude Desktop / Cursor / Antigravity / Muse standard mcp_servers.json format.
/// Lazy-connects enabled servers on demand to keep idle memory and CPU near zero.
/// </summary>
public sealed class McpClientService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

    private readonly string _configPath;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly Dictionary<string, McpConnection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string ServerName, string OriginalToolName, ToolDefinition Def)> _toolIndex = new(StringComparer.OrdinalIgnoreCase);
    private McpConfigFile _config = new();
    private bool _disposed;

    public string ConfigPath => _configPath;

    public static (string Key, string Label, McpServerEntry Entry)[] Presets => new[]
    {
        ("windows-mcp", "CursorTouch Windows-MCP (uvx)", new McpServerEntry { Enabled = true, Command = "uvx", Args = new() { "windows-mcp" } }),
        ("playwright", "Playwright 浏览器 MCP (npx)", new McpServerEntry { Enabled = true, Command = "npx", Args = new() { "-y", "@playwright/mcp@latest" } }),
        ("filesystem", "本地桌面文件 MCP (npx)", new McpServerEntry
        {
            Enabled = true,
            Command = "npx",
            Args = new() { "-y", "@modelcontextprotocol/server-filesystem", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) }
        })
    };

    public McpClientService()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget");
        _configPath = Path.Combine(dir, "mcp_servers.json");
        LoadConfig();
    }

    public void LoadConfig()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var loaded = JsonSerializer.Deserialize<McpConfigFile>(File.ReadAllText(_configPath));
                if (loaded?.McpServers != null)
                {
                    _config = loaded;
                    return;
                }
            }
        }
        catch { }

        _config = new McpConfigFile();
        SaveConfig();
    }

    public void SaveConfig()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            File.WriteAllText(_configPath, JsonSerializer.Serialize(_config, JsonOpts));
        }
        catch { }
    }

    public IReadOnlyDictionary<string, McpServerEntry> GetConfiguredServers() => _config.McpServers;

    public List<McpServerStatus> GetServerStatuses()
    {
        var list = new List<McpServerStatus>();
        foreach (var (name, entry) in _config.McpServers)
        {
            _connections.TryGetValue(name, out var conn);
            list.Add(new McpServerStatus(
                name,
                entry.Enabled,
                conn?.IsConnected == true,
                entry.IsHttp ? "HTTP" : "stdio",
                conn?.Tools.Count ?? 0,
                conn?.LastError));
        }
        return list;
    }

    public void AddOrUpdateServer(string name, McpServerEntry entry)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        _config.McpServers[name.Trim()] = entry;
        SaveConfig();
    }

    public void SetServerEnabled(string name, bool enabled)
    {
        if (_config.McpServers.TryGetValue(name, out var entry))
        {
            entry.Enabled = enabled;
            SaveConfig();
            if (!enabled && _connections.TryGetValue(name, out var conn))
            {
                conn.Dispose();
                _connections.Remove(name);
                RebuildToolIndex();
            }
        }
    }

    public void RemoveServer(string name)
    {
        if (_config.McpServers.Remove(name))
        {
            SaveConfig();
            if (_connections.TryGetValue(name, out var conn))
            {
                conn.Dispose();
                _connections.Remove(name);
                RebuildToolIndex();
            }
        }
    }

    public void OpenConfigInEditor()
    {
        if (!File.Exists(_configPath)) SaveConfig();
        try { Process.Start(new ProcessStartInfo(_configPath) { UseShellExecute = true }); }
        catch
        {
            try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_configPath}\"") { UseShellExecute = true }); } catch { }
        }
    }

    public async Task ReloadAllAsync(CancellationToken token = default)
    {
        await _connectLock.WaitAsync(token);
        try
        {
            foreach (var c in _connections.Values) c.Dispose();
            _connections.Clear();
            _toolIndex.Clear();
            LoadConfig();
        }
        finally
        {
            _connectLock.Release();
        }
        await EnsureConnectedToolsAsync(token);
    }

    public async Task<List<ToolDefinition>> EnsureConnectedToolsAsync(CancellationToken token = default)
    {
        if (_disposed) return new();
        await _connectLock.WaitAsync(token);
        try
        {
            foreach (var (name, entry) in _config.McpServers)
            {
                if (!entry.Enabled) continue;
                if (_connections.TryGetValue(name, out var existing) && existing.IsConnected) continue;

                existing?.Dispose();
                var conn = new McpConnection(name, entry);
                _connections[name] = conn;
                await conn.ConnectAndDiscoverAsync(token);
            }
            RebuildToolIndex();
            return _toolIndex.Values.Select(v => v.Def).ToList();
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public bool HasTool(string prefixedToolName) => _toolIndex.ContainsKey(prefixedToolName);

    public string GetToolFriendlyName(string prefixedToolName)
    {
        if (_toolIndex.TryGetValue(prefixedToolName, out var info))
            return $"MCP [{info.ServerName}] · {info.OriginalToolName}";
        return prefixedToolName;
    }

    public async Task<ToolExecutionResult> CallToolAsync(string prefixedToolName, string argsJson, CancellationToken token)
    {
        if (!_toolIndex.TryGetValue(prefixedToolName, out var info))
            return new ToolExecutionResult($"未找到 MCP 工具：{prefixedToolName}", IsError: true);

        if (!_connections.TryGetValue(info.ServerName, out var conn) || !conn.IsConnected)
            return new ToolExecutionResult($"MCP 服务 [{info.ServerName}] 未连接。", IsError: true);

        return await conn.CallToolAsync(info.OriginalToolName, argsJson, token);
    }

    private void RebuildToolIndex()
    {
        _toolIndex.Clear();
        foreach (var (serverName, conn) in _connections)
        {
            if (!conn.IsConnected) continue;
            string safeServer = SanitizeId(serverName);
            foreach (var t in conn.Tools)
            {
                string prefixed = $"mcp__{safeServer}__{SanitizeId(t.Name)}";
                var def = new ToolDefinition(
                    prefixed,
                    $"[MCP:{serverName}] {t.Description}",
                    t.SchemaJson,
                    ToolRiskLevel.Interactive,
                    $"MCP:{serverName}");
                _toolIndex[prefixed] = (serverName, t.Name, def);
            }
        }
    }

    private static string SanitizeId(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        return sb.Length == 0 ? "srv" : sb.ToString();
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var c in _connections.Values) c.Dispose();
        _connections.Clear();
        _connectLock.Dispose();
    }

    // ==================== Internal Per-Server JSON-RPC 2.0 Connection ====================
    private sealed class McpConnection : IDisposable
    {
        public sealed record DiscoveredTool(string Name, string Description, string SchemaJson);

        private readonly string _name;
        private readonly McpServerEntry _entry;
        private Process? _proc;
        private StreamWriter? _stdin;
        private CancellationTokenSource? _readLoopCts;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private int _nextId;
        private string? _httpSessionId;

        public bool IsConnected { get; private set; }
        public string? LastError { get; private set; }
        public List<DiscoveredTool> Tools { get; } = new();

        public McpConnection(string name, McpServerEntry entry)
        {
            _name = name;
            _entry = entry;
        }

        public async Task ConnectAndDiscoverAsync(CancellationToken token)
        {
            LastError = null;
            Tools.Clear();
            try
            {
                if (!_entry.IsHttp)
                    StartStdioProcess();

                var initParams = new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { },
                    clientInfo = new { name = "Windows-Island", version = "4.0.0" }
                };
                await SendRpcAsync("initialize", initParams, token);
                await SendNotificationAsync("notifications/initialized", token);

                var toolsResp = await SendRpcAsync("tools/list", new { }, token);
                if (toolsResp.TryGetProperty("tools", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        string tName = el.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                        if (string.IsNullOrEmpty(tName)) continue;
                        string desc = el.TryGetProperty("description", out var dp) ? dp.GetString() ?? "" : "";
                        string schema = el.TryGetProperty("inputSchema", out var sp) ? sp.GetRawText() : """{"type":"object","properties":{}}""";
                        Tools.Add(new DiscoveredTool(tName, desc, schema));
                    }
                }
                IsConnected = true;
            }
            catch (Exception ex)
            {
                IsConnected = false;
                LastError = ex.Message.Length > 80 ? ex.Message[..80] + "…" : ex.Message;
            }
        }

        public async Task<ToolExecutionResult> CallToolAsync(string toolName, string argsJson, CancellationToken token)
        {
            try
            {
                object argsObj = string.IsNullOrWhiteSpace(argsJson)
                    ? new Dictionary<string, object>()
                    : JsonSerializer.Deserialize<JsonElement>(argsJson);

                var resp = await SendRpcAsync("tools/call", new { name = toolName, arguments = argsObj }, token);
                bool isErr = resp.TryGetProperty("isError", out var ep) && ep.ValueKind == JsonValueKind.True;

                var sb = new StringBuilder();
                byte[]? imgBytes = null;
                if (resp.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in contentArr.EnumerateArray())
                    {
                        string type = item.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                        if (type == "text" && item.TryGetProperty("text", out var txt))
                        {
                            sb.AppendLine(txt.GetString());
                        }
                        else if (type == "image" && item.TryGetProperty("data", out var imgData))
                        {
                            try { imgBytes = Convert.FromBase64String(imgData.GetString() ?? ""); } catch { }
                            sb.AppendLine("[MCP 返回了一张图片]");
                        }
                    }
                }
                string text = sb.ToString().Trim();
                if (string.IsNullOrEmpty(text)) text = resp.GetRawText();
                if (text.Length > 3500) text = text[..3500] + "…";
                return new ToolExecutionResult(text, imgBytes, isErr);
            }
            catch (Exception ex)
            {
                return new ToolExecutionResult($"MCP [{_name}] 调用失败：{ex.Message}", IsError: true);
            }
        }

        private void StartStdioProcess()
        {
            if (string.IsNullOrWhiteSpace(_entry.Command))
                throw new InvalidOperationException("未配置 command 或 url");

            var psi = new ProcessStartInfo(_entry.Command)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (_entry.Args != null)
            {
                foreach (string a in _entry.Args) psi.ArgumentList.Add(a);
            }
            if (_entry.Env != null)
            {
                foreach (var (k, v) in _entry.Env) psi.Environment[k] = v;
            }

            _proc = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 {_entry.Command}");
            _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            _readLoopCts = new CancellationTokenSource();
            _ = Task.Run(() => StdioReadLoopAsync(_proc.StandardOutput, _readLoopCts.Token));
        }

        private async Task StdioReadLoopAsync(StreamReader reader, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(token);
                    if (line == null) break;
                    line = line.Trim();
                    if (!line.StartsWith('{')) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out int id) &&
                            _pending.TryRemove(id, out var tcs))
                        {
                            if (root.TryGetProperty("error", out var err))
                                tcs.TrySetException(new InvalidOperationException(err.GetRawText()));
                            else if (root.TryGetProperty("result", out var res))
                                tcs.TrySetResult(res.Clone());
                            else
                                tcs.TrySetResult(root.Clone());
                        }
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                IsConnected = false;
                foreach (var kv in _pending)
                    kv.Value.TrySetException(new IOException("MCP stdio 连接已断开"));
                _pending.Clear();
            }
        }

        private async Task<JsonElement> SendRpcAsync(string method, object paramObj, CancellationToken token)
        {
            int id = Interlocked.Increment(ref _nextId);
            string payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = paramObj });

            if (_entry.IsHttp)
                return await SendHttpRpcAsync(payload, token);

            if (_stdin == null) throw new InvalidOperationException("stdio 未连接");
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            using var reg = token.Register(() => tcs.TrySetCanceled(token));
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            using var tReg = timeoutCts.Token.Register(() => tcs.TrySetException(new TimeoutException($"MCP {_name} 响应超时")));

            await _stdin.WriteLineAsync(payload);
            return await tcs.Task;
        }

        private async Task SendNotificationAsync(string method, CancellationToken token)
        {
            string payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", method });
            if (_entry.IsHttp)
            {
                try { await SendHttpRpcAsync(payload, token, expectResult: false); } catch { }
            }
            else if (_stdin != null)
            {
                await _stdin.WriteLineAsync(payload);
            }
        }

        private async Task<JsonElement> SendHttpRpcAsync(string payload, CancellationToken token, bool expectResult = true)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _entry.Url!)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
            if (!string.IsNullOrEmpty(_httpSessionId))
                req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _httpSessionId);
            if (_entry.Headers != null)
            {
                foreach (var (k, v) in _entry.Headers)
                    req.Headers.TryAddWithoutValidation(k, v);
            }

            using var resp = await SharedHttp.SendAsync(req, token);
            if (resp.Headers.TryGetValues("Mcp-Session-Id", out var sVals))
                _httpSessionId = sVals.FirstOrDefault();

            string body = await resp.Content.ReadAsStringAsync(token);
            if (!expectResult) return default;
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {(body.Length > 120 ? body[..120] : body)}");

            // Handle both plain JSON and SSE ("data: {...}") Streamable HTTP responses
            string jsonLine = body.Trim();
            if (!jsonLine.StartsWith('{'))
            {
                foreach (string ln in body.Split('\n'))
                {
                    string t = ln.Trim();
                    if (t.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        string d = t[5..].Trim();
                        if (d.StartsWith('{')) { jsonLine = d; break; }
                    }
                }
            }

            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
                throw new InvalidOperationException(err.GetRawText());
            return root.TryGetProperty("result", out var res) ? res.Clone() : root.Clone();
        }

        public void Dispose()
        {
            IsConnected = false;
            try { _readLoopCts?.Cancel(); } catch { }
            try { _stdin?.Dispose(); } catch { }
            try
            {
                if (_proc != null && !_proc.HasExited) _proc.Kill(entireProcessTree: true);
                _proc?.Dispose();
            }
            catch { }
        }
    }
}
