using System.Collections.Concurrent;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The update mode of <c>gm_publish</c>: the existing Update dependencies of a context, level by level. It rewrites package
/// references and version files and commits each level, as the page does; it never pushes and never restores.
/// Structural, like the REST update: it writes the dependency rows every context reads. As on the page, commits onto a
/// default branch are refused with ask_user until the caller passes <c>allowDefaultBranch</c> after asking the user.
/// </summary>
public sealed class McpDependencyUpdate(McpOperations operations, IServiceScopeFactory scopeFactory)
{
    public static OperationDescriptor Intent { get; } = new("workspace.update", OperationRisk.Local, Structural: true, "Updating dependencies...");

    /// <summary>It commits each level, so it needs the commit permission in the context it updates.</summary>
    public static McpOperationStart StartOf(McpToolCall call, McpContextRef context) =>
        McpMutationStarts.Start(call, Intent, McpMutationStarts.ScopeOf(context, Intent), context, McpCapabilities.Commit);

    public async Task<CallToolResult> RunAsync(McpToolCall call, McpContextRef context, IReadOnlyList<int>? repositoryIds, CancellationToken cancellationToken)
    {
        // The page warns a person before dependency commits land on a default branch (the repositories on their default
        // branch that have an update); here the agent has to ask them, as Update and Push does.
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
        return await operations.StartAsync(StartOf(call, context), async (op, ct) =>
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
                .Concat(McpNonMember.TargetsOf(result))
                .ToList();
            var status = result.Success && repositoryErrors.IsEmpty && levelErrors.IsEmpty ? OperationOutcomeStatus.Succeeded
                : result.SyncedRepoIds.Count > 0 ? OperationOutcomeStatus.Partial
                : OperationOutcomeStatus.Failed;
            return new OperationOutcomeReport(status, $"Updated {result.SyncedRepoIds.Count} repositories; nothing was pushed.", targets);
        }, cancellationToken);
    }
}
