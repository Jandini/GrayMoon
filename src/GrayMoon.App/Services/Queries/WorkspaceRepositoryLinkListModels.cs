using GrayMoon.App.Models;

namespace GrayMoon.App.Services.Queries;

public sealed record WorkspaceRepositoryLinkListCursor(
    int DependencyLevelSortKey,
    int RepositoryTypeSortKey,
    int DependenciesSortKey,
    int WorkspaceRepositoryId,
    /// <summary>0 for the Workspace-role row (always first), 1 for every other row.</summary>
    int RoleSortKey = 1);

public sealed record WorkspaceRepositoryLinkListRequest(
    int WorkspaceId,
    string? Search,
    int PageSize,
    WorkspaceRepositoryLinkListCursor? Cursor);

public sealed record WorkspaceRepositoryLinkListItemDto(
    int WorkspaceRepositoryId,
    int WorkspaceId,
    int RepositoryId,
    string RepositoryName,
    string CloneUrl,
    string? GitVersion,
    string? BranchName,
    string? CheckedOutTag,
    string? DefaultBranchName,
    int? OutgoingCommits,
    int? IncomingCommits,
    int? DefaultBranchBehindCommits,
    int? DefaultBranchAheadCommits,
    bool? BranchHasUpstream,
    RepoSyncStatus SyncStatus,
    int? DependencyLevel,
    int? Dependencies,
    int? UnmatchedDeps,
    int? OutOfDateFileRepos,
    ProjectType? RepositoryType,
    bool? HasNewerTag,
    bool? HasSelfFileVersionToken,
    string? PullRequestState,
    int? PullRequestNumber,
    string? PullRequestHtmlUrl,
    DateTimeOffset? PullRequestMergedAt,
    bool? PullRequestMergeable,
    string? PullRequestMergeableState,
    int? PullRequestChangedFiles,
    bool Archived,
    int UncommittedChangedFileCount,
    /// <summary>HEAD SHA for the selected context (Feature Create PR compares to <see cref="FeatureBaseCommitSha"/>).</summary>
    string? HeadCommit = null,
    /// <summary>Feature creation tip SHA when viewing a Feature; null for Workspace.</summary>
    string? FeatureBaseCommitSha = null,
    /// <summary>Feature parent / PR-base branch when viewing a Feature; null for Workspace or when unknown.</summary>
    string? ParentBranchName = null,
    /// <summary>Tag the Feature repository is pinned to when viewing a Feature; null for Workspace or an unpinned repository.</summary>
    string? FeaturePinnedTag = null,
    /// <summary>True when the Source is a reference (read-only) repository; the same in every context.</summary>
    bool IsReference = false,
    /// <summary>True when the viewed Feature holds the repository as a detached reference snapshot.</summary>
    bool IsReferenceSnapshot = false,
    /// <summary>Branch the Source was on when the reference snapshot was taken; null for the Workspace, a tag or a branch row.</summary>
    string? FeatureSourceBranchName = null,
    /// <summary>Role of the repository in this Workspace (shared across contexts); the Workspace-role row sorts first and is never in a level group.</summary>
    WorkspaceRepositoryRole Role = WorkspaceRepositoryRole.Source,
    /// <summary>True while a Feature seed has not yet had its own GitVersion computed; the Version cell stays empty until it arrives.</summary>
    bool? GitVersionPending = null,
    /// <summary>True when the provider reports the repository as a fork.</summary>
    bool IsFork = false,
    /// <summary>Clone URL of the repository this fork was forked from; null when not a fork or not resolved yet.</summary>
    string? ParentCloneUrl = null,
    /// <summary>Pull request for the same branch in the upstream repository (fork only); null fields when there is none.</summary>
    int? ParentPullRequestNumber = null,
    string? ParentPullRequestState = null,
    string? ParentPullRequestHtmlUrl = null,
    DateTimeOffset? ParentPullRequestMergedAt = null,
    bool? ParentPullRequestMergeable = null,
    string? ParentPullRequestMergeableState = null,
    int? ParentPullRequestChangedFiles = null,
    /// <summary>Effective version of the viewed context (its own state row; the special Workspace reads its own row too).</summary>
    string? EffectiveVersion = null,
    /// <summary><see cref="Models.EffectiveVersionKind"/> as an int; null = never resolved.</summary>
    int? EffectiveVersionKind = null,
    string? EffectiveVersionCommitSha = null,
    string? EffectiveVersionReasonCode = null,
    /// <summary>HEAD of the viewed context from its state row, for the effective version check (I10).</summary>
    string? VersionHeadCommit = null,
    /// <summary>Parent branch and commit of the recorded branch point (Feature row, or the baseline table for the special Workspace).</summary>
    string? BaselineParentBranchName = null,
    string? BaselineCommitSha = null,
    /// <summary>The mark of the agent commits of the viewed context, from its state row (<see cref="Ui.AgentCommitMark"/>).</summary>
    string? AgentHeadCommit = null,
    int? AgentOutgoingCommits = null)
{
    /// <summary>True when the context reuses its parent's verified, published version and HEAD is still the commit it was verified for.</summary>
    public bool IsVersionInherited
        => EffectiveVersionRules.IsInherited(EffectiveVersionKind, EffectiveVersion, EffectiveVersionCommitSha, VersionHeadCommit);
}

public sealed record WorkspaceRepositoryLinkListPageResult(
    IReadOnlyList<WorkspaceRepositoryLinkListItemDto> Items,
    WorkspaceRepositoryLinkListCursor? NextCursor,
    bool HasMore);

public sealed record WorkspaceRepositoryLinkListFilter(int WorkspaceId, string? Search);

public sealed record WorkspaceRepositoryHeaderStateDto(
    int TotalCount,
    bool HasUnmatchedDependencies,
    bool IsPushRecommended,
    bool HasIncomingCommits,
    bool HasTaggedRepos,
    bool IsOutOfSync,
    int? LowestLevelNeedingWork,
    /// <summary>True when at least one repository would show the yellow "create" PR badge (ahead of default, no open/merged/closed PR).</summary>
    bool HasCreatablePr,
    /// <summary>True when at least one repository has an open pull request in the selected context.</summary>
    bool HasOpenPr,
    /// <summary>
    /// True when the Feature has at least one pull request, every pull request is merged or closed (none open),
    /// and no repository has commits outside a pull request (not <see cref="HasCreatablePr"/>). Always false for
    /// the special Workspace, where "Remove" is never the header's primary action (E2).
    /// </summary>
    bool AllFeaturePrsCompleted = false,
    /// <summary>
    /// True when at least one repository not on a tag has an out-of-date version file. Only computed for a
    /// workspace without the dependency graph, which offers file-version updating as its own action; a
    /// dependency workspace folds out-of-date files into <see cref="HasUnmatchedDependencies"/> instead.
    /// </summary>
    bool HasOutOfDateFiles = false,
    /// <summary>
    /// The lowest dependency level where a Source repository still has an open pull request GrayMoon can merge; null when
    /// there is none. Only computed for the special Workspace with the dependency graph: it places the level header's
    /// "merge" badge, which a Feature never shows. The Workspace repository is left out, since it has no level header.
    /// </summary>
    int? LowestLevelWithOpenPr = null);

/// <summary>Lightweight row for virtual-scroll index (no PR/join payload).</summary>
public sealed record WorkspaceRepositoryLinkIndexEntry(
    int WorkspaceRepositoryId,
    int RepositoryId,
    int? DependencyLevel,
    WorkspaceRepositoryRole Role = WorkspaceRepositoryRole.Source);
