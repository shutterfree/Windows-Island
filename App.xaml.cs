using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Island.Services;
using Island.Services.OpenSky;

namespace Island;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\WindowsIsland_SingleInstance_v2";
    private const string WakeEventName = @"Local\WindowsIsland_WakeSignal_v2";
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private static readonly object LogLock = new();
    private Mutex? _instanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;
    private int _recentDispatcherErrors;
    private DateTime _dispatcherErrorWindowStartUtc = DateTime.MinValue;

    public static event Action? ExternalWakeRequested;

    public static bool TookOverOlderInstance { get; private set; }
    public static string? UpdatedFromVersion { get; private set; }
    public static bool ForceSyncStartup { get; private set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static HttpClient SharedHttp { get; } = CreateSharedHttpClient();

    private static HttpClient CreateSharedHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsIsland/5.0");
        return client;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Self-hosted out-of-process Windows UIA MTA worker (--uia-worker):
        // runs without acquiring the single-instance mutex or opening any WPF window so hung apps can never freeze the Island.
        if (e.Args.Any(a => string.Equals(a, "--uia-worker", StringComparison.OrdinalIgnoreCase)))
        {
            int workerExit = 1;
            var mtaThread = new Thread(() => workerExit = UiaWorkerHost.RunWorkerProcess())
            {
                IsBackground = false,
                Name = "OpenSkyUiaWorker"
            };
            mtaThread.SetApartmentState(ApartmentState.MTA);
            mtaThread.Start();
            mtaThread.Join();
            Environment.Exit(workerExit);
            return;
        }

        bool replaceExisting = e.Args.Any(a => string.Equals(a, "--replace-existing", StringComparison.OrdinalIgnoreCase));
        UpdatedFromVersion = ParseArgValue(e.Args, "--updated-from");
        string? cleanupOldPath = ParseArgValue(e.Args, "--cleanup-old");
        if (!string.IsNullOrWhiteSpace(UpdatedFromVersion) || replaceExisting)
            ForceSyncStartup = true;

        if (!string.IsNullOrWhiteSpace(cleanupOldPath))
            ScheduleCleanupOldBackup(cleanupOldPath);

        if (!AcquireSingleInstanceMutex(replaceExisting))
        {
            // Signal the already-running instance to summon/show itself immediately!
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                existingWake.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        try
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _wakeCts = new CancellationTokenSource();
            var token = _wakeCts.Token;
            var evt = _wakeEvent;
            _ = Task.Run(() =>
            {
                var handles = new WaitHandle[] { evt, token.WaitHandle };
                while (!token.IsCancellationRequested)
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx == 0) ExternalWakeRequested?.Invoke();
                    else break;
                }
            });
        }
        catch (Exception ex)
        {
            LogDiag("App.WakeSignal", ex.Message);
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _wakeCts?.Cancel(); } catch { }
        try { _wakeEvent?.Dispose(); } catch { }
        _wakeEvent = null;
        _wakeCts?.Dispose();
        _wakeCts = null;

        if (_instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
        base.OnExit(e);
    }

    private static string? ParseArgValue(string[] args, string flagName)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, flagName, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Length ? args[i + 1] : null;
            if (a.StartsWith(flagName + "=", StringComparison.OrdinalIgnoreCase))
                return a[(flagName.Length + 1)..].Trim('"');
        }
        return null;
    }

    private static void ScheduleCleanupOldBackup(string backupPath)
    {
        // Safety guard: only ever auto-delete explicit .old backup files created by the updater
        if (!backupPath.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) return;
        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 15; attempt++)
            {
                try
                {
                    if (!File.Exists(backupPath)) return;
                    File.Delete(backupPath);
                    LogDiag("App.UpdateCleanup", $"Removed old backup: {backupPath}");
                    return;
                }
                catch
                {
                    await Task.Delay(400);
                }
            }
        });
    }

    private bool AcquireSingleInstanceMutex(bool replaceExisting)
    {
        if (TryAcquireMutexOnce()) return true;

        // If another instance holds the mutex, decide whether to replace it (upgrade / --replace-existing)
        // or keep normal single-instance wake behavior.
        if (replaceExisting)
        {
            // Give the previous instance a brief grace window to finish Shutdown() during self-update
            for (int i = 0; i < 12; i++)
            {
                Thread.Sleep(120);
                if (TryAcquireMutexOnce()) return true;
            }
        }

        if (!TryTerminateOlderRunningInstances(replaceExisting))
            return false;

        for (int i = 0; i < 24; i++)
        {
            Thread.Sleep(150);
            if (TryAcquireMutexOnce())
            {
                if (string.IsNullOrWhiteSpace(UpdatedFromVersion))
                    TookOverOlderInstance = true;
                ForceSyncStartup = true;
                return true;
            }
        }
        return false;
    }

    private bool TryAcquireMutexOnce()
    {
        Mutex? candidate = null;
        try
        {
            candidate = new Mutex(false, SingleInstanceMutexName);
            bool acquired;
            try
            {
                acquired = candidate.WaitOne(0, false);
            }
            catch (AbandonedMutexException)
            {
                // Previous owner exited abruptly; ownership is now cleanly transferred to us
                acquired = true;
            }

            if (acquired)
            {
                _instanceMutex = candidate;
                return true;
            }
            candidate.Dispose();
            return false;
        }
        catch
        {
            candidate?.Dispose();
            return false;
        }
    }

    private static bool TryTerminateOlderRunningInstances(bool forceReplace)
    {
        string currentPath = Environment.ProcessPath ?? "";
        if (string.IsNullOrWhiteSpace(currentPath)) return false;

        int currentPid = Environment.ProcessId;
        var currentVer = ConfigService.TryReadExeVersion(currentPath) ?? AppUpdateService.CurrentVersion;
        DateTime currentWriteUtc = File.Exists(currentPath) ? File.GetLastWriteTimeUtc(currentPath) : DateTime.UtcNow;

        var toStop = new List<Process>();
        bool hasSamePathRunning = false;

        Process[] others;
        try { others = Process.GetProcessesByName("Island"); }
        catch { return false; }

        foreach (var proc in others)
        {
            bool keepProc = false;
            try
            {
                if (proc.Id == currentPid || proc.HasExited) continue;
                string? otherPath = TryGetProcessExecutablePath(proc);
                if (string.IsNullOrWhiteSpace(otherPath))
                {
                    if (forceReplace) { toStop.Add(proc); keepProc = true; }
                    continue;
                }

                if (string.Equals(Path.GetFullPath(otherPath), Path.GetFullPath(currentPath), StringComparison.OrdinalIgnoreCase))
                {
                    hasSamePathRunning = true;
                    if (forceReplace) { toStop.Add(proc); keepProc = true; }
                    continue;
                }

                bool otherExists = File.Exists(otherPath);
                var otherVer = otherExists ? ConfigService.TryReadExeVersion(otherPath) : null;
                DateTime otherWriteUtc = otherExists ? File.GetLastWriteTimeUtc(otherPath) : DateTime.MinValue;

                bool shouldReplace = forceReplace ||
                    otherPath.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ||
                    ConfigService.ShouldTakeOverStartup(currentPath, currentVer, currentWriteUtc, otherPath, otherExists, otherVer, otherWriteUtc, force: false);

                if (shouldReplace)
                {
                    toStop.Add(proc);
                    keepProc = true;
                }
            }
            catch { }
            finally
            {
                if (!keepProc) proc.Dispose();
            }
        }

        // Normal re-launch of the exact same running binary -> wake existing instance instead of killing it
        if (hasSamePathRunning && !forceReplace && toStop.Count == 0)
            return false;

        if (toStop.Count == 0)
            return false;

        foreach (var proc in toStop)
        {
            try
            {
                if (!proc.HasExited)
                {
                    try { proc.CloseMainWindow(); } catch { }
                    if (!proc.WaitForExit(1400))
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        try { proc.WaitForExit(1200); } catch { }
                    }
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }

        LogDiag("App.SingleInstance", $"Terminated {toStop.Count} older Island instance(s) for version takeover.");
        return true;
    }

    private static string? TryGetProcessExecutablePath(Process proc)
    {
        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, proc.Id);
            if (hProc != IntPtr.Zero)
            {
                var sb = new StringBuilder(1024);
                int len = sb.Capacity;
                if (QueryFullProcessImageName(hProc, 0, sb, ref len) && len > 0)
                    return sb.ToString(0, len);
            }
        }
        catch { }
        finally
        {
            if (hProc != IntPtr.Zero) CloseHandle(hProc);
        }

        try { return proc.MainModule?.FileName; }
        catch { return null; }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("Dispatcher", e.Exception);

        // Fatal process-corrupting exceptions must not be swallowed
        if (e.Exception is OutOfMemoryException or AccessViolationException or BadImageFormatException)
        {
            e.Handled = false;
            return;
        }

        // Circuit breaker: if the UI thread is caught in a rapid unhandled exception loop, exit cleanly instead of running corrupted
        var now = DateTime.UtcNow;
        if ((now - _dispatcherErrorWindowStartUtc).TotalSeconds > 5.0)
        {
            _dispatcherErrorWindowStartUtc = now;
            _recentDispatcherErrors = 1;
        }
        else
        {
            _recentDispatcherErrors++;
        }

        if (_recentDispatcherErrors >= 5)
        {
            LogDiag("Dispatcher", "Exceeded 5 unhandled UI exceptions within 5s; shutting down to prevent corrupted state.");
            e.Handled = false;
            return;
        }

        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogCrash("AppDomain", ex);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("UnobservedTask", e.Exception);
        e.SetObserved();
    }

    public static void LogCrash(string source, Exception ex)
    {
        WriteLogFile("crash.log", 131072, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}\n\n");
    }

    public static void LogDiag(string source, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        WriteLogFile("diag.log", 65536, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {message}{Environment.NewLine}");
    }

    private static void WriteLogFile(string fileName, long maxBytes, string entry)
    {
        try
        {
            lock (LogLock)
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget");
                Directory.CreateDirectory(dir);
                string logPath = Path.Combine(dir, fileName);
                if (File.Exists(logPath) && new FileInfo(logPath).Length > maxBytes)
                {
                    var lines = File.ReadAllLines(logPath);
                    int keep = Math.Min(lines.Length, 120);
                    File.WriteAllLines(logPath, lines[^keep..]);
                }
                File.AppendAllText(logPath, entry);
            }
        }
        catch { }
    }
}
