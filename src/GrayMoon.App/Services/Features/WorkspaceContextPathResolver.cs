using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Features;

public sealed class WorkspaceContextPathResolver(
    IDbContextFactory<AppDbContext> dbContextFactory,
    WorkspaceService workspaceService,
    IWorkspaceFeatureContextResolver contextResolver) : IWorkspaceContextPathResolver
{
    public async Task<string> GetContextRootAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        var info = await contextResolver.GetRequiredAsync(contextId, cancellationToken: cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking()
            .FirstOrDefaultAsync(w => w.WorkspaceId == info.WorkspaceId, cancellationToken)
            ?? throw new InvalidOperationException($"Workspace {info.WorkspaceId} was not found.");

        if (info.IsSpecialWorkspace)
            return await ResolveSpecialWorkspaceFolderAsync(workspace.Name, workspace, cancellationToken);

        var featureName = info.FeatureName
            ?? throw new InvalidOperationException($"Feature context {contextId.Value} has no Feature name.");

        // Prefer persisted root unless it is a drive-root .graymoon path (legacy bug: C:\.graymoon\...).
        // Persisted roots stay put when the global Feature storage setting changes.
        if (!string.IsNullOrWhiteSpace(workspace.ManagedFeatureStorageRoot)
            && !WorkerPath.IsLegacyWindowsDriveRootGraymoonPath(workspace.ManagedFeatureStorageRoot))
        {
            return WorkerPath.Combine(workspace.ManagedFeatureStorageRoot, featureName);
        }

        var storageRoot = await workspaceService.ResolveFeatureStorageRootPathAsync(
            persistIfMissing: false,
            cancellationToken);
        if (string.IsNullOrWhiteSpace(storageRoot))
            throw new InvalidOperationException(
                "Feature storage root is not configured. Set it on the Settings page (or connect the Worker so the host user profile can be used as the default).");

        var derivedFeaturesRoot = WorkerPath.Combine(storageRoot, workspace.Name, "features");
        return WorkerPath.Combine(derivedFeaturesRoot, featureName);
    }

    public async Task<string> GetRepositoryPathAsync(
        WorkspaceFeatureContextId contextId,
        int workspaceRepositoryId,
        CancellationToken cancellationToken = default)
    {
        var info = await contextResolver.GetRequiredAsync(contextId, cancellationToken: cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var link = await db.WorkspaceRepositories
            .AsNoTracking()
            .Include(l => l.Repository)
            .FirstOrDefaultAsync(
                l => l.WorkspaceRepositoryId == workspaceRepositoryId && l.WorkspaceId == info.WorkspaceId,
                cancellationToken)
            ?? throw new InvalidOperationException(
                $"WorkspaceRepository {workspaceRepositoryId} was not found in workspace {info.WorkspaceId}.");

        var repoName = link.Repository?.RepositoryName
            ?? throw new InvalidOperationException($"Repository name missing for WorkspaceRepository {workspaceRepositoryId}.");

        if (!info.IsSpecialWorkspace)
            return await FeaturePathAsync(db, contextId, info.FeatureName, repoName, await FeatureRowAsync(db, contextId, workspaceRepositoryId, cancellationToken), cancellationToken);

        // Workspace-role repository: the working tree is the context root itself.
        var contextRoot = await GetContextRootAsync(contextId, cancellationToken);
        return link.Role == WorkspaceRepositoryRole.Workspace ? contextRoot : WorkerPath.Combine(contextRoot, repoName);
    }

    private static Task<WorkspaceFeatureRepository?> FeatureRowAsync(
        AppDbContext db, WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken) =>
        db.WorkspaceFeatureRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.WorkspaceFeatureContextId == contextId.Value && r.WorkspaceRepositoryId == workspaceRepositoryId,
                cancellationToken);

    /// <summary>
    /// The stored worktree of a member. Any other repository is refused: a calculated path would point at a folder the
    /// Feature does not have. Creation, repair and removal read the destination from the row itself.
    /// </summary>
    private static async Task<string> FeaturePathAsync(
        AppDbContext db, WorkspaceFeatureContextId contextId, string? featureName, string repositoryName, WorkspaceFeatureRepository? row, CancellationToken cancellationToken)
    {
        var membership = FeatureMembership.Classify(row?.State);
        if (membership != FeatureRepositoryMembership.Member)
        {
            throw new RepositoryNotInFeatureException(
                contextId, featureName ?? $"#{contextId.Value}", repositoryName, membership,
                await FeatureMembership.IsRemovalIncompleteAsync(db, contextId, cancellationToken));
        }

        if (string.IsNullOrWhiteSpace(row!.WorktreePath))
            throw new InvalidOperationException($"No worktree path is stored for repository '{repositoryName}' in Feature '{featureName}'.");

        // A Windows Worker/git may persist worktree paths with forward slashes (e.g. C:/Users/...); WorkerPath.Normalize
        // fixes that to '\' while leaving an already-POSIX path (a Linux/macOS Worker) untouched.
        return WorkerPath.Normalize(row.WorktreePath);
    }

    public Task<IReadOnlyDictionary<int, string>> GetRepositoryPathsAsync(
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> workspaceRepositoryIds,
        CancellationToken cancellationToken = default) => ReadPathsAsync(contextId, workspaceRepositoryIds, membersOnly: false, cancellationToken);

    public Task<IReadOnlyDictionary<int, string>> GetMemberPathsAsync(
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> workspaceRepositoryIds,
        CancellationToken cancellationToken = default) => ReadPathsAsync(contextId, workspaceRepositoryIds, membersOnly: true, cancellationToken);

    private async Task<IReadOnlyDictionary<int, string>> ReadPathsAsync(
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> workspaceRepositoryIds,
        bool membersOnly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspaceRepositoryIds);
        var ids = workspaceRepositoryIds.Distinct().ToList();
        var result = new Dictionary<int, string>(ids.Count);
        if (ids.Count == 0)
            return result;

        var info = await contextResolver.GetRequiredAsync(contextId, cancellationToken: cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Include(l => l.Repository)
            .Where(l => l.WorkspaceId == info.WorkspaceId && ids.Contains(l.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);
        var linkById = links.ToDictionary(l => l.WorkspaceRepositoryId);

        var rowById = info.IsSpecialWorkspace
            ? []
            : await db.WorkspaceFeatureRepositories
                .AsNoTracking()
                .Where(r => r.WorkspaceFeatureContextId == contextId.Value && ids.Contains(r.WorkspaceRepositoryId))
                .ToDictionaryAsync(r => r.WorkspaceRepositoryId, cancellationToken);

        string? contextRoot = null;
        async Task<string> RootAsync() => contextRoot ??= await GetContextRootAsync(contextId, cancellationToken);

        foreach (var id in ids)
        {
            if (!linkById.TryGetValue(id, out var link))
                throw new InvalidOperationException(
                    $"WorkspaceRepository {id} was not found in workspace {info.WorkspaceId}.");

            var repoName = link.Repository?.RepositoryName
                ?? throw new InvalidOperationException($"Repository name missing for WorkspaceRepository {id}.");

            if (membersOnly && !info.IsSpecialWorkspace
                && FeatureMembership.Classify(rowById.GetValueOrDefault(id)?.State) != FeatureRepositoryMembership.Member)
                continue;

            if (!info.IsSpecialWorkspace)
                result[id] = await FeaturePathAsync(db, contextId, info.FeatureName, repoName, rowById.GetValueOrDefault(id), cancellationToken);
            else if (link.Role == WorkspaceRepositoryRole.Workspace)
                result[id] = await RootAsync();
            else
                result[id] = WorkerPath.Combine(await RootAsync(), repoName);
        }

        return result;
    }

    public async Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default)
    {
        var contextRoot = await GetContextRootAsync(contextId, cancellationToken);
        // The context root is Worker-host-shaped (Windows or POSIX), which may differ from
        // the App's own OS (e.g. App in Linux Docker, Worker on Windows) - never use host Path.*.
        var folderName = WorkerPath.GetFileName(contextRoot);
        if (string.IsNullOrWhiteSpace(folderName))
            throw new InvalidOperationException($"Cannot derive worker folder name from context root '{contextRoot}'.");

        var parent = WorkerPath.GetDirectoryName(contextRoot);
        if (string.IsNullOrWhiteSpace(parent))
            throw new InvalidOperationException($"Cannot derive worker parent root from context root '{contextRoot}'.");

        var info = await contextResolver.GetRequiredAsync(contextId, cancellationToken: cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspaceRepositoryName = await db.WorkspaceRepositories
            .AsNoTracking()
            .Include(l => l.Repository)
            .Where(l => l.WorkspaceId == info.WorkspaceId && l.Role == WorkspaceRepositoryRole.Workspace)
            .Select(l => l.Repository!.RepositoryName)
            .FirstOrDefaultAsync(cancellationToken);

        return new WorkerWorkspaceArgs(parent, folderName, workspaceRepositoryName);
    }

    private async Task<string> ResolveSpecialWorkspaceFolderAsync(
        string workspaceName,
        Models.Workspace workspace,
        CancellationToken cancellationToken)
    {
        var configuredRoot = await workspaceService.GetRootPathForWorkspaceAsync(workspace, cancellationToken);
        if (string.IsNullOrWhiteSpace(configuredRoot))
            throw new InvalidOperationException($"Workspace root is not configured for workspace {workspaceName}.");

        var folder = workspaceService.GetWorkspacePath(workspaceName, configuredRoot);
        if (string.IsNullOrWhiteSpace(folder))
            throw new InvalidOperationException($"Workspace folder path is empty for workspace {workspaceName}.");

        return folder.TrimEnd('\\', '/');
    }
}
