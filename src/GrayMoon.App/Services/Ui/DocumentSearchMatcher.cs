using GrayMoon.App.Services.Documents;
using GrayMoon.Common.Search;

namespace GrayMoon.App.Services.Ui;

/// <summary>A piece of a file name: plain, or a part the search matched.</summary>
public readonly record struct DocumentNameSegment(string Text, bool IsMatch);

/// <summary>
/// Search of the Documents grid: a plain term matches the file name, <c>path:</c> the directory. An unknown field
/// matches nothing, so <c>status:x</c> never looks like a file name search.
/// </summary>
public static class DocumentSearchMatcher
{
    public const string PathField = "path";

    public static bool Matches(DocumentRow row, string? query) =>
        FilterSearchMatcher.Matches(query, term => MatchesTerm(row, term));

    private static bool MatchesTerm(DocumentRow row, FilterSearchTerm term)
    {
        if (string.IsNullOrEmpty(term.Field))
            return row.Name.Contains(term.Value, StringComparison.OrdinalIgnoreCase);

        return string.Equals(term.Field, PathField, StringComparison.OrdinalIgnoreCase)
               && row.Directory.Contains(NormalizeDirectory(term.Value), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The filter of the reading view's tree. A tree is folders and files together, so a plain term matches
    /// anywhere in the path; <c>path:</c> is the directory, as in the grid, and an unknown field matches nothing.
    /// </summary>
    public static bool MatchesInTree(DocumentRow row, string? query) =>
        FilterSearchMatcher.Matches(query, term =>
            string.IsNullOrEmpty(term.Field)
                ? row.RelativePath.Contains(NormalizeDirectory(term.Value), StringComparison.OrdinalIgnoreCase)
                : MatchesTerm(row, term));

    /// <summary>A directory typed with <c>\</c> matches too: the stored separator is <c>/</c>.</summary>
    private static string NormalizeDirectory(string value) => value.Replace('\\', '/');

    /// <summary>
    /// The search that lists the documents of a folder: the folder as <c>path:</c>, then the phrase that was there.
    /// The grammar has no quoting, so a folder with a space or a parenthesis becomes several <c>path:</c> terms
    /// that all have to match. A phrase that is a plain list of terms loses its own <c>path:</c> terms (the
    /// folder replaces them); one with <c>or</c> or parentheses is kept whole, in parentheses.
    /// </summary>
    /// <param name="phrase">What the search holds apart from a folder; may be empty.</param>
    /// <param name="folder">The folder, relative to the context root, with <c>/</c> or <c>\</c>.</param>
    public static string InFolder(string? phrase, string folder)
    {
        var terms = folder.Split(TermBreaks, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => PathField + ":" + part);
        var words = (phrase ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return string.Join(' ', terms);

        var isPlain = !words.Any(word =>
            word.Contains('(') || word.Contains(')') || word.Equals("or", StringComparison.OrdinalIgnoreCase));
        if (!isPlain)
            return string.Join(' ', terms) + " and (" + string.Join(' ', words) + ")";

        // Between plain terms "and" says what a space says, so it goes with the path: terms it may have joined.
        var kept = words.Where(word =>
            !word.Equals("and", StringComparison.OrdinalIgnoreCase)
            && !word.StartsWith(PathField + ":", StringComparison.OrdinalIgnoreCase));
        return string.Join(' ', terms.Concat(kept));
    }

    /// <summary>What ends a term in the filter grammar, besides white space.</summary>
    private static readonly char[] TermBreaks = [' ', '\t', '\r', '\n', '(', ')'];

    /// <summary>
    /// True for a query worth a scan when it finds nothing: the grammar accepts it and it does not end in an
    /// unfinished <c>field:</c>.
    /// </summary>
    public static bool IsCompleteQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return false;
        var trimmed = query.TrimEnd();
        return !trimmed.EndsWith(':') && FilterSearchExpression.Parse(query).IsValid;
    }

    /// <summary>The plain terms of the query: what is highlighted in the Name column.</summary>
    public static IReadOnlyList<string> GetNameTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var parsed = FilterSearchExpression.Parse(query);
        var terms = new List<string>();
        if (parsed is { IsValid: true, Expression: { } expression })
        {
            Collect(expression, terms);
        }
        else
        {
            // An invalid query is matched word by word; highlight the same words.
            foreach (var word in query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!word.Contains(':'))
                    terms.Add(word);
            }
        }

        return terms;
    }

    private static void Collect(FilterSearchNode node, List<string> terms)
    {
        // Iterative: the parser limits nesting, but a long chain of terms is a deep left-leaning tree.
        var pending = new Stack<FilterSearchNode>();
        pending.Push(node);
        while (pending.TryPop(out var current))
        {
            switch (current)
            {
                case FilterSearchTermNode { Term: { Field: null or "", Value: { Length: > 0 } value } }:
                    terms.Add(value);
                    break;
                case FilterSearchAndNode and:
                    pending.Push(and.Right);
                    pending.Push(and.Left);
                    break;
                case FilterSearchOrNode or:
                    pending.Push(or.Right);
                    pending.Push(or.Left);
                    break;
            }
        }
    }

    /// <summary>Splits <paramref name="name"/> into plain and matched pieces. Overlapping matches become one piece.</summary>
    public static IReadOnlyList<DocumentNameSegment> Highlight(string name, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0 || name.Length == 0)
            return [new DocumentNameSegment(name, false)];

        var marked = new bool[name.Length];
        var any = false;
        foreach (var term in terms)
        {
            if (term.Length == 0)
                continue;
            var start = 0;
            while (start < name.Length)
            {
                var at = name.IndexOf(term, start, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                    break;
                Array.Fill(marked, true, at, term.Length);
                any = true;
                start = at + term.Length;
            }
        }

        if (!any)
            return [new DocumentNameSegment(name, false)];

        var segments = new List<DocumentNameSegment>();
        var from = 0;
        for (var i = 1; i <= name.Length; i++)
        {
            if (i == name.Length || marked[i] != marked[from])
            {
                segments.Add(new DocumentNameSegment(name[from..i], marked[from]));
                from = i;
            }
        }

        return segments;
    }
}
