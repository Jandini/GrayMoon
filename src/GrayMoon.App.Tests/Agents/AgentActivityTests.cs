using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// Regression (2026-12-15): while an AI agent merged levels, the dependency cards ("Push Updated") popped up between its
/// levels and on every page change, and the Repositories grid showed its merges and returns only at a later sync.
/// </summary>
public sealed class AgentActivityTests
{
    private static OperationSnapshot Snapshot(OperationActor actor, int workspaceId, ExecutionState state) =>
        new(OperationId.New(), "merge.run", OperationScope.Structural(workspaceId), actor, state, null, false, null, null, "", 1,
            DateTimeOffset.UnixEpoch, null, []);

    [Fact]
    public void Only_an_unsettled_agent_operation_of_the_Workspace_counts_as_an_agent_at_work()
    {
        var agent = OperationActor.McpGrant(1, "claude");

        Assert.True(AgentActivity.IsAgentWorking([Snapshot(agent, 14, ExecutionState.Running)], 14));
        Assert.False(AgentActivity.IsAgentWorking([Snapshot(agent, 15, ExecutionState.Running)], 14));
        Assert.False(AgentActivity.IsAgentWorking([Snapshot(OperationActor.Human, 14, ExecutionState.Running)], 14));
        Assert.False(AgentActivity.IsAgentWorking([Snapshot(agent, 14, ExecutionState.Settled)], 14));
    }

    [Fact]
    public void The_cards_hide_and_the_grid_follows_while_an_agent_works()
    {
        var panel = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Shared", "WorkspaceActionNotificationPanel.razor"));
        Assert.Contains(".Where(n => !IsAiWorking(n.WorkspaceId))", panel);
        Assert.Contains("Operations.Changed += OnOperationChanged;", panel);
        Assert.Contains("Operations.Changed -= OnOperationChanged;", panel);

        var page = File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "Components", "Pages", "WorkspaceRepositories.razor.cs"));
        Assert.Contains("Operations.Changed += OnOperationChanged;", page);
        Assert.Contains("Operations.Changed -= OnOperationChanged;", page);
    }
}
