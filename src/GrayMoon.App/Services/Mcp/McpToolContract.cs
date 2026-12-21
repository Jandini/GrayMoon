namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The version of the GrayMoon MCP tool contract the agent skills are written against: the <c>gm_</c> tool names, the
/// parameters and result fields a skill tells an agent to use, and the meaning of <c>nextAction</c>. GrayMoon Desktop
/// installs only a skills package (GrayMoon.Skills <c>graymoon-package.json</c>, <c>mcpContract</c>) with this number,
/// and the App tests hold the shipped package to it.
/// <para>
/// Raise it, together with GrayMoon.Skills, when a tool, parameter or field a skill names is renamed or removed, or
/// changes meaning. Adding a tool or an optional parameter keeps it. Skills are guidance, never authorization: the
/// tools enforce every permission whatever the contract says.
/// </para>
/// </summary>
public static class McpToolContract
{
    public const int Version = 1;
}
