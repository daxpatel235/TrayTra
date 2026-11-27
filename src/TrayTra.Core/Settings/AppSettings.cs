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
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public GeneralSettings General { get; set; } = new();
    public ShortcutSettings Shortcuts { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public TranscriptionSettings Transcription { get; set; } = new();
    public OutputSettings Output { get; set; } = new();
    public NotificationSettings Notifications { get; set; } = new();
    public SoundSettings Sounds { get; set; } = new();
    public AdvancedSettings Advanced { get; set; } = new();
}

public sealed class GeneralSettings
{
    public ThemePreference Theme { get; set; } = ThemePreference.FollowWindows;

    /// <summary>
    /// See-through "glass" menus and Settings window, tinted with the wallpaper's colour (Windows 11
    /// acrylic; macOS vibrancy). On by default on macOS, where it is the system look; an opt-in elsewhere.
    /// </summary>
    public bool GlassEffect { get; set; } = OperatingSystem.IsMacOS();

    public TrayClickAction LeftClick { get; set; } = TrayClickAction.ShowMenu;
    public TrayClickAction DoubleClick { get; set; } = TrayClickAction.OpenTranscriptsFolder;

    /// <summary>
    /// A small floating bar while recording: mode, time, voice level and pause/stop/cancel buttons,
    /// then "Transcribing…" and "Saved". It never takes the keyboard focus from the app you type in.
    /// </summary>
    public bool ShowRecordingPill { get; set; } = true;
    public PillPosition PillPosition { get; set; } = PillPosition.BottomCenter;
}

/// <summary>Where the recording bar appears, on the screen with the mouse pointer.</summary>
public enum PillPosition { BottomCenter, TopCenter, BottomRight, TopRight }

/// <summary>Short sounds when a recording starts, stops or is cancelled.</summary>
public sealed class SoundSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>0–100.</summary>
    public int Volume { get; set; } = 50;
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

    /// <summary>
    /// Load the model when a recording starts and transcribe while recording, so the transcript is
    /// ready about a second after you stop (instead of after model load + full decoding).
    /// </summary>
    public bool TranscribeWhileRecording { get; set; } = true;

    /// <summary>Speaker label for the microphone track in Both-mode transcripts.</summary>
    public string MicLabel { get; set; } = "Me";

    /// <summary>Speaker label for the device (system audio) track in Both-mode transcripts.</summary>
    public string DeviceLabel { get; set; } = "Device";

    /// <summary>
    /// Custom words, one entry per line: "TrayTra" (spelled your way) or "tray tra =&gt; TrayTra"
    /// (what the model writes =&gt; what you want). See <see cref="Text.CustomWords"/>.
    /// </summary>
    public List<string> CustomWords { get; set; } = new();

    /// <summary>Seconds the worker stays alive (model loaded) after its last job.</summary>
    public int WorkerIdleTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// The CPU thread budget for transcription. Auto (0) = the PC's physical performance cores, at
    /// most 8: measured on FLEURS, hyper-threads and efficiency cores make decoding slower, not
    /// faster, and so does going past ~8. The worker splits the budget into parallel decoders
    /// where that is faster (asr.decoder_layout).
    /// </summary>
    [JsonIgnore]
    public int EffectiveCpuThreads =>
        CpuThreads > 0 ? CpuThreads : Math.Clamp(CpuInfo.PerformanceCores, 1, 8);
}

public sealed class OutputSettings
{
    public string Folder { get; set; } = AppPaths.DefaultTranscriptsDir;

    /// <summary>Tokens: {date} {time} {mode} {lang}. The extension is added automatically.</summary>
    public string FileNamePattern { get; set; } = "transcript_{date}_{time}_{mode}";

    public bool IncludeHeader { get; set; }
    public TimestampMode Timestamps { get; set; } = TimestampMode.Off;
    public TextLayout Layout { get; set; } = TextLayout.Paragraphs;

    // After-save actions (SPEC §5). The "Transcript saved" notification is in NotificationSettings.
    public bool OpenFileAfterSave { get; set; }
    public bool CopyToClipboard { get; set; }

    /// <summary>
    /// Type the text into the app you were in when the recording started (dictation). Only when that
    /// app is still in front; otherwise the text is put on the clipboard instead.
    /// </summary>
    public bool PasteIntoActiveWindow { get; set; }

    /// <summary>Also save subtitles (.srt) with the same name as the transcript.</summary>
    public bool SaveSrt { get; set; }
}

/// <summary>What a notification is about; each kind except <see cref="Always"/> can be switched off.</summary>
public enum NotificationKind
{
    AppStarted,
    RecordingStarted,
    RecordingPaused,
    RecordingStopped,
    TranscriptSaved,
    NothingSaved,
    RecordingDiscarded,
    ShortcutsPaused,
    AudioDeviceChanged,
    /// <summary>
    /// Always shown: errors and problems (couldn't record, transcription failed, device lost…) and
    /// replies to something the user just did (e.g. "No transcripts yet").
    /// </summary>
    Always,
}

/// <summary>Which events show a Windows notification. Everything is on by default.</summary>
public sealed class NotificationSettings
{
    /// <summary>TrayTra started (with the shortcuts to use).</summary>
    public bool AppStarted { get; set; } = true;
    /// <summary>A recording started (with how to stop it).</summary>
    public bool RecordingStarted { get; set; } = true;
    /// <summary>A recording was paused or resumed.</summary>
    public bool RecordingPaused { get; set; } = true;
    /// <summary>A recording stopped (by you, after silence, or at the maximum length) and is being transcribed.</summary>
    public bool RecordingStopped { get; set; } = true;
    /// <summary>A transcript was saved (click the notification to open it).</summary>
    public bool TranscriptSaved { get; set; } = true;
    /// <summary>A recording had no speech, so nothing was saved.</summary>
    public bool NothingSaved { get; set; } = true;
    /// <summary>A recording was cancelled, or a push-to-talk press was too short.</summary>
    public bool RecordingDiscarded { get; set; } = true;
    /// <summary>All shortcuts were paused or turned back on.</summary>
    public bool ShortcutsPaused { get; set; } = true;
    /// <summary>The microphone or output changed during a recording, or a fallback device was used.</summary>
    public bool AudioDeviceChanged { get; set; } = true;

    public bool IsEnabled(NotificationKind kind) => kind switch
    {
        NotificationKind.AppStarted => AppStarted,
        NotificationKind.RecordingStarted => RecordingStarted,
        NotificationKind.RecordingPaused => RecordingPaused,
        NotificationKind.RecordingStopped => RecordingStopped,
        NotificationKind.TranscriptSaved => TranscriptSaved,
        NotificationKind.NothingSaved => NothingSaved,
        NotificationKind.RecordingDiscarded => RecordingDiscarded,
        NotificationKind.ShortcutsPaused => ShortcutsPaused,
        NotificationKind.AudioDeviceChanged => AudioDeviceChanged,
        _ => true, // NotificationKind.Always
    };
}

public sealed class AdvancedSettings
{
    /// <summary>Serilog level name: Verbose, Debug, Information, Warning, Error.</summary>
    public string LogLevel { get; set; } = "Information";
}
