using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Policy;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The shared part of the Git Changes mutation tools. One call names one or many repositories of a context, or none for
/// every repository the Changes page would commit; the whole selection is checked before anything starts (every
/// repository in the context), then one operation with one receipt does the work, several repositories at a time, through
/// <see cref="IWorkspaceGitChangesOperations"/> with the intent descriptor the Git Changes page uses.
/// </summary>
internal static class McpChangesMutation
{
    public const int MaxRepositories = 50;

    private static McpProperty ItemRepositoryId { get; } = McpProperty.Integer("repositoryId", "Repository id.", required: true);

    /// <summary>The arguments of the single-repository form this tool had before; still accepted, no longer listed.</summary>
    public static McpProperty LegacyRepositoryId { get; } = McpProperty.Integer("repositoryId", "Repository id.");

    public static McpProperty CommitSelections { get; } = McpProperty.ObjectArray(
        "repositories",
        "Only these. Omit for every repository with changes.",
        MaxRepositories,
        McpSchema.Object(ItemRepositoryId)
            .AcceptingLegacy(McpProperty.String("message", "Own message; else the shared one.", maxLength: ChangesCommitTool.MaxMessageLength)));

    /// <summary>One repository of a call, as the caller asked for it.</summary>
    public sealed record Selection(McpRepositoryRow Repository, string Message);

    /// <summary>
    /// The items of a call: the <c>repositories</c> array, or the one repository of the earlier form. Null items with no
    /// refusal means the call named none: the caller then takes the Changes page's targets.
    /// </summary>
    public static (IReadOnlyList<McpArguments>? Items, CallToolResult? Refusal) Items(McpArguments arguments)
    {
        var items = arguments.ObjectListOrNull("repositories");
        var legacy = arguments.Has("repositoryId");
        if (items is { Count: > 0 } && legacy)
        {
            return (null, McpResult.Refused("ScopeRequired", McpNextAction.FixArguments,
                "Name the repositories either in the repositories array or with repositoryId, not both."));
        }

        if (items is { Count: 0 })
        {
            return (null, McpResult.Refused("EmptyScope", McpNextAction.FixArguments,
                "repositories is empty. Omit it to commit every repository the Changes page would commit."));
        }

        if (items is null && !legacy)
            return (null, null);

        items ??= [arguments];
        var duplicate = items.GroupBy(i => i.Int("repositoryId")).FirstOrDefault(g => g.Count() > 1);
        return duplicate is null
            ? (items, null)
            : (null, McpResult.Refused("RepositoryRepeated", McpNextAction.FixArguments, $"Repository {duplicate.Key} is named more than once."));
    }

    /// <summary>The rows of the named repositories in the context, or the refusal naming each one that is not in it.</summary>
    public static async Task<(IReadOnlyDictionary<int, McpRepositoryRow>? Rows, CallToolResult? Refusal)> RowsAsync(
        McpContextReads reads, McpContextRef context, IReadOnlyList<int> repositoryIds, CancellationToken cancellationToken)
    {
        var rows = (await reads.LoadAsync(context, repositoryIds.ToList(), cancellationToken)).ToDictionary(r => r.RepositoryId);
        var missing = repositoryIds.Where(id => !rows.ContainsKey(id)).ToList();
        return missing.Count == 0
            ? (rows, null)
            : (null, await reads.RefuseMissingAsync(context, missing, " Nothing was changed.", cancellationToken));
    }

    /// <summary>What a commit of one repository did. <paramref name="Status"/> is Unknown when it may have committed.</summary>
    /// <param name="Sha">The short id for the receipt.</param>
    /// <param name="CommitSha">The full id of the new commit, and <paramref name="ParentSha"/> its one parent, as the Worker read them.</param>
    public sealed record Committed(OperationOutcomeStatus Status, string? Sha, string Message, string? CommitSha = null, string? ParentSha = null);

    /// <summary>
    /// Runs <paramref name="one"/> for the selections inside the one admitted operation, at most
    /// <paramref name="maxParallel"/> at a time, and returns their results in the order of the selections. A cancel starts
    /// no further repository; what was done stays reported as done.
    /// </summary>
    public static async Task<IReadOnlyList<Committed>> RunAsync(
        IOperationContext operation, IReadOnlyList<Selection> selections, int maxParallel, ILogger logger,
        Func<Selection, CancellationToken, Task<Committed>> one, CancellationToken cancellationToken)
    {
        using var free = new SemaphoreSlim(Math.Max(1, maxParallel));
        var done = 0;
        return await Task.WhenAll(selections.Select(async selection =>
        {
            try
            {
                await free.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return NotStarted;
            }

            try
            {
                if (cancellationToken.IsCancellationRequested)
                    return NotStarted;
                return await one(selection, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new Committed(OperationOutcomeStatus.Unknown, null, "Cancelled while it was committing. Read gm_workspace_status for whether the commit was made.");
            }
            catch (Exception ex)
            {
                // One repository's error must not hide what the others committed.
                logger.LogError(ex, "Commit failed for repository {RepositoryName}", selection.Repository.Name);
                return new Committed(OperationOutcomeStatus.Unknown, null, $"{ex.Message} Read gm_workspace_status for whether the commit was made.");
            }
            finally
            {
                free.Release();
                if (selections.Count > 1)
                    operation.ReportProgress($"Committing: {Interlocked.Increment(ref done)} of {selections.Count} repositories...");
            }
        }));
    }

    private static readonly Committed NotStarted = new(OperationOutcomeStatus.Cancelled, null, "Not started: the operation was cancelled.");

    /// <summary>
    /// The report of a commit. A complete success has a summary that says everything: each repository with its commit, and
    /// which ones were left out. <paramref name="leftOut"/> (read only or on a tag) is never counted as done;
    /// <paramref name="notRead"/> are repositories whose changes are not known, so the result is not complete.
    /// </summary>
    /// <param name="pushed">Whether the commits were pushed too; only a push of all of them makes a success.</param>
    public static OperationOutcomeReport Report(
        IReadOnlyList<Selection> selections, IReadOnlyList<Committed> results, IReadOnlyList<OperationTargetResult> notRead,
        IReadOnlyList<OperationTargetResult> leftOut, bool pushed)
    {
        var targets = selections.Select((s, i) => new OperationTargetResult(
            s.Repository.Name, results[i].Status, results[i].Status == OperationOutcomeStatus.Succeeded && !pushed ? results[i].Message + " Not pushed." : results[i].Message)).ToList();
        targets.AddRange(notRead);

        var succeeded = targets.Count(t => t.Status == OperationOutcomeStatus.Succeeded);
        var status = succeeded == targets.Count ? OperationOutcomeStatus.Succeeded
            : targets.Any(t => t.Status == OperationOutcomeStatus.Unknown) ? OperationOutcomeStatus.Unknown
            : targets.All(t => t.Status == OperationOutcomeStatus.Cancelled) ? OperationOutcomeStatus.Cancelled
            : targets.All(t => t.Status == OperationOutcomeStatus.Failed) ? OperationOutcomeStatus.Failed
            : OperationOutcomeStatus.Partial;
        var summary = status == OperationOutcomeStatus.Succeeded
            ? $"{(pushed ? "Committed and pushed" : "Committed")}. {CommitList(selections, results)}.{(pushed ? string.Empty : " Not pushed.")}"
            : targets.Count == 1 ? targets[0].Message ?? "The Worker reported a failure."
            : $"Committing: {succeeded} of {targets.Count} repositories.";
        targets.AddRange(leftOut);
        return new OperationOutcomeReport(status, summary + LeftOutText(leftOut), targets);
    }

    /// <summary>What a summary adds for repositories with changes that GrayMoon does not commit; empty without any.</summary>
    internal static string LeftOutText(IReadOnlyList<OperationTargetResult> leftOut) =>
        leftOut.Count == 0 ? string.Empty : $" Left out with changes (read only or on a tag): {Names(leftOut.Select(t => t.Target).ToList())}.";

    /// <summary>The most repositories a summary names; the receipt of the operation has them all.</summary>
    private const int NamesShown = 20;

    private static string CommitList(IReadOnlyList<Selection> selections, IReadOnlyList<Committed> results) =>
        Names(selections.Select((s, i) => results[i].Sha is { } sha ? $"{s.Repository.Name} {sha}" : s.Repository.Name).ToList());

    private static string Names(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(NamesShown)) + (names.Count > NamesShown ? $" and {names.Count - NamesShown} more" : string.Empty);
}

/// <summary>
/// <c>gm_changes_commit</c>: the Changes page's Commit button for an agent. With no repository list it commits every
/// repository the page would commit (<see cref="WorkspaceCommitModeHelper.IsRepositoryTarget(WorkspaceCommitMode, int, int)"/>;
/// read-only and tag-pinned ones are left out by <see cref="RepositoryOperationPolicy"/>), in the mode the page offers:
/// every change when nothing is staged, else only what is staged (<see cref="WorkspaceCommitModeHelper.ResolveOfferedMode(bool)"/>).
/// <c>stageAll</c> overrides the mode. A repository in conflict does not count for the mode; its commit is refused and named, and the others go on. As the page warns, a commit onto a default branch is refused with ask_user until the
/// caller passes <c>allowDefaultBranch</c>. With <c>push</c> it is the page's "Push committed": in the same operation it pushes
/// exactly the repositories that committed, at once and without a package wait, so one repository needs one call.
/// Which repositories have changes is read from Git in the same call, never taken from what was stored before, and a
/// complete success is answered in one line, so a commit after each finished step stays cheap for the agent.
/// It remembers its commits (<see cref="AgentCommitMark"/>), so the Workspace action card does not ask a person to push them.
/// </summary>
public sealed class ChangesCommitTool(
    McpWorkspaceAccess access, McpContextReads reads, McpLocalScan scan, McpOperations operations, IServiceScopeFactory scopeFactory,
    IOptions<GitChangesOptions> options, ILogger<ChangesCommitTool> logger, IWorkerSyncNotificationBarrier? syncNotifications = null) : IMcpTool
{
    public const int MaxMessageLength = 5000;

    /// <summary>A commit takes seconds: one answer with the result is cheaper than a second call to ask for it.</summary>
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(15);

    public McpToolDefinition Definition { get; } = new(
        "gm_changes_commit",
        "Commit changes",
        "Commit every repository with changes in one call with one message; never call it per repository. Reads local Git itself: no refresh before or after. Commits all changes, or only the staged ones when any are staged. push: true also pushes what it committed; for repositories that use each other's packages use gm_publish instead.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId, McpToolArguments.ContextId, McpChangesMutation.CommitSelections,
            McpProperty.String("message", "One concise message for all.", maxLength: MaxMessageLength),
            McpProperty.Boolean("stageAll", "true: every change; false: only what is staged."),
            McpProperty.Boolean("push", "Only when the user wants it pushed."),
            McpToolArguments.AllowDefaultBranch,
            McpOperationArguments.IdempotencyKey)
            .AcceptingLegacy(McpChangesMutation.LegacyRepositoryId, McpOperationArguments.WaitMs),
        McpCapabilities.Commit,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var explicitStageAll = call.Arguments.BoolOrNull("stageAll");
        var push = call.Arguments.BoolOrNull("push") == true;
        var needed = push ? McpCapabilities.Commit | McpCapabilities.RemotePush : McpCapabilities.Commit;
        var descriptor = push ? CommitAndPush : OperationDescriptors.ChangesCommit;
        var start = McpMutationStarts.Start(call, descriptor, McpMutationStarts.ScopeOf(context!, descriptor), context, needed) with
        {
            Wait = McpOperations.WaitOf(call.Arguments, DefaultWait),
            BriefOnSuccess = true,
        };
        // Before anything is read: after a commit there is nothing left to commit, and a retry must get its receipt.
        if (await operations.ReplayAsync(start, cancellationToken) is { } replay)
            return replay;
        // The whole need at once, so one refusal names all the client has to ask for.
        if (await operations.RefuseUnlessAuthorizedAsync(start, needed, push ? "Committing and pushing" : "Committing", cancellationToken) is { } notAuthorized)
            return notAuthorized;
        if (explicitStageAll == true && await operations.RefuseUnlessAllowedAsync(start, McpCapabilities.LocalMutation, "stageAll",
                () => MissingLocalChanges(call.Caller, "stageAll"), cancellationToken) is { } mayNotStage)
            return mayNotStage;

        if (push && await operations.RefuseUnlessAllowedAsync(start, McpCapabilities.RemotePush, "Pushing the commit",
                () => MissingPush(call.Caller), cancellationToken) is { } mayNotPush)
            return mayNotPush;

        var (items, itemsRefusal) = McpChangesMutation.Items(call.Arguments);
        if (itemsRefusal is not null)
            return itemsRefusal;

        var shared = call.Arguments.StringOrNull("message");
        var isFeature = !context!.IsWorkspace;
        var named = items?.Select(i => i.Int("repositoryId")).ToList();
        if (named is not null && await McpChangesMutation.RowsAsync(reads, context, named, cancellationToken) is { Refusal: { } notInContext })
            return notInContext;

        // An agent commits what it has just written, which the stored state may not know yet.
        var unread = await scan.ReadAsync(context, named, cancellationToken);
        if (unread is null || (named is not null && unread.Count > 0))
        {
            return McpResult.Refused("LocalGitNotRead", scan.UnavailableHint == "start_worker" ? McpNextAction.StartWorker : McpNextAction.Wait,
                "Local Git could not be read now, so it is not known what there is to commit. Nothing was committed. Try again"
                + (named is null ? ", or name the repositories you changed: only those are read then." : "."),
                unread is { Count: > 0 } ? new { repositoryIds = unread.Order() } : null);
        }

        List<McpRepositoryRow> chosen;
        var leftOut = new List<OperationTargetResult>();
        var notRead = new List<OperationTargetResult>();
        WorkspaceCommitMode mode;
        if (items is not null)
        {
            var (rows, missingRows) = await McpChangesMutation.RowsAsync(reads, context, named!, cancellationToken);
            if (missingRows is not null)
                return missingRows;
            chosen = items.Select(i => rows![i.Int("repositoryId")]).ToList();
            mode = ModeOf(explicitStageAll, chosen.Where(r => MayCommit(r, isFeature)));
        }
        else
        {
            // No list: the repositories the Changes page's Commit button commits, in the mode it offers.
            var all = await reads.LoadAsync(context, null, cancellationToken);
            var allowed = all.Where(r => MayCommit(r, isFeature) && !unread.Contains(r.RepositoryId)).ToList();
            notRead.AddRange(all.Where(r => MayCommit(r, isFeature) && unread.Contains(r.RepositoryId)).Select(r => new OperationTargetResult(
                r.Name, OperationOutcomeStatus.Failed, "Local Git could not be read, so it is not known whether it has changes. Nothing was committed here.")));
            mode = ModeOf(explicitStageAll, allowed);
            chosen = allowed.Where(r => IsTarget(mode, r)).ToList();
            leftOut.AddRange(all.Where(r => !MayCommit(r, isFeature) && IsTarget(mode, r)).Select(r => new OperationTargetResult(
                r.Name, OperationOutcomeStatus.Skipped,
                Decide(r, isFeature).Reason == RepositoryOperationReason.OnTag
                    ? "Left out: " + WorkspaceCommitTargetPlanner.OnTagReason + "."
                    : "Left out: " + WorkspaceCommitTargetPlanner.ReferenceReason + ".")));
            if (chosen.Count == 0 && notRead.Count > 0)
            {
                return McpResult.Refused("LocalGitNotRead", McpNextAction.Wait,
                    "No other repository has changes to commit, but local Git could not be read in these. Nothing was committed. Try again.",
                    new { repositories = notRead.Select(t => t.Target) });
            }

            if (chosen.Count == 0)
            {
                return McpResult.Query(McpQueryState.NoMatch, McpCoverage.Complete, new
                {
                    message = "Nothing to commit: no repository of this context that may be committed has changes. Nothing was committed.",
                    leftOut = leftOut.Count > 0 ? leftOut.Select(t => new { repository = t.Target, reason = t.Message }) : null,
                });
            }
        }

        var stageAll = WorkspaceCommitModeHelper.StageAllFirst(mode);
        const string everyChange = "Committing every change (nothing is staged)";
        if (stageAll && await operations.RefuseUnlessAllowedAsync(start, McpCapabilities.LocalMutation, everyChange,
                () => MissingLocalChanges(call.Caller, everyChange), cancellationToken) is { } mayNotStageEvery)
            return mayNotStageEvery;

        var selections = new List<McpChangesMutation.Selection>();
        var itemById = items?.ToDictionary(i => i.Int("repositoryId"));
        foreach (var row in chosen)
        {
            // In the earlier single-repository form the item is the call itself, so its message is the shared one.
            var message = itemById?[row.RepositoryId].StringOrNull("message") ?? shared;
            if (string.IsNullOrWhiteSpace(message))
                return McpResult.Refused("MessageRequired", McpNextAction.FixArguments, $"Repository {row.RepositoryId} has no commit message. Nothing was committed.");
            selections.Add(new McpChangesMutation.Selection(row, message));
        }

        // The page warns before a commit lands on a default branch; here the agent has to ask the user.
        var onDefault = chosen.Where(r => MayCommit(r, isFeature) && IsOnDefaultBranch(r)).ToList();
        if (onDefault.Count > 0 && call.Arguments.BoolOrNull("allowDefaultBranch") != true)
        {
            return McpResult.Refused("DefaultBranchCommits", McpNextAction.AskUser,
                "These repositories are on their default branch: the commit would write directly to it. Ask the user; pass allowDefaultBranch: true only when they agree. Nothing was committed.",
                new { repositories = onDefault.Select(r => new { repositoryId = r.RepositoryId, name = r.Name, branch = r.DefaultBranch }) });
        }

        return await operations.StartAsync(stageAll ? start with { Needed = needed | McpCapabilities.LocalMutation } : start, async (op, ct) =>
        {
            // The marks are decided from the stored state, so the Git events that have arrived are applied first.
            if (syncNotifications is not null)
                await syncNotifications.WaitForPendingAsync(context.Workspace.WorkspaceId, ct);
            await using var workScope = scopeFactory.CreateAsyncScope();
            var stored = await workScope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryLinkListQueryService>().GetAllSnapshotsAsync(
                context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), context.IsWorkspace, ct);
            var changes = workScope.ServiceProvider.GetRequiredService<IWorkspaceGitChangesOperations>();
            var results = await McpChangesMutation.RunAsync(op, selections, options.Value.MaxParallelRepositoryOperations, logger, async (selection, token) =>
            {
                var result = await changes.CommitAsync(
                    context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), selection.Repository.RepositoryId,
                    selection.Message, stageAllFirst: stageAll, token);
                if (!result.Success)
                    return new McpChangesMutation.Committed(OperationOutcomeStatus.Failed, null, result.ErrorMessage ?? result.ErrorCode ?? "The Worker reported a failure.");
                var sha = result.CommitSha is { } full ? full[..Math.Min(12, full.Length)] : null;
                return new McpChangesMutation.Committed(OperationOutcomeStatus.Succeeded, sha, sha is null ? "Committed." : $"Committed {sha}.", result.CommitSha, result.ParentSha);
            }, ct);
            await StoreMarksAsync(workScope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>(), context, stored, selections, results);
            var committed = selections.Where((_, i) => results[i].Status == OperationOutcomeStatus.Succeeded).Select(s => s.Repository.RepositoryId).ToHashSet();
            return push && committed.Count > 0
                ? await PushAsync(op, workScope.ServiceProvider.GetRequiredService<IWorkspacePushOperations>(), context, selections, results, notRead, leftOut, committed, ct)
                : McpChangesMutation.Report(selections, results, notRead, leftOut, pushed: false);
        }, cancellationToken);
    }

    /// <summary>
    /// Stores for each new commit whether the commits to push are all the agent's. Not cancelled with the operation, and a
    /// failure does not change the receipt: the commits exist. A mark that was not stored is not for the new commit, so the
    /// Workspace action card then asks for the push.
    /// </summary>
    private async Task StoreMarksAsync(
        WorkspaceRepositoryStateWriter writer, McpContextRef context, IReadOnlyList<WorkspaceRepositoryLinkListItemDto> stored,
        IReadOnlyList<McpChangesMutation.Selection> selections, IReadOnlyList<McpChangesMutation.Committed> results)
    {
        var rows = stored.ToDictionary(r => r.RepositoryId);
        var marks = new Dictionary<int, AgentCommitMark?>();
        for (var i = 0; i < selections.Count; i++)
        {
            var id = selections[i].Repository.RepositoryId;
            if (results[i].CommitSha is { } commitSha)
                marks[id] = AgentCommitMark.After(rows.GetValueOrDefault(id), commitSha, results[i].ParentSha);
        }

        try
        {
            await writer.WriteAgentCommitMarksAsync(new WorkspaceFeatureContextId(context.ContextId), marks, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The agent commits of context {ContextId} could not be marked; the Workspace action card asks to push them.", context.ContextId);
        }
    }

    /// <summary>
    /// The page's Commit and push, for one context: it takes the context's lock as an agent's push does
    /// (<see cref="McpMutationStarts.ContextPublishScopeReason"/>), so a person can go on in another context.
    /// </summary>
    private static OperationDescriptor CommitAndPush { get; } =
        OperationDescriptors.ChangesCommitAndPush with { Structural = false, ScopeReason = McpMutationStarts.ContextPublishScopeReason };

    /// <summary>
    /// Pushes the repositories that just committed, as the page does with "Push committed": chosen by their commit, not by
    /// the stored state, which does not know the commit yet. A failed push leaves the commit and says so per repository.
    /// </summary>
    private static async Task<OperationOutcomeReport> PushAsync(
        IOperationContext op, IWorkspacePushOperations push, McpContextRef context, IReadOnlyList<McpChangesMutation.Selection> selections,
        IReadOnlyList<McpChangesMutation.Committed> results, IReadOnlyList<OperationTargetResult> notRead, IReadOnlyList<OperationTargetResult> leftOut,
        IReadOnlySet<int> committed, CancellationToken cancellationToken)
    {
        op.ReportProgress($"Pushing {committed.Count} of {selections.Count} repositories...");
        OperationResult result;
        try
        {
            result = await push.PushAsync(
                context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), committed, synchronizedPush: false,
                requiredPackageIds: new HashSet<string>(), op.ToOperationProgress(), cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var made = McpChangesMutation.Report(selections, results, notRead, leftOut, pushed: false);
            return made with
            {
                Status = made.Status == OperationOutcomeStatus.Unknown ? OperationOutcomeStatus.Unknown : OperationOutcomeStatus.Partial,
                Message = "Committed; cancelled while pushing. Read gm_workspace_status for what reached the remote.",
            };
        }
        catch (Exception ex)
        {
            // The commits are made whatever happens to the push: the receipt keeps them and names the failure.
            result = OperationResult.Fail(ex.Message);
        }

        var errors = result.RepoErrors ?? new Dictionary<int, string>();
        var skipped = result.Skipped.ToDictionary(s => s.RepositoryId, s => s.Message);
        var pushed = 0;
        var report = McpChangesMutation.Report(selections, results, notRead, leftOut, pushed: true);
        // The report has one target per selection, in order, and then the repositories that were not read or left out.
        var targets = (report.Targets ?? []).Select((t, i) =>
        {
            if (i >= selections.Count || !committed.Contains(selections[i].Repository.RepositoryId))
                return t;
            var id = selections[i].Repository.RepositoryId;
            var problem = errors.GetValueOrDefault(id) ?? skipped.GetValueOrDefault(id) ?? (result.Success || errors.Count > 0 ? null : result.Error ?? "The push failed.");
            if (problem is not null)
                return t with { Status = OperationOutcomeStatus.Partial, Message = $"{t.Message} Not pushed: {problem}" };
            pushed++;
            return t with { Message = $"{t.Message} Pushed." };
        }).ToList();
        if (pushed == committed.Count && report.Status == OperationOutcomeStatus.Succeeded)
            return report with { Targets = targets };
        var status = pushed == committed.Count || report.Status == OperationOutcomeStatus.Unknown ? report.Status : OperationOutcomeStatus.Partial;
        var summary = selections.Count + notRead.Count == 1
            ? targets[0].Message
            : $"Committed {committed.Count} of {selections.Count + notRead.Count} repositories. Pushed {pushed} of {committed.Count} committed.";
        return new OperationOutcomeReport(status, summary + McpChangesMutation.LeftOutText(leftOut), targets);
    }

    /// <summary>The caller's choice, else the mode the Changes page offers: staged only when any repository has staged files.</summary>
    internal static WorkspaceCommitMode ModeOf(bool? stageAll, IEnumerable<McpRepositoryRow> committable) => stageAll switch
    {
        true => WorkspaceCommitMode.All,
        false => WorkspaceCommitMode.Staged,
        null => WorkspaceCommitModeHelper.ResolveOfferedMode(committable.Any(
            r => r.Changes is { } changes && WorkspaceCommitModeHelper.CountsAsStaged(changes.StagedCount, changes.ConflictCount))),
    };

    internal static bool IsTarget(WorkspaceCommitMode mode, McpRepositoryRow row) =>
        row.Changes is { } changes && WorkspaceCommitModeHelper.IsRepositoryTarget(mode, changes.StagedCount, changes.ChangedCount);

    private static RepositoryOperationDecision Decide(McpRepositoryRow row, bool isFeatureContext) =>
        RepositoryOperationPolicy.Evaluate(RepositoryOperation.CommitGitChanges, RepositoryOperationScope.Bulk, row.ToPolicySubject(isFeatureContext));

    /// <summary>Read only (a reference repository or snapshot) and tag-pinned repositories are never committed.</summary>
    internal static bool MayCommit(McpRepositoryRow row, bool isFeatureContext) => Decide(row, isFeatureContext).IsAllowed;

    private static bool IsOnDefaultBranch(McpRepositoryRow row) =>
        !string.IsNullOrWhiteSpace(row.DefaultBranch)
        && string.Equals(row.State?.BranchName, row.DefaultBranch, StringComparison.Ordinal);

    private static CallToolResult MissingPush(McpCaller caller)
    {
        var missing = McpCapabilityPresets.MissingFor(caller, McpCapabilities.RemotePush);
        return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser, McpCapabilityPresets.MissingMessageOfListedTool("Pushing the commit", missing) + " Nothing was committed.", new { missing });
    }

    private static CallToolResult MissingLocalChanges(McpCaller caller, string what)
    {
        var missing = McpCapabilityPresets.MissingFor(caller, McpCapabilities.LocalMutation);
        return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser, McpCapabilityPresets.MissingMessageOfListedTool(what, missing), new { missing });
    }
}
