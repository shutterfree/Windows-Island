using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace Island.Services.OpenSky;

public sealed class UiControlNode
{
    public string Id { get; set; } = "";
    public string Role { get; set; } = "";
    public string Name { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool? State { get; set; }
    public bool CanInvoke { get; set; }

    public double CenterX => X + Width * 0.5;
    public double CenterY => Y + Height * 0.5;

    public bool SameAs(UiControlNode? other) =>
        other != null &&
        Id == other.Id &&
        Role == other.Role &&
        Name == other.Name &&
        Math.Abs(X - other.X) < 1.5 &&
        Math.Abs(Y - other.Y) < 1.5 &&
        Math.Abs(Width - other.Width) < 1.5 &&
        Math.Abs(Height - other.Height) < 1.5 &&
        State == other.State;
}

public sealed class UiaWindowSnapshot
{
    public string WindowToken { get; set; } = "";
    public int ProcessId { get; set; }
    public string ProcessName { get; set; } = "";
    public string WindowTitle { get; set; } = "";
    public double WindowX { get; set; }
    public double WindowY { get; set; }
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public List<UiControlNode> Controls { get; set; } = new();
    public bool Truncated { get; set; }
    public bool PointerOnly { get; set; }
}

internal sealed class UiaWorkerRequest
{
    public string Mode { get; set; } = "snapshot"; // snapshot | probe_press
    public int SelfPid { get; set; }
    public bool NamedLookup { get; set; }
    public string? WindowToken { get; set; }
    public int ProbeX { get; set; }
    public int ProbeY { get; set; }
    public UiControlNode? ExpectedControl { get; set; }
    public bool InvokePress { get; set; }
}

internal sealed class UiaWorkerResponse
{
    public bool Ok { get; set; }
    public string Status { get; set; } = ""; // ok | invoked | pointer | stale | error
    public UiaWindowSnapshot? Snapshot { get; set; }
}

/// <summary>
/// Out-of-process Windows UI Automation helper & host (inspired by Opensky's MIT windows-helper.cs).
/// Runs UIA walks in a dedicated MTA child invocation of Island.exe (--uia-worker) so an unresponsive
/// third-party app can never deadlock the Island UI thread and can be cleanly terminated on timeout.
/// </summary>
public static class UiaWorkerHost
{
    private const int GA_ROOT = 2;
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT pt);

    // ==================== Child Worker Entry Point (--uia-worker) ====================
    public static int RunWorkerProcess()
    {
        try
        {
            try { SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); } catch { }

            using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

            // Persistent loop: handle multiple sequential requests on the same warm process (eliminates ~490ms CLR cold start per call!)
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var req = JsonSerializer.Deserialize<UiaWorkerRequest>(line, JsonOpts);
                    if (req == null)
                    {
                        writer.WriteLine(JsonSerializer.Serialize(new UiaWorkerResponse { Ok = false, Status = "error" }));
                        continue;
                    }
                    if (string.Equals(req.Mode, "shutdown", StringComparison.OrdinalIgnoreCase))
                        return 0;
                    if (req.SelfPid <= 0)
                    {
                        writer.WriteLine(JsonSerializer.Serialize(new UiaWorkerResponse { Ok = false, Status = "error" }));
                        continue;
                    }

                    if (string.Equals(req.Mode, "probe_press", StringComparison.OrdinalIgnoreCase))
                    {
                        var resp = ExecuteProbeAndPress(req);
                        writer.WriteLine(JsonSerializer.Serialize(resp));
                    }
                    else
                    {
                        var snap = ExecuteSnapshot(req.SelfPid, req.NamedLookup);
                        var resp = snap != null
                            ? new UiaWorkerResponse { Ok = true, Status = "ok", Snapshot = snap }
                            : new UiaWorkerResponse { Ok = false, Status = "error" };
                        writer.WriteLine(JsonSerializer.Serialize(resp));
                    }
                }
                catch
                {
                    try { writer.WriteLine("""{"Ok":false,"Status":"error"}"""); } catch { return 1; }
                }
            }
            return 0;
        }
        catch
        {
            try { Console.Out.WriteLine("""{"Ok":false,"Status":"error"}"""); } catch { }
            return 1;
        }
    }

    private static UiaWindowSnapshot? ExecuteSnapshot(int selfPid, bool namedLookup)
    {
        var walker = new ForegroundWindowWalker(selfPid);
        if (!walker.Initialize()) return null;
        walker.Walk(namedLookup);
        return walker.IsStillActive() ? walker.BuildSnapshot() : null;
    }

    private static UiaWorkerResponse ExecuteProbeAndPress(UiaWorkerRequest req)
    {
        var walker = new ForegroundWindowWalker(req.SelfPid);
        if (!walker.Initialize())
            return new UiaWorkerResponse { Ok = false, Status = "stale" };

        if (!string.IsNullOrEmpty(req.WindowToken) &&
            !string.Equals(walker.WindowToken, req.WindowToken, StringComparison.Ordinal))
        {
            return new UiaWorkerResponse { Ok = false, Status = "stale" };
        }

        var (node, targetEl, pointerOnly) = walker.ProbeAt(req.ProbeX, req.ProbeY);
        if (node == null)
            return new UiaWorkerResponse { Ok = false, Status = "stale" };

        if (req.ExpectedControl != null && !node.SameAs(req.ExpectedControl))
            return new UiaWorkerResponse { Ok = false, Status = "stale" };

        if (!req.InvokePress)
        {
            var snap = walker.BuildSnapshot();
            snap.Controls.Add(node);
            snap.PointerOnly = pointerOnly;
            return new UiaWorkerResponse { Ok = true, Status = "ok", Snapshot = snap };
        }

        if (pointerOnly || targetEl == null)
            return new UiaWorkerResponse { Ok = true, Status = "pointer" };

        bool invoked = walker.TryInvoke(targetEl, node);
        return new UiaWorkerResponse { Ok = invoked, Status = invoked ? "invoked" : "pointer" };
    }

    private sealed class ForegroundWindowWalker
    {
        private readonly int _selfPid;
        private readonly CacheRequest _cache = new();
        private readonly TreeWalker _walker = TreeWalker.ControlViewWalker;
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private IntPtr _hwnd;
        private int _ownerPid;
        private string _processName = "";
        private string _windowTitle = "";
        private AutomationElement? _root;
        private int _remaining = 512;

        public string WindowToken { get; private set; } = "";
        public List<UiControlNode> Controls { get; } = new();
        public bool Truncated { get; private set; }

        public ForegroundWindowWalker(int selfPid)
        {
            _selfPid = selfPid;
            _cache.Add(AutomationElement.ControlTypeProperty);
            _cache.Add(AutomationElement.ProcessIdProperty);
            _cache.Add(AutomationElement.IsPasswordProperty);
            _cache.Add(AutomationElement.IsOffscreenProperty);
            _cache.Add(AutomationElement.IsEnabledProperty);
            _cache.Add(AutomationElement.BoundingRectangleProperty);
            _cache.Add(AutomationElement.IsTogglePatternAvailableProperty);
            _cache.Add(AutomationElement.IsSelectionItemPatternAvailableProperty);
            _cache.Add(AutomationElement.IsInvokePatternAvailableProperty);
            _cache.Add(AutomationElement.NativeWindowHandleProperty);
        }

        public bool Initialize()
        {
            _hwnd = GetForegroundWindow();
            if (_hwnd == IntPtr.Zero) return false;
            GetWindowThreadProcessId(_hwnd, out _ownerPid);
            if (_ownerPid <= 0 || _ownerPid == _selfPid || !IsStillActive()) return false;

            try
            {
                _root = AutomationElement.FromHandle(_hwnd);
                if (_root == null || _root.Current.ProcessId == _selfPid || _root.Current.IsPassword || _root.Current.IsOffscreen)
                    return false;

                long startTicks = 0;
                try
                {
                    using var proc = Process.GetProcessById(_ownerPid);
                    _processName = proc.ProcessName ?? "";
                    try { startTicks = proc.StartTime.Ticks; } catch { }
                }
                catch { }

                try { _windowTitle = _root.Current.Name ?? ""; } catch { }
                WindowToken = ComputeIdentity(_root, $"{_ownerPid}:{startTicks}:{_hwnd}");
                return !string.IsNullOrEmpty(WindowToken);
            }
            catch
            {
                return false;
            }
        }

        public bool IsStillActive()
        {
            if (_hwnd == IntPtr.Zero) return false;
            if (GetForegroundWindow() != _hwnd) return false;
            if (GetWindowThreadProcessId(_hwnd, out int pid) == 0 || pid != _ownerPid) return false;
            return IsWindowVisible(_hwnd) && IsWindowEnabled(_hwnd) && !IsIconic(_hwnd);
        }

        public UiaWindowSnapshot BuildSnapshot()
        {
            Rect rect = Rect.Empty;
            try { rect = _root?.Current.BoundingRectangle ?? Rect.Empty; } catch { }
            return new UiaWindowSnapshot
            {
                WindowToken = WindowToken,
                ProcessId = _ownerPid,
                ProcessName = _processName,
                WindowTitle = _windowTitle,
                WindowX = rect.IsEmpty ? 0 : rect.X,
                WindowY = rect.IsEmpty ? 0 : rect.Y,
                WindowWidth = rect.IsEmpty ? 0 : rect.Width,
                WindowHeight = rect.IsEmpty ? 0 : rect.Height,
                Controls = Controls,
                Truncated = Truncated
            };
        }

        public void Walk(bool namedLookup)
        {
            if (_root == null) return;
            Visit(_root, 0, namedLookup);
        }

        private bool IsBudgetExceeded(bool namedLookup)
        {
            if (_remaining <= 0 ||
                _sw.ElapsedMilliseconds >= (namedLookup ? 2200 : 650) ||
                (!namedLookup && Controls.Count >= 96))
            {
                Truncated = true;
            }
            return Truncated;
        }

        private void Visit(AutomationElement parent, int depth, bool namedLookup)
        {
            if (IsBudgetExceeded(namedLookup) || (!namedLookup && depth >= 28)) return;
            AutomationElement? node;
            try { node = _walker.GetFirstChild(parent, _cache); }
            catch { return; }

            if (depth >= 28 && node != null) { Truncated = true; return; }
            while (node != null && !IsBudgetExceeded(namedLookup))
            {
                _remaining--;
                try
                {
                    if (IsAllowed(node))
                    {
                        var info = ReadNode(node);
                        if (info != null) Controls.Add(info);
                        Visit(node, depth + 1, namedLookup);
                    }
                }
                catch { }

                if (IsBudgetExceeded(namedLookup)) return;
                try { node = _walker.GetNextSibling(node, _cache); }
                catch { return; }
            }
        }

        public (UiControlNode? Node, AutomationElement? Target, bool PointerOnly) ProbeAt(int x, int y)
        {
            if (_root == null) return (null, null, true);
            var hit = HitTest(x, y);
            if (hit == null) return (null, null, true);

            try
            {
                var node = hit.GetUpdatedCache(_cache);
                var ancestor = node;
                for (int depth = 0; depth < 32 && ancestor != null; depth++)
                {
                    if (!IsAllowed(ancestor)) return (null, null, true);
                    ancestor = _walker.GetParent(ancestor, _cache);
                    if (ancestor != null && Automation.Compare(ancestor, _root))
                    {
                        var info = ReadNode(node);
                        if (info == null) return (null, null, true);
                        bool hasInvoke = info.Role == "button" && node.TryGetCurrentPattern(InvokePattern.Pattern, out _);
                        return (info, hasInvoke ? node : null, !hasInvoke);
                    }
                }
            }
            catch { }
            return (null, null, true);
        }

        public bool TryInvoke(AutomationElement target, UiControlNode expected)
        {
            try
            {
                if (!target.TryGetCurrentPattern(InvokePattern.Pattern, out object patternObj) || patternObj is not InvokePattern invoke)
                    return false;
                var current = target.GetUpdatedCache(_cache);
                if (!IsAllowed(current) || !current.Current.IsEnabled || !IsStillActive())
                    return false;
                var nowNode = ReadNode(current);
                if (nowNode == null || !expected.SameAs(nowNode))
                    return false;
                invoke.Invoke();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool IsAllowed(AutomationElement el)
        {
            var info = el.Cached;
            var type = info.ControlType;
            return info.ProcessId > 0 &&
                   info.ProcessId != _selfPid &&
                   info.IsEnabled &&
                   !info.IsPassword &&
                   !info.IsOffscreen &&
                   type != ControlType.Edit &&
                   type != ControlType.ComboBox &&
                   type != ControlType.Spinner &&
                   (type != ControlType.Window || IsInnerWindow(info.NativeWindowHandle));
        }

        private bool IsInnerWindow(int nativeHwnd) =>
            nativeHwnd == 0 || GetAncestor(new IntPtr(nativeHwnd), GA_ROOT) == _hwnd;

        private AutomationElement? HitTest(int x, int y, AutomationElement? expected = null)
        {
            IntPtr hwnd = WindowFromPoint(new POINT { X = x, Y = y });
            if (hwnd == IntPtr.Zero || GetAncestor(hwnd, GA_ROOT) != _hwnd) return null;
            AutomationElement? element;
            try { element = AutomationElement.FromPoint(new Point(x, y)); }
            catch { return null; }

            for (int i = 0; i < 4 && element != null; i++)
            {
                if (expected != null && Automation.Compare(element, expected)) return element;
                ControlType type;
                try { type = element.Current.ControlType; }
                catch { return null; }
                if (type != ControlType.Text && type != ControlType.Image &&
                    type != ControlType.Group && type != ControlType.Edit)
                {
                    return element;
                }
                try { element = _walker.GetParent(element); }
                catch { return null; }
            }
            return null;
        }

        private UiControlNode? ReadNode(AutomationElement element)
        {
            var info = element.Cached;
            string? role = MapRole(info.ControlType);
            Rect box = info.BoundingRectangle;
            if (role == null || box.IsEmpty || box.Width < 2 || box.Height < 2) return null;

            bool canInvoke = false;
            try { canInvoke = (bool)element.GetCachedPropertyValue(AutomationElement.IsInvokePatternAvailableProperty); } catch { }
            bool canSelect = false;
            try { canSelect = (bool)element.GetCachedPropertyValue(AutomationElement.IsSelectionItemPatternAvailableProperty); } catch { }
            bool canToggle = false;
            try { canToggle = (bool)element.GetCachedPropertyValue(AutomationElement.IsTogglePatternAvailableProperty); } catch { }

            if (role == "listitem" && !canSelect && !canInvoke) return null;

            int cx = (int)Math.Floor(box.X + box.Width * 0.5);
            int cy = (int)Math.Floor(box.Y + box.Height * 0.5);
            var hit = HitTest(cx, cy, element);
            if (hit == null || !Automation.Compare(element, hit)) return null;

            if (role == "button" && canToggle) role = "switch";

            string name;
            try { name = (element.Current.Name ?? "").Trim(); }
            catch { return null; }
            if (string.IsNullOrWhiteSpace(name) || name.Length > 96) return null;

            string id = ComputeIdentity(element, info.ProcessId.ToString());
            if (string.IsNullOrEmpty(id)) return null;

            return new UiControlNode
            {
                Id = id,
                Role = role,
                Name = name,
                State = ReadControlState(element, role),
                X = box.X,
                Y = box.Y,
                Width = box.Width,
                Height = box.Height,
                CanInvoke = role == "button" && canInvoke
            };
        }

        private static string? MapRole(ControlType type)
        {
            if (type == ControlType.Button) return "button";
            if (type == ControlType.Hyperlink) return "link";
            if (type == ControlType.CheckBox) return "checkbox";
            if (type == ControlType.TabItem) return "tab";
            if (type == ControlType.RadioButton) return "radio";
            if (type == ControlType.MenuItem) return "menuitem";
            if (type == ControlType.ListItem || type == ControlType.TreeItem) return "listitem";
            return null;
        }

        private static bool? ReadControlState(AutomationElement element, string role)
        {
            try
            {
                if (role is "checkbox" or "switch")
                {
                    object val = element.GetCurrentPropertyValue(TogglePattern.ToggleStateProperty, true);
                    if (val is ToggleState ts)
                        return ts == ToggleState.On ? true : ts == ToggleState.Off ? false : null;
                }
                else if (role is "radio" or "tab")
                {
                    return element.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty, true) as bool?;
                }
                else if (role == "menuitem")
                {
                    object val = element.GetCurrentPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, true);
                    if (val is ExpandCollapseState ecs)
                        return ecs == ExpandCollapseState.Expanded ? true : ecs == ExpandCollapseState.Collapsed ? false : null;
                }
            }
            catch { }
            return null;
        }

        private static string ComputeIdentity(AutomationElement element, string prefix)
        {
            try
            {
                int[]? runtimeId = element.GetRuntimeId();
                if (runtimeId == null || runtimeId.Length == 0) return "";
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(prefix + ":" + string.Join(".", runtimeId)));
                return Convert.ToHexString(hash).ToLowerInvariant()[..24];
            }
            catch
            {
                return "";
            }
        }
    }

    // ==================== Host Process Client (Persistent Warm Worker) ====================
    private static readonly SemaphoreSlim WorkerGate = new(1, 1);
    private static Process? _warmWorker;
    private static StreamWriter? _warmWriter;
    private static StreamReader? _warmReader;

    public static void PrewarmWorker()
    {
        _ = Task.Run(async () =>
        {
            if (!await WorkerGate.WaitAsync(0)) return;
            try { EnsureWarmWorkerLocked(); }
            catch { }
            finally { WorkerGate.Release(); }
        });
    }

    public static void DisposeWarmWorker()
    {
        bool taken = WorkerGate.Wait(400);
        try { KillWarmWorkerLocked(); }
        finally { if (taken) WorkerGate.Release(); }
    }

    private static bool EnsureWarmWorkerLocked()
    {
        if (_warmWorker != null && !_warmWorker.HasExited && _warmWriter != null && _warmReader != null)
            return true;

        KillWarmWorkerLocked();
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--uia-worker",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false)
            };

            var proc = Process.Start(psi);
            if (proc == null) return false;
            _ = proc.StandardError.ReadToEndAsync();
            _warmWorker = proc;
            _warmWriter = proc.StandardInput;
            _warmWriter.AutoFlush = true;
            _warmReader = proc.StandardOutput;
            return true;
        }
        catch
        {
            KillWarmWorkerLocked();
            return false;
        }
    }

    private static void KillWarmWorkerLocked()
    {
        try { _warmWriter?.Dispose(); } catch { }
        try { _warmReader?.Dispose(); } catch { }
        if (_warmWorker != null)
        {
            try { if (!_warmWorker.HasExited) _warmWorker.Kill(entireProcessTree: true); } catch { }
            try { _warmWorker.Dispose(); } catch { }
        }
        _warmWriter = null;
        _warmReader = null;
        _warmWorker = null;
    }

    public static async Task<UiaWindowSnapshot?> SnapshotForegroundAsync(
        bool namedLookup = false,
        CancellationToken ct = default)
    {
        var req = new UiaWorkerRequest
        {
            Mode = "snapshot",
            SelfPid = Environment.ProcessId,
            NamedLookup = namedLookup
        };
        var resp = await RunWorkerRequestAsync(req, TimeSpan.FromMilliseconds(namedLookup ? 2800 : 1400), ct);
        return resp?.Ok == true ? resp.Snapshot : null;
    }

    public static async Task<string> TryInvokeControlAsync(
        string windowToken,
        UiControlNode expected,
        CancellationToken ct = default)
    {
        var req = new UiaWorkerRequest
        {
            Mode = "probe_press",
            SelfPid = Environment.ProcessId,
            WindowToken = windowToken,
            ProbeX = (int)Math.Round(expected.CenterX),
            ProbeY = (int)Math.Round(expected.CenterY),
            ExpectedControl = expected,
            InvokePress = true
        };
        var resp = await RunWorkerRequestAsync(req, TimeSpan.FromMilliseconds(1600), ct);
        if (resp == null) return "stale";
        return string.IsNullOrEmpty(resp.Status) ? "stale" : resp.Status;
    }

    private static async Task<UiaWorkerResponse?> RunWorkerRequestAsync(
        UiaWorkerRequest request,
        TimeSpan timeout,
        CancellationToken ct)
    {
        await WorkerGate.WaitAsync(ct);
        try
        {
            // Try twice: if a warm worker died between calls, transparently respawn once
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!EnsureWarmWorkerLocked() || _warmWriter == null || _warmReader == null)
                    return null;

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);

                try
                {
                    string payload = JsonSerializer.Serialize(request);
                    await _warmWriter.WriteLineAsync(payload.AsMemory(), timeoutCts.Token);
                    string? line = await _warmReader.ReadLineAsync(timeoutCts.Token);
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        KillWarmWorkerLocked();
                        continue;
                    }
                    return JsonSerializer.Deserialize<UiaWorkerResponse>(line, JsonOpts);
                }
                catch
                {
                    // Timeout or broken pipe (e.g. hung third-party window): kill hung worker immediately so next call is clean
                    KillWarmWorkerLocked();
                    if (ct.IsCancellationRequested || timeoutCts.IsCancellationRequested)
                        return null;
                }
            }
            return null;
        }
        finally
        {
            WorkerGate.Release();
        }
    }

    /// <summary>
    /// Finds a unique matching control in a foreground window snapshot by name (for 0-screenshot "point to X" / "click X").
    /// Returns null if 0 or ambiguous (>1) matches so we never misidentify a button.
    /// </summary>
    public static UiControlNode? FindUniqueControlByName(UiaWindowSnapshot? snapshot, string targetName)
    {
        if (snapshot == null || snapshot.Controls.Count == 0 || string.IsNullOrWhiteSpace(targetName))
            return null;

        string clean = NormalizeControlQuery(targetName);
        if (clean.Length < 1) return null;

        var exact = snapshot.Controls
            .Where(c => string.Equals(NormalizeControlQuery(c.Name), clean, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1) return null;

        if (clean.Length < 2) return null;
        var contains = snapshot.Controls
            .Where(c => NormalizeControlQuery(c.Name).Contains(clean, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return contains.Count == 1 ? contains[0] : null;
    }

    internal static string NormalizeControlQuery(string raw)
    {
        string s = (raw ?? "").Trim();
        // Strip common Chinese/English trailing control nouns ("按钮", "button", "tab", "link")
        foreach (string suffix in new[] { "按钮", "按键", "图标", "标签", "链接", "开关", " button", " icon", " tab", " link", " switch" })
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length)
                s = s[..^suffix.Length].Trim();
        }
        foreach (string prefix in new[] { "the ", "这个", "那个" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s.Length > prefix.Length)
                s = s[prefix.Length..].Trim();
        }
        return s.Trim('"', '\'', '“', '”', '「', '」', '《', '》', ' ');
    }
}
