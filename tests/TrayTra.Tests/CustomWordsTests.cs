using TrayTra.Core.Settings;
using TrayTra.Core.Text;

namespace TrayTra.Tests;

public class CustomWordsTests
{
    [Fact]
    public void Plain_word_becomes_a_spelling_rule()
    {
        var rules = CustomWords.Parse(new[] { "  TrayTra  " });
        Assert.Equal(new[] { new TextRule("TrayTra", "TrayTra") }, rules);
    }

    [Theory]
    [InlineData("tray tra => TrayTra")]
    [InlineData("tray   tra->TrayTra")]
    [InlineData("tray tra → TrayTra")]
    public void Arrow_lines_become_replacements(string line)
    {
        var rules = CustomWords.Parse(new[] { line });
        Assert.Equal(new[] { new TextRule("tray tra", "TrayTra") }, rules);
    }

    [Fact]
    public void Comments_blank_lines_and_bad_lines_are_skipped_with_reasons()
    {
        var rules = CustomWords.Parse(new[] { "# my words", "", "=> nothing", "gonna =>", "ok", "OK => dup" }, out var problems);
        Assert.Equal(new[] { new TextRule("ok", "ok") }, rules);
        Assert.Equal(3, problems.Count);
        Assert.Contains(problems, p => p.StartsWith("Line 3:"));
        Assert.Contains(problems, p => p.StartsWith("Line 4:"));
        Assert.Contains(problems, p => p.StartsWith("Line 6:") && p.Contains("already"));
    }

    [Fact]
    public void Only_the_first_arrow_splits_so_the_target_may_contain_one()
    {
        var rules = CustomWords.Parse(new[] { "arrow => a => b" });
        Assert.Equal("a => b", Assert.Single(rules).To);
    }

    [Fact]
    public void Too_many_entries_are_capped()
    {
        var lines = Enumerable.Range(0, CustomWords.MaxEntries + 5).Select(i => $"word{i}");
        var rules = CustomWords.Parse(lines, out var problems);
        Assert.Equal(CustomWords.MaxEntries, rules.Count);
        Assert.Single(problems);
    }

    [Fact]
    public void Normalize_cleans_the_stored_list_and_clamps_the_volume()
    {
        var s = new AppSettings();
        s.Transcription.CustomWords = new List<string> { "  a ", "", "b\t\u0007", null! };
        s.Sounds = null!;
        SettingsStore.Normalize(s);
        Assert.Equal(new[] { "a", "b" }, s.Transcription.CustomWords);
        Assert.Equal(50, s.Sounds.Volume);

        s.Sounds.Volume = 250;
        SettingsStore.Normalize(s);
        Assert.Equal(100, s.Sounds.Volume);
    }

    [Fact]
    public void New_settings_have_safe_defaults_and_survive_a_round_trip()
    {
        var s = new AppSettings();
        Assert.True(s.General.ShowRecordingPill);
        Assert.Equal(PillPosition.BottomCenter, s.General.PillPosition);
        Assert.True(s.Sounds.Enabled);
        Assert.False(s.Output.PasteIntoActiveWindow);
        Assert.False(s.Output.SaveSrt);

        s.Transcription.CustomWords.Add("x => y");
        s.Output.SaveSrt = true;
        var copy = SettingsStore.Clone(s);
        Assert.Equal(new[] { "x => y" }, copy.Transcription.CustomWords);
        Assert.True(copy.Output.SaveSrt);
    }

    [Fact]
    public void Settings_window_merge_keeps_an_edited_word_list()
    {
        var opened = new AppSettings();
        var edited = SettingsStore.Clone(opened);
        edited.Transcription.CustomWords = new List<string> { "TrayTra" };
        var current = SettingsStore.Clone(opened);
        current.Sounds.Enabled = false; // changed from the tray menu meanwhile

        var merged = SettingsMerge.ApplyChanges(opened, edited, current);
        Assert.Equal(new[] { "TrayTra" }, merged.Transcription.CustomWords);
        Assert.False(merged.Sounds.Enabled);
    }
}
