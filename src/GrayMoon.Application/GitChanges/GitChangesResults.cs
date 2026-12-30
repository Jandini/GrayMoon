using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

public sealed class GitChangesMutationResult
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public GitChangeSnapshot? Snapshot { get; set; }
}

public sealed class GitChangesCommitResult
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? CommitSha { get; set; }

    /// <summary>The one parent of the new commit; null for a first commit, a merge commit, or when it could not be read.</summary>
    public string? ParentSha { get; set; }
    public GitChangeSnapshot? Snapshot { get; set; }
}
