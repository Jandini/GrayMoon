using System.Text.Json;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Application.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>gm_repository_add: one admitted structural operation that calls the additive facade, then writes the definition.</summary>
public sealed class McpRepositoryAddToolTests
{
    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    [Fact]
    public async Task An_add_calls_only_the_additive_facade_and_then_writes_the_definition()
    {
        IReadOnlyCollection<int>? asked = null;
        var (operations, operationsFake) = McpFake<IWorkspaceRepositoryOperations>.Create(new()
        {
            ["AddRepositoriesAsync"] = args =>
            {
                asked = (IReadOnlyCollection<int>)args[1]!;
                return Task.FromResult(new AddRepositoriesResult([7], [3]));
            },
        });
        var (manifest, manifestFake) = McpFake<IWorkspaceManifestService>.Create(new()
        {
            ["WriteManagedGitIgnoreAsync"] = _ => Task.FromResult(Application.OperationResult.Ok()),
            ["WriteAuthoritativeManifestAsync"] = _ => Task.FromResult(Application.OperationResult.Ok()),
            ["IsCodeGraphEnabledAsync"] = _ => Task.FromResult(false),
        });
        await using var server = await McpTestServer.StartAsync(deferredTools: true, configure: s =>
        {
            s.AddSingleton(operations);
            s.AddSingleton(manifest);
        });
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha");
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var receipt = McpResultReader.Read(await Call(client, "gm_repository_add", new { workspaceId, repositoryIds = new[] { 7, 3 }, waitMs = 15000 })).Payload;

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Equal([7, 3], asked);
        Assert.Equal(["AddRepositoriesAsync"], operationsFake.Calls);
        Assert.Contains("WriteAuthoritativeManifestAsync", manifestFake.Calls);
        var targets = receipt.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("status").GetString()).ToList();
        Assert.Equal(["Succeeded", "Skipped"], targets);
    }

    [Fact]
    public async Task A_refused_add_is_blocked_and_writes_no_definition()
    {
        var (operations, _) = McpFake<IWorkspaceRepositoryOperations>.Create(new()
        {
            ["AddRepositoriesAsync"] = _ => Task.FromResult(AddRepositoriesResult.Refused("Remove Features first.")),
        });
        var (manifest, manifestFake) = McpFake<IWorkspaceManifestService>.Create([]);
        await using var server = await McpTestServer.StartAsync(deferredTools: true, configure: s =>
        {
            s.AddSingleton(operations);
            s.AddSingleton(manifest);
        });
        var (workspaceId, _) = await server.AddWorkspaceAsync("alpha");
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        // A read-only grant does not see the tool at all.
        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name == "gm_repository_add");

        await using var widened = await server.ConnectAsync(await server.GrantAsync("codex"));
        var receipt = McpResultReader.Read(await Call(widened, "gm_repository_add", new { workspaceId, repositoryIds = new[] { 7 }, waitMs = 15000 })).Payload;

        Assert.Equal("Blocked", receipt.GetProperty("outcome").GetString());
        Assert.Contains("Remove Features first.", receipt.GetProperty("summary").GetString());
        Assert.Empty(manifestFake.Calls);
    }
}
