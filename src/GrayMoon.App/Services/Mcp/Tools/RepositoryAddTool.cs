using GrayMoon.Application.Operations;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Application.Workspaces;
using GrayMoon.App.Services.WorkspaceManifest;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_repository_add</c>: adds repositories GrayMoon already knows (ids from <c>gm_repository_search</c>) to a
/// Workspace as Source repositories, through the additive locked facade (ADR D13), then keeps the Workspace definition
/// in step as the Repositories dialog does. Never removes a repository and never clones: a refresh clones them.
/// </summary>
public sealed class RepositoryAddTool(McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory) : IMcpTool
{
    public const int MaxRepositories = 20;

    public static OperationDescriptor Intent { get; } = new("repository.add", OperationRisk.Local, Structural: true, "Adding repositories...");

    public McpToolDefinition Definition { get; } = new(
        "gm_repository_add",
        "Add repositories",
        "Add repositories to a workspace by id (from gm_repository_search). Only adds; a repository already in the workspace is reported. Refused while the workspace has Features. Run gm_workspace_refresh afterwards to clone them.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpProperty.IntegerArray("repositoryIds", "Repository ids to add.", maxItems: MaxRepositories, required: true),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        Idempotent: true,
        Deferred: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        // The workspace's own context: membership belongs to the Workspace, never to a Feature.
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds")!;
        if (repositoryIds.Count == 0)
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "Name at least one repository.");

        var workspaceId = context!.Workspace.WorkspaceId;
        return await operations.StartAsync(McpMutationStarts.Start(call, Intent, OperationScope.Structural(workspaceId)), async (_, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceRepositoryOperations>()
                .AddRepositoriesAsync(workspaceId, repositoryIds, ct);
            if (!result.Success)
                return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, result.Refusal!, []);

            var targets = result.Added.Select(id => new OperationTargetResult($"repository {id}", OperationOutcomeStatus.Succeeded, "added"))
                .Concat(result.AlreadyMember.Select(id => new OperationTargetResult($"repository {id}", OperationOutcomeStatus.Skipped, "already in the workspace")))
                .ToList();
            if (result.Added.Count == 0)
                return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, "Every repository was already in the workspace.", targets);

            var definitionError = await scope.ServiceProvider.GetRequiredService<IWorkspaceManifestService>().SyncDefinitionToDiskAsync(workspaceId, ct);
            return definitionError is null
                ? new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, $"Added {result.Added.Count} repositories. Run gm_workspace_refresh to clone them.", targets)
                : new OperationOutcomeReport(OperationOutcomeStatus.Partial,
                    $"Added {result.Added.Count} repositories, but graymoon.json was not updated: {definitionError}", targets);
        }, cancellationToken);
    }
}
