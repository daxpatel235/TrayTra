using System.Text.Json;

namespace TrayTra.Core.Settings;

/// <summary>
/// Small runtime state that is not a user preference (recent transcripts). Kept separate from
/// settings.json so exporting/importing settings never carries file history.
/// </summary>
public sealed class AppState
{
    public const int MaxRecent = 5;

    public List<string> RecentTranscripts { get; set => field = value ?? new(); } = new(); // JSON null → empty

    /// <summary>Adds a path to the top of the recent list (deduplicated, capped).</summary>
    public void AddRecent(string path)
    {
        RecentTranscripts.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentTranscripts.Insert(0, path);
        if (RecentTranscripts.Count > MaxRecent)
            RecentTranscripts.RemoveRange(MaxRecent, RecentTranscripts.Count - MaxRecent);
    }

    /// <summary>Drops entries whose files were deleted or moved.</summary>
    public void PruneMissing(Func<string, bool> exists) => RecentTranscripts.RemoveAll(p => !exists(p));

    public static AppState Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<AppState>(File.ReadAllText(path), SettingsStore.JsonOptions) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, SettingsStore.JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
