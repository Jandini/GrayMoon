using System.Text.Json.Serialization;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// App-side shape of the Worker's InspectWorktree response (see GrayMoon.Worker.Jobs.Response.InspectWorktreeResponse).
/// Only the fields this unit reads; a newer Worker's extra fields are ignored by the deserializer.
/// </summary>
internal sealed class InspectWorktreeWorkerResponse
{
    [JsonPropertyName("exists")]
    public bool Exists { get; set; }

    /// <summary>Whether Git lists the folder as a worktree of the repository. Null from a Worker that does not say.</summary>
    [JsonPropertyName("isRegistered")]
    public bool? IsRegistered { get; set; }

    /// <summary>
    /// True for a folder Git no longer knows as a worktree. What was read in it says nothing then: Git answers from
    /// whatever repository is around the folder, or not at all.
    /// </summary>
    [JsonIgnore]
    public bool IsUnregisteredFolder => Exists && IsRegistered == false;

    /// <summary>
    /// For such a folder: true when it is a leftover of GrayMoon's own recorded removal or has no files, false when nobody knows
    /// what it holds, null while it is being removed right now.
    /// </summary>
    [JsonPropertyName("isRemovalLeftover")]
    public bool? IsRemovalLeftover { get; set; }

    /// <summary>
    /// Whether a registered worktree is complete. Registered alone says only that Git has an entry for the path, also after a
    /// create that was cut off or when the folder was deleted. Null when Git could not read it, or from an older Worker.
    /// </summary>
    [JsonPropertyName("isFinished")]
    public bool? IsFinished { get; set; }

    /// <summary>The changes behind the fingerprint, by name. Null when they are not known: an older Worker, no fingerprint asked for, or a state that could not be read.</summary>
    [JsonPropertyName("uncommitted")]
    public GrayMoon.Application.Features.UncommittedChanges? Uncommitted { get; set; }

    /// <summary>Full sha of HEAD, or null when it could not be read.</summary>
    [JsonPropertyName("headSha")]
    public string? HeadSha { get; set; }

    /// <summary>Current branch short name, or null when HEAD is detached or the Worker did not report it (09 SB-2).</summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; set; }

    /// <summary>True when the worktree is locked (<c>git worktree lock</c>). False (default) on an older Worker that does not report this (D5).</summary>
    [JsonPropertyName("isLocked")]
    public bool IsLocked { get; set; }

    /// <summary>Optional lock reason when <see cref="IsLocked"/> is true.</summary>
    [JsonPropertyName("lockReason")]
    public string? LockReason { get; set; }

    [JsonPropertyName("isDirty")]
    public bool? IsDirty { get; set; }

    /// <summary>Files with staged changes; null when the status could not be read.</summary>
    [JsonPropertyName("stagedCount")]
    public int? StagedCount { get; set; }

    /// <summary>Tracked files changed in the working tree; null when the status could not be read.</summary>
    [JsonPropertyName("unstagedCount")]
    public int? UnstagedCount { get; set; }

    [JsonPropertyName("untrackedCount")]
    public int? UntrackedCount { get; set; }

    [JsonPropertyName("conflictCount")]
    public int? ConflictCount { get; set; }

    /// <summary>True while a merge, rebase, cherry-pick, revert or bisect is unfinished in the worktree; null when it could not be read.</summary>
    [JsonPropertyName("hasOperationInProgress")]
    public bool? HasOperationInProgress { get; set; }

    /// <summary>True when the current branch has a configured upstream. Null means unknown (older Worker, or not reported).</summary>
    [JsonPropertyName("hasUpstream")]
    public bool? HasUpstream { get; set; }

    /// <summary>Commits on HEAD not on the upstream. Null when there is no upstream, or unknown (older Worker).</summary>
    [JsonPropertyName("aheadOfUpstream")]
    public int? AheadOfUpstream { get; set; }

    /// <summary>Commits on HEAD not on origin/defaultBranch. Null when that ref is missing, or unknown (older Worker).</summary>
    [JsonPropertyName("aheadOfDefault")]
    public int? AheadOfDefault { get; set; }

    /// <summary>The uncommitted changes in one opaque value, when they were asked for and could be read. A forced removal sends it back.</summary>
    [JsonPropertyName("workingTreeFingerprint")]
    public string? WorkingTreeFingerprint { get; set; }

    /// <summary>
    /// Null on success; otherwise a short description of what could not be determined. The counts are still right when only
    /// the fingerprint is missing (<see cref="HasStatus"/>).
    /// </summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>Whether the changes of an existing worktree were read, with or without a fingerprint.</summary>
    [JsonIgnore]
    public bool HasStatus => string.IsNullOrWhiteSpace(Error) || (Exists && IsDirty is not null);

    /// <summary>
    /// True when HEAD is contained in a remote-tracking branch. Reported only when the branch has no upstream or HEAD
    /// is detached. Null otherwise, when git could not say, and from an older Worker.
    /// </summary>
    [JsonPropertyName("headOnRemote")]
    public bool? HeadOnRemote { get; set; }

    /// <summary>True when the requested Feature branch exists. Null when none was requested, or the Worker is older than this unit (09 SB-2).</summary>
    [JsonPropertyName("featureBranchExists")]
    public bool? FeatureBranchExists { get; set; }

    /// <summary>SHA of the Feature branch tip. Null when missing, none was requested, or an older Worker (D4).</summary>
    [JsonPropertyName("featureBranchSha")]
    public string? FeatureBranchSha { get; set; }

    /// <summary>Commits on the Feature branch not on the default branch. Null when the Feature branch or that ref is missing, none was requested, or an older Worker.</summary>
    [JsonPropertyName("featureBranchAheadOfDefault")]
    public int? FeatureBranchAheadOfDefault { get; set; }

    /// <summary>True when the Feature branch has a configured upstream. Null when it does not exist, none was requested, or an older Worker.</summary>
    [JsonPropertyName("featureBranchHasUpstream")]
    public bool? FeatureBranchHasUpstream { get; set; }

    /// <summary>Commits on the Feature branch not on its upstream. Null when there is no upstream, the branch is missing, none was requested, or an older Worker.</summary>
    [JsonPropertyName("featureBranchAheadOfUpstream")]
    public int? FeatureBranchAheadOfUpstream { get; set; }
}
