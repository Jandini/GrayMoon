using GrayMoon.App.Services.Mcp;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// A tool marked <see cref="McpToolDefinition.Deferred"/> stays built but is not offered: not listed and not run,
/// whatever the grant allows.
/// </summary>
public sealed class McpDeferredToolTests
{
    private static readonly string[] Deferred =
    [
        "gm_changes_stage",
        "gm_changes_unstage",
        "gm_documents_read",
        "gm_documents_search",
        "gm_pull_request_list",
        "gm_repository_add",
        "gm_repository_search",
    ];

    [Fact]
    public async Task The_catalog_offers_no_deferred_tool()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var names = (await client.ListToolsAsync()).Select(t => t.Name).ToList();

        Assert.Contains("gm_workspace_status", names);
        Assert.Empty(names.Intersect(Deferred, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_deferred_tool_cannot_be_called()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        foreach (var name in Deferred)
        {
            var error = await Assert.ThrowsAsync<McpProtocolException>(() => client.CallToolAsync(name).AsTask());
            Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
            Assert.Contains("Unknown tool", error.Message);
        }
    }

    [Fact]
    public async Task Exactly_these_tools_are_marked_deferred()
    {
        await using var server = await McpTestServer.StartAsync(deferredTools: true);
        await using var scope = server.Services.CreateAsyncScope();

        var marked = McpToolCatalog.Tools(scope.ServiceProvider)
            .Where(t => t.Definition.Deferred)
            .Select(t => t.Definition.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(Deferred, marked);
    }
}
