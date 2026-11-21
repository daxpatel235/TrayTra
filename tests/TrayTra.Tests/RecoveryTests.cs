using TrayTra.Core.Recording;
using TrayTra.Core.Settings;

namespace TrayTra.Tests;

public sealed class RecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "traytra-tests", Guid.NewGuid().ToString("N"));

    public RecoveryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string MakeSession(RecordingMode mode, SessionState state, params (string File, int Bytes)[] files)
    {
        var started = new DateTimeOffset(2026, 11, 20, 21, 45, 3, TimeSpan.FromHours(5.5));
        var m = new SessionManifest
        {
            Id = SessionManifest.NewId(started, mode),
            Mode = mode,
            StartedAt = started,
            State = state,
            Tracks = SessionManifest.TracksFor(mode, "Me", "Device"),
        };
        string dir = Path.Combine(_root, m.Id);
        Directory.CreateDirectory(dir);
        m.Save(dir);
        foreach (var (file, bytes) in files)
            File.WriteAllBytes(Path.Combine(dir, file), new byte[bytes]);
        return dir;
    }

    [Fact]
    public void Tracks_for_each_mode_match_the_spec()
    {
        Assert.Equal(new[] { "mic.wav" }, SessionManifest.TracksFor(RecordingMode.Mic, "Me", "Device").Select(t => t.FileName));
        Assert.Equal(new[] { "device.wav" }, SessionManifest.TracksFor(RecordingMode.Device, "Me", "Device").Select(t => t.FileName));
        var both = SessionManifest.TracksFor(RecordingMode.Both, "Me", "Call");
        Assert.Equal(new[] { ("Me", "mic.wav", RecordingMode.Mic), ("Call", "device.wav", RecordingMode.Device) },
            both.Select(t => (t.Label, t.FileName, t.Source)));
    }

    [Fact]
    public void Finds_unfinished_sessions_with_their_usable_tracks()
    {
        string both = MakeSession(RecordingMode.Both, SessionState.Recording, ("mic.wav", 64_000), ("device.wav", 20));
        string mic = MakeSession(RecordingMode.Mic, SessionState.Queued, ("mic.wav", 32_000));

        var found = SessionRecovery.Find(_root);

        Assert.Equal(2, found.Count);
        var b = found.Single(f => f.Dir == both);
        Assert.Equal(new[] { "mic.wav" }, b.UsableTracks.Select(t => t.FileName)); // device.wav is header-only
        Assert.True(b.HasAudio);
        Assert.Equal(SessionState.Recording, b.Manifest.State);
        Assert.True(found.Single(f => f.Dir == mic).HasAudio);
    }

    [Fact]
    public void Session_without_audio_is_reported_as_such()
    {
        MakeSession(RecordingMode.Mic, SessionState.Recording, ("mic.wav", 44));
        var r = Assert.Single(SessionRecovery.Find(_root));
        Assert.False(r.HasAudio);
    }

    [Fact]
    public void Excluded_folders_and_folders_without_a_manifest_are_skipped()
    {
        string active = MakeSession(RecordingMode.Mic, SessionState.Recording, ("mic.wav", 64_000));
        Directory.CreateDirectory(Path.Combine(_root, "not-a-session"));
        var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(active) };
        Assert.Empty(SessionRecovery.Find(_root, exclude));
    }

    [Fact]
    public void Missing_temp_folder_means_nothing_to_recover()
    {
        Assert.Empty(SessionRecovery.Find(Path.Combine(_root, "does-not-exist")));
    }

    [Fact]
    public void Phase_1_manifests_without_track_source_load_as_mic()
    {
        string dir = Path.Combine(_root, "old");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, SessionManifest.FileName), """
            { "Id": "20261120-214503-mic-ab12", "Mode": "Mic", "StartedAt": "2026-11-20T21:45:03+05:30",
              "State": "Queued", "Language": "English", "Tracks": [ { "Label": "Me", "FileName": "mic.wav" } ] }
            """);
        var m = SessionManifest.TryLoad(dir);
        Assert.NotNull(m);
        Assert.Equal(RecordingMode.Mic, Assert.Single(m!.Tracks).Source);
    }

    [Theory]
    [InlineData("Me", "Me")]
    [InlineData("  Alice  ", "Alice")]
    [InlineData("[Boss]", "Boss")]
    [InlineData("two\nlines", "twolines")]
    [InlineData("", "Me")]
    [InlineData("   ", "Me")]
    [InlineData(null, "Me")]
    public void Speaker_labels_are_cleaned(string? input, string expected)
    {
        Assert.Equal(expected, SettingsStore.CleanLabel(input, "Me"));
    }

    [Fact]
    public void Speaker_labels_are_capped_and_kept_distinct()
    {
        var s = new AppSettings();
        s.Transcription.MicLabel = new string('x', 50);
        s.Transcription.DeviceLabel = new string('X', 50);
        SettingsStore.Normalize(s);
        Assert.Equal(30, s.Transcription.MicLabel.Length);
        Assert.NotEqual(s.Transcription.MicLabel, s.Transcription.DeviceLabel, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void New_audio_and_label_settings_have_spec_defaults()
    {
        var s = new AppSettings();
        Assert.Null(s.Audio.OutputDeviceId);
        Assert.Equal("Me", s.Transcription.MicLabel);
        Assert.Equal("Device", s.Transcription.DeviceLabel);
    }
}
