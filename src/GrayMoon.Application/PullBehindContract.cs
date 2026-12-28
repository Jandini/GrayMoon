using GrayMoon.Application.Features;

namespace GrayMoon.Application;

/// <summary>What <see cref="IWorkspaceSyncOperations.PullBehindAsync"/> did with one repository.</summary>
public enum PullBehindOutcome
{
    /// <summary>The incoming commits are in the checkout.</summary>
    Pulled = 0,

    /// <summary>Left out by the policy (the checkout is on a tag). Not a problem.</summary>
    Skipped,

    /// <summary>The merge conflicted and was undone, unless the message says that it is still open.</summary>
    Conflict,

    /// <summary>Uncommitted changes are in the way. Nothing was changed.</summary>
    LocalChanges,

    /// <summary>A read-only repository has commits of its own. Nothing was changed.</summary>
    LocalCommits,

    /// <summary>The checkout is on no branch. Nothing was changed.</summary>
    NotOnBranch,

    /// <summary>A merge, rebase or cherry-pick is unfinished in the checkout. Nothing was changed.</summary>
    MergeInProgress,

    /// <summary>The fetch failed, so how far the checkout is behind is not known. Nothing was changed.</summary>
    FetchFailed,

    Failed,

    Cancelled,
}

/// <summary>Which checkouts <see cref="IWorkspaceSyncOperations.PullBehindAsync"/> looks at. The caller has fetched them before.</summary>
public sealed record PullBehindRequest(int WorkspaceId, WorkspaceFeatureContextId ContextId)
{
    /// <summary>Only these repositories; null means every repository of the context.</summary>
    public IReadOnlyCollection<int>? RepositoryIds { get; init; }

    /// <summary>The repositories whose fetch failed, with the reason. They are reported and never pulled.</summary>
    public IReadOnlyDictionary<int, string> FetchErrors { get; init; } = new Dictionary<int, string>();

    /// <summary>
    /// Add the repositories that a pulled Workspace definition lists and the Workspace does not have, as Sync does.
    /// Without it they are only named in <see cref="PullBehindResult.Warnings"/>.
    /// </summary>
    public bool AddIncomingRepositories { get; init; }
}

/// <summary>One repository that was behind, or whose fetch failed.</summary>
/// <param name="Message">One sentence or more for the person: what happened, and what to do when it is a problem.</param>
public sealed record PullBehindRepository(int RepositoryId, string RepositoryName, PullBehindOutcome Outcome, string Message)
{
    /// <summary>With <see cref="PullBehindOutcome.Conflict"/>: the files that conflicted, relative to the repository.</summary>
    public IReadOnlyList<string> ConflictedPaths { get; init; } = [];

    /// <summary>The pull was sent and its answer was lost, so nobody knows whether the checkout was changed.</summary>
    public bool NotKnown { get; init; }

    public bool IsProblem => Outcome is not (PullBehindOutcome.Pulled or PullBehindOutcome.Skipped);
}

/// <summary>What a pull of the checkouts that are behind did. A repository that was not behind is not listed.</summary>
public sealed record PullBehindResult(IReadOnlyList<PullBehindRepository> Repositories)
{
    public static PullBehindResult Nothing { get; } = new([]);

    /// <summary>Why nothing could be pulled at all, for example an operation that runs in the Workspace. Null when the pull ran.</summary>
    public string? NotRunReason { get; init; }

    /// <summary>Things to know that are no failed pull, for example a repository the Workspace definition now lists.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public int PulledCount => Repositories.Count(r => r.Outcome == PullBehindOutcome.Pulled);

    /// <summary>One line per thing that went wrong, each with its repository and reason. Empty when nothing did.</summary>
    public IReadOnlyList<string> Problems =>
    [
        .. NotRunReason is null ? Array.Empty<string>() : [$"The Workspace was not pulled: {NotRunReason}"],
        .. Repositories.Where(r => r.IsProblem).Select(r => $"{r.RepositoryName}: {r.Message}"),
    ];
}
