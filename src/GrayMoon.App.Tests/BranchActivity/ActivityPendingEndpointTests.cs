using System.Net;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using System.Data.Common;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The uncommitted files of a repository, from the scan of the Worker to the answer the map reads.</summary>
public sealed class ActivityPendingEndpointTests
{
    private const GitChangeKind None = GitChangeKind.None;

    private static GitChangeEntry Entry(string path, GitChangeKind index, GitChangeKind worktree, string? from = null, bool isConflicted = false, GitFileStamp? stamp = null) =>
        new() { Stamp = stamp, Path = path, OriginalPath = from, IndexChange = index, WorktreeChange = worktree, IsTracked = worktree != GitChangeKind.Untracked, IsConflicted = isConflicted };

    private static string[] Paths(int count) => [.. Enumerable.Range(0, count).Select(i => $"src/{i:D5}.cs")];

    private static Task<ActivityPendingFiles> PendingAsync(ActivityServer server, WorkspaceFeatureContextId? context = null, int? repositoryId = null) =>
        server.GetAsync<ActivityPendingFiles>($"pending/{repositoryId ?? server.Rig.Ctx.RepositoryId}", context);

    /// <summary>The names and the order here are what the script reads.</summary>
    [Fact]
    public async Task The_answer_is_exactly_this()
    {
        await using var server = await ActivityServer.StartAsync();
        var head = Rig.Sha("head");
        var version = new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc).Ticks + 7;
        await server.Rig.StoreAsync(server.Rig.Workspace, version, head,
        [
            Entry("src/new name.cs", GitChangeKind.Renamed, GitChangeKind.Modified, from: "src/old.cs", stamp: new GitFileStamp(version - 5, 12)),
            Entry("<b>.txt", None, GitChangeKind.Untracked),
        ]);

        using var response = await server.Http.GetAsync(server.Url($"pending/{server.Rig.Ctx.RepositoryId}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            $$"""
            {"schemaVersion":1,"contextId":{{server.Rig.Workspace.Value}},"repositoryId":{{server.Rig.Ctx.RepositoryId}},"state":"Known","version":"{{version}}","gap":"{{server.Rig.Workspace.Value}}:0.0","headSha":"{{head}}","count":2,"entries":[{"path":"\u003Cb\u003E.txt","oldPath":null,"kind":"A","isStaged":false,"isChanged":true,"isConflicted":false,"stamp":null},{"path":"src/new name.cs","oldPath":"src/old.cs","kind":"R","isStaged":true,"isChanged":true,"isConflicted":false,"stamp":"{{version - 5}}-12"}]}
            """,
            await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl!.NoCache);
        Assert.NotNull(response.Headers.ETag);
        Assert.Empty(server.Rig.Ctx.WorkerBridge.Calls);
    }

    [Theory]
    [InlineData(None, GitChangeKind.Untracked, "A")]
    [InlineData(GitChangeKind.Added, None, "A")]
    [InlineData(GitChangeKind.Added, GitChangeKind.Modified, "A")]
    [InlineData(GitChangeKind.Added, GitChangeKind.Deleted, "A")]
    [InlineData(None, GitChangeKind.Added, "A")]
    [InlineData(GitChangeKind.Modified, None, "M")]
    [InlineData(None, GitChangeKind.Modified, "M")]
    [InlineData(GitChangeKind.Modified, GitChangeKind.Modified, "M")]
    [InlineData(GitChangeKind.Modified, GitChangeKind.Deleted, "D")]
    [InlineData(GitChangeKind.Deleted, None, "D")]
    [InlineData(None, GitChangeKind.Deleted, "D")]
    [InlineData(GitChangeKind.Renamed, GitChangeKind.Modified, "R")]
    [InlineData(GitChangeKind.Copied, None, "C")]
    [InlineData(None, GitChangeKind.TypeChanged, "T")]
    [InlineData(GitChangeKind.Unmerged, GitChangeKind.Unmerged, "M", true)]
    [InlineData(GitChangeKind.Added, GitChangeKind.Added, "M", true)]
    [InlineData(GitChangeKind.Deleted, GitChangeKind.Deleted, "D", true)]
    public async Task Each_path_has_one_kind_compared_with_the_last_commit(GitChangeKind index, GitChangeKind worktree, string kind, bool isConflicted = false)
    {
        await using var server = await ActivityServer.StartAsync();
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"), [Entry("a.txt", index, worktree, isConflicted: isConflicted)]);

        var entry = Assert.Single((await PendingAsync(server)).Entries!);

        Assert.Equal(new ActivityPendingEntry("a.txt", null, kind, index != None, worktree != None, isConflicted, null), entry);
    }

    [Fact]
    public async Task A_path_that_Git_names_twice_is_one_entry_and_they_come_by_path()
    {
        await using var server = await ActivityServer.StartAsync();
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"),
        [
            Entry("b.txt", None, GitChangeKind.Modified), Entry("twice.txt", GitChangeKind.Deleted, None), Entry("a/z.txt", None, GitChangeKind.Modified),
            Entry("B.txt", None, GitChangeKind.Modified), Entry("twice.txt", None, GitChangeKind.Untracked, stamp: new GitFileStamp(7, 3)),
        ]);

        var answer = await PendingAsync(server);

        Assert.Equal(["B.txt", "a/z.txt", "b.txt", "twice.txt"], answer.Entries!.Select(e => e.Path));
        Assert.Equal(new ActivityPendingEntry("twice.txt", null, "M", true, true, false, "7-3"), answer.Entries![^1]);
        Assert.Equal(4, answer.Count);
    }

    /// <summary>
    /// The page asked for the list before the Worker went away, and is answered after it came back: no status told it of that time yet.
    /// So the list says itself that it is from the other side of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_list_that_overtakes_the_status_tells_the_gap_itself(bool isPause)
    {
        await using var server = await ActivityServer.StartAsync();
        var worker = server.Rig.Ctx.Resolve<WorkerConnectionTracker>();
        worker.OnWorkerConnected("old");
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"), "a.txt");
        var before = await PendingAsync(server);

        if (isPause)
            server.Rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(server.Rig.Ctx.WorkspaceId, server.Rig.Workspace.Value).Dispose();
        else
        {
            worker.OnWorkerConnected("new");
            worker.OnWorkerDisconnected("old");
        }

        var notScanned = await PendingAsync(server);
        await server.Rig.StoreAsync(server.Rig.Workspace, 6, Rig.Sha("head"), "a.txt", "b.txt");
        var after = await PendingAsync(server);

        Assert.Equal(("5", null), (notScanned.Version, notScanned.Gap));
        Assert.NotNull(before.Gap);
        Assert.NotNull(after.Gap);
        Assert.NotEqual(before.Gap, after.Gap);
    }

    /// <summary>Git has one line more here than there are paths.</summary>
    [Fact]
    public async Task The_limit_is_one_of_paths()
    {
        await using var server = await ActivityServer.StartAsync();
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"),
            [.. Paths(1500).Select(p => Entry(p, None, GitChangeKind.Untracked)), Entry(Paths(1)[0], GitChangeKind.Deleted, None)]);

        var answer = await PendingAsync(server);

        Assert.Equal(("Known", 1500, 1500), (answer.State, answer.Count, answer.Entries?.Count));
    }

    [Fact]
    public async Task A_second_save_of_a_file_has_a_higher_version_and_another_stamp()
    {
        await using var server = await ActivityServer.StartAsync();
        async Task<ActivityPendingFiles> StoredAsync(long version, GitFileStamp? stamp)
        {
            await server.Rig.StoreAsync(server.Rig.Workspace, version, Rig.Sha("one"),
                [Entry("a.cs", None, GitChangeKind.Modified, stamp: new GitFileStamp(1, 1)), Entry("b.cs", None, GitChangeKind.Modified, stamp: stamp)]);
            return await PendingAsync(server);
        }

        var answers = new[]
        {
            await StoredAsync(10, new GitFileStamp(100, 5)), await StoredAsync(20, new GitFileStamp(100, 5)), await StoredAsync(30, new GitFileStamp(101, 5)),
            await StoredAsync(40, new GitFileStamp(101, 6)), await StoredAsync(50, new GitFileStamp(101, 6)), await StoredAsync(60, null), await StoredAsync(70, null),
        };

        Assert.Equal(["10 100-5", "10 100-5", "30 101-5", "40 101-6", "40 101-6", "60 ", "60 "], answers.Select(a => $"{a.Version} {a.Entries![1].Stamp}"));
        Assert.All(answers, a => Assert.Equal("1-1", a.Entries![0].Stamp));
    }

    /// <summary>A list with the version of the one before it: the map would never ask again. Read when a scan is stored and its handler still works.</summary>
    [Fact]
    public async Task At_every_moment_the_list_comes_with_its_own_version()
    {
        var hook = new AtCommit();
        await using var server = await ActivityServer.StartAsync(configureDb: o => o.AddInterceptors(hook));
        var seen = new List<string>();
        hook.Action = async () => seen.Add(await TextAsync());
        async Task<string> TextAsync() => await PendingAsync(server) is var answer ? $"{answer.Version} {Assert.Single(answer.Entries!).Path}" : "";

        foreach (var (version, path) in new[] { (10, "a.cs"), (20, "a.cs"), (30, "b.cs"), (40, "b.cs"), (50, "a.cs") })
        {
            await server.Rig.StoreAsync(server.Rig.Workspace, version, Rig.Sha("one"), path);
            seen.Add(await TextAsync());
        }

        Assert.True(seen.Count >= 2 * 5, "It has to look during each scan and after it.");
        Assert.Equal(["10 a.cs", "30 b.cs", "50 a.cs"], seen.Where((text, i) => i == 0 || seen[i - 1] != text));
    }

    /// <summary>
    /// The Worker counts from its clock. After a restart with the clock set back its scans are refused until it is past the stored one, so
    /// the list stays the old one with the old version for that time.
    /// </summary>
    [Fact]
    public async Task A_Worker_that_counts_from_a_lower_number_never_brings_a_version_back()
    {
        await using var server = await ActivityServer.StartAsync();
        var seen = new List<string>();
        foreach (var (version, path) in new[] { (100, "a.cs"), (200, "a.cs"), (50, "b.cs"), (150, "b.cs"), (200, "b.cs"), (201, "b.cs"), (202, "a.cs") })
        {
            await server.Rig.StoreAsync(server.Rig.Workspace, version, Rig.Sha("one"), path);
            var answer = await PendingAsync(server);
            seen.Add($"{answer.Version} {Assert.Single(answer.Entries!).Path}");
        }

        Assert.Equal(["100 a.cs", "100 a.cs", "100 a.cs", "100 a.cs", "100 a.cs", "201 b.cs", "202 a.cs"], seen);
    }

    /// <summary>Stored by a version of the App that did not count yet.</summary>
    [Fact]
    public async Task A_scan_without_a_number_of_paths_is_unknown_until_the_next_one()
    {
        await using var server = await ActivityServer.StartAsync();
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"), "a.cs");
        await using (var db = await server.Rig.OpenDbAsync())
            await db.WorkspaceGitContextRepositoryStatuses.ExecuteUpdateAsync(s => s.SetProperty(r => r.PathCount, (int?)null));

        var before = await PendingAsync(server);
        await server.Rig.StoreAsync(server.Rig.Workspace, 6, Rig.Sha("head"), "a.cs");
        var after = await PendingAsync(server);

        Assert.Equal(("Unknown", "5", null, null), (before.State, before.Version, before.Count, before.Entries));
        Assert.Equal(("Known", "5", 1), (after.State, after.Version, after.Count));
    }

    [Fact]
    public async Task The_files_are_read_only_when_the_answer_has_them()
    {
        var reads = new FileReads();
        await using var server = await ActivityServer.StartAsync(configureDb: o => o.AddInterceptors(reads));
        var rig = server.Rig;
        var ids = new List<int> { rig.Ctx.RepositoryId };
        for (var i = 1; i < 5; i++)
            ids.Add(await server.AddRepositoryAsync($"lib-{i}"));
        foreach (var id in ids)
            await rig.StoreAsync(rig.Workspace, 5, Rig.Sha("head"), [.. Paths(1500).Select(p => Entry(p, None, GitChangeKind.Modified))], id);
        async Task<string> StateAsync(int id)
        {
            reads.Count = 0;
            return $"{(await PendingAsync(server, repositoryId: id)).State} {(reads.Count > 0 ? "read" : "not read")}";
        }

        Assert.Equal("Known read", await StateAsync(ids[0]));
        Assert.Equal("TooMany not read", await StateAsync(ids[4]));
        await rig.StoreAsync(rig.Workspace, 6, Rig.Sha("head"), [.. Paths(1501).Select(p => Entry(p, None, GitChangeKind.Modified))], ids[3]);
        Assert.Equal("TooMany not read", await StateAsync(ids[3]));
        using (rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(rig.Ctx.WorkspaceId, rig.Workspace.Value))
            Assert.Equal("Unknown not read", await StateAsync(ids[0]));
    }

    [Fact]
    public async Task The_version_rises_with_another_list_or_commit_and_not_with_the_same_ones()
    {
        await using var server = await ActivityServer.StartAsync();
        var rig = server.Rig;
        async Task<ActivityPendingFiles> StoredAsync(long version, string head, int? insertions, params string[] paths)
        {
            await rig.StoreAsync(rig.Workspace, version, Rig.Sha(head), [.. paths.Select(p => Entry(p, None, GitChangeKind.Modified))], insertions: insertions);
            return await PendingAsync(server);
        }

        var first = await StoredAsync(10, "one", null, "a.cs");
        var same = await StoredAsync(20, "one", null, "a.cs");
        var otherLineCount = await StoredAsync(30, "one", 99, "a.cs");
        var other = await StoredAsync(40, "one", null, "b.cs");
        var back = await StoredAsync(50, "one", null, "a.cs");
        var committed = await StoredAsync(60, "two", null, "a.cs");

        Assert.Equal(["10", "10", "10", "40", "50", "60"], new[] { first, same, otherLineCount, other, back, committed }.Select(a => a.Version));
        Assert.Equal((Rig.Sha("two"), "a.cs"), (committed.HeadSha, Assert.Single(committed.Entries!).Path));
    }

    [Theory]
    [InlineData(1500, "Known")]
    [InlineData(1501, "TooMany")]
    public async Task A_repository_with_too_many_files_has_a_number_and_no_list(int count, string state)
    {
        await using var server = await ActivityServer.StartAsync();
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"), Paths(count));

        var answer = await PendingAsync(server);

        Assert.Equal((state, (int?)count, state == "Known" ? count : (int?)null), (answer.State, answer.Count, answer.Entries?.Count));
        Assert.Equal(Rig.Sha("head"), answer.HeadSha);
    }

    [Fact]
    public async Task Over_the_limit_of_the_context_the_shortest_lists_are_given()
    {
        await using var server = await ActivityServer.StartAsync();
        var ids = new List<int> { server.Rig.Ctx.RepositoryId };
        for (var i = 1; i < 5; i++)
            ids.Add(await server.AddRepositoryAsync($"lib-{i}"));
        // 1400 + 1500 + 1500 + 1500 = 5900, and the longest of all is over its own limit and takes nothing from the others.
        int[] counts = [1500, 1400, 1500, 1501, 1500];
        for (var i = 0; i < ids.Count; i++)
            await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"), [.. Paths(counts[i]).Select(p => Entry(p, None, GitChangeKind.Modified))], ids[i]);
        async Task<string[]> StatesAsync()
        {
            var states = new List<string>();
            foreach (var id in ids)
                states.Add((await PendingAsync(server, repositoryId: id)).State);
            return [.. states];
        }

        Assert.Equal(["Known", "Known", "Known", "TooMany", "Known"], await StatesAsync());
        // Together exactly the limit, then one more. Of equal ones the first repository is given.
        await server.Rig.StoreAsync(server.Rig.Workspace, 6, Rig.Sha("head"), [.. Paths(1500).Select(p => Entry(p, None, GitChangeKind.Modified))], ids[1]);
        Assert.Equal(["Known", "Known", "Known", "TooMany", "Known"], await StatesAsync());
        ids.Add(await server.AddRepositoryAsync("lib-5"));
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"), [Entry("one.cs", None, GitChangeKind.Modified)], ids[5]);
        Assert.Equal(["Known", "Known", "Known", "TooMany", "TooMany", "Known"], await StatesAsync());
    }

    [Fact]
    public async Task What_is_not_known_now_has_no_list()
    {
        await using var server = await ActivityServer.StartAsync();
        var rig = server.Rig;
        var never = await PendingAsync(server);
        await rig.StoreAsync(rig.Workspace, 5, Rig.Sha("head"), "a.cs");
        var pause = rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(rig.Ctx.WorkspaceId, rig.Workspace.Value);
        var paused = await PendingAsync(server);
        pause.Dispose();
        rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        var away = await PendingAsync(server);
        rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        var back = await PendingAsync(server);
        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceGitContextRepositoryStatuses.ExecuteUpdateAsync(s => s.SetProperty(r => r.LastErrorCode, "ScanFailed"));
        var failed = await PendingAsync(server);

        Assert.Equal(("Unknown", null, null, null), (never.State, never.Version, never.HeadSha, never.Count));
        foreach (var unknown in new[] { never, paused, away, failed })
            Assert.Equal(("Unknown", null, null), (unknown.State, unknown.Count, unknown.Entries));
        Assert.Equal(back.Version, away.Version);
        Assert.Equal("a.cs", Assert.Single(back.Entries!).Path);
    }

    [Fact]
    public async Task A_clean_repository_has_an_empty_list_also_before_its_first_commit()
    {
        await using var server = await ActivityServer.StartAsync();
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, null);

        var answer = await PendingAsync(server);

        Assert.Equal(("Known", 0, null), (answer.State, answer.Count, answer.HeadSha));
        Assert.Empty(answer.Entries!);
    }

    [Fact]
    public async Task A_Feature_has_its_own_files_and_a_read_only_repository_is_like_any_other()
    {
        await using var server = await ActivityServer.StartAsync();
        var feature = await server.Rig.AddFeatureAsync("feat", pinnedTag: "v1", isSnapshot: true);
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"), "workspace.cs");
        await server.Rig.StoreAsync(feature, 5, Rig.Sha("tag"), "feature.cs");

        Assert.Equal("workspace.cs", Assert.Single((await PendingAsync(server)).Entries!).Path);
        var answer = await PendingAsync(server, feature);
        Assert.Equal((feature.Value, Rig.Sha("tag"), "feature.cs"), (answer.ContextId, answer.HeadSha, Assert.Single(answer.Entries!).Path));
    }

    [Fact]
    public async Task What_is_not_in_the_context_or_not_in_the_Workspace_is_not_found()
    {
        await using var server = await ActivityServer.StartAsync();
        var rig = server.Rig;
        var feature = await rig.AddFeatureAsync("feat");
        await rig.StoreAsync(rig.Workspace, 5, Rig.Sha("head"), "a.cs");
        await rig.StoreAsync(feature, 5, Rig.Sha("head"), "secret.cs");
        int otherWorkspace;
        await using (var db = await rig.OpenDbAsync())
        {
            var other = new Workspace { Name = "other" };
            db.Workspaces.Add(other);
            db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { Workspace = other, RepositoryId = rig.Ctx.RepositoryId });
            await db.SaveChangesAsync();
            otherWorkspace = other.WorkspaceId;
        }

        var pending = $"pending/{rig.Ctx.RepositoryId}";
        Assert.Equal(HttpStatusCode.OK, await server.StatusAsync(pending, feature));
        Assert.Equal(HttpStatusCode.NotFound, await server.StatusAsync(pending, feature, otherWorkspace));
        Assert.Equal(HttpStatusCode.NotFound, await server.StatusAsync(pending, new WorkspaceFeatureContextId(9999)));
        Assert.Equal(HttpStatusCode.NotFound, await server.StatusAsync("pending/9999"));

        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.State, WorkspaceFeatureRepositoryState.Removed));
        Assert.Equal(HttpStatusCode.NotFound, await server.StatusAsync(pending, feature));

        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == feature.Value).ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.NotFound, await server.StatusAsync(pending, feature));
    }

    [Fact]
    public async Task A_repository_without_a_checkout_is_not_found_until_a_scan_saw_one()
    {
        await using var server = await ActivityServer.StartAsync();
        await using (var db = await server.Rig.OpenDbAsync())
            Assert.Equal(1, await db.WorkspaceRepositoryContextStates.ExecuteUpdateAsync(s => s.SetProperty(r => r.SyncStatus, RepoSyncStatus.NotCloned)));

        Assert.Equal(HttpStatusCode.NotFound, await server.StatusAsync($"pending/{server.Rig.Ctx.RepositoryId}"));
        await server.Rig.StoreAsync(server.Rig.Workspace, 5, Rig.Sha("head"), "a.cs");
        Assert.Equal("Known", (await PendingAsync(server)).State);
    }

    private sealed class AtCommit : DbTransactionInterceptor
    {
        public Func<Task>? Action { get; set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Action is { } action)
                await action();
        }
    }

    private sealed class FileReads : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("WorkspaceGitContextChangeEntries", StringComparison.Ordinal))
                Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
