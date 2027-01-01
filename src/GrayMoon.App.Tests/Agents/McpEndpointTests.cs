using System.Net;
using System.Text.Json;
using GrayMoon.App.Services.Mcp;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// The MCP endpoint end to end over real HTTP: the gate (switch, Origin, token, revocation, limiter, protocol floor),
/// the grant-filtered catalog and the first read tool.
/// </summary>
public sealed class McpEndpointTests
{
    [Fact]
    public async Task Workspace_list_returns_only_workspaces_open_to_agents_with_their_counts()
    {
        await using var server = await McpTestServer.StartAsync();
        var (openId, openContextId) = await server.AddWorkspaceAsync("alpha", mcpEnabled: true, repositories: 2);
        await server.AddWorkspaceAsync("hidden", mcpEnabled: false, repositories: 1);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var result = await client.CallToolAsync("gm_workspace_status");

        Assert.NotEqual(true, result.IsError);
        var (status, payload) = McpResultReader.Read(result);
        Assert.Equal("result=matches coverage=complete", status);
        Assert.Equal(1, payload.GetProperty("count").GetInt32());
        var item = Assert.Single(payload.GetProperty("workspaces").EnumerateArray());
        Assert.Equal(openId, item.GetProperty("id").GetInt32());
        Assert.Equal("alpha", item.GetProperty("name").GetString());
        Assert.Equal(2, item.GetProperty("repositoryCount").GetInt32());
        Assert.Equal(openContextId, item.GetProperty("workspaceContextId").GetInt32());
        Assert.Equal(0, item.GetProperty("featureCount").GetInt32());
        Assert.False(item.TryGetProperty("isDefault", out _), "Nulls are omitted.");
    }

    [Fact]
    public async Task Workspace_list_with_no_workspace_open_reports_an_empty_scope_not_an_error()
    {
        await using var server = await McpTestServer.StartAsync();
        await server.AddWorkspaceAsync("hidden", mcpEnabled: false);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = McpResultReader.Read(await client.CallToolAsync("gm_workspace_status"));

        Assert.Equal("result=empty_scope coverage=complete", status);
        Assert.Equal(0, payload.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task The_catalog_is_private_long_lived_and_every_schema_is_strict()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var list = await client.ListToolsAsync(new ListToolsRequestParams());

        Assert.Equal(CacheScope.Private, list.CacheScope);
        Assert.Equal(McpToolCatalog.ListTimeToLive, list.TimeToLive);
        Assert.NotEmpty(list.Tools);
        foreach (var tool in list.Tools)
        {
            Assert.StartsWith("gm_", tool.Name);
            Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
            Assert.False(tool.InputSchema.GetProperty("additionalProperties").GetBoolean());
            Assert.NotNull(tool.Annotations?.ReadOnlyHint);
        }
    }

    [Fact]
    public async Task A_read_grant_sees_no_tool_that_needs_more_than_read()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var list = await client.ListToolsAsync(new ListToolsRequestParams());
        var catalog = McpToolCatalog.Tools(server.Services.CreateScope().ServiceProvider);

        Assert.All(list.Tools, t => Assert.Equal(McpCapabilities.Read, catalog.Single(c => c.Definition.Name == t.Name).Definition.Capability));
    }

    [Fact]
    public async Task An_unknown_tool_and_an_unknown_argument_are_protocol_errors()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var unknownTool = await Assert.ThrowsAsync<McpProtocolException>(() => client.CallToolAsync("gm_no_such_tool").AsTask());
        var unknownArgument = await Assert.ThrowsAsync<McpProtocolException>(() =>
            client.CallToolAsync("gm_workspace_status", new Dictionary<string, object?> { ["everything"] = true }).AsTask());

        Assert.Equal(McpErrorCode.InvalidParams, unknownTool.ErrorCode);
        Assert.Equal(McpErrorCode.InvalidParams, unknownArgument.ErrorCode);
        Assert.Contains("everything", unknownArgument.Message);
    }

    [Fact]
    public async Task A_2025_06_18_initialize_client_is_served()
    {
        await using var server = await McpTestServer.StartAsync();
        await server.AddWorkspaceAsync("alpha");
        await using var client = await server.ConnectAsync(await server.GrantAsync("codex"), "codex-like", "2025-06-18");

        var (status, _) = McpResultReader.Read(await client.CallToolAsync("gm_workspace_status"));

        Assert.Equal("2025-06-18", client.NegotiatedProtocolVersion);
        Assert.Equal("result=matches coverage=complete", status);
    }

    [Fact]
    public async Task Initialize_advertises_tools_without_list_changes_and_no_logging()
    {
        await using var server = await McpTestServer.StartAsync();
        var token = await server.GrantAsync();
        using var http = server.CreateHttpClient();
        var request = McpTestServer.JsonRpcPost(server.Endpoint, token, "initialize");
        request.Content = new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"raw","version":"1"}}}""",
            System.Text.Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request);
        var capabilities = ReadSseResult(await response.Content.ReadAsStringAsync()).GetProperty("capabilities");

        Assert.False(capabilities.TryGetProperty("logging", out _));
        Assert.False(capabilities.GetProperty("tools").GetProperty("listChanged").GetBoolean());
    }

    [Fact]
    public void Server_icons_are_the_embedded_moon_pngs()
    {
        Assert.Equal(["32x32", "64x64"], McpServerIcons.All.Select(i => i.Sizes![0]));
        Assert.All(McpServerIcons.All, i => Assert.StartsWith("data:image/png;base64,iVBORw0KGgo", i.Source));
    }

    [Fact]
    public async Task Initialize_carries_the_moon_as_inline_png_icons()
    {
        await using var server = await McpTestServer.StartAsync();
        var token = await server.GrantAsync();
        using var http = server.CreateHttpClient();
        var request = McpTestServer.JsonRpcPost(server.Endpoint, token, "initialize");
        request.Content = new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"raw","version":"1"}}}""",
            System.Text.Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request);
        var icons = ReadSseResult(await response.Content.ReadAsStringAsync()).GetProperty("serverInfo").GetProperty("icons");

        Assert.Equal(["32x32", "64x64"], icons.EnumerateArray().Select(i => i.GetProperty("sizes")[0].GetString()));
        foreach (var icon in icons.EnumerateArray())
        {
            Assert.Equal("image/png", icon.GetProperty("mimeType").GetString());
            var source = icon.GetProperty("src").GetString()!;
            Assert.StartsWith("data:image/png;base64,", source);
            var png = Convert.FromBase64String(source["data:image/png;base64,".Length..]);
            Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);
        }
    }

    [Fact]
    public async Task Discover_carries_a_long_time_to_live()
    {
        await using var server = await McpTestServer.StartAsync();
        var token = await server.GrantAsync();
        using var http = server.CreateHttpClient();
        var request = McpTestServer.JsonRpcPost(server.Endpoint, token, "server/discover");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2026-07-28");
        request.Headers.TryAddWithoutValidation("Mcp-Method", "server/discover");
        request.Content = new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"raw","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}}""",
            System.Text.Encoding.UTF8, "application/json");

        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var result = ReadSseResult(body);

        Assert.Equal((long)McpToolCatalog.ListTimeToLive.TotalMilliseconds, result.GetProperty("ttlMs").GetInt64());
        Assert.False(result.GetProperty("capabilities").TryGetProperty("logging", out _));
    }

    private static JsonElement ReadSseResult(string body)
    {
        var data = body.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal))?["data: ".Length..] ?? body;
        using var document = JsonDocument.Parse(data);
        Assert.True(document.RootElement.TryGetProperty("result", out var result), body);
        return result.Clone();
    }

    [Fact]
    public async Task A_request_without_a_token_gets_a_bare_bearer_challenge_and_no_oauth_metadata()
    {
        await using var server = await McpTestServer.StartAsync();
        using var http = server.CreateHttpClient();

        using var response = await http.SendAsync(McpTestServer.JsonRpcPost(server.Endpoint, token: null));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).ToString());
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        using var metadata = await http.GetAsync(new Uri(server.Endpoint, "/.well-known/oauth-protected-resource"));
        Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
    }

    [Fact]
    public async Task An_unknown_token_is_refused()
    {
        await using var server = await McpTestServer.StartAsync();
        using var http = server.CreateHttpClient();

        using var response = await http.SendAsync(McpTestServer.JsonRpcPost(server.Endpoint, McpToken.Create()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("http://attacker.example.com")]
    [InlineData("http://127.0.0.1:8384")]
    [InlineData("null")]
    public async Task A_request_with_any_origin_is_refused_even_with_a_valid_token(string origin)
    {
        await using var server = await McpTestServer.StartAsync();
        var token = await server.GrantAsync();
        using var http = server.CreateHttpClient();

        using var response = await http.SendAsync(McpTestServer.JsonRpcPost(server.Endpoint, token, origin: origin));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("/mcp/sse")]
    [InlineData("/mcp/message")]
    public async Task The_legacy_sse_transport_is_not_served_even_for_a_valid_token(string path)
    {
        await using var server = await McpTestServer.StartAsync();
        var token = await server.GrantAsync();
        using var http = server.CreateHttpClient();
        using var request = new HttpRequestMessage(path.EndsWith("sse", StringComparison.Ordinal) ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("text/event-stream");

        using var response = await http.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task With_mcp_switched_off_the_endpoint_does_not_exist_even_for_a_valid_token()
    {
        await using var server = await McpTestServer.StartAsync(enabled: false);
        var token = await server.GrantAsync();
        using var http = server.CreateHttpClient();

        using var response = await http.SendAsync(McpTestServer.JsonRpcPost(server.Endpoint, token));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Revoking_a_grant_stops_its_open_session_at_the_next_request()
    {
        await using var server = await McpTestServer.StartAsync();
        var (grant, token) = await server.Grants.CreateAsync("claude", McpCapabilities.Default);
        await using var client = await server.ConnectAsync(token);
        await client.CallToolAsync("gm_workspace_status");

        Assert.True(await server.Grants.RevokeAsync(grant.GrantId));

        await Assert.ThrowsAnyAsync<Exception>(() => client.CallToolAsync("gm_workspace_status").AsTask());
    }

    [Fact]
    public async Task Regenerating_a_client_grant_revokes_the_previous_token()
    {
        await using var server = await McpTestServer.StartAsync();
        var first = await server.GrantAsync("cursor");
        var second = await server.GrantAsync("cursor");
        using var http = server.CreateHttpClient();

        using var old = await http.SendAsync(McpTestServer.JsonRpcPost(server.Endpoint, first, "initialize"));
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        await using var client = await server.ConnectAsync(second);
        Assert.NotNull(await client.ListToolsAsync());
    }

    [Fact]
    public async Task A_grant_of_a_client_GrayMoon_no_longer_supports_is_refused_and_not_listed()
    {
        // Gemini CLI was dropped; a token an earlier build created for it must not keep working unseen.
        await using var server = await McpTestServer.StartAsync();
        const string token = "gmcp_ExampleGeminiTokenFromAnEarlierBuild0000000";
        await using (var db = await server.CreateDbAsync())
        {
            db.McpGrants.Add(new GrayMoon.App.Models.Mcp.McpGrant
            {
                ClientId = "gemini", Name = "Gemini CLI", TokenHash = McpToken.Hash(token),
                Capabilities = (int)McpCapabilities.Default, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using var http = server.CreateHttpClient();
        using var response = await http.SendAsync(McpTestServer.JsonRpcPost(server.Endpoint, token, "initialize"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(await server.Grants.AuthenticateAsync(token));
        Assert.DoesNotContain(await server.Grants.ListActiveAsync(), g => g.ClientId == "gemini");
    }

    [Fact]
    public async Task A_protocol_version_below_the_floor_is_refused()
    {
        await using var server = await McpTestServer.StartAsync();
        var token = await server.GrantAsync();
        using var http = server.CreateHttpClient();
        var request = McpTestServer.JsonRpcPost(server.Endpoint, token);
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-03-26");

        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Repeated_bad_tokens_are_limited_until_the_window_passes()
    {
        await using var server = await McpTestServer.StartAsync();
        var good = await server.GrantAsync();
        using var http = server.CreateHttpClient();
        for (var i = 0; i < McpFailedAttemptLimiter.MaxFailures; i++)
        {
            using var bad = await http.SendAsync(McpTestServer.JsonRpcPost(server.Endpoint, "wrong-" + i));
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        }

        using (var limited = await http.SendAsync(McpTestServer.JsonRpcPost(server.Endpoint, good, "initialize")))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.NotNull(limited.Headers.RetryAfter);
        }

        server.Clock.Advance(McpFailedAttemptLimiter.Window);
        await using var client = await server.ConnectAsync(good);
        Assert.NotNull(await client.ListToolsAsync());
    }

    [Fact]
    public async Task A_tool_call_records_when_the_grant_was_seen_and_by_which_client()
    {
        await using var server = await McpTestServer.StartAsync();
        var token = await server.GrantAsync("codex");
        await using var client = await server.ConnectAsync(token, "codex-like");

        await client.CallToolAsync("gm_workspace_status");

        var grant = Assert.Single(await server.Grants.ListActiveAsync());
        Assert.Equal(server.Clock.GetUtcNow().UtcDateTime, grant.LastSeenAt);
        Assert.Equal("codex-like", grant.LastClientName);
    }

    [Fact]
    public async Task The_token_is_never_stored_only_its_hash()
    {
        await using var server = await McpTestServer.StartAsync();
        var token = await server.GrantAsync();
        await using var db = await server.CreateDbAsync();

        var row = Assert.Single(db.McpGrants);

        Assert.NotEqual(token, row.TokenHash);
        Assert.Equal(McpToken.Hash(token), row.TokenHash);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(await server.Grants.ListActiveAsync()));
    }
}
