using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.WorkspaceManifest;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Policy;

/// <summary>
/// Source repositories added to a Workspace start with the Workspace's read-only default. A repository added from a
/// folder that already exists may hold commits that are only on this machine, so those that start read-only go
/// through the activation check: one that is blocked is made writable on this computer (an override in
/// graymoon.local.json, so the shared definition is not changed) and reported. A Workspace without a Workspace
/// repository has no local file and keeps the change in the database as before. Nothing else is changed.
/// </summary>
public sealed class ReferenceImportGuard(
    IDbContextFactory<AppDbContext> dbContextFactory,
    ReferenceActivationChecker activationChecker,
    ILogger<ReferenceImportGuard> logger,
    WorkspaceLocalSettings? localSettings = null)
{
    /// <summary>
    /// Checks the read-only links among <paramref name="repositoryIds"/> and returns one message per repository that
    /// was made writable, or why it could not be. Empty when none of them is read-only.
    /// </summary>
    public async Task<IReadOnlyList<string>> ApplyAsync(
        int workspaceId,
        IReadOnlyCollection<int> repositoryIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repositoryIds);
        if (repositoryIds.Count == 0)
            return [];

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var referenceIds = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(link => link.WorkspaceId == workspaceId
                && repositoryIds.Contains(link.RepositoryId)
                && link.Role != WorkspaceRepositoryRole.Workspace
                && link.IsReference)
            .Select(link => link.RepositoryId)
            .ToListAsync(cancellationToken);
        if (referenceIds.Count == 0)
            return [];

        var report = await activationChecker.CheckAsync(workspaceId, referenceIds, cancellationToken);
        var blocked = report.Blocks
            .GroupBy(finding => finding.RepositoryId)
            .OrderBy(group => group.First().RepositoryName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (blocked.Count == 0)
            return [];

        var blockedIds = blocked.Select(group => group.Key).ToList();
        var links = await db.WorkspaceRepositories
            .Include(link => link.Repository)
            .Where(link => link.WorkspaceId == workspaceId && blockedIds.Contains(link.RepositoryId))
            .ToListAsync(cancellationToken);
        var hasWorkspaceRepository = await db.WorkspaceRepositories.AnyAsync(
            link => link.WorkspaceId == workspaceId && link.Role == WorkspaceRepositoryRole.Workspace, cancellationToken);
        var local = hasWorkspaceRepository && localSettings is not null;

        if (local)
        {
            var urls = links.Select(link => link.Repository?.CloneUrl).OfType<string>().ToList();
            var write = await localSettings.UpdateAsync(
                workspaceId,
                manifest => urls.Aggregate(manifest, (m, url) => m.WithRepository(url, false, null)),
                cancellationToken);
            if (!write.Success)
            {
                return [.. blocked.Select(group =>
                    $"{string.Join(" ", group.Select(finding => finding.Message))} It stays read only: {write.Error}")];
            }

            await localSettings.ReconcileAsync(workspaceId, verifyActivation: false, cancellationToken);
        }
        else
        {
            foreach (var link in links)
                WorkspaceReferenceProjection.SetShared(link, false);
            await db.SaveChangesAsync(cancellationToken);
        }

        logger.LogInformation(
            "Persistence: saved WorkspaceRepository links. Action=ImportKeptWritable, WorkspaceId={WorkspaceId}, RepositoryIds=[{RepositoryIds}]",
            workspaceId, string.Join(", ", blockedIds));

        var outcome = local ? "It was added as writable on this computer, not read only." : "It was added as writable, not read only.";
        return [.. blocked.Select(group => $"{string.Join(" ", group.Select(finding => finding.Message))} {outcome}")];
    }
}
