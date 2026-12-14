using System.Text.Json;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.Application.Documents;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// The slice 1 read tools over real HTTP against a seeded database: what each reports, that unknown is never
/// reported as clean or in sync, that scope and paging hold, and that a refusal is a tool result, not a protocol error.
/// </summary>
public sealed class McpReadToolTests
{
    /// <summary>
    /// alpha with three repositories: repo0 in sync and clean, repo1 two commits ahead with one changed file and an open
    /// pull request, repo2 never scanned. A Feature holds repo0 only, two commits ahead there. hidden is not open to agents.
    /// </summary>
    private sealed record Seed(int WorkspaceId, int ContextId, int FeatureContextId, int HiddenContextId, int[] RepositoryIds, int[] LinkIds);

    private static async Task<Seed> SeedAsync(McpTestServer server)
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: 3);
        var (_, hiddenContextId) = await server.AddWorkspaceAsync("hidden", mcpEnabled: false, repositories: 1);
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[0].WorkspaceRepositoryId,
            BranchName = "main", SyncStatus = RepoSyncStatus.InSync, OutgoingCommits = 0, IncomingCommits = 0, DependencyLevel = 1, HeadCommit = "0123456789abcdef0123",
        });
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[1].WorkspaceRepositoryId,
            BranchName = "topic", SyncStatus = RepoSyncStatus.InSync, OutgoingCommits = 2, IncomingCommits = 0, DependencyLevel = 2,
        });
        db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[0].WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now,
        });
        db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[1].WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now,
            ChangedCount = 1, StagedCount = 1,
        });
        db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[1].WorkspaceRepositoryId, Path = "src/b.cs",
            WorktreeChange = GitChangeKind.Modified, IsTracked = true,
        });
        db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
        {
            WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[1].WorkspaceRepositoryId, Path = "src/a.cs",
            IndexChange = GitChangeKind.Added, IsTracked = true,
        });
        db.WorkspaceRepositoryPullRequests.Add(new WorkspaceRepositoryPullRequest
        {
            WorkspaceRepositoryId = links[1].WorkspaceRepositoryId, PullRequestNumber = 7, State = "open", HtmlUrl = "https://github.com/example-org/alpha-repo1/pull/7", LastCheckedAt = now,
        });
        db.WorkspaceRepositoryCustomDependencies.Add(new WorkspaceRepositoryCustomDependency
        {
            DependentWorkspaceRepositoryId = links[1].WorkspaceRepositoryId, ReferencedWorkspaceRepositoryId = links[0].WorkspaceRepositoryId,
        });
        db.WorkspaceRepositoryCustomDependencies.Add(new WorkspaceRepositoryCustomDependency
        {
            DependentWorkspaceRepositoryId = links[2].WorkspaceRepositoryId, ReferencedWorkspaceRepositoryId = links[1].WorkspaceRepositoryId,
        });

        var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "feature-one", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        var featureContext = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
        db.WorkspaceFeatureContexts.Add(featureContext);
        await db.SaveChangesAsync();
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = featureContext.WorkspaceFeatureContextId, WorkspaceRepositoryId = links[0].WorkspaceRepositoryId,
            WorktreePath = @"C:\example\alpha\features\feature-one\alpha-repo0", State = WorkspaceFeatureRepositoryState.Ready, CreatedAt = now,
        });
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = featureContext.WorkspaceFeatureContextId, WorkspaceRepositoryId = links[1].WorkspaceRepositoryId,
            WorktreePath = @"C:\example\alpha\features\feature-one\alpha-repo1", State = WorkspaceFeatureRepositoryState.Removed, CreatedAt = now,
        });
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = featureContext.WorkspaceFeatureContextId, WorkspaceRepositoryId = links[0].WorkspaceRepositoryId,
            BranchName = "feature-one", SyncStatus = RepoSyncStatus.InSync, OutgoingCommits = 2,
        });
        await db.SaveChangesAsync();

        return new Seed(workspaceId, contextId, featureContext.WorkspaceFeatureContextId, hiddenContextId,
            links.Select(l => l.RepositoryId).ToArray(), links.Select(l => l.WorkspaceRepositoryId).ToArray());
    }

    private static Task<CallToolResult> CallAsync(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private static int[] Ids(JsonElement payload, string array) =>
        payload.GetProperty(array).EnumerateArray().Select(e => e.GetProperty("id").GetInt32()).ToArray();

    [Fact]
    public async Task Status_lists_only_repositories_needing_attention_and_reports_a_never_scanned_one_as_unknown()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId }));

        Assert.Equal("result=matches coverage=complete", status);
        Assert.Equal(3, payload.GetProperty("scopeCount").GetInt32());
        Assert.Equal(2, payload.GetProperty("attentionCount").GetInt32());
        Assert.Equal(1, payload.GetProperty("unknownCount").GetInt32());
        Assert.Equal([seed.RepositoryIds[1], seed.RepositoryIds[2]], Ids(payload, "repositories"));
        var unknown = payload.GetProperty("repositories")[1];
        Assert.Equal("unknown", unknown.GetProperty("sync").GetString());
        Assert.Equal("unknown", unknown.GetProperty("changesState").GetString());

        var (_, all) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, select = "all" }));
        Assert.Equal(seed.RepositoryIds, Ids(all, "repositories"));
        Assert.Equal("0123456789ab", all.GetProperty("repositories")[0].GetProperty("head").GetString());
    }

    [Fact]
    public async Task Status_since_the_current_revision_answers_unchanged_and_a_write_makes_it_answer_again()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var (_, first) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId }));
        var revision = first.GetProperty("stateRevision").GetInt64();

        var (_, unchanged) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, sinceRevision = revision }));
        Assert.True(unchanged.GetProperty("unchanged").GetBoolean());
        Assert.False(unchanged.TryGetProperty("repositories", out _));

        await using (var db = await server.CreateDbAsync())
            await GrayMoon.App.Data.ContextStateRevision.BumpAsync(db, seed.ContextId, CancellationToken.None);
        var (_, changed) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, sinceRevision = revision }));
        Assert.Equal(revision + 1, changed.GetProperty("stateRevision").GetInt64());
        Assert.Equal(2, changed.GetProperty("repositories").GetArrayLength());
    }

    [Fact]
    public async Task Status_pages_with_a_cursor_and_refuses_a_cursor_of_another_query()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (_, page1) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, select = "all", limit = 2 }));
        var cursor = page1.GetProperty("nextCursor").GetString();
        var (_, page2) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, select = "all", limit = 2, cursor }));

        Assert.Equal(seed.RepositoryIds, Ids(page1, "repositories").Concat(Ids(page2, "repositories")).ToArray());
        Assert.False(page2.TryGetProperty("nextCursor", out _));

        var foreign = await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, select = "attention", cursor });
        Assert.True(foreign.IsError);
        Assert.StartsWith("refused reason=CursorStale", McpResultReader.Read(foreign).Status);
    }

    [Fact]
    public async Task A_feature_context_reads_its_own_state_and_only_its_repositories_that_are_not_removed()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (_, payload) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status",
            new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureContextId, select = "all" }));

        var row = Assert.Single(payload.GetProperty("repositories").EnumerateArray());
        Assert.Equal(seed.RepositoryIds[0], row.GetProperty("id").GetInt32());
        Assert.Equal("feature-one", row.GetProperty("branch").GetString());
        Assert.Equal(2, row.GetProperty("outgoing").GetInt32());
        Assert.Equal("unknown", row.GetProperty("changesState").GetString());
    }

    [Fact]
    public async Task A_context_of_another_or_a_hidden_workspace_is_refused_as_a_tool_result()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var foreign = await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, contextId = seed.HiddenContextId });
        Assert.True(foreign.IsError);
        Assert.StartsWith("refused reason=ContextNotFound", McpResultReader.Read(foreign).Status);

        var hiddenWorkspaceId = (await server.CreateDbAsync()).WorkspaceFeatureContexts.Single(c => c.WorkspaceFeatureContextId == seed.HiddenContextId).WorkspaceId;
        var hidden = await CallAsync(client, "gm_workspace_status", new { workspaceId = hiddenWorkspaceId, contextId = seed.HiddenContextId });
        Assert.True(hidden.IsError);
        Assert.StartsWith("refused reason=WorkspaceNotFoundOrInaccessible", McpResultReader.Read(hidden).Status);
    }

    [Fact]
    public async Task Workspace_get_reports_the_profile_the_contexts_and_an_unavailable_worker()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        server.Worker.IsWorkerConnected = false;
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_workspace_get", new { workspaceId = seed.WorkspaceId }));

        Assert.Equal("result=matches coverage=complete", status);
        Assert.Equal("alpha", payload.GetProperty("name").GetString());
        Assert.Equal(3, payload.GetProperty("repositoryCount").GetInt32());
        Assert.Equal(seed.ContextId, payload.GetProperty("workspaceContextId").GetInt32());
        Assert.Equal(1, payload.GetProperty("featureCount").GetInt32());
        Assert.Equal("unavailable", payload.GetProperty("worker").GetString());
        Assert.True(payload.TryGetProperty("profile", out _));
    }

    [Fact]
    public async Task Workspace_get_lists_contexts_only_on_request_with_the_workspace_first_and_counts_only_repositories_not_removed()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (_, plain) = McpResultReader.Read(await CallAsync(client, "gm_workspace_get", new { workspaceId = seed.WorkspaceId }));
        Assert.False(plain.TryGetProperty("contexts", out _));

        var (_, payload) = McpResultReader.Read(await CallAsync(client, "gm_workspace_get", new { workspaceId = seed.WorkspaceId, includeContexts = true }));

        var contexts = payload.GetProperty("contexts").EnumerateArray().ToList();
        Assert.Equal(2, contexts.Count);
        Assert.Equal("workspace", contexts[0].GetProperty("kind").GetString());
        Assert.Equal(seed.ContextId, contexts[0].GetProperty("contextId").GetInt32());
        Assert.Equal(3, contexts[0].GetProperty("repositoryCount").GetInt32());
        Assert.Equal("feature-one", contexts[1].GetProperty("name").GetString());
        Assert.Equal(seed.FeatureContextId, contexts[1].GetProperty("contextId").GetInt32());
        Assert.Equal("ready", contexts[1].GetProperty("state").GetString());
        Assert.Equal(1, contexts[1].GetProperty("repositoryCount").GetInt32());
        Assert.True(contexts[1].GetProperty("removeIncomplete").GetBoolean());
    }

    [Fact]
    public async Task Status_for_named_repositories_lists_a_clean_one_in_full_detail_and_names_ids_outside_the_context()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        // repo0 is clean and in sync: the attention list leaves it out, a targeted read must not.
        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status",
            new { workspaceId = seed.WorkspaceId, repositoryIds = new[] { seed.RepositoryIds[0], seed.RepositoryIds[1], seed.RepositoryIds[2], 999 } }));

        Assert.Equal("result=matches coverage=complete", status);
        Assert.Equal("repositoryIds", payload.GetProperty("select").GetString());
        Assert.Equal(seed.RepositoryIds, Ids(payload, "repositories"));
        Assert.Equal([999], payload.GetProperty("notFound").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(1, payload.GetProperty("unknownCount").GetInt32());
        var rows = payload.GetProperty("repositories");
        Assert.Equal("main", rows[0].GetProperty("branch").GetString());
        Assert.True(rows[0].TryGetProperty("details", out _));
        Assert.Equal(7, rows[1].GetProperty("details").GetProperty("pullRequest").GetProperty("number").GetInt32());
        Assert.Equal("unknown", rows[2].GetProperty("changesState").GetString());

        // The ordinary reads do not carry the detail.
        var (_, all) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, select = "all" }));
        Assert.All(all.GetProperty("repositories").EnumerateArray(), r => Assert.False(r.TryGetProperty("details", out _)));

        var (_, none) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, repositoryIds = new[] { 999 } }));
        Assert.Empty(none.GetProperty("repositories").EnumerateArray());
        Assert.Equal([999], none.GetProperty("notFound").EnumerateArray().Select(e => e.GetInt32()));
    }

    [Fact]
    public async Task Status_refuses_an_empty_selection_and_a_selection_mixed_with_another_mode()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var ids = new[] { seed.RepositoryIds[0] };
        var (_, first) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, limit = 1 }));

        Assert.Contains("EmptySelection", Text(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, repositoryIds = Array.Empty<int>() })));
        Assert.Contains("SelectionConflict", Text(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, repositoryIds = ids, select = "all" })));
        Assert.Contains("SelectionConflict", Text(await CallAsync(client, "gm_workspace_status",
            new { workspaceId = seed.WorkspaceId, repositoryIds = ids, sinceRevision = first.GetProperty("stateRevision").GetInt64() })));
        Assert.Contains("SelectionConflict", Text(await CallAsync(client, "gm_workspace_status",
            new { workspaceId = seed.WorkspaceId, repositoryIds = ids, cursor = first.GetProperty("nextCursor").GetString() })));
    }

    [Fact]
    public async Task Status_unchanged_names_its_selection_and_counts_and_a_cursor_of_another_selection_or_context_is_refused()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var (_, first) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, limit = 1 }));
        var revision = first.GetProperty("stateRevision").GetInt64();
        var cursor = first.GetProperty("nextCursor").GetString();

        var (_, unchanged) = McpResultReader.Read(await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, select = "all", sinceRevision = revision }));
        Assert.True(unchanged.GetProperty("unchanged").GetBoolean());
        Assert.Equal("all", unchanged.GetProperty("select").GetString());
        Assert.Equal(3, unchanged.GetProperty("scopeCount").GetInt32());
        Assert.Equal(2, unchanged.GetProperty("attentionCount").GetInt32());
        Assert.Equal(1, unchanged.GetProperty("unknownCount").GetInt32());

        // The cursor belongs to the attention list of the main context at this revision.
        Assert.True((await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, select = "all", cursor })).IsError);
        Assert.True((await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, contextId = seed.FeatureContextId, cursor })).IsError);
        await using (var db = await server.CreateDbAsync())
            await GrayMoon.App.Data.ContextStateRevision.BumpAsync(db, seed.ContextId, CancellationToken.None);
        Assert.True((await CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, cursor })).IsError);
    }

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task Changes_summary_is_partial_while_a_repository_was_never_scanned()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId }));

        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal([seed.RepositoryIds[1]], Ids(payload, "repositories"));
        Assert.Equal([seed.RepositoryIds[2]], Ids(payload, "unknown"));
    }

    [Fact]
    public async Task Changes_files_page_paths_in_order_and_report_not_ready_for_a_repository_no_scan_could_read()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var one = new[] { seed.RepositoryIds[1] };

        var (_, page1) = McpResultReader.Read(await CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId, detail = "files", repositoryIds = one, limit = 1 }));
        Assert.Equal(2, page1.GetProperty("total").GetInt32());
        var repository = Assert.Single(page1.GetProperty("repositories").EnumerateArray());
        Assert.Equal(seed.RepositoryIds[1], repository.GetProperty("repositoryId").GetInt32());
        var first = Assert.Single(repository.GetProperty("files").EnumerateArray());
        Assert.Equal("src/a.cs", first.GetProperty("path").GetString());
        Assert.Equal("added", first.GetProperty("staged").GetString());
        var cursor = page1.GetProperty("nextCursor").GetString();
        var (_, page2) = McpResultReader.Read(await CallAsync(client, "gm_changes_summary",
            new { workspaceId = seed.WorkspaceId, detail = "files", repositoryIds = one, limit = 1, cursor }));
        var last = Assert.Single(page2.GetProperty("repositories")[0].GetProperty("files").EnumerateArray());
        Assert.Equal("src/b.cs", last.GetProperty("path").GetString());
        Assert.Equal("modified", last.GetProperty("worktree").GetString());

        // A cursor is for one selection, and paging belongs to the file view.
        Assert.True((await CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId, detail = "files", limit = 1, cursor })).IsError);
        Assert.Contains("DetailRequired", Text(await CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId, repositoryIds = one, cursor })));
        Assert.Contains("RefreshWithCursor", Text(await CallAsync(client, "gm_changes_summary",
            new { workspaceId = seed.WorkspaceId, detail = "files", repositoryIds = one, refresh = true, cursor })));
        Assert.Contains("RepositoryNotInContext", Text(await CallAsync(client, "gm_changes_summary",
            new { workspaceId = seed.WorkspaceId, detail = "files", repositoryIds = new[] { seed.RepositoryIds[1], 999 } })));

        // Never scanned: GrayMoon asks for a local scan itself. This one stores nothing, so the answer stays "not ready".
        var (status, notReady) = McpResultReader.Read(await CallAsync(client, "gm_changes_summary",
            new { workspaceId = seed.WorkspaceId, detail = "files", repositoryIds = new[] { seed.RepositoryIds[2] } }));
        Assert.Equal("result=not_ready coverage=unknown", status);
        Assert.Equal("NotScanned", notReady.GetProperty("reason").GetString());
        Assert.Contains(server.Scanner.Scans, scan => scan.RepositoryIds is not null && scan.RepositoryIds.SequenceEqual([seed.RepositoryIds[2]]));
    }

    [Fact]
    public async Task Changes_files_without_repositories_cover_the_whole_context_and_never_call_an_unscanned_one_clean()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId, detail = "files" }));

        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal(2, payload.GetProperty("total").GetInt32());
        Assert.Equal([seed.RepositoryIds[1]], payload.GetProperty("repositories").EnumerateArray().Select(r => r.GetProperty("repositoryId").GetInt32()));
        Assert.Equal([seed.RepositoryIds[2]], Ids(payload, "unknown"));
        Assert.False(payload.TryGetProperty("clean", out _));
    }

    [Fact]
    public async Task Changes_counts_account_for_every_named_repository_as_changed_clean_unknown_or_not_found()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_changes_summary",
            new { workspaceId = seed.WorkspaceId, repositoryIds = new[] { seed.RepositoryIds[0], seed.RepositoryIds[1], seed.RepositoryIds[2], 999 } }));

        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal([seed.RepositoryIds[1]], Ids(payload, "repositories"));
        Assert.Equal(1, payload.GetProperty("repositories")[0].GetProperty("staged").GetInt32());
        Assert.False(payload.GetProperty("repositories")[0].TryGetProperty("files", out _));
        Assert.Equal([seed.RepositoryIds[0]], Ids(payload, "clean"));
        Assert.Equal([seed.RepositoryIds[2]], Ids(payload, "unknown"));
        Assert.Equal([999], payload.GetProperty("notFound").EnumerateArray().Select(e => e.GetInt32()));
    }

    [Fact]
    public async Task Changes_summary_scans_a_never_scanned_repository_itself_and_refresh_reads_local_git_without_a_sync()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        var scanned = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        server.Scanner.OnScan = async (contextId, repositoryIds) =>
        {
            // What the Worker's status scan stores for the third repository, which had no status row.
            await using var db = await server.CreateDbAsync();
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == seed.RepositoryIds[2]);
            if (!await db.WorkspaceGitContextRepositoryStatuses.AnyAsync(x => x.WorkspaceFeatureContextId == contextId && x.WorkspaceRepositoryId == link.WorkspaceRepositoryId))
            {
                db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
                {
                    WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorkerScannedAt = scanned, PersistedAt = scanned, ChangedCount = 3,
                });
                await db.SaveChangesAsync();
            }
        };
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId }));

        Assert.Equal("result=matches coverage=complete", status);
        Assert.Equal([seed.RepositoryIds[1], seed.RepositoryIds[2]], Ids(payload, "repositories").Order());
        Assert.Equal("local_git", payload.GetProperty("source").GetString());
        var only = Assert.Single(server.Scanner.Scans);
        Assert.Equal([seed.RepositoryIds[2]], only.RepositoryIds!);

        // Nothing is unknown now, so a plain read touches no Worker; refresh asks for the named repositories only.
        var (_, stored) = McpResultReader.Read(await CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId }));
        Assert.Equal("stored", stored.GetProperty("source").GetString());
        Assert.Single(server.Scanner.Scans);
        await CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId, refresh = true, repositoryIds = new[] { seed.RepositoryIds[0] } });
        Assert.Equal([seed.RepositoryIds[0]], server.Scanner.Scans[1].RepositoryIds!);
    }

    [Fact]
    public async Task Repository_search_ranks_exact_first_treats_wildcards_literally_and_is_partial_until_the_catalog_is_complete()
    {
        await using var server = await McpTestServer.StartAsync(deferredTools: true);
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_repository_search", new { workspaceId = seed.WorkspaceId, query = "alpha-repo1" }));
        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal("CatalogNotRefreshedCompletely", payload.GetProperty("reason").GetString());
        var top = payload.GetProperty("repositories")[0];
        Assert.Equal("alpha-repo1", top.GetProperty("name").GetString());
        Assert.Equal("exact", top.GetProperty("match").GetString());
        Assert.True(top.GetProperty("inWorkspace").GetBoolean());

        await using (var db = await server.CreateDbAsync())
            await db.Connectors.ExecuteUpdateAsync(s => s.SetProperty(c => c.CatalogCompleteAtUtc, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));

        var (wildcardStatus, wildcard) = McpResultReader.Read(await CallAsync(client, "gm_repository_search", new { workspaceId = seed.WorkspaceId, query = "alpha_repo" }));
        Assert.Equal("result=no_match coverage=complete", wildcardStatus);
        Assert.Equal(0, wildcard.GetProperty("matchCount").GetInt32());

        var (_, outside) = McpResultReader.Read(await CallAsync(client, "gm_repository_search", new { workspaceId = seed.WorkspaceId, query = "repo", inWorkspace = false }));
        Assert.Equal(["hidden-repo0"], outside.GetProperty("repositories").EnumerateArray().Select(r => r.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Dependencies_report_levels_and_the_transitive_impact_of_a_repository()
    {
        await using var server = await McpTestServer.StartAsync();
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_workspace_dependencies",
            new { workspaceId = seed.WorkspaceId, repositoryId = seed.RepositoryIds[0], includeEdges = true }));

        Assert.Equal("result=matches coverage=complete", status);
        Assert.Equal(2, payload.GetProperty("edgeCount").GetInt32());
        var impact = payload.GetProperty("impact");
        Assert.Equal([seed.RepositoryIds[1], seed.RepositoryIds[2]], Ids(impact, "affected"));
        Assert.Equal(0, impact.GetProperty("dependsOn").GetArrayLength());
        Assert.Equal(1, payload.GetProperty("levels")[0].GetProperty("level").GetInt32());

        var outside = await CallAsync(client, "gm_workspace_dependencies", new { workspaceId = seed.WorkspaceId, repositoryId = 999 });
        Assert.True(outside.IsError);
    }

    [Fact]
    public void Downstream_traversal_stops_on_a_cycle()
    {
        var edges = new[] { new RepositoryDependencyEdge(2, 1), new RepositoryDependencyEdge(3, 2), new RepositoryDependencyEdge(1, 3) };

        Assert.Equal([2, 3], WorkspaceDependenciesTool.Downstream(edges, 1));
    }

    [Fact]
    public async Task Pull_request_list_filters_by_state()
    {
        await using var server = await McpTestServer.StartAsync(deferredTools: true);
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (_, open) = McpResultReader.Read(await CallAsync(client, "gm_pull_request_list", new { workspaceId = seed.WorkspaceId, state = "open" }));
        Assert.Equal(7, Assert.Single(open.GetProperty("pullRequests").EnumerateArray()).GetProperty("number").GetInt32());

        var (status, _) = McpResultReader.Read(await CallAsync(client, "gm_pull_request_list", new { workspaceId = seed.WorkspaceId, state = "merged" }));
        Assert.Equal("result=no_match coverage=complete", status);
    }

    [Fact]
    public async Task Documents_report_a_missing_catalog_as_not_ready_and_search_a_partial_one_as_partial()
    {
        await using var server = await McpTestServer.StartAsync(deferredTools: true);
        var seed = await SeedAsync(server);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (missing, _) = McpResultReader.Read(await CallAsync(client, "gm_documents_search", new { workspaceId = seed.WorkspaceId }));
        Assert.Equal("result=not_ready coverage=unknown", missing);

        server.Documents.Catalog = new DocumentCatalogSnapshot(DocumentStates.Ready, null,
            [new("docs/guide.md", 2), new("README.md", 1), new("docs/guides/other.md", 3)], 10, LastScanWasPartial: true);
        var (status, payload) = McpResultReader.Read(await CallAsync(client, "gm_documents_search", new { workspaceId = seed.WorkspaceId, query = "guide" }));

        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal(["docs/guide.md", "docs/guides/other.md"], payload.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task Documents_read_serves_only_catalogued_paths_and_never_asks_the_worker_for_another()
    {
        await using var server = await McpTestServer.StartAsync(deferredTools: true);
        var seed = await SeedAsync(server);
        server.Documents.Catalog = new DocumentCatalogSnapshot(DocumentStates.Ready, null, [new("docs/guide.md", 1)], 1, false);
        server.Documents.Files["docs/guide.md"] = "# Guide";
        server.Documents.Files["../secret.md"] = "must never be read";
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var (_, payload) = McpResultReader.Read(await CallAsync(client, "gm_documents_read", new { workspaceId = seed.WorkspaceId, path = "docs/guide.md" }));
        Assert.Equal("# Guide", payload.GetProperty("content").GetString());

        foreach (var path in new[] { "../secret.md", "DOCS/guide.md", @"C:\example\alpha\docs\guide.md" })
        {
            var refused = await CallAsync(client, "gm_documents_read", new { workspaceId = seed.WorkspaceId, path });
            Assert.True(refused.IsError);
            Assert.StartsWith("refused reason=DocumentNotInCatalog", McpResultReader.Read(refused).Status);
        }

        Assert.Equal(["docs/guide.md"], server.Documents.FileReads);
    }
}
