using GrayMoon.App.Models;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.BranchHistory;

/// <summary>One checkout: a repository in a context.</summary>
public readonly record struct BranchHistoryKey(int ContextId, int WorkspaceRepositoryId);

/// <summary>A stored history row, as far as scheduling needs it.</summary>
public sealed record BranchHistoryRowInfo(BranchHistoryKey Key, int RepositoryId, BranchHistoryState State);

/// <summary>What is checked out. While it is the same, a read that gave no answer would give none again.</summary>
/// <param name="CannotBeScanned">
/// The last scan failed. When a later one works, a history that could not be read is read again, also with the same commit.
/// Where no failed scan was stored nothing tells of a repair: the scans of a worktree work while HEAD of its main repository is missing.
/// </param>
public readonly record struct CheckoutView(string? HeadSha, string? BranchName, bool IsDetachedHead, bool IsUnbornBranch, bool CannotBeScanned);

/// <summary>What the last stored status scan of a checkout saw.</summary>
/// <param name="Version">The number the Worker gave the scan. Only a later scan replaces the stored one, so another number is a later scan.</param>
public sealed record ScannedCheckout(CheckoutView View, long Version);

/// <summary>A watched history that a scan may show to be out of date.</summary>
public sealed record BranchHistoryCandidate(BranchHistoryKey Key, BranchHistoryState State, ScannedCheckout Checkout);

/// <summary>What GrayMoon recorded about the origin of a branch.</summary>
public sealed record RecordedOrigin(string? ParentBranch, string? BaseSha);

/// <summary>Everything one read needs to know before it starts.</summary>
/// <param name="HistoryId">Identity of the row. A row that was deleted and created again has another one.</param>
/// <param name="Row">The stored row when the read started, not tracked.</param>
/// <param name="Checkout">The last status scan when the read started; null when there was none.</param>
/// <param name="LikelyBranch">The branch that was checked out when the checkout was last looked at.</param>
/// <param name="OriginByBranch">What was recorded about a branch of this checkout. A branch that is not here has no recorded origin.</param>
/// <param name="DetachedBaseSha">The recorded start to use while no branch is checked out.</param>
/// <param name="IsPinned">A Feature holds this repository at a tag or as a read only snapshot.</param>
public sealed record BranchHistoryTarget(
    BranchHistoryKey Key,
    int WorkspaceId,
    int RepositoryId,
    string RepositoryName,
    WorkspaceGitContextBranchHistory Row,
    ScannedCheckout? Checkout,
    string? LikelyBranch,
    IReadOnlyDictionary<string, RecordedOrigin> OriginByBranch,
    string? DetachedBaseSha,
    bool IsPinned)
{
    public int HistoryId => Row.Id;

    /// <param name="branch">The checked-out branch; null when HEAD is detached.</param>
    public GitBranchHistoryRequest RequestFor(string? branch)
    {
        var origin = branch is null ? new RecordedOrigin(null, DetachedBaseSha) : OriginByBranch.GetValueOrDefault(branch);
        return new GitBranchHistoryRequest
        {
            ParentBranch = origin?.ParentBranch,
            RecordedBaseSha = origin?.BaseSha,
            IsPinned = IsPinned,
            StickyAnchorSha = Row.StickyAnchorSha,
            KnownRangeKey = Row.RangeKey.Length > 0 ? Row.RangeKey : null,
        };
    }
}
