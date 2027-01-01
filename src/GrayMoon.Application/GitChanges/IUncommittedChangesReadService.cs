using GrayMoon.Application.Features;

namespace GrayMoon.Application.GitChanges;

/// <summary>
/// The review of files that are not committed: the stored list of one repository, and the last commit against the files in the folder.
/// Only reads: nothing here can stage, unstage, discard or commit, and nothing waits for a scan.
/// </summary>
public interface IUncommittedChangesReadService : IReviewSource
{
    Task<HistoricalAnswer<HistoricalMoment>> OpenAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The commit that took the changes of a file, from the stored history. None says nothing about where the changes are, and the history can also not reach
    /// from one commit to the other (its read failed, or it was rewritten).
    /// </summary>
    /// <param name="fromSha">The last commit when the file was read; null when there was none.</param>
    /// <param name="toSha">The last commit of the newest list.</param>
    Task<UncommittedEndAnswer> FindEndAsync(HistoricalMoment moment, string path, string? fromSha, string? toSha, CancellationToken cancellationToken = default);
}

/// <param name="End">Null when no such commit is stored.</param>
/// <param name="IsKnown">False while the history of the last commit is still to be read: there can be such a commit then. The read raises a change of the history when it ends.</param>
public sealed record UncommittedEndAnswer(UncommittedEnd? End, bool IsKnown = true);

/// <param name="Sha">The newest commit that changed the file.</param>
/// <param name="Path">The path of the file in that commit, which can have renamed it.</param>
public sealed record UncommittedEnd(string Sha, string Path);
