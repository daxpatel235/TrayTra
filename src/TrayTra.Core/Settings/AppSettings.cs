using System.Text.Json.Serialization;

namespace TrayTra.Core.Settings;

// Settings model persisted as %AppData%\TrayTra\settings.json.
// Phase 1 contains what the core features need; later phases add fields (and, when a field's
// meaning changes, a migration step in SettingsStore). Missing fields always fall back to the
// defaults below, so older files load fine.

public enum RecordingMode { Mic, Device, Both }

/// <summary>How a recording shortcut behaves (SPEC §3).</summary>
public enum TriggerBehavior
{
    /// <summary>Press once to start, press again to stop.</summary>
    Toggle,
    /// <summary>Record while the keys are held.</summary>
    PushToTalk,
    /// <summary>Tap = toggle, hold = push-to-talk.</summary>
    Smart,
}

public enum ThemePreference { FollowWindows, Light, Dark }

public enum TranscriptLanguage { Auto, English, Hindi, Hinglish }

public enum TimestampMode { Off, EveryLine, EveryParagraph }

public enum TextLayout { Paragraphs, SentencePerLine }

public enum TrayClickAction { None, ShowMenu, OpenTranscriptsFolder, OpenLastTranscript, ToggleMic }

public sealed class AppSettings
{
    /// <summary>Current schema version. Bump when a migration is added.</summary>
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public GeneralSettings General { get; set; } = new();
    public ShortcutSettings Shortcuts { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public TranscriptionSettings Transcription { get; set; } = new();
    public OutputSettings Output { get; set; } = new();
    public AdvancedSettings Advanced { get; set; } = new();
}

public sealed class GeneralSettings
{
    public ThemePreference Theme { get; set; } = ThemePreference.FollowWindows;
    public bool StartupNotification { get; set; } = true;
    public TrayClickAction LeftClick { get; set; } = TrayClickAction.ShowMenu;
    public TrayClickAction DoubleClick { get; set; } = TrayClickAction.OpenTranscriptsFolder;
}

public sealed class ShortcutSettings
{
    public string Mic { get; set; } = "Ctrl+Alt+M";
    public string Device { get; set; } = "Ctrl+Alt+D";
    public string Both { get; set; } = "Ctrl+Alt+B";
    public string PauseResume { get; set; } = "Ctrl+Alt+P";
    public string Cancel { get; set; } = "Ctrl+Alt+X";
    public string OpenLastTranscript { get; set; } = "Ctrl+Alt+O";
    public string PauseAllShortcuts { get; set; } = "Ctrl+Alt+F12";

    public TriggerBehavior MicBehavior { get; set; } = TriggerBehavior.PushToTalk;
    public TriggerBehavior DeviceBehavior { get; set; } = TriggerBehavior.Toggle;
    public TriggerBehavior BothBehavior { get; set; } = TriggerBehavior.Toggle;

    /// <summary>Push-to-talk presses shorter than this are ignored (recording discarded).</summary>
    public double MinPushToTalkSeconds { get; set; } = 0.5;

    /// <summary>Remembered state of "Pause All Shortcuts".</summary>
    public bool AllPaused { get; set; }
}

public sealed class AudioSettings
{
    /// <summary>WASAPI endpoint id of the microphone; null = follow the Windows default device.</summary>
    public string? MicrophoneDeviceId { get; set; }

    /// <summary>
    /// WASAPI endpoint id of the output (speakers/headphones) whose sound Device mode records;
    /// null = the Windows default output, followed when it changes mid-recording.
    /// </summary>
    public string? OutputDeviceId { get; set; }

    /// <summary>Stop automatically after this many minutes of silence; 0 = off.</summary>
    public int AutoStopSilenceMinutes { get; set; } = 10;

    /// <summary>Maximum recording length in minutes; 0 = unlimited.</summary>
    public int MaxLengthMinutes { get; set; }
}

public sealed class TranscriptionSettings
{
    public TranscriptLanguage Language { get; set; } = TranscriptLanguage.English;

    /// <summary>Threads used by the speech model; 0 = automatic.</summary>
    public int CpuThreads { get; set; }

    /// <summary>Silero VAD speech probability threshold (0.1–0.9). Higher = stricter.</summary>
    public double VadThreshold { get; set; } = 0.5;

    /// <summary>Speaker label for the microphone track in Both-mode transcripts.</summary>
    public string MicLabel { get; set; } = "Me";

    /// <summary>Speaker label for the device (system audio) track in Both-mode transcripts.</summary>
    public string DeviceLabel { get; set; } = "Device";

    /// <summary>Seconds the worker stays alive (model loaded) after its last job.</summary>
    public int WorkerIdleTimeoutSeconds { get; set; } = 60;

    [JsonIgnore]
    public int EffectiveCpuThreads =>
        CpuThreads > 0 ? CpuThreads : Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
}

public sealed class OutputSettings
{
    public string Folder { get; set; } = AppPaths.DefaultTranscriptsDir;

    /// <summary>Tokens: {date} {time} {mode} {lang}. The extension is added automatically.</summary>
    public string FileNamePattern { get; set; } = "transcript_{date}_{time}_{mode}";

    public bool IncludeHeader { get; set; }
    public TimestampMode Timestamps { get; set; } = TimestampMode.Off;
    public TextLayout Layout { get; set; } = TextLayout.Paragraphs;

    // After-save actions (SPEC §5).
    public bool NotifyOnSave { get; set; } = true;
    public bool OpenFileAfterSave { get; set; }
    public bool CopyToClipboard { get; set; }
}

public sealed class AdvancedSettings
{
    /// <summary>Serilog level name: Verbose, Debug, Information, Warning, Error.</summary>
    public string LogLevel { get; set; } = "Information";
}
