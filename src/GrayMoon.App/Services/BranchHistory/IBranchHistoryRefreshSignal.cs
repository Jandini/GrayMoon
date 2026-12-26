namespace GrayMoon.App.Services.BranchHistory;

/// <summary>
/// Raised by the code that stores what a Git command did to a repository. Every context of a Workspace shares the
/// branches of a repository, so one fetch can change the history of a branch that is checked out somewhere else.
/// </summary>
public interface IBranchHistoryRefreshSignal
{
    /// <summary>
    /// Branches of these repositories may have moved. A hint: whether anything changed is decided by a read. Never blocks
    /// and never throws.
    /// </summary>
    /// <param name="workspaceRepositoryIds">WorkspaceRepositoryId values (the link, not the repository).</param>
    void RefsMayHaveMoved(params IEnumerable<int> workspaceRepositoryIds);
}
