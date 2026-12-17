using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GrayMoon.App.Models;

[Table("WorkspaceRepositories")]
public class WorkspaceRepositoryLink
{
    /// <summary>Primary key for the workspace-repository link row.</summary>
    public int WorkspaceRepositoryId { get; set; }

    [Required]
    public int WorkspaceId { get; set; }

    [ForeignKey(nameof(WorkspaceId))]
    public Workspace? Workspace { get; set; }

    [Required]
    public int RepositoryId { get; set; }

    [ForeignKey(nameof(RepositoryId))]
    public Repository? Repository { get; set; }

    /// <summary>Source (default) or Workspace. At most one Workspace-role link per Workspace (filtered unique index).</summary>
    public WorkspaceRepositoryRole Role { get; set; } = WorkspaceRepositoryRole.Source;

    /// <summary>
    /// True when this Source is a reference (read-only) repository: GrayMoon keeps it up to date and never changes
    /// it. Shared by every context of the Workspace. Never true for the Workspace-role link. Do not read it for an
    /// eligibility decision; ask <c>RepositoryOperationPolicy</c>. The effective state on this computer:
    /// <see cref="LocalIsReference"/> when set, else <see cref="SharedIsReference"/>. Written only through
    /// <c>WorkspaceReferenceProjection</c>.
    /// </summary>
    public bool IsReference { get; set; }

    /// <summary>The shared state (<c>reference</c> of this repository in graymoon.json). The Workspace definition is built from it.</summary>
    public bool SharedIsReference { get; set; }

    /// <summary>This computer's override (graymoon.local.json); null inherits <see cref="SharedIsReference"/>.</summary>
    public bool? LocalIsReference { get; set; }

    [MaxLength(100)]
    public string? GitVersion { get; set; }

    [MaxLength(200)]
    public string? BranchName { get; set; }

    /// <summary>Tag name HEAD is currently checked out at (detached HEAD on a tag). Mutually exclusive with <see cref="BranchName"/>: when this is non-empty, write operations (push/pull/update/commit-sync/return-to-default) are blocked because the repo is pinned to a fixed version.</summary>
    [MaxLength(200)]
    public string? CheckedOutTag { get; set; }

    /// <summary>True when the repository is currently on a tag (detached HEAD) rather than on a branch. Used by UI to gate write actions.</summary>
    [NotMapped]
    public bool IsOnTag => !string.IsNullOrWhiteSpace(CheckedOutTag);

    /// <summary>Feature context only: the Feature's own GitVersion has not been computed yet, so the version is not-yet-known rather than unresolved.</summary>
    [NotMapped]
    public bool? GitVersionPending { get; set; }

    /// <summary>
    /// True when the repository has been synced (it has a branch or a tag) yet has no GitVersion, which means
    /// GitVersion could not compute one. A repository that has not been synced has neither, so this stays false,
    /// and so does a Feature repository whose GitVersion is still pending.
    /// </summary>
    [NotMapped]
    public bool IsVersionUnresolved =>
        GitVersionPending != true
        && string.IsNullOrWhiteSpace(GitVersion)
        && (!string.IsNullOrWhiteSpace(BranchName) || IsOnTag);

    /// <summary>True when the repository is on a tag and at least one newer tag exists (i.e. the checked-out tag is not the most recently created). Null when unknown or not on a tag. Updated when tags are fetched during checkout sync.</summary>
    public bool? HasNewerTag { get; set; }

    /// <summary>Repository's default branch name (e.g. main, master, develop). Set during sync from worker and reused for divergence / PR URLs and return-to-default logic.</summary>
    [MaxLength(200)]
    public string? DefaultBranchName { get; set; }

    /// <summary>Number of .csproj projects in the repository (excludes .git). Set during sync.</summary>
    public int? Projects { get; set; }

    /// <summary>Outgoing commits (ahead of remote). Set during sync after fetch.</summary>
    public int? OutgoingCommits { get; set; }

    /// <summary>Incoming commits (behind remote). Set during sync after fetch.</summary>
    public int? IncomingCommits { get; set; }

    /// <summary>Commits on default branch not in current branch (vs default, for Divergence column). Set during sync.</summary>
    public int? DefaultBranchBehindCommits { get; set; }

    /// <summary>Commits on current branch not in default branch (vs default, for Divergence column). Set during sync.</summary>
    public int? DefaultBranchAheadCommits { get; set; }

    /// <summary>True if the current branch has an upstream (remote branch). False when branch is new and not pushed. Null when unknown (e.g. not yet synced with branch list).</summary>
    public bool? BranchHasUpstream { get; set; }

    /// <summary>Persisted sync status. New links default to <see cref="RepoSyncStatus.NeedsSync"/>.</summary>
    public RepoSyncStatus SyncStatus { get; set; } = RepoSyncStatus.NeedsSync;

    /// <summary>Dependency level (same value = same level / can be built in parallel). Set when dependencies are merged.</summary>
    public int? DependencyLevel { get; set; }

    /// <summary>Number of workspace dependency edges where this repo is the dependent. Set when dependencies are merged.</summary>
    public int? Dependencies { get; set; }

    /// <summary>Number of those dependencies whose version does not match the referenced repo's GitVersion. Set when dependencies are merged. Used for badge (same logic as build).</summary>
    public int? UnmatchedDeps { get; set; }

    /// <summary>Count of configured version-file lines whose current value does not match the expected repo GitVersion. Diagnostic only; badge uses <see cref="OutOfDateFileRepos"/>.</summary>
    public int? OutOfDateFileLines { get; set; }

    /// <summary>Count of distinct workspace repositories referenced by out-of-date version-file tokens. Badge X for file-config portion.</summary>
    public int? OutOfDateFileRepos { get; set; }

    /// <summary>Total count of distinct workspace repositories referenced by file-config tokens for this dependent repo. Badge diagnostics; main Y uses <see cref="Dependencies"/>.</summary>
    public int? TotalFileConfigRepos { get; set; }

    /// <summary>True when this repo's own file-config version pattern(s) include a token referencing this same repo (self-stamping). Self-reference edges are excluded from the dependency graph (<see cref="Dependencies"/>) since a self-loop would break the topological sort, but the token still needs to count towards the file-dependency badge total; the UI adds +1 to <see cref="Dependencies"/> when this is true.</summary>
    public bool? HasSelfFileVersionToken { get; set; }

    /// <summary>Legacy line-count field; no longer used for badge display.</summary>
    public int? TotalFileLines { get; set; }

    /// <summary>Dominant project type for this repository (Service &gt; Package &gt; Executable &gt; Library &gt; Test). Null when no projects are known. Set during sync and project refresh.</summary>
    public ProjectType? RepositoryType { get; set; }

    /// <summary>Persisted pull request state for this workspace-repo link. 1:1 optional.</summary>
    public WorkspaceRepositoryPullRequest? PullRequest { get; set; }

    /// <summary>Persisted CI action status for this workspace-repo link. 1:1 optional.</summary>
    public WorkspaceRepositoryAction? Action { get; set; }

    /// <summary>Persisted Git Changes status projection for this workspace-repo link. 1:1 optional.</summary>
    public WorkspaceGitRepositoryStatus? GitStatus { get; set; }

    /// <summary>Unique persisted uncommitted paths (staged, unstaged, or both). Not a column - filled from the list-query DTO.</summary>
    [NotMapped]
    public int UncommittedChangedFileCount { get; set; }

    /// <summary>HEAD SHA for the viewed context. Not a link column - filled from context state for Feature Create PR.</summary>
    [NotMapped]
    public string? HeadCommit { get; set; }

    /// <summary>Feature creation tip SHA when viewing a Feature. Not a link column.</summary>
    [NotMapped]
    public string? FeatureBaseCommitSha { get; set; }

    /// <summary>Feature parent / PR-base branch when viewing a Feature. Not a link column.</summary>
    [NotMapped]
    public string? ParentBranchName { get; set; }

    /// <summary>Tag the Feature repository is pinned to when viewing a Feature. Not a link column.</summary>
    [NotMapped]
    public string? FeaturePinnedTag { get; set; }

    /// <summary>True when the viewed Feature holds this repository as a detached reference snapshot. Not a link column.</summary>
    [NotMapped]
    public bool IsReferenceSnapshot { get; set; }

    /// <summary>Branch the Source was on when the reference snapshot of the viewed Feature was taken. Not a link column.</summary>
    [NotMapped]
    public string? FeatureSourceBranchName { get; set; }

    /// <summary>Persisted Git Changes file rows for this workspace-repo link. Navigation only.</summary>
    public ICollection<WorkspaceGitChangeEntry> GitChangeEntries { get; set; } = new List<WorkspaceGitChangeEntry>();

    /// <summary>
    /// Shallow-clones this link with <see cref="BranchName"/> overridden - used by Feature-context-aware pages
    /// (e.g. GitHub Actions, §18) that read most of their row shape off the special Workspace's link but need
    /// the checked-out branch to reflect the viewed Feature context's own <c>WorkspaceRepositoryContextState</c>
    /// instead. Does not deep-clone navigation collections.
    /// </summary>
    public WorkspaceRepositoryLink WithBranchOverride(string? branchName) => new()
    {
        WorkspaceRepositoryId = WorkspaceRepositoryId,
        WorkspaceId = WorkspaceId,
        Workspace = Workspace,
        RepositoryId = RepositoryId,
        Repository = Repository,
        Role = Role,
        IsReference = IsReference,
        GitVersion = GitVersion,
        BranchName = branchName,
        CheckedOutTag = CheckedOutTag,
        HasNewerTag = HasNewerTag,
        DefaultBranchName = DefaultBranchName,
        Projects = Projects,
        OutgoingCommits = OutgoingCommits,
        IncomingCommits = IncomingCommits,
        DefaultBranchBehindCommits = DefaultBranchBehindCommits,
        DefaultBranchAheadCommits = DefaultBranchAheadCommits,
        BranchHasUpstream = BranchHasUpstream,
        SyncStatus = SyncStatus,
        DependencyLevel = DependencyLevel,
        Dependencies = Dependencies,
        UnmatchedDeps = UnmatchedDeps,
        OutOfDateFileLines = OutOfDateFileLines,
        OutOfDateFileRepos = OutOfDateFileRepos,
        TotalFileConfigRepos = TotalFileConfigRepos,
        HasSelfFileVersionToken = HasSelfFileVersionToken,
        TotalFileLines = TotalFileLines,
        RepositoryType = RepositoryType,
        PullRequest = PullRequest,
        Action = Action,
        GitStatus = GitStatus,
        UncommittedChangedFileCount = UncommittedChangedFileCount,
        HeadCommit = HeadCommit,
        FeatureBaseCommitSha = FeatureBaseCommitSha,
        ParentBranchName = ParentBranchName,
        FeaturePinnedTag = FeaturePinnedTag,
        IsReferenceSnapshot = IsReferenceSnapshot,
        FeatureSourceBranchName = FeatureSourceBranchName,
        EffectiveVersion = EffectiveVersion,
        EffectiveVersionKind = EffectiveVersionKind,
        EffectiveVersionCommitSha = EffectiveVersionCommitSha,
        EffectiveVersionReasonCode = EffectiveVersionReasonCode,
        VersionHeadCommit = VersionHeadCommit,
        BaselineParentBranchName = BaselineParentBranchName,
        BaselineCommitSha = BaselineCommitSha,
        GitChangeEntries = GitChangeEntries,
    };

    /// <summary>Effective version of the viewed context (its context state). Not a link column.</summary>
    [NotMapped]
    public string? EffectiveVersion { get; set; }

    /// <summary><see cref="Models.EffectiveVersionKind"/> of the viewed context as an int; null = never resolved. Not a link column.</summary>
    [NotMapped]
    public int? EffectiveVersionKind { get; set; }

    /// <summary>The HEAD the effective version was resolved for. Not a link column.</summary>
    [NotMapped]
    public string? EffectiveVersionCommitSha { get; set; }

    /// <summary>Why the effective version kind was chosen. Not a link column.</summary>
    [NotMapped]
    public string? EffectiveVersionReasonCode { get; set; }

    /// <summary>HEAD SHA of the viewed context, for the effective version check (I10). Not a link column.</summary>
    [NotMapped]
    public string? VersionHeadCommit { get; set; }

    /// <summary>Parent branch of the recorded branch point (Feature row or baseline table). Not a link column.</summary>
    [NotMapped]
    public string? BaselineParentBranchName { get; set; }

    /// <summary>Commit of the recorded branch point. Not a link column.</summary>
    [NotMapped]
    public string? BaselineCommitSha { get; set; }

    /// <summary>True when the viewed context reuses its parent's published version and HEAD is still the commit it was verified for.</summary>
    [NotMapped]
    public bool IsVersionInherited
        => EffectiveVersionRules.IsInherited(EffectiveVersionKind, EffectiveVersion, EffectiveVersionCommitSha, VersionHeadCommit);

    /// <summary>The version the Version column shows and copies: the inherited version when <see cref="IsVersionInherited"/>, else GitVersion.</summary>
    [NotMapped]
    public string? DisplayVersion => IsVersionInherited ? EffectiveVersion : GitVersion;
}
