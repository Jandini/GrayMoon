using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GrayMoon.App.Services.Mcp;

/// <summary>The fixed description of one MCP tool. The SDK never generates a schema or a result for it.</summary>
/// <param name="OptedInOnly">Only for a client a person allowed more in one Feature at a time (<see cref="McpCaller.IsOptedIn"/>).</param>
public sealed record McpToolDefinition(
    string Name,
    string Title,
    string Description,
    McpSchema Input,
    McpCapabilities Capability,
    bool ReadOnly,
    bool Destructive = false,
    bool Idempotent = true,
    bool OpenWorld = false,
    bool OptedInOnly = false)
{
    /// <summary>
    /// Whether the tool is listed for this grant and may be called: it needs its capability in the grant's ceiling, and
    /// with <see cref="OptedInOnly"/> also a ceiling above the base. A tool listed because of the ceiling still refuses a
    /// call that needs more than the client may do in that context now.
    /// </summary>
    public bool IsAvailableTo(McpCaller caller) =>
        (caller.Ceiling & Capability) == Capability && (!OptedInOnly || caller.IsOptedIn);

    public Tool ToProtocol() => new()
    {
        Name = Name,
        Title = Title,
        Description = Description,
        InputSchema = Input.Json,
        // The title is the tool's own (protocol 2025-06-18, the floor); annotations.title would repeat it.
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = ReadOnly,
            DestructiveHint = Destructive,
            IdempotentHint = Idempotent,
            OpenWorldHint = OpenWorld,
        },
    };
}

/// <summary>One call of a tool, after the grant was checked and the arguments were validated against its schema.</summary>
public sealed record McpToolCall(McpCaller Caller, McpArguments Arguments, McpServer Server, ProgressToken? ProgressToken);

/// <summary>
/// A GrayMoon MCP tool. Implementations are scoped (one per request) and registered in <see cref="McpToolCatalog"/>'s
/// fixed order. A handler returns <see cref="McpResult"/> results; it throws only for a protocol error.
/// </summary>
public interface IMcpTool
{
    McpToolDefinition Definition { get; }

    Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken);
}
