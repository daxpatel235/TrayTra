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

        string text;
        try
        {
            text = ReadWithRetry(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked by another program or not readable: use defaults this time, keep the file as it is.
            LastLoadError = $"settings.json couldn't be read ({ex.Message}).";
            return new AppSettings();
        }

        try
        {
            var root = JsonNode.Parse(text,
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                as JsonObject ?? throw new JsonException("settings.json is not a JSON object.");

            bool migrated = Migrate(root);
            var settings = root.Deserialize<AppSettings>(JsonOptions) ?? new AppSettings();
            Normalize(settings);
            if (migrated)
            {
                try { Save(settings); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* migrated in memory; saved next time */ }
            }
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException or FormatException)
        {
            LastLoadError = ex.Message;
            try { File.Copy(_path, _path + ".bad", overwrite: true); }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException) { /* best effort */ }
            return new AppSettings();
        }
    }

    /// <summary>An editor or sync client may hold the file for a moment: retry briefly.</summary>
    private static string ReadWithRetry(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(100);
            }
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

        // v1 → v2: notification switches move into their own "Notifications" section.
        //   General.StartupNotification → Notifications.AppStarted
        //   Output.NotifyOnSave         → Notifications.TranscriptSaved and .NothingSaved
        if (version < 2)
        {
            var notifications = root["Notifications"] as JsonObject ?? new JsonObject();
            if (TakeBool(root["General"] as JsonObject, "StartupNotification") is bool startup)
                notifications["AppStarted"] = startup;
            if (TakeBool(root["Output"] as JsonObject, "NotifyOnSave") is bool onSave)
            {
                notifications["TranscriptSaved"] = onSave;
                notifications["NothingSaved"] = onSave;
            }
            if (notifications.Count > 0)
                root["Notifications"] = notifications;
            version = 2;
        }

        // Future steps go here, one per schema bump, e.g.:
        // if (version < 3) { /* rename/convert fields in `root` */ version = 3; }

        root["SchemaVersion"] = version;
        return true;
    }

    /// <summary>Removes a property (case-insensitive) and returns its value when it was a boolean.</summary>
    private static bool? TakeBool(JsonObject? section, string name)
    {
        if (section is null)
            return null;
        string? key = section.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        if (key is null)
            return null;
        var node = section[key];
        section.Remove(key);
        return node is JsonValue v && v.TryGetValue(out bool b) ? b : null;
    }

    /// <summary>Clamps out-of-range values a user may have typed by hand.</summary>
    public static void Normalize(AppSettings s)
    {
        s.General ??= new();
        s.Shortcuts ??= new();
        s.Audio ??= new();
        s.Transcription ??= new();
        s.Output ??= new();
        s.Notifications ??= new();
        s.Sounds ??= new();
        s.Advanced ??= new();
        foreach (object section in new object[] { s.General, s.Shortcuts, s.Audio, s.Transcription, s.Output, s.Notifications, s.Sounds, s.Advanced })
            ResetUndefinedEnums(section);

        s.Sounds.Volume = Math.Clamp(s.Sounds.Volume, 0, 100);
        s.Transcription.CustomWords = Text.CustomWords.Clean(s.Transcription.CustomWords);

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

    /// <summary>
    /// JSON accepts numbers for enums ("Language": 42): an undefined value goes back to the section's
    /// default instead of silently behaving like some other option.
    /// </summary>
    private static void ResetUndefinedEnums(object section)
    {
        object? defaults = null;
        foreach (var p in section.GetType().GetProperties())
        {
            if (!p.PropertyType.IsEnum || !p.CanRead || !p.CanWrite || p.PropertyType.IsDefined(typeof(FlagsAttribute), false))
                continue; // flags combine values, so IsDefined doesn't apply
            object value = p.GetValue(section)!;
            if (!Enum.IsDefined(p.PropertyType, value))
                p.SetValue(section, p.GetValue(defaults ??= Activator.CreateInstance(section.GetType())!));
        }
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
