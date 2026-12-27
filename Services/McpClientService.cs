using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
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
/// Hardened in v4.4:
/// - Concurrent stderr draining to bounded ring buffer (eliminates 4KB pipe buffer deadlocks).
/// - Deterministic <= 60 char ASCII tool names with short hash (fixes CJK collisions & OpenAI/DeepSeek 64-char limit).
/// - Thread-safe connection/tool registry + transparent DPAPI protection for secret Env/Header values.
/// - Atomic config writes + guaranteed process tree cleanup.
/// </summary>
public sealed class McpClientService : IDisposable
{
    private const string DpapiPrefix = "dpapi:";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

    private readonly string _configPath;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly object _stateLock = new();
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
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget", "mcp_servers.json"))
    {
    }

    public McpClientService(string configPath)
    {
        _configPath = configPath;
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
                    bool migratedPlainSecret = false;
                    foreach (var entry in loaded.McpServers.Values)
                    {
                        migratedPlainSecret |= DecryptSecretDictionary(entry.Env);
                        migratedPlainSecret |= DecryptSecretDictionary(entry.Headers);
                    }
                    lock (_stateLock)
                    {
                        _config = loaded;
                    }
                    if (migratedPlainSecret) SaveConfig();
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            App.LogDiag("McpClient.LoadConfig", ex.Message);
        }

        lock (_stateLock)
        {
            _config = new McpConfigFile();
        }
        SaveConfig();
    }

    public void SaveConfig()
    {
        try
        {
            McpConfigFile diskSnapshot;
            lock (_stateLock)
            {
                diskSnapshot = new McpConfigFile();
                foreach (var (name, entry) in _config.McpServers)
                {
                    diskSnapshot.McpServers[name] = new McpServerEntry
                    {
                        Enabled = entry.Enabled,
                        Command = entry.Command,
                        Args = entry.Args != null ? new List<string>(entry.Args) : null,
                        Env = EncryptSecretDictionary(entry.Env),
                        Url = entry.Url,
                        Headers = EncryptSecretDictionary(entry.Headers)
                    };
                }
            }

            string dir = Path.GetDirectoryName(_configPath)!;
            Directory.CreateDirectory(dir);
            string tmp = _configPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(diskSnapshot, JsonOpts), new UTF8Encoding(false));
            ConfigService.TryRestrictFileAclToCurrentUser(tmp);
            File.Move(tmp, _configPath, overwrite: true);
            ConfigService.TryRestrictFileAclToCurrentUser(_configPath);
        }
        catch (Exception ex)
        {
            App.LogDiag("McpClient.SaveConfig", ex.Message);
        }
    }

    private static bool IsSensitiveKey(string key)
    {
        return key.Contains("KEY", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("AUTH", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("PASS", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("COOKIE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool DecryptSecretDictionary(Dictionary<string, string>? dict)
    {
        if (dict == null || dict.Count == 0) return false;
        bool foundPlainSecret = false;
        foreach (string key in dict.Keys.ToList())
        {
            string val = dict[key] ?? "";
            if (val.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                dict[key] = ConfigService.UnprotectSecret(val[DpapiPrefix.Length..]);
            }
            else if (IsSensitiveKey(key) && !string.IsNullOrWhiteSpace(val))
            {
                foundPlainSecret = true;
            }
        }
        return foundPlainSecret;
    }

    private static Dictionary<string, string>? EncryptSecretDictionary(Dictionary<string, string>? source)
    {
        if (source == null) return null;
        var clone = new Dictionary<string, string>(source.Count, StringComparer.Ordinal);
        foreach (var (k, v) in source)
        {
            if (IsSensitiveKey(k) && !string.IsNullOrWhiteSpace(v) && !v.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                string enc = ConfigService.ProtectSecret(v);
                clone[k] = string.IsNullOrEmpty(enc) ? v : DpapiPrefix + enc;
            }
            else
            {
                clone[k] = v;
            }
        }
        return clone;
    }

    public IReadOnlyDictionary<string, McpServerEntry> GetConfiguredServers()
    {
        lock (_stateLock)
            return new Dictionary<string, McpServerEntry>(_config.McpServers, StringComparer.OrdinalIgnoreCase);
    }

    public List<McpServerStatus> GetServerStatuses()
    {
        lock (_stateLock)
        {
            var list = new List<McpServerStatus>(_config.McpServers.Count);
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
    }

    public void AddOrUpdateServer(string name, McpServerEntry entry)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_stateLock)
            _config.McpServers[name.Trim()] = entry;
        SaveConfig();
    }

    public void SetServerEnabled(string name, bool enabled)
    {
        McpConnection? toDispose = null;
        bool changed = false;
        lock (_stateLock)
        {
            if (_config.McpServers.TryGetValue(name, out var entry))
            {
                entry.Enabled = enabled;
                changed = true;
                if (!enabled && _connections.TryGetValue(name, out var conn))
                {
                    toDispose = conn;
                    _connections.Remove(name);
                    RebuildToolIndexLocked();
                }
            }
        }
        toDispose?.Dispose();
        if (changed) SaveConfig();
    }

    public void RemoveServer(string name)
    {
        McpConnection? toDispose = null;
        bool removed;
        lock (_stateLock)
        {
            removed = _config.McpServers.Remove(name);
            if (removed && _connections.TryGetValue(name, out var conn))
            {
                toDispose = conn;
                _connections.Remove(name);
                RebuildToolIndexLocked();
            }
        }
        toDispose?.Dispose();
        if (removed) SaveConfig();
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
            List<McpConnection> oldConns;
            lock (_stateLock)
            {
                oldConns = _connections.Values.ToList();
                _connections.Clear();
                _toolIndex.Clear();
            }
            foreach (var c in oldConns) c.Dispose();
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
            List<(string Name, McpServerEntry Entry)> targets;
            lock (_stateLock)
                targets = _config.McpServers.Where(kv => kv.Value.Enabled).Select(kv => (kv.Key, kv.Value)).ToList();

            foreach (var (name, entry) in targets)
            {
                McpConnection? existing;
                lock (_stateLock)
                    _connections.TryGetValue(name, out existing);

                if (existing != null && existing.IsConnected) continue;

                existing?.Dispose();
                var conn = new McpConnection(name, entry);
                await conn.ConnectAndDiscoverAsync(token);
                lock (_stateLock)
                    _connections[name] = conn;
            }

            lock (_stateLock)
            {
                RebuildToolIndexLocked();
                return _toolIndex.Values.Select(v => v.Def).ToList();
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public bool HasTool(string prefixedToolName)
    {
        lock (_stateLock) return _toolIndex.ContainsKey(prefixedToolName);
    }

    public string GetToolFriendlyName(string prefixedToolName)
    {
        lock (_stateLock)
        {
            if (_toolIndex.TryGetValue(prefixedToolName, out var info))
                return $"MCP [{info.ServerName}] · {info.OriginalToolName}";
        }
        return prefixedToolName;
    }

    public async Task<ToolExecutionResult> CallToolAsync(string prefixedToolName, string argsJson, CancellationToken token)
    {
        string serverName;
        string originalToolName;
        McpConnection? conn;
        lock (_stateLock)
        {
            if (!_toolIndex.TryGetValue(prefixedToolName, out var info))
                return new ToolExecutionResult($"未找到 MCP 工具：{prefixedToolName}", IsError: true);

            serverName = info.ServerName;
            originalToolName = info.OriginalToolName;
            _connections.TryGetValue(serverName, out conn);
        }

        if (conn == null || !conn.IsConnected)
            return new ToolExecutionResult($"MCP 服务 [{serverName}] 未连接，请在「设置 → AI · MCP」中重载。", IsError: true);

        return await conn.CallToolAsync(originalToolName, argsJson, token);
    }

    private void RebuildToolIndexLocked()
    {
        _toolIndex.Clear();
        foreach (var (serverName, conn) in _connections)
        {
            if (!conn.IsConnected) continue;
            foreach (var t in conn.Tools)
            {
                string prefixed = BuildSafeToolName(serverName, t.Name);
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

    /// <summary>
    /// Builds a deterministic OpenAI/DeepSeek-compliant tool identifier (&lt;= 60 chars, ASCII [a-zA-Z0-9_-])
    /// with an 8-char SHA256 suffix so non-ASCII / long names never collide or trigger HTTP 400.
    /// </summary>
    public static string BuildSafeToolName(string serverName, string toolName)
    {
        string safeSrv = SanitizeAsciiSlug(serverName, 14, "srv");
        string safeTool = SanitizeAsciiSlug(toolName, 26, "tool");
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{serverName}\u001f{toolName}"));
        string shortHash = Convert.ToHexString(hash)[..8].ToLowerInvariant();
        string full = $"mcp__{safeSrv}_{shortHash}__{safeTool}";
        return full.Length <= 60 ? full : full[..60];
    }

    private static string SanitizeAsciiSlug(string raw, int maxLen, string fallback)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        bool lastUnderscore = false;
        foreach (char c in raw ?? "")
        {
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-')
            {
                sb.Append(c);
                lastUnderscore = false;
            }
            else if (!lastUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
            if (sb.Length >= maxLen) break;
        }
        string slug = sb.ToString().Trim('_');
        return slug.Length == 0 ? fallback : slug;
    }

    public void Dispose()
    {
        _disposed = true;
        List<McpConnection> conns;
        lock (_stateLock)
        {
            conns = _connections.Values.ToList();
            _connections.Clear();
            _toolIndex.Clear();
        }
        foreach (var c in conns) c.Dispose();
        _connectLock.Dispose();
    }

    // ==================== Internal Per-Server JSON-RPC 2.0 Connection ====================
    private sealed class McpConnection : IDisposable
    {
        public sealed record DiscoveredTool(string Name, string Description, string SchemaJson);

        private const int MaxStderrLines = 16;

        private readonly string _name;
        private readonly McpServerEntry _entry;
        private Process? _proc;
        private StreamWriter? _stdin;
        private CancellationTokenSource? _readLoopCts;
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly Queue<string> _stderrRing = new();
        private readonly object _stderrLock = new();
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
                    clientInfo = new { name = "Windows-Island", version = "4.4.0" }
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
                string stderrHint = GetRecentStderrSummary();
                string detail = string.IsNullOrEmpty(stderrHint) ? ex.Message : $"{ex.Message} ({stderrHint})";
                LastError = detail.Length > 100 ? detail[..100] + "…" : detail;
                App.LogDiag($"McpClient.Connect:{_name}", detail);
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
            catch (TimeoutException ex)
            {
                IsConnected = false;
                LastError = ex.Message;
                return new ToolExecutionResult($"MCP [{_name}] 调用超时，已标记断开以便下次重连。", IsError: true);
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
            var loopToken = _readLoopCts.Token;
            _ = Task.Run(() => StdioReadLoopAsync(_proc.StandardOutput, loopToken));
            _ = Task.Run(() => StdioStderrDrainLoopAsync(_proc.StandardError, loopToken));
        }

        private async Task StdioStderrDrainLoopAsync(StreamReader errReader, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    string? line = await errReader.ReadLineAsync(token);
                    if (line == null) break;
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    if (trimmed.Length > 240) trimmed = trimmed[..240] + "…";
                    lock (_stderrLock)
                    {
                        _stderrRing.Enqueue(trimmed);
                        while (_stderrRing.Count > MaxStderrLines)
                            _stderrRing.Dequeue();
                    }
                }
            }
            catch { }
        }

        private string GetRecentStderrSummary()
        {
            lock (_stderrLock)
                return _stderrRing.Count == 0 ? "" : _stderrRing.Last();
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

            try
            {
                using var reg = token.Register(() => tcs.TrySetCanceled(token));
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
                using var tReg = timeoutCts.Token.Register(() => tcs.TrySetException(new TimeoutException($"MCP {_name} 响应超时")));

                await _stdin.WriteLineAsync(payload);
                return await tcs.Task;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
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
            try { _readLoopCts?.Dispose(); } catch { }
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
