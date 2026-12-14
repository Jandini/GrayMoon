using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GrayMoon.App.Services.Mcp;

/// <summary>The fixed description of one MCP tool. The SDK never generates a schema or a result for it.</summary>
public sealed record McpToolDefinition(
    string Name,
    string Title,
    string Description,
    McpSchema Input,
    McpCapabilities Capability,
    bool ReadOnly,
    bool Destructive = false,
    bool Idempotent = true,
    bool OpenWorld = false)
{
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
