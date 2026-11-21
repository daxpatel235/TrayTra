using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace TrayTra.Core.Logging;

/// <summary>Creates the Serilog file logger shared by the tray app and the worker.</summary>
public static class LogSetup
{
    /// <summary>Lets the log level change at runtime (Settings → Advanced, Phase 3).</summary>
    public static LoggingLevelSwitch LevelSwitch { get; } = new(LogEventLevel.Information);

    /// <param name="logsDir">Usually <see cref="AppPaths.LogsDir"/>.</param>
    /// <param name="filePrefix">"traytra" or "worker" — each process writes its own file.</param>
    public static void Initialize(string logsDir, string filePrefix, LogEventLevel level)
    {
        Directory.CreateDirectory(logsDir);
        LevelSwitch.MinimumLevel = level;

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(LevelSwitch)
            .Enrich.WithProperty("Pid", Environment.ProcessId)
            .WriteTo.File(
                Path.Combine(logsDir, filePrefix + "-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] [{Pid}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    public static LogEventLevel Parse(string? level) =>
        Enum.TryParse<LogEventLevel>(level, ignoreCase: true, out var l) ? l : LogEventLevel.Information;
}
