using System.Collections.Concurrent;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Workspaces;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>The intents of the slice 2 Workspace and Feature tools, shared with the pages that start the same work.</summary>
public static class McpWorkspaceIntents
{
    /// <summary>Sync: clone what is missing, fetch, and refresh the stored state. Writes the dependency levels every context reads.</summary>
    public static OperationDescriptor Refresh { get; } = new("workspace.refresh", OperationRisk.Local, Structural: true, "Refreshing...");

    /// <summary>Pull with a merge, never push. Structural like the page's Pull: it refreshes rows every context reads.</summary>
    public static OperationDescriptor Pull { get; } = new("workspace.pull", OperationRisk.Local, Structural: true, "Pulling...");

    /// <summary>dotnet restore of the context's repositories. Writes only that context's checkouts.</summary>
    public static OperationDescriptor Restore { get; } = new("workspace.restore", OperationRisk.Local, Structural: false, "Restoring packages...",
        "Runs dotnet restore in the checkouts of the context and writes nothing other contexts read.");

    /// <summary>Create Feature: new worktrees and rows; the facade locks the whole Workspace and the MCP start joins it.</summary>
    public static OperationDescriptor FeatureCreate { get; } = new("feature.create", OperationRisk.Local, Structural: true, "Creating feature...");

    /// <summary>Repair Feature: recreates missing worktrees; structural like Create.</summary>
    public static OperationDescriptor FeatureRepair { get; } = new("feature.repair", OperationRisk.Local, Structural: true, "Repairing feature...");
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

    public static McpOperationStart Start(McpToolCall call, OperationDescriptor descriptor, OperationScope scope) => new(
        call.Caller,
        descriptor,
        scope,
        call.Arguments.StringOrNull("idempotencyKey"),
        McpOperations.Fingerprint(descriptor.Intent, call.Arguments.Raw),
        McpOperations.WaitOf(call.Arguments));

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
/// it never pulls, merges or pushes. Locks the whole Workspace, as the page's Sync does.
/// </summary>
public sealed class WorkspaceRefreshTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_refresh",
        "Refresh workspace",
        "Fetch all or some repositories of a context in one operation, instead of git fetch each: clones what is missing and re-reads branch, version, ahead/behind and dependency levels. Never pulls or pushes. For local file changes use gm_changes_summary refresh.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for all of the context.", maxItems: 200),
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

        var descriptor = McpWorkspaceIntents.Refresh;
        return await operations.StartAsync(McpMutationStarts.Start(call, descriptor, McpMutationStarts.ScopeOf(context!, descriptor)), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var sync = scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>();
            var statuses = new ConcurrentDictionary<int, RepoSyncStatus>();
            var progress = op.ToOperationProgress();
            var versions = await sync.SyncAsync(
                context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), repositoryIds,
                skipDependencyLevelPersistence: false, ct, progress, (_, _) => { }, (id, status) => statuses[id] = status);
            var targets = statuses.OrderBy(s => s.Key).Select(s => new OperationTargetResult(
                $"repository {s.Key}",
                s.Value == RepoSyncStatus.Error ? OperationOutcomeStatus.Failed : OperationOutcomeStatus.Succeeded,
                s.Value.ToString())).ToList();
            var failed = targets.Count(t => t.Status == OperationOutcomeStatus.Failed);
            var status = failed == 0 ? OperationOutcomeStatus.Succeeded : failed == targets.Count ? OperationOutcomeStatus.Failed : OperationOutcomeStatus.Partial;
            return new OperationOutcomeReport(status, $"Refreshed {versions.Count} repositories; {failed} failed.", targets);
        }, cancellationToken);
    }
}

/// <summary>
/// <c>gm_workspace_pull</c>: pulls named repositories with a merge as the Pull button does and never pushes (owner
/// decision); a read-only repository is pulled fast-forward only, as on the page. One repository after another; each
/// has its own result.
/// </summary>
public sealed class WorkspacePullTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
{
    public const int MaxRepositories = 50;

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_pull",
        "Pull repositories",
        "Pull many repositories of a context in one operation, instead of git pull each: fetch and merge; read only repositories fast-forward only. A conflict is aborted and reported. Never pushes.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Repositories to pull.", maxItems: MaxRepositories, required: true),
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
        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds")!;
        if (repositoryIds.Count == 0)
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "Name at least one repository.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var descriptor = McpWorkspaceIntents.Pull;
        return await operations.StartAsync(McpMutationStarts.Start(call, descriptor, McpMutationStarts.ScopeOf(context!, descriptor)), async (op, ct) =>
        {
            var targets = new List<OperationTargetResult>();
            foreach (var repositoryId in repositoryIds)
            {
                if (ct.IsCancellationRequested)
                {
                    targets.Add(new OperationTargetResult($"repository {repositoryId}", OperationOutcomeStatus.Cancelled, "Not started: the operation was cancelled."));
                    continue;
                }

                op.ReportProgress($"Pulling repository {repositoryId} ({targets.Count + 1} of {repositoryIds.Count})...");
                await using var scope = scopeFactory.CreateAsyncScope();
                var sync = scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>();
                var result = await sync.PullWithoutPushAsync(context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), repositoryId, null, ct);
                var error = result.RepoErrors?.Values.FirstOrDefault() ?? result.Error;
                targets.Add(new OperationTargetResult($"repository {repositoryId}",
                    result.Success ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Failed, result.Success ? null : error));
            }

            var succeeded = targets.Count(t => t.Status == OperationOutcomeStatus.Succeeded);
            var status = succeeded == targets.Count ? OperationOutcomeStatus.Succeeded
                : targets.All(t => t.Status == OperationOutcomeStatus.Cancelled) ? OperationOutcomeStatus.Cancelled
                : succeeded == 0 && targets.All(t => t.Status == OperationOutcomeStatus.Failed) ? OperationOutcomeStatus.Failed
                : OperationOutcomeStatus.Partial;
            return new OperationOutcomeReport(status, $"Pulled {succeeded} of {targets.Count} repositories; nothing was pushed.", targets);
        }, cancellationToken);
    }
}

/// <summary><c>gm_workspace_restore</c>: dotnet restore of a context's repositories (.NET Dependency workspaces only).</summary>
public sealed class WorkspaceRestoreTool(
    McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker, IWorkspaceCapabilitiesResolver capabilities) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_restore",
        "Restore packages",
        "Run dotnet restore in every repository of a context; fetches and changes no branch. .NET Dependency workspaces only.",
        McpSchema.Object(McpToolArguments.WorkspaceId, McpToolArguments.ContextId, McpOperationArguments.IdempotencyKey, McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (!(await capabilities.GetAsync(context!.Workspace.WorkspaceId, cancellationToken)).UsesPackageRestore)
            return McpResult.Refused("NotSupportedByProfile", McpNextAction.None, "This workspace's profile does not restore packages.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var descriptor = McpWorkspaceIntents.Restore;
        return await operations.StartAsync(McpMutationStarts.Start(call, descriptor, McpMutationStarts.ScopeOf(context, descriptor)), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var update = scope.ServiceProvider.GetRequiredService<IWorkspaceUpdateOperations>();
            var progress = op.ToOperationProgress();
            var count = await update.RestorePackagesAsync(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), progress, ct);
            return OperationOutcomeReport.Succeeded($"Restored {count} repositories.");
        }, cancellationToken);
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
        "Create a Feature: a worktree of every repository on a new branch named after it, in its own folder with its own contextId (in the receipt). Use for isolated work instead of git worktree add each; a branch in the current checkouts is gm_workspace_prepare. Indexes CodeGraph as New Feature does. Local only.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.String("name", "Feature name; also the branch name.", required: true, maxLength: 100),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        Idempotent: false);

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

        return await operations.StartAsync(McpMutationStarts.Start(call, McpWorkspaceIntents.FeatureCreate, OperationScope.Structural(workspaceId)), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var features = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
            var progress = op.ToOperationProgress();
            // No CodeGraph argument: the default rule decides, as New Feature with its defaults does. The build is not
            // followed in the overlay terminal, so the operation ends when the Feature is ready. The new Feature does not
            // become the Workspace's selected context: only a Feature the person creates in the UI does.
            var result = await features.CreateFeatureAsync(
                workspaceId, name, WorkspaceFeatureBaseKindApplication.CurrentWorkspace, progress, ct,
                createCodeGraphIndex: null, watchCodeGraphBuild: false, selectAsWorkspaceContext: false);
            return ToReport(result);
        }, cancellationToken);
    }

    internal static OperationOutcomeReport ToReport(CreateFeatureResult result)
    {
        var context = result.ContextId is { } id ? $" Context {id.Value}." : string.Empty;
        if (result.Success)
            return OperationOutcomeReport.Succeeded("Feature created." + context);

        return result.Condition switch
        {
            CreateFeatureResult.CancelledCondition => new OperationOutcomeReport(OperationOutcomeStatus.Cancelled, result.Error ?? "Cancelled before anything was saved."),
            "NeedsRepair" => new OperationOutcomeReport(OperationOutcomeStatus.Partial, (result.Error ?? "Some worktrees were not created; repair the feature.") + context),
            "BranchExists" => new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
                "The branch already exists in: " + string.Join(", ", (result.BranchCollisions ?? []).Take(20).Select(c => c.RepositoryName)) + ". Ask the user."),
            _ => OperationOutcomeReport.Failed(result.Error ?? result.Condition ?? "Feature creation failed."),
        };
    }
}

/// <summary><c>gm_feature_repair</c>: recreates a Feature's missing worktrees, as Repair does.</summary>
public sealed class FeatureRepairTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_feature_repair",
        "Repair feature",
        "Recreate only the missing worktrees of a Feature whose state is needs_repair (gm_workspace_get includeContexts). Removes nothing; not a substitute for gm_workspace_prepare.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.Integer("contextId", "Feature context id.", required: true),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (context!.IsWorkspace)
            return McpResult.Refused("NotAFeature", McpNextAction.ListContexts, "Repair works on a Feature context, not the workspace's own checkouts.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        return await operations.StartAsync(
            McpMutationStarts.Start(call, McpWorkspaceIntents.FeatureRepair, OperationScope.Structural(context.Workspace.WorkspaceId)), async (op, ct) =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var features = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
                var progress = op.ToOperationProgress();
                var result = await features.RepairFeatureAsync(new WorkspaceFeatureContextId(context.ContextId), progress, ct);
                var targets = result.Repositories.Select(r => new OperationTargetResult(r.RepositoryName, r.Outcome switch
                {
                    FeatureRepositoryOperationOutcome.Succeeded => OperationOutcomeStatus.Succeeded,
                    FeatureRepositoryOperationOutcome.Skipped => OperationOutcomeStatus.Skipped,
                    _ => OperationOutcomeStatus.Failed,
                }, r.Message)).ToList();
                var failed = targets.Count(t => t.Status == OperationOutcomeStatus.Failed);
                var status = result.Success && failed == 0 ? OperationOutcomeStatus.Succeeded
                    : failed > 0 && failed < targets.Count ? OperationOutcomeStatus.Partial
                    : OperationOutcomeStatus.Failed;
                return new OperationOutcomeReport(status, result.Error ?? $"{targets.Count - failed} of {targets.Count} repositories ready.", targets);
            }, cancellationToken);
    }
}
