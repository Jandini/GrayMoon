using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Requests;

/// <summary>
/// Removes a linked worktree via <c>git worktree remove</c>.
/// <see cref="Force"/> may be true only when the caller has already authorized destructive discard.
/// </summary>
public sealed class RemoveGitWorktreeRequest
{
    [JsonPropertyName("mainRepositoryPath")]
    public string? MainRepositoryPath { get; set; }

    [JsonPropertyName("worktreePath")]
    public string? WorktreePath { get; set; }

    /// <summary>When true, runs <c>git worktree remove --force</c>. Must only be set after explicit authorization.</summary>
    [JsonPropertyName("force")]
    public bool Force { get; set; }

    /// <summary>
    /// Optional: this Feature's root folder (<c>featureStorageRoot\&lt;FeatureName&gt;</c>). Deleted after the
    /// worktree is removed, but only when it is then empty. Ignored unless <see cref="FeatureStorageRoot"/>
    /// is also set.
    /// </summary>
    [JsonPropertyName("featureRootPath")]
    public string? FeatureRootPath { get; set; }

    /// <summary>
    /// Optional, defaults to false. When true, runs <c>git worktree unlock</c> before the remove, so a
    /// locked worktree (<c>git worktree lock</c>) can be removed. Must only be set after explicit
    /// authorization. An old App never sends this; behaviour is then unchanged (D5).
    /// </summary>
    [JsonPropertyName("unlock")]
    public bool Unlock { get; set; }

    /// <summary>
    /// Optional: the HEAD commit the worktree had when its changes were reviewed, or without <see cref="Force"/> the commit
    /// it has when it holds no work. A worktree that is on another commit now is kept and reported as <c>ChangedSinceReview</c>.
    /// </summary>
    [JsonPropertyName("expectedHeadSha")]
    public string? ExpectedHeadSha { get; set; }

    /// <summary>
    /// Required together with <see cref="Force"/> while the worktree folder exists: the <c>workingTreeFingerprint</c> of
    /// the inspection whose changes were reviewed. A worktree with other uncommitted changes, or a forced removal
    /// without this value, is kept and reported as <c>ChangedSinceReview</c>. Not read without <see cref="Force"/>.
    /// </summary>
    [JsonPropertyName("expectedWorkingTreeFingerprint")]
    public string? ExpectedWorkingTreeFingerprint { get; set; }

    /// <summary>
    /// Optional, for the worktree that holds the other repository folders of a Feature: their absolute paths. Git deletes ignored
    /// folders without a word, and the managed <c>.gitignore</c> block lists exactly these. Right before git removes the
    /// worktree each has to be gone, without files, or a leftover of GrayMoon's own recorded removal. Otherwise nothing is
    /// deleted: <c>NestedRepository</c> for a repository, <c>DisconnectedFolder</c> for anything else, with the folder named.
    /// A path that is not inside <see cref="WorktreePath"/> is refused with <c>InvalidRepositoryFolder</c>. Read with and
    /// without <see cref="Force"/>; without this field the folders are not looked at. A repository at exactly one of them is no part of the
    /// changes that <see cref="ExpectedWorkingTreeFingerprint"/> is compared with, as in the inspection that got the same list.
    /// </summary>
    [JsonPropertyName("repositoryFolderPaths")]
    public List<string>? RepositoryFolderPaths { get; set; }

    /// <summary>
    /// Optional: the Workspace's persisted Feature storage root, ending in <c>&lt;Workspace&gt;\features</c>.
    /// Required, together with <see cref="FeatureRootPath"/>, before any leftover worktree files are deleted;
    /// without it, leftover files are only reported. An old App that does not send this gets today's
    /// behaviour: no residue deletion.
    /// </summary>
    [JsonPropertyName("featureStorageRoot")]
    public string? FeatureStorageRoot { get; set; }
}
