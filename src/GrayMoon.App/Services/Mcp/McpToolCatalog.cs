using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// The tools/list and tools/call handlers. The catalog is the fixed, ordered list of registered <see cref="IMcpTool"/>
/// services, filtered by the caller's grant: a tool the grant lacks the capability for is neither listed nor
/// callable. The list carries a long <c>ttlMs</c> and <c>cacheScope: private</c> (design section 13.1), because it
/// changes only with a GrayMoon release and differs per grant.
/// </summary>
public static class McpToolCatalog
{
    /// <summary>The catalog changes only with a release; a day is long enough and survives a client restart.</summary>
    public static readonly TimeSpan ListTimeToLive = TimeSpan.FromHours(24);

    public static ValueTask<ListToolsResult> ListToolsAsync(RequestContext<ListToolsRequestParams> context, CancellationToken cancellationToken)
    {
        var caller = RequireCaller(context);
        var tools = Tools(context)
            .Where(t => caller.Has(t.Definition.Capability))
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
        var caller = RequireCaller(context);
        var name = context.Params?.Name;
        var tool = Tools(context).FirstOrDefault(t => string.Equals(t.Definition.Name, name, StringComparison.Ordinal));
        if (tool is null || !caller.Has(tool.Definition.Capability))
            throw new McpProtocolException($"Unknown tool: '{name}'.", McpErrorCode.InvalidParams);

        var error = tool.Definition.Input.Validate(context.Params!.Arguments);
        if (error is not null)
            throw new McpProtocolException(error, McpErrorCode.InvalidParams);

        await RecordSeenAsync(context, caller, cancellationToken);
        var call = new McpToolCall(caller, new McpArguments(context.Params.Arguments), context.Server, context.Params.ProgressToken);
        return await tool.CallAsync(call, cancellationToken);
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
