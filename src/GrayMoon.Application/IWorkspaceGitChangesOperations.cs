using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.Application;

/// <summary>
/// Git Changes work in one repository of a context. A commit, stage, unstage or discard holds the context while it runs,
/// so Remove Feature waits for it; once the removal of the Feature was confirmed each of them fails with
/// <see cref="GrayMoon.Application.Operations.AdmissionRefusals.ContextRemovingText"/> and changes nothing.
/// </summary>
public interface IWorkspaceGitChangesOperations
{
    Task<WorkspaceGitChangesView?> GetAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    Task<GitChangesCommitResult> CommitAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        string commitMessage,
        bool stageAllFirst,
        CancellationToken cancellationToken);

    Task<GitChangesMutationResult> StageAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        GitChangeOperationScope scope,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken);

    Task<GitChangesMutationResult> UnstageAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        GitChangeOperationScope scope,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken);

    /// <summary>Undoes unstaged changes. They are lost; the caller has asked the person first.</summary>
    /// <param name="confirmedPaths">The files that the person was asked about, for every scope. Another file of the scope stays, and an empty list undoes nothing.</param>
    Task<GitChangesMutationResult> DiscardAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        GitChangeOperationScope scope,
        IReadOnlyList<string> paths,
        IReadOnlyList<string> confirmedPaths,
        CancellationToken cancellationToken);
}
