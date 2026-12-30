using GrayMoon.App.Data;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// Return to Default for AI agents (<c>gm_return_to_default</c> and the merge run): which
/// repositories of the Workspace context to return (named ones, those on one branch, or every one not on its default
/// branch), and for each whether it is safe to return without a person or needs a person's review.
/// <para>
/// Safe means no commit can be lost: the local tip is the commit a merged pull request merged, or the branch has
/// nothing beyond the default branch, or its pull request is merged and every commit is pushed; there are no
/// uncommitted changes; and when the remote branch goes, it holds nothing that was not pulled or merged. A count that
/// is not known is never read as zero. A safe repository is returned with its local branch deleted (with force only for
/// a merged pull request) and, as the dialog does by default, its remote branch deleted when that holds nothing to
/// lose (kept only when <c>deleteRemoteBranches</c> is false). The remote delete does not depend on the client's push
/// permission. Anything else, a remote branch that could hold work included, needs a person's one-time approval of
/// exactly those repositories and facts, remote delete included; without it they are never touched.
/// </para>
/// </summary>
public static class McpReturnToDefault
{
    public static OperationDescriptor Intent { get; } = new("workspace.return-to-default", OperationRisk.Local, Structural: true, "Returning to default branch...",
        "Checks out the default branch and recomputes the Workspace state every context reads.");

    public const int MaxRepositories = 200;

    public enum Kind
    {
        AlreadyOnDefault,
        Skipped,
        Safe,
        NeedsReview,
    }

    public sealed record Entry(ReturnToDefaultRepositoryPlan Repository, Kind Kind, bool PullRequestMerged, bool DeleteRemote, bool Force, IReadOnlyList<string> Risks);

    public static IReadOnlyList<McpProperty> SelectionArguments { get; } =
    [
        McpToolArguments.WorkspaceId,
        McpProperty.Integer("contextId", "Workspace context only; omit."),
        McpProperty.IntegerArray("repositoryIds", "Only these. Omit both filters for all off default.", maxItems: MaxRepositories),
        McpProperty.String("branch", "Only those on this branch.", maxLength: 250),
        McpProperty.Boolean("deleteRemoteBranches", "Delete remote branches too, as the dialog does. Default true; false keeps them."),
    ];

    /// <summary>
    /// Whether the remote branches go, as the Return to Default dialog decides: ticked by default, and an explicit
    /// <c>false</c> keeps them. Decided 2026-12-17: this does not depend on the client's push permission. A remote
    /// branch that could hold work goes only with a person's approval (<see cref="Classify(ReturnToDefaultRepositoryPlan, bool, bool)"/>).
    /// </summary>
    public static bool RemoteChoice(McpToolCall call) => call.Arguments.BoolOrNull("deleteRemoteBranches") != false;

    /// <summary>The Workspace context the call names, or the refusal to return.</summary>
    public static async Task<(McpContextRef? Context, CallToolResult? Refusal)> ResolveAsync(McpWorkspaceAccess access, McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return (null, refusal);
        if (!context!.IsWorkspace)
        {
            return (null, McpResult.Refused("NotWorkspace", McpNextAction.FixArguments,
                "Return to Default runs only in the Workspace's main checkouts. A finished Feature is wrapped up with gm_merge wrap: true, or a person removes it in GrayMoon."));
        }

        if (call.Arguments.IntListOrNull("repositoryIds") is { Count: 0 })
            return (null, McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it for the whole Workspace."));
        if (call.Arguments.StringOrNull("branch") is { } branch && string.IsNullOrWhiteSpace(branch))
            return (null, McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "branch is empty. Omit it for the whole Workspace."));

        return (context, null);
    }

    /// <summary>
    /// The repositories the call selects, from stored state: the named ones, those on <c>branch</c>, or (neither given)
    /// every one whose stored branch is not its default branch. The analysis reads each one live afterwards.
    /// </summary>
    public static async Task<IReadOnlyList<int>> SelectAsync(
        IDbContextFactory<AppDbContext> dbContextFactory, McpContextRef context, McpArguments arguments, CancellationToken cancellationToken)
    {
        var onlyIds = arguments.IntListOrNull("repositoryIds");
        var branch = arguments.StringOrNull("branch")?.Trim();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == context.ContextId)
            .Select(s => new { s.WorkspaceRepository!.RepositoryId, s.BranchName, s.WorkspaceRepository.DefaultBranchName })
            .ToListAsync(cancellationToken);
        var linked = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == context.Workspace.WorkspaceId)
            .Select(l => l.RepositoryId)
            .ToListAsync(cancellationToken);

        IEnumerable<int> selected;
        if (onlyIds is not null)
            selected = onlyIds.Where(linked.Contains);
        else if (branch is not null)
            selected = rows.Where(r => string.Equals(r.BranchName, branch, StringComparison.Ordinal)).Select(r => r.RepositoryId);
        else
            selected = rows.Where(r => !string.IsNullOrWhiteSpace(r.BranchName) && !string.Equals(r.BranchName, r.DefaultBranchName, StringComparison.Ordinal)).Select(r => r.RepositoryId);
        if (onlyIds is not null && branch is not null)
        {
            var onBranch = rows.Where(r => string.Equals(r.BranchName, branch, StringComparison.Ordinal)).Select(r => r.RepositoryId).ToHashSet();
            selected = selected.Where(onBranch.Contains);
        }

        return selected.Distinct().OrderBy(id => id).ToList();
    }

    public static IReadOnlyList<Entry> Classify(ReturnToDefaultPlan plan, bool deleteRemoteBranches) =>
        plan.Repositories.Select(r => Classify(r, deleteRemoteBranches, r.PullRequestStateUnknown)).ToList();

    public static Entry Classify(ReturnToDefaultRepositoryPlan r, bool deleteRemoteBranches, bool pullRequestRefreshFailed)
    {
        if (r.IsOnTag)
            return new Entry(r, Kind.Skipped, false, false, false, []);
        if (r.IsAlreadyOnDefault)
            return new Entry(r, Kind.AlreadyOnDefault, false, false, false, []);

        // Only a merged pull request counts: a closed one was not merged, and its commits are on no default branch.
        var merged = !pullRequestRefreshFailed && string.Equals(r.PullRequestState, "merged", StringComparison.OrdinalIgnoreCase);
        // The local tip is exactly what the pull request merged: nothing local can be lost, whatever the upstream says
        // (GitHub deletes the head branch after a merge, the fetch prunes it, and the branch then has no upstream).
        var mergedAtHead = merged
            && r.MergedPullRequestHeadSha is { Length: > 0 } mergedHead
            && string.Equals(r.HeadCommit, mergedHead, StringComparison.OrdinalIgnoreCase);
        var ahead = r.AheadOfDefaultIfKnown;
        var upstream = r.HasUpstreamIfKnown;
        var risks = new List<string>();
        if (ahead is null && !mergedAtHead)
            risks.Add("the commits beyond the default branch are not known");
        else if (ahead > 0 && !merged)
        {
            risks.Add(pullRequestRefreshFailed
                ? $"{ahead} commits not on the default branch, and the pull request state could not be read"
                : string.Equals(r.PullRequestState, "closed", StringComparison.OrdinalIgnoreCase)
                    ? $"{ahead} commits not on the default branch; the pull request was closed without a merge"
                    : $"{ahead} commits not on the default branch and no merged pull request");
        }

        // Commits beyond the default branch (or not known) that are not the merged tip must at least be pushed.
        if (!mergedAtHead && ahead != 0)
        {
            if (upstream is null)
                risks.Add("whether the branch has an upstream is not known");
            else if (upstream == false)
                risks.Add("the branch has no upstream, so its commits may exist only here");
            else if (r.OutgoingCommits is null)
                risks.Add("the number of unpushed commits is not known");
            else if (r.OutgoingCommits > 0)
                risks.Add($"{r.OutgoingCommits} unpushed commits");
        }

        if (r.UncommittedChangedFileCount > 0)
            risks.Add($"{r.UncommittedChangedFileCount} files with uncommitted changes");

        var wantsRemoteDelete = deleteRemoteBranches && upstream == true;
        // The remote branch goes with the local one, as the dialog does. Without review only when it holds nothing to
        // lose: every commit on it was pulled, so it is on a local tip that is merged at its head or has nothing beyond
        // the default branch. A remote branch that holds (or may hold) other commits makes the return need review, and
        // the approval then covers the remote delete.
        if (wantsRemoteDelete)
        {
            if (r.IncomingCommits is null)
                risks.Add("whether the remote branch holds commits that were not pulled is not known");
            else if (r.IncomingCommits > 0)
                risks.Add($"the remote branch has {r.IncomingCommits} commits that were not pulled");
            if (merged && !mergedAtHead && ahead != 0)
                risks.Add("the remote branch holds commits that are not the merged pull request's");
        }

        if (risks.Count > 0)
        {
            if (wantsRemoteDelete && !merged)
                risks.Add("the remote branch would be deleted without a merged pull request");
            // Run only with a person's approval, and then as reviewed: force, and the remote branch when asked.
            return new Entry(r, Kind.NeedsReview, merged, wantsRemoteDelete, Force: true, risks);
        }

        // Safe. Force only for a merged pull request; a branch with nothing beyond the default branch is deleted
        // without force, so git itself keeps it when the stored count was out of date. The remote branch goes too
        // unless deleteRemoteBranches is false; the checks above found nothing on it to lose.
        return new Entry(r, Kind.Safe, merged, wantsRemoteDelete, Force: merged, []);
    }

    /// <summary>What the approval is for: the Workspace, the remote choice and exactly the repositories reviewed.</summary>
    public static string ArgumentsFingerprint(McpContextRef context, bool deleteRemoteBranches, IEnumerable<Entry> review) =>
        McpApprovalGate.Hash([Intent.Intent, context.Workspace.WorkspaceId, context.ContextId, deleteRemoteBranches,
            .. review.Select(e => e.Repository.RepositoryId).OrderBy(id => id).Cast<object?>()]);

    /// <summary>Every fact of the reviewed repositories that decides whether commits could be lost.</summary>
    public static string EvidenceFingerprint(IEnumerable<Entry> review) => McpApprovalGate.Hash(
        [.. review.OrderBy(e => e.Repository.RepositoryId).Select(e => (object?)string.Join("|",
            e.Repository.RepositoryId, e.Repository.CurrentBranch, e.Repository.HeadCommit, e.Repository.AheadOfDefaultIfKnown,
            e.Repository.OutgoingCommits, e.Repository.IncomingCommits, e.Repository.HasUpstreamIfKnown, e.Repository.PullRequestNumber,
            e.Repository.PullRequestState, e.Repository.MergedPullRequestHeadSha, e.Repository.UncommittedChangedFileCount, e.DeleteRemote))]);

    public static OperationScope ScopeOf(McpContextRef context) => OperationScope.Structural(context.Workspace.WorkspaceId);

    /// <summary>"1 repository" or "3 repositories".</summary>
    public static string Repositories(int count) => count == 1 ? "1 repository" : $"{count} repositories";

    /// <summary>What the person approves: the repositories whose return could lose commits, why, and what is deleted.</summary>
    public static string ReviewSummary(McpContextRef context, IReadOnlyList<Entry> review)
    {
        var remoteDeletes = review.Where(e => e.DeleteRemote).Select(e => e.Repository.RepositoryName).ToList();
        return $"Return {Repositories(review.Count)} of {context.Workspace.Name} to the default branch and delete their branches, though commits could be lost: "
            + string.Join("; ", review.Select(e => $"{e.Repository.RepositoryName} ({e.Repository.CurrentBranch}): {string.Join(", ", e.Risks)}"))
            + (remoteDeletes.Count > 0 ? $". The remote branch is deleted too in: {string.Join(", ", remoteDeletes)}." : ". Remote branches are kept.");
    }

    /// <summary>Runs the returns, one call per remote and force choice. Force only where <see cref="Entry.Force"/> says so.</summary>
    public static async Task<List<OperationTargetResult>> ExecuteAsync(
        IWorkspaceSyncOperations sync, McpContextRef context, IReadOnlyList<Entry> run, IProgress<OperationProgress> progress, CancellationToken cancellationToken) =>
        [.. (await ExecuteAsync(sync, context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), run, progress, cancellationToken)).Select(r => r.Result)];

    /// <summary>
    /// The same returns for a caller that has no <see cref="McpContextRef"/> (the merge run run, which already holds
    /// the Workspace's structural lock), with each result keyed by repository id.
    /// </summary>
    public static async Task<List<(int RepositoryId, OperationTargetResult Result)>> ExecuteAsync(
        IWorkspaceSyncOperations sync, int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyList<Entry> run, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var targets = new List<(int RepositoryId, OperationTargetResult Result)>();
        foreach (var group in run.GroupBy(e => (e.DeleteRemote, e.Force)).OrderBy(g => g.Key.DeleteRemote).ThenBy(g => g.Key.Force))
        {
            var entries = group.ToList();
            var result = await sync.ExecuteReturnToDefaultAsync(
                workspaceId,
                contextId,
                entries.Select(e => e.Repository.RepositoryId).ToList(),
                new ReturnToDefaultOptions(DeleteRemoteBranch: group.Key.DeleteRemote, AllowForceDeleteLocalBranch: group.Key.Force, CloseOpenPullRequest: false),
                progress,
                cancellationToken);
            var errors = result.RepoErrors ?? new Dictionary<int, string>();
            var skipped = result.Skipped.ToDictionary(s => s.RepositoryId);
            var warnings = result.RepoWarnings ?? new Dictionary<int, string>();
            foreach (var e in entries)
            {
                var name = e.Repository.RepositoryName;
                var id = e.Repository.RepositoryId;
                if (errors.TryGetValue(id, out var error))
                    targets.Add((id, new OperationTargetResult(name, OperationOutcomeStatus.Failed, error)));
                else if (skipped.TryGetValue(id, out var skip))
                    targets.Add((id, new OperationTargetResult(name, OperationOutcomeStatus.Skipped, skip.Message)));
                else if (!result.Success && errors.Count == 0)
                    targets.Add((id, new OperationTargetResult(name, OperationOutcomeStatus.Failed, result.Error ?? "Return to default failed.")));
                else
                {
                    var warning = warnings.GetValueOrDefault(id);
                    var kept = !e.DeleteRemote && e.Repository.HasUpstream ? " The remote branch was kept." : "";
                    targets.Add((id, new OperationTargetResult(name, OperationOutcomeStatus.Succeeded,
                        (warning ?? $"On {e.Repository.DefaultBranch ?? "the default branch"}; branch {e.Repository.CurrentBranch} deleted locally.") + kept)));
                }
            }
        }

        return targets;
    }
}

/// <summary>
/// <c>gm_return_to_default</c>: returns the selected Workspace repositories to their default branch. The analysis is read
/// inside the admitted work. Safe repositories run without approval. A repository that needs review is left untouched and
/// reported Blocked, and the same call requests a person's review of exactly those repositories and facts (when the client
/// may ask for destructive work); a call with that <c>approvalId</c> waits for the decision, reads everything again, also what
/// the client may do and whether the Workspace is still open to agents, and returns them. A change since the review runs
/// nothing at all.
/// </summary>
public sealed class ReturnToDefaultTool(
    McpWorkspaceAccess access,
    McpOperations operations,
    OperationApprovalStore approvals,
    IServiceScopeFactory scopeFactory,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkerBridge worker,
    McpGrantStore grants,
    McpCallWait callWait) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_return_to_default",
        "Return to default",
        "Return Workspace repositories to default and delete the old branch, locally and (as the dialog does) on the remote, instead of git checkout and branch -D. Safe ones (no commit can be lost) run at once; for the others it asks a person and names an approvalId: call again with the same selection and that id.",
        McpSchema.Object([.. McpReturnToDefault.SelectionArguments, McpApprovalGate.ApprovalId(required: false), McpOperationArguments.IdempotencyKey, McpOperationArguments.WaitMs]),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        Destructive: true,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpReturnToDefault.ResolveAsync(access, call, cancellationToken);
        if (refusal is not null)
            return refusal;
        var approvalId = call.Arguments.StringOrNull("approvalId");
        if (approvalId is not null)
        {
            if (await RefuseWithoutReviewPermissionAsync(call, cancellationToken) is { } notAllowed)
                return notAllowed;
            if (await McpApprovalGate.RefuseUnlessApprovedAsync(
                    approvals, callWait, operations, access, call, approvalId, McpReturnToDefault.Intent.Intent, cancellationToken) is { } notApproved)
                return notApproved;

            // Again: the person can have taken half an hour, and closed the Workspace or reduced the client meanwhile.
            (context, refusal) = await McpReturnToDefault.ResolveAsync(access, call, cancellationToken);
            if (refusal is not null)
                return refusal;
            if (await RefuseWithoutReviewPermissionAsync(call, cancellationToken) is { } takenAway)
                return takenAway;
        }

        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var deleteRemote = McpReturnToDefault.RemoteChoice(call);
        var ids = await McpReturnToDefault.SelectAsync(dbContextFactory, context!, call.Arguments, cancellationToken);
        var scope = McpReturnToDefault.ScopeOf(context!);
        OperationId? own = null;
        var result = await operations.StartAsync(McpMutationStarts.Start(call, McpReturnToDefault.Intent, scope, context,
            approvalId is null ? McpCapabilities.LocalMutation : McpCapabilities.LocalMutation | McpCapabilities.Destructive, ownApproval: approvalId is not null), async (op, ct) =>
        {
            own = op.Id;
            if (ids.Count == 0)
                return OperationReportNoChange();

            await using var services = scopeFactory.CreateAsyncScope();
            var sync = services.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>();
            var progress = op.ToOperationProgress();
            var plan = await sync.AnalyzeReturnToDefaultAsync(context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), ids, progress, ct);
            if (plan.AnalysisFailed)
                return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, (plan.AnalysisError ?? "The repositories could not be read.") + " Nothing was returned.");

            var entries = McpReturnToDefault.Classify(plan, deleteRemote);
            var review = entries.Where(e => e.Kind == McpReturnToDefault.Kind.NeedsReview).ToList();
            var run = entries.Where(e => e.Kind == McpReturnToDefault.Kind.Safe).ToList();
            var targets = new List<OperationTargetResult>();
            if (approvalId is not null)
            {
                // Used only against facts read again now: a change since the review runs nothing, safe ones included.
                var use = await approvals.TryUseAsync(approvalId, call.Caller.GrantId, McpReturnToDefault.Intent.Intent, scope,
                    McpReturnToDefault.ArgumentsFingerprint(context, deleteRemote, review), McpReturnToDefault.EvidenceFingerprint(review), op.Id, ct);
                if (use == ApprovalUseResult.NotFound)
                {
                    return new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
                        "ChangedSinceReview: the repositories that need review are not the ones the person approved. Nothing was done. " + McpApprovalGate.AskAnew);
                }

                if (McpApprovalGate.BlockedUnlessGranted(use) is { } blocked)
                    return blocked;
                run.AddRange(review);
            }
            else
            {
                targets.AddRange(review.Select(e => new OperationTargetResult(e.Repository.RepositoryName, OperationOutcomeStatus.Blocked,
                    "Needs a person's review: " + string.Join(", ", e.Risks) + ". Left untouched.")));
            }

            targets.AddRange(entries.Where(e => e.Kind == McpReturnToDefault.Kind.Skipped).Select(e => new OperationTargetResult(
                e.Repository.RepositoryName, OperationOutcomeStatus.Skipped, e.Repository.IsReference ? "Read only; left untouched." : "On a tag; left untouched.")));
            if (run.Count > 0)
                targets.AddRange(await McpReturnToDefault.ExecuteAsync(sync, context, run, progress, ct));

            var returned = targets.Count(t => t.Status == OperationOutcomeStatus.Succeeded);
            var failed = targets.Count(t => t.Status == OperationOutcomeStatus.Failed);
            var waiting = targets.Count(t => t.Status == OperationOutcomeStatus.Blocked);
            if (run.Count == 0 && waiting == 0)
                return new OperationOutcomeReport(OperationOutcomeStatus.NoOp, "Every selected repository is already on its default branch or left out.", targets);

            var status = failed == 0 && waiting == 0 ? OperationOutcomeStatus.Succeeded
                : returned == 0 && waiting > 0 && failed == 0 ? OperationOutcomeStatus.Blocked
                : returned == 0 ? OperationOutcomeStatus.Failed
                : OperationOutcomeStatus.Partial;
            OperationReportDetail? detail = null;
            var message = $"Returned {McpReturnToDefault.Repositories(returned)} to the default branch; {failed} failed.";
            if (waiting > 0)
            {
                message += $" {waiting} {(waiting == 1 ? "needs" : "need")} a person's review and {(waiting == 1 ? "was" : "were")} left untouched.";
                if (await RequestReviewAsync(call, context, scope, deleteRemote, review, ct) is { } requested)
                {
                    message += $" The review was requested: ask the user to approve it in GrayMoon, on the Agents page, do other work, then call gm_return_to_default with the same selection and approvalId {requested}; it waits for the decision.";
                    // Not ask_user, which the outcome alone gives: that ends the agent's turn, and no open call could wake it.
                    detail = new OperationReportDetail(NextAction: McpResult.Name(McpNextAction.Wait));
                }
                else
                {
                    message += " This client may not request that review: ask the user to return them in GrayMoon.";
                }
            }

            return new OperationOutcomeReport(status, message, targets) { Detail = detail };
        }, cancellationToken);
        return approvalId is null
            ? result
            : await McpApprovalGate.UsedByAnotherAsync(approvals, callWait, operations, access, call, approvalId, () => own, cancellationToken) ?? result;
    }

    /// <summary>The refusal of a client that may not return reviewed repositories, by the grant as it is now, not as the call came with it.</summary>
    private async Task<CallToolResult?> RefuseWithoutReviewPermissionAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        if (await grants.GetActiveAsync(call.Caller.GrantId, cancellationToken) is not { } grant)
            return McpCallWait.AccessRemoved();
        if (grant.Has(McpCapabilities.Destructive))
            return null;
        var missing = McpCapabilityPresets.MissingFor(grant, McpCapabilities.Destructive);
        return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser,
            McpCapabilityPresets.MissingMessageOfListedTool("Returning repositories that need review", missing), new { missing });
    }

    /// <summary>Requests the person's review of the repositories left untouched. The approval id, or null when the client may not ask.</summary>
    private async Task<string?> RequestReviewAsync(
        McpToolCall call, McpContextRef context, OperationScope scope, bool deleteRemote, IReadOnlyList<McpReturnToDefault.Entry> review, CancellationToken cancellationToken)
    {
        if (await grants.GetActiveAsync(call.Caller.GrantId, cancellationToken) is not { } grant || !grant.Has(McpCapabilities.Destructive))
            return null;
        var approval = await approvals.RequestAsync(
            call.Caller.GrantId, McpReturnToDefault.Intent.Intent, scope,
            McpReturnToDefault.ArgumentsFingerprint(context, deleteRemote, review), McpReturnToDefault.EvidenceFingerprint(review),
            McpReturnToDefault.ReviewSummary(context, review), cancellationToken);
        return approval.ApprovalId;
    }

    private static OperationOutcomeReport OperationReportNoChange() =>
        OperationOutcomeReport.NoChange("No selected repository is off its default branch. Nothing was returned.");
}
