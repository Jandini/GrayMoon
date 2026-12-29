namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The version of the GrayMoon MCP tool contract: the <c>gm_</c> tool names, their parameters, the result fields a guide
/// tells an agent to use, and the meaning of <c>nextAction</c>. <c>gm_workspace_status</c> reports it as
/// <c>mcpContract</c>, so an agent with a plugin written for another version (GrayMoon.Skills) can tell the user which
/// side to update. GrayMoon knows no plugin and needs none.
/// <para>
/// Raise it when a tool, parameter or such a field is renamed or removed, or changes meaning. Adding a tool, an optional
/// parameter or a field keeps it. <c>McpToolContractTests</c> notices a changed
/// tool or parameter name; a changed result field or meaning is for the author to notice. The version
/// informs; it authorizes nothing: the tools enforce every permission whatever a client was told.
/// </para>
/// <para>
/// Version 2: a Feature no longer always has every repository. An agent chooses them, adds what is missing and repairs a
/// Feature itself, and a refusal or a receipt can say so in <c>nextAction</c>.
/// </para>
/// </summary>
public static class McpToolContract
{
    public const int Version = 2;
}
