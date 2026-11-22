using System.Text.Json.Nodes;
using TrayTra.Core.Settings;

namespace TrayTra.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TrayTraTests", Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "settings.json");

    public SettingsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Undefined_option_numbers_reset_to_their_default()
    {
        File.WriteAllText(File_, """{ "SchemaVersion": 2, "Transcription": { "Language": 42 }, "Shortcuts": { "MicBehavior": 9 }, "General": { "Theme": 99 } }""");
        var s = new SettingsStore(File_).Load();
        Assert.Equal(new TranscriptionSettings().Language, s.Transcription.Language);
        Assert.Equal(new ShortcutSettings().MicBehavior, s.Shortcuts.MicBehavior);
        Assert.Equal(new GeneralSettings().Theme, s.General.Theme);
    }

    [Fact]
    public void A_locked_settings_file_gives_defaults_instead_of_crashing()
    {
        File.WriteAllText(File_, """{ "SchemaVersion": 2 }""");
        using var locked = new FileStream(File_, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var store = new SettingsStore(File_);
        var s = store.Load();
        Assert.NotNull(s);
        Assert.Contains("couldn't be read", store.LastLoadError);
    }

    [Fact]
    public void Missing_file_gives_spec_defaults()
    {
        var s = new SettingsStore(File_).Load();
        Assert.Equal("Ctrl+Alt+M", s.Shortcuts.Mic);
        Assert.Equal("Ctrl+Alt+D", s.Shortcuts.Device);
        Assert.Equal("Ctrl+Alt+B", s.Shortcuts.Both);
        Assert.Equal("Ctrl+Alt+P", s.Shortcuts.PauseResume);
        Assert.Equal("Ctrl+Alt+X", s.Shortcuts.Cancel);
        Assert.Equal("Ctrl+Alt+O", s.Shortcuts.OpenLastTranscript);
        Assert.Equal("Ctrl+Alt+F12", s.Shortcuts.PauseAllShortcuts);
        Assert.Equal(TriggerBehavior.PushToTalk, s.Shortcuts.MicBehavior);
        Assert.Equal(TriggerBehavior.Toggle, s.Shortcuts.DeviceBehavior);
        Assert.Equal(TriggerBehavior.Toggle, s.Shortcuts.BothBehavior);
        Assert.Equal(0.5, s.Shortcuts.MinPushToTalkSeconds);
        Assert.Equal(10, s.Audio.AutoStopSilenceMinutes);
        Assert.Equal(0, s.Audio.MaxLengthMinutes);
        Assert.Equal("transcript_{date}_{time}_{mode}", s.Output.FileNamePattern);
        Assert.EndsWith(Path.Combine("Documents", "Transcripts"), s.Output.Folder);
        Assert.Equal(TranscriptLanguage.English, s.Transcription.Language);
        Assert.Equal(ThemePreference.FollowWindows, s.General.Theme);
    }

    [Fact]
    public void Save_then_load_round_trips()
    {
        var store = new SettingsStore(File_);
        var s = new AppSettings();
        s.Shortcuts.Mic = "Ctrl+Shift+Space";
        s.Shortcuts.MicBehavior = TriggerBehavior.Smart;
        s.Output.Timestamps = TimestampMode.EveryLine;
        s.Audio.MicrophoneDeviceId = "{0.0.1.00000000}.{abc}";
        store.Save(s);

        var loaded = store.Load();
        Assert.Equal("Ctrl+Shift+Space", loaded.Shortcuts.Mic);
        Assert.Equal(TriggerBehavior.Smart, loaded.Shortcuts.MicBehavior);
        Assert.Equal(TimestampMode.EveryLine, loaded.Output.Timestamps);
        Assert.Equal("{0.0.1.00000000}.{abc}", loaded.Audio.MicrophoneDeviceId);
        Assert.False(File.Exists(File_ + ".tmp"));
    }

    [Fact]
    public void Enums_are_stored_as_readable_strings()
    {
        new SettingsStore(File_).Save(new AppSettings());
        string json = File.ReadAllText(File_);
        Assert.Contains("\"PushToTalk\"", json);
        Assert.Contains("\"FollowWindows\"", json);
    }

    [Fact]
    public void Corrupt_file_falls_back_to_defaults_and_keeps_a_backup()
    {
        File.WriteAllText(File_, "{ this is not json");
        var store = new SettingsStore(File_);
        var s = store.Load();
        Assert.Equal("Ctrl+Alt+M", s.Shortcuts.Mic);
        Assert.NotNull(store.LastLoadError);
        Assert.True(File.Exists(File_ + ".bad"));
    }

    [Fact]
    public void Partial_hand_written_file_keeps_defaults_for_missing_values()
    {
        File.WriteAllText(File_, """
            {
              // comments and trailing commas are allowed
              "SchemaVersion": 1,
              "Shortcuts": { "Mic": "Ctrl+Alt+N", "MicBehavior": "toggle", },
              "SomethingUnknown": 42,
            }
            """);
        var s = new SettingsStore(File_).Load();
        Assert.Equal("Ctrl+Alt+N", s.Shortcuts.Mic);
        Assert.Equal(TriggerBehavior.Toggle, s.Shortcuts.MicBehavior);
        Assert.Equal("Ctrl+Alt+D", s.Shortcuts.Device);
        Assert.Equal(10, s.Audio.AutoStopSilenceMinutes);
    }

    [Fact]
    public void Out_of_range_values_are_clamped()
    {
        File.WriteAllText(File_, """
            { "SchemaVersion": 1,
              "Shortcuts": { "MinPushToTalkSeconds": 99 },
              "Audio": { "AutoStopSilenceMinutes": -3 },
              "Transcription": { "VadThreshold": 5, "CpuThreads": -1 },
              "Output": { "Folder": "", "FileNamePattern": "" } }
            """);
        var s = new SettingsStore(File_).Load();
        Assert.Equal(5, s.Shortcuts.MinPushToTalkSeconds);
        Assert.Equal(0, s.Audio.AutoStopSilenceMinutes);
        Assert.Equal(0.9, s.Transcription.VadThreshold);
        Assert.Equal(0, s.Transcription.CpuThreads);
        Assert.False(string.IsNullOrWhiteSpace(s.Output.Folder));
        Assert.Equal("transcript_{date}_{time}_{mode}", s.Output.FileNamePattern);
    }

    [Fact]
    public void Unversioned_file_is_migrated_and_rewritten_with_a_version()
    {
        File.WriteAllText(File_, """{ "Shortcuts": { "Mic": "Ctrl+Alt+K" } }""");
        var s = new SettingsStore(File_).Load();
        Assert.Equal("Ctrl+Alt+K", s.Shortcuts.Mic);

        var root = JsonNode.Parse(File.ReadAllText(File_))!.AsObject();
        Assert.Equal(AppSettings.CurrentSchemaVersion, root["SchemaVersion"]!.GetValue<int>());
    }

    [Fact]
    public void Migrate_is_a_no_op_for_current_version()
    {
        var root = new JsonObject { ["SchemaVersion"] = AppSettings.CurrentSchemaVersion };
        Assert.False(SettingsStore.Migrate(root));
    }

    [Fact]
    public void All_notifications_are_on_by_default()
    {
        var n = new SettingsStore(File_).Load().Notifications;
        foreach (var kind in Enum.GetValues<NotificationKind>())
            Assert.True(n.IsEnabled(kind), kind.ToString());
    }

    [Fact]
    public void Problems_are_shown_even_when_every_switch_is_off()
    {
        var n = new NotificationSettings
        {
            AppStarted = false, RecordingStarted = false, RecordingPaused = false, RecordingStopped = false,
            TranscriptSaved = false, NothingSaved = false, RecordingDiscarded = false, ShortcutsPaused = false,
            AudioDeviceChanged = false,
        };
        foreach (var kind in Enum.GetValues<NotificationKind>())
            Assert.Equal(kind == NotificationKind.Always, n.IsEnabled(kind));
    }

    [Fact]
    public void Notification_switches_round_trip()
    {
        var store = new SettingsStore(File_);
        var s = new AppSettings();
        s.Notifications.RecordingStarted = false;
        s.Notifications.ShortcutsPaused = false;
        store.Save(s);

        var n = store.Load().Notifications;
        Assert.False(n.IsEnabled(NotificationKind.RecordingStarted));
        Assert.False(n.IsEnabled(NotificationKind.ShortcutsPaused));
        Assert.True(n.IsEnabled(NotificationKind.RecordingStopped));
    }

    [Fact]
    public void Version_1_notification_switches_move_to_the_notifications_section()
    {
        File.WriteAllText(File_, """
            { "SchemaVersion": 1,
              "General": { "Theme": "Dark", "StartupNotification": false },
              "Output": { "NotifyOnSave": false, "CopyToClipboard": true } }
            """);
        var s = new SettingsStore(File_).Load();
        Assert.False(s.Notifications.AppStarted);
        Assert.False(s.Notifications.TranscriptSaved);
        Assert.False(s.Notifications.NothingSaved);
        Assert.True(s.Notifications.RecordingStarted); // new switches start on
        Assert.Equal(ThemePreference.Dark, s.General.Theme);
        Assert.True(s.Output.CopyToClipboard);

        // The file is rewritten in the new layout, without the old fields.
        var root = JsonNode.Parse(File.ReadAllText(File_))!.AsObject();
        Assert.Equal(2, root["SchemaVersion"]!.GetValue<int>());
        Assert.Null(root["General"]!["StartupNotification"]);
        Assert.Null(root["Output"]!["NotifyOnSave"]);
        Assert.False(root["Notifications"]!["AppStarted"]!.GetValue<bool>());
    }

    [Fact]
    public void Version_1_file_without_notification_switches_keeps_them_on()
    {
        var root = new JsonObject { ["SchemaVersion"] = 1, ["General"] = new JsonObject { ["Theme"] = "Light" } };
        Assert.True(SettingsStore.Migrate(root));
        Assert.Null(root["Notifications"]);
        Assert.Equal(2, root["SchemaVersion"]!.GetValue<int>());
    }

    [Fact]
    public void Effective_cpu_threads_is_automatic_when_zero()
    {
        var t = new TranscriptionSettings { CpuThreads = 0 };
        Assert.InRange(t.EffectiveCpuThreads, 1, 8);
        t.CpuThreads = 3;
        Assert.Equal(3, t.EffectiveCpuThreads);
    }

    [Fact]
    public void Recent_list_is_deduplicated_and_capped()
    {
        var state = new AppState();
        for (int i = 1; i <= 7; i++)
            state.AddRecent($@"C:\t\{i}.txt");
        state.AddRecent(@"C:\T\3.TXT"); // same file, different case → moves to top

        Assert.Equal(AppState.MaxRecent, state.RecentTranscripts.Count);
        Assert.Equal(@"C:\T\3.TXT", state.RecentTranscripts[0]);
        Assert.Equal(@"C:\t\7.txt", state.RecentTranscripts[1]);
        Assert.Single(state.RecentTranscripts, p => p.EndsWith("3.txt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void State_round_trips_and_prunes_missing_files()
    {
        string path = Path.Combine(_dir, "state.json");
        string real = Path.Combine(_dir, "real.txt");
        File.WriteAllText(real, "x");
        var state = new AppState();
        state.AddRecent(Path.Combine(_dir, "gone.txt"));
        state.AddRecent(real);
        state.Save(path);

        var loaded = AppState.Load(path);
        loaded.PruneMissing(File.Exists);
        Assert.Equal(new[] { real }, loaded.RecentTranscripts);
    }
}
