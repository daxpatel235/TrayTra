namespace TrayTra.Platform;

/// <summary>
/// Ensures one TrayTra per Windows session. A second launch signals the first and exits:
/// a plain launch makes the running app show an "already running" notification;
/// <c>TrayTra.exe --settings</c> makes it open the Settings window;
/// <c>TrayTra.exe --quit</c> makes it quit cleanly (used by the uninstaller).
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\TrayTra.SingleInstance.7d3f";
    private const string LaunchEventName = @"Local\TrayTra.SecondLaunch.7d3f";
    private const string SettingsEventName = @"Local\TrayTra.OpenSettings.7d3f";
    private const string QuitEventName = @"Local\TrayTra.Quit.7d3f";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _launch;
    private readonly EventWaitHandle _settings;
    private readonly EventWaitHandle _quit;
    private readonly List<RegisteredWaitHandle> _waits = new();

    private SingleInstance(Mutex mutex, EventWaitHandle launch, EventWaitHandle settings, EventWaitHandle quit)
    {
        _mutex = mutex;
        _launch = launch;
        _settings = settings;
        _quit = quit;
    }

    /// <summary>Returns the guard for the first instance, or null after signalling the running one.</summary>
    public static SingleInstance? TryAcquire(bool openSettings)
    {
        var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        var launch = new EventWaitHandle(false, EventResetMode.AutoReset, LaunchEventName);
        var settings = new EventWaitHandle(false, EventResetMode.AutoReset, SettingsEventName);
        var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        if (createdNew)
            return new SingleInstance(mutex, launch, settings, quit);

        (openSettings ? settings : launch).Set();
        launch.Dispose();
        settings.Dispose();
        quit.Dispose();
        mutex.Dispose();
        return null;
    }

    /// <summary>
    /// Asks a running TrayTra to quit. Does nothing when none is running. Never throws: it runs from
    /// the uninstaller, possibly as another (administrator) account that may not open the event.
    /// </summary>
    public static void SignalQuit()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(QuitEventName, out var quit))
            {
                using (quit)
                    quit.Set();
            }
        }
        catch (Exception)
        {
            // The uninstaller falls back to ending the process.
        }
    }

    /// <summary>Callbacks run on a pool thread.</summary>
    public void Listen(Action onSecondLaunch, Action onOpenSettings, Action onQuit)
    {
        _waits.Add(ThreadPool.RegisterWaitForSingleObject(_launch, (_, _) => onSecondLaunch(), null, Timeout.Infinite, false));
        _waits.Add(ThreadPool.RegisterWaitForSingleObject(_settings, (_, _) => onOpenSettings(), null, Timeout.Infinite, false));
        _waits.Add(ThreadPool.RegisterWaitForSingleObject(_quit, (_, _) => onQuit(), null, Timeout.Infinite, false));
    }

    public void Dispose()
    {
        foreach (var w in _waits)
            w.Unregister(null);
        _launch.Dispose();
        _settings.Dispose();
        _quit.Dispose();
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        _mutex.Dispose();
    }
}
