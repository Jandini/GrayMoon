using System.Globalization;
using System.Text;

namespace GrayMoon.Application;

/// <summary>Text of other people inside a sentence of GrayMoon that an agent reads.</summary>
public static class AgentText
{
    private const int MaxLength = 120;
    private const string Cut = "...";

    /// <summary>
    /// A file name in quotation marks that it cannot leave: anybody can choose one, also one that reads like an instruction. Line
    /// breaks, control characters and invisible ones are escaped, and a very long name is cut in the middle.
    /// </summary>
    public static string FileName(string path)
    {
        var runes = path.EnumerateRunes().ToList();
        if (runes.Count > MaxLength)
        {
            var half = (MaxLength - Cut.Length) / 2;
            runes = [.. runes.Take(half), .. Cut.EnumerateRunes(), .. runes.TakeLast(half)];
        }

        var shown = new StringBuilder("\"");
        foreach (var rune in runes)
        {
            if (rune.Value is '"' or '\\')
                shown.Append('\\').Append(rune.ToString());
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                shown.Append(CultureInfo.InvariantCulture, $"\\u{rune.Value:x4}");
            else
                shown.Append(rune.ToString());
        }

        return shown.Append('"').ToString();
    }
}
