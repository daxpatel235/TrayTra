using TrayTra.Core.Naming;
using TrayTra.Core.Settings;

namespace TrayTra.Tests;

public class FileNamerTests
{
    private static readonly DateTime Start = new(2026, 11, 20, 21, 45, 3);

    [Fact]
    public void Default_pattern_matches_spec_example()
    {
        string name = FileNamer.Expand("transcript_{date}_{time}_{mode}", Start, RecordingMode.Both, TranscriptLanguage.English);
        Assert.Equal("transcript_2026-11-20_21-45-03_both", name);
    }

    [Theory]
    [InlineData(TranscriptLanguage.English, "en")]
    [InlineData(TranscriptLanguage.Hindi, "hi")]
    [InlineData(TranscriptLanguage.Hinglish, "hinglish")]
    [InlineData(TranscriptLanguage.Auto, "auto")]
    public void Lang_token(TranscriptLanguage lang, string expected)
    {
        Assert.Equal($"x_{expected}", FileNamer.Expand("x_{lang}", Start, RecordingMode.Mic, lang));
    }

    [Fact]
    public void Tokens_are_case_insensitive()
    {
        Assert.Equal("mic-2026-11-20", FileNamer.Expand("{MODE}-{Date}", Start, RecordingMode.Mic, TranscriptLanguage.English));
    }

    [Fact]
    public void Empty_pattern_falls_back_to_default()
    {
        Assert.Equal("transcript_2026-11-20_21-45-03_device",
            FileNamer.Expand("  ", Start, RecordingMode.Device, TranscriptLanguage.English));
    }

    [Theory]
    [InlineData("a:b*c?d", "a_b_c_d")]
    [InlineData("notes/{mode}", "notes_mic")]
    [InlineData("trailing. ", "trailing")]
    [InlineData("CON", "_CON")]
    [InlineData("com1", "_com1")]
    [InlineData("console", "console")]
    [InlineData("...", "transcript")]
    public void Sanitizes_invalid_names(string pattern, string expected)
    {
        Assert.Equal(expected, FileNamer.Expand(pattern, Start, RecordingMode.Mic, TranscriptLanguage.English));
    }

    [Fact]
    public void MakeUnique_never_reuses_an_existing_name()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine("C:\\t", "a.txt"),
            Path.Combine("C:\\t", "a_2.txt"),
        };
        Assert.Equal(Path.Combine("C:\\t", "a_3.txt"), FileNamer.MakeUnique("C:\\t", "a", "txt", existing.Contains));
        Assert.Equal(Path.Combine("C:\\t", "b.txt"), FileNamer.MakeUnique("C:\\t", "b", ".txt", existing.Contains));
    }
}
