using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.Conventions;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.Activity.Rig;

namespace GrayMoon.App.Tests.Changes;

/// <summary>Which commits a moment is, which files they changed, and what is asked of the Worker about them. Over the real stores and a database.</summary>
public sealed class HistoricalChangesReadServiceTests
{
    /// <summary>The service in its own scope.</summary>
    private sealed class Reading : IAsyncDisposable
    {
        private AsyncServiceScope _scope;
        public required ActivityServer Server { get; init; }
        public IHistoricalChangesReadService Service => _scope.ServiceProvider.GetRequiredService<IHistoricalChangesReadService>();

        public static async Task<Reading> StartAsync()
        {
            var server = await ActivityServer.StartAsync();
            return new Reading { Server = server, _scope = server.Rig.Ctx.CreateScope() };
        }

        public async Task<HistoricalAnswer<HistoricalMoment>> OpenAsync(int step)
        {
            await Server.Rig.OpenAsync(Server.Rig.Workspace);
            var manifest = await Server.ManifestAsync();
            return await Service.OpenStepAsync(Server.Rig.Ctx.WorkspaceId, Server.Rig.Workspace, manifest.ProjectionGeneration, step);
        }

        public async Task<List<HistoricalRepositoryChanges>> TreeAsync(HistoricalMoment moment, HistoricalComparison comparison)
        {
            List<HistoricalRepositoryChanges> all = [];
            await foreach (var changes in Service.GetChangeTreeAsync(moment, comparison))
                all.Add(changes);
            return all;
        }

        /// <summary>The files of each repository, by its name.</summary>
        public async Task<string> FilesAsync(HistoricalMoment moment, HistoricalComparison comparison) =>
            string.Join("; ", (await TreeAsync(moment, comparison)).Select(t => $"{t.Range.RepositoryName} {(t.Outcome == HistoricalOutcome.Ok ? string.Join(' ', t.Files.Select(f => f.Path)) : t.Outcome)}"));

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    private static GitHistoryCommit At(GitHistoryCommit commit, int hour) =>
        commit with { CommittedAt = new DateTimeOffset(2026, 12, 1, hour, 0, 0, TimeSpan.Zero) };

    /// <summary>api: a1 (1h), a2 (3h, merges the side commit s). web: w1 (2h).</summary>
    private static async Task<(Reading Reading, int Web)> TwoRepositoriesAsync()
    {
        var reading = await Reading.StartAsync();
        var web = await reading.Server.AddRepositoryAsync("web");
        var api = reading.Server.Rig.WorkspaceCheckout;
        api.Commits = [At(Commit("a2", "a1", "s"), 3), At(Commit("s", "a1"), 2), At(Commit("a1", "base"), 1)];
        api.Excluded = [Sha("base")];
        api.Integration = [Sha("a2")];
        var other = reading.Server.Rig.Checkout("test-ws", "web");
        other.Commits = [At(Commit("w1", "wbase"), 2)];
        other.Excluded = [Sha("wbase")];
        return (reading, web);
    }

    [Fact]
    public async Task A_step_is_frozen_as_the_commit_of_every_repository_at_that_moment()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;

        var first = (await reading.OpenAsync(0)).Value!;
        var last = (await reading.OpenAsync(2)).Value!;

        Assert.Equal((Sha("a1"), Sha("base")), (first.Commit.Sha, first.Commit.ParentSha));
        Assert.Equal((null, null), (first.Repositories.Single(r => r.RepositoryId == web).Sha, first.Repositories.Single(r => r.RepositoryId == web).AnchorSha));
        Assert.Equal((Sha("a2"), Sha("a1")), (last.Commit.Sha, last.Commit.ParentSha));
        Assert.Equal(
            [(reading.Server.Rig.Ctx.RepositoryId, Sha("base"), Sha("a2")), (web, Sha("wbase"), Sha("w1"))],
            last.Repositories.OrderBy(r => r.RepositoryId == web).Select(r => (r.RepositoryId, r.AnchorSha!, r.Sha!)));
        Assert.All(last.Repositories, r => Assert.Null(r.Notice));
        Assert.True(last.IsWorkspaceMoment);
        // The files of a repository without a commit yet are those of the start of its branch.
        Assert.Equal(Sha("wbase"), first.Repositories.Single(r => r.RepositoryId == web).StartSha);
    }

    [Fact]
    public async Task Before_the_first_commit_every_repository_is_at_the_commit_that_its_branch_starts_from()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        var api = reading.Server.Rig.Ctx.RepositoryId;
        Task<HistoricalAnswer<HistoricalMoment>> StartAsync(int repository, int? context = null) =>
            reading.Service.OpenStartAsync(reading.Server.Rig.Ctx.WorkspaceId, context is { } other ? new(other) : reading.Server.Rig.Workspace, repository);

        var unread = await StartAsync(api);
        Assert.Equal((HistoricalOutcome.NotFound, "Its history was not read yet."), (unread.Outcome, unread.Error));

        await reading.OpenAsync(0);
        foreach (var (repository, start) in new[] { (api, "base"), (web, "wbase") })
        {
            var moment = (await StartAsync(repository)).Value!;
            Assert.Equal((repository, Sha(start)), (moment.Commit.RepositoryId, moment.Commit.Sha));
            Assert.Empty(moment.Repositories);
        }

        Assert.Equal(HistoricalOutcome.NotFound, (await StartAsync(9999)).Outcome);
        Assert.Equal(HistoricalOutcome.NotFound, (await StartAsync(api, context: 9999)).Outcome);
    }

    /// <summary>The list goes with the playback, so it cannot wait for a process for each repository.</summary>
    [Fact]
    public async Task The_files_of_a_commit_and_of_the_branch_up_to_it_come_from_the_history_without_the_Worker()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var (first, last) = ((await reading.OpenAsync(0)).Value!, (await reading.OpenAsync(2)).Value!);
        var bridge = reading.Server.Rig.Ctx.WorkerBridge;
        bridge.IsWorkerConnected = false;
        var calls = bridge.Calls.Count;

        Assert.Equal("graymoon-api src/a2.cs", await reading.FilesAsync(last, HistoricalComparison.ThisCommit));
        Assert.Equal("graymoon-api src/a1.cs src/a2.cs; web src/w1.cs", await reading.FilesAsync(last, HistoricalComparison.BranchToHere));
        // The repository without a commit yet takes no part.
        Assert.Equal("graymoon-api src/a1.cs", await reading.FilesAsync(first, HistoricalComparison.BranchToHere));
        Assert.Equal(calls, bridge.Calls.Count);
    }

    [Fact]
    public async Task The_repositories_are_answered_in_the_order_that_the_view_asks_for_and_no_others()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;
        var api = moment.Commit.RepositoryId;

        Assert.Equal([api, web], await AnsweredAsync(null));
        Assert.Equal([web, api], await AnsweredAsync([web, api]));
        Assert.Equal([web], await AnsweredAsync([web]));

        async Task<List<int>> AnsweredAsync(IReadOnlyList<int>? repositories)
        {
            List<int> answered = [];
            await foreach (var changes in reading.Service.GetChangeTreeAsync(moment, HistoricalComparison.BranchToHere, repositories))
                answered.Add(changes.Range.RepositoryId);
            return answered;
        }
    }

    /// <summary>Its history was read again after a rewrite, or it left the context. The others have their files.</summary>
    [Fact]
    public async Task A_repository_whose_commit_is_gone_says_so_and_the_others_have_their_files()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;
        var gone = moment with { Repositories = [.. moment.Repositories.Select(r => r.RepositoryId == web ? r with { Sha = Sha("gone") } : r)] };
        Assert.Equal("graymoon-api src/a1.cs src/a2.cs; web CommitGone", await reading.FilesAsync(gone, HistoricalComparison.BranchToHere));

        await using (var db = await reading.Server.Rig.OpenDbAsync())
            await db.WorkspaceRepositories.Where(l => l.RepositoryId == web).ExecuteDeleteAsync();

        var left = (await reading.TreeAsync(moment, HistoricalComparison.BranchToHere)).Single(t => t.Range.RepositoryId == web);
        Assert.Equal((HistoricalOutcome.CommitGone, 0, "This commit is no longer in the history of the branch."), (left.Outcome, left.Files.Count, left.Error));
    }

    [Fact]
    public async Task A_side_commit_has_its_own_files_and_is_no_moment_of_the_Workspace()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        var rig = reading.Server.Rig;
        await rig.OpenAsync(rig.Workspace);

        var moment = (await reading.Service.OpenSideCommitAsync(rig.Ctx.WorkspaceId, rig.Workspace, rig.Ctx.RepositoryId, Sha("s"))).Value!;
        Assert.False(moment.IsWorkspaceMoment);
        Assert.Empty(moment.Repositories);
        Assert.Equal((Sha("a1"), Sha("a2")), (moment.Commit.ParentSha, moment.Commit.MergedBySha));

        // Even when the page asks for the branch.
        Assert.Equal("graymoon-api src/s.cs", await reading.FilesAsync(moment, HistoricalComparison.BranchToHere));

        // A commit of the main line is a step, and one of another repository or Workspace is not here.
        Assert.Equal(HistoricalOutcome.NotFound, (await reading.Service.OpenSideCommitAsync(rig.Ctx.WorkspaceId, rig.Workspace, rig.Ctx.RepositoryId, Sha("a1"))).Outcome);
        Assert.Equal(HistoricalOutcome.NotFound, (await reading.Service.OpenSideCommitAsync(rig.Ctx.WorkspaceId, rig.Workspace, web, Sha("s"))).Outcome);
        Assert.Equal(HistoricalOutcome.NotFound, (await reading.Service.OpenSideCommitAsync(rig.Ctx.WorkspaceId + 1, rig.Workspace, rig.Ctx.RepositoryId, Sha("s"))).Outcome);
    }

    [Fact]
    public void A_side_commit_whose_parent_is_not_in_the_clone_is_not_compared_with_nothing()
    {
        var moment = FakeHistory.Moment(isSide: true);
        Assert.Empty((moment with { Commit = moment.Commit with { ParentSha = null, IsParentMissing = true } }).RangesOf(HistoricalComparison.ThisCommit));
        Assert.Null(Assert.Single((moment with { Commit = moment.Commit with { ParentSha = null } }).RangesOf(HistoricalComparison.ThisCommit)).FromSha);
    }

    [Fact]
    public async Task A_renamed_branch_does_not_change_a_moment()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var rig = reading.Server.Rig;
        var before = (await reading.OpenAsync(2)).Value!;
        var generation = (await reading.Server.ManifestAsync()).ProjectionGeneration;
        var stored = (await HistoryAsync(rig)).Generation;

        rig.WorkspaceCheckout.Branch = "feature/renamed";
        await rig.ScanAsync(rig.Workspace, Sha("a2"), "feature/renamed");
        await rig.SettleAsync();

        // Otherwise this test shows nothing: the stored history has a new number, and the browser keeps its generation.
        Assert.True((await HistoryAsync(rig)).Generation > stored);
        // Asked for before and after the manifest is read again: the projection held is once the old and once the new one.
        for (var i = 0; i < 2; i++)
        {
            var again = await reading.Service.OpenStepAsync(rig.Ctx.WorkspaceId, rig.Workspace, generation, 2);
            Assert.Equal(HistoricalOutcome.Ok, again.Outcome);
            Assert.Equal(before.Commit, again.Value!.Commit);
            Assert.Equal(before.Repositories, again.Value.Repositories);
            Assert.True(await reading.Service.IsOnBranchAsync(again.Value));
            Assert.Equal(generation, (await reading.Server.ManifestAsync()).ProjectionGeneration);
        }

        static async Task<GrayMoon.App.Models.WorkspaceGitContextBranchHistory> HistoryAsync(Rig rig)
        {
            await using var db = await rig.OpenDbAsync();
            return await db.WorkspaceGitContextBranchHistories.AsNoTracking().SingleAsync(h => h.WorkspaceRepositoryId == rig.Ctx.WorkspaceRepositoryId);
        }
    }

    [Fact]
    public async Task After_a_rewrite_an_old_moment_keeps_its_commits_and_files_until_the_projection_is_gone()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var rig = reading.Server.Rig;
        var moment = (await reading.OpenAsync(2)).Value!;
        var generation = (await reading.Server.ManifestAsync()).ProjectionGeneration;
        Assert.True(await reading.Service.IsOnBranchAsync(moment));

        rig.WorkspaceCheckout.Commits = [At(Commit("b1", "base"), 4)];
        rig.WorkspaceCheckout.Integration = [];
        await rig.ScanAsync(rig.Workspace, Sha("b1"), "feature/x");
        await rig.SettleAsync();

        Assert.Equal(["b1"], (await rig.CommitsAsync(rig.Workspace)).Where(c => c.Subject != "w1").Select(c => c.Subject));
        Assert.False(await reading.Service.IsOnBranchAsync(moment));

        // The browser still plays the old projection: the same commits and the same start, not those of the new history.
        var again = (await reading.Service.OpenStepAsync(rig.Ctx.WorkspaceId, rig.Workspace, generation, 2)).Value!;
        Assert.Equal(moment.Commit, again.Commit);
        Assert.Equal(moment.Repositories, again.Repositories);
        Assert.False(await reading.Service.IsOnBranchAsync(again));
        Assert.Equal("graymoon-api src/a2.cs", await reading.FilesAsync(again, HistoricalComparison.ThisCommit));
        Assert.Equal("graymoon-api src/a1.cs src/a2.cs; web src/w1.cs", await reading.FilesAsync(again, HistoricalComparison.BranchToHere));

        // A generation nobody holds, a repository that left, and a context that is not there.
        Assert.Equal(HistoricalOutcome.GenerationGone, (await reading.Service.OpenStepAsync(rig.Ctx.WorkspaceId, rig.Workspace, "another", 0)).Outcome);
        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceRepositories.Where(l => l.RepositoryId == web).ExecuteDeleteAsync();
        Assert.Equal(HistoricalOutcome.GenerationGone, (await reading.Service.OpenStepAsync(rig.Ctx.WorkspaceId, rig.Workspace, generation, 2)).Outcome);
        Assert.Equal(HistoricalOutcome.NotFound, (await reading.Service.OpenStepAsync(rig.Ctx.WorkspaceId, new(9999), generation, 2)).Outcome);
    }

    [Fact]
    public async Task A_step_that_does_not_exist_and_a_history_that_is_not_complete_are_said()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        var other = reading.Server.Rig.Checkout("test-ws", "web");
        other.Coverage = GitHistoryCoverage.Shallow;
        other.Reason = "The clone is shallow.";

        Assert.Equal(HistoricalOutcome.NotFound, (await reading.OpenAsync(3)).Outcome);
        Assert.Equal(HistoricalOutcome.NotFound, (await reading.OpenAsync(-1)).Outcome);
        Assert.Equal("The clone is shallow.", (await reading.OpenAsync(2)).Value!.Repositories.Single(r => r.RepositoryId == web).Notice);
    }

    [Fact]
    public async Task Files_are_read_by_commit_and_path_and_only_in_a_repository_of_the_context()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;
        var bridge = reading.Server.Rig.Ctx.WorkerBridge;
        bridge.Respond(WorkerHubMethods.GetGitRevisionFile, new { success = true, contentBase64 = Convert.ToBase64String("text"u8), contentType = "text/plain" });
        bridge.Respond(WorkerHubMethods.GetGitRevisionFileDiff, new { success = false, errorMessage = "The file is in neither of the two commits.", errorCode = "FileMissing" });

        var file = await reading.Service.GetFileAsync(moment, new HistoricalSide(moment.Commit.RepositoryId, Sha("a1"), "old/a.md", HistoricalSideKind.Before));
        Assert.Equal("text"u8.ToArray(), file.Value!.Bytes);
        var sent = JsonSerializer.SerializeToElement(bridge.Calls.Last().Args);
        Assert.Equal((Sha("a1"), "old/a.md", "graymoon-api"), (sent.GetProperty("sha").GetString(), sent.GetProperty("path").GetString(), sent.GetProperty("repositoryName").GetString()));

        var diff = await reading.Service.GetFileDiffAsync(moment, new HistoricalFile(new(moment.Commit.RepositoryId, "forged", Sha("a1"), Sha("a2")), new() { Kind = GitChangeKind.Renamed, Path = "n", OriginalPath = "o" }));
        Assert.Equal((HistoricalOutcome.FileMissing, "The file is in neither of the two commits."), (diff.Outcome, diff.Error));
        sent = JsonSerializer.SerializeToElement(bridge.Calls.Last().Args);
        Assert.Equal(("n", "o", "graymoon-api"), (sent.GetProperty("path").GetString(), sent.GetProperty("originalPath").GetString(), sent.GetProperty("repositoryName").GetString()));

        var calls = bridge.Calls.Count;
        Assert.Equal(HistoricalOutcome.NotFound, (await reading.Service.GetFileAsync(moment, new HistoricalSide(9999, Sha("a1"), "a", HistoricalSideKind.After))).Outcome);
        Assert.Equal(calls, bridge.Calls.Count);

        bridge.IsWorkerConnected = false;
        Assert.Equal(HistoricalOutcome.WorkerUnavailable, (await reading.Service.GetFileAsync(moment, new HistoricalSide(moment.Commit.RepositoryId, Sha("a1"), "a", HistoricalSideKind.After))).Outcome);
        Assert.Equal(calls, bridge.Calls.Count);
    }

    /// <summary>The answer of the Worker about a real clone that was cut: Git lists the commits, and the clone says where it ends.</summary>
    private static GitBranchHistory ReadClone(GitStory story, string tip, params string[] excluded)
    {
        var clone = Path.Combine(story.Path, "clone");
        string[] excludedShas = [.. excluded.Select(e => story[e])];
        var commits = GrayMoon.Worker.Services.GitChanges.GitHistoryParser.ParseLog(
            story.Git(["-C", clone, .. GrayMoon.Worker.Services.GitChanges.GitHistoryParser.LogArguments(story[tip], excludedShas)]));
        var shallow = Path.Combine(clone, "shallow");
        return new GitBranchHistory
        {
            RangeKey = Sha(clone), Coverage = System.IO.File.Exists(shallow) ? GitHistoryCoverage.Shallow : GitHistoryCoverage.Complete, Reason = "The clone is cut.",
            RangePolicy = GitHistoryRangePolicy.ParentBranch, BranchName = "feature/x", HeadSha = story[tip], ExcludedShas = excludedShas, Commits = commits,
            ShallowBoundaryShas = System.IO.File.Exists(shallow) ? System.IO.File.ReadAllLines(shallow).Where(sha => commits.Any(c => c.Sha == sha)).ToList() : [],
        };
    }

    /// <summary>c1 (three files), c2, side (off c2), c3, m (merges side), each with a file of its own.</summary>
    private static GitStory CutStory(int depth)
    {
        var story = new GitStory()
            .Commit("c1", t => t.Put("a", "1").Put("b", "1").Put("c", "1"))
            .Commit("c2", t => t.Put("two", "2"))
            .Commit("side", t => t.Put("side", "s"), ["c2"])
            .Commit("c3", t => t.Put("three", "3"), ["c2"])
            .Merge("m", "c3", "side", "c2");
        // Branch 5 of the story is its last commit.
        _ = story["m"];
        story.Git("clone", "--quiet", "--bare", "--no-local", "--single-branch", "--depth", depth.ToString(), "--branch", "5", new Uri(story.Path).AbsoluteUri, "clone");
        return story;
    }

    [Fact]
    public async Task In_a_real_shallow_clone_no_step_has_the_files_of_the_whole_tree()
    {
        using var story = CutStory(depth: 2);
        await using var reading = await Reading.StartAsync();
        var history = ReadClone(story, "m");
        Assert.Equal(new[] { story["c3"], story["side"] }.Order(), history.ShallowBoundaryShas.Order());
        Assert.All(history.Commits.Where(c => c.Sha != story["m"]), c => Assert.Empty(c.Parents));
        reading.Server.Rig.WorkspaceCheckout.Override = (_, _) => Task.FromResult<object>(history);

        // The clone ends at c3 and side: the merge is the only step, and it starts from the tree of c3.
        var moment = (await reading.OpenAsync(0)).Value!;
        Assert.Equal((story["m"], story["c3"], false), (moment.Commit.Sha, moment.Commit.ParentSha, moment.Commit.IsParentMissing));
        Assert.Equal(HistoricalOutcome.NotFound, (await reading.OpenAsync(1)).Outcome);
        foreach (var comparison in Enum.GetValues<HistoricalComparison>())
            Assert.Equal("graymoon-api side", await reading.FilesAsync(moment, comparison));
        Assert.Equal(["side"], story.Diff(story["c3"], story["m"]).Keys);
        Assert.Equal("The clone is cut.", Assert.Single(moment.Repositories).Notice);

        // The commit it merged is cut off too: what that one changed is not known, and no list is made.
        var rig = reading.Server.Rig;
        var side = (await reading.Service.OpenSideCommitAsync(rig.Ctx.WorkspaceId, rig.Workspace, rig.Ctx.RepositoryId, story["side"])).Value!;
        Assert.True(side.Commit.IsParentMissing);
        Assert.Empty(await reading.TreeAsync(side, HistoricalComparison.ThisCommit));
    }

    [Fact]
    public async Task A_true_root_commit_has_all_of_its_files()
    {
        using var story = CutStory(depth: 100);
        await using var reading = await Reading.StartAsync();
        var history = ReadClone(story, "m");
        Assert.Empty(history.ShallowBoundaryShas);
        reading.Server.Rig.WorkspaceCheckout.Override = (_, _) => Task.FromResult<object>(history);

        var moment = (await reading.OpenAsync(0)).Value!;

        Assert.Equal((story["c1"], null, false), (moment.Commit.Sha, moment.Commit.ParentSha, moment.Commit.IsParentMissing));
        var rig = reading.Server.Rig;
        Assert.Equal(HistoricalOutcome.FileMissing, (await reading.Service.OpenStartAsync(rig.Ctx.WorkspaceId, rig.Workspace, rig.Ctx.RepositoryId)).Outcome);
        foreach (var comparison in Enum.GetValues<HistoricalComparison>())
            Assert.Equal("graymoon-api a b c", await reading.FilesAsync(moment, comparison));
    }

    [Fact]
    public async Task Two_moments_with_the_same_commits_are_equal()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var (one, two, other) = ((await reading.OpenAsync(2)).Value!, (await reading.OpenAsync(2)).Value!, (await reading.OpenAsync(1)).Value!);

        Assert.NotSame(one, two);
        Assert.Equal(one, two);
        Assert.Equal(one.GetHashCode(), two.GetHashCode());
        Assert.NotEqual(one, other);
        Assert.NotEqual(one, one with { Repositories = [.. one.Repositories.Select(r => r with { Sha = Sha("other") })] });
    }
}
