using GrayMoon.App.Data;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// Return to Default for AI agents, shared by <c>gm_return_to_default_plan</c> and <c>gm_return_to_default</c>: which
/// repositories of the Workspace context to return (named ones, those on one branch, or every one not on its default
/// branch), and for each whether it is safe to return without a person or needs a person's review.
/// <para>
/// Safe means no commit can be lost: the local tip is the commit a merged pull request merged, or the branch has
/// nothing beyond the default branch, or its pull request is merged and every commit is pushed; there are no
/// uncommitted changes; and when the remote branch goes, it holds nothing that was not pulled or merged. A count that
/// is not known is never read as zero. A safe repository is returned with its local branch deleted (with force only for
/// a merged pull request) and, as the dialog does by default, the remote branch of a merged pull request deleted
/// (kept when <c>deleteRemoteBranches</c> is false or the client may not push). Anything else needs
/// a person's one-time approval of exactly those repositories and facts; without it they are never touched.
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
        McpProperty.Boolean("deleteRemoteBranches", "Delete remote branches too, as the dialog does. Default true; kept without the push permission."),
    ];

    /// <summary>Said in the plan and the receipt when the remote branches stay because this client may not push.</summary>
    public const string RemoteSkippedNote =
        "The remote branches were kept: this client may not push, so the remote step was skipped. Ask the user to delete them in GrayMoon.";

    /// <summary>
    /// Whether the remote branches go, as the Return to Default dialog decides: ticked by default. An explicit
    /// <c>false</c> keeps them; an explicit <c>true</c> without the push permission was refused by
    /// <see cref="ResolveAsync"/>. With the argument left out and no push permission, the local part runs and the
    /// remote step is reported as skipped.
    /// </summary>
    public static (bool DeleteRemote, bool RemoteSkipped) RemoteChoice(McpToolCall call) =>
        call.Arguments.BoolOrNull("deleteRemoteBranches") switch
        {
            false => (false, false),
            true => (true, false),
            null => call.Caller.Has(McpCapabilities.RemotePush) ? (true, false) : (false, true),
        };

    /// <summary>The Workspace context the call names, or the refusal to return.</summary>
    public static async Task<(McpContextRef? Context, CallToolResult? Refusal)> ResolveAsync(McpWorkspaceAccess access, McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return (null, refusal);
        if (!context!.IsWorkspace)
        {
            return (null, McpResult.Refused("NotWorkspace", McpNextAction.FixArguments,
                "Return to Default runs only in the Workspace's main checkouts. A finished Feature is removed with gm_feature_remove_plan instead."));
        }

        if (call.Arguments.IntListOrNull("repositoryIds") is { Count: 0 })
            return (null, McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it for the whole Workspace."));
        if (call.Arguments.StringOrNull("branch") is { } branch && string.IsNullOrWhiteSpace(branch))
            return (null, McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "branch is empty. Omit it for the whole Workspace."));
        if (call.Arguments.BoolOrNull("deleteRemoteBranches") == true && !call.Caller.Has(McpCapabilities.RemotePush))
        {
            return (null, McpResult.Refused("CapabilityRequired", McpNextAction.AskUser,
                McpCapabilityPresets.MissingMessage("Deleting remote branches", McpCapabilityPresets.MissingFor(call.Caller, McpCapabilities.RemotePush)),
                new { missing = McpCapabilityPresets.MissingFor(call.Caller, McpCapabilities.RemotePush) }));
        }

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
        plan.Repositories.Select(r => Classify(r, deleteRemoteBranches, plan.PullRequestRefreshFailed)).ToList();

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
        // Without review the remote branch goes only for a merged pull request: a safe return of an unmerged branch keeps
        // its remote copy, so what that copy holds cannot turn the local return into one that needs review.
        if (wantsRemoteDelete && (merged || risks.Count > 0))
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
        // without force, so git itself keeps it when the stored count was out of date. The remote branch goes only
        // for a merged pull request; otherwise it is kept and the receipt says so.
        return new Entry(r, Kind.Safe, merged, wantsRemoteDelete && merged, Force: merged, []);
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

    public static object Describe(Entry e) => new
    {
        repositoryId = e.Repository.RepositoryId,
        name = e.Repository.RepositoryName,
        branch = e.Repository.CurrentBranch,
        defaultBranch = e.Repository.DefaultBranch,
        status = e.Kind switch
        {
            Kind.AlreadyOnDefault => "already_on_default",
            Kind.Skipped => "skipped",
            Kind.Safe => "safe",
            _ => "needs_review",
        },
        reason = e.Kind == Kind.Skipped ? (e.Repository.IsReference ? "read only" : "on a tag") : null,
        pullRequest = e.Repository.PullRequestNumber,
        pullRequestState = e.Repository.PullRequestState,
        aheadOfDefault = e.Repository.AheadOfDefaultIfKnown is > 0 ? e.Repository.AheadOfDefaultIfKnown : null,
        deletesLocalBranch = e.Kind is Kind.Safe or Kind.NeedsReview ? true : (bool?)null,
        deletesRemoteBranch = e.DeleteRemote ? true : (bool?)null,
        risks = e.Risks.Count > 0 ? e.Risks : null,
    };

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
            var warnings = result.Warnings ?? [];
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
                    var warning = warnings.FirstOrDefault(w => w.Contains(name, StringComparison.OrdinalIgnoreCase));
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
/// <c>gm_return_to_default_plan</c>: fetches and refreshes pull requests for the selected repositories (as the page's
/// Return to Default does), shows which are safe and which need a person's review, and, when some need review and the
/// client may ask for destructive work, requests that review in GrayMoon. Deletes nothing.
/// </summary>
public sealed class ReturnToDefaultPlanTool(
    McpWorkspaceAccess access, IServiceScopeFactory scopeFactory, IDbContextFactory<AppDbContext> dbContextFactory, OperationApprovalStore approvals, IWorkerBridge worker) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_return_to_default_plan",
        "Plan return to default",
        "Fetch and review returning the main checkouts to default (a Feature is removed instead, gm_feature_remove_plan): lists each as safe (no commit can be lost) or needs_review, and requests a person's review of the risky ones. Deletes nothing.",
        McpSchema.Object([.. McpReturnToDefault.SelectionArguments]),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpReturnToDefault.ResolveAsync(access, call, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var (deleteRemote, remoteSkipped) = McpReturnToDefault.RemoteChoice(call);
        var ids = await McpReturnToDefault.SelectAsync(dbContextFactory, context!, call.Arguments, cancellationToken);
        if (ids.Count == 0)
            return McpResult.Query(McpQueryState.NoMatch, McpCoverage.Complete, new { message = "No selected repository is off its default branch. Nothing to return." });

        ReturnToDefaultPlan plan;
        await using (var services = scopeFactory.CreateAsyncScope())
            plan = await services.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>()
                .AnalyzeReturnToDefaultAsync(context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), ids, null, cancellationToken);
        if (plan.AnalysisFailed)
            return McpResult.Refused("AnalysisFailed", McpNextAction.AskUser, plan.AnalysisError ?? "The repositories could not be read. Nothing was requested.");

        var entries = McpReturnToDefault.Classify(plan, deleteRemote);
        var review = entries.Where(e => e.Kind == McpReturnToDefault.Kind.NeedsReview).ToList();
        var safe = entries.Count(e => e.Kind == McpReturnToDefault.Kind.Safe);
        var payload = new
        {
            contextId = context.ContextId,
            safe,
            needsReview = review.Count,
            pullRequestStateUnknown = plan.PullRequestRefreshFailed ? true : (bool?)null,
            repositories = entries.Select(McpReturnToDefault.Describe),
            effects = "Each returned repository checks out its default branch, pulls, and deletes the old branch locally. Its remote branch is deleted too unless deleteRemoteBranches is false, and without review only where the pull request is merged. Pull requests are never closed.",
            remoteStep = remoteSkipped ? McpReturnToDefault.RemoteSkippedNote : null,
        };
        if (review.Count == 0)
        {
            return McpResult.Query(safe == 0 ? McpQueryState.NoMatch : McpQueryState.Matches, McpCoverage.Complete, new
            {
                payload,
                message = safe == 0 ? "Nothing to return." : "Every repository is safe. Call gm_return_to_default with the same selection; no approval is needed.",
            });
        }

        if (!call.Caller.Has(McpCapabilities.Destructive))
        {
            return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new
            {
                payload,
                message = "Some repositories could lose commits and need a person's review, which this client may not request. gm_return_to_default returns only the safe ones; ask the user to return the others in GrayMoon.",
            });
        }

        var summary = $"Return {review.Count} repositories of {context.Workspace.Name} to the default branch and delete their branches, though commits could be lost: "
            + string.Join("; ", review.Select(e => $"{e.Repository.RepositoryName} ({e.Repository.CurrentBranch}): {string.Join(", ", e.Risks)}"));
        var approval = await approvals.RequestAsync(
            call.Caller.GrantId, McpReturnToDefault.Intent.Intent, McpReturnToDefault.ScopeOf(context),
            McpReturnToDefault.ArgumentsFingerprint(context, deleteRemote, review), McpReturnToDefault.EvidenceFingerprint(review), summary, cancellationToken);
        return McpResult.ApprovalRequested(approval.ApprovalId, new
        {
            approval.ApprovalId,
            approval.ExpiresAt,
            payload,
            message = "Ask the user to review and approve this in GrayMoon, on the Agents page. Then call gm_return_to_default with the same selection and the approvalId: it waits for the decision. Without it, gm_return_to_default returns only the safe repositories.",
        });
    }
}

/// <summary>
/// <c>gm_return_to_default</c>: returns the selected Workspace repositories to their default branch. The analysis is read
/// again inside the admitted work. Safe repositories run without approval. A repository that needs review runs only
/// with a person's approval of exactly the facts reviewed; otherwise it is left untouched and reported Blocked. A change
/// since the review runs nothing at all.
/// </summary>
public sealed class ReturnToDefaultTool(
    McpWorkspaceAccess access,
    McpOperations operations,
    OperationApprovalStore approvals,
    IServiceScopeFactory scopeFactory,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkerBridge worker,
    TimeProvider clock,
    McpApprovalWait approvalWait) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_return_to_default",
        "Return to default",
        "Return Workspace repositories to default and delete the old branch, locally and (as the dialog does) on the remote, instead of git checkout and branch -D. Safe ones run without approval; risky ones only with the approvalId from gm_return_to_default_plan.",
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
            if (!call.Caller.Has(McpCapabilities.Destructive))
            {
                var missing = McpCapabilityPresets.MissingFor(call.Caller, McpCapabilities.Destructive);
                return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser,
                    McpCapabilityPresets.MissingMessage("Returning repositories that need review", missing), new { missing });
            }

            if (await McpApprovalGate.RefuseUnlessApprovedAsync(approvals, clock, approvalId, call.Caller, McpReturnToDefault.Intent.Intent, approvalWait.Wait, cancellationToken) is { } notApproved)
                return notApproved;
        }

        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var (deleteRemote, remoteSkipped) = McpReturnToDefault.RemoteChoice(call);
        var ids = await McpReturnToDefault.SelectAsync(dbContextFactory, context!, call.Arguments, cancellationToken);
        var scope = McpReturnToDefault.ScopeOf(context!);
        return await operations.StartAsync(McpMutationStarts.Start(call, McpReturnToDefault.Intent, scope), async (op, ct) =>
        {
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
                    McpReturnToDefault.ArgumentsFingerprint(context, deleteRemote, review), McpReturnToDefault.EvidenceFingerprint(review), ct);
                if (use == ApprovalUseResult.NotFound)
                {
                    return new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
                        "ChangedSinceReview: the repositories that need review are not the ones the person approved. Nothing was done; plan again.");
                }

                if (McpApprovalGate.BlockedUnlessGranted(use) is { } blocked)
                    return blocked;
                run.AddRange(review);
            }
            else
            {
                targets.AddRange(review.Select(e => new OperationTargetResult(e.Repository.RepositoryName, OperationOutcomeStatus.Blocked,
                    "Needs a person's review: " + string.Join(", ", e.Risks) + ". Left untouched; call gm_return_to_default_plan to request the review.")));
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
            var message = $"Returned {returned} repositories to the default branch; {failed} failed."
                + (waiting > 0 ? $" {waiting} need a person's review and were left untouched." : "")
                + (remoteSkipped && run.Any(e => e.Repository.HasUpstream) ? " " + McpReturnToDefault.RemoteSkippedNote : "");
            return new OperationOutcomeReport(status, message, targets);
        }, cancellationToken);
    }

    private static OperationOutcomeReport OperationReportNoChange() =>
        OperationOutcomeReport.NoChange("No selected repository is off its default branch. Nothing was returned.");
}
