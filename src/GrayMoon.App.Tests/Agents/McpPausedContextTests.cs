using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// A refresh that read nothing, because the context is paused or the Worker went away, is never told as a fresh read:
/// an agent would take the stored state for the state of its files.
/// </summary>
public sealed class McpPausedContextTests
{
    private const string StoredNote = "Local Git could not be read now; this is the stored state.";

    [Theory]
    [InlineData(GitChangesScanOutcome.Paused)]
    [InlineData(GitChangesScanOutcome.WorkerUnavailable)]
    public async Task A_status_refresh_that_read_nothing_says_it_is_the_stored_state(GitChangesScanOutcome outcome)
    {
        await using var server = await McpTestServer.StartAsync();
        var (workspaceId, repositoryId) = await SeedAsync(server, scanned: true);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        server.Scanner.Outcome = outcome;

        Assert.Equal(StoredNote, (await ReadAsync(client, new { workspaceId, refresh = true })).Payload.GetProperty("refresh").GetString());
        Assert.Equal(StoredNote, (await ReadAsync(client, new { workspaceId, refresh = true, repositoryIds = new[] { repositoryId } }))
            .Payload.GetProperty("refresh").GetString());

        server.Scanner.Outcome = GitChangesScanOutcome.Scanned;
        Assert.False((await ReadAsync(client, new { workspaceId, refresh = true })).Payload.TryGetProperty("refresh", out _));
    }

    [Fact]
    public async Task The_file_list_of_a_paused_context_is_stored_or_not_ready()
    {
        await using var server = await McpTestServer.StartAsync();
        var (workspaceId, _) = await SeedAsync(server, scanned: true);
        var (neverScanned, _) = await SeedAsync(server, scanned: false, name: "beta");
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        server.Scanner.Outcome = GitChangesScanOutcome.Paused;

        var (_, payload) = await ReadAsync(client, new { workspaceId, view = "files", refresh = true });
        Assert.Equal("stored", payload.GetProperty("source").GetString());

        AssertNotScanned(await ReadAsync(client, new { workspaceId = neverScanned, view = "files", refresh = true }));
    }

    [Fact]
    public async Task The_evidence_of_a_paused_context_is_not_ready()
    {
        await using var server = await McpTestServer.StartAsync();
        var (workspaceId, _) = await SeedAsync(server, scanned: true);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        server.Scanner.Outcome = GitChangesScanOutcome.Paused;

        AssertNotScanned(await ReadAsync(client, new { workspaceId, view = "evidence" }));
    }

    /// <summary>
    /// The short "unchanged" answer cannot be a refresh: the two arguments are refused together, so it never claims one.
    /// </summary>
    [Fact]
    public async Task A_refresh_is_not_combined_with_an_earlier_revision()
    {
        await using var server = await McpTestServer.StartAsync();
        var (workspaceId, _) = await SeedAsync(server, scanned: true);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        server.Scanner.Outcome = GitChangesScanOutcome.Paused;

        var result = await CallAsync(client, new { workspaceId, refresh = true, sinceRevision = 0 });

        Assert.True(result.IsError);
        Assert.Contains("RefreshWithCursor", string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
        Assert.Empty(server.Scanner.Scans);
        Assert.Equal(2, McpToolContract.Version);
    }

    private static void AssertNotScanned((string Status, JsonElement Payload) answer)
    {
        Assert.Equal("result=not_ready coverage=unknown", answer.Status);
        Assert.Equal("NotScanned", answer.Payload.GetProperty("reason").GetString());
        Assert.Equal("retry", answer.Payload.GetProperty("nextAction").GetString());
    }

    private static async Task<(string Status, JsonElement Payload)> ReadAsync(McpClient client, object arguments) =>
        McpResultReader.Read(await CallAsync(client, arguments));

    private static Task<CallToolResult> CallAsync(McpClient client, object arguments) =>
        client.CallToolAsync("gm_workspace_status", JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static async Task<(int WorkspaceId, int RepositoryId)> SeedAsync(McpTestServer server, bool scanned, string name = "alpha")
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync(name, repositories: 1);
        await using var db = await server.CreateDbAsync();
        var link = await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceId == workspaceId);
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "topic",
        });
        if (scanned)
        {
            var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorkerScannedAt = at, PersistedAt = at, ChangedCount = 1,
            });
        }

        await db.SaveChangesAsync();
        return (workspaceId, link.RepositoryId);
    }
}
