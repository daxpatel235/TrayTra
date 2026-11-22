using TrayTra.Core.Settings;

namespace TrayTra.Tests;

public class SettingsMergeTests
{
    [Fact]
    public void Saving_the_settings_window_keeps_changes_made_from_the_tray_meanwhile()
    {
        var opened = new AppSettings();
        var edited = SettingsStore.Clone(opened);
        edited.Output.IncludeHeader = !opened.Output.IncludeHeader; // changed in the window

        var live = SettingsStore.Clone(opened);
        live.Shortcuts.AllPaused = true;                            // Ctrl+Alt+F12 while the window was open
        live.Transcription.Language = TranscriptLanguage.Hindi;     // tray menu → Language

        var merged = SettingsMerge.ApplyChanges(opened, edited, live);

        Assert.Equal(edited.Output.IncludeHeader, merged.Output.IncludeHeader);
        Assert.True(merged.Shortcuts.AllPaused);
        Assert.Equal(TranscriptLanguage.Hindi, merged.Transcription.Language);
    }

    [Fact]
    public void A_field_changed_in_both_places_takes_the_window_value()
    {
        var opened = new AppSettings();
        var edited = SettingsStore.Clone(opened);
        edited.Transcription.Language = TranscriptLanguage.Hinglish;
        var live = SettingsStore.Clone(opened);
        live.Transcription.Language = TranscriptLanguage.Hindi;

        Assert.Equal(TranscriptLanguage.Hinglish, SettingsMerge.ApplyChanges(opened, edited, live).Transcription.Language);
    }
}
