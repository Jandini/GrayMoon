using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.Application.Ai;
using GrayMoon.Common.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>The evidence view of gm_workspace_status: the repositories a commit would take, small, redacted and without code.</summary>
public sealed class McpEvidenceViewTests
{
    private const string Secret = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";

    private static Task<CallToolResult> Call(McpClient client, object arguments) =>
        client.CallToolAsync("gm_workspace_status", JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static int[] Ids(JsonElement payload, string list) =>
        payload.TryGetProperty(list, out var items) ? [.. items.EnumerateArray().Select(i => i.GetProperty("id").GetInt32())] : [];

    private sealed class Fixture(McpTestServer server, int workspaceId, List<int> repositoryIds, List<object?[]> calls) : IAsyncDisposable
    {
        public McpTestServer Server => server;
        public int WorkspaceId => workspaceId;
        public List<int> RepositoryIds => repositoryIds;
        public List<object?[]> Calls => calls;
        public int[] Collected => [.. ((IReadOnlyList<GitEvidenceRepositoryScope>)Assert.Single(calls)[4]!).Select(s => s.RepositoryId)];

        public ValueTask DisposeAsync() => server.DisposeAsync();

        /// <summary>One repository per entry: staged, changed and conflicted counts; null leaves it never scanned.</summary>
        public static async Task<Fixture> StartAsync(params (int Staged, int Changed, int Conflicts)?[] repositories)
        {
            var calls = new List<object?[]>();
            var (operations, _) = McpFake<IWorkspaceAiGenerationOperations>.Create(new()
            {
                ["CollectEvidenceAsync"] = args =>
                {
                    calls.Add(args);
                    var scopes = (IReadOnlyList<GitEvidenceRepositoryScope>)args[4]!;
                    return Task.FromResult(new GitEvidenceCollection([.. scopes.Select(s => Evidence(s.RepositoryId))], null));
                },
            });
            var server = await McpTestServer.StartAsync(s => s.AddSingleton(operations));
            var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: repositories.Length);
            await using var db = await server.CreateDbAsync();
            var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
            var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < links.Count; i++)
            {
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, BranchName = "topic",
                });
                if (repositories[i] is not { } counts)
                    continue;
                db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now,
                    StagedCount = counts.Staged, ChangedCount = counts.Changed, ConflictCount = counts.Conflicts,
                });
            }

            await db.SaveChangesAsync();
            return new Fixture(server, workspaceId, [.. links.Select(l => l.RepositoryId)], calls);
        }

        private static RepositoryGitEvidence Evidence(int repositoryId) => new()
        {
            RepositoryId = repositoryId,
            RepositoryName = $"repo-{repositoryId}",
            TotalFiles = 40,
            TotalAdded = 80,
            TotalDeleted = 5,
            Files =
            [
                new GitEvidenceFile { Path = "src/Config.cs", Change = GitEvidenceChange.Modified, Added = 2, Deleted = 1, Patch = "+var marker = 1;\n" },
                new GitEvidenceFile { Path = $"keys/{Secret}.txt", Change = GitEvidenceChange.Added, Added = 1 },
                .. Enumerable.Range(0, 33).Select(i => new GitEvidenceFile { Path = $"src/File{i}.cs", Change = GitEvidenceChange.Modified, Added = 1 }),
            ],
        };
    }

    [Fact]
    public async Task Evidence_covers_the_repositories_a_commit_would_take_without_code_or_secrets()
    {
        await using var f = await Fixture.StartAsync((0, 2, 0), (0, 0, 0), (0, 1, 0));
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", McpCapabilities.Read));

        var result = await Call(client, new { workspaceId = f.WorkspaceId, view = "evidence" });
        var (status, payload) = McpResultReader.Read(result);

        Assert.Equal("result=matches coverage=complete", status);
        Assert.Equal([f.RepositoryIds[0], f.RepositoryIds[2]], f.Collected);
        Assert.Equal(GitCommitEvidenceMode.All, (GitCommitEvidenceMode)f.Calls[0][3]!);
        Assert.Equal("all", payload.GetProperty("mode").GetString());
        // It reads local Git itself, so changes made since the last scan are in it.
        Assert.Single(f.Server.Scanner.Scans);
        var repository = payload.GetProperty("repositories")[0];
        Assert.Equal((40, 80, 5), (repository.GetProperty("totalFiles").GetInt32(), repository.GetProperty("added").GetInt32(), repository.GetProperty("deleted").GetInt32()));
        Assert.Equal(30, repository.GetProperty("files").GetArrayLength());
        Assert.Equal(10, repository.GetProperty("filesNotListed").GetInt32());
        Assert.DoesNotContain("marker", Text(result));
        Assert.DoesNotContain(Secret, Text(result));
        Assert.True(Text(result).Length < 6_000, $"{Text(result).Length} characters");
    }

    [Fact]
    public async Task With_anything_staged_only_the_staged_repositories_are_described_as_the_commit_does()
    {
        await using var f = await Fixture.StartAsync((0, 2, 0), (1, 3, 0));
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", McpCapabilities.Read));

        var (_, payload) = McpResultReader.Read(await Call(client, new { workspaceId = f.WorkspaceId, view = "evidence" }));

        Assert.Equal("staged", payload.GetProperty("mode").GetString());
        Assert.Equal([f.RepositoryIds[1]], f.Collected);
        Assert.Equal(GitCommitEvidenceMode.Staged, (GitCommitEvidenceMode)f.Calls[0][3]!);
    }

    [Fact]
    public async Task A_conflicted_or_unread_repository_is_named_and_does_not_hide_the_others()
    {
        await using var f = await Fixture.StartAsync((0, 1, 0), (0, 1, 1), null);
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", McpCapabilities.Read));

        var (status, payload) = McpResultReader.Read(await Call(client, new { workspaceId = f.WorkspaceId, view = "evidence" }));

        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal([f.RepositoryIds[0]], f.Collected);
        Assert.Equal([f.RepositoryIds[1]], Ids(payload, "leftOut"));
        Assert.Equal([f.RepositoryIds[2]], Ids(payload, "unknown"));
    }

    /// <summary>The commit leaves it out, so its old staged files say nothing about what the commit would take.</summary>
    [Fact]
    public async Task The_mode_does_not_follow_a_repository_whose_last_read_failed()
    {
        await using var f = await Fixture.StartAsync((1, 0, 0), (0, 2, 0));
        await using (var db = await f.Server.CreateDbAsync())
        {
            await db.WorkspaceGitContextRepositoryStatuses.Where(s => s.StagedCount == 1)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.SnapshotVersion, 10).SetProperty(r => r.LastErrorCode, "GitStatusFailed").SetProperty(r => r.LastErrorVersion, 11));
        }

        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", McpCapabilities.Read));

        var (_, payload) = McpResultReader.Read(await Call(client, new { workspaceId = f.WorkspaceId, view = "evidence" }));

        Assert.Equal("all", payload.GetProperty("mode").GetString());
        Assert.Equal([f.RepositoryIds[1]], f.Collected);
        Assert.Equal([f.RepositoryIds[0]], Ids(payload, "unknown"));
    }

    [Fact]
    public async Task Nothing_to_commit_and_a_foreign_repository_collect_nothing()
    {
        await using var f = await Fixture.StartAsync([(0, 0, 0)]);
        await using var client = await f.Server.ConnectAsync(await f.Server.GrantAsync("claude", McpCapabilities.Read));

        var (status, _) = McpResultReader.Read(await Call(client, new { workspaceId = f.WorkspaceId, view = "evidence" }));
        var foreign = await Call(client, new { workspaceId = f.WorkspaceId, view = "evidence", repositoryIds = new[] { 999 } });
        var paged = await Call(client, new { workspaceId = f.WorkspaceId, view = "evidence", limit = 5 });

        Assert.Equal("result=no_match coverage=complete", status);
        Assert.Contains("RepositoryNotInContext", Text(foreign));
        Assert.Contains("NotForThisView", Text(paged));
        Assert.Empty(f.Calls);
    }

    [Fact]
    public void Fewer_files_are_listed_for_each_repository_as_their_number_grows()
    {
        Assert.Equal(30, McpEvidenceView.FilesFor(20));
        Assert.Equal(15, McpEvidenceView.FilesFor(40));
        Assert.Equal(3, McpEvidenceView.FilesFor(1_000));
    }
}
