namespace TrayTra.Core.Text;

/// <summary>One custom-words rule, as sent to the worker: replace <see cref="From"/> with <see cref="To"/>.</summary>
public sealed record TextRule(string From, string To);

/// <summary>
/// The custom words list (Settings → Transcription), one entry per line:
/// <list type="bullet">
/// <item><c>TrayTra</c>: a word or name spelled your way. Found in any capitals, written like this.</item>
/// <item><c>tray tra =&gt; TrayTra</c> (or <c>-&gt;</c>): what the model writes, then what you want instead.</item>
/// <item>Empty lines and lines starting with <c>#</c> are ignored.</item>
/// </list>
/// The worker applies the rules (src/TrayTra.Worker/traytra_worker/corrections.py): whole words,
/// case-insensitive, any spacing, all in one pass.
/// </summary>
public static class CustomWords
{
    public const int MaxEntries = 500;
    public const int MaxLength = 100;

    private static readonly string[] Arrows = { "=>", "->", "→" };

    /// <summary>Parses the lines into rules; <paramref name="problems"/> says which lines were skipped and why.</summary>
    public static IReadOnlyList<TextRule> Parse(IEnumerable<string>? lines, out IReadOnlyList<string> problems)
    {
        var rules = new List<TextRule>();
        var issues = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int number = 0;
        foreach (string raw in lines ?? Array.Empty<string>())
        {
            number++;
            string line = (raw ?? "").Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            string from, to;
            int at = -1, arrowLength = 0;
            foreach (var arrow in Arrows)
            {
                int i = line.IndexOf(arrow, StringComparison.Ordinal);
                if (i >= 0 && (at < 0 || i < at))
                    (at, arrowLength) = (i, arrow.Length);
            }
            if (at >= 0)
            {
                from = CollapseSpaces(line[..at]);
                to = CollapseSpaces(line[(at + arrowLength)..]);
            }
            else
            {
                from = to = CollapseSpaces(line);
            }

            if (!from.Any(char.IsLetterOrDigit))
            {
                issues.Add($"Line {number}: nothing to look for before the arrow.");
                continue;
            }
            if (to.Length == 0)
            {
                issues.Add($"Line {number}: nothing to write after the arrow.");
                continue;
            }
            if (from.Length > MaxLength || to.Length > MaxLength)
            {
                issues.Add($"Line {number}: longer than {MaxLength} characters.");
                continue;
            }
            if (!seen.Add(from))
            {
                issues.Add($"Line {number}: \"{from}\" is already in the list; the first one is used.");
                continue;
            }
            if (rules.Count == MaxEntries)
            {
                issues.Add($"Only the first {MaxEntries} entries are used.");
                break;
            }
            rules.Add(new TextRule(from, to));
        }
        problems = issues;
        return rules;
    }

    public static IReadOnlyList<TextRule> Parse(IEnumerable<string>? lines) => Parse(lines, out _);

    /// <summary>Cleans the stored list: trimmed lines, no blank ones, no control characters.</summary>
    public static List<string> Clean(IEnumerable<string>? lines) =>
        (lines ?? Array.Empty<string>())
            .Select(l => new string((l ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim())
            .Where(l => l.Length > 0)
            .Take(MaxEntries * 2)
            .ToList();

    private static string CollapseSpaces(string s) =>
        string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
