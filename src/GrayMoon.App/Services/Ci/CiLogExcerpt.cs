using System.Text.RegularExpressions;

namespace GrayMoon.App.Services.Ci;

/// <summary>
/// The few lines of a failed job's log that say why it failed. Works on any provider's log: the provider has already
/// removed its own markup. Lines that report an error are taken with a little context; a log without one gives its end.
/// </summary>
public static partial class CiLogExcerpt
{
    public const int MaxLines = 40;
    public const int MaxLineLength = 400;
    private const int Before = 1;
    private const int After = 4;

    // "error:" / "error CS1002:" / "Failed Some.Test" / exceptions. "0 Error(s)" and "0 errors" are the opposite.
    [GeneratedRegex(@"(?i)\berror\b(\s+[A-Z]+\d+)?\s*:|^\s*(failed|\[fail\]|assert\S*\s*failure)\b|\b(unhandled|\w+)exception\s*:|\bfatal:|npm err!|\bexit code [1-9]")]
    private static partial Regex Problem();

    public static IReadOnlyList<string> Of(IReadOnlyList<string> log)
    {
        var lines = log.Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        var taken = new SortedSet<int>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count && taken.Count < MaxLines; i++)
        {
            // A compiler repeats its errors in the build summary: the same line is shown once.
            if (!Problem().IsMatch(lines[i]) || !seen.Add(lines[i].Trim()))
                continue;
            for (var j = Math.Max(0, i - Before); j <= Math.Min(lines.Count - 1, i + After) && taken.Count < MaxLines; j++)
                taken.Add(j);
        }

        var picked = taken.Count > 0 ? taken.Select(i => lines[i]) : lines.TakeLast(MaxLines);
        return [.. picked.Select(l => l.Length > MaxLineLength ? l[..MaxLineLength] + "..." : l)];
    }
}
