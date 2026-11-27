using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Serilog;
using TrayTra.Core;
using TrayTra.Core.Logging;
using TrayTra.Core.Settings;
using TrayTra.Platform;
using TrayTra.Tray;

namespace TrayTra;

public partial class App : Application
{
    private SingleInstance? _instance;
    private TrayController? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // TrayTra.exe --quit: ask the running TrayTra to quit (the uninstaller does this), then exit.
        // No window, no logging, nothing that could show an error during uninstall.
        if (e.Args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase)))
        {
            SingleInstance.SignalQuit();
            Shutdown();
            return;
        }

        bool openSettings = e.Args.Any(a => a.Equals("--settings", StringComparison.OrdinalIgnoreCase));
        _instance = SingleInstance.TryAcquire(openSettings);
        if (_instance is null)
        {
            // Another TrayTra is running; it shows "already running" or opens Settings.
            Shutdown();
            return;
        }

        var paths = AppPaths.Default;
        var store = new SettingsStore(paths.SettingsFile);
        var settings = store.Load();
        LogSetup.Initialize(paths.LogsDir, "traytra", LogSetup.Parse(settings.Advanced.LogLevel));
        Log.Information("TrayTra {Version} starting (pid {Pid}, {Os})",
            typeof(App).Assembly.GetName().Version?.ToString(3), Environment.ProcessId, Environment.OSVersion);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        try
        {
            _tray = new TrayController(paths, store, settings, Dispatcher);
            _tray.Start();
            var tray = _tray;
            _instance.Listen(tray.ShowAlreadyRunning, () => Dispatcher.BeginInvoke(() => tray.OpenSettings()), tray.RequestQuit);
            if (openSettings)
                tray.OpenSettings();
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Startup failed");
            MessageBox.Show($"TrayTra could not start:\n\n{ex.Message}\n\nDetails are in {paths.LogsDir}",
                "TrayTra", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>Fluent theme for menus (and the Settings window in Phase 3).</summary>
    internal static void ApplyTheme(ThemePreference theme)
    {
        Current.ThemeMode = theme switch
        {
            ThemePreference.Light => ThemeMode.Light,
            ThemePreference.Dark => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Desktop)
            Glass.InvalidateWallpaper(); // the glass tint follows the wallpaper
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Desktop)
            _tray?.OnSystemThemeChanged();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the tray alive: log it, tell the user, carry on.
        Log.Error(e.Exception, "Unhandled UI exception");
        e.Handled = true;
        try
        {
            new Notifier(_ => { }).Show("TrayTra hit an error", e.Exception.Message);
        }
        catch { /* never throw from the crash handler */ }
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        // The process is going down. Make sure the WAV file of a running recording is closed
        // properly so the audio survives (it stays in recording-temp for recovery).
        Log.Fatal(e.ExceptionObject as Exception, "Fatal unhandled exception");
        _tray?.Recording.EmergencyFinalize();
        Log.CloseAndFlush();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        if (_tray is not null)
        {
            Log.Information("TrayTra exiting");
            try
            {
                // No-op after Quit (already cleaned up); otherwise saves any recording and stops the worker.
                _tray.ShutdownNow();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error during shutdown");
            }
        }
        _instance?.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
