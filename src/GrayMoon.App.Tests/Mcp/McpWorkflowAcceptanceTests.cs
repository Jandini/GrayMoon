using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// Whole-workflow scenarios on a synthetic 41-repository Workspace: what one call costs when nothing changed, and what
/// the receipt of a combined Update and Push says when it ran over eight dependency levels or stopped part way. The
/// pipeline is a spy that reports levels as the real one does (<see cref="UpdateAndPushObserver.ReportLevel"/>); no
/// test here touches a real repository or provider.
/// </summary>
public sealed class McpWorkflowAcceptanceTests
{
    private const McpCapabilities Full = McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush;

    private static Task<CallToolResult> Call(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static JsonElement Payload(CallToolResult result) => McpResultReader.Read(result).Payload;

    /// <summary>41 repositories, every one in sync, scanned and clean; a .NET Dependency Workspace when asked.</summary>
    private static async Task<(int WorkspaceId, int ContextId, int[] RepositoryIds)> SeedCleanAsync(McpTestServer server, bool dotNet = false)
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 41);
        await using var db = await server.CreateDbAsync();
        if (dotNet)
            await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.Type, WorkspaceType.DotNetDependency));
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var link in links)
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                BranchName = "main", SyncStatus = RepoSyncStatus.InSync, OutgoingCommits = 0, IncomingCommits = 0, DependencyLevel = 1, BranchHasUpstream = true,
            });
            db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now,
            });
        }

        await db.SaveChangesAsync();
        return (workspaceId, contextId, links.Select(l => l.RepositoryId).ToArray());
    }

    [Fact]
    public async Task Forty_one_repositories_with_no_changes_cost_one_small_answer_each_and_are_never_listed_one_by_one()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedCleanAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var statusResult = await Call(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId });
        var (statusLine, status) = McpResultReader.Read(statusResult);
        Assert.Equal("result=no_match coverage=complete", statusLine);
        Assert.Equal(41, status.GetProperty("scopeCount").GetInt32());
        Assert.Equal(0, status.GetProperty("attentionCount").GetInt32());
        Assert.Equal(0, status.GetProperty("unknownCount").GetInt32());
        Assert.Empty(status.GetProperty("repositories").EnumerateArray());

        var (changesLine, changes) = McpResultReader.Read(await Call(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId }));
        Assert.Equal("result=no_match coverage=complete", changesLine);
        Assert.Equal(41, changes.GetProperty("scopeCount").GetInt32());
        Assert.Empty(changes.GetProperty("repositories").EnumerateArray());
        Assert.False(changes.TryGetProperty("clean", out _));

        // The answer does not grow with the Workspace: 41 clean repositories are a count, not 41 rows.
        Assert.True(status.GetRawText().Length < 1200, $"status answer is {status.GetRawText().Length} characters");
        Assert.True(changes.GetRawText().Length < 400, $"changes answer is {changes.GetRawText().Length} characters");

        var revision = status.GetProperty("stateRevision").GetInt64();
        var (_, again) = McpResultReader.Read(await Call(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, sinceRevision = revision }));
        Assert.True(again.GetProperty("unchanged").GetBoolean());
        Assert.Equal(0, again.GetProperty("attentionCount").GetInt32());
    }

    /// <summary>
    /// A spy pipeline: per level it reports the committed repositories, then the pushed ones, exactly as the two lanes
    /// do, and stops after <paramref name="stopAfterPushLevel"/> with <paramref name="status"/>.
    /// </summary>
    private static (IWorkspaceUpdateAndPushOperations Operations, McpFake<IWorkspaceUpdateAndPushOperations> Fake) Pipeline(
        Func<int[][]> committedByLevel, Func<int[][]> pushedByLevel, UpdateAndPushStatus status, string summary, int reportedPushedCount, Func<int[]> synced,
        Action<UpdateAndPushCommand>? seen = null) =>
        McpFake<IWorkspaceUpdateAndPushOperations>.Create(new()
        {
            ["GetDefaultBranchReviewAsync"] = _ => Task.FromResult(new UpdateAndPushDefaultBranchReview([], new HashSet<int>())),
            ["ExecuteAsync"] = args =>
            {
                var command = (UpdateAndPushCommand)args[0]!;
                seen?.Invoke(command);
                var observer = (UpdateAndPushObserver)args[1]!;
                var committed = committedByLevel();
                var pushed = pushedByLevel();
                for (var level = 1; level <= committed.Length; level++)
                {
                    observer.ReportProgress?.Invoke($"Updating level {level}...");
                    observer.ReportLevel?.Invoke(new UpdateAndPushLevelProgress(false, level, committed[level - 1]));
                    if (level <= pushed.Length && pushed[level - 1].Length > 0)
                        observer.ReportLevel?.Invoke(new UpdateAndPushLevelProgress(true, level, pushed[level - 1]));
                }

                return Task.FromResult(new UpdateAndPushExecutionResult("run", command.WorkspaceId, command.ContextId, status, summary,
                    Pipelined: true, Update: DependencyUpdateRunResult.Ok(new HashSet<int>(synced())), PushedRepoCount: reportedPushedCount));
            },
        });

    private static int[][] Slice(int[] ids, int[] counts)
    {
        var levels = new int[counts.Length][];
        var offset = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            levels[i] = ids[offset..(offset + counts[i])];
            offset += counts[i];
        }

        return levels;
    }

    private static async Task<List<JsonElement>> AllTargetsAsync(McpClient client, string operationId, string targets)
    {
        var all = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var page = Payload(await Call(client, "gm_operation_status", cursor is null
                ? new { operationId, targets, limit = 20, cursor = (string?)null }
                : new { operationId, targets, limit = 20, cursor }));
            all.AddRange(page.GetProperty("targets").EnumerateArray().Select(t => t.Clone()));
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        while (cursor is not null);
        return all;
    }

    [Fact]
    public async Task An_eight_level_update_and_push_is_one_call_whose_receipt_names_every_pushed_repository()
    {
        int[] ids = [];
        // Candidates per level 6, 6, 8, 10, 2, 1, 1, 1; pushed 0, 4, 5, 10, 2, 1, 0, 0: 22 pushed, 17 of them updated.
        int[] candidates = [6, 6, 8, 10, 2, 1, 1, 1];
        int[] pushedCounts = [0, 4, 5, 10, 2, 1, 0, 0];
        UpdateAndPushCommand? command = null;
        var (operations, fake) = Pipeline(
            () => Slice(ids, candidates),
            () => Slice(ids, candidates).Select((level, i) => level[..pushedCounts[i]]).ToArray(),
            UpdateAndPushStatus.Completed, "Update and Push completed.", reportedPushedCount: 22,
            synced: () => Slice(ids, candidates).Skip(1).SelectMany((level, i) => level[..pushedCounts[i + 1]]).Take(17).ToArray(),
            seen: c => command = c);
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
        var seed = await SeedCleanAsync(server, dotNet: true);
        ids = seed.RepositoryIds;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));

        var receipt = Payload(await Call(client, "gm_workspace_update_push", new { workspaceId = seed.WorkspaceId, maxLevel = 8, waitMs = 15000 }));

        Assert.Equal("Succeeded", receipt.GetProperty("outcome").GetString());
        Assert.Contains("Updated 17 repositories, pushed 22", receipt.GetProperty("summary").GetString());
        Assert.Single(fake.Calls, c => c == "ExecuteAsync");
        Assert.Equal(8, Assert.IsType<StartUpdateAndPush>(command).MaxLevel);
        Assert.True(receipt.GetProperty("targetsTruncated").GetBoolean());

        var operationId = receipt.GetProperty("operationId").GetString()!;
        var targets = await AllTargetsAsync(client, operationId, "all");
        var pushed = targets.Where(t => t.GetProperty("message").GetString()!.StartsWith("pushed (level", StringComparison.Ordinal)).ToList();
        Assert.Equal(22, pushed.Count);
        Assert.Equal(22, pushed.Select(t => t.GetProperty("target").GetString()).Distinct().Count());
        Assert.Equal([4, 5, 10, 2, 1], new[] { 2, 3, 4, 5, 6 }.Select(level => pushed.Count(t => t.GetProperty("message").GetString() == $"pushed (level {level})")));
        Assert.Equal(17, targets.Count(t => t.GetProperty("message").GetString() == "dependencies updated and committed"));
        // A completed run leaves nothing to look at.
        Assert.Empty(await AllTargetsAsync(client, operationId, "problems"));
    }

    [Fact]
    public async Task An_update_and_push_is_refused_for_a_workspace_type_without_it_and_nothing_starts()
    {
        var (operations, fake) = Pipeline(() => [], () => [], UpdateAndPushStatus.Completed, "done", 0, () => []);
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
        var seed = await SeedCleanAsync(server, dotNet: false);
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));

        var refused = await Call(client, "gm_workspace_update_push", new { workspaceId = seed.WorkspaceId });

        Assert.True(refused.IsError);
        Assert.Equal("NotSupportedByProfile", Payload(refused).GetProperty("reason").GetString());
        Assert.Empty(fake.Calls);
    }

    [Theory]
    // The push stops at level 4 after seven repositories were pushed in levels 1 to 3.
    [InlineData(new[] { 3, 2, 2, 4, 2 }, new[] { 3, 2, 2, 0, 0 }, UpdateAndPushStatus.PushFailed, 7, 7, 6)]
    // The push stops inside level 3 after one of its repositories was pushed: the pipeline's own count leaves that one out.
    [InlineData(new[] { 2, 2, 3 }, new[] { 0, 0, 1 }, UpdateAndPushStatus.PushFailed, 0, 1, 6)]
    // The update fails at a later level while five repositories were already pushed.
    [InlineData(new[] { 3, 2, 4 }, new[] { 3, 2, 0 }, UpdateAndPushStatus.UpdateFailed, 5, 5, 4)]
    public async Task A_partial_update_and_push_says_what_is_pushed_and_what_is_only_committed_and_is_never_replayed(
        int[] committed, int[] pushed, UpdateAndPushStatus status, int reportedPushed, int expectedPushed, int expectedCommittedOnly)
    {
        int[] ids = [];
        var (operations, fake) = Pipeline(
            () => Slice(ids, committed),
            () => Slice(ids, committed).Select((level, i) => level[..pushed[i]]).ToArray(),
            status, "Level failed: the package was not published in time.", reportedPushed, () => ids[..committed.Sum()]);
        await using var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
        var seed = await SeedCleanAsync(server, dotNet: true);
        ids = seed.RepositoryIds;
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", Full));

        var receipt = Payload(await Call(client, "gm_workspace_update_push", new { workspaceId = seed.WorkspaceId, waitMs = 15000 }));

        Assert.Equal("Partial", receipt.GetProperty("outcome").GetString());
        var summary = receipt.GetProperty("summary").GetString()!;
        Assert.Contains($"pushed {expectedPushed}: the pushed ones stay pushed", summary);
        Assert.Contains("Do not run this again as it is", summary);
        Assert.NotEqual("retry", receipt.GetProperty("nextAction").GetString());

        var operationId = receipt.GetProperty("operationId").GetString()!;
        var all = await AllTargetsAsync(client, operationId, "all");
        var pushedTargets = all.Where(t => t.GetProperty("message").GetString()!.StartsWith("pushed (level", StringComparison.Ordinal))
            .Select(t => t.GetProperty("target").GetString()).ToList();
        Assert.Equal(expectedPushed, pushedTargets.Count);

        var problems = await AllTargetsAsync(client, operationId, "problems");
        var committedOnly = problems.Where(t => t.GetProperty("message").GetString()!.Contains("not pushed", StringComparison.Ordinal)).ToList();
        Assert.Equal(expectedCommittedOnly, committedOnly.Count);
        Assert.All(committedOnly, t => Assert.Equal("Partial", t.GetProperty("status").GetString()));
        // Nothing is both: a repository is either on the remote or named as left behind.
        Assert.Empty(committedOnly.Select(t => t.GetProperty("target").GetString()).Intersect(pushedTargets));

        // Reading the outcome again starts nothing: no rollback, resume or replay.
        await Call(client, "gm_operation_status", new { operationId });
        Assert.Single(fake.Calls, c => c == "ExecuteAsync");
    }

    [Fact]
    public async Task The_catalog_offers_no_deploy_undo_discard_or_command_tool_and_the_instructions_say_to_ask()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude",
            McpCapabilities.Default | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive));

        var tools = await client.ListToolsAsync();

        string[] absent = ["deploy", "dispatch", "undo", "revert", "discard", "reset", "force", "exec", "shell", "command", "run_"];
        Assert.All(tools, t => Assert.DoesNotContain(absent, word => t.Name.Contains(word, StringComparison.OrdinalIgnoreCase) && t.Name != "gm_push_execute" && t.Name != "gm_integration_execute"));
        Assert.Contains("missing tool, ask the user", client.ServerInstructions);
        // An unknown tool is a protocol error, never rerouted to a tool that changes something else.
        await Assert.ThrowsAnyAsync<Exception>(() => Call(client, "gm_deploy", new { workspaceId = 1 }));
    }
}
