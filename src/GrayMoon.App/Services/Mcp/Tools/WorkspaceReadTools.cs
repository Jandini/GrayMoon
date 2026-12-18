using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_workspace_get</c>: one workspace's profile, capabilities, context counts and whether the Worker can be used.
/// With <c>includeContexts</c> it also lists the contexts (the main checkouts, then each Feature with its id, state
/// and repair flags), which is how an agent without <c>.graymoon/context.json</c> finds a contextId.
/// </summary>
public sealed class WorkspaceGetTool(
    McpWorkspaceAccess access,
    McpPathContexts pathContexts,
    IWorkspaceCapabilitiesResolver capabilitiesResolver,
    IWorkerBridge workerBridge,
    IDbContextFactory<AppDbContext> dbContextFactory) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_get",
        "Get workspace",
        "One workspace: profile, what GrayMoon does for it, context counts, Worker availability and what this client may do. With path, the workspace and contextId of that folder. includeContexts lists its contexts.",
        McpSchema.Object(
            McpProperty.Integer("workspaceId", "Workspace id. Or path."),
            McpProperty.String("path", "Your working directory: finds its workspace and context.", maxLength: 1000),
            McpProperty.Boolean("includeContexts", "True to list the contexts (main checkouts and Features) with their ids.")),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var path = call.Arguments.StringOrNull("path");
        if (call.Arguments.Has("workspaceId") == (path is not null))
            return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "Pass workspaceId or path (your working directory), one of them.");

        int? pathContextId = null;
        int workspaceId;
        if (path is not null)
        {
            var match = await pathContexts.FindAsync(path, cancellationToken);
            switch (match.Kind)
            {
                case McpPathMatchKind.Closed:
                    return McpResult.Refused("WorkspaceNotOpenToAgents", McpNextAction.AskUser,
                        "This folder belongs to a GrayMoon Workspace that is not turned on for AI agents. Do not use another Workspace: ask the user to turn on Let AI agents use GrayMoon in this Workspace (Edit Workspace, AI agents tab).");
                case McpPathMatchKind.SwitchUnread:
                    return McpResult.Refused("WorkspaceSwitchNotRead", McpNextAction.AskUser,
                        "This folder belongs to a GrayMoon Workspace whose graymoon.json could not be read (is the GrayMoon Worker running?), so it is not known whether AI agents may use it. Do not use another Workspace: ask the user.");
                case McpPathMatchKind.None:
                    return McpResult.Refused("NotInWorkspace", McpNextAction.AskUser,
                        "This folder is in no GrayMoon Workspace or Feature. Ask the user which Workspace they mean; do not pick one.");
                case McpPathMatchKind.Unknown:
                    return McpResult.Refused("PathNotResolved", McpNextAction.AskUser,
                        "GrayMoon could not check every Workspace folder (a Feature folder could not be resolved), so this folder's Workspace is not known. Ask the user which Workspace they mean.");
            }

            workspaceId = match.WorkspaceId!.Value;
            pathContextId = match.ContextId;
        }
        else
        {
            workspaceId = call.Arguments.Int("workspaceId");
        }

        var workspace = await access.GetAsync(workspaceId, cancellationToken);
        if (workspace is null)
            return McpResult.WorkspaceNotFound(workspaceId);

        var capabilities = await capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var repositoryCount = await db.WorkspaceRepositories.CountAsync(l => l.WorkspaceId == workspaceId, cancellationToken);
        // One of the repositories, easily mixed up with the Workspace itself: "wrap the workspace" is all of them.
        var workspaceRepository = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && l.Role == WorkspaceRepositoryRole.Workspace)
            .Select(l => new { l.RepositoryId, Name = l.Repository!.RepositoryName, Role = "workspace" })
            .FirstOrDefaultAsync(cancellationToken);
        var contexts = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId)
            .Select(c => new { c.WorkspaceFeatureContextId, c.Kind, c.StateRevision })
            .ToListAsync(cancellationToken);
        var special = contexts.FirstOrDefault(c => c.Kind == WorkspaceFeatureContextKind.Workspace);
        var workerUnavailable = workerBridge.GetUnavailableReason();
        var listed = call.Arguments.BoolOrNull("includeContexts") == true
            ? await McpContextList.LoadAsync(db, workspaceId, repositoryCount, cancellationToken)
            : null;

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
            workspaceRepository,
            workspaceContextId = special?.WorkspaceFeatureContextId,
            contextId = pathContextId,
            contextKind = pathContextId is null ? null : pathContextId == special?.WorkspaceFeatureContextId ? "workspace" : "feature",
            workspaceStateRevision = special?.StateRevision,
            featureCount = contexts.Count(c => c.Kind == WorkspaceFeatureContextKind.Feature),
            worker = workerUnavailable is null ? "available" : "unavailable",
            workerReason = workerUnavailable,
            access = McpAccessInfo.Of(call.Caller),
            contexts = listed,
        });
    }
}

/// <summary>
/// The contexts of a workspace as <c>gm_workspace_get</c> lists them: its own checkouts first (kind workspace), then
/// each Feature by name. A Feature counts only the repositories that are not removed; <c>removeIncomplete</c> marks
/// one whose removal did not finish.
/// </summary>
internal static class McpContextList
{
    public sealed record Item(int ContextId, string Kind, string? Name, string? State, bool? RemoveIncomplete, string? LastError, int RepositoryCount, long StateRevision);

    public static async Task<IReadOnlyList<Item>> LoadAsync(AppDbContext db, int workspaceId, int linkCount, CancellationToken cancellationToken)
    {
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

        return contexts
            .OrderBy(c => c.Kind == WorkspaceFeatureContextKind.Workspace ? 0 : 1)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => new Item(
                c.WorkspaceFeatureContextId,
                c.Kind == WorkspaceFeatureContextKind.Workspace ? "workspace" : "feature",
                c.Name,
                c.State switch
                {
                    null => null,
                    WorkspaceFeatureLifecycleState.NeedsRepair => "needs_repair",
                    var state => state.Value.ToString().ToLowerInvariant(),
                },
                c.Removing ? true : null,
                c.LastError,
                c.Kind == WorkspaceFeatureContextKind.Workspace ? linkCount : c.Repositories,
                c.StateRevision))
            .ToList();
    }
}

/// <summary>
/// <c>gm_workspace_status</c>: the stored state of a context's repositories. By default only the repositories that
/// need attention; <c>sinceRevision</c> answers "unchanged" without a list when nothing was written since.
/// <c>repositoryIds</c> is the third selection: exactly the named repositories, clean or not, each with its full
/// stored detail, and the ids that are not in the context as <c>notFound</c>. The three selections never mix: a
/// targeted read takes no <c>select</c>, <c>sinceRevision</c>, <c>limit</c> or <c>cursor</c>, so "unchanged" for one
/// selection is never an answer about another.
/// </summary>
public sealed class WorkspaceStatusTool(
    McpWorkspaceAccess access, McpContextReads reads, IWorkspaceCapabilitiesResolver capabilitiesResolver, IWorkerBridge workerBridge) : IMcpTool
{
    private const int DefaultLimit = 25;
    private const int MaxLimit = 100;
    private const int MaxIds = 20;

    private static readonly string[] NotWithRepositoryIds = ["select", "sinceRevision", "limit", "cursor"];

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_status",
        "Workspace status",
        "Start here: what needs attention. A whole context in one call, instead of git status, branch and log per repository: workspace, context, profile and your permissions, then per repository branch, sync, ahead/behind, change counts, version, level and PR. Stored state; default only repositories needing attention; sinceRevision answers just 'unchanged'; repositoryIds gives named repositories in full detail.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Integer("sinceRevision", "stateRevision from an earlier answer; returns no rows when unchanged.", minimum: 0, maximum: long.MaxValue),
            McpProperty.Enum("select", "attention (default): only repositories needing attention; all: every repository.", ["attention", "all"]),
            McpProperty.IntegerArray("repositoryIds", "Exactly these repositories, clean or not, with full detail (dependencies, versions, pull request). Used alone: not with select, sinceRevision, limit or cursor.", MaxIds),
            McpToolArguments.Limit(DefaultLimit, MaxLimit),
            McpToolArguments.Cursor),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        if (call.Arguments.IntListOrNull("repositoryIds") is { } repositoryIds)
        {
            if (repositoryIds.Count == 0)
                return McpResult.Refused("EmptySelection", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository, or leave it out.");
            var mixed = NotWithRepositoryIds.Where(call.Arguments.Has).ToList();
            if (mixed.Count > 0)
            {
                return McpResult.Refused("SelectionConflict", McpNextAction.FixArguments,
                    $"repositoryIds names the repositories itself. Leave out {string.Join(", ", mixed)}, or leave out repositoryIds.");
            }

            return await TargetedAsync(context!, repositoryIds, cancellationToken);
        }

        var select = call.Arguments.StringOrNull("select") ?? "attention";
        var rows = await reads.LoadAsync(context!, null, cancellationToken);
        var attention = rows.Where(McpContextReads.NeedsAttention).ToList();
        var unknownCount = rows.Count(r => r.State is null || r.Changes is null);
        if (call.Arguments.LongOrNull("sinceRevision") is long since && since == context!.StateRevision)
        {
            // Nothing in the context was written since that revision. The answer names the selection it was asked
            // with and repeats the counts, so it is never read as a list of another selection or as "all clean".
            return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new
            {
                contextId = context.ContextId, stateRevision = context.StateRevision, unchanged = true, select,
                scopeCount = rows.Count, attentionCount = attention.Count, unknownCount,
            });
        }

        var limit = call.Arguments.IntOrNull("limit") ?? DefaultLimit;
        var scope = $"status:{context!.ContextId}:{select}:{context.StateRevision}";
        if (McpToolArguments.DecodeCursor(call.Arguments.StringOrNull("cursor"), scope) is not int offset)
            return McpToolArguments.StaleCursor();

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
            unknownCount,
            repositories = page,
            nextCursor = next,
        });
    }

    /// <summary>
    /// The named repositories, whatever their state: a clean one is listed like any other, one with no stored state
    /// stays "unknown", and an id that is not in the context is reported, never dropped.
    /// </summary>
    private async Task<CallToolResult> TargetedAsync(McpContextRef context, IReadOnlyList<int> repositoryIds, CancellationToken cancellationToken)
    {
        var rows = await reads.LoadAsync(context, repositoryIds.ToList(), cancellationToken);
        var found = rows.Select(r => r.RepositoryId).ToHashSet();
        var notFound = repositoryIds.Where(id => !found.Contains(id)).ToList();
        return McpResult.Query(
            rows.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches,
            McpCoverage.Complete,
            new
            {
                contextId = context.ContextId,
                stateRevision = context.StateRevision,
                select = "repositoryIds",
                unknownCount = rows.Count(r => r.State is null || r.Changes is null),
                repositories = rows.Select(r => McpContextReads.Project(r) with { Details = McpContextReads.Details(r) }),
                notFound = notFound.Count == 0 ? null : notFound,
            });
    }
}
