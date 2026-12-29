using GrayMoon.Worker.Models;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Abstractions;

/// <summary>
/// Local, read-only repository inspection. Answers questions about repository state without mutating it and
/// without contacting a remote, and exposes no backend detail (no process lanes, no lock intents), so the
/// backing implementation can change (git CLI today) without touching callers.
/// Network lookups (<c>ls-remote</c>), origin/HEAD repair and anything that writes stay on <see cref="IGitService"/>.
/// </summary>
public interface IGitRepositoryReader
{
    /// <summary>Gets the current branch name (e.g. "main"), or null when detached, unborn or unreadable.</summary>
    Task<string?> GetCurrentBranchNameAsync(string repoPath, CancellationToken ct);

    /// <summary>Returns the full SHA of HEAD, or null when the repo is missing/unborn or the command fails.</summary>
    Task<string?> GetHeadCommitAsync(string repoPath, CancellationToken ct);

    /// <summary>
    /// The commit of HEAD with "there are no commits" kept apart from "it could not be read". For callers that may only
    /// go on when there is nothing to lose. A branch that had commits and lost its ref counts as not readable.
    /// </summary>
    Task<CommitRead> ReadHeadCommitAsync(string repoPath, CancellationToken ct);

    /// <summary>
    /// The commit of the local branch <paramref name="branch"/>, with the same three answers as
    /// <see cref="ReadHeadCommitAsync"/>. "None" is a branch that does not exist and never had a commit here.
    /// </summary>
    Task<CommitRead> ReadLocalBranchCommitAsync(string repoPath, string branch, CancellationToken ct);

    /// <summary>The commit with the full id <paramref name="sha"/>; an id this repository does not have is not readable.</summary>
    Task<CommitRead> ReadCommitAsync(string repoPath, string sha, CancellationToken ct);

    /// <summary>The paths in the index; empty when nothing is staged or tracked, null when they could not be read.</summary>
    Task<IReadOnlyList<string>?> GetIndexedFilesAsync(string repoPath, CancellationToken ct);

    /// <summary>
    /// Commit, branch and checked-out tag of HEAD from one git process (a second one only when detached), with the
    /// same answers as <see cref="GetHeadCommitAsync"/>, <see cref="GetCurrentBranchNameAsync"/> and
    /// <see cref="GetCheckedOutTagAsync"/>. For callers that read many repositories: a git process costs over a
    /// second on some machines.
    /// </summary>
    Task<HeadState> GetHeadStateAsync(string repoPath, CancellationToken ct);

    /// <summary>
    /// Returns short names of local (<c>refs/heads/&lt;name&gt;</c>) and remote-tracking (<c>refs/remotes/*/&lt;name&gt;</c>)
    /// refs that collide with <paramref name="branchName"/>, including refs nested under it (e.g. <c>name/sub</c>).
    /// Empty when none exist or the repository cannot be read.
    /// </summary>
    Task<IReadOnlyList<string>> FindBranchCollisionsAsync(string repoPath, string branchName, CancellationToken ct);

    /// <summary>
    /// <see cref="FindBranchCollisionsAsync"/> for the branch a new Feature gets, and in the same git process whether
    /// <paramref name="currentBranch"/> has a remote-tracking ref on origin. False when it has none or the
    /// repository cannot be read. No network: a branch published elsewhere since the last fetch counts as not there.
    /// </summary>
    Task<FeatureStartRefs> ReadFeatureStartRefsAsync(string repoPath, string newBranch, string? currentBranch, CancellationToken ct);

    /// <summary>
    /// How many commits reachable from <paramref name="sha"/> no remote-tracking branch of origin has, or null when git
    /// could not tell. Use after a fetch. The remote-tracking branch <paramref name="exceptBranch"/> is not counted as
    /// origin's: for a branch that origin said it does not have.
    /// </summary>
    Task<int?> CountCommitsNotOnOriginAsync(string repoPath, string sha, CancellationToken ct, string? exceptBranch = null);

    /// <summary>How many commits reachable from <paramref name="sha"/> the ref with the full name <paramref name="refName"/> does not have, or null when git could not tell.</summary>
    Task<int?> CountCommitsNotOnRefAsync(string repoPath, string sha, string refName, CancellationToken ct);

    /// <summary>Returns the full SHA for <paramref name="rev"/> (e.g. <c>origin/main</c>), or null on failure.</summary>
    Task<string?> RevParseAsync(string repoPath, string rev, CancellationToken ct);

    /// <summary>True when <paramref name="revision"/> resolves to an existing object/ref.</summary>
    Task<bool> RefExistsAsync(string repoPath, string revision, CancellationToken ct);

    /// <summary>The configured upstream of local branch <paramref name="branchName"/> (e.g. <c>origin/feature</c>), or null.</summary>
    Task<string?> GetUpstreamRefAsync(string repoPath, string branchName, CancellationToken ct);

    Task<string?> GetRemoteOriginUrlAsync(string repoPath, CancellationToken ct);

    /// <summary>
    /// Returns (outgoing count, incoming count, hasUpstream) for the current branch vs its upstream.
    /// When the branch has no upstream (or the remote upstream ref is missing): if the worktree has a
    /// Feature divergence base, outgoing is what is on neither that local parent branch nor the same branch on
    /// origin (<see cref="GetParentBranchRefsAsync"/>); otherwise outgoing is ahead of <paramref name="defaultBranchOriginRef"/> / the default origin branch. Incoming is null
    /// and hasUpstream is false in those cases.
    /// </summary>
    Task<(int? Outgoing, int? Incoming, bool HasUpstream)> GetCommitCountsAsync(string repoPath, string branchName, string? defaultBranchOriginRef, CancellationToken ct, bool skipUpstreamCheck = false);

    /// <summary>
    /// The refs <see cref="GetCommitCountsAsync"/> counts outgoing commits against when the branch has no usable
    /// upstream: those of <see cref="GetParentBranchRefsAsync"/>, or the default origin branch when there are none.
    /// Empty when neither can be resolved, null when git could not say which refs exist.
    /// </summary>
    Task<IReadOnlyList<string>?> GetNoUpstreamCompareRefsAsync(string repoPath, string branchName, CancellationToken ct);

    /// <summary>
    /// The refs of the Feature's parent branch (<see cref="GetDivergenceBaseBranchAsync"/>) that exist here, by full
    /// name: the local branch and the branch on origin. A commit on either is not the Feature's own. Empty when no
    /// parent is recorded or neither ref exists; null when git could not say, which is never "no parent".
    /// </summary>
    /// <param name="branchName">The branch whose commits are counted; its own ref is never in the answer. Null on a detached HEAD.</param>
    Task<IReadOnlyList<string>?> GetParentBranchRefsAsync(string repoPath, string? branchName, CancellationToken ct);

    /// <summary>Same work as <see cref="GetCommitCountsAsync"/> but also reports whether the counts and the upstream flag could be determined at all, so callers can leave persisted values alone instead of overwriting them with nulls after a failed git command.</summary>
    Task<CommitCountsProbeResult> ProbeCommitCountsAsync(string repoPath, string branchName, string? defaultBranchOriginRef, CancellationToken ct, bool skipUpstreamCheck = false);

    /// <summary>Returns (behind, ahead, defaultBranchName) for the current branch vs the default branch. DefaultBranchName is without "origin/" prefix. When <paramref name="defaultBranchOriginRef"/> is provided, uses it instead of resolving.</summary>
    Task<(int? DefaultBehind, int? DefaultAhead, string? DefaultBranchName)> GetCommitCountsVsDefaultAsync(string repoPath, string? defaultBranchOriginRef, CancellationToken ct);

    /// <summary>Gets all local branch names (without 'origin/' prefix).</summary>
    Task<IReadOnlyList<string>> GetLocalBranchesAsync(string repoPath, CancellationToken ct);

    /// <summary>
    /// Tags, local branches, origin branches and the checked-out branch from a single query, with the
    /// same contents and order as <see cref="GetTagsAsync"/>, <see cref="GetLocalBranchesAsync"/> and
    /// <see cref="GetRemoteBranchesFromRefsAsync"/>. Returns null when the repository is missing or the query failed, in which case use
    /// the single-purpose reads. Deliberately coarse-grained: do not split it back into many small reads.
    /// </summary>
    Task<RefSnapshot?> GetRefSnapshotAsync(string repoPath, CancellationToken ct);

    /// <summary>Gets all remote branch names from local refs (refs/remotes/origin). Use after fetch; no network.</summary>
    Task<IReadOnlyList<string>> GetRemoteBranchesFromRefsAsync(string repoPath, CancellationToken ct);

    /// <summary>Gets the default branch name (e.g., "main" or "master") without "origin/" prefix, resolved from local refs.</summary>
    Task<string?> GetDefaultBranchNameAsync(string repoPath, CancellationToken ct);

    /// <summary>Gets the default branch origin ref (e.g., "origin/main") for passing to the commit-count reads to avoid resolving twice.</summary>
    Task<string?> GetDefaultBranchOriginRefAsync(string repoPath, CancellationToken ct);

    /// <summary>Gets all tag names in the repository (newest first when supported, then alphabetical).</summary>
    Task<IReadOnlyList<string>> GetTagsAsync(string repoPath, CancellationToken ct);

    /// <summary>Returns the tag name HEAD points to when the repo is in a detached HEAD state AND that commit is the exact tip of a tag; otherwise null.</summary>
    Task<string?> GetCheckedOutTagAsync(string repoPath, CancellationToken ct);

    /// <summary>Reads the worktree-local divergence base branch name (Feature PR parent), or null when unset (hooks then use default).</summary>
    Task<string?> GetDivergenceBaseBranchAsync(string repoPath, CancellationToken ct);
}

/// <summary>What a read of a commit found out. The default is <see cref="NotReadable"/>, so a forgotten case is never "no commits".</summary>
public enum CommitReadKind
{
    /// <summary>A timeout, a damaged ref or object, or no usable repository.</summary>
    NotReadable,

    /// <summary>There is a commit and git can read it.</summary>
    Commit,

    /// <summary>Git answered that there is no commit.</summary>
    None,
}

/// <summary>One answer of <see cref="IGitRepositoryReader.ReadHeadCommitAsync"/>; <paramref name="Sha"/> is set only for a commit.</summary>
/// <param name="Error">For <see cref="CommitReadKind.NotReadable"/>: what git said, or why it was not started; null when it said nothing.</param>
public readonly record struct CommitRead(CommitReadKind Kind, string? Sha = null, string? Error = null);
