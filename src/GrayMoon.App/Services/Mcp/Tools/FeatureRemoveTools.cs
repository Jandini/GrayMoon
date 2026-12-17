using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>Shared by the plan and the removal: the intent, the bound arguments and the facts a person approves.</summary>
internal static class FeatureRemoval
{
    public static OperationDescriptor Intent { get; } = new("feature.remove", OperationRisk.Destructive, Structural: false, "Removing feature...");

    public static OperationScope ScopeOf(McpContextRef context) =>
        OperationScope.Context(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId));

    public static string ArgumentsFingerprint(McpContextRef context, bool deleteRemoteBranches) =>
        McpApprovalGate.Hash(Intent.Intent, context.Workspace.WorkspaceId, context.ContextId, deleteRemoteBranches);

    /// <summary>Said in the plan and the receipt when pushed Feature branches stay because this client may not push.</summary>
    public const string RemoteSkippedNote =
        "The remote Feature branches are kept: this client may not push, so the remote step is skipped. Ask the user to delete them in GrayMoon.";

    /// <summary>
    /// Whether the removal deletes the remote Feature branches, by the Remove dialog's rule: ticked when any repository's
    /// Feature branch was pushed (<see cref="RemoveFeatureRepositoryPlan.HasRemoteFeatureBranchToDelete"/>). Deleting a
    /// remote branch needs the push permission; without it the local removal runs and the remote step is skipped.
    /// </summary>
    public static (bool DeleteRemote, bool RemoteSkipped) RemoteChoice(RemoveFeaturePlan plan, McpCaller caller)
    {
        var pushed = plan.Repositories.Any(r => r.HasRemoteFeatureBranchToDelete);
        var mayPush = caller.Has(McpCapabilities.RemotePush);
        return (pushed && mayPush, pushed && !mayPush);
    }

    /// <summary>Every fact of the reviewed details that decides what the removal keeps or deletes.</summary>
    public static string EvidenceFingerprint(RemoveFeaturePlan plan) => McpApprovalGate.Hash(
        [plan.Classification, .. plan.Repositories.OrderBy(r => r.WorkspaceRepositoryId).Select(r => string.Join("|",
            r.WorkspaceRepositoryId, r.BranchName, r.HeadCommit, r.WorktreeExists, r.WorktreeStatusUnknown, r.HasUncommittedChanges,
            r.HasStagedChanges, r.HasConflicts, r.OutgoingCommits, r.HasUpstream, r.AheadOfDefault, r.PullRequestNumber,
            r.PullRequestState, r.PullRequestMerged, r.IsLocked, r.FeatureBranchHasUpstream))]);

    public static IReadOnlyList<string> Risks(RemoveFeatureRepositoryPlan r)
    {
        var risks = new List<string>();
        if (r.WorktreeStatusUnknown) risks.Add("status unknown");
        if (r.HasUncommittedChanges || r.HasStagedChanges) risks.Add("uncommitted changes");
        if (r.HasConflicts) risks.Add("conflicts");
        if (r.OutgoingCommits is > 0) risks.Add($"{r.OutgoingCommits} unpushed commits");
        if (r.PullRequestMerged != true && r.AheadOfDefault is > 0) risks.Add($"{r.AheadOfDefault} commits not on the default branch");
        if (r.IsLocked) risks.Add("worktree locked");
        return risks;
    }
}

/// <summary>
/// <c>gm_feature_remove_plan</c>: reads the live details of a Feature (the Remove dialog's Review details: one Worker
/// inspection per repository and one pull request refresh), shows what each repository holds, and asks a person to
/// approve the removal in GrayMoon. Changes nothing in any repository. The removal never discards, unlocks or force
/// deletes: git keeps what it refuses and the receipt names it. Pushed Feature branches are deleted on the remote too,
/// as the Remove dialog ticks by default, when the client may push.
/// </summary>
public sealed class FeatureRemovePlanTool(
    McpWorkspaceAccess access, IServiceScopeFactory scopeFactory, OperationApprovalStore approvals, IWorkerBridge worker) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_feature_remove_plan",
        "Plan feature removal",
        "Review what removing a Feature would do and request approval from a person in GrayMoon. Changes nothing. Pass the returned approvalId to gm_feature_remove once approved.",
        McpSchema.Object(McpToolArguments.WorkspaceId, McpProperty.Integer("contextId", "Context id of the Feature.", required: true, minimum: 1)),
        McpCapabilities.Destructive,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (context!.IsWorkspace)
            return McpResult.Refused("NotAFeature", McpNextAction.ListContexts, "The Workspace context cannot be removed. Pass a Feature's context id.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        RemoveFeaturePlan plan;
        await using (var services = scopeFactory.CreateAsyncScope())
            plan = await services.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
                .AnalyzeRemoveFeatureAsync(new WorkspaceFeatureContextId(context.ContextId), cancellationToken);
        if (!plan.Success)
            return McpResult.Refused("AnalysisFailed", McpNextAction.AskUser, plan.Error ?? "The Feature's details could not be read. Nothing was requested.");

        var (deleteRemote, remoteSkipped) = FeatureRemoval.RemoteChoice(plan, call.Caller);
        var repositories = plan.Repositories.Select(r => new
        {
            r.RepositoryName,
            Branch = r.BranchName,
            Head = r.HeadCommit,
            r.WorktreeExists,
            PullRequest = r.PullRequestNumber,
            PullRequestState = r.PullRequestMerged == true ? "merged" : r.PullRequestState,
            DeletesRemoteBranch = deleteRemote && r.HasRemoteFeatureBranchToDelete ? true : (bool?)null,
            Risks = FeatureRemoval.Risks(r) is { Count: > 0 } risks ? risks : null,
        }).ToList();
        var atRisk = repositories.Count(r => r.Risks is not null);
        var remoteCount = repositories.Count(r => r.DeletesRemoteBranch == true);
        var summary = $"Remove Feature {context.FeatureName} of {context.Workspace.Name}: {plan.Repositories.Count} repositories, {atRisk} with something git would keep"
            + (remoteCount > 0 ? $", and delete {remoteCount} pushed Feature branches on the remote." : ".");
        var approval = await approvals.RequestAsync(
            call.Caller.GrantId, FeatureRemoval.Intent.Intent, FeatureRemoval.ScopeOf(context),
            FeatureRemoval.ArgumentsFingerprint(context, deleteRemote), FeatureRemoval.EvidenceFingerprint(plan), summary, cancellationToken);

        return McpResult.ApprovalRequested(approval.ApprovalId, new
        {
            approval.ApprovalId,
            approval.ExpiresAt,
            Classification = plan.Classification.ToString(),
            plan.Summary,
            plan.PullRequestStatusUnknown,
            Repositories = repositories,
            Effects = "Removes the worktrees and the local Feature branches without force, and deletes the pushed Feature branches on the remote (leased on the reviewed tip), as the Remove dialog does. Nothing is discarded, unlocked or force deleted: a repository git refuses is kept with its reason.",
            RemoteStep = remoteSkipped ? FeatureRemoval.RemoteSkippedNote : null,
            Message = "Show this to the user and tell them to approve the removal in GrayMoon, on the Agents page, then call gm_feature_remove with the approvalId: it waits for the decision.",
        });
    }
}

/// <summary>
/// <c>gm_feature_remove</c>: the approved removal. The details are read again inside the admitted work; a change
/// since the review answers ChangedSinceReview and uses nothing. The removal runs through the same queue as the
/// Remove dialog (one removal per Feature, page and agent alike) and the receipt settles when that removal ends.
/// A removal that started cannot be cancelled, as on the page: a cancel request is reported, the removal finishes.
/// </summary>
public sealed class FeatureRemoveTool(
    McpWorkspaceAccess access,
    McpOperations operations,
    OperationApprovalStore approvals,
    IServiceScopeFactory scopeFactory,
    IServiceProvider rootServices,
    IWorkerBridge worker,
    TimeProvider clock,
    IHostApplicationLifetime lifetime,
    McpApprovalWait approvalWait) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_feature_remove",
        "Remove feature",
        "Remove a Feature once a person approved the plan from gm_feature_remove_plan, with its pushed branches on the remote as the dialog does. Without force: what git refuses is kept and reported.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.Integer("contextId", "Context id of the Feature.", required: true, minimum: 1),
            McpApprovalGate.ApprovalId(required: true),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.Destructive,
        ReadOnly: false,
        Destructive: true,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (context!.IsWorkspace)
            return McpResult.Refused("NotAFeature", McpNextAction.ListContexts, "The Workspace context cannot be removed.");
        var approvalId = call.Arguments.StringOrNull("approvalId")!;
        if (await McpApprovalGate.RefuseUnlessApprovedAsync(approvals, clock, approvalId, call.Caller, FeatureRemoval.Intent.Intent, approvalWait.Wait, cancellationToken) is { } notApproved)
            return notApproved;
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        // Resolved now: the work outlives this request's scope. The queue is a singleton.
        var queue = rootServices.GetRequiredService<IFeatureRemovalQueue>();
        var featureContextId = new WorkspaceFeatureContextId(context.ContextId);
        var scope = FeatureRemoval.ScopeOf(context);
        return await operations.StartAsync(McpMutationStarts.Start(call, FeatureRemoval.Intent, scope), async (op, ct) =>
        {
            RemoveFeaturePlan plan;
            await using (var services = scopeFactory.CreateAsyncScope())
                plan = await services.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AnalyzeRemoveFeatureAsync(featureContextId, ct);
            if (!plan.Success)
                return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, plan.Error ?? "The Feature's details could not be read again. Nothing was removed.");

            var (deleteRemote, remoteSkipped) = FeatureRemoval.RemoteChoice(plan, call.Caller);
            var use = await approvals.TryUseAsync(approvalId, call.Caller.GrantId, FeatureRemoval.Intent.Intent, scope,
                FeatureRemoval.ArgumentsFingerprint(context, deleteRemote), FeatureRemoval.EvidenceFingerprint(plan), ct);
            if (McpApprovalGate.BlockedUnlessGranted(use) is { } blocked)
                return blocked;

            op.ReportProgress("Removing feature...");
            var completed = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnCompleted(FeatureRemovalCompleted c)
            {
                if (c.FeatureContextId == featureContextId)
                    completed.TrySetResult(c.Result);
            }

            queue.Completed += OnCompleted;
            try
            {
                if (!await queue.TryEnqueueAsync(featureContextId, new RemoveFeatureOptions { AnalyzedPlan = plan, DeleteRemoteBranches = deleteRemote }, CancellationToken.None))
                    return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, "This Feature is already being removed. Nothing more was started.");
                // The removal is not cancellable once queued (as on the page); only shutdown stops the wait.
                return ToReport(await completed.Task.WaitAsync(lifetime.ApplicationStopping), plan, ct.IsCancellationRequested, remoteSkipped);
            }
            finally
            {
                queue.Completed -= OnCompleted;
            }
        }, cancellationToken);
    }

    internal static OperationOutcomeReport ToReport(OperationResult result, RemoveFeaturePlan plan, bool cancelRequested, bool remoteSkipped = false)
    {
        var names = plan.Repositories.ToDictionary(r => r.WorkspaceRepositoryId, r => r.RepositoryName);
        var targets = (result.RepoErrors ?? new Dictionary<int, string>())
            .Select(e => new OperationTargetResult(names.GetValueOrDefault(e.Key, $"repository {e.Key}"), OperationOutcomeStatus.Failed, e.Value))
            .ToList();
        var note = (cancelRequested ? " The cancel request came after the removal had started; it finished." : "")
            + (remoteSkipped ? " " + FeatureRemoval.RemoteSkippedNote : "");
        if (!result.Success)
            return new OperationOutcomeReport(OperationOutcomeStatus.Failed, (result.Error ?? "The removal did not complete.") + note, targets);
        if (result.Outcome?.Status is OperationOutcomeStatus.Partial || targets.Count > 0)
            return new OperationOutcomeReport(OperationOutcomeStatus.Partial, "The Feature was removed in part; what git kept is listed." + note, targets);
        return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, "The Feature was removed." + note, targets);
    }
}
