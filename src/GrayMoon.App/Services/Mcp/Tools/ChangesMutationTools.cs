using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Policy;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The shared part of the Git Changes mutation tools. One call names one or many repositories of a context, or none for
/// every repository the Changes page would commit; the whole selection is checked before anything starts (every
/// repository in the context), then one operation with one receipt does the work, repository by repository, through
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
        "Only these. Omit for every repository the Changes page would commit.",
        MaxRepositories,
        McpSchema.Object(
            ItemRepositoryId,
            McpProperty.String("message", "Own message; else the shared one.", maxLength: ChangesCommitTool.MaxMessageLength)));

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

    /// <summary>The rows of the named repositories in the context, or the refusal naming every id that is not in it.</summary>
    public static async Task<(IReadOnlyDictionary<int, McpRepositoryRow>? Rows, CallToolResult? Refusal)> RowsAsync(
        McpContextReads reads, McpContextRef context, IReadOnlyList<int> repositoryIds, CancellationToken cancellationToken)
    {
        var rows = (await reads.LoadAsync(context, repositoryIds.ToList(), cancellationToken)).ToDictionary(r => r.RepositoryId);
        var missing = repositoryIds.Where(id => !rows.ContainsKey(id)).ToList();
        return missing.Count == 0
            ? (rows, null)
            : (null, McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments,
                $"Not in this context: {string.Join(", ", missing)}. Nothing was changed.", new { repositoryIds = missing }));
    }

    /// <summary>
    /// Runs <paramref name="one"/> for each selection in turn inside the one admitted operation and reports every
    /// repository on its own. A cancel stops before the next repository; what was done stays reported as done.
    /// <paramref name="leftOut"/> are repositories the call did not run on (read only or on a tag): reported as skipped,
    /// never counted as done.
    /// </summary>
    public static async Task<OperationOutcomeReport> RunAsync(
        IOperationContext operation, IReadOnlyList<Selection> selections, string verb,
        Func<Selection, CancellationToken, Task<(bool Success, string? Message)>> one, CancellationToken cancellationToken,
        IReadOnlyList<OperationTargetResult>? leftOut = null)
    {
        var targets = new List<OperationTargetResult>();
        foreach (var selection in selections)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                targets.Add(new OperationTargetResult(selection.Repository.Name, OperationOutcomeStatus.Cancelled, "Not started: the operation was cancelled."));
                continue;
            }

            if (selections.Count > 1)
                operation.ReportProgress($"{verb} {selection.Repository.Name} ({targets.Count + 1} of {selections.Count})...");
            var (success, message) = await one(selection, cancellationToken);
            targets.Add(new OperationTargetResult(selection.Repository.Name, success ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Failed, message));
        }

        var succeeded = targets.Count(t => t.Status == OperationOutcomeStatus.Succeeded);
        var status = succeeded == targets.Count ? OperationOutcomeStatus.Succeeded
            : targets.All(t => t.Status == OperationOutcomeStatus.Cancelled) ? OperationOutcomeStatus.Cancelled
            : succeeded == 0 && targets.All(t => t.Status == OperationOutcomeStatus.Failed) ? OperationOutcomeStatus.Failed
            : OperationOutcomeStatus.Partial;
        var summary = targets.Count == 1
            ? targets[0].Message ?? (succeeded == 1 ? "Done." : "The Worker reported a failure.")
            : $"{verb}: {succeeded} of {targets.Count} repositories.";
        if (leftOut is { Count: > 0 })
        {
            summary += $" {leftOut.Count} with changes left out (read only or on a tag).";
            targets.AddRange(leftOut);
        }

        return new OperationOutcomeReport(status, summary, targets);
    }
}

/// <summary>
/// <c>gm_changes_commit</c>: the Changes page's Commit button for an agent. With no repository list it commits every
/// repository the page would commit (<see cref="WorkspaceCommitModeHelper.IsRepositoryTarget(WorkspaceCommitMode, int, int)"/>;
/// read-only and tag-pinned ones are left out by <see cref="RepositoryOperationPolicy"/>), in the mode the page offers:
/// every change when nothing is staged, else only what is staged (<see cref="WorkspaceCommitModeHelper.ResolveOfferedMode(bool)"/>).
/// <c>stageAll</c> overrides the mode. As the page warns, a commit onto a default branch is refused with ask_user until the
/// caller passes <c>allowDefaultBranch</c>. With <c>push</c> it is the page's "Push committed": in the same operation it pushes
/// exactly the repositories that committed, at once and without a package wait, so one repository needs one call.
/// </summary>
public sealed class ChangesCommitTool(
    McpWorkspaceAccess access, McpContextReads reads, McpOperations operations, IServiceScopeFactory scopeFactory) : IMcpTool
{
    public const int MaxMessageLength = 5000;

    public McpToolDefinition Definition { get; } = new(
        "gm_changes_commit",
        "Commit changes",
        "Commit a context like the Changes page's Commit, instead of git commit each: every repository with changes (or only those named), all changes when nothing is staged, else what is staged. push: true also pushes what it committed, so do not refresh or push after it; for repositories that use each other's packages commit, then gm_publish. Asks before a default branch. Shared message or one each.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId, McpToolArguments.ContextId, McpChangesMutation.CommitSelections,
            McpProperty.String("message", "Shared commit message.", maxLength: MaxMessageLength),
            McpProperty.Boolean("stageAll", "Overrides the mode: true stages every change first, false commits only what is staged."),
            McpProperty.Boolean("push", "Only when the user wants it pushed: also push the repositories that committed."),
            McpToolArguments.AllowDefaultBranch,
            McpOperationArguments.IdempotencyKey, McpOperationArguments.WaitMs)
            .AcceptingLegacy(McpChangesMutation.LegacyRepositoryId),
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
        var start = McpMutationStarts.Start(call, descriptor, McpMutationStarts.ScopeOf(context!, descriptor), context, needed);
        // The whole need of an opted-in client at once, so one refusal names all it has to ask for.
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
        List<McpRepositoryRow> chosen;
        var leftOut = new List<OperationTargetResult>();
        WorkspaceCommitMode mode;
        if (items is not null)
        {
            var (rows, missingRows) = await McpChangesMutation.RowsAsync(reads, context, items.Select(i => i.Int("repositoryId")).ToList(), cancellationToken);
            if (missingRows is not null)
                return missingRows;
            chosen = items.Select(i => rows![i.Int("repositoryId")]).ToList();
            mode = ModeOf(explicitStageAll, chosen.Where(r => MayCommit(r, isFeature)));
        }
        else
        {
            // No list: the repositories the Changes page's Commit button commits, in the mode it offers.
            var all = await reads.LoadAsync(context, null, cancellationToken);
            var allowed = all.Where(r => MayCommit(r, isFeature)).ToList();
            mode = ModeOf(explicitStageAll, allowed);
            chosen = allowed.Where(r => IsTarget(mode, r)).ToList();
            leftOut.AddRange(all.Where(r => !MayCommit(r, isFeature) && IsTarget(mode, r)).Select(r => new OperationTargetResult(
                r.Name, OperationOutcomeStatus.Skipped,
                Decide(r, isFeature).Reason == RepositoryOperationReason.OnTag
                    ? "Left out: " + WorkspaceCommitTargetPlanner.OnTagReason + "."
                    : "Left out: " + WorkspaceCommitTargetPlanner.ReferenceReason + ".")));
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
            await using var workScope = scopeFactory.CreateAsyncScope();
            var changes = workScope.ServiceProvider.GetRequiredService<IWorkspaceGitChangesOperations>();
            var committed = new HashSet<int>();
            var report = await McpChangesMutation.RunAsync(op, selections, "Committing", async (selection, token) =>
            {
                var result = await changes.CommitAsync(
                    context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), selection.Repository.RepositoryId,
                    selection.Message, stageAllFirst: stageAll, token);
                if (result.Success)
                    committed.Add(selection.Repository.RepositoryId);
                var note = push ? string.Empty : " Not pushed.";
                return result.Success
                    ? (true, result.CommitSha is { } sha ? $"Committed {sha[..Math.Min(12, sha.Length)]}.{note}" : $"Committed.{note}")
                    : (false, result.ErrorMessage ?? result.ErrorCode ?? "The Worker reported a failure.");
            }, ct, leftOut);
            return push && committed.Count > 0
                ? await PushAsync(op, workScope.ServiceProvider.GetRequiredService<IWorkspacePushOperations>(), context, selections, committed, report, ct)
                : report;
        }, cancellationToken);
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
        IReadOnlySet<int> committed, OperationOutcomeReport report, CancellationToken cancellationToken)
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
            return report with
            {
                Status = OperationOutcomeStatus.Partial,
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
        // The report has one target per selection, in order, and then the repositories that were left out.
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
        var status = pushed == committed.Count ? report.Status : OperationOutcomeStatus.Partial;
        var summary = targets.Count == 1 ? targets[0].Message : $"{report.Message} Pushed {pushed} of {committed.Count} committed.";
        return new OperationOutcomeReport(status, summary, targets);
    }

    /// <summary>The caller's choice, else the mode the Changes page offers: staged only when any repository has staged files.</summary>
    internal static WorkspaceCommitMode ModeOf(bool? stageAll, IEnumerable<McpRepositoryRow> committable) => stageAll switch
    {
        true => WorkspaceCommitMode.All,
        false => WorkspaceCommitMode.Staged,
        null => WorkspaceCommitModeHelper.ResolveOfferedMode(committable.Any(r => r.Changes?.StagedCount > 0)),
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
