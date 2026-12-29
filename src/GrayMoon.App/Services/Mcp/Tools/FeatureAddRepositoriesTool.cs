using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_feature_add_repositories</c>: gives a Feature repositories it does not have. It is an operation of that Feature, so
/// it locks no other context. A call that only names members, and one that cannot start, is answered without an operation.
/// </summary>
public sealed class FeatureAddRepositoriesTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_feature_add_repositories",
        "Add repositories to feature",
        "Add repositories to an existing Feature, each a worktree on its branch; the receipt has folder, branch and base commit. Use when the work needs a repository the Feature does not have; never change it in the main checkouts. A member is left as it is, so a repeat is safe. A parent branch missing on GitHub is published by name, without commits.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.Integer("contextId", "Context id of the Feature.", required: true),
            McpProperty.IntegerArray("repositoryIds", "Repository ids from gm_workspace_status.", required: true, maxItems: 200),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var descriptor = McpWorkspaceIntents.FeatureAddRepositories;
        var start = McpMutationStarts.Start(call, descriptor, McpMutationStarts.ScopeOf(context!, descriptor), context, McpCapabilities.LocalMutation);
        // Before the look at the Feature: what the first call did would now look like nothing to do.
        if (await operations.ReplayAsync(start, cancellationToken) is { } first)
            return first;

        var workspaceId = context!.Workspace.WorkspaceId;
        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds")!;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var answer = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
                .AnswerAdditionWithoutLockAsync(workspaceId, contextId, repositoryIds, cancellationToken);
            if (answer is { Error: { } error })
            {
                var next = NextActionOf(answer.NextAction!);
                return McpResult.Refused(answer.Reason!, next, next == McpNextAction.Repair ? error + HowToRepeat(next) : error);
            }

            if (answer is not null)
                return McpReceipt.WithoutOperation(context, ToReport(answer, isCancelled: false));
        }

        return await operations.StartAsync(start, async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().AddRepositoriesAsync(
                workspaceId, contextId, repositoryIds,
                // As in gm_feature_create: the permission covers the name of the parent branch, and the receipt says what was published.
                publishParentBranches: true, op.ToOperationProgress(), ct);
            return ToReport(result, ct.IsCancellationRequested);
        }, cancellationToken);
    }

    internal static OperationOutcomeReport ToReport(FeatureAdditionResult result, bool isCancelled)
    {
        if (result.Error is { } error)
        {
            var refused = NextActionOf(result.NextAction!);
            return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, error + HowToRepeat(refused)) { Detail = new OperationReportDetail(McpResult.Name(refused)) };
        }

        var added = result.Repositories.Count(r => r.Status == FeatureAdditionStatus.Succeeded);
        var members = result.Repositories.Count(r => r.Status == FeatureAdditionStatus.NoOp);
        var problems = result.Repositories.Where(r => r.Status is FeatureAdditionStatus.Failed or FeatureAdditionStatus.Blocked).ToList();
        var status = problems.Count == 0 && added == 0 ? OperationOutcomeStatus.NoOp
            : problems.Count == 0 && !result.IsRecomputeOwed ? OperationOutcomeStatus.Succeeded
            : added > 0 ? OperationOutcomeStatus.Partial
            : isCancelled ? OperationOutcomeStatus.Cancelled
            : problems.All(p => p.Status == FeatureAdditionStatus.Blocked) ? OperationOutcomeStatus.Blocked
            : OperationOutcomeStatus.Failed;
        var next = FirstOf(problems.Select(p => NextActionOf(p.NextAction!)).ToHashSet());

        var summary = $"Added {added} repositories to the Feature.";
        if (members > 0)
            summary += $" {members} were in it already.";
        if (problems.Count > 0)
            summary += $" {problems.Count} were not added.";
        if (status == OperationOutcomeStatus.Partial)
            summary += " The added repositories can be used now.";
        if (result.IsRecomputeOwed)
            summary += " The dependency levels are not written yet; the next sync of the Feature writes them.";
        return new OperationOutcomeReport(status, summary + HowToRepeat(next), [.. result.Repositories.Select(ToTarget)])
        {
            Detail = new OperationReportDetail(
                McpResult.Name(next),
                result.RootFolder is { } root ? new OperationFeature(root, result.IsRecomputeOwed ? true : null) : null),
        };
    }

    /// <summary>The wire name of one of <see cref="FeatureAdditionNextActions"/>.</summary>
    internal static string WireName(string nextAction) => McpResult.Name(NextActionOf(nextAction));

    /// <summary><see cref="McpNextAction"/> has each of them by the same name.</summary>
    internal static McpNextAction NextActionOf(string nextAction) => Enum.Parse<McpNextAction>(nextAction);

    /// <summary>
    /// What has to come first for the whole call. A push from the main checkouts is a person's decision, so it is one to ask
    /// about; a repeated call comes last, because it does not help the others.
    /// </summary>
    internal static McpNextAction FirstOf(IReadOnlySet<McpNextAction> actions) =>
        actions.Count == 0 ? McpNextAction.None
        : actions.Contains(McpNextAction.AskUser) || actions.Contains(McpNextAction.PushParentBranch) ? McpNextAction.AskUser
        : actions.Contains(McpNextAction.Repair) ? McpNextAction.Repair
        : actions.Contains(McpNextAction.AddRepositories) ? McpNextAction.AddRepositories
        : McpNextAction.RetrySameCall;

    internal static string HowToRepeat(McpNextAction next) => next switch
    {
        McpNextAction.RetrySameCall or McpNextAction.Wait => " Repeat the call with a new idempotencyKey.",
        McpNextAction.Repair => " Call gm_feature_repair with this contextId first. Then repeat the call with a new idempotencyKey.",
        McpNextAction.ListContexts => " Do not repeat the call.",
        _ => string.Empty,
    };

    internal static OperationTargetResult ToTarget(FeatureAdditionRepository repository) => new(
        repository.RepositoryName,
        repository.Status switch
        {
            FeatureAdditionStatus.Succeeded => OperationOutcomeStatus.Succeeded,
            FeatureAdditionStatus.NoOp => OperationOutcomeStatus.NoOp,
            FeatureAdditionStatus.Failed => OperationOutcomeStatus.Failed,
            FeatureAdditionStatus.Blocked => OperationOutcomeStatus.Blocked,
            _ => throw new ArgumentOutOfRangeException(nameof(repository), repository.Status, "The status has no outcome."),
        },
        MessageOf(repository))
    {
        Detail = new OperationTargetDetail(repository.RepositoryId)
        {
            Folder = repository.Folder,
            Branch = repository.Branch,
            ParentBranch = repository.ParentBranch,
            BaseCommit = repository.BaseCommit,
            AddedAutomatically = repository.IsAddedAutomatically ? true : null,
            Reason = repository.Reason,
            NextAction = repository.NextAction is { } next ? WireName(next) : null,
            UsedDefaultBranch = repository.UsedDefaultBranch,
            LocalOnlyCommits = repository.LocalOnlyCommits is > 0 ? repository.LocalOnlyCommits : null,
            PublishedParent = repository.PublishedParent,
            UnpublishedParent = repository.UnpublishedParent,
        },
    };

    private static string? MessageOf(FeatureAdditionRepository repository)
    {
        var parts = new List<string>();
        if (repository.Message is { } message)
            parts.Add(message);
        if (repository.NextAction == FeatureAdditionNextActions.Repair)
            parts.Add("Call gm_feature_repair with this contextId first.");
        if (repository.NextAction == FeatureAdditionNextActions.PushParentBranch)
            parts.Add("Ask the user to have it pushed from the main checkouts, then repeat the call.");
        if (repository.Status == FeatureAdditionStatus.Succeeded)
        {
            if (repository.UsedDefaultBranch is { } reason)
                parts.Add(DescribeParent(reason, repository.ParentBranch));
            if (repository.LocalOnlyCommits is > 0 and var commits)
                parts.Add($"Commits only in the local '{repository.ParentBranch}' are not in the Feature: {commits}.");
            if (repository.UnpublishedParent is { } unpublished)
                parts.Add($"'{unpublished}' is not on origin and stays local, because the repository is archived.");
        }

        if (repository.IsAddedAutomatically)
            parts.Add("Added automatically: its worktree is the folder of the Feature.");
        if (repository.PublishedParent is { } published)
            parts.Add($"Published parent branch '{published}'.");
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    private static string DescribeParent(string reason, string? branch) => reason switch
    {
        FeatureDefaultBranchReasons.NoSuchBranch => $"It starts from its default branch '{branch}', because it does not have the parent branch of the Feature.",
        FeatureDefaultBranchReasons.MembersDiffer => $"It starts from its default branch '{branch}', because the repositories of the Feature have different parent branches.",
        FeatureDefaultBranchReasons.NoParentRecorded => $"It starts from its default branch '{branch}', because no repository of the Feature has a parent branch.",
        FeatureDefaultBranchReasons.CheckedOutBranch => $"It starts from '{branch}', the branch of the main checkout, because it has no origin and no default branch.",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason has no text."),
    };
}
