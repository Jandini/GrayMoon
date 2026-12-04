namespace GrayMoon.App.Services.Documents;

/// <summary>One toggle of the status filter: a status letter, its text and color class, and how many documents carry it.</summary>
public sealed record DocumentStatusLetter(string Letter, string Label, string CssClass, int Count);

/// <summary>
/// The status filter of the Documents list: one toggle per status letter the documents carry. A row passes when
/// one of its letters is switched on; with nothing switched on every row passes. No I/O.
/// </summary>
public static class DocumentStatusFilter
{
    /// <summary>The order of the toggles; a letter not listed here comes last.</summary>
    private const string Order = "MADRCTU";

    /// <summary>The letters the rows carry, in toggle order. A document staged and changed with one letter counts once.</summary>
    public static List<DocumentStatusLetter> Summarize(IReadOnlyList<DocumentRow> rows)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var markers = row.Markers;
            for (var i = 0; i < markers.Count; i++)
            {
                var letter = markers[i].Letter;
                if (letter.Length == 0 || (i > 0 && string.Equals(markers[0].Letter, letter, StringComparison.Ordinal)))
                    continue;
                counts[letter] = counts.GetValueOrDefault(letter) + 1;
            }
        }

        return counts
            .Select(pair => Create(pair.Key, pair.Value))
            .OrderBy(letter => Rank(letter.Letter))
            .ThenBy(letter => letter.Letter, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The toggles to show: the letters the rows carry, and a letter that is switched on while no row carries it
    /// any more (count 0), so that it can still be switched off.
    /// </summary>
    public static List<DocumentStatusLetter> Toggles(IReadOnlyList<DocumentStatusLetter> present, IReadOnlySet<string> selected)
    {
        var toggles = new List<DocumentStatusLetter>(present);
        foreach (var letter in selected)
        {
            if (!present.Any(p => string.Equals(p.Letter, letter, StringComparison.Ordinal)))
                toggles.Add(Create(letter, 0));
        }

        return toggles
            .OrderBy(letter => Rank(letter.Letter))
            .ThenBy(letter => letter.Letter, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>True when the row carries one of the letters.</summary>
    public static bool Matches(DocumentRow row, IReadOnlySet<string> letters)
    {
        foreach (var marker in row.Markers)
        {
            if (letters.Contains(marker.Letter))
                return true;
        }

        return false;
    }

    private static DocumentStatusLetter Create(string letter, int count) => new(letter, Label(letter), CssClass(letter), count);

    private static int Rank(string letter)
    {
        var index = letter.Length == 1 ? Order.IndexOf(letter[0]) : -1;
        return index < 0 ? Order.Length : index;
    }

    private static string Label(string letter) => letter switch
    {
        "M" => "Modified",
        "A" => "Added or new",
        "D" => "Deleted",
        "R" => "Renamed",
        "C" => "Copied",
        "T" => "Type changed",
        "U" => "Conflicted",
        _ => "Changed",
    };

    /// <summary>The modifier of <c>git-changes-tree__status--</c>.</summary>
    private static string CssClass(string letter) => letter switch
    {
        "A" => "added",
        "D" => "deleted",
        "R" => "renamed",
        "U" => "conflict",
        _ => "modified",
    };
}
