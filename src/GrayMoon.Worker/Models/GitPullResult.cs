namespace GrayMoon.Worker.Models;

/// <summary>What a <c>git pull</c> did, decided from the state it left and not from the text git printed.</summary>
public sealed record GitPullResult(bool Success, string? ErrorMessage = null)
{
    /// <summary>
    /// The operation (<see cref="Services.GitOperationInProgress"/>) that was unfinished before the pull. Set only when
    /// the pull was refused for it: git pull did not run.
    /// </summary>
    public string? OperationInProgress { get; init; }

    /// <summary>
    /// When the merge that this pull started and did not finish was opened (<see cref="Services.GitOperationInProgress.MergeOpenedAt"/>);
    /// null when it left none. The repository is free once the pull has returned, so only this tells its merge from a later one.
    /// </summary>
    public DateTime? OpenMerge { get; init; }

    /// <summary>This pull started a merge and did not finish it: <c>MERGE_HEAD</c> is there now and was not before.</summary>
    public bool MergeLeftOpen => OpenMerge is not null;

    /// <summary>The merge this pull left open has unmerged entries in the index.</summary>
    public bool MergeConflict { get; init; }

    /// <summary>With <see cref="MergeConflict"/>: the files that have unmerged entries, relative to the repository.</summary>
    public IReadOnlyList<string> ConflictedPaths { get; init; } = [];

    /// <summary>
    /// The pull was cancelled while git ran and its merge could not be undone, so it is still open. Set only with
    /// <see cref="MergeLeftOpen"/>; <see cref="ErrorMessage"/> says it.
    /// </summary>
    public bool MergeAbortFailed { get; init; }

    /// <summary>Git refused because local changes would be overwritten. It touched nothing.</summary>
    public bool LocalChangesBlock { get; init; }
}
