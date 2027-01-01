using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// Triage 2026-12-17, #3: what a person's Repositories page can start while an AI operation runs. Each probe starts the
/// page's own Fetch (the descriptor, scope and key the page uses) through the server's coordinator, as a person does,
/// and reports whether it was admitted. A probe that starts finishes at once.
/// </summary>
internal static class AgentContextLockProbe
{
    /// <summary>Whether a person's Fetch in <paramref name="contextId"/> starts now.</summary>
    public static bool PersonFetchStarts(McpTestServer server, int workspaceId, int contextId, bool isFeatureContext)
    {
        using var tab = Tab(server);
        var handle = tab.StartWorkspaceJob(
            WorkspaceJobKeys.RepositoriesContextKey(workspaceId, contextId, isFeatureContext),
            "Fetching...",
            OperationDescriptors.RepositoriesFetch,
            OperationScope.Context(workspaceId, new WorkspaceFeatureContextId(contextId)),
            (_, _) => Task.CompletedTask);
        return handle.WasStarted;
    }

    /// <summary>Whether a structural start (Create Feature takes this lock) is admitted now.</summary>
    public static bool StructuralStarts(McpTestServer server, int workspaceId)
    {
        var coordinator = server.Services.GetRequiredService<OperationCoordinator>();
        return coordinator.TryStartStructural(workspaceId, "create-feature", WorkspaceJobKeys.RepositoriesOverlayKey(workspaceId), "Creating feature...",
            (_, _) => Task.CompletedTask, out _);
    }

    /// <summary>The AI operation running in the Workspace, once its work has started.</summary>
    public static OperationSnapshot Running(McpTestServer server, int workspaceId) =>
        Assert.Single(server.Services.GetRequiredService<OperationCoordinator>().ListActive(workspaceId));

    /// <summary>Waits until no operation of the Workspace is left, so the server is disposed idle.</summary>
    public static async Task WaitIdleAsync(McpTestServer server, int workspaceId)
    {
        var coordinator = server.Services.GetRequiredService<OperationCoordinator>();
        foreach (var operation in coordinator.Runner.ListActive(workspaceId))
            await operation.WhenCompleted.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static BackgroundJobService Tab(McpTestServer server) =>
        new(server.Services.GetRequiredService<OperationCoordinator>(), new ToastService(), NullLogger<BackgroundJobService>.Instance);
}
