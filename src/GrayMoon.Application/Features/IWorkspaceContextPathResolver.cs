namespace GrayMoon.Application.Features;

public interface IWorkspaceContextPathResolver
{
    /// <summary>Resolves the physical root for a context (Workspace checkout root or Feature features directory).</summary>
    Task<string> GetContextRootAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default);

    /// <summary>Resolves the absolute repository path for a workspace-repository link inside a context.</summary>
    /// <exception cref="RepositoryNotInFeatureException">
    /// The Feature does not have the repository, or it is being added, needs repair or is being removed. No path is given.
    /// </exception>
    Task<string> GetRepositoryPathAsync(WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the absolute repository paths for several workspace-repository links inside a context in one
    /// pass. Equal to calling <see cref="GetRepositoryPathAsync"/> per id (an unknown id throws the same
    /// <see cref="InvalidOperationException"/>, a repository the Feature does not have the same
    /// <see cref="RepositoryNotInFeatureException"/>). The default implementation falls back to per-id calls.
    /// </summary>
    async Task<IReadOnlyDictionary<int, string>> GetRepositoryPathsAsync(
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> workspaceRepositoryIds,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<int, string>(workspaceRepositoryIds.Count);
        foreach (var id in workspaceRepositoryIds)
            result[id] = await GetRepositoryPathAsync(contextId, id, cancellationToken);
        return result;
    }

    /// <summary>
    /// The paths of those of the links that are members of the context, for a bulk operation. One that is not is left out: the
    /// state and the path are read together, so a repository that started to leave the Feature meanwhile fails nothing.
    /// The default implementation is for a resolver whose repositories are all members.
    /// </summary>
    Task<IReadOnlyDictionary<int, string>> GetMemberPathsAsync(
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> workspaceRepositoryIds,
        CancellationToken cancellationToken = default) => GetRepositoryPathsAsync(contextId, workspaceRepositoryIds, cancellationToken);

    /// <summary>
    /// Splits the context root into the worker <c>workspaceRoot</c> (parent) + folder name pair
    /// expected by Worker commands that call <c>GetWorkspacePath(root, name)</c>, plus the
    /// Workspace-role repository name (null when none). It says nothing about a repository: a caller that adds a
    /// repository name to the command takes it from the members of the context, or refuses it first.
    /// </summary>
    Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default);
}
