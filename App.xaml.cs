using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Island;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\WindowsIsland_SingleInstance_v2";
    private const string WakeEventName = @"Local\WindowsIsland_WakeSignal_v2";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;

    public static event Action? ExternalWakeRequested;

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
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsIsland/2.0");
        return client;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Signal the already-running instance to summon/show itself immediately!
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                existingWake.Set();
            }
            catch { }

            _instanceMutex.Dispose();
            _instanceMutex = null;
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
        catch { }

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

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("Dispatcher", e.Exception);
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
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IslandWidget");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "crash.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}\n\n";
            File.AppendAllText(logPath, entry);
        }
        catch { }
    }
}
