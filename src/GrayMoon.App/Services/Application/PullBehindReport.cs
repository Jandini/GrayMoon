using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Application;

/// <summary>The words and outcomes of a <see cref="PullBehindResult"/>, the same in a receipt, a toast and the journal.</summary>
internal static class PullBehindReport
{
    /// <summary>A summary names this many problems; the receipt has one result per repository, and the journal cuts a long summary.</summary>
    private const int MaxNamedProblems = 3;

    public static OperationTargetResult ToTarget(PullBehindRepository repository) => new(
        repository.RepositoryName,
        repository switch
        {
            { Outcome: PullBehindOutcome.Pulled } => OperationOutcomeStatus.Succeeded,
            { Outcome: PullBehindOutcome.Skipped } => OperationOutcomeStatus.Skipped,
            { NotKnown: true } => OperationOutcomeStatus.Unknown,
            { Outcome: PullBehindOutcome.Cancelled } => OperationOutcomeStatus.Cancelled,
            _ => OperationOutcomeStatus.Failed,
        },
        repository.Message);

    public static OperationOutcomeReport ToOutcome(PullBehindResult result) => new(
        result.Problems.Count > 0
            ? result.PulledCount > 0 ? OperationOutcomeStatus.Partial
                : result.Repositories.Where(r => r.IsProblem).All(r => r.Outcome == PullBehindOutcome.Cancelled) && result.NotRunReason is null ? OperationOutcomeStatus.Cancelled
                : OperationOutcomeStatus.Failed
            : result.PulledCount > 0 ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.NoOp,
        Summary(result),
        [.. result.Repositories.Select(ToTarget)]);

    /// <summary>"Pulled 2 main checkouts. Not pulled: api: ...". Says so when there was nothing to pull.</summary>
    public static string Summary(PullBehindResult result, int maxNamed = MaxNamedProblems)
    {
        var parts = new List<string>();
        if (result.PulledCount > 0)
            parts.Add($"Pulled {result.PulledCount} main {(result.PulledCount == 1 ? "checkout" : "checkouts")}.");
        if (ProblemText(result, maxNamed) is { } problems)
            parts.Add(problems);
        else if (result.PulledCount == 0)
            parts.Add("No main checkout had to be pulled.");
        parts.AddRange(result.Warnings);
        return string.Join(" ", parts);
    }

    /// <summary>
    /// What a person reads after the removal, with every repository that was not pulled. Null when there is nothing to say: no
    /// checkout was behind.
    /// </summary>
    public static string? Toast(PullBehindResult? result) =>
        result is null || result is { PulledCount: 0, Problems.Count: 0, Warnings.Count: 0 } ? null : Summary(result, int.MaxValue);

    /// <summary>What was not pulled, each with its reason; null when nothing went wrong.</summary>
    private static string? ProblemText(PullBehindResult result, int maxNamed)
    {
        if (result.NotRunReason is not null)
            return result.Problems[0];
        var problems = result.Problems;
        if (problems.Count == 0)
            return null;
        var more = problems.Count - maxNamed;
        return $"Problems in the main checkouts: {string.Join(" ", problems.Take(maxNamed))}{(more > 0 ? $" And {more} more." : "")}";
    }
}
