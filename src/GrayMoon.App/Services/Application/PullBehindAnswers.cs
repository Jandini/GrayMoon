using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.Queries;

namespace GrayMoon.App.Services.Application;

/// <summary>Turns the Worker's answer to one pull into what <see cref="IWorkspaceSyncOperations.PullBehindAsync"/> reports.</summary>
internal static class PullBehindAnswers
{
    private const int MaxNamedPaths = 5;

    public static string FetchFailedMessage(string? error) => $"Not pulled, because the fetch failed: {OneLine(error) ?? "no reason was given."}";

    public static PullBehindRepository Classify(WorkspaceRepositoryLinkListItemDto row, PullAnswer answer)
    {
        PullBehindRepository Report(PullBehindOutcome outcome, string message) => new(row.RepositoryId, row.RepositoryName, outcome, message);
        switch (answer.Kind)
        {
            case PullAnswerKind.Cancelled:
                return Report(PullBehindOutcome.Cancelled, "Not pulled: the operation was cancelled.");
            case PullAnswerKind.CancelledWhileSent:
                return Report(PullBehindOutcome.Cancelled, "Cancelled while it was pulled. It is not known whether the pull was finished; check this repository.") with { NotKnown = true };
            case PullAnswerKind.NotSent:
                return Report(PullBehindOutcome.Failed, $"Not pulled: {OneLine(answer.Error) ?? "the pull could not be sent."}");
            case PullAnswerKind.Lost:
                return Report(PullBehindOutcome.Failed, $"It is not known whether this repository was pulled; check it. {OneLine(answer.Error)}".TrimEnd()) with { NotKnown = true };
        }

        var result = answer.Result!;
        var error = OneLine(result.ErrorMessage) ?? OneLine(answer.Error);
        if (result is { Success: true, MergeConflict: false } && error is null)
            return Report(PullBehindOutcome.Pulled, $"Pulled {row.IncomingCommits} {(row.IncomingCommits == 1 ? "commit" : "commits")}.");
        if (result.MergeConflict)
            return Report(PullBehindOutcome.Conflict, ConflictMessage(result, error)) with { ConflictedPaths = result.ConflictedPaths ?? [] };
        if (result.LocalChangesBlockPull)
            return Report(PullBehindOutcome.LocalChanges, "Local changes are in the way of the pull. Nothing was changed. Commit or discard them, then pull again.");

        var outcome = result switch
        {
            { HasLocalCommits: true } => PullBehindOutcome.LocalCommits,
            { NotOnBranch: true } => PullBehindOutcome.NotOnBranch,
            { OperationInProgress: not null } => PullBehindOutcome.MergeInProgress,
            { FetchFailed: true } => PullBehindOutcome.FetchFailed,
            _ => PullBehindOutcome.Failed,
        };
        return Report(outcome, outcome == PullBehindOutcome.FetchFailed ? FetchFailedMessage(error) : error ?? "The pull failed.");
    }

    private static string ConflictMessage(CommitSyncResponse result, string? error)
    {
        var paths = result.ConflictedPaths ?? [];
        var more = paths.Length - MaxNamedPaths;
        var files = paths.Length == 0 ? "" : $" in {string.Join(", ", paths.Take(MaxNamedPaths))}{(more > 0 ? $" and {more} more" : "")}";
        return result.MergeAbortFailed
            ? $"Merge conflict{files}. {error}".TrimEnd()
            : $"Merge conflict{files}. The merge was undone, so the checkout is as it was. Merge its remote branch yourself to resolve it.";
    }

    /// <summary>Git writes several lines; a toast and a receipt show one.</summary>
    private static string? OneLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
