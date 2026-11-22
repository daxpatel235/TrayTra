using System.Text.Json;
using TrayTra.Core.Settings;

namespace TrayTra.Core.Recording;

public enum SessionState
{
    /// <summary>Audio is being captured right now (or the app crashed while capturing).</summary>
    Recording,
    /// <summary>Capture finished; waiting for / undergoing transcription.</summary>
    Queued,
}

/// <summary>
/// session.json, written next to the temp WAV files in
/// %LocalAppData%\TrayTra\recording-temp\&lt;session-id&gt;\. It survives crashes, so
/// crash recovery (Phase 2) can find unfinished recordings and re-queue them.
/// </summary>
public sealed class SessionManifest
{
    public const string FileName = "session.json";

    public required string Id { get; init; }
    public required RecordingMode Mode { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? StoppedAt { get; set; }
    public SessionState State { get; set; } = SessionState.Recording;
    public TranscriptLanguage Language { get; set; }

    /// <summary>File names (relative to the session folder) and their labels, e.g. mic.wav → "Me".</summary>
    public List<TrackInfo> Tracks { get; init => field = value ?? new(); } = new(); // JSON null → empty

    /// <param name="Source">What the track captured. Phase 1 manifests have no Source: they are mic-only.</param>
    public sealed record TrackInfo(string Label, string FileName, RecordingMode Source = RecordingMode.Mic);

    public const string MicFile = "mic.wav";
    public const string DeviceFile = "device.wav";

    /// <summary>The tracks a mode records: Mic → mic.wav, Device → device.wav, Both → both (SPEC §3).</summary>
    public static List<TrackInfo> TracksFor(RecordingMode mode, string micLabel, string deviceLabel) => mode switch
    {
        RecordingMode.Mic => new() { new TrackInfo(micLabel, MicFile, RecordingMode.Mic) },
        RecordingMode.Device => new() { new TrackInfo(deviceLabel, DeviceFile, RecordingMode.Device) },
        _ => new()
        {
            new TrackInfo(micLabel, MicFile, RecordingMode.Mic),
            new TrackInfo(deviceLabel, DeviceFile, RecordingMode.Device),
        },
    };

    /// <summary>Folder-safe, sortable id: 20261120-214503-mic-ab12.</summary>
    public static string NewId(DateTimeOffset startedAt, RecordingMode mode) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{startedAt.LocalDateTime:yyyyMMdd-HHmmss}-{Naming.FileNamer.ModeToken(mode)}-{Guid.NewGuid().ToString("N")[..4]}");

    public void Save(string sessionDir)
    {
        string path = Path.Combine(sessionDir, FileName);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, SettingsStore.JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public static SessionManifest? TryLoad(string sessionDir)
    {
        try
        {
            string path = Path.Combine(sessionDir, FileName);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<SessionManifest>(File.ReadAllText(path), SettingsStore.JsonOptions)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }
}
