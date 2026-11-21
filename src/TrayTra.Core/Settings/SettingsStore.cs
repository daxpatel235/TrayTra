using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TrayTra.Core.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON.
/// <list type="bullet">
/// <item>Missing file → defaults.</item>
/// <item>Corrupt file → copied to <c>settings.json.bad</c>, defaults used (never crash on bad settings).</item>
/// <item>Older schema → migrated step by step to <see cref="AppSettings.CurrentSchemaVersion"/>.</item>
/// <item>Saves are atomic (write to a temp file, then replace).</item>
/// </list>
/// </summary>
public sealed class SettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly string _path;

    public SettingsStore(string path) => _path = path;

    public string FilePath => _path;

    /// <summary>Set when the last <see cref="Load"/> had to discard a corrupt file.</summary>
    public string? LastLoadError { get; private set; }

    public AppSettings Load()
    {
        LastLoadError = null;
        if (!File.Exists(_path))
            return new AppSettings();

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(_path),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                as JsonObject ?? throw new JsonException("settings.json is not a JSON object.");

            bool migrated = Migrate(root);
            var settings = root.Deserialize<AppSettings>(JsonOptions) ?? new AppSettings();
            Normalize(settings);
            if (migrated)
                Save(settings);
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException or FormatException)
        {
            LastLoadError = ex.Message;
            try { File.Copy(_path, _path + ".bad", overwrite: true); } catch (IOException) { /* best effort */ }
            return new AppSettings();
        }
    }

    /// <summary>Deep copy, so an editor can change settings without touching the live ones until Apply.</summary>
    public static AppSettings Clone(AppSettings s) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, JsonOptions), JsonOptions)!;

    public void Save(AppSettings settings)
    {
        settings.SchemaVersion = AppSettings.CurrentSchemaVersion;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tmp, _path, overwrite: true);
    }

    /// <summary>
    /// Upgrades an older settings document in place. Each step moves the document from version N to N+1.
    /// Returns true when anything changed.
    /// </summary>
    internal static bool Migrate(JsonObject root)
    {
        int version = root["SchemaVersion"]?.GetValue<int>() ?? 0;
        if (version >= AppSettings.CurrentSchemaVersion)
            return false;

        // v0 → v1: a file without "SchemaVersion" (hand-written or copied from docs).
        // Field layout is identical; only the version stamp is added.
        if (version < 1)
            version = 1;

        // Future steps go here, one per schema bump, e.g.:
        // if (version < 2) { /* rename/convert fields in `root` */ version = 2; }

        root["SchemaVersion"] = version;
        return true;
    }

    /// <summary>Clamps out-of-range values a user may have typed by hand.</summary>
    public static void Normalize(AppSettings s)
    {
        s.General ??= new();
        s.Shortcuts ??= new();
        s.Audio ??= new();
        s.Transcription ??= new();
        s.Output ??= new();
        s.Advanced ??= new();

        s.Shortcuts.MinPushToTalkSeconds = Math.Clamp(s.Shortcuts.MinPushToTalkSeconds, 0, 5);
        s.Audio.AutoStopSilenceMinutes = Math.Max(0, s.Audio.AutoStopSilenceMinutes);
        s.Audio.MaxLengthMinutes = Math.Max(0, s.Audio.MaxLengthMinutes);
        s.Transcription.CpuThreads = Math.Clamp(s.Transcription.CpuThreads, 0, 64);
        s.Transcription.VadThreshold = Math.Clamp(s.Transcription.VadThreshold, 0.1, 0.9);
        s.Transcription.WorkerIdleTimeoutSeconds = Math.Clamp(s.Transcription.WorkerIdleTimeoutSeconds, 0, 3600);
        s.Transcription.MicLabel = CleanLabel(s.Transcription.MicLabel, "Me");
        s.Transcription.DeviceLabel = CleanLabel(s.Transcription.DeviceLabel, "Device");
        if (string.Equals(s.Transcription.MicLabel, s.Transcription.DeviceLabel, StringComparison.OrdinalIgnoreCase))
            s.Transcription.DeviceLabel += " 2"; // the two tracks must stay distinguishable
        if (string.IsNullOrWhiteSpace(s.Output.Folder))
            s.Output.Folder = AppPaths.DefaultTranscriptsDir;
        if (string.IsNullOrWhiteSpace(s.Output.FileNamePattern))
            s.Output.FileNamePattern = new OutputSettings().FileNamePattern;
    }

    /// <summary>Speaker labels appear as "[Label]:" — keep them short, single-line and bracket-free.</summary>
    internal static string CleanLabel(string? label, string fallback)
    {
        string cleaned = new string((label ?? "").Where(c => !char.IsControl(c) && c is not '[' and not ']').ToArray()).Trim();
        if (cleaned.Length > 30)
            cleaned = cleaned[..30].TrimEnd();
        return cleaned.Length == 0 ? fallback : cleaned;
    }
}
