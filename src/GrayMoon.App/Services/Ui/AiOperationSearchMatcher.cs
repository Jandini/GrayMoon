using GrayMoon.Common.Search;

namespace GrayMoon.App.Services.Ui;

/// <summary>One row of the AI Operations page's Recent grid, in the words the page shows.</summary>
public sealed record AiOperationSearchRow(string Client, string Operation, string Where, string Result, string? Summary);

/// <summary>
/// Search for the AI Operations page's Recent grid. A plain term matches the client, the operation, where it ran, the
/// result and the summary; <c>client:</c>, <c>op:</c>, <c>where:</c> and <c>result:</c> match one of them.
/// </summary>
public static class AiOperationSearchMatcher
{
    public static bool Matches(AiOperationSearchRow row, string? query) =>
        FilterSearchMatcher.Matches(query, term => MatchesTerm(row, term));

    private static bool MatchesTerm(AiOperationSearchRow row, FilterSearchTerm term)
    {
        if (!string.IsNullOrEmpty(term.Field))
        {
            return term.Field switch
            {
                "client" => Contains(row.Client, term.Value),
                "op" => Contains(row.Operation, term.Value),
                "where" => Contains(row.Where, term.Value),
                "result" => Contains(row.Result, term.Value),
                _ => false,
            };
        }

        return Contains(row.Client, term.Value)
               || Contains(row.Operation, term.Value)
               || Contains(row.Where, term.Value)
               || Contains(row.Result, term.Value)
               || Contains(row.Summary, term.Value);
    }

    private static bool Contains(string? text, string value) =>
        (text ?? string.Empty).Contains(value, StringComparison.OrdinalIgnoreCase);
}
