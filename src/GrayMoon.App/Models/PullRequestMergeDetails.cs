namespace GrayMoon.App.Models;

/// <summary>Overall check-run conclusion state for the merge dialog's compact checks summary.</summary>
public enum ChecksState
{
    /// <summary>No checks reported for this commit.</summary>
    None,
    Passed,
    Failed,
    Pending,

    /// <summary>GitHub did not answer for the checks (or not for all of them): neither passed nor without checks.</summary>
    Unknown
}

/// <summary>Aggregate check-run counts plus job URLs for the merge dialog's compact checks summary - never individual check names or logs.</summary>
public sealed class ChecksSummary
{
    public int Passed { get; init; }
    public int Failed { get; init; }
    public int Pending { get; init; }
    public ChecksState State { get; init; } = ChecksState.None;
    /// <summary>Browser URLs of the counted check runs (the latest attempt per check suite and name), used to open each GitHub Actions job in its own tab.</summary>
    public IReadOnlyList<string> JobUrls { get; init; } = Array.Empty<string>();
    /// <summary>
    /// Workflow runs that are not completed although none of their jobs is open: just started, between two jobs, or left in
    /// progress by GitHub for good. Named, so a person can cancel or re-run one a merge waits for in vain. Each counts as pending.
    /// </summary>
    public IReadOnlyList<ChecksWaitingRun> WaitingRuns { get; init; } = [];
}

/// <summary>A workflow run as a person knows it ("Test #1643") and its page.</summary>
public sealed record ChecksWaitingRun(string Name, string Url);

/// <summary>
/// Fresh, on-demand snapshot of a pull request's mergeability assembled from live GitHub data (PR, reviews, check-runs,
/// repository merge settings) when the merge dialog opens. Never derived from the polled/cached <see cref="PullRequestInfo"/>
/// used for the grid badge - GitHub is the sole source of truth for whether/how a merge can proceed. A record (not a class)
/// so the dialog's two-phase fetch can progressively fill it in via `with` expressions: the snapshot phase (title/branches/
/// conflicts) constructs it, and the background review-details phase (reviews/checks/allowed methods/local-state) layers
/// its fields on afterward without discarding what the snapshot already resolved.
/// </summary>
public sealed record PullRequestMergeDetails
{
    public int Number { get; init; }
    public string Title { get; init; } = string.Empty;
    public string HeadRef { get; init; } = string.Empty;
    public string BaseRef { get; init; } = string.Empty;
    public string? HeadSha { get; init; }
    public string HtmlUrl { get; init; } = string.Empty;
    public int? ChangedFiles { get; init; }

    /// <summary>True = mergeable, false = conflict, null = unknown (GitHub is still computing mergeability).</summary>
    public bool? Mergeable { get; init; }
    /// <summary>e.g. unknown, clean, dirty, unstable, blocked, draft, behind.</summary>
    public string? MergeableState { get; init; }

    public int ApprovedCount { get; init; }
    public int ChangesRequestedCount { get; init; }
    public IReadOnlyList<string> OutstandingReviewers { get; init; } = Array.Empty<string>();
    /// <summary>Logins of reviewers whose latest review is an approval, for the dialog's "Approved by ..." subtitle.</summary>
    public IReadOnlyList<string> ApprovedByUsers { get; init; } = Array.Empty<string>();
    /// <summary>True when any submitted review has a comment body or is a COMMENTED review - drives the conversation-link icon on the Review row.</summary>
    public bool HasReviewerComments { get; init; }

    public ChecksSummary Checks { get; init; } = new();

    /// <summary>
    /// GrayMoon-local check (not from GitHub): true when the workspace's local clone has uncommitted changes
    /// and/or commits that have not been pushed to the remote yet. Purely informational - unlike the GitHub
    /// checks above, this never blocks the merge button, since merging on GitHub does not require the local
    /// clone to be clean or in sync.
    /// </summary>
    public bool HasUncommittedChanges { get; init; }
    /// <summary>False until the state of the local clone was read. Then the counts below say nothing.</summary>
    public bool IsLocalStateKnown { get; init; }
    public int UncommittedChangesCount { get; init; }
    /// <summary>Commits ahead of the remote (not yet pushed).</summary>
    public int UnpushedCommitsCount { get; init; }
    /// <summary>Commits behind the remote (not yet pulled locally).</summary>
    public int IncomingCommitsCount { get; init; }
    /// <summary>True when any local signal above is set - drives the warning icon on the local-state row.</summary>
    public bool HasLocalWarning => HasUncommittedChanges || UnpushedCommitsCount > 0 || IncomingCommitsCount > 0;

    /// <summary>
    /// True when the merge button itself should render as an orange "proceed with caution" warning: the local
    /// clone has unsynced work. Deliberately does NOT factor in pending/failing checks or a blocked mergeable
    /// state - those use <see cref="IsMergeBlocked"/> so the local-state "merge anyway?" confirm stays about
    /// the clone only.
    /// </summary>
    public bool HasMergeWarning => HasLocalWarning;

    /// <summary>
    /// True when GitHub reports mergeable_state blocked - required reviews, checks, or rules are not met.
    /// The merge button stays available (the caller may be allowed to bypass) but should render as a warning.
    /// </summary>
    public bool IsMergeBlocked => string.Equals(MergeableState, "blocked", StringComparison.OrdinalIgnoreCase);

    /// <summary>Merge methods GitHub currently permits for this repository. Only these may ever be offered to the user.</summary>
    public IReadOnlyList<MergeMethod> AllowedMergeMethods { get; init; } = Array.Empty<MergeMethod>();
    /// <summary>Best-effort preselected method (GitHub's REST API exposes no explicit "preferred method" flag) - Squash, then Merge, then Rebase, filtered to <see cref="AllowedMergeMethods"/>.</summary>
    public MergeMethod? DefaultMergeMethod { get; init; }

    /// <summary>True when GitHub reports the PR as currently mergeable via any allowed method.</summary>
    public bool CanMergeNow => Mergeable == true && AllowedMergeMethods.Count > 0;
}
