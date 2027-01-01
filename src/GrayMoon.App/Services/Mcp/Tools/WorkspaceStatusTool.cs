using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The contexts of a workspace as the contexts view of <c>gm_workspace_status</c> lists them: its own checkouts first (kind workspace), then
/// each Feature by name. A Feature counts its members, the repositories a bulk operation works on; <c>removeIncomplete</c> marks
/// one whose removal did not finish.
/// </summary>
internal static class McpContextList
{
    public sealed record Item(int ContextId, string Kind, string? Name, string? State, bool? RemoveIncomplete, string? LastError, int RepositoryCount, long StateRevision);

    public static async Task<IReadOnlyList<Item>> LoadAsync(
        AppDbContext db, int workspaceId, int linkCount, IWorkspaceOperationLock operationLock, CancellationToken cancellationToken)
    {
        // Asked before and after the read: a creation that starts or ends in between is one that runs, not one that failed.
        var isStructurallyBusy = operationLock.IsWorkspaceStructurallyBusy(workspaceId);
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
                Repositories = c.FeatureRepositories.Count(r => r.State == WorkspaceFeatureRepositoryState.Ready),
                Removing = c.FeatureRepositories.Any(r => r.RemovalOutcomeJson != null || r.State == WorkspaceFeatureRepositoryState.Removing || r.State == WorkspaceFeatureRepositoryState.Removed),
            })
            .ToListAsync(cancellationToken);
        isStructurallyBusy |= operationLock.IsWorkspaceStructurallyBusy(workspaceId);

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
                    // One stored state: a creation of chosen repositories that runs, or what a failed one left.
                    WorkspaceFeatureLifecycleState.CreatingScoped => isStructurallyBusy ? "creating" : "creation_failed",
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
/// <c>gm_workspace_status</c>: the one read of a Workspace. The scope is a Workspace and context by id, or the folder the
/// agent works in (<c>path</c>); without any argument it lists the Workspaces open to agents. <c>view</c> chooses what is
/// read:
/// <list type="bullet">
/// <item>status (default): the repositories that need attention, or all; <c>sinceRevision</c> answers "unchanged" without
/// a list when nothing was written since. <c>repositoryIds</c> is the third selection: exactly the named repositories,
/// clean or not, each with its full stored detail; <c>notInFeature</c> has those that are no member of the Feature, each with
/// its state and next action, and <c>notFound</c> the ids the Workspace does not have.</item>
/// <item>files: the changed files (<see cref="McpFilesView"/>).</item>
/// <item>evidence: what a commit would contain, to write its message from (<see cref="McpEvidenceView"/>).</item>
/// <item>dependencies: the levels and the impact of named repositories (<see cref="McpDependenciesView"/>).</item>
/// <item>contexts: the main checkouts and the Features (<see cref="McpContextList"/>).</item>
/// </list>
/// An argument that does not belong to the view is refused, so an answer is never read as more than it is.
/// </summary>
public sealed class WorkspaceStatusTool(
    McpWorkspaceAccess access,
    McpPathContexts pathContexts,
    McpContextReads reads,
    McpLocalScan scan,
    McpWorkspaceListView workspaces,
    McpFilesView files,
    McpEvidenceView evidence,
    McpDependenciesView dependencies,
    IWorkspaceCapabilitiesResolver capabilitiesResolver,
    IWorkerBridge workerBridge,
    IDbContextFactory<AppDbContext> dbContextFactory,
    McpEffectiveAccess effective,
    IWorkspaceOperationLock operationLock) : IMcpTool
{
    private const int DefaultLimit = 25;
    private const int MaxLimit = 500;
    private const int MaxIds = 200;
    private const string RefreshFailed = "Local Git could not be read now; this is the stored state.";

    private static readonly string[] NotWithRepositoryIds = ["select", "sinceRevision", "limit", "cursor"];

    /// <summary>The optional arguments each view takes; the scope arguments go with every one.</summary>
    private static readonly Dictionary<string, string[]> ViewArguments = new(StringComparer.Ordinal)
    {
        ["status"] = ["select", "sinceRevision", "repositoryIds", "refresh", "limit", "cursor"],
        ["files"] = ["repositoryIds", "refresh", "limit", "cursor"],
        // It always reads local Git, so refresh asks for what it does anyway.
        ["evidence"] = ["repositoryIds", "refresh"],
        ["dependencies"] = ["repositoryIds"],
        ["contexts"] = [],
    };

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_status",
        "Workspace status",
        "Start here, with path = your working directory. A whole context in one call, instead of git status, branch and log per repository: ids, your permissions, then each repository needing attention with branch, ahead/behind, change counts, version, level and PR. Stored state; refresh: true reads local Git first. Other views: files, evidence, dependencies, contexts. No arguments: lists workspaces.",
        McpSchema.Object(
            McpProperty.Integer("workspaceId", "Workspace id. Or path."),
            McpProperty.Integer("contextId", "Context id. Omit for the main checkouts."),
            McpProperty.String("path", "Your working directory: finds its workspace and context.", maxLength: 1000),
            McpProperty.Enum("view", "status (default); files: changed files; evidence: line counts per file, for commit messages; dependencies: levels, and with repositoryIds what each affects; contexts: main checkouts and Features.", ["status", "files", "evidence", "dependencies", "contexts"]),
            McpProperty.IntegerArray("repositoryIds", "Only these, clean or not, in full detail.", MaxIds),
            McpProperty.Boolean("refresh", "Read local Git now (no fetch), e.g. after editing."),
            McpProperty.Enum("select", "status: attention (default) or all.", ["attention", "all"]),
            McpProperty.Integer("sinceRevision", "status: an earlier stateRevision; no rows when unchanged.", minimum: 0, maximum: long.MaxValue),
            McpProperty.Integer("limit", "Most rows.", minimum: 1, maximum: MaxLimit),
            McpToolArguments.Cursor),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var arguments = call.Arguments;
        var view = arguments.StringOrNull("view") ?? "status";
        var foreign = ViewArguments["status"].Where(a => arguments.Has(a) && !ViewArguments[view].Contains(a)).ToList();
        if (foreign.Count > 0)
            return McpResult.Refused("NotForThisView", McpNextAction.FixArguments, $"{string.Join(", ", foreign)} does not go with view {view}. Leave it out or choose another view.");

        if (!arguments.Has("workspaceId") && !arguments.Has("path"))
        {
            return arguments.Raw.Keys.Any(arguments.Has)
                ? McpResult.Refused("ScopeRequired", McpNextAction.FixArguments, "Pass workspaceId, or path (your working directory). Without any argument the workspaces are listed.")
                : await workspaces.ReadAsync(call.Caller, cancellationToken);
        }

        var (context, refusal) = await ResolveAsync(arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var repositoryIds = arguments.IntListOrNull("repositoryIds")?.ToList();
        if (repositoryIds is { Count: 0 })
            return McpResult.Refused("EmptySelection", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository, or leave it out.");
        if (arguments.BoolOrNull("refresh") == true && (arguments.Has("cursor") || arguments.Has("sinceRevision")))
        {
            return McpResult.Refused("RefreshWithCursor", McpNextAction.FixArguments,
                "refresh starts a new read, which no earlier cursor or revision belongs to. Leave out refresh to continue, or leave out cursor and sinceRevision.");
        }

        return view switch
        {
            "files" => await files.ReadAsync(call, context!, repositoryIds, cancellationToken),
            "evidence" => await evidence.ReadAsync(context!, repositoryIds, cancellationToken),
            "dependencies" => await dependencies.ReadAsync(context!, repositoryIds, cancellationToken),
            "contexts" => await ContextsAsync(call.Caller, context!, cancellationToken),
            _ => await StatusAsync(call, context!, repositoryIds, cancellationToken),
        };
    }

    /// <summary>The context the call names by id or by folder, or the refusal to return. A folder never falls back to another Workspace.</summary>
    private async Task<(McpContextRef? Context, CallToolResult? Refusal)> ResolveAsync(McpArguments arguments, CancellationToken cancellationToken)
    {
        if (arguments.StringOrNull("path") is not { } path)
            return await McpToolArguments.ResolveContextAsync(access, arguments, cancellationToken);
        if (arguments.Has("workspaceId") || arguments.Has("contextId"))
            return (null, McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "path (your working directory) names the workspace and context itself. Pass path alone, or workspaceId and contextId."));

        var match = await pathContexts.FindAsync(path, cancellationToken);
        var refusal = match.Kind switch
        {
            McpPathMatchKind.Closed => McpResult.Refused("WorkspaceNotOpenToAgents", McpNextAction.AskUser,
                "This folder belongs to a GrayMoon Workspace that is not turned on for AI agents. Do not use another Workspace: ask the user to turn on Let AI agents use GrayMoon in this Workspace (Edit Workspace, AI agents tab)."),
            McpPathMatchKind.SwitchUnread => McpResult.Refused("WorkspaceSwitchNotRead", McpNextAction.AskUser,
                "This folder belongs to a GrayMoon Workspace whose graymoon.json could not be read (is the GrayMoon Worker running?), so it is not known whether AI agents may use it. Do not use another Workspace: ask the user."),
            McpPathMatchKind.None => McpResult.Refused("NotInWorkspace", McpNextAction.AskUser,
                "This folder is in no GrayMoon Workspace or Feature. Ask the user which Workspace they mean; do not pick one."),
            McpPathMatchKind.Unknown => McpResult.Refused("PathNotResolved", McpNextAction.AskUser,
                "GrayMoon could not check every Workspace folder (a Feature folder could not be resolved), so this folder's Workspace is not known. Ask the user which Workspace they mean."),
            _ => null,
        };
        if (refusal is not null)
            return (null, refusal);
        var context = await access.GetContextAsync(match.WorkspaceId!.Value, match.ContextId, cancellationToken);
        return context is null ? (null, McpResult.WorkspaceNotFound(match.WorkspaceId.Value)) : (context, null);
    }

    /// <summary>The Workspace's profile, its Workspace repository and every context with its id and state.</summary>
    private async Task<CallToolResult> ContextsAsync(McpCaller caller, McpContextRef context, CancellationToken cancellationToken)
    {
        var workspaceId = context.Workspace.WorkspaceId;
        var capabilities = await capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var repositoryCount = await db.WorkspaceRepositories.CountAsync(l => l.WorkspaceId == workspaceId, cancellationToken);
        // One of the repositories, easily mixed up with the Workspace itself: "wrap the workspace" is all of them.
        var workspaceRepository = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && l.Role == WorkspaceRepositoryRole.Workspace)
            .Select(l => new { l.RepositoryId, Name = l.Repository!.RepositoryName, Role = "workspace" })
            .FirstOrDefaultAsync(cancellationToken);
        var contexts = await McpContextList.LoadAsync(db, workspaceId, repositoryCount, operationLock, cancellationToken);
        var workerUnavailable = workerBridge.GetUnavailableReason();
        return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new
        {
            mcpContract = McpToolContract.Version,
            workspaceId,
            name = context.Workspace.Name,
            contextId = context.ContextId,
            profile = new
            {
                type = capabilities.Type.ToString(),
                versioning = capabilities.VersioningMode.ToString(),
                ci = capabilities.CiProvider.ToString(),
            },
            uses = McpAccessInfo.Uses(capabilities),
            repositoryCount,
            workspaceRepository,
            worker = workerUnavailable is null ? "available" : "unavailable",
            workerReason = workerUnavailable,
            access = McpAccessInfo.Of(caller).With(await effective.DescribeAsync(caller, context, cancellationToken)),
            contexts,
        });
    }

    private async Task<CallToolResult> StatusAsync(McpToolCall call, McpContextRef context, List<int>? repositoryIds, CancellationToken cancellationToken)
    {
        if (repositoryIds is not null)
        {
            var mixed = NotWithRepositoryIds.Where(call.Arguments.Has).ToList();
            if (mixed.Count > 0)
            {
                return McpResult.Refused("SelectionConflict", McpNextAction.FixArguments,
                    $"repositoryIds names the repositories itself. Leave out {string.Join(", ", mixed)}, or leave out repositoryIds.");
            }
        }

        string? refreshNote = null;
        if (call.Arguments.BoolOrNull("refresh") == true)
        {
            refreshNote = await scan.ScanAsync(context, repositoryIds, cancellationToken) ? null : RefreshFailed;
            // The scan moved the context's revision.
            context = await access.GetContextAsync(context.Workspace.WorkspaceId, context.ContextId, cancellationToken) ?? context;
        }

        if (repositoryIds is not null)
            return await TargetedAsync(context, repositoryIds, refreshNote, cancellationToken);

        var select = call.Arguments.StringOrNull("select") ?? "attention";
        var rows = await reads.LoadAsync(context, null, cancellationToken);
        var attention = rows.Where(McpContextReads.NeedsAttention).ToList();
        var unknownCount = rows.Count(r => r.State is null || McpContextReads.IsNeverScanned(r));
        if (call.Arguments.LongOrNull("sinceRevision") is long since && since == context.StateRevision)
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
        var scope = $"status:{context.ContextId}:{select}:{context.StateRevision}";
        if (McpToolArguments.DecodeCursor(call.Arguments.StringOrNull("cursor"), scope) is not int offset)
            return McpToolArguments.StaleCursor();

        var selected = select == "all" ? rows : attention;
        var page = selected.Skip(offset).Take(limit).Select(McpContextReads.Project).ToList();
        var next = offset + page.Count < selected.Count ? McpToolArguments.EncodeCursor(scope, offset + page.Count) : null;

        var state = rows.Count == 0 ? McpQueryState.EmptyScope : selected.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches;
        // The first page also says where the agent is and what it may do, so finding the context costs no extra call.
        var about = offset == 0 ? await AboutAsync(call.Caller, context, rows, cancellationToken) : null;
        var gaps = McpFeatureGaps.Of(offset == 0 ? await reads.LoadNonMembersAsync(context, null, cancellationToken) : []);
        return McpResult.Query(state, McpCoverage.Complete, new
        {
            mcpContract = about is null ? (int?)null : McpToolContract.Version,
            workspace = about?.Workspace,
            workspaceId = about is null ? (int?)null : context.Workspace.WorkspaceId,
            context = about?.Context,
            workspaceRepository = about?.WorkspaceRepository,
            featureCount = about?.FeatureCount,
            uses = about?.Uses,
            worker = about?.Worker,
            access = about?.Access,
            // Beside access, which is the list of what is granted here: only for an opted-in client.
            elevatable = about?.Elevation?.Elevatable,
            authorization = about?.Elevation?.Authorization,
            contextId = context.ContextId,
            stateRevision = context.StateRevision,
            scopeCount = rows.Count,
            attentionCount = attention.Count,
            unknownCount,
            refresh = refreshNote,
            repositories = page,
            absentCount = gaps.AbsentCount,
            absentRepositories = gaps.AbsentRepositories,
            absentMoreIds = gaps.AbsentMoreIds,
            moreNote = McpCutList.NoteFor(gaps.AbsentMoreIds),
            addAbsentWith = gaps.AddAbsentWith,
            unfinishedRepositories = gaps.UnfinishedRepositories,
            nextCursor = next,
        });
    }

    private sealed record About(
        string Workspace, string Context, string? WorkspaceRepository, int? FeatureCount, IReadOnlyList<string> Uses, string? Worker, IReadOnlyList<string> Access,
        McpElevation? Elevation);

    private async Task<About> AboutAsync(McpCaller caller, McpContextRef context, IReadOnlyList<McpRepositoryRow> rows, CancellationToken cancellationToken)
    {
        var profile = await capabilitiesResolver.GetAsync(context.Workspace.WorkspaceId, cancellationToken);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var features = await db.WorkspaceFeatureContexts.CountAsync(
            c => c.WorkspaceId == context.Workspace.WorkspaceId && c.Kind == WorkspaceFeatureContextKind.Feature, cancellationToken);
        return new About(
            context.Workspace.Name,
            context.IsWorkspace ? "workspace" : "feature " + context.FeatureName,
            rows.FirstOrDefault(r => r.IsWorkspaceRepository)?.Name,
            features == 0 ? null : features,
            McpAccessInfo.Uses(profile),
            workerBridge.GetUnavailableReason() is null ? null : "unavailable",
            McpAccessInfo.Of(caller).Granted,
            await effective.DescribeAsync(caller, context, cancellationToken));
    }

    /// <summary>
    /// The named repositories, whatever their state: a clean one is listed like any other, one with no stored state
    /// stays "unknown", and one that is not in the context is reported, never dropped: with its state and next action when the
    /// Workspace has it.
    /// </summary>
    private async Task<CallToolResult> TargetedAsync(McpContextRef context, IReadOnlyList<int> repositoryIds, string? refreshNote, CancellationToken cancellationToken)
    {
        var rows = await reads.LoadAsync(context, repositoryIds.ToList(), cancellationToken);
        var found = rows.Select(r => r.RepositoryId).ToHashSet();
        var missing = repositoryIds.Where(id => !found.Contains(id)).Distinct().ToList();
        var nonMembers = missing.Count == 0 ? [] : await reads.LoadNonMembersAsync(context, missing, cancellationToken);
        var notFound = missing.Except(nonMembers.Select(n => n.Id)).ToList();
        return McpResult.Query(
            rows.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches,
            McpCoverage.Complete,
            new
            {
                contextId = context.ContextId,
                stateRevision = context.StateRevision,
                select = "repositoryIds",
                unknownCount = rows.Count(r => r.State is null || McpContextReads.IsNeverScanned(r)),
                refresh = refreshNote,
                repositories = rows.Select(r => McpContextReads.Project(r) with { Details = McpContextReads.Details(r) }),
                notInFeature = nonMembers.Count == 0 ? null : nonMembers,
                notFound = notFound.Count == 0 ? null : notFound,
            });
    }
}
