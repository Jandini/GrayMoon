using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// What the UI needs to know about AI agents at work: whether one runs in a Workspace (its pages refresh after it and
/// the dependency cards stay hidden meanwhile). Agents are the MCP origin; a person's and the system's work is not.
/// </summary>
public static class AgentActivity
{
    /// <summary>True when <paramref name="snapshot"/> is an AI agent's operation in <paramref name="workspaceId"/>.</summary>
    public static bool IsAgentOperationIn(OperationSnapshot snapshot, int workspaceId) =>
        snapshot.Actor.Origin == OperationOrigin.Mcp && snapshot.Scope.WorkspaceId == workspaceId;

    /// <summary>True while an AI agent's operation in <paramref name="workspaceId"/> has not settled.</summary>
    public static bool IsAgentWorking(IEnumerable<OperationSnapshot> active, int workspaceId) =>
        active.Any(o => !o.State.IsFinished() && IsAgentOperationIn(o, workspaceId));
}
