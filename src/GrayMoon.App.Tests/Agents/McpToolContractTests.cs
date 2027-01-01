using System.Text.Json;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Tests.Conventions;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// The MCP tool contract that plugins are written for, without any plugin: the catalog is held to
/// <c>TestAssets/mcp-contract.json</c>, and an agent reads the version from <c>gm_workspace_status</c>.
/// </summary>
public sealed class McpToolContractTests
{
    [Fact]
    public async Task The_tools_and_their_arguments_are_the_recorded_contract()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var scope = server.Services.CreateAsyncScope();
        var actual = McpToolCatalog.Tools(scope.ServiceProvider).Select(t => t.Definition)
            .ToDictionary(d => d.Name, d => d.Input.Properties.Select(p => p.Name).Order(StringComparer.Ordinal).ToList());

        var file = Path.Combine(ConventionSource.RepositoryRoot(), "src", "GrayMoon.App.Tests", "TestAssets", "mcp-contract.json");
        using var recorded = JsonDocument.Parse(await File.ReadAllTextAsync(file));
        var expected = recorded.RootElement.GetProperty("tools").EnumerateObject()
            .ToDictionary(t => t.Name, t => t.Value.EnumerateArray().Select(a => a.GetString()!).ToList());

        Assert.Equal(McpToolContract.Version, recorded.RootElement.GetProperty("version").GetInt32());
        var removed = Pairs(expected).Except(Pairs(actual)).ToList();
        var added = Pairs(actual).Except(Pairs(expected)).ToList();
        Assert.True(removed.Count == 0,
            $"Gone from the tool contract: {string.Join(", ", removed)}. A plugin may name them: raise McpToolContract.Version, then record the new contract in {file}.");
        Assert.True(added.Count == 0, $"New in the tool contract: {string.Join(", ", added)}. Record them in {file}; the version stays.");
    }

    [Fact]
    public async Task Every_view_an_agent_starts_with_reports_the_contract_version()
    {
        await using var server = await McpTestServer.StartAsync();
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 2);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        foreach (var arguments in new[]
        {
            new Dictionary<string, object?>(),
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId },
            new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["view"] = "contexts" },
        })
        {
            var (_, payload) = McpResultReader.Read(await client.CallToolAsync("gm_workspace_status", arguments));
            Assert.Equal(McpToolContract.Version, payload.GetProperty("mcpContract").GetInt32());
        }
    }

    /// <summary>The version is said once, with the rest of what the first page says about the Workspace.</summary>
    [Fact]
    public async Task A_later_page_of_the_status_does_not_repeat_the_contract_version()
    {
        await using var server = await McpTestServer.StartAsync();
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha", repositories: 3);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var page = new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["select"] = "all", ["limit"] = 2 };

        var (_, first) = McpResultReader.Read(await client.CallToolAsync("gm_workspace_status", page));
        page["cursor"] = first.GetProperty("nextCursor").GetString();
        var (_, second) = McpResultReader.Read(await client.CallToolAsync("gm_workspace_status", page));

        Assert.True(first.TryGetProperty("mcpContract", out _));
        Assert.False(second.TryGetProperty("mcpContract", out _));
    }

    private static IEnumerable<string> Pairs(Dictionary<string, List<string>> tools) =>
        tools.SelectMany(t => t.Value.Select(a => $"{t.Key}.{a}").Prepend(t.Key));
}
