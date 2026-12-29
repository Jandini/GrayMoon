using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>
/// Creates a linked Feature worktree from a committed base SHA:
/// <c>git worktree add -b &lt;branch&gt; &lt;worktreePath&gt; &lt;baseCommitSha&gt;</c>, or
/// <c>git worktree add --detach &lt;worktreePath&gt; &lt;baseCommitSha&gt;</c> when <see cref="Detach"/> is set.
/// Offline-safe. <c>--force</c> is only used to replace the registration of this same path when its folder is gone or
/// empty; an existing branch is then checked out as it is instead of created.
/// </summary>
/// <remarks>
/// The command itself runs no version or project enrichment. It carries
/// <see cref="WorkspaceCommandRequest.Capabilities"/> because <c>git worktree add</c> fires the shared
/// <c>post-checkout</c> hook, and that hook resolves the workspace profile from the capability cache this
/// request warms.
/// </remarks>
public sealed class CreateGitWorktreeRequest : WorkspaceCommandRequest
{
    [JsonPropertyName("mainRepositoryPath")]
    public string? MainRepositoryPath { get; set; }

    [JsonPropertyName("worktreePath")]
    public string? WorktreePath { get; set; }

    /// <summary>Feature branch name (equals Feature name). Ignored when <see cref="Detach"/> is set.</summary>
    [JsonPropertyName("branchName")]
    public string? BranchName { get; set; }

    /// <summary>
    /// Create a detached worktree at <see cref="BaseCommitSha"/> with no Feature branch
    /// (repositories pinned to a tag in the special Workspace stay on that tag).
    /// </summary>
    [JsonPropertyName("detach")]
    public bool Detach { get; set; }

    /// <summary>When set with <see cref="RepositoryId"/>, refreshes the shared sync hooks before creating the worktree.</summary>
    [JsonPropertyName("workspaceId")]
    public int? WorkspaceId { get; set; }

    [JsonPropertyName("repositoryId")]
    public int? RepositoryId { get; set; }

    /// <summary>Committed HEAD SHA from the special Workspace checkout used as the start point.</summary>
    [JsonPropertyName("baseCommitSha")]
    public string? BaseCommitSha { get; set; }

    /// <summary>
    /// Feature parent branch for ahead/behind divergence (PR base). Persisted on the new worktree's git dir
    /// so commit/checkout hooks count vs parent instead of the repository default.
    /// </summary>
    [JsonPropertyName("divergenceBaseBranch")]
    public string? DivergenceBaseBranch { get; set; }

    /// <summary>
    /// The repository was never a member of the Feature, so nobody was told to work on <see cref="BranchName"/>. A branch that
    /// an earlier try left is taken over only when it is at <see cref="BaseCommitSha"/>.
    /// </summary>
    [JsonPropertyName("requireBranchAtBase")]
    public bool RequireBranchAtBase { get; set; }
}
