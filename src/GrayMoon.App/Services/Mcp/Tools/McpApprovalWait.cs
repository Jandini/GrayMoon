namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// How long an MCP call waits for a person to approve or deny in GrayMoon. Approving only changes a row, and no
/// message goes to the agent, so without a wait the agent ends its turn and never comes back. The wait stays under
/// the shortest tool timeout of the supported clients (60 seconds); a call that times out answers "pending" and the
/// agent calls again. It is not a tool argument: the tool catalog has a size budget and an agent has no reason to
/// choose another value.
/// </summary>
public sealed class McpApprovalWait(TimeSpan wait)
{
    public McpApprovalWait()
        : this(TimeSpan.FromSeconds(45))
    {
    }

    public TimeSpan Wait { get; } = wait;
}
