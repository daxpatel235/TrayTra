namespace TrayTra.Core;

/// <summary>
/// Well-known folders (SPEC §8). Every path can be redirected for tests by constructing
/// an instance with explicit roots; the app uses <see cref="Default"/>.
/// </summary>
public sealed class AppPaths
{
    public static AppPaths Default { get; } = new(
        roamingRoot: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrayTra"),
        localRoot: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrayTra"),
        modelsRoot: DefaultModelsRoot());

    /// <summary>
    /// Shared by every user where the OS has a machine-wide data folder that users can write to:
    /// Windows C:\ProgramData\TrayTra\models (the installer grants users modify rights).
    /// macOS ~/Library/Application Support/TrayTra/models and Linux ~/.local/share/TrayTra/models
    /// are per user (no admin rights needed to add a model).
    /// </summary>
    private static string DefaultModelsRoot() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TrayTra", "models")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrayTra", "models");

    public AppPaths(string roamingRoot, string localRoot, string modelsRoot)
    {
        RoamingRoot = roamingRoot;
        LocalRoot = localRoot;
        ModelsRoot = modelsRoot;
    }

    /// <summary>%AppData%\TrayTra — settings.json, state.json, custom-words.txt, auto-replace.txt.</summary>
    public string RoamingRoot { get; }

    /// <summary>%LocalAppData%\TrayTra — logs and in-progress recordings.</summary>
    public string LocalRoot { get; }

    /// <summary>C:\ProgramData\TrayTra\models — one sub-folder per model id.</summary>
    public string ModelsRoot { get; }

    public string SettingsFile => Path.Combine(RoamingRoot, "settings.json");
    public string StateFile => Path.Combine(RoamingRoot, "state.json");
    public string LogsDir => Path.Combine(LocalRoot, "logs");
    public string RecordingTempDir => Path.Combine(LocalRoot, "recording-temp");

    /// <summary>Documents/Transcripts in the user's home — the default output folder.</summary>
    public static string DefaultTranscriptsDir => Path.Combine(DocumentsDir(), "Transcripts");

    /// <summary>
    /// The Documents folder. On Linux .NET reports the home folder itself as "My Documents", so the
    /// XDG documents folder (or ~/Documents) is used instead.
    /// </summary>
    private static string DocumentsDir()
    {
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!OperatingSystem.IsLinux() || !string.Equals(Path.TrimEndingDirectorySeparator(documents), Path.TrimEndingDirectorySeparator(home), StringComparison.Ordinal))
            return documents;
        string? xdg = Environment.GetEnvironmentVariable("XDG_DOCUMENTS_DIR");
        return string.IsNullOrWhiteSpace(xdg) ? Path.Combine(home, "Documents") : xdg.Replace("$HOME", home);
    }
}
