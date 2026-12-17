using System.Collections.Concurrent;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Workspaces;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_workspace_update</c>: the existing Update dependencies of a context, level by level. It rewrites package
/// references and version files and commits each level, as the page does; it never pushes and never restores.
/// Structural, like the REST update: it writes the dependency rows every context reads. As on the page, commits onto a
/// default branch are refused with ask_user until the caller passes <c>allowDefaultBranch</c> after asking the user.
/// </summary>
public sealed class WorkspaceUpdateTool(
    McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker, IWorkspaceCapabilitiesResolver capabilities) : IMcpTool
{
    public static OperationDescriptor Intent { get; } = new("workspace.update", OperationRisk.Local, Structural: true, "Updating dependencies...");

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_update",
        "Update dependencies",
        "Update dependencies of a context in one operation: GrayMoon walks the dependency levels, rewrites package references and version files and commits each level; asks before a default branch. Never edit versions or order repositories yourself. Never pushes; to publish too, call gm_workspace_update_push instead. .NET Dependency workspaces only.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for every repository that needs an update.", maxItems: 200),
            McpProperty.String("commitMessage", "Commit message. Omit for GrayMoon's default.", maxLength: 5000),
            McpProperty.Boolean("allowDefaultBranch", "True only after the user agreed to the default-branch commits a refusal listed."),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.Commit,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (!(await capabilities.GetAsync(context!.Workspace.WorkspaceId, cancellationToken)).UsesDependencyAwareUpdate)
            return McpResult.Refused("NotSupportedByProfile", McpNextAction.None, "This workspace's profile does not update dependencies.");
        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds");
        if (repositoryIds is { Count: 0 })
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it to update every repository.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        // The page warns a person before dependency commits land on a default branch (the repositories on their default
        // branch that have an update); here the agent has to ask them, as gm_workspace_update_push does.
        IReadOnlyList<UpdateAndPushDefaultBranchTarget> onDefault;
        await using (var reviewScope = scopeFactory.CreateAsyncScope())
        {
            var review = await reviewScope.ServiceProvider.GetRequiredService<IWorkspaceUpdateAndPushOperations>()
                .GetDefaultBranchReviewAsync(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), null, cancellationToken);
            onDefault = review.Targets.Where(t => repositoryIds is null || repositoryIds.Contains(t.RepositoryId)).ToList();
        }

        if (onDefault.Count > 0 && call.Arguments.BoolOrNull("allowDefaultBranch") != true)
        {
            return McpResult.Refused("DefaultBranchCommits", McpNextAction.AskUser,
                "Update would commit dependency updates on the default branch of these repositories. Ask the user; pass allowDefaultBranch: true only when they agree. Nothing was changed.",
                new { repositories = onDefault.Select(t => new { repositoryId = t.RepositoryId, name = t.RepositoryName, branch = t.DefaultBranchName }) });
        }

        var commitMessage = call.Arguments.StringOrNull("commitMessage") is { } m && !string.IsNullOrWhiteSpace(m) ? m : null;
        return await operations.StartAsync(McpMutationStarts.Start(call, Intent, OperationScope.Structural(context.Workspace.WorkspaceId)), async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var update = scope.ServiceProvider.GetRequiredService<IWorkspaceUpdateOperations>();
            var repositoryErrors = new ConcurrentDictionary<int, string>();
            var levelErrors = new ConcurrentDictionary<int, string>();
            var result = await update.UpdateAsync(
                context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), ct,
                op.ToOperationProgress(),
                (id, error) => repositoryErrors[id] = error,
                (level, error) => levelErrors[level] = error,
                repoIdsToUpdate: repositoryIds?.ToHashSet(),
                commitMessage: commitMessage);

            var targets = result.SyncedRepoIds.Order().Select(id => new OperationTargetResult($"repository {id}", OperationOutcomeStatus.Succeeded, "updated"))
                .Concat(repositoryErrors.OrderBy(e => e.Key).Select(e => new OperationTargetResult($"repository {e.Key}", OperationOutcomeStatus.Failed, e.Value)))
                .Concat(levelErrors.OrderBy(e => e.Key).Select(e => new OperationTargetResult($"level {e.Key}", OperationOutcomeStatus.Failed, e.Value)))
                .Concat(result.Skipped.Select(s => new OperationTargetResult(s.RepositoryName, OperationOutcomeStatus.Skipped, s.Message)))
                .ToList();
            var status = result.Success && repositoryErrors.IsEmpty && levelErrors.IsEmpty ? OperationOutcomeStatus.Succeeded
                : result.SyncedRepoIds.Count > 0 ? OperationOutcomeStatus.Partial
                : OperationOutcomeStatus.Failed;
            return new OperationOutcomeReport(status, $"Updated {result.SyncedRepoIds.Count} repositories; nothing was pushed.", targets);
        }, cancellationToken);
    }
}
