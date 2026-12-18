using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Orchestration;

/// <summary>
/// The existing workflows <see cref="PrepareWorkspaceOrchestrator"/> sequences. Production runs them unchanged; tests
/// substitute them to check which phases run.
/// </summary>
public interface IPrepareWorkspacePhases
{
    /// <summary>
    /// The sync-before-prepare gate (plan 4A.1): a fetch of the repositories the branches will be created in, so the
    /// remote base each new branch starts from (<c>origin/&lt;base&gt;</c>) is current. Moves no branch and changes no
    /// working tree. Returns the repositories whose fetch failed, with the reason; throws when the Worker is not connected.
    /// </summary>
    Task<IReadOnlyDictionary<int, string>> FetchBasesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    Task<BranchCreationOutcome> CreateBranchesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string newBranchName,
        string baseBranch,
        IReadOnlySet<int>? repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken);

    /// <summary>Updates and commits only in <paramref name="repositoryIds"/>, the repositories on the new branch; null is every one.</summary>
    Task<DependencyUpdateRunResult> UpdateDependenciesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? repositoryIds,
        string? commitMessage,
        IProgress<OperationProgress>? progress,
        Action<int, string> setRepositoryError,
        Action<int, string> setLevelError,
        CancellationToken cancellationToken);

    Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string? commitMessage,
        bool restorePackages,
        Action<OperationProgress> reportOverlay,
        Action<int, string> setRepositoryError,
        Action<int, string> setLevelError,
        CancellationToken cancellationToken);
}

/// <summary>
/// Branch creation with inline state sync (hooks suppressed), the dependency update, and the shared combined Update and Push.
/// Restore packages is the caller's choice and starts off in the dialog. The update alone commits only in the selected
/// repositories, which the branch gate proved to be on the new branch; one that was not selected may be on its default
/// branch. The pipeline takes every repository: the dialog leaves out only repositories on a tag, which it skips anyway.
/// </summary>
public sealed class PrepareWorkspacePhases(
    WorkspaceBranchHandler branchHandler,
    DependencyUpdateOrchestrator dependencyUpdateOrchestrator,
    IWorkspaceUpdateAndPushOperations updateAndPush,
    GrayMoon.App.Services.Git.WorkspaceGitService gitService) : IPrepareWorkspacePhases
{
    public Task<IReadOnlyDictionary<int, string>> FetchBasesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => gitService.QuickFetchAsync(
            workspaceId,
            contextId,
            repositoryIds,
            onProgress: (done, total) => progress.Report($"Fetched {done} of {total}", done, total),
            cancellationToken);

    public Task<BranchCreationOutcome> CreateBranchesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string newBranchName,
        string baseBranch,
        IReadOnlySet<int>? repositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
        => branchHandler.CreateBranchesWithOutcomeAsync(
            workspaceId,
            contextId,
            newBranchName,
            baseBranch,
            repositoryIds,
            progress,
            syncState: true,
            cancellationToken);

    public Task<DependencyUpdateRunResult> UpdateDependenciesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? repositoryIds,
        string? commitMessage,
        IProgress<OperationProgress>? progress,
        Action<int, string> setRepositoryError,
        Action<int, string> setLevelError,
        CancellationToken cancellationToken)
        => dependencyUpdateOrchestrator.RunAsync(
            workspaceId,
            contextId,
            cancellationToken,
            progress,
            setRepositoryError,
            setLevelError,
            onAppSideComplete: null,
            repoIdsToUpdate: null,
            commitMessage: commitMessage,
            includeDepsInCommitMessage: true,
            onlyRepositoryIds: repositoryIds);

    public Task<UpdateAndPushExecutionResult> UpdateAndPushAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string? commitMessage,
        bool restorePackages,
        Action<OperationProgress> reportOverlay,
        Action<int, string> setRepositoryError,
        Action<int, string> setLevelError,
        CancellationToken cancellationToken)
        => updateAndPush.ExecuteAsync(
            new StartUpdateAndPush(
                workspaceId,
                contextId,
                MaxLevel: null,
                commitMessage,
                IncludeDepsInCommitMessage: true,
                restorePackages,
                Origin: "PrepareWorkspace"),
            new UpdateAndPushObserver(SetRepositoryError: setRepositoryError, SetLevelError: setLevelError, Report: reportOverlay),
            cancellationToken);
}
