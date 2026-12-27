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
    /// The commit that took the changes of a file, from the stored history. Null when none is known: that says nothing about where the changes are, and the
    /// history can also not reach from one commit to the other (not read yet, failed, or rewritten).
    /// </summary>
    /// <param name="fromSha">The last commit when the file was read; null when there was none.</param>
    /// <param name="toSha">The last commit of the newest list.</param>
    Task<UncommittedEnd?> FindEndAsync(HistoricalMoment moment, string path, string? fromSha, string? toSha, CancellationToken cancellationToken = default);
}

/// <param name="Sha">The newest commit that changed the file.</param>
/// <param name="Path">The path of the file in that commit, which can have renamed it.</param>
public sealed record UncommittedEnd(string Sha, string Path);
