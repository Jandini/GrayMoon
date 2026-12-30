using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The tools/list and tools/call handlers. The catalog is the fixed, ordered list of registered <see cref="IMcpTool"/>
/// services, filtered by the caller's grant (<see cref="McpToolDefinition.IsAvailableTo"/>): a tool the grant lacks the
/// capability for is neither listed nor run. A tool only for clients that may ask for more is not listed for another client,
/// but still runs the actions it names for one (<see cref="McpToolDefinition.IsCallableBy"/>). A capability a person may add
/// for one Feature at a time counts for the list; the tool then checks what the client may do in the context of the call. The list carries <c>ttlMs</c> and <c>cacheScope: private</c> (design section 13.1), because it differs per
/// grant and changes with a GrayMoon release or when a person changes what the client may do.
/// </summary>
public static class McpToolCatalog
{
    /// <summary>
    /// How long a client may keep the list. An hour, not a day: a person who widens a client's access in Settings
    /// should see the new tools in a long-running client without restarting it. Every call checks the grant anyway.
    /// </summary>
    public static readonly TimeSpan ListTimeToLive = TimeSpan.FromHours(1);

    public static ValueTask<ListToolsResult> ListToolsAsync(RequestContext<ListToolsRequestParams> context, CancellationToken cancellationToken)
    {
        var caller = RequireCaller(context);
        var tools = Tools(context)
            .Where(t => t.Definition.IsAvailableTo(caller))
            .Select(t => t.Definition.ToProtocol())
            .ToList();
        return ValueTask.FromResult(new ListToolsResult
        {
            Tools = tools,
            TimeToLive = ListTimeToLive,
            CacheScope = CacheScope.Private,
        });
    }

    public static async ValueTask<CallToolResult> CallToolAsync(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
    {
        var startedAt = context.Services!.GetRequiredService<TimeProvider>().GetUtcNow();
        var caller = RequireCaller(context);
        var name = context.Params?.Name;
        var tool = Tools(context).FirstOrDefault(t => string.Equals(t.Definition.Name, name, StringComparison.Ordinal));
        if (tool is null)
            throw new McpProtocolException($"Unknown tool: '{name}'.", McpErrorCode.InvalidParams);

        // Not listed for this grant, and never run for it. The answer names the missing permission and where a person
        // changes it, so an agent that knows the tool from elsewhere asks the user instead of guessing. A client that may no
        // longer ask for an authorization can still read and give back its own.
        if (!tool.Definition.IsCallableBy(caller, context.Params!.Arguments))
        {
            if (tool.Definition.OptedInOnly && caller.Has(tool.Definition.Capability))
            {
                return McpResult.Refused("NotElevatable", McpNextAction.AskUser,
                    $"A person has not allowed this client to ask for more in one Feature at a time. Ask the user; they change it in {McpCapabilityPresets.SettingsPlace}.");
            }

            var missing = McpCapabilityPresets.MissingFor(caller, tool.Definition.Capability);
            return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser,
                McpCapabilityPresets.MissingMessage(tool.Definition.Name, missing), new { missing });
        }

        var error = tool.Definition.Input.Validate(context.Params.Arguments);
        if (error is not null)
            throw new McpProtocolException(error, McpErrorCode.InvalidParams);

        await RecordSeenAsync(context, caller, cancellationToken);
        var call = new McpToolCall(caller, new McpArguments(context.Params.Arguments), context.Server, context.Params.ProgressToken, startedAt);
        // In a session (a client with initialize) the SDK ends its own token only for notifications/cancelled, not for a dropped
        // request. No later request can fetch the answer, so the call ends with its request there too.
        var request = context.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext
            ?? throw new McpProtocolException("The tool call has no HTTP request.", McpErrorCode.InternalError);
        using var dropped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, request.RequestAborted);
        return await tool.CallAsync(call, dropped.Token);
    }

    /// <summary>The registered tools in their fixed order.</summary>
    public static IReadOnlyList<IMcpTool> Tools(IServiceProvider services) =>
        services.GetServices<IMcpTool>().ToList();

    private static IReadOnlyList<IMcpTool> Tools(MessageContext context) =>
        Tools(context.Services ?? throw new InvalidOperationException("The MCP request has no service scope."));

    /// <summary>
    /// The grant of the request. <see cref="McpAccessMiddleware"/> refuses every request without one, so a missing
    /// caller here is a hosting error, not a client error; it still fails closed.
    /// </summary>
    private static McpCaller RequireCaller(MessageContext context) =>
        McpAccessMiddleware.FromPrincipal(context.User)
        ?? throw new McpProtocolException("The request carries no GrayMoon grant.", McpErrorCode.InvalidRequest);

    private static async Task RecordSeenAsync(MessageContext context, McpCaller caller, CancellationToken cancellationToken)
    {
        var store = context.Services!.GetRequiredService<McpGrantStore>();
        var client = context.Server.ClientInfo;
        await store.RecordSeenAsync(caller.GrantId, client?.Name, client?.Version, cancellationToken);
    }
}
