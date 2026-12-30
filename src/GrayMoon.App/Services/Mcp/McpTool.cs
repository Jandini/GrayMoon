using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GrayMoon.App.Services.Mcp;

/// <summary>The fixed description of one MCP tool. The SDK never generates a schema or a result for it.</summary>
/// <param name="OptedInOnly">Only for a client a person allowed more in one Feature at a time (<see cref="McpCaller.IsOptedIn"/>).</param>
/// <param name="ActionsWithoutOptIn">
/// The values of the <c>action</c> argument an <paramref name="OptedInOnly"/> tool still answers for a client that is not
/// opted in (any more). The tool stays unlisted for it.
/// </param>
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
    bool OptedInOnly = false,
    IReadOnlyList<string>? ActionsWithoutOptIn = null)
{
    /// <summary>
    /// Whether the tool is listed for this grant and all its actions may be called: it needs its capability in the grant's
    /// ceiling, and with <see cref="OptedInOnly"/> also a ceiling above the base. A tool listed because of the ceiling still
    /// refuses a call that needs more than the client may do in that context now. A tool that is not listed may still answer
    /// some calls: see <see cref="IsCallableBy"/>.
    /// </summary>
    public bool IsAvailableTo(McpCaller caller) =>
        (caller.Ceiling & Capability) == Capability && (!OptedInOnly || caller.IsOptedIn);

    /// <summary>
    /// Whether a call may run: the tool is available to the grant, or the call is one of <see cref="ActionsWithoutOptIn"/>.
    /// Asked before the arguments are validated.
    /// </summary>
    public bool IsCallableBy(McpCaller caller, IDictionary<string, JsonElement>? arguments) =>
        IsAvailableTo(caller)
        || (OptedInOnly && caller.Has(Capability) && ActionsWithoutOptIn is { } actions
            && arguments?.TryGetValue("action", out var action) == true && action.ValueKind == JsonValueKind.String && actions.Contains(action.GetString()!));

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
/// <param name="StartedAt">When GrayMoon got the call: every wait of the call counts from here (<see cref="McpCallWait"/>).</param>
public sealed record McpToolCall(McpCaller Caller, McpArguments Arguments, McpServer Server, ProgressToken? ProgressToken, DateTimeOffset StartedAt);

/// <summary>
/// A GrayMoon MCP tool. Implementations are scoped (one per request) and registered in <see cref="McpToolCatalog"/>'s
/// fixed order. A handler returns <see cref="McpResult"/> results; it throws only for a protocol error.
/// </summary>
public interface IMcpTool
{
    McpToolDefinition Definition { get; }

    Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken);
}
