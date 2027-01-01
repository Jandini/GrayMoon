using System.Collections.Concurrent;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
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

    /// <summary>
    /// Create Feature with chosen repositories. It takes itself back when it stops, and a repository that failed keeps its
    /// row for <see cref="FeatureAddRepositories"/>, so after a lost Worker reply nobody has to look at it.
    /// </summary>
    public static OperationDescriptor FeatureCreateScoped { get; } = FeatureCreate with { IsSafeToRepeat = true };

    /// <summary>Add repositories to a Feature: new worktrees and rows of that one Feature.</summary>
    public static OperationDescriptor FeatureAddRepositories { get; } = new("feature.add-repositories", OperationRisk.Local, Structural: false, "Adding repositories to feature...",
        "Creates worktrees and rows of this Feature only. In the main checkouts it writes only refs of the parent branch, and the shared branch rows the way the lock-free hook sync does.")
    {
        // The stored row keeps the intent, and the Worker lets a repeated create of a worktree wait for the first one.
        IsSafeToRepeat = true,
    };

    /// <summary>
    /// Repair a Feature: worktrees and rows that are missing. It locks the Workspace as the page does. After a lost Worker reply
    /// each repository has its own next action, so nobody has to look at the operation.
    /// </summary>
    public static OperationDescriptor FeatureRepair { get; } = new("feature.repair", OperationRisk.Local, Structural: true, "Repairing feature...") { IsSafeToRepeat = true };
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
        McpCallWait.EndOf(call),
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
    McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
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
            // What the Feature does not have was left out of the fetch, and a pull has nothing to do there either.
            var skipped = targets.Where(t => t.Value.Status == OperationOutcomeStatus.Skipped).Select(t => t.Key).ToHashSet();
            if (skipped.Count > 0)
                summary += $" Skipped {skipped.Count}.";
            if (pull)
                summary += await PullAsync(op, context!, repositoryIds?.Where(id => !skipped.Contains(id)).ToList(), targets, ct);

            var results = targets.OrderBy(t => t.Key).Select(t => t.Value).ToList();
            var problems = results.Count(t => t.Status is OperationOutcomeStatus.Failed or OperationOutcomeStatus.Unknown or OperationOutcomeStatus.Cancelled);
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
        var targets = statuses.ToDictionary(s => s.Key, s => new OperationTargetResult(
            $"repository {s.Key}",
            s.Value is RepoSyncStatus.Error or RepoSyncStatus.NotCloned ? OperationOutcomeStatus.Failed : OperationOutcomeStatus.Succeeded,
            s.Value.ToString()));
        foreach (var (repositoryId, info) in versions.Where(v => v.Value.Skipped))
            targets[repositoryId] = new OperationTargetResult($"repository {repositoryId}", OperationOutcomeStatus.Skipped, info.ErrorMessage);
        return (targets, versions.Count(v => !v.Value.Skipped));
    }

    /// <summary>
    /// Pulls after the fetch, from the state it stored, and puts each result in <paramref name="targets"/>. A repository
    /// whose fetch failed is not pulled: how far it is behind is not known. Its failure is already in the targets and stays.
    /// </summary>
    private async Task<string> PullAsync(
        IOperationContext op, McpContextRef context, IReadOnlyList<int>? repositoryIds, Dictionary<int, OperationTargetResult> targets, CancellationToken cancellationToken)
    {
        var fetchErrors = targets.Where(t => t.Value.Status == OperationOutcomeStatus.Failed)
            .ToDictionary(t => t.Key, t => t.Value.Message ?? "no reason was given.");
        await using var scope = scopeFactory.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>().PullBehindAsync(
            new PullBehindRequest(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId))
            {
                RepositoryIds = repositoryIds,
                FetchErrors = fetchErrors,
                AddIncomingRepositories = true,
            },
            op.ToOperationProgress(), cancellationToken);

        var behind = result.Repositories.Where(r => !fetchErrors.ContainsKey(r.RepositoryId)).ToList();
        foreach (var repository in behind)
            targets[repository.RepositoryId] = PullBehindReport.ToTarget(repository);
        var summary = behind.Count == 0 ? " Nothing was behind." : $" Pulled {result.PulledCount} of {behind.Count} that were behind; nothing was pushed.";
        return result.Warnings.Count == 0 ? summary : $"{summary} {string.Join(" ", result.Warnings)}";
    }
}

/// <summary>
/// <c>gm_feature_create</c>: a new Feature from the Workspace's current branches, as New Feature does. The facade
/// takes the structural lock itself; inside the admitted MCP operation it joins it (coordinator contract 8.5).
/// With <c>repositoryIds</c> the Feature has only these and the Workspace repository, and the receipt lists them.
/// </summary>
public sealed class FeatureCreateTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_feature_create",
        "Create feature",
        "Create a Feature: a worktree of every repository, or only of repositoryIds, on a new branch named after it, with its own folder and contextId (in the receipt). Use for isolated work instead of git worktree add; a branch in the current checkouts is gm_workspace_prepare. Indexes CodeGraph. A parent branch missing on GitHub is published by name, without commits.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.String("name", "Feature name; also the branch name.", required: true, maxLength: 100),
            McpProperty.IntegerArray("repositoryIds", "Only these, plus the Workspace repository. Omit for all.", maxItems: 200),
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
        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds");
        if (repositoryIds is { Count: 0 })
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it to create the Feature with every repository.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var descriptor = repositoryIds is null ? McpWorkspaceIntents.FeatureCreate : McpWorkspaceIntents.FeatureCreateScoped;
        return await operations.StartAsync(McpMutationStarts.Start(call, descriptor, OperationScope.Structural(workspaceId), context: null, McpCapabilities.LocalMutation), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var features = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
            var progress = op.ToOperationProgress();
            // No CodeGraph argument: the default rule decides, as New Feature with its defaults does. The build is not
            // followed in the overlay terminal, so the operation ends when the Feature is ready. The new Feature does not
            // become the Workspace's selected context: only a Feature the person creates in the UI does.
            // The permission to create a Feature covers the name of its parent branch; the receipt says what was published.
            return repositoryIds is null
                ? ToReport(await features.CreateFeatureAsync(
                    workspaceId, name, WorkspaceFeatureBaseKindApplication.CurrentWorkspace, progress, ct,
                    createCodeGraphIndex: null, watchCodeGraphBuild: false, selectAsWorkspaceContext: false,
                    parentPublicationConsent: ParentPublicationConsent.All))
                : ToScopedReport(await features.CreateFeatureWithRepositoriesAsync(
                    workspaceId, name, repositoryIds, progress, ct,
                    createCodeGraphIndex: null, watchCodeGraphBuild: false, selectAsWorkspaceContext: false,
                    parentPublicationConsent: ParentPublicationConsent.All));
        }, cancellationToken);
    }

    /// <summary>The report of a creation of chosen repositories: every value an agent needs is a field, and each failure has a next action.</summary>
    internal static OperationOutcomeReport ToScopedReport(CreateFeatureResult result)
    {
        if (!result.Success)
            return ToFailedScopedReport(result);

        var repositories = result.Repositories ?? [];
        var problems = repositories.Where(r => r.Status != FeatureAdditionStatus.Succeeded).ToList();
        var next = FeatureAddRepositoriesTool.FirstOf(problems.Select(p => FeatureAddRepositoriesTool.NextActionOf(p.NextAction!)).ToHashSet());
        var summary = $"Feature created with {repositories.Count - problems.Count} repositories.";
        if (result.ParentBranchesFoundOnRemote.Count > 0)
            summary += $" On GitHub now (published or already there): {ParentBranchPublication.Describe(result.ParentBranchesFoundOnRemote)}.";
        if (problems.Count > 0)
            summary += $" {problems.Count} failed and are not in it. The others can be used now.";
        if (next == McpNextAction.AddRepositories)
            summary += " Call gm_feature_add_repositories with this contextId and the ones that failed.";
        if (result.Warning is { } warning)
            summary += $" Warning: {warning}";
        return new OperationOutcomeReport(
            problems.Count == 0 && result.Warning is null ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Partial,
            summary,
            [.. repositories.Select(FeatureAddRepositoriesTool.ToTarget)])
        {
            Detail = new OperationReportDetail(
                McpResult.Name(next),
                result.RootFolder is { } root ? new OperationFeature(root) : null,
                result.ContextId?.Value),
        };
    }

    private static OperationOutcomeReport ToFailedScopedReport(CreateFeatureResult result)
    {
        var (status, next) = result.Condition switch
        {
            CreateFeatureResult.FeatureNotCreatedCondition => (OperationOutcomeStatus.Failed, McpNextAction.CreateWithDifferentName),
            "DuplicateName" or "NestedFeatureName" or "FeatureFolderExists" or "FeatureFolderPendingDeletion" or "BranchExists" =>
                (OperationOutcomeStatus.Blocked, McpNextAction.CreateWithDifferentName),
            "InvalidFeatureName" or "InvalidRepositories" => (OperationOutcomeStatus.Blocked, McpNextAction.FixArguments),
            CreateFeatureResult.ParentHasUnpushedCommitsCondition or CreateFeatureResult.ParentPublicationRequiredCondition =>
                (OperationOutcomeStatus.Blocked, McpNextAction.AskUser),
            "WorkspaceBusy" => (OperationOutcomeStatus.Blocked, McpNextAction.RetrySameCall),
            // Nothing took the name, and the next call reads the remote and the checkouts again.
            CreateFeatureResult.ParentPublicationFailedCondition or "WorkspaceStateNotCurrent" => (OperationOutcomeStatus.Failed, McpNextAction.RetrySameCall),
            CreateFeatureResult.CancelledCondition => (OperationOutcomeStatus.Cancelled, McpNextAction.None),
            _ => (OperationOutcomeStatus.Failed, McpNextAction.AskUser),
        };

        const string notCreated = "The Feature was not created";
        var summary = result.Error ?? result.Condition ?? "No reason was given.";
        if (!summary.StartsWith(notCreated, StringComparison.Ordinal))
            summary = $"{notCreated}. {summary}";
        if (result.BranchCollisions is { Count: > 0 } collisions)
            summary += $" It is in: {string.Join(", ", collisions.Take(20).Select(c => c.RepositoryName))}.";
        if (result.Condition == "DuplicateName")
            summary += " If an earlier call of yours created it, use it: gm_workspace_status with view contexts has its contextId.";
        if (next == McpNextAction.CreateWithDifferentName && status == OperationOutcomeStatus.Blocked)
            summary += " Create it under a different name.";
        return new OperationOutcomeReport(status, summary + FeatureAddRepositoriesTool.HowToRepeat(next)) { Detail = new OperationReportDetail(McpResult.Name(next)) };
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
            var text = "Feature created." + context + published + foundThere;
            // Partial: the Feature is there and a step after its creation is not done.
            return result.Warning is { } warning
                ? new OperationOutcomeReport(OperationOutcomeStatus.Partial, $"{text} Warning: {warning}")
                : OperationOutcomeReport.Succeeded(text);
        }

        return result.Condition switch
        {
            CreateFeatureResult.CancelledCondition => new OperationOutcomeReport(OperationOutcomeStatus.Cancelled, result.Error ?? "Cancelled before anything was saved."),
            CreateFeatureResult.ParentHasUnpushedCommitsCondition or CreateFeatureResult.ParentPublicationRequiredCondition =>
                new OperationOutcomeReport(OperationOutcomeStatus.Blocked, result.Error ?? result.Condition),
            "NeedsRepair" => new OperationOutcomeReport(
                OperationOutcomeStatus.Partial, (result.Error ?? "Some worktrees were not created.") + context + " Call gm_feature_repair with this contextId.")
            {
                Detail = new OperationReportDetail(McpResult.Name(McpNextAction.Repair)),
            },
            "BranchExists" => new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
                "The branch already exists in: " + string.Join(", ", (result.BranchCollisions ?? []).Take(20).Select(c => c.RepositoryName)) + ". Ask the user."),
            _ => OperationOutcomeReport.Failed(result.Error ?? result.Condition ?? "Feature creation failed."),
        };
    }
}
