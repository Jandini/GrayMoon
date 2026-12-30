using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_feature_repair</c>: the Repair a person starts on the page. It locks the whole Workspace, as Create Feature does, and a
/// call that cannot start is answered without an operation. Rolling back and removing a Feature stay with a person.
/// </summary>
public sealed class FeatureRepairTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_feature_repair",
        "Repair feature",
        "Create missing worktrees of a Feature again, when a call says nextAction repair or its state is needs_repair. Deletes and forces nothing. If it fails again, ask the user; do not repeat.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.Integer("contextId", "Context id of the Feature.", required: true),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var descriptor = McpWorkspaceIntents.FeatureRepair;
        var start = McpMutationStarts.Start(call, descriptor, McpMutationStarts.ScopeOf(context!, descriptor), context, McpCapabilities.LocalMutation);
        // Before the look at the Feature, which the first call has changed.
        if (await operations.ReplayAsync(start, cancellationToken) is { } first)
            return first;

        var contextId = new WorkspaceFeatureContextId(context!.ContextId);
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var refused = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().GetRepairRefusalAsync(contextId, cancellationToken);
            if (refused is not null)
                return McpResult.Refused(refused.Refusal!, NextActionOf(refused.Refusal!), refused.Error!);
        }

        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        return await operations.StartAsync(start, async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var rootFolder = WorkerPath.Normalize(await scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>().GetContextRootAsync(contextId, ct));
            // As in gm_feature_create, the operation does not wait for the CodeGraph build.
            var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>()
                .RepairFeatureAsync(contextId, op.ToOperationProgress(), ct, watchCodeGraphBuild: false);
            return ToReport(result, contextId.Value, rootFolder, ct.IsCancellationRequested);
        }, cancellationToken);
    }

    internal static OperationOutcomeReport ToReport(RepairFeatureResult result, int contextId, string rootFolder, bool isCancelled)
    {
        if (result.Refusal is { } refusal)
        {
            var refused = NextActionOf(refusal);
            return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, result.Error + FeatureAddRepositoriesTool.HowToRepeat(refused))
            {
                Detail = new OperationReportDetail(McpResult.Name(refused), ContextId: contextId),
            };
        }

        var tried = result.Repositories.Where(r => r.Outcome != FeatureRepositoryOperationOutcome.Skipped).ToList();
        var failed = tried.Where(r => r.Outcome == FeatureRepositoryOperationOutcome.Failed).ToList();
        var repaired = tried.Count - failed.Count;
        var isAnyRepaired = repaired > 0 || result.IsFeatureRepaired;
        var isWhole = result.Success && failed.Count == 0;
        var isNothingRepaired = isWhole && !isAnyRepaired;
        var status = isWhole && result.Warning is not null ? OperationOutcomeStatus.Partial
            : isNothingRepaired ? OperationOutcomeStatus.NoOp
            : isWhole && !result.IsRecomputeOwed ? OperationOutcomeStatus.Succeeded
            : isAnyRepaired ? OperationOutcomeStatus.Partial
            : isCancelled ? OperationOutcomeStatus.Cancelled
            : OperationOutcomeStatus.Failed;
        var next = isWhole ? McpNextAction.None
            : failed.Count == 0 ? McpNextAction.AskUser
            : FeatureAddRepositoriesTool.FirstOf(failed.Select(r => FeatureAddRepositoriesTool.NextActionOf(r.NextAction!)).ToHashSet());

        var summary = isNothingRepaired ? "Nothing needed repair." : $"Repaired {repaired} repositories.";
        if (failed.Count > 0)
            summary += $" {failed.Count} failed.";
        else if (!result.Success)
            summary += $" {result.Error}";
        if (result.Success && !isNothingRepaired)
            summary += failed.Count == 0 ? " The Feature is ready." : " The Feature is ready without what failed.";
        if (result.IsRecomputeOwed)
            summary += " The dependency levels are not written yet; the next sync of the Feature writes them.";
        if (result.Warning is not null)
            summary += $" Warning: {result.Warning}";
        summary += next == McpNextAction.AskUser ? " Do not repeat the call: ask the user." : FeatureAddRepositoriesTool.HowToRepeat(next);
        return new OperationOutcomeReport(status, summary, [.. tried.Select(ToTarget)])
        {
            Detail = new OperationReportDetail(McpResult.Name(next), new OperationFeature(rootFolder, result.IsRecomputeOwed ? true : null), contextId),
        };
    }

    private static McpNextAction NextActionOf(string refusal) => FeatureAddRepositoriesTool.NextActionOf(FeatureAdditionAnswers.OfCall(refusal));

    private static OperationTargetResult ToTarget(FeatureRepairRepositoryResult repository) => new(
        repository.RepositoryName,
        repository.Outcome == FeatureRepositoryOperationOutcome.Failed ? OperationOutcomeStatus.Failed : OperationOutcomeStatus.Succeeded,
        repository.Message)
    {
        Detail = new OperationTargetDetail(repository.RepositoryId)
        {
            Folder = repository.Folder,
            Branch = repository.Branch,
            Reason = repository.Reason,
            NextAction = repository.NextAction is { } next ? FeatureAddRepositoriesTool.WireName(next) : null,
        },
    };
}
