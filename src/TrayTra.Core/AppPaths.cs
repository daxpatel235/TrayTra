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
        modelsRoot: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TrayTra", "models"));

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

    /// <summary>%USERPROFILE%\Documents\Transcripts — default output folder.</summary>
    public static string DefaultTranscriptsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Transcripts");
}
