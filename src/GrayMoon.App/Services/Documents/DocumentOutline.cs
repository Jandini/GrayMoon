using System.Net;
using System.Text.RegularExpressions;

namespace GrayMoon.App.Services.Documents;

/// <summary>One heading of a rendered document.</summary>
public sealed record DocumentHeading(int Level, string Id, string Text);

/// <summary>How long a document is.</summary>
public sealed record DocumentReadingStats(int Words, int Minutes);

/// <summary>Reads the outline and the length of a document. Works on text only; nothing is rendered or fetched.</summary>
public static partial class DocumentOutline
{
    /// <summary>Headings past this number are left out: an outline that long is no help.</summary>
    public const int MaxHeadings = 400;

    private const int WordsPerMinute = 220;

    [GeneratedRegex(@"<h([1-6])\b[^>]*?\bid=""([^""]+)""[^>]*>(.*?)</h\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 500)]
    private static partial Regex Heading();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex Whitespace();

    /// <summary>The headings of the rendered HTML that carry an id, in document order.</summary>
    public static IReadOnlyList<DocumentHeading> Extract(string? html)
    {
        if (string.IsNullOrEmpty(html))
            return [];

        var headings = new List<DocumentHeading>();
        try
        {
            foreach (Match match in Heading().Matches(html))
            {
                var text = Whitespace().Replace(WebUtility.HtmlDecode(Tag().Replace(match.Groups[3].Value, string.Empty)), " ").Trim();
                if (text.Length == 0)
                    continue;
                headings.Add(new DocumentHeading(match.Groups[1].Value[0] - '0', WebUtility.HtmlDecode(match.Groups[2].Value), text));
                if (headings.Count >= MaxHeadings)
                    break;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // An outline is an aid: a document that defeats the pattern is shown without one.
            return [];
        }

        return headings;
    }

    /// <summary>Word count and reading time of markdown text; null for an empty document.</summary>
    public static DocumentReadingStats? Measure(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return null;

        var words = 0;
        var inWord = false;
        foreach (var c in markdown)
        {
            if (char.IsLetterOrDigit(c))
            {
                if (!inWord)
                {
                    words++;
                    inWord = true;
                }
            }
            else if (c != '\'' && c != '-')
            {
                inWord = false;
            }
        }

        return words == 0 ? null : new DocumentReadingStats(words, Math.Max(1, (int)Math.Round(words / (double)WordsPerMinute)));
    }
}
