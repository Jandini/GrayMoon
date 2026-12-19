using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.Ci;

/// <summary>
/// The provider for <see cref="WorkspaceCiProvider.GitHubActions"/>. A thin adapter over the existing,
/// deliberately GitHub-specific services - <see cref="WorkspaceActionService"/> (fetch, coalesce, persist),
/// <see cref="GitHubActionsService"/> (workflow statuses) and <see cref="GhaWorkflowLiveFeedService"/> (run jobs
/// feed, both resolved per parallel call from their own scope by the push run watch) - so behaviour is exactly what those services did before the boundary existed.
/// </summary>
public sealed class GitHubActionsCiProvider(
    WorkspaceActionService actionService,
    IServiceScopeFactory scopeFactory,
    IOptions<WorkspaceOptions> workspaceOptions,
    ILogger<GitHubActionsCiProvider> logger) : IWorkspaceCiProvider
{
    private readonly GitHubActionsCommitCi _commitCi = new(scopeFactory, logger);

    public WorkspaceCiProvider Kind => WorkspaceCiProvider.GitHubActions;

    public bool IsEnabled => true;

    public Task<IReadOnlyDictionary<int, RepositoryActionsPersistedState>> GetPersistedStatusesAsync(
        int workspaceId,
        WorkspaceFeatureContextId? featureContextId,
        CancellationToken cancellationToken = default)
        => featureContextId is { } contextId
            ? actionService.GetPersistedActionsForWorkspaceContextAsync(workspaceId, contextId.Value, cancellationToken)
            : actionService.GetPersistedActionsForWorkspaceAsync(workspaceId, cancellationToken);

    public Task<IReadOnlyList<ActionStatusInfo>?> RefreshStatusesAsync(
        WorkspaceFeatureContextId? featureContextId,
        int workspaceRepositoryId,
        GitHubRepositoryEntry repository,
        string branch,
        CancellationToken cancellationToken = default)
        => featureContextId is { } contextId
            ? actionService.FetchAndPersistContextAsync(contextId.Value, workspaceRepositoryId, repository, branch, cancellationToken)
            : actionService.FetchAndPersistAsync(workspaceRepositoryId, repository, branch, cancellationToken);

    public Task<CiCommitStatus> ReadCommitStatusAsync(CiCommitQuery query, CancellationToken cancellationToken = default)
        => _commitCi.ReadStatusAsync(query, cancellationToken);

    public Task<IReadOnlyList<CiJobFailure>> ReadFailuresAsync(int repositoryId, string runId, int maxLogs, CancellationToken cancellationToken = default)
        => _commitCi.ReadFailuresAsync(repositoryId, runId, maxLogs, cancellationToken);

    public IPushCiRunWatch CreatePushRunWatch(OverlayCommandTerminalService? overlayTerminal)
        => overlayTerminal == null
            ? NoOpPushCiRunWatch.Instance
            : new GitHubActionsPushRunWatch(scopeFactory, workspaceOptions, overlayTerminal, logger);
}
