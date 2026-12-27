using System.Text.Json.Serialization;

namespace GrayMoon.Common.Ai;

/// <summary>What the evidence is collected for.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GitEvidenceKind>))]
public enum GitEvidenceKind
{
    /// <summary>One workspace commit: each repository's HEAD against its index (Staged) or working tree (All).</summary>
    Commit,

    /// <summary>One shared pull request: each repository's source branch against its selected target branch.</summary>
    PullRequest,
}

/// <summary>
/// Which part of a pull request collection one request runs. <see cref="Full"/> is the single-request collection (files,
/// history and patches) that commit evidence and the legacy agent detail levels use. The pull request evidence engine
/// splits it: <see cref="Discovery"/> resolves the refs and reads the cheap inventory and history only, and
/// <see cref="Enrichment"/> reads selected patches between the immutable commits a discovery returned.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<GitEvidencePhase>))]
public enum GitEvidencePhase
{
    Full,
    Discovery,
    Enrichment,
}

/// <summary>Whether a read covered everything it describes. A failed read is never reported as an empty one.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GitEvidenceReadStatus>))]
public enum GitEvidenceReadStatus
{
    /// <summary>Everything was read; its counts are exact.</summary>
    Complete,

    /// <summary>The read stopped at a cap; the listed part is correct, counts taken from it are a lower bound.</summary>
    Truncated,

    /// <summary>The read failed; nothing is known from it, which is not the same as nothing being there.</summary>
    Failed,
}

/// <summary>Which changes a workspace commit takes, mirroring Commit Staged / Commit All.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GitCommitEvidenceMode>))]
public enum GitCommitEvidenceMode
{
    /// <summary>HEAD to index only. Unstaged edits are not part of the commit, even in a partly staged file.</summary>
    Staged,

    /// <summary>HEAD to the final working tree, untracked files included: what <c>git add --all</c> then commit records.</summary>
    All,
}

[JsonConverter(typeof(JsonStringEnumConverter<GitEvidenceChange>))]
public enum GitEvidenceChange
{
    Added,
    Modified,
    Deleted,
    Renamed,
    Copied,
    TypeChanged,
    Unmerged,
}

/// <summary>Deterministic file classification used to rank evidence and describe what was left out.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GitEvidenceFileCategory>))]
public enum GitEvidenceFileCategory
{
    Source,
    Test,
    Project,
    Ci,
    Config,
    Docs,
    Other,
    Asset,
    Lock,
    Generated,
}

/// <summary>Caps the Worker applies while collecting, before anything large is read or sent to the App.</summary>
public sealed class GitEvidenceLimits
{
    /// <summary>Changed files listed per repository (highest ranked first); the rest are only counted.</summary>
    [JsonPropertyName("maxInventoryFiles")]
    public int MaxInventoryFiles { get; set; } = 200;

    /// <summary>Patch text kept per repository across all its files.</summary>
    [JsonPropertyName("maxPatchBytesPerRepository")]
    public int MaxPatchBytesPerRepository { get; set; } = 6_000;

    /// <summary>Patch text kept per file.</summary>
    [JsonPropertyName("maxPatchBytesPerFile")]
    public int MaxPatchBytesPerFile { get; set; } = 1_500;

    /// <summary>Raw diff output read per git process before it is stopped; protects memory for huge changes.</summary>
    [JsonPropertyName("maxRawDiffBytes")]
    public int MaxRawDiffBytes { get; set; } = 1_048_576;

    /// <summary>Bytes read from one untracked file (Commit All).</summary>
    [JsonPropertyName("maxUntrackedReadBytes")]
    public int MaxUntrackedReadBytes { get; set; } = 8_192;

    /// <summary>
    /// Pull request: commits listed per repository in the history, with their size. A longer branch lists the
    /// candidates <see cref="CommitCandidateSelector"/> picks across its whole length and counts the rest in
    /// <see cref="RepositoryGitEvidence.CommitsOmitted"/>.
    /// </summary>
    [JsonPropertyName("maxHistoryCommits")]
    public int MaxHistoryCommits { get; set; } = 200;

    /// <summary>Commit: recent HEAD subjects per repository, as a style reference.</summary>
    [JsonPropertyName("maxRecentSubjects")]
    public int MaxRecentSubjects { get; set; } = 5;

    /// <summary>
    /// Pull request: bytes of the one metadata scan of the branch's commits (oid, time, parents, subject; no stats). A
    /// longer history is cut at a record boundary, marked <see cref="GitEvidenceReadStatus.Truncated"/>, and counted.
    /// </summary>
    [JsonPropertyName("maxHistoryMetadataBytes")]
    public int MaxHistoryMetadataBytes { get; set; } = 2_097_152;

    /// <summary>Pull request: dependency update commits kept as examples; the rest are only counted.</summary>
    [JsonPropertyName("maxDependencySamples")]
    public int MaxDependencySamples { get; set; } = 5;

    /// <summary>Enrichment: patch bytes kept in all repositories of one request together.</summary>
    [JsonPropertyName("maxTotalPatchBytes")]
    public int MaxTotalPatchBytes { get; set; } = 262_144;
}

/// <summary>One repository the App asks evidence for. Branches are set for <see cref="GitEvidenceKind.PullRequest"/> only.</summary>
public sealed class GitEvidenceRepositoryScope
{
    [JsonPropertyName("repositoryId")]
    public int RepositoryId { get; set; }

    [JsonPropertyName("repositoryName")]
    public string? RepositoryName { get; set; }

    /// <summary>Local source branch (short name) the pull request is created from.</summary>
    [JsonPropertyName("headBranch")]
    public string? HeadBranch { get; set; }

    /// <summary>Selected target branch (short name on <c>origin</c>) the pull request is created against.</summary>
    [JsonPropertyName("baseBranch")]
    public string? BaseBranch { get; set; }

    /// <summary>
    /// Discovery: the source commit the App already holds evidence for. When both resolved commits equal the expected
    /// ones the Worker answers <see cref="RepositoryGitEvidence.Unchanged"/> and reads nothing else.
    /// </summary>
    [JsonPropertyName("expectedHeadOid")]
    public string? ExpectedHeadOid { get; set; }

    [JsonPropertyName("expectedBaseOid")]
    public string? ExpectedBaseOid { get; set; }

    /// <summary>Enrichment: the immutable comparison, from a discovery. Branch names are not read again.</summary>
    [JsonPropertyName("headOid")]
    public string? HeadOid { get; set; }

    [JsonPropertyName("mergeBaseOid")]
    public string? MergeBaseOid { get; set; }

    /// <summary>Enrichment: the files to read, each as the discovery inventory listed it.</summary>
    [JsonPropertyName("files")]
    public List<GitEvidenceFileRequest>? Files { get; set; }
}

/// <summary>
/// One file an enrichment reads between the immutable commits of its repository. The counts come from the discovery
/// inventory: a patch section with exactly those counts was read completely, so its <see cref="GitEvidenceFile.PatchHash"/>
/// can be trusted even when the output of the whole read was cut.
/// </summary>
public sealed class GitEvidenceFileRequest
{
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("oldPath")]
    public string? OldPath { get; set; }

    [JsonPropertyName("added")]
    public int? Added { get; set; }

    [JsonPropertyName("deleted")]
    public int? Deleted { get; set; }

    /// <summary>Only the patch identity is wanted, not its text.</summary>
    [JsonPropertyName("hashOnly")]
    public bool HashOnly { get; set; }
}

/// <summary>Error codes of <see cref="RepositoryGitEvidence.ErrorCode"/>.</summary>
public static class GitEvidenceErrorCodes
{
    public const string RepositoryNotFound = "RepositoryNotFound";
    public const string InvalidBranchName = "InvalidBranchName";
    public const string SourceBranchNotFound = "SourceBranchNotFound";
    public const string TargetBranchNotFound = "TargetBranchNotFound";
    public const string NoMergeBase = "NoMergeBase";
    public const string NoCommitsAhead = "NoCommitsAhead";
    public const string GitFailed = "GitFailed";
    public const string InvalidComparison = "InvalidComparison";
}

/// <summary>
/// Compact, bounded facts about one repository's change. Never contains whole files: patches are trimmed hunks under the
/// <see cref="GitEvidenceLimits"/>, and untracked files contribute a short excerpt at most.
/// </summary>
public sealed class RepositoryGitEvidence
{
    [JsonPropertyName("repositoryId")]
    public int RepositoryId { get; set; }

    [JsonPropertyName("repositoryName")]
    public string RepositoryName { get; set; } = string.Empty;

    [JsonPropertyName("success")]
    public bool Success { get; set; } = true;

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Discovery: the resolved source and target commits equal the expected ones, so the evidence the App holds for them
    /// still describes the branch; nothing but the refs was read.
    /// </summary>
    [JsonPropertyName("unchanged")]
    public bool Unchanged { get; set; }

    /// <summary>Pull request: whether the history scan read every commit, stopped at its cap, or failed.</summary>
    [JsonPropertyName("historyStatus")]
    public GitEvidenceReadStatus HistoryStatus { get; set; }

    /// <summary>Pull request: merge commits on the branch. Counted only; their net changes are in the diff.</summary>
    [JsonPropertyName("mergeCommitCount")]
    public int MergeCommitCount { get; set; }

    /// <summary>
    /// Whether the file inventory is complete. When it is <see cref="GitEvidenceReadStatus.Truncated"/>,
    /// <see cref="TotalFiles"/> and the line totals are lower bounds. Separate from <see cref="PatchReadTruncated"/>.
    /// </summary>
    [JsonPropertyName("inventoryStatus")]
    public GitEvidenceReadStatus InventoryStatus { get; set; }

    /// <summary>Commit: the checked-out branch; pull request: the source branch.</summary>
    [JsonPropertyName("headRef")]
    public string? HeadRef { get; set; }

    [JsonPropertyName("headOid")]
    public string? HeadOid { get; set; }

    /// <summary>Pull request: the selected target, as compared (<c>origin/&lt;branch&gt;</c>).</summary>
    [JsonPropertyName("baseRef")]
    public string? BaseRef { get; set; }

    [JsonPropertyName("baseOid")]
    public string? BaseOid { get; set; }

    [JsonPropertyName("mergeBaseOid")]
    public string? MergeBaseOid { get; set; }

    [JsonPropertyName("isUnbornHead")]
    public bool IsUnbornHead { get; set; }

    /// <summary>Pull request: commits on the source branch that the target does not have.</summary>
    [JsonPropertyName("commitCount")]
    public int CommitCount { get; set; }

    /// <summary>
    /// Pull request: those commits (merges and dependency updates left out), oldest first, capped at
    /// <see cref="GitEvidenceLimits.MaxHistoryCommits"/>. After <see cref="DependencyUpdateCommits.Apply"/> it holds the
    /// dependency updates instead when the evidence has no other commit.
    /// </summary>
    [JsonPropertyName("commits")]
    public List<GitEvidenceCommit> Commits { get; set; } = [];

    /// <summary>
    /// Pull request: commits of <see cref="Commits"/>'s kind that are not listed. Exact when <see cref="HistoryStatus"/> is
    /// complete or the total could be counted; otherwise a lower bound.
    /// </summary>
    [JsonPropertyName("commitsOmitted")]
    public int CommitsOmitted { get; set; }

    /// <summary>
    /// Pull request, from the Worker: the dependency update commits (<see cref="DependencyUpdateCommits"/>), read and capped
    /// apart from <see cref="Commits"/> so they never take its room. <see cref="DependencyUpdateCommits.Apply"/> empties it.
    /// </summary>
    [JsonPropertyName("dependencyCommits")]
    public List<GitEvidenceCommit> DependencyCommits { get; set; } = [];

    [JsonPropertyName("dependencyCommitsOmitted")]
    public int DependencyCommitsOmitted { get; set; }

    /// <summary>Set by <see cref="DependencyUpdateCommits.Apply"/>: dependency update commits left out of the history.</summary>
    [JsonIgnore]
    public int DependencyCommitsLeftOut { get; set; }

    /// <summary>Commit: recent subjects on HEAD, only as a style reference.</summary>
    [JsonPropertyName("recentSubjects")]
    public List<string> RecentSubjects { get; set; } = [];

    [JsonPropertyName("totalFiles")]
    public int TotalFiles { get; set; }

    [JsonPropertyName("totalAdded")]
    public int TotalAdded { get; set; }

    [JsonPropertyName("totalDeleted")]
    public int TotalDeleted { get; set; }

    /// <summary>Changed files, highest ranked first, capped at <see cref="GitEvidenceLimits.MaxInventoryFiles"/>.</summary>
    [JsonPropertyName("files")]
    public List<GitEvidenceFile> Files { get; set; } = [];

    /// <summary>Files beyond the inventory cap, counted per category so the prompt can say what was left out.</summary>
    [JsonPropertyName("omittedFilesByCategory")]
    public Dictionary<GitEvidenceFileCategory, int> OmittedFilesByCategory { get; set; } = [];

    [JsonPropertyName("conflictedPaths")]
    public List<string> ConflictedPaths { get; set; } = [];

    /// <summary>True when a diff stopped at <see cref="GitEvidenceLimits.MaxRawDiffBytes"/>, so later patches are missing.</summary>
    [JsonPropertyName("patchReadTruncated")]
    public bool PatchReadTruncated { get; set; }
}

public sealed class GitEvidenceFile
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("oldPath")]
    public string? OldPath { get; set; }

    [JsonPropertyName("change")]
    public GitEvidenceChange Change { get; set; }

    /// <summary>Added lines; null for binary files.</summary>
    [JsonPropertyName("added")]
    public int? Added { get; set; }

    /// <summary>Deleted lines; null for binary files.</summary>
    [JsonPropertyName("deleted")]
    public int? Deleted { get; set; }

    [JsonPropertyName("category")]
    public GitEvidenceFileCategory Category { get; set; }

    [JsonPropertyName("isBinary")]
    public bool IsBinary { get; set; }

    [JsonPropertyName("isSubmodule")]
    public bool IsSubmodule { get; set; }

    /// <summary>A link, or a file that a link above it leads to outside of the repository. Its content is never read.</summary>
    [JsonPropertyName("isSymlink")]
    public bool IsSymlink { get; set; }

    [JsonPropertyName("isUntracked")]
    public bool IsUntracked { get; set; }

    /// <summary>Likely to hold secrets (keys, certificates, .env); its content is never read.</summary>
    [JsonPropertyName("isSensitive")]
    public bool IsSensitive { get; set; }

    /// <summary>Trimmed unified-diff hunks (or an excerpt of an untracked file as added lines). Null when not collected.</summary>
    [JsonPropertyName("patch")]
    public string? Patch { get; set; }

    /// <summary>The file changed more than <see cref="Patch"/> shows.</summary>
    [JsonPropertyName("patchTruncated")]
    public bool PatchTruncated { get; set; }

    /// <summary>
    /// Identity of the file's whole patch before trimming and redaction (<see cref="EvidenceFingerprint"/>), so equal
    /// changes in several repositories are recognized without comparing redacted text. Null when the patch was not read
    /// completely. Internal: never shown to a provider or an agent.
    /// </summary>
    [JsonPropertyName("patchHash")]
    public string? PatchHash { get; set; }

    [JsonIgnore]
    public int Churn => (Added ?? 0) + (Deleted ?? 0);
}

/// <summary>
/// One commit of a pull request's history: its subject (the first line, a summary of the whole commit) and its size.
/// Bodies are never read.
/// </summary>
public sealed class GitEvidenceCommit
{
    [JsonPropertyName("oid")]
    public string Oid { get; set; } = string.Empty;

    /// <summary>Committer time in Unix seconds; orders the commits of several repositories into one history.</summary>
    [JsonPropertyName("committedAt")]
    public long CommittedAt { get; set; }

    [JsonPropertyName("subject")]
    public string Subject { get; set; } = string.Empty;

    [JsonPropertyName("filesChanged")]
    public int FilesChanged { get; set; }

    [JsonPropertyName("added")]
    public int Added { get; set; }

    [JsonPropertyName("deleted")]
    public int Deleted { get; set; }

    /// <summary>The size could not be read; the counts are not zero, they are unknown.</summary>
    [JsonPropertyName("statsUnknown")]
    public bool StatsUnknown { get; set; }

    [JsonIgnore]
    public int Churn => Added + Deleted;
}
