using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// Corrects two SDK 2.4.1 defaults on the way out (design section 13.1): the <c>initialize</c> result always
/// advertises the <c>logging</c> capability, which GrayMoon does not implement, and <c>server/discover</c> carries
/// <c>ttlMs: 0</c>, which would make a 2026-07-28 client re-discover on every request.
/// </summary>
public static class McpWireFilters
{
    public static McpMessageHandler Outgoing(McpMessageHandler next) => async (context, cancellationToken) =>
    {
        if (context.JsonRpcMessage is JsonRpcResponse { Result: JsonObject result })
            Correct(result);
        await next(context, cancellationToken);
    };

    /// <summary>Applies the corrections to one response result. Internal for tests.</summary>
    internal static void Correct(JsonObject result)
    {
        if (result["capabilities"] is JsonObject capabilities && (result.ContainsKey("serverInfo") || result.ContainsKey("supportedVersions")))
            capabilities.Remove("logging");

        if (result.ContainsKey("supportedVersions") && result.ContainsKey("ttlMs"))
            result["ttlMs"] = (long)McpToolCatalog.ListTimeToLive.TotalMilliseconds;
    }
}
