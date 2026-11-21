namespace TrayTra.Jobs;

/// <summary>How to start the transcription worker (a Python program).</summary>
/// <param name="FileName">Executable to run.</param>
/// <param name="PrefixArgs">Arguments before the worker's own (e.g. <c>-m traytra_worker</c>).</param>
/// <param name="WorkingDirectory">Working directory; for a source checkout it puts the package on sys.path.</param>
internal sealed record WorkerLaunch(string FileName, IReadOnlyList<string> PrefixArgs, string WorkingDirectory, bool FromSource);

/// <summary>
/// Finds the worker:
/// <list type="bullet">
/// <item><b>Installed / Release:</b> <c>worker\TrayTra.Worker.exe</c> next to TrayTra.exe — the Python
/// worker frozen with PyInstaller (<c>tools\build-worker.ps1</c>).</item>
/// <item><b>Debug builds in a source checkout:</b> the repo's <c>.venv</c> Python running
/// <c>src\TrayTra.Worker</c> directly, so Python edits take effect without rebuilding.</item>
/// </list>
/// </summary>
internal static class WorkerLocator
{
    public const string FrozenRelativePath = @"worker\TrayTra.Worker.exe";

    public static WorkerLaunch Resolve(string appDir)
    {
        string frozen = Path.Combine(appDir, FrozenRelativePath);
#if DEBUG
        if (FindSourceCheckout(appDir) is { } dev)
            return dev;
#endif
        if (File.Exists(frozen))
            return new WorkerLaunch(frozen, Array.Empty<string>(), Path.GetDirectoryName(frozen)!, FromSource: false);
#if !DEBUG
        if (FindSourceCheckout(appDir) is { } fallback)
            return fallback;
#endif
        throw new FileNotFoundException(
            "The transcription worker is missing. Reinstall TrayTra (developers: run tools\\setup-dev.ps1 or tools\\build-worker.ps1).",
            frozen);
    }

    /// <summary>Walks up from the app folder looking for <c>src\TrayTra.Worker</c> + <c>.venv</c>.</summary>
    internal static WorkerLaunch? FindSourceCheckout(string appDir)
    {
        for (var dir = new DirectoryInfo(appDir); dir is not null; dir = dir.Parent)
        {
            string src = Path.Combine(dir.FullName, "src", "TrayTra.Worker");
            string python = Path.Combine(dir.FullName, ".venv", "Scripts", "python.exe");
            if (File.Exists(Path.Combine(src, "traytra_worker", "__main__.py")) && File.Exists(python))
                return new WorkerLaunch(python, new[] { "-m", "traytra_worker" }, src, FromSource: true);
        }
        return null;
    }
}
