using System.Collections.Concurrent;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Policy;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>The intents of the slice 2 Workspace and Feature tools, shared with the pages that start the same work.</summary>
public static class McpWorkspaceIntents
{
    /// <summary>Sync: clone what is missing, fetch, and refresh the stored state. Writes the dependency levels every context reads.</summary>
    public static OperationDescriptor Refresh { get; } = new("workspace.refresh", OperationRisk.Local, Structural: true, "Refreshing...");

    /// <summary>Pull with a merge, never push. Structural like the page's Pull: it refreshes rows every context reads.</summary>
    public static OperationDescriptor Pull { get; } = new("workspace.pull", OperationRisk.Local, Structural: true, "Pulling...");

    /// <summary>Create Feature: new worktrees and rows; the facade locks the whole Workspace and the MCP start joins it.</summary>
    public static OperationDescriptor FeatureCreate { get; } = new("feature.create", OperationRisk.Local, Structural: true, "Creating feature...");
}

internal static class McpMutationStarts
{
    /// <summary>
    /// Why push, update and push, pull request create and a Feature's merge run lock only their context (triage
    /// 2026-12-17, #3). They change the context's own checkouts and its own state rows (counts, upstream, projects,
    /// levels, pull requests, its recompute). What they write that every context shares are facts the lock-free hook
    /// sync and a context's Fetch write the same way: remote branch rows, package registry matches and the Workspace's
    /// last sync time.
    /// </summary>
    public const string ContextPublishScopeReason =
        "Pushes, updates and merges only the context's own checkouts and writes that context's state; the shared rows it touches (remote branch rows, package registry matches, last sync time) are written the same way by the lock-free hook sync and Fetch.";

    /// <summary>The one place a start is made (<c>McpStartConventionTests</c>).</summary>
    /// <param name="context">Null only for work that has no context yet; such a start can never commit or push beyond the base.</param>
    /// <param name="needed">What the caller must be allowed to do for this start.</param>
    /// <param name="ownApproval">The work waits for its own approval by a person, so it needs no work authorization.</param>
    public static McpOperationStart Start(
        McpToolCall call, OperationDescriptor descriptor, OperationScope scope, McpContextRef? context, McpCapabilities needed, bool ownApproval = false) => new(
        call.Caller,
        descriptor,
        scope,
        call.Arguments.StringOrNull("idempotencyKey"),
        McpOperations.Fingerprint(descriptor.Intent, call.Arguments.Raw),
        McpOperations.WaitOf(call.Arguments),
        context?.ContextId,
        needed,
        ownApproval);

    public static OperationScope ScopeOf(McpContextRef context, OperationDescriptor descriptor) =>
        descriptor.Structural
            ? OperationScope.Structural(context.Workspace.WorkspaceId)
            : OperationScope.Context(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId));

    public static CallToolResult? RefuseWithoutWorker(IWorkerBridge worker) =>
        worker.GetUnavailableReason() is { } reason
            ? McpResult.Refused("WorkerUnavailable", McpNextAction.StartWorker, reason)
            : null;
}

/// <summary>
/// <c>gm_workspace_refresh</c>: the existing Sync of a context. It clones a repository that is missing and fetches;
/// without <c>pull</c> it never merges. With <c>pull</c> it then pulls as the Pull button does and never pushes (owner
/// decision): every repository that is behind its remote branch after the fetch and that the policy lets pull, or only
/// the named ones; a read-only repository is pulled fast-forward only. One after another, each with its own result.
/// Locks the whole Workspace, as the page's Sync and Pull do.
/// </summary>
public sealed class WorkspaceRefreshTool(
    McpWorkspaceAccess access, McpContextReads reads, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_refresh",
        "Refresh workspace",
        "Fetch a context in one operation, instead of git fetch each: clones what is missing and re-reads branch, version, ahead/behind and dependency levels. pull: true then also merges what is behind, instead of git pull each; a conflict is aborted and reported. Never pushes. Not needed after a GrayMoon commit or push; for edited files use gm_workspace_status refresh.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for all of the context.", maxItems: 200),
            McpProperty.Boolean("pull", "Also pull the repositories that are behind."),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds");
        if (repositoryIds is { Count: 0 })
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it to refresh every repository.");

        var pull = call.Arguments.BoolOrNull("pull") == true;
        var descriptor = pull ? McpWorkspaceIntents.Pull : McpWorkspaceIntents.Refresh;
        return await operations.StartAsync(McpMutationStarts.Start(call, descriptor, McpMutationStarts.ScopeOf(context!, descriptor), context, McpCapabilities.LocalMutation), async (op, ct) =>
        {
            var (targets, refreshed) = await RefreshAsync(op, context!, repositoryIds, ct);
            var failed = targets.Count(t => t.Value.Status == OperationOutcomeStatus.Failed);
            var summary = $"Refreshed {refreshed} repositories; {failed} failed.";
            if (pull)
                summary += await PullAsync(op, context!, repositoryIds, targets, ct);

            var results = targets.OrderBy(t => t.Key).Select(t => t.Value).ToList();
            var problems = results.Count(t => t.Status is OperationOutcomeStatus.Failed or OperationOutcomeStatus.Cancelled);
            var status = problems == 0 ? OperationOutcomeStatus.Succeeded
                : problems < results.Count ? OperationOutcomeStatus.Partial
                : results.All(t => t.Status == OperationOutcomeStatus.Cancelled) ? OperationOutcomeStatus.Cancelled
                : OperationOutcomeStatus.Failed;
            return new OperationOutcomeReport(status, summary, results);
        }, cancellationToken);
    }

    private async Task<(Dictionary<int, OperationTargetResult> Targets, int Refreshed)> RefreshAsync(
        IOperationContext op, McpContextRef context, IReadOnlyList<int>? repositoryIds, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var sync = scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>();
        var statuses = new ConcurrentDictionary<int, RepoSyncStatus>();
        var versions = await sync.SyncAsync(
            context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), repositoryIds,
            skipDependencyLevelPersistence: false, cancellationToken, op.ToOperationProgress(), (_, _) => { }, (id, status) => statuses[id] = status);
        return (statuses.ToDictionary(s => s.Key, s => new OperationTargetResult(
            $"repository {s.Key}",
            s.Value == RepoSyncStatus.Error ? OperationOutcomeStatus.Failed : OperationOutcomeStatus.Succeeded,
            s.Value.ToString())), versions.Count);
    }

    /// <summary>
    /// Pulls after the fetch, from the state it stored, and puts each result in <paramref name="targets"/>. A repository
    /// whose fetch failed is not pulled: how far it is behind is not known, and its failure is already reported.
    /// </summary>
    private async Task<string> PullAsync(
        IOperationContext op, McpContextRef context, IReadOnlyList<int>? repositoryIds, Dictionary<int, OperationTargetResult> targets, CancellationToken cancellationToken)
    {
        var behind = (await reads.LoadAsync(context, repositoryIds?.ToList(), cancellationToken))
            .Where(r => r.State?.IncomingCommits > 0 && targets.GetValueOrDefault(r.RepositoryId)?.Status != OperationOutcomeStatus.Failed)
            .ToList();
        var isFeature = !context.IsWorkspace;
        var pulled = 0;
        for (var i = 0; i < behind.Count; i++)
        {
            var row = behind[i];
            var decision = RepositoryOperationPolicy.Evaluate(RepositoryOperation.Pull, RepositoryOperationScope.Bulk, row.ToPolicySubject(isFeature));
            if (!decision.IsAllowed)
            {
                targets[row.RepositoryId] = new OperationTargetResult(row.Name, OperationOutcomeStatus.Skipped, $"Not pulled: {decision.Message}");
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                targets[row.RepositoryId] = new OperationTargetResult(row.Name, OperationOutcomeStatus.Cancelled, "Not pulled: the operation was cancelled.");
                continue;
            }

            op.ReportProgress($"Pulling {row.Name} ({i + 1} of {behind.Count})...");
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>()
                .PullWithoutPushAsync(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), row.RepositoryId, null, cancellationToken);
            pulled += result.Success ? 1 : 0;
            targets[row.RepositoryId] = result.Success
                ? new OperationTargetResult(row.Name, OperationOutcomeStatus.Succeeded, $"Pulled {row.State!.IncomingCommits} commits.")
                : new OperationTargetResult(row.Name, OperationOutcomeStatus.Failed, result.RepoErrors?.Values.FirstOrDefault() ?? result.Error ?? "The pull failed.");
        }

        return behind.Count == 0 ? " Nothing was behind." : $" Pulled {pulled} of {behind.Count} that were behind; nothing was pushed.";
    }
}

/// <summary>
/// <c>gm_feature_create</c>: a new Feature from the Workspace's current branches, as New Feature does. The facade
/// takes the structural lock itself; inside the admitted MCP operation it joins it (coordinator contract 8.5).
/// </summary>
public sealed class FeatureCreateTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_feature_create",
        "Create feature",
        "Create a Feature: a worktree of every repository on a new branch named after it, in its own folder with its own contextId (in the receipt). Use for isolated work instead of git worktree add each; a branch in the current checkouts is gm_workspace_prepare. Indexes CodeGraph as New Feature does. A parent branch missing on GitHub is published by name, without commits.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.String("name", "Feature name; also the branch name.", required: true, maxLength: 100),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var workspaceId = call.Arguments.Int("workspaceId");
        if (await access.GetAsync(workspaceId, cancellationToken) is null)
            return McpResult.WorkspaceNotFound(workspaceId);
        var name = call.Arguments.StringOrNull("name")!.Trim();
        if (name.Length == 0)
            return McpResult.Refused("NameRequired", McpNextAction.FixArguments, "The feature name is empty.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        return await operations.StartAsync(McpMutationStarts.Start(call, McpWorkspaceIntents.FeatureCreate, OperationScope.Structural(workspaceId), context: null, McpCapabilities.LocalMutation), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var features = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
            var progress = op.ToOperationProgress();
            // No CodeGraph argument: the default rule decides, as New Feature with its defaults does. The build is not
            // followed in the overlay terminal, so the operation ends when the Feature is ready. The new Feature does not
            // become the Workspace's selected context: only a Feature the person creates in the UI does.
            var result = await features.CreateFeatureAsync(
                workspaceId, name, WorkspaceFeatureBaseKindApplication.CurrentWorkspace, progress, ct,
                createCodeGraphIndex: null, watchCodeGraphBuild: false, selectAsWorkspaceContext: false,
                // The permission to create a Feature covers the name of its parent branch; the receipt says what was published.
                parentPublicationConsent: ParentPublicationConsent.All);
            return ToReport(result);
        }, cancellationToken);
    }

    internal static OperationOutcomeReport ToReport(CreateFeatureResult result)
    {
        var context = result.ContextId is { } id ? $" Context {id.Value}." : string.Empty;
        if (result.Success)
        {
            var published = result.PublishedParentBranches.Count == 0
                ? string.Empty
                : $" Published parent branch {ParentBranchPublication.Describe(result.PublishedParentBranches)}.";
            var foundThere = result.ParentBranchesFoundOnRemote.Count == 0
                ? string.Empty
                : $" On GitHub now (published or already there): {ParentBranchPublication.Describe(result.ParentBranchesFoundOnRemote)}.";
            return OperationOutcomeReport.Succeeded("Feature created." + context + published + foundThere);
        }

        return result.Condition switch
        {
            CreateFeatureResult.CancelledCondition => new OperationOutcomeReport(OperationOutcomeStatus.Cancelled, result.Error ?? "Cancelled before anything was saved."),
            CreateFeatureResult.ParentHasUnpushedCommitsCondition or CreateFeatureResult.ParentPublicationRequiredCondition =>
                new OperationOutcomeReport(OperationOutcomeStatus.Blocked, result.Error ?? result.Condition),
            "NeedsRepair" => new OperationOutcomeReport(OperationOutcomeStatus.Partial, (result.Error ?? "Some worktrees were not created; a person repairs the Feature in GrayMoon.") + context),
            "BranchExists" => new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
                "The branch already exists in: " + string.Join(", ", (result.BranchCollisions ?? []).Take(20).Select(c => c.RepositoryName)) + ". Ask the user."),
            _ => OperationOutcomeReport.Failed(result.Error ?? result.Condition ?? "Feature creation failed."),
        };
    }
}
