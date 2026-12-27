using GrayMoon.App.Data;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// What a push publishes: the repositories of a context that GrayMoon's stored state says have commits to push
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
/// The push mode of <c>gm_publish</c>: pushes a context, or the named repositories, as Push does: in dependency order and,
/// for a workspace that publishes packages, synchronized (each level's packages are awaited before the next level). The
/// repositories are read under the lock, after the Git events that have arrived are applied, so a commit made a moment ago
/// is pushed without a refresh. When the packages cannot be verified, nothing is pushed: the unsynchronized fallback needs
/// a person in GrayMoon.
/// </summary>
public sealed class McpPush(
    McpOperations operations,
    IServiceScopeFactory scopeFactory,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceCapabilitiesResolver capabilities,
    IWorkerSyncNotificationBarrier? syncNotifications = null)
{
    /// <summary>The push of commits that exist; the tool is one for a client that may commit, so it needs both.</summary>
    public static McpOperationStart StartOf(McpToolCall call, McpContextRef context) => McpMutationStarts.Start(
        call, McpPushPlans.Push, McpMutationStarts.ScopeOf(context, McpPushPlans.Push), context, McpCapabilities.Commit | McpCapabilities.RemotePush);

    public async Task<CallToolResult> RunAsync(McpToolCall call, McpContextRef context, IReadOnlyList<int>? selection, CancellationToken cancellationToken)
    {
        var synchronized = (await capabilities.GetAsync(context.Workspace.WorkspaceId, cancellationToken)).UsesDependencyAwarePush;
        return await operations.StartAsync(StartOf(call, context), async (op, ct) =>
        {
            if (syncNotifications is not null)
                await syncNotifications.WaitForPendingAsync(context.Workspace.WorkspaceId, ct);
            await using var scope = scopeFactory.CreateAsyncScope();
            var policy = scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryOperationPolicy>();
            var current = await McpPushPlans.BuildAsync(
                dbContextFactory, policy, context, selection, ct);
            // A selection never hides the rest: what else has commits to push is named.
            var others = selection is null
                ? string.Empty
                : (await McpPushPlans.BuildAsync(dbContextFactory, policy, context, null, ct)).Repositories
                    .Where(r => !selection.Contains(r.RepositoryId)).Select(r => r.Name).ToList() is { Count: > 0 } more
                    ? $" Not selected, with commits to push: {string.Join(", ", more.Take(10))}{(more.Count > 10 ? $" and {more.Count - 10} more" : "")}."
                    : string.Empty;
            // Named, never silent: what the policy leaves out, and a named repository with nothing to push.
            var leftOut = current.Skipped.Select(s => new OperationTargetResult($"repository {s.RepositoryId}", OperationOutcomeStatus.Skipped, s.Message))
                .Concat(NothingToPush(current, selection).Select(id => new OperationTargetResult($"repository {id}", OperationOutcomeStatus.Skipped, "Nothing to push.")))
                .ToList();
            if (current.Repositories.Count == 0)
                return new OperationOutcomeReport(OperationOutcomeStatus.NoOp, "Nothing to push." + others, leftOut);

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
            return new OperationOutcomeReport(status, (result.Error ?? $"Pushed {current.Repositories.Count - failed} of {current.Repositories.Count} repositories.") + others, targets);
        }, cancellationToken);
    }

    private static IReadOnlyList<int> NothingToPush(McpPushPlans.Plan plan, IReadOnlyList<int>? selection)
    {
        var accounted = plan.Repositories.Select(r => r.RepositoryId).Concat(plan.Skipped.Select(s => s.RepositoryId)).ToHashSet();
        return [.. (selection ?? []).Where(id => !accounted.Contains(id))];
    }
}
