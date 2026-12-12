using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Mcp;

/// <summary>A Workspace an MCP grant may see.</summary>
public sealed record McpWorkspaceRef(int WorkspaceId, string Name, bool IsDefault, string RootPath);

/// <summary>A context (the special Workspace or a Feature) of an accessible Workspace.</summary>
public sealed record McpContextRef(McpWorkspaceRef Workspace, int ContextId, bool IsWorkspace, string? FeatureName, long StateRevision);

/// <summary>
/// The service-layer check every MCP tool goes through: a Workspace is visible to an agent only while its MCP switch
/// (<see cref="Workspace.McpEnabled"/>) is on, and a context only when it belongs to such a Workspace. A Workspace that
/// does not exist and one that is not open to agents look the same to the caller. Every call reads the database, so
/// switching a Workspace off takes effect on the next call, also inside a session.
/// </summary>
public sealed class McpWorkspaceAccess(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceFeatureContextResolver contextResolver)
{
    public async Task<IReadOnlyList<McpWorkspaceRef>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Workspaces.AsNoTracking()
            .Where(w => w.McpEnabled)
            .Select(w => new McpWorkspaceRef(w.WorkspaceId, w.Name, w.IsDefault, w.RootPath ?? string.Empty))
            .ToListAsync(cancellationToken);
        return rows.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<McpWorkspaceRef?> GetAsync(int workspaceId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Workspaces.AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId && w.McpEnabled)
            .Select(w => new McpWorkspaceRef(w.WorkspaceId, w.Name, w.IsDefault, w.RootPath ?? string.Empty))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>True when the Workspace has at least one Feature, so "no contextId" no longer names one obvious target.</summary>
    public async Task<bool> HasFeaturesAsync(int workspaceId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceFeatureContexts.AsNoTracking()
            .AnyAsync(c => c.WorkspaceId == workspaceId && c.Kind == WorkspaceFeatureContextKind.Feature, cancellationToken);
    }

    /// <summary>
    /// The context <paramref name="contextId"/> of an accessible Workspace, or its special Workspace context when
    /// <paramref name="contextId"/> is null. Null when the Workspace is not accessible or the context is not one of its
    /// contexts.
    /// </summary>
    public async Task<McpContextRef?> GetContextAsync(int workspaceId, int? contextId, CancellationToken cancellationToken)
    {
        var workspace = await GetAsync(workspaceId, cancellationToken);
        if (workspace is null)
            return null;

        var id = contextId ?? (await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken)).Value;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == id && c.WorkspaceId == workspaceId)
            .Select(c => new { c.WorkspaceFeatureContextId, c.Kind, FeatureName = c.WorkspaceFeature != null ? c.WorkspaceFeature.Name : null, c.StateRevision })
            .FirstOrDefaultAsync(cancellationToken);
        return row is null
            ? null
            : new McpContextRef(workspace, row.WorkspaceFeatureContextId, row.Kind == WorkspaceFeatureContextKind.Workspace, row.FeatureName, row.StateRevision);
    }
}
