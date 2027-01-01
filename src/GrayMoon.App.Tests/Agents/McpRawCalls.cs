using System.Text;
using System.Text.Json;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// Tool calls without the SDK client, for what a test has to see or do on the connection of one call: read the messages of
/// its own response, or drop it.
/// </summary>
internal static class McpRawCalls
{
    /// <summary>The revision without <c>initialize</c>: every request stands alone.</summary>
    public const string Newest = "2026-07-28";

    /// <summary>The session of an earlier revision; null for <see cref="Newest"/>, which has none.</summary>
    public static async Task<string?> InitializeAsync(McpTestServer server, HttpClient http, string token, string protocol)
    {
        if (protocol == Newest)
            return null;
        using var request = McpTestServer.JsonRpcPost(server.Endpoint, token, "initialize");
        request.Content = Json(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { protocolVersion = protocol, capabilities = new { }, clientInfo = new { name = "raw", version = "1" } },
        });
        using var response = await http.SendAsync(request);
        await response.Content.ReadAsStringAsync();
        return response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.Single() : null;
    }

    /// <summary>A call with the progress token "token-1" and the request id 2.</summary>
    public static HttpRequestMessage ToolCall(McpTestServer server, string token, string protocol, string? session, string tool, object arguments)
    {
        var meta = new Dictionary<string, object> { ["progressToken"] = "token-1" };
        if (protocol == Newest)
        {
            meta["io.modelcontextprotocol/protocolVersion"] = Newest;
            meta["io.modelcontextprotocol/clientInfo"] = new { name = "raw", version = "1" };
            meta["io.modelcontextprotocol/clientCapabilities"] = new { };
        }

        var request = Post(server, token, protocol, session, new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = tool, arguments, _meta = meta } });
        if (protocol == Newest)
        {
            request.Headers.TryAddWithoutValidation("Mcp-Method", "tools/call");
            request.Headers.TryAddWithoutValidation("Mcp-Name", tool);
        }

        return request;
    }

    /// <summary>What a client with a session sends when it gives up the call of <see cref="ToolCall"/>.</summary>
    public static HttpRequestMessage Cancelled(McpTestServer server, string token, string protocol, string session) =>
        Post(server, token, protocol, session, new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = 2 } });

    /// <summary>The next JSON-RPC message of the stream.</summary>
    public static async Task<JsonElement> NextAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal) && line.Length > 6)
                return JsonDocument.Parse(line["data:".Length..]).RootElement.Clone();
        }

        throw new InvalidOperationException("The stream ended without another message.");
    }

    private static HttpRequestMessage Post(McpTestServer server, string token, string protocol, string? session, object message)
    {
        var request = McpTestServer.JsonRpcPost(server.Endpoint, token);
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocol);
        if (session is not null)
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
        request.Content = Json(message);
        return request;
    }

    private static StringContent Json(object message) => new(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json");
}
