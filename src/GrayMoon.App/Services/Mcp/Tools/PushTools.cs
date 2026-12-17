using System.Security.Cryptography;
using System.Text;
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
/// The push plan shared by <c>gm_push_plan</c> and <c>gm_push_execute</c>: the repositories of a context that GrayMoon's
/// stored state says have commits to push (outgoing commits, or a branch with no upstream), minus those the policy
/// leaves out (tag, read only), each with the commit it would push. The plan id is a hash of exactly that list, so an
/// execute after any of those commits moved is refused instead of pushing something nobody looked at.
/// </summary>
public static class McpPushPlans
{
    public static OperationDescriptor Push { get; } = new("workspace.push", OperationRisk.Remote, Structural: false, "Pushing...", McpMutationStarts.ContextPublishScopeReason);

    /// <summary>
    /// The optional selection of both push tools. The plan id is a hash of the planned repositories, so an execute
    /// that names another selection than the plan it quotes builds another id and pushes nothing.
    /// </summary>
    public static McpProperty RepositoryIds { get; } = McpProperty.IntegerArray(
        "repositoryIds", "Only these repositories. Omit for every repository with commits to push.", maxItems: 200);

    public static CallToolResult? RefuseEmptySelection(IReadOnlyList<int>? repositoryIds) =>
        repositoryIds is { Count: 0 }
            ? McpResult.Refused("EmptySelection", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository, or omit it for all. Nothing was pushed.")
            : null;

    public sealed record Entry(int RepositoryId, string Name, string? Branch, string? HeadCommit, int? Outgoing, bool? HasUpstream, int? Level);

    public sealed record Plan(string PlanId, IReadOnlyList<Entry> Repositories, IReadOnlyList<RepositorySkip> Skipped);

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
        return new Plan(PlanIdOf(context, entries), entries, eligibility.Skipped);
    }

    public static string PlanIdOf(McpContextRef context, IReadOnlyList<Entry> entries)
    {
        var text = new StringBuilder($"{context.Workspace.WorkspaceId}:{context.ContextId}");
        foreach (var e in entries.OrderBy(e => e.RepositoryId))
            text.Append('|').Append(e.RepositoryId).Append('=').Append(e.Branch).Append('@').Append(e.HeadCommit);
        return "push-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }
}

/// <summary><c>gm_push_plan</c>: what a push of a context would send, from stored state; changes nothing.</summary>
public sealed class PushPlanTool(McpWorkspaceAccess access, IDbContextFactory<AppDbContext> dbContextFactory, IWorkspaceRepositoryOperationPolicy policy) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_push_plan",
        "Push plan",
        "Publish commits that already exist: what a push of a context, or of repositoryIds only, would send in dependency order, what is left out, and a planId for gm_push_execute. Changes nothing; stored state.",
        McpSchema.Object(McpToolArguments.WorkspaceId, McpToolArguments.ContextId, McpPushPlans.RepositoryIds),
        McpCapabilities.RemotePush,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var selection = call.Arguments.IntListOrNull("repositoryIds");
        if (McpPushPlans.RefuseEmptySelection(selection) is { } empty)
            return empty;

        var plan = await McpPushPlans.BuildAsync(dbContextFactory, policy, context!, selection, cancellationToken);
        // A selection never hides the rest: what else has commits to push is named, and so is a selected repository
        // that has nothing to push, so the plan is never read as "this is everything" or "all of these go out".
        IReadOnlyList<McpPushPlans.Entry> notSelected = [];
        IReadOnlyList<int> nothingToPush = [];
        if (selection is not null)
        {
            var whole = await McpPushPlans.BuildAsync(dbContextFactory, policy, context!, null, cancellationToken);
            notSelected = whole.Repositories.Where(r => !selection.Contains(r.RepositoryId)).ToList();
            var accounted = plan.Repositories.Select(r => r.RepositoryId).Concat(plan.Skipped.Select(s => s.RepositoryId)).ToHashSet();
            nothingToPush = selection.Where(id => !accounted.Contains(id)).ToList();
        }

        return McpResult.Query(
            plan.Repositories.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches,
            McpCoverage.Complete,
            new
            {
                planId = plan.PlanId,
                contextId = context!.ContextId,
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

/// <summary>
/// <c>gm_push_execute</c>: pushes the repositories of a plan, as Push does: in dependency order and, for a workspace
/// that publishes packages, synchronized (each level's packages are awaited before the next level). The plan is
/// checked again under the lock: when any branch or head commit changed, nothing is pushed (<c>ChangedSinceReview</c>).
/// When the packages cannot be verified, nothing is pushed: the unsynchronized fallback needs a person in GrayMoon.
/// </summary>
public sealed class PushExecuteTool(
    McpWorkspaceAccess access,
    McpOperations operations,
    IServiceScopeFactory scopeFactory,
    IWorkerBridge worker,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceCapabilitiesResolver capabilities) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_push_execute",
        "Push",
        "Push exactly the repositories of a reviewed gm_push_plan, instead of git push each: in dependency order, waiting for each level's packages where the workspace publishes them. Pushes nothing when the plan changed or packages cannot be verified. Never force-pushes.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.String("planId", "planId from gm_push_plan.", required: true, maxLength: 40),
            McpProperty.IntegerArray("repositoryIds", "The same repositoryIds the plan was made with, if any.", maxItems: 200),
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
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var planId = call.Arguments.StringOrNull("planId")!;
        var selection = call.Arguments.IntListOrNull("repositoryIds");
        if (McpPushPlans.RefuseEmptySelection(selection) is { } empty)
            return empty;
        var synchronized = (await capabilities.GetAsync(context!.Workspace.WorkspaceId, cancellationToken)).UsesDependencyAwarePush;
        return await operations.StartAsync(McpMutationStarts.Start(call, McpPushPlans.Push, McpMutationStarts.ScopeOf(context, McpPushPlans.Push)), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var policy = scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryOperationPolicy>();
            var current = await McpPushPlans.BuildAsync(dbContextFactory, policy, context, selection, ct);
            if (!string.Equals(current.PlanId, planId, StringComparison.Ordinal))
                return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "ChangedSinceReview: the repositories to push changed since the plan, or repositoryIds is not the plan's. Nothing was pushed. Read gm_push_plan again.");
            if (current.Repositories.Count == 0)
                return OperationOutcomeReport.NoChange("Nothing to push.");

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
                .ToList();
            var failed = targets.Count(t => t.Status is OperationOutcomeStatus.Failed or OperationOutcomeStatus.Unknown);
            var status = result.Success && failed == 0 ? OperationOutcomeStatus.Succeeded
                : failed == current.Repositories.Count ? OperationOutcomeStatus.Failed
                : OperationOutcomeStatus.Partial;
            return new OperationOutcomeReport(status, result.Error ?? $"Pushed {current.Repositories.Count - failed} of {current.Repositories.Count} repositories.", targets);
        }, cancellationToken);
    }
}
