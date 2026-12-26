using System.Net;
using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>From the answer of the Worker through the database and the endpoints to what the browser plays.</summary>
public sealed class ActivityEndpointTests
{
    private static GitHistoryCommit[] NewestFirst(params GitHistoryCommit[] oldestFirst) => [.. oldestFirst.Reverse()];

    [Fact]
    public async Task What_comes_out_of_the_endpoints_is_what_Git_has()
    {
        using var git = new GitStory();
        git.Commit("base", t => t.Put("a.txt", "a\n").Put("b.txt", "b1\nb2\nb3\nb4\n"))
            .Commit("one", t => t.Put("a.txt", "changed\n").Move("b.txt", "src/b.txt"))
            .Commit("side", t => t.Put("side.txt", "s\n"), ["one"])
            .Commit("two", t => t.Delete("a.txt").Put("<b>.txt", "x\n"), ["one"])
            .Merge("<script>merge</script>", "two", "side", "one")
            .Commit("back", t => t.Put("a.txt", "a\n"));
        await using var server = await ActivityServer.StartAsync();
        var history = git.Read("back", ["base"]);
        server.Rig.WorkspaceCheckout.Override = (_, _) => Task.FromResult<object>(history);
        await server.Rig.OpenAsync(server.Rig.Workspace);

        var playback = await server.PlayAsync();

        Assert.Equal(["one", "two", "<script>merge</script>", "back"], playback.Steps(s => s.Subject));
        for (var step = 1; step <= 4; step++)
        {
            playback.Reducer.Seek(step);
            var played = playback.Touched(0).Where(t => t.Value.Net is ActivityNetState.Added or ActivityNetState.Modified or ActivityNetState.Deleted)
                .ToDictionary(t => t.Key, t => t.Value.Net.ToString()[0]);
            Assert.Equal(git.Diff(git["base"], playback.Steps(s => s.Sha)[step - 1]).OrderBy(d => d.Key), played.OrderBy(d => d.Key));
        }

        var repository = Assert.Single(playback.Manifest.Repositories);
        Assert.Equal(("graymoon-api", "Ready", "Complete", "ParentBranch"), (repository.Name, repository.State, repository.Coverage, repository.Policy));
        Assert.Equal((git["back"], git["base"], 4, 1), (repository.TipSha, repository.AnchorSha, repository.SpineCount, repository.SideCount));

        var side = await server.GetAsync<ActivitySideCommits>($"side/{playback.Manifest.ProjectionGeneration}/{repository.Id}/{git["<script>merge</script>"]}");
        var commit = Assert.Single(side.Commits);
        Assert.Equal((git["side"], git["one"], "side", 1), (commit.Sha, commit.ParentSha, commit.Subject, commit.FileCount));
        Assert.Null(side.NextOffset);

        // Markup in a subject or a path is only ever text, and not even that in the raw answer.
        using var response = await server.Http.GetAsync(server.Url($"chunks/{playback.Manifest.ProjectionGeneration}/0"));
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.DoesNotContain("<script", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_tag_changes_with_everything_that_can_be_seen_and_with_nothing_else()
    {
        await using var server = await ActivityServer.StartAsync();
        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"));
        await server.Rig.OpenAsync(server.Rig.Workspace);

        using var first = await server.Http.GetAsync(server.Url("manifest"));
        Assert.True(first.Headers.CacheControl!.Private && first.Headers.CacheControl.NoCache);
        async Task<HttpResponseMessage> AgainAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, server.Url("manifest"));
            request.Headers.IfNoneMatch.Add(first.Headers.ETag!);
            return await server.Http.SendAsync(request);
        }

        using (var same = await AgainAsync())
        {
            Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);
            Assert.Empty(await same.Content.ReadAsByteArrayAsync());
        }

        // The generation of the history stays for this.
        await server.Rig.SetRowAsync(server.Rig.Workspace, h => { h.State = BranchHistoryState.Failed; h.LastError = "The Worker went away."; });
        using var changed = await AgainAsync();
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var manifest = JsonSerializer.Deserialize<ActivityManifest>(await changed.Content.ReadAsStringAsync(), ActivityServer.Web)!;
        Assert.Equal(("Failed", "The Worker went away.", 1), (manifest.Repositories[0].State, manifest.Repositories[0].Error, manifest.StepCount));
        Assert.Equal((await JsonAsync(first)).ProjectionGeneration, manifest.ProjectionGeneration);

        static async Task<ActivityManifest> JsonAsync(HttpResponseMessage response) =>
            JsonSerializer.Deserialize<ActivityManifest>(await response.Content.ReadAsStringAsync(), ActivityServer.Web)!;
    }

    [Fact]
    public async Task A_context_answers_only_under_its_own_Workspace()
    {
        await using var server = await ActivityServer.StartAsync();
        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"));
        await server.Rig.OpenAsync(server.Rig.Workspace);
        var generation = (await server.ManifestAsync()).ProjectionGeneration;
        int otherWorkspace;
        await using (var db = await server.Rig.OpenDbAsync())
        {
            var other = new Workspace { Name = "other" };
            db.Workspaces.Add(other);
            // The same repository, so only the context is wrong.
            db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { Workspace = other, RepositoryId = server.Rig.Ctx.RepositoryId });
            await db.SaveChangesAsync();
            otherWorkspace = other.WorkspaceId;
        }

        var repository = server.Rig.Ctx.RepositoryId;
        foreach (var rest in new[]
        {
            "manifest", $"paths/{generation}/0", $"chunks/{generation}/0", $"side/{generation}/{repository}/{Rig.Sha("one")}", $"tree/{repository}/{Rig.Sha("one")}",
        })
        {
            Assert.Equal(HttpStatusCode.NotFound, await server.StatusAsync(rest, workspaceId: otherWorkspace));
            Assert.Equal(HttpStatusCode.NotFound, await server.StatusAsync(rest, new WorkspaceFeatureContextId(9999)));
        }

        Assert.DoesNotContain(server.Rig.Ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.GetGitRevisionTree);
    }

    [Fact]
    public async Task What_does_not_exist_or_is_not_a_commit_id_is_refused()
    {
        await using var server = await ActivityServer.StartAsync();
        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"));
        await server.Rig.OpenAsync(server.Rig.Workspace);
        var generation = (await server.ManifestAsync()).ProjectionGeneration;
        var repository = server.Rig.Ctx.RepositoryId;
        var sha = Rig.Sha("one");

        foreach (var rest in new[]
        {
            $"paths/{generation}/1", $"paths/{generation}/-1", $"chunks/{generation}/1", $"chunks/{generation}/-1", $"chunks/{generation}/99999999999",
            $"side/{generation}/9999/{sha}", $"side/{generation}/{repository}/{Rig.Sha("unknown")}", $"side/{generation}/{repository}/{sha}?offset=5", $"tree/9999/{sha}",
        })
        {
            Assert.True(await server.StatusAsync(rest) == HttpStatusCode.NotFound, rest);
        }

        foreach (var rest in new[]
        {
            $"side/{generation}/{repository}/HEAD", $"side/{generation}/{repository}/{sha}?offset=-1", $"tree/{repository}/main", $"tree/{repository}/--output=x",
            $"tree/{repository}/{sha[..12]}", $"tree/{repository}/{sha}%20", $"tree/{repository}/{sha}?offset=-1",
        })
        {
            Assert.True(await server.StatusAsync(rest) == HttpStatusCode.BadRequest, rest);
        }

        Assert.Equal(HttpStatusCode.Conflict, await server.StatusAsync("chunks/0123456789abcdef0123456789abcdef/0"));
        Assert.Equal(HttpStatusCode.Conflict, await server.StatusAsync("paths/x/0"));
    }

    [Fact]
    public async Task A_browser_can_finish_reading_the_generation_it_began_and_never_gets_a_piece_of_another()
    {
        await using var server = await ActivityServer.StartAsync(new ActivityLimits(ChunkSteps: 1, ChunkBytes: 100_000, PathPageBytes: 100_000), maxHeld: 2);
        async Task<ActivityManifest> CommitsAsync(params string[] names)
        {
            server.Rig.WorkspaceCheckout.Commits = NewestFirst([.. names.Select((n, i) => Rig.Commit(n, i == 0 ? "base" : names[i - 1]))]);
            await server.Rig.Cache.RequestRefreshAsync(server.Rig.Workspace);
            await server.Rig.SettleAsync();
            return await server.ManifestAsync();
        }

        await server.Rig.OpenAsync(server.Rig.Workspace);
        var old = await CommitsAsync("one", "two");
        var begun = await server.GetAsync<ActivityEventChunk>($"chunks/{old.ProjectionGeneration}/0");

        // Rebased meanwhile.
        var current = await CommitsAsync("one rebased", "two rebased", "three");
        Assert.NotEqual(old.ProjectionGeneration, current.ProjectionGeneration);
        var finished = await server.GetAsync<ActivityEventChunk>($"chunks/{old.ProjectionGeneration}/1");
        Assert.Equal(["one", "two"], begun.Steps.Subject.Concat(finished.Steps.Subject));
        Assert.Equal(old.ProjectionGeneration, finished.ProjectionGeneration);
        Assert.Equal(["one rebased", "two rebased", "three"], (await server.PlayAsync()).Steps(s => s.Subject));

        // Only a bounded number is held. Then the answer says so instead of giving something else.
        await CommitsAsync("four");
        Assert.Equal(HttpStatusCode.Conflict, await server.StatusAsync($"chunks/{old.ProjectionGeneration}/1"));
        Assert.Equal(HttpStatusCode.Conflict, await server.StatusAsync($"paths/{old.ProjectionGeneration}/0"));
        Assert.Equal(HttpStatusCode.Conflict, await server.StatusAsync($"side/{old.ProjectionGeneration}/{server.Rig.Ctx.RepositoryId}/{Rig.Sha("one")}"));
        Assert.Equal(2, server.Store.HeldCount);
    }

    [Fact]
    public async Task A_projection_that_is_not_held_any_more_is_built_again_under_the_same_generation()
    {
        await using var server = await ActivityServer.StartAsync();
        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"));
        await server.Rig.OpenAsync(server.Rig.Workspace);
        var generation = (await server.ManifestAsync()).ProjectionGeneration;

        server.Rig.Clock.Advance(BranchActivityProjectionStore.IdleLimit / 2);
        await server.GetAsync<ActivityEventChunk>($"chunks/{generation}/0");
        server.Rig.Clock.Advance(BranchActivityProjectionStore.IdleLimit / 2 + TimeSpan.FromSeconds(1));
        Assert.Equal(1, server.Store.HeldCount);
        server.Rig.Clock.Advance(BranchActivityProjectionStore.IdleLimit);
        Assert.Equal(0, server.Store.HeldCount);

        Assert.Equal(["one"], (await server.GetAsync<ActivityEventChunk>($"chunks/{generation}/0")).Steps.Subject);
        Assert.Equal(1, server.Store.HeldCount);
    }

    [Fact]
    public async Task A_repository_that_did_not_change_is_not_read_again()
    {
        await using var server = await ActivityServer.StartAsync();
        await server.AddRepositoryAsync("graymoon-lib");
        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"));
        server.Rig.Checkout("test-ws", "graymoon-lib").Commits = NewestFirst(Rig.Commit("lib", "base"));
        await server.Rig.OpenAsync(server.Rig.Workspace);
        var before = (await server.Store.GetCurrentAsync(server.Rig.Ctx.WorkspaceId, server.Rig.Workspace.Value, default))!.Projection;

        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"), Rig.Commit("two", "one"));
        await server.Rig.Cache.RequestRefreshAsync(server.Rig.Workspace);
        await server.Rig.SettleAsync();
        var after = (await server.Store.GetCurrentAsync(server.Rig.Ctx.WorkspaceId, server.Rig.Workspace.Value, default))!.Projection;

        Assert.Equal(["graymoon-api", "graymoon-lib"], after.Repositories.Select(r => r.Name));
        Assert.NotSame(before.Repositories[0], after.Repositories[0]);
        Assert.Same(before.Repositories[1], after.Repositories[1]);
    }

    [Fact]
    public async Task A_Feature_and_the_Workspace_have_their_own_stories()
    {
        await using var server = await ActivityServer.StartAsync();
        await server.AddRepositoryAsync("graymoon-lib");
        var feature = await server.Rig.AddFeatureAsync("feat", isSnapshot: true);
        await using (var db = await server.Rig.OpenDbAsync())
        {
            var lib = await db.WorkspaceRepositories.SingleAsync(l => l.Repository!.RepositoryName == "graymoon-lib");
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = feature.Value, WorkspaceRepositoryId = lib.WorkspaceRepositoryId, WorktreePath = @"C:\gone", BaseCommitSha = "",
                State = WorkspaceFeatureRepositoryState.Removed,
            });
            await db.SaveChangesAsync();
        }

        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("in the workspace", "base"));
        foreach (var folder in await FeatureFoldersAsync(server, feature))
            server.Rig.Checkout(folder).Commits = NewestFirst(Rig.Commit("in the feature", "base"));
        await server.Rig.OpenAsync(server.Rig.Workspace);
        await server.Rig.OpenAsync(feature);

        var workspace = await server.PlayAsync();
        var played = await server.PlayAsync(feature);

        Assert.Equal(["in the workspace"], workspace.Steps(s => s.Subject));
        Assert.Equal(["in the feature"], played.Steps(s => s.Subject));
        Assert.Equal([("graymoon-api", false), ("graymoon-lib", false)], workspace.Manifest.Repositories.Select(r => (r.Name, r.IsReference)));
        // The one that left the Feature is not in it, and what is a reference was decided when the Feature was created.
        Assert.Equal([("graymoon-api", true)], played.Manifest.Repositories.Select(r => (r.Name, r.IsReference)));
        Assert.Equal(HttpStatusCode.Conflict, await server.StatusAsync($"chunks/{workspace.Manifest.ProjectionGeneration}/0", feature));
    }

    /// <summary>The folder name the Worker is asked for in the Feature.</summary>
    private static async Task<string[]> FeatureFoldersAsync(ActivityServer server, WorkspaceFeatureContextId feature)
    {
        var args = await server.Rig.Ctx.Resolve<IWorkspaceContextPathResolver>().GetWorkerArgsAsync(feature, default);
        return [args.WorkspaceFolderName];
    }

    [Fact]
    public async Task Side_commits_come_in_pages_that_stay_below_the_limit()
    {
        const int Limit = 50_000;
        await using var server = await ActivityServer.StartAsync(new ActivityLimits(512, Limit, Limit));
        var side = Enumerable.Range(0, 700).Select(i => Rig.Commit($"side {i}", i == 0 ? "one" : $"side {i - 1}") with { Subject = new string('\u00fc', 60), Files = [] }).ToList();
        server.Rig.WorkspaceCheckout.Commits = NewestFirst([Rig.Commit("one", "base"), .. side, Rig.Commit("merge", "one", "side 699")]);
        await server.Rig.OpenAsync(server.Rig.Workspace);
        var generation = (await server.ManifestAsync()).ProjectionGeneration;

        var read = new List<string>();
        for (int? offset = 0; offset is not null;)
        {
            var url = $"side/{generation}/{server.Rig.Ctx.RepositoryId}/{Rig.Sha("merge")}?offset={offset}";
            Assert.InRange((await server.Http.GetByteArrayAsync(server.Url(url))).Length, 1, Limit);
            var page = await server.GetAsync<ActivitySideCommits>(url);
            Assert.NotEmpty(page.Commits);
            read.AddRange(page.Commits.Select(c => c.Sha));
            offset = page.NextOffset;
        }

        Assert.Equal(side.Select(c => c.Sha), read);
    }

    [Fact]
    public async Task A_folder_is_read_by_the_Worker_from_the_checkout_of_the_context()
    {
        await using var server = await ActivityServer.StartAsync();
        var worker = server.Rig.Ctx.WorkerBridge;
        var page = new GitRevisionTreePage { Entries = [new GitTreeEntry { Name = "src", Kind = GitTreeEntryKind.Folder }, new GitTreeEntry { Name = "a.txt", Kind = GitTreeEntryKind.File }], NextOffset = 2 };
        worker.Respond(WorkerHubMethods.GetGitRevisionTree, JsonSerializer.SerializeToElement(new { success = true, page }, ActivityServer.Web));
        var sha = Rig.Sha("one");
        var url = $"tree/{server.Rig.Ctx.RepositoryId}/{sha}";

        var tree = await server.GetAsync<ActivityTreePage>(url + "?folder=docs%2Fa%20b&offset=7");

        Assert.Equal([("src", "Folder"), ("a.txt", "File")], tree.Entries.Select(e => (e.Name, e.Kind)));
        Assert.Equal((sha, "docs/a b", (int?)2), (tree.Sha, tree.Folder, tree.NextOffset));
        var args = JsonSerializer.SerializeToElement(Assert.Single(worker.Calls, c => c.Command == WorkerHubMethods.GetGitRevisionTree).Args);
        Assert.Equal("graymoon-api", args.GetProperty("repositoryName").GetString());
        Assert.Equal(("docs/a b", 7, sha), (args.GetProperty("folderPath").GetString(), args.GetProperty("offset").GetInt32(), args.GetProperty("sha").GetString()));

        worker.Respond(WorkerHubMethods.GetGitRevisionTree, JsonSerializer.SerializeToElement(new { success = false, errorMessage = "No such folder." }));
        using (var failed = await server.Http.GetAsync(server.Url(url)))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
            Assert.Contains("No such folder.", await failed.Content.ReadAsStringAsync());
        }

        worker.IsWorkerConnected = false;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await server.StatusAsync(url));
    }

    [Fact]
    public async Task A_context_that_was_never_opened_has_a_manifest_without_steps()
    {
        await using var server = await ActivityServer.StartAsync();

        var manifest = await server.ManifestAsync();

        Assert.Equal((0, 0, 0), (manifest.StepCount, manifest.ChunkCount, manifest.PathPageCount));
        var repository = Assert.Single(manifest.Repositories);
        Assert.Equal(("Missing", null, null), (repository.State, repository.Coverage, repository.Policy));
    }

    [Fact]
    public async Task Side_commits_of_a_history_that_was_replaced_are_gone_even_when_its_steps_are_held()
    {
        await using var server = await ActivityServer.StartAsync();
        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"), Rig.Commit("side", "one"), Rig.Commit("merge", "one", "side"));
        await server.Rig.OpenAsync(server.Rig.Workspace);
        var old = (await server.ManifestAsync()).ProjectionGeneration;
        var side = $"side/{old}/{server.Rig.Ctx.RepositoryId}/{Rig.Sha("merge")}";
        Assert.Single((await server.GetAsync<ActivitySideCommits>(side)).Commits);

        // Another description of the same commits changes nothing for who has this generation.
        await server.Rig.SetRowAsync(server.Rig.Workspace, h => (h.BranchName, h.Generation) = ("renamed", h.Generation + 1));
        Assert.Single((await server.GetAsync<ActivitySideCommits>(side)).Commits);

        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("else", "base"));
        await server.Rig.Cache.RequestRefreshAsync(server.Rig.Workspace);
        await server.Rig.SettleAsync();
        Assert.Equal(HttpStatusCode.OK, await server.StatusAsync($"chunks/{old}/0"));
        Assert.Equal(HttpStatusCode.Conflict, await server.StatusAsync(side));
    }

    [Fact]
    public async Task Pieces_a_browser_has_already_are_not_sent_again()
    {
        await using var server = await ActivityServer.StartAsync();
        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"));
        await server.Rig.OpenAsync(server.Rig.Workspace);
        var generation = (await server.ManifestAsync()).ProjectionGeneration;
        foreach (var rest in new[] { $"paths/{generation}/0", $"chunks/{generation}/0" })
        {
            using var first = await server.Http.GetAsync(server.Url(rest));
            using var request = new HttpRequestMessage(HttpMethod.Get, server.Url(rest));
            request.Headers.IfNoneMatch.Add(first.Headers.ETag!);
            using var second = await server.Http.SendAsync(request);
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.NotModified), (first.StatusCode, second.StatusCode));
            Assert.Empty(await second.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task No_route_answers_a_page_that_reached_the_App_under_another_name()
    {
        await using var server = await ActivityServer.StartAsync();
        server.Rig.WorkspaceCheckout.Commits = NewestFirst(Rig.Commit("one", "base"));
        await server.Rig.OpenAsync(server.Rig.Workspace);
        var generation = (await server.ManifestAsync()).ProjectionGeneration;
        var (repository, sha) = (server.Rig.Ctx.RepositoryId, Rig.Sha("one"));
        foreach (var rest in new[] { "manifest", $"paths/{generation}/0", $"chunks/{generation}/0", $"side/{generation}/{repository}/{sha}", $"tree/{repository}/{sha}" })
        {
            // DNS rebinding: the page is on the same origin as far as the browser knows.
            using var rebound = new HttpRequestMessage(HttpMethod.Get, server.Url(rest));
            rebound.Headers.Host = "evil.example";
            using var refused = await server.Http.SendAsync(rebound);
            Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, rest);

            // Another site can send a GET, and the browser keeps the answer from it because nothing here allows it.
            using var foreign = new HttpRequestMessage(HttpMethod.Get, server.Url(rest));
            foreign.Headers.Add("Origin", "https://evil.example");
            using var answered = await server.Http.SendAsync(foreign);
            Assert.False(answered.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_has_an_answer_for_every_reason()
    {
        await using var server = await ActivityServer.StartAsync();
        var worker = server.Rig.Ctx.WorkerBridge;
        var url = $"tree/{server.Rig.Ctx.RepositoryId}/{Rig.Sha("one")}";
        async Task<string> RefusedAsync(HttpStatusCode expected)
        {
            using var response = await server.Http.GetAsync(server.Url(url));
            Assert.Equal(expected, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("detail").GetString()!;
        }

        // As WorkerBridge answers both.
        worker.Respond(WorkerHubMethods.GetGitRevisionTree, null, success: false, error: "Worker command timed out: no response or output for 60s.");
        Assert.Contains("timed out", await RefusedAsync(HttpStatusCode.UnprocessableEntity));
        worker.Respond(WorkerHubMethods.GetGitRevisionTree, _ =>
        {
            worker.IsWorkerConnected = false;
            return new WorkerCommandResponse(false, null, "Worker disconnected.");
        });
        Assert.Contains("Worker not connected", await RefusedAsync(HttpStatusCode.ServiceUnavailable));

        worker.IsWorkerConnected = true;
        worker.Respond(WorkerHubMethods.GetGitRevisionTree, JsonSerializer.SerializeToElement(new { success = true, page = "not a page" }));
        Assert.DoesNotContain("JSON", await RefusedAsync(HttpStatusCode.UnprocessableEntity));
        worker.Respond(WorkerHubMethods.GetGitRevisionTree, _ => throw new TimeoutException("internal detail"));
        Assert.DoesNotContain("internal detail", await RefusedAsync(HttpStatusCode.UnprocessableEntity));

        await using (var db = await server.Rig.OpenDbAsync())
        {
            (await db.Workspaces.SingleAsync()).RootPath = null;
            await db.SaveChangesAsync();
        }

        Assert.Contains("root is not configured", await RefusedAsync(HttpStatusCode.UnprocessableEntity));
    }
}
