using GrayMoon.App.Services.Operations;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>The intent of a removal, its bound arguments and the facts a person approves.</summary>
internal static class FeatureRemoval
{
    public static OperationDescriptor Intent { get; } = new("feature.remove", OperationRisk.Destructive, Structural: false, "Removing feature...");

    public static OperationScope ScopeOf(McpContextRef context) =>
        OperationScope.Context(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId));

    public static string ArgumentsFingerprint(McpContextRef context, bool deleteRemoteBranches) =>
        McpApprovalGate.Hash(Intent.Intent, context.Workspace.WorkspaceId, context.ContextId, deleteRemoteBranches);

    /// <summary>
    /// Whether the removal deletes the remote Feature branches, by the Remove dialog's rule: ticked when any repository's
    /// Feature branch was pushed (<see cref="RemoveFeatureRepositoryPlan.HasRemoteFeatureBranchToDelete"/>). Decided
    /// 2026-12-17: this does not depend on the client's push permission. Every removal needs a person's approval, and
    /// the approved arguments and summary include the remote delete, so that approval covers it.
    /// </summary>
    public static bool RemoteChoice(RemoveFeaturePlan plan) => plan.Repositories.Any(r => r.HasRemoteFeatureBranchToDelete);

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
/// <c>gm_feature_remove</c>: removes a Feature under a person's one-time approval. The first call, without
/// <c>approvalId</c>, reads the live details (the Remove dialog's Review details: one Worker inspection per repository and
/// one pull request refresh), requests the approval and waits a bounded time for the decision
/// (<see cref="McpApprovalWait"/>): approved in time, it removes in that call; otherwise it answers what each repository
/// holds and a call with the <c>approvalId</c> waits again. The removal never discards, unlocks or force deletes: git keeps
/// what it refuses and the receipt names it. Pushed Feature branches are deleted on the remote too, as the Remove dialog
/// ticks by default, under the same approval (the client's push permission is not needed).
/// The details are read again inside the admitted work; a change since the review answers ChangedSinceReview and uses nothing. The removal runs through the same queue as the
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
        "Remove a Feature, with its pushed branches on the remote as the dialog does. Reviews what would be lost, asks a person to approve in GrayMoon and waits: once approved it removes. Still awaiting: show the review and call again with the approvalId. Without force: what git refuses is kept and reported.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.Integer("contextId", "Context id of the Feature.", required: true, minimum: 1),
            McpApprovalGate.ApprovalId(required: false),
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
            return McpResult.Refused("NotAFeature", McpNextAction.ListContexts, "The Workspace context cannot be removed. Pass a Feature's context id.");
        var approvalId = call.Arguments.StringOrNull("approvalId");
        if (approvalId is null)
        {
            if (McpMutationStarts.RefuseWithoutWorker(worker) is { } notConnected)
                return notConnected;
            var (requested, answer) = await RequestApprovalAsync(call, context, cancellationToken);
            if (answer is not null)
                return answer;
            approvalId = requested!;
        }
        else if (await McpApprovalGate.RefuseUnlessApprovedAsync(approvals, clock, approvalId, call.Caller, FeatureRemoval.Intent.Intent, approvalWait.Wait, cancellationToken) is { } notApproved)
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

            var deleteRemote = FeatureRemoval.RemoteChoice(plan);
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
                return ToReport(await completed.Task.WaitAsync(lifetime.ApplicationStopping), plan, ct.IsCancellationRequested);
            }
            finally
            {
                queue.Completed -= OnCompleted;
            }
        }, cancellationToken);
    }

    /// <summary>Reviews the Feature, requests the approval and waits for it: the approved id, or the answer to give instead.</summary>
    private async Task<(string? ApprovalId, CallToolResult? Answer)> RequestApprovalAsync(McpToolCall call, McpContextRef context, CancellationToken cancellationToken)
    {
        RemoveFeaturePlan plan;
        await using (var services = scopeFactory.CreateAsyncScope())
            plan = await services.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
                .AnalyzeRemoveFeatureAsync(new WorkspaceFeatureContextId(context.ContextId), cancellationToken);
        if (!plan.Success)
            return (null, McpResult.Refused("AnalysisFailed", McpNextAction.AskUser, plan.Error ?? "The Feature's details could not be read. Nothing was requested."));

        var deleteRemote = FeatureRemoval.RemoteChoice(plan);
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

        // The person's approval reaches no agent by itself, so the call waits for it and then removes.
        var decided = await approvals.WaitForDecisionAsync(approval.ApprovalId, approvalWait.Wait, cancellationToken) ?? approval;
        if (decided.State == ApprovalState.Denied)
            return (null, McpResult.Refused("ApprovalDenied", McpNextAction.AskUser, "A person denied this in GrayMoon. Do not retry; ask the user."));
        if (decided.State == ApprovalState.Approved)
            return (approval.ApprovalId, null);

        return (null, McpResult.ApprovalRequested(approval.ApprovalId, new
        {
            approval.ApprovalId,
            approval.ExpiresAt,
            Classification = plan.Classification.ToString(),
            plan.Summary,
            plan.PullRequestStatusUnknown,
            Repositories = repositories,
            Effects = "Removes the worktrees and the local Feature branches without force, and deletes the pushed Feature branches on the remote (leased on the reviewed tip), as the Remove dialog does. Nothing is discarded, unlocked or force deleted: a repository git refuses is kept with its reason.",
            Message = "Show this to the user and tell them to approve the removal in GrayMoon, on the Agents page, then call again with the approvalId: that call waits for the decision and removes.",
        }));
    }

    internal static OperationOutcomeReport ToReport(OperationResult result, RemoveFeaturePlan plan, bool cancelRequested)
    {
        var names = plan.Repositories.ToDictionary(r => r.WorkspaceRepositoryId, r => r.RepositoryName);
        var targets = (result.RepoErrors ?? new Dictionary<int, string>())
            .Select(e => new OperationTargetResult(names.GetValueOrDefault(e.Key, $"repository {e.Key}"), OperationOutcomeStatus.Failed, e.Value))
            .ToList();
        var note = cancelRequested ? " The cancel request came after the removal had started; it finished." : "";
        if (!result.Success)
            return new OperationOutcomeReport(OperationOutcomeStatus.Failed, (result.Error ?? "The removal did not complete.") + note, targets);
        if (result.Outcome?.Status is OperationOutcomeStatus.Partial || targets.Count > 0)
            return new OperationOutcomeReport(OperationOutcomeStatus.Partial, "The Feature was removed in part; what git kept is listed." + note, targets);
        return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, "The Feature was removed." + note, targets);
    }
}
