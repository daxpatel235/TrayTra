using System.Globalization;
using System.Text;
using TrayTra.Core.Settings;

namespace TrayTra.Core.Naming;

/// <summary>
/// Builds transcript file names from the user's pattern (SPEC §5).
/// Tokens: {date} → 2026-11-20, {time} → 21-45-03, {mode} → mic|device|both, {lang} → en|hi|hinglish|auto.
/// </summary>
public static class FileNamer
{
    public static string ModeToken(RecordingMode mode) => mode switch
    {
        RecordingMode.Mic => "mic",
        RecordingMode.Device => "device",
        RecordingMode.Both => "both",
        _ => "rec",
    };

    public static string LanguageToken(TranscriptLanguage lang) => lang switch
    {
        TranscriptLanguage.English => "en",
        TranscriptLanguage.Hindi => "hi",
        TranscriptLanguage.Hinglish => "hinglish",
        _ => "auto",
    };

    /// <summary>Expands the pattern into a safe file name WITHOUT extension.</summary>
    public static string Expand(string pattern, DateTime startedLocal, RecordingMode mode, TranscriptLanguage lang)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            pattern = "transcript_{date}_{time}_{mode}";

        string name = pattern
            // Invariant: Thai or Hijri calendars would otherwise give "2569-…" or "1448-…" names.
            .Replace("{date}", startedLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{time}", startedLocal.ToString("HH-mm-ss", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{mode}", ModeToken(mode), StringComparison.OrdinalIgnoreCase)
            .Replace("{lang}", LanguageToken(lang), StringComparison.OrdinalIgnoreCase);

        return Sanitize(name);
    }

    /// <summary>Replaces characters Windows forbids in file names and trims trailing dots/spaces.</summary>
    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);

        string result = sb.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length == 0)
            result = "transcript";

        // Reserved device names (CON, NUL, COM1 …) can't be file names on Windows.
        string stem = result.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
            result = "_" + result;

        return result.Length > 150 ? result[..150] : result;
    }

    /// <summary>
    /// Returns a full path in <paramref name="folder"/> that doesn't exist yet:
    /// name.txt, then name_2.txt, name_3.txt …  Every recording gets a NEW file.
    /// </summary>
    public static string MakeUnique(string folder, string baseName, string extension, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        if (!extension.StartsWith('.'))
            extension = "." + extension;

        string candidate = Path.Combine(folder, baseName + extension);
        for (int i = 2; exists(candidate); i++)
            candidate = Path.Combine(folder, $"{baseName}_{i}{extension}");
        return candidate;
    }
}
