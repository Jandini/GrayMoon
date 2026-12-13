using System.Collections.Concurrent;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_workspace_prepare</c>: the existing Prepare Workspace of a context. It fetches the repositories first (the
/// sync-before-prepare gate in the shared orchestrator, so UI, REST and MCP get it alike), creates the branch from the
/// fresh remote base in every selected repository, and with <c>updateDependencies</c> updates and commits. It never
/// pushes: a push goes through <c>gm_push_plan</c> and <c>gm_push_execute</c>. An update commits, so it needs the commit
/// capability. Structural, as the update writes rows every context reads.
/// </summary>
public sealed class WorkspacePrepareTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker) : IMcpTool
{
    public static OperationDescriptor Intent { get; } = new("workspace.prepare", OperationRisk.Local, Structural: true, "Preparing workspace...");

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_prepare",
        "Prepare workspace",
        "Prepare a context for new work in one operation, instead of git fetch and checkout -b each: fetch, then create the branch from the fresh remote base in all or selected repositories; optionally update dependencies and commit. Works in the checkouts of that context; isolated worktrees are gm_feature_create. Never pushes.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.String("branchName", "The new branch.", required: true, maxLength: 250),
            McpProperty.String("baseBranch", "Base branch. Omit for the default branch of each repository.", maxLength: 250),
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for every repository of the context.", maxItems: 200),
            McpProperty.Boolean("updateDependencies", "Also update dependencies and commit (needs the commit permission)."),
            McpProperty.String("commitMessage", "Commit message of the update; omit for the default.", maxLength: 5000),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var branchName = call.Arguments.StringOrNull("branchName")!.Trim();
        if (branchName.Length == 0 || branchName.StartsWith('-'))
            return McpResult.Refused("BranchNameInvalid", McpNextAction.FixArguments, "The branch name is empty or not a branch name.");
        var update = call.Arguments.BoolOrNull("updateDependencies") == true;
        if (update && !call.Caller.Has(McpCapabilities.Commit))
            return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser, McpCapabilityPresets.MissingMessage("updateDependencies", ["commit"]), new { missing = new[] { "commit" } });
        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds");
        if (repositoryIds is { Count: 0 })
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it for every repository.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var baseBranch = call.Arguments.StringOrNull("baseBranch")?.Trim() is { Length: > 0 } b ? b : "__default__";
        var commitMessage = call.Arguments.StringOrNull("commitMessage") is { } m && !string.IsNullOrWhiteSpace(m) ? m : null;
        return await operations.StartAsync(McpMutationStarts.Start(call, Intent, OperationScope.Structural(context!.Workspace.WorkspaceId)), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repositoryErrors = new ConcurrentDictionary<int, string>();
            var levelErrors = new ConcurrentDictionary<int, string>();
            var result = await scope.ServiceProvider.GetRequiredService<IWorkspacePreparationOperations>().PrepareAsync(
                context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), branchName, baseBranch,
                repositoryIds?.ToHashSet(), updateDependencies: update, pushChanges: false, restorePackages: false, commitMessage,
                new SynchronousOperationProgress(p => op.ReportProgress(p.Message)),
                (id, error) => repositoryErrors[id] = error,
                (level, error) => levelErrors[level] = error,
                ct);
            return ToReport(result, repositoryErrors, levelErrors, branchName);
        }, cancellationToken);
    }

    internal static OperationOutcomeReport ToReport(
        PrepareWorkspaceResult result, IReadOnlyDictionary<int, string> repositoryErrors, IReadOnlyDictionary<int, string> levelErrors, string branchName)
    {
        var targets = repositoryErrors.OrderBy(e => e.Key)
            .Select(e => new OperationTargetResult($"repository {e.Key}", OperationOutcomeStatus.Failed, e.Value))
            .Concat(result.BranchSkipped.Select(s => new OperationTargetResult(s.RepositoryName, OperationOutcomeStatus.Skipped, s.Message)))
            .Concat(result.BranchAlreadyExisted.Select(n => new OperationTargetResult(n, OperationOutcomeStatus.Succeeded, $"{branchName} already existed and was checked out as it is.")))
            .ToList();
        var stop = levelErrors.TryGetValue(0, out var level) ? level : null;
        if (!result.BranchesCreated)
            return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, stop ?? "No branch was created.", targets);
        if (result.Update is { Success: false })
            return new OperationOutcomeReport(OperationOutcomeStatus.Partial, $"{branchName} was created, but the dependency update failed. Nothing was pushed.", targets);
        return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded,
            result.Update is null ? $"{branchName} was created from the fetched base. Nothing was pushed." : $"{branchName} was created and the dependencies were updated and committed. Nothing was pushed.",
            targets);
    }
}
