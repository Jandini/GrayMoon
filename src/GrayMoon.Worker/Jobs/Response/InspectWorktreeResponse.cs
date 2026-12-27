using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Response;

/// <summary>
/// Live facts about one worktree, checked on the developer's machine. New fields added later must be
/// nullable with "unknown" as their null meaning, so an older Worker's response shape still deserializes.
/// </summary>
public sealed class InspectWorktreeResponse
{
    /// <summary>True when the worktree path appears in <c>git worktree list --porcelain</c> for the main repository.</summary>
    [JsonPropertyName("isRegistered")]
    public bool IsRegistered { get; set; }

    /// <summary>True when the worktree folder exists on disk.</summary>
    [JsonPropertyName("exists")]
    public bool Exists { get; set; }

    /// <summary>True when the worktree is locked (<c>git worktree lock</c>).</summary>
    [JsonPropertyName("isLocked")]
    public bool IsLocked { get; set; }

    /// <summary>Optional lock reason when <see cref="IsLocked"/> is true.</summary>
    [JsonPropertyName("lockReason")]
    public string? LockReason { get; set; }

    /// <summary>HEAD commit SHA, or null when it could not be determined.</summary>
    [JsonPropertyName("headSha")]
    public string? HeadSha { get; set; }

    /// <summary>Current branch short name, or null when HEAD is detached.</summary>
    [JsonPropertyName("branch")]
    public string? Branch { get; set; }

    /// <summary>True when <c>git status --porcelain=v1</c> reports any change (staged, unstaged, untracked, or conflicted).</summary>
    [JsonPropertyName("isDirty")]
    public bool? IsDirty { get; set; }

    /// <summary>Count of staged (index) changes.</summary>
    [JsonPropertyName("stagedCount")]
    public int? StagedCount { get; set; }

    /// <summary>Count of unstaged (working tree) changes.</summary>
    [JsonPropertyName("unstagedCount")]
    public int? UnstagedCount { get; set; }

    /// <summary>Count of untracked files.</summary>
    [JsonPropertyName("untrackedCount")]
    public int? UntrackedCount { get; set; }

    /// <summary>Count of unmerged (conflicted) paths.</summary>
    [JsonPropertyName("conflictCount")]
    public int? ConflictCount { get; set; }

    /// <summary>True when the current branch has a configured upstream.</summary>
    [JsonPropertyName("hasUpstream")]
    public bool? HasUpstream { get; set; }

    /// <summary>Commits on HEAD not on the upstream; null when there is no upstream.</summary>
    [JsonPropertyName("aheadOfUpstream")]
    public int? AheadOfUpstream { get; set; }

    /// <summary>Commits on the upstream not on HEAD; null when there is no upstream.</summary>
    [JsonPropertyName("behindUpstream")]
    public int? BehindUpstream { get; set; }

    /// <summary>Commits on HEAD not on <c>origin/&lt;defaultBranch&gt;</c>; null when that ref is missing.</summary>
    [JsonPropertyName("aheadOfDefault")]
    public int? AheadOfDefault { get; set; }

    /// <summary>Null on success; otherwise a short description of what could not be determined.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>
    /// True when <c>refs/heads/&lt;featureBranch&gt;</c> exists, from the request's optional
    /// <see cref="GrayMoon.Worker.Jobs.Requests.InspectWorktreeRequest.FeatureBranch"/>. Null when that
    /// request field was not set (09 SB-2, plan unit I1).
    /// </summary>
    [JsonPropertyName("featureBranchExists")]
    public bool? FeatureBranchExists { get; set; }

    /// <summary>HEAD commit SHA of the Feature branch; null when it does not exist or was not requested.</summary>
    [JsonPropertyName("featureBranchSha")]
    public string? FeatureBranchSha { get; set; }

    /// <summary>Commits on the Feature branch not on <c>origin/&lt;defaultBranch&gt;</c>; null when the Feature branch or that ref is missing, or it was not requested.</summary>
    [JsonPropertyName("featureBranchAheadOfDefault")]
    public int? FeatureBranchAheadOfDefault { get; set; }

    /// <summary>True when the Feature branch has a configured upstream; null when it does not exist or was not requested.</summary>
    [JsonPropertyName("featureBranchHasUpstream")]
    public bool? FeatureBranchHasUpstream { get; set; }

    /// <summary>Commits on the Feature branch not on its upstream; null when there is no upstream, the branch is missing, or it was not requested.</summary>
    [JsonPropertyName("featureBranchAheadOfUpstream")]
    public int? FeatureBranchAheadOfUpstream { get; set; }

    /// <summary>
    /// True when HEAD is contained in at least one remote-tracking branch (<c>git branch -r --contains HEAD</c>), so the
    /// commit is not only local. Probed only when the current branch has no upstream or HEAD is detached; null
    /// otherwise, and when git could not say. Nothing is fetched: it is judged against the local remote-tracking refs.
    /// </summary>
    [JsonPropertyName("headOnRemote")]
    public bool? HeadOnRemote { get; set; }

    /// <summary>True while a merge, rebase, cherry-pick, revert or bisect is unfinished in the worktree; null when it could not be read.</summary>
    [JsonPropertyName("hasOperationInProgress")]
    public bool? HasOperationInProgress { get; set; }

    /// <summary>
    /// The uncommitted state of the worktree in one opaque value, also when it is clean. A forced removal sends it back
    /// as <c>expectedWorkingTreeFingerprint</c>. Null when it was not requested, when the folder does not exist, and
    /// when it could not be determined (then <see cref="Error"/> says why).
    /// </summary>
    [JsonPropertyName("workingTreeFingerprint")]
    public string? WorkingTreeFingerprint { get; set; }

    /// <summary>
    /// Tells what is left of a worktree that git no longer knows (<see cref="Exists"/> true, <see cref="IsRegistered"/>
    /// false), for example after the answer to a removal was lost. True: a leftover of GrayMoon's own recorded removal, or
    /// a folder without files; it may be deleted. False: the content is unknown and the folder has to be kept. Null: the
    /// folder is gone, still registered, or being removed right now (then <see cref="Error"/> is set; ask again).
    /// </summary>
    [JsonPropertyName("isRemovalLeftover")]
    public bool? IsRemovalLeftover { get; set; }

    /// <summary>
    /// Whether a registered worktree is complete and can be used. <see cref="IsRegistered"/> only says that git has an entry
    /// for the path, and <see cref="Exists"/> only that there is a folder. True: the folder has a <c>.git</c> file of its own
    /// that git can follow, and an index, which git writes at the end of the first checkout. False: the folder is gone or empty, has files
    /// but no <c>.git</c> file, or has no index (its create was cut off, or the index was lost). Null: the path is not
    /// registered, or git could not read the folder (then <see cref="Error"/> says why), or an older Worker answered.
    /// </summary>
    [JsonPropertyName("isFinished")]
    public bool? IsFinished { get; set; }

    /// <summary>
    /// What a forced removal would discard, read from the same git output as <see cref="WorkingTreeFingerprint"/>. Null: not known
    /// (it was not requested, it could not be read, or an older Worker answered), never "nothing". A clean worktree has no entries.
    /// Ignored files are not named, although a removal deletes them too.
    /// </summary>
    [JsonPropertyName("uncommitted")]
    public UncommittedChangesResponse? Uncommitted { get; set; }
}

/// <summary>The uncommitted changes of a worktree, for display.</summary>
public sealed class UncommittedChangesResponse
{
    /// <summary>All changed paths, each untracked file counted.</summary>
    [JsonPropertyName("pathCount")]
    public int PathCount { get; set; }

    /// <summary>At most 20: untracked ones first, then added ones, then the rest, by path in each group.</summary>
    [JsonPropertyName("entries")]
    public List<UncommittedChangeResponse> Entries { get; set; } = [];
}

/// <summary>One file or folder of <see cref="UncommittedChangesResponse"/>.</summary>
public sealed class UncommittedChangeResponse
{
    /// <summary>Relative to the worktree, with <c>/</c>; a folder ends in it. Control and invisible characters are escaped, so this is only for display.</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    /// <summary><c>untracked</c>, <c>untrackedFolder</c>, <c>nestedRepository</c>, <c>added</c>, <c>modified</c>, <c>deleted</c>, <c>renamed</c>, <c>copied</c> or <c>conflicted</c>.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    /// <summary>How many of the <see cref="UncommittedChangesResponse.PathCount"/> paths this entry stands for; more than 1 only for <c>untrackedFolder</c>.</summary>
    [JsonPropertyName("fileCount")]
    public int FileCount { get; set; }

    /// <summary>The path before a rename or copy, else null.</summary>
    [JsonPropertyName("oldPath")]
    public string? OldPath { get; set; }
}
