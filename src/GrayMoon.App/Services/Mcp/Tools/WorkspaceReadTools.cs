using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary><c>gm_workspace_get</c>: one workspace's profile, capabilities, contexts and whether the Worker can be used.</summary>
public sealed class WorkspaceGetTool(
    McpWorkspaceAccess access,
    IWorkspaceCapabilitiesResolver capabilitiesResolver,
    IWorkerBridge workerBridge,
    IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_get",
        "Get workspace",
        "One workspace: profile, what GrayMoon does for it, context counts, Worker availability and what this client may do.",
        McpSchema.Object(McpToolArguments.WorkspaceId),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var workspaceId = call.Arguments.Int("workspaceId");
        var workspace = await access.GetAsync(workspaceId, cancellationToken);
        if (workspace is null)
            return McpResult.WorkspaceNotFound(workspaceId);

        var capabilities = await capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var repositoryCount = await db.WorkspaceRepositories.CountAsync(l => l.WorkspaceId == workspaceId, cancellationToken);
        var contexts = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId)
            .Select(c => new { c.WorkspaceFeatureContextId, c.Kind, c.StateRevision })
            .ToListAsync(cancellationToken);
        var special = contexts.FirstOrDefault(c => c.Kind == WorkspaceFeatureContextKind.Workspace);
        var workerUnavailable = workerBridge.GetUnavailableReason();

        return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new
        {
            id = workspace.WorkspaceId,
            name = workspace.Name,
            isDefault = workspace.IsDefault ? true : (bool?)null,
            profile = new
            {
                type = capabilities.Type.ToString(),
                versioning = capabilities.VersioningMode.ToString(),
                ci = capabilities.CiProvider.ToString(),
            },
            uses = McpAccessInfo.Uses(capabilities),
            repositoryCount,
            workspaceContextId = special?.WorkspaceFeatureContextId,
            workspaceStateRevision = special?.StateRevision,
            featureCount = contexts.Count(c => c.Kind == WorkspaceFeatureContextKind.Feature),
            worker = workerUnavailable is null ? "available" : "unavailable",
            workerReason = workerUnavailable,
            access = McpAccessInfo.Of(call.Caller),
        });
    }
}

/// <summary><c>gm_feature_list</c>: the contexts of a workspace (its own checkouts first, then each Feature).</summary>
public sealed class FeatureListTool(McpWorkspaceAccess access, IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_feature_list",
        "List features",
        "A workspace's contexts: the main checkouts (kind workspace) and each Feature with its contextId, state and repository count.",
        McpSchema.Object(McpToolArguments.WorkspaceId),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var workspaceId = call.Arguments.Int("workspaceId");
        if (await access.GetAsync(workspaceId, cancellationToken) is null)
            return McpResult.WorkspaceNotFound(workspaceId);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var contexts = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId)
            .Select(c => new
            {
                c.WorkspaceFeatureContextId,
                c.Kind,
                c.StateRevision,
                Name = c.WorkspaceFeature != null ? c.WorkspaceFeature.Name : null,
                State = c.WorkspaceFeature != null ? (WorkspaceFeatureLifecycleState?)c.WorkspaceFeature.LifecycleState : null,
                LastError = c.WorkspaceFeature != null ? c.WorkspaceFeature.LastError : null,
                Repositories = c.FeatureRepositories.Count(r => r.State != WorkspaceFeatureRepositoryState.Removed),
                Removing = c.FeatureRepositories.Any(r => r.State == WorkspaceFeatureRepositoryState.Removing || r.State == WorkspaceFeatureRepositoryState.Removed),
            })
            .ToListAsync(cancellationToken);
        var linkCount = await db.WorkspaceRepositories.CountAsync(l => l.WorkspaceId == workspaceId, cancellationToken);

        var items = contexts
            .OrderBy(c => c.Kind == WorkspaceFeatureContextKind.Workspace ? 0 : 1)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new
            {
                contextId = c.WorkspaceFeatureContextId,
                kind = c.Kind == WorkspaceFeatureContextKind.Workspace ? "workspace" : "feature",
                name = c.Name,
                state = c.State switch
                {
                    null => null,
                    WorkspaceFeatureLifecycleState.NeedsRepair => "needs_repair",
                    var s => s.Value.ToString().ToLowerInvariant(),
                },
                removeIncomplete = c.Removing ? true : (bool?)null,
                lastError = c.LastError,
                repositoryCount = c.Kind == WorkspaceFeatureContextKind.Workspace ? linkCount : c.Repositories,
                stateRevision = c.StateRevision,
            })
            .ToList();

        return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new { count = items.Count, contexts = items });
    }
}

/// <summary>
/// <c>gm_workspace_status</c>: the stored state of a context's repositories. By default only the repositories that
/// need attention; <c>sinceRevision</c> answers "unchanged" without a list when nothing was written since.
/// </summary>
public sealed class WorkspaceStatusTool(
    McpWorkspaceAccess access, McpContextReads reads, IWorkspaceCapabilitiesResolver capabilitiesResolver, IWorkerBridge workerBridge) : IMcpTool
{
    private const int DefaultLimit = 25;
    private const int MaxLimit = 100;

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_status",
        "Workspace status",
        "Start here. A whole context in one call, instead of git status, branch and log per repository: workspace, context, profile and your permissions, then per repository branch, sync, ahead/behind, change counts, version, level and PR. Stored state; default only repositories needing attention; sinceRevision answers just 'unchanged'.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Integer("sinceRevision", "stateRevision from an earlier answer; returns no rows when unchanged.", minimum: 0, maximum: long.MaxValue),
            McpProperty.Enum("select", "attention (default): only repositories needing attention; all: every repository.", ["attention", "all"]),
            McpToolArguments.Limit(DefaultLimit, MaxLimit),
            McpToolArguments.Cursor),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        if (call.Arguments.LongOrNull("sinceRevision") is long since && since == context!.StateRevision)
        {
            return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete,
                new { contextId = context.ContextId, stateRevision = context.StateRevision, unchanged = true });
        }

        var select = call.Arguments.StringOrNull("select") ?? "attention";
        var limit = call.Arguments.IntOrNull("limit") ?? DefaultLimit;
        var scope = $"status:{context!.ContextId}:{select}:{context.StateRevision}";
        if (McpToolArguments.DecodeCursor(call.Arguments.StringOrNull("cursor"), scope) is not int offset)
            return McpToolArguments.StaleCursor();

        var rows = await reads.LoadAsync(context, null, cancellationToken);
        var attention = rows.Where(McpContextReads.NeedsAttention).ToList();
        var selected = select == "all" ? rows : attention;
        var page = selected.Skip(offset).Take(limit).Select(McpContextReads.Project).ToList();
        var next = offset + page.Count < selected.Count ? McpToolArguments.EncodeCursor(scope, offset + page.Count) : null;

        var state = rows.Count == 0 ? McpQueryState.EmptyScope : selected.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches;
        // The first page also says where the agent is and what it may do, so finding the context costs no extra call.
        var profile = offset == 0 ? await capabilitiesResolver.GetAsync(context.Workspace.WorkspaceId, cancellationToken) : null;
        return McpResult.Query(state, McpCoverage.Complete, new
        {
            workspace = offset == 0 ? context.Workspace.Name : null,
            context = offset == 0 ? (context.IsWorkspace ? "workspace" : "feature " + context.FeatureName) : null,
            uses = profile is null ? null : McpAccessInfo.Uses(profile),
            worker = offset == 0 && workerBridge.GetUnavailableReason() is not null ? "unavailable" : null,
            access = offset == 0 ? McpAccessInfo.Of(call.Caller).Granted : null,
            contextId = context.ContextId,
            stateRevision = context.StateRevision,
            scopeCount = rows.Count,
            attentionCount = attention.Count,
            unknownCount = rows.Count(r => r.State is null || r.Changes is null),
            repositories = page,
            nextCursor = next,
        });
    }
}
