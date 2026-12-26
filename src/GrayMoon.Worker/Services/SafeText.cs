using System.Globalization;
using System.Text;

namespace GrayMoon.Worker.Services;

/// <summary>
/// Text from a disk or from git inside a message. The message is stored, shown to a person and read by agents, so a file name must
/// not be able to add a line to it, to end its own quotes, or to read as another name.
/// </summary>
internal static class SafeText
{
    /// <summary>A line break could add a line, and a direction mark could make a name read as another one.</summary>
    internal static string Escape(string name) => Escape(name, IsUnsafe);

    /// <summary>A name in quotes that it cannot end itself.</summary>
    internal static string Quote(string name) => $"'{Escape(name, r => r.Value == '\'' || IsUnsafe(r))}'";

    /// <summary>What git printed: its own line breaks and tabs stay.</summary>
    internal static string Output(string text) => Escape(text, r => r.Value is not ('\r' or '\n' or '\t') && IsUnsafe(r));

    private static string Escape(string text, Func<Rune, bool> isUnsafe)
    {
        var shown = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (isUnsafe(rune))
                shown.Append(CultureInfo.InvariantCulture, $"\\u{rune.Value:x4}");
            else
                shown.Append(rune.ToString());
        }

        return shown.ToString();
    }

    private static bool IsUnsafe(Rune rune) => Rune.GetUnicodeCategory(rune)
        is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
