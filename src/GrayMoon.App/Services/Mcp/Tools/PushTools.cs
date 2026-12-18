using GrayMoon.App.Data;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// What <c>gm_push</c> pushes: the repositories of a context that GrayMoon's stored state says have commits to push
/// (outgoing commits, or a branch with no upstream), minus those the policy leaves out (tag, read only).
/// </summary>
public static class McpPushPlans
{
    public static OperationDescriptor Push { get; } = new("workspace.push", OperationRisk.Remote, Structural: false, "Pushing...", McpMutationStarts.ContextPublishScopeReason);

    public sealed record Entry(int RepositoryId, string Name, string? Branch, string? HeadCommit, int? Outgoing, bool? HasUpstream, int? Level);

    public sealed record Plan(IReadOnlyList<Entry> Repositories, IReadOnlyList<RepositorySkip> Skipped);

    public static async Task<Plan> BuildAsync(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IWorkspaceRepositoryOperationPolicy policy,
        McpContextRef context,
        IReadOnlyCollection<int>? onlyRepositoryIds,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == context.ContextId)
            .Where(s => s.OutgoingCommits > 0 || s.BranchHasUpstream == false)
            .Select(s => new Entry(
                s.WorkspaceRepository!.RepositoryId,
                s.WorkspaceRepository.Repository!.RepositoryName,
                s.BranchName,
                s.HeadCommit,
                s.OutgoingCommits,
                s.BranchHasUpstream,
                s.DependencyLevel))
            .ToListAsync(cancellationToken);
        if (onlyRepositoryIds is not null)
            rows = rows.Where(r => onlyRepositoryIds.Contains(r.RepositoryId)).ToList();

        var eligibility = await policy.PartitionAsync(
            context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), RepositoryOperation.Push,
            rows.Select(r => r.RepositoryId).ToList(), cancellationToken: cancellationToken);
        var eligible = eligibility.Eligible.ToHashSet();
        var entries = rows.Where(r => eligible.Contains(r.RepositoryId)).OrderBy(r => r.Level ?? int.MaxValue).ThenBy(r => r.RepositoryId).ToList();
        return new Plan(entries, eligibility.Skipped);
    }
}

/// <summary>
/// <c>gm_push</c>: pushes a context, or the named repositories, as Push does: in dependency order and, for a workspace
/// that publishes packages, synchronized (each level's packages are awaited before the next level). The repositories are
/// read under the lock, so it pushes what is there when it runs. When the packages cannot be verified, nothing is
/// pushed: the unsynchronized fallback needs a person in GrayMoon. <c>dryRun</c> lists them from stored state instead.
/// </summary>
public sealed class PushTool(
    McpWorkspaceAccess access,
    McpOperations operations,
    IServiceScopeFactory scopeFactory,
    IWorkerBridge worker,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceRepositoryOperationPolicy policy,
    IWorkspaceCapabilitiesResolver capabilities) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_push",
        "Push",
        "Publish commits that already exist: push a whole context (or only repositoryIds) in one operation, instead of git push each, in dependency order, waiting for each level's packages where the workspace publishes them. Pushes nothing when packages cannot be verified. Never force-pushes. dryRun lists what would be pushed.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for every repository with commits to push.", maxItems: 200),
            McpProperty.Boolean("dryRun", "Only list what would be pushed."),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.RemotePush,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var selection = call.Arguments.IntListOrNull("repositoryIds");
        if (selection is { Count: 0 })
            return McpResult.Refused("EmptySelection", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository, or omit it for all. Nothing was pushed.");
        if (call.Arguments.BoolOrNull("dryRun") == true)
            return await DryRunAsync(context!, selection, cancellationToken);
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var synchronized = (await capabilities.GetAsync(context!.Workspace.WorkspaceId, cancellationToken)).UsesDependencyAwarePush;
        return await operations.StartAsync(McpMutationStarts.Start(call, McpPushPlans.Push, McpMutationStarts.ScopeOf(context, McpPushPlans.Push)), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var current = await McpPushPlans.BuildAsync(
                dbContextFactory, scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryOperationPolicy>(), context, selection, ct);
            // Named, never silent: what the policy leaves out, and a named repository with nothing to push.
            var leftOut = current.Skipped.Select(s => new OperationTargetResult($"repository {s.RepositoryId}", OperationOutcomeStatus.Skipped, s.Message))
                .Concat(NothingToPush(current, selection).Select(id => new OperationTargetResult($"repository {id}", OperationOutcomeStatus.Skipped, "Nothing to push.")))
                .ToList();
            if (current.Repositories.Count == 0)
                return new OperationOutcomeReport(OperationOutcomeStatus.NoOp, "Nothing to push.", leftOut);

            var push = scope.ServiceProvider.GetRequiredService<IWorkspacePushOperations>();
            var contextId = new WorkspaceFeatureContextId(context.ContextId);
            var progress = op.ToOperationProgress();
            IReadOnlySet<string> packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (synchronized)
            {
                var full = await push.GetPlanAsync(context.Workspace.WorkspaceId, contextId, cancellationToken: ct, progress: progress);
                if (full.StopMessage is { } stop)
                    return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, stop + " Nothing was pushed. A push without the package wait needs a person in GrayMoon.");
                packages = full.RequiredPackageIds;
            }

            var ids = current.Repositories.Select(r => r.RepositoryId).ToHashSet();
            var result = await push.PushAsync(context.Workspace.WorkspaceId, contextId, ids, synchronized, packages, progress, cancellationToken: ct);
            var errors = result.RepoErrors ?? new Dictionary<int, string>();
            var targets = current.Repositories.Select(r => errors.TryGetValue(r.RepositoryId, out var error)
                    ? new OperationTargetResult(r.Name, OperationOutcomeStatus.Failed, error)
                    : new OperationTargetResult(r.Name, result.Success || errors.Count > 0 ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Unknown))
                .Concat(result.Skipped.Select(s => new OperationTargetResult($"repository {s.RepositoryId}", OperationOutcomeStatus.Skipped, s.Message)))
                .Concat(leftOut)
                .ToList();
            var failed = targets.Count(t => t.Status is OperationOutcomeStatus.Failed or OperationOutcomeStatus.Unknown);
            var status = result.Success && failed == 0 ? OperationOutcomeStatus.Succeeded
                : failed == current.Repositories.Count ? OperationOutcomeStatus.Failed
                : OperationOutcomeStatus.Partial;
            return new OperationOutcomeReport(status, result.Error ?? $"Pushed {current.Repositories.Count - failed} of {current.Repositories.Count} repositories.", targets);
        }, cancellationToken);
    }

    private static IReadOnlyList<int> NothingToPush(McpPushPlans.Plan plan, IReadOnlyList<int>? selection)
    {
        var accounted = plan.Repositories.Select(r => r.RepositoryId).Concat(plan.Skipped.Select(s => s.RepositoryId)).ToHashSet();
        return [.. (selection ?? []).Where(id => !accounted.Contains(id))];
    }

    private async Task<CallToolResult> DryRunAsync(McpContextRef context, IReadOnlyList<int>? selection, CancellationToken cancellationToken)
    {
        var plan = await McpPushPlans.BuildAsync(dbContextFactory, policy, context, selection, cancellationToken);
        // A selection never hides the rest: what else has commits to push is named, and so is a selected repository
        // that has nothing to push, so the list is never read as "this is everything" or "all of these go out".
        IReadOnlyList<McpPushPlans.Entry> notSelected = selection is null
            ? []
            : [.. (await McpPushPlans.BuildAsync(dbContextFactory, policy, context, null, cancellationToken)).Repositories.Where(r => !selection.Contains(r.RepositoryId))];
        var nothingToPush = NothingToPush(plan, selection);
        return McpResult.Query(
            plan.Repositories.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches,
            McpCoverage.Complete,
            new
            {
                dryRun = true,
                contextId = context.ContextId,
                repositories = plan.Repositories.Select(r => new
                {
                    repositoryId = r.RepositoryId, name = r.Name, branch = r.Branch,
                    head = r.HeadCommit is { Length: > 12 } h ? h[..12] : r.HeadCommit,
                    outgoing = r.Outgoing, newBranch = r.HasUpstream == false ? true : (bool?)null, level = r.Level,
                }),
                skipped = plan.Skipped.Count == 0 ? null : plan.Skipped.Select(s => new { repositoryId = s.RepositoryId, reason = s.Reason.ToString(), message = s.Message }),
                notSelected = notSelected.Count == 0 ? null : notSelected.Select(r => new { repositoryId = r.RepositoryId, name = r.Name }),
                nothingToPush = nothingToPush.Count == 0 ? null : nothingToPush,
                note = "From stored state. If commits were made outside GrayMoon or the remotes may have moved, run gm_workspace_refresh first.",
            });
    }
}
