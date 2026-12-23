using GrayMoon.Application;

namespace GrayMoon.App.Models;

/// <summary>
/// Represents a repository shown in the Return to Default options dialog. <see cref="CommitsAhead"/> is null when the
/// commits beyond the default branch are not known.
/// </summary>
public sealed record ReturnToDefaultRepoItem(
    string RepoName,
    string BranchName,
    bool HasRemote,
    string? PrState,
    int? CommitsAhead)
{
    /// <summary>GitHub did not answer about the pull request; <see cref="PrState"/> is then null, never the stored state.</summary>
    public bool PrStateUnknown { get; init; }

    /// <summary>The branch has (or, uncounted, may have) commits that no merged or closed pull request covers.</summary>
    public bool MayLoseCommits => CommitsAhead is null or > 0 && PrState is not ("merged" or "closed");

    public static ReturnToDefaultRepoItem From(ReturnToDefaultRepositoryPlan plan) => plan.PullRequestStateUnknown
        ? new(plan.RepositoryName, plan.CurrentBranch ?? "", plan.RemoteBranchCanBeDeleted, null, plan.AheadOfDefaultIfKnown) { PrStateUnknown = true }
        : new(plan.RepositoryName, plan.CurrentBranch ?? "", plan.RemoteBranchCanBeDeleted, plan.PullRequestState, plan.CommitsAheadOfDefault);
}
