namespace GrayMoon.Worker.Models;

/// <summary>What a <c>git pull</c> did, decided from the state it left and not from the text git printed.</summary>
public sealed record GitPullResult(bool Success, string? ErrorMessage = null)
{
    /// <summary>
    /// The operation (<see cref="Services.GitOperationInProgress"/>) that was unfinished before the pull. Set only when
    /// the pull was refused for it: git pull did not run.
    /// </summary>
    public string? OperationInProgress { get; init; }

    /// <summary>This pull started a merge and did not finish it: <c>MERGE_HEAD</c> is there now and was not before.</summary>
    public bool MergeLeftOpen { get; init; }

    /// <summary>The merge this pull left open has unmerged entries in the index.</summary>
    public bool MergeConflict { get; init; }

    /// <summary>Fast-forward only: git refused because local changes would be overwritten.</summary>
    public bool LocalChangesBlock { get; init; }
}
