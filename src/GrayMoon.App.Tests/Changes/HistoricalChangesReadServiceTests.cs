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

/// <summary>Which commits a moment is, and what is asked of the Worker about them. Over the real stores and a database.</summary>
public sealed class HistoricalChangesReadServiceTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The service in its own scope, with a Worker that answers comparisons with one file.</summary>
    private sealed class Reading : IAsyncDisposable
    {
        private AsyncServiceScope _scope;
        public required ActivityServer Server { get; init; }
        public IHistoricalChangesReadService Service => _scope.ServiceProvider.GetRequiredService<IHistoricalChangesReadService>();
        public RevisionComparisonCache Comparisons => _scope.ServiceProvider.GetRequiredService<RevisionComparisonCache>();
        public List<JsonElement> Compared { get; } = [];
        public Func<JsonElement, Task<object>> Compare { get; set; } =
            args => Task.FromResult<object>(new { success = true, comparison = new GitRevisionComparison { Files = [File($"{args.GetProperty("repositoryName")}.cs")] } });

        public static async Task<Reading> StartAsync()
        {
            var server = await ActivityServer.StartAsync();
            var reading = new Reading { Server = server, _scope = server.Rig.Ctx.CreateScope() };
            server.Rig.Ctx.WorkerBridge.RespondAsync(WorkerHubMethods.CompareGitRevisions, async (args, ct) =>
            {
                var json = JsonSerializer.SerializeToElement(args);
                lock (reading.Compared)
                    reading.Compared.Add(json);
                var answer = await reading.Compare(json).WaitAsync(ct);
                return new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(answer, Web), null);
            });
            return reading;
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
            [(reading.Server.Rig.Ctx.RepositoryId, Sha("base"), Sha("a2"), 1), (web, Sha("wbase"), Sha("w1"), 0)],
            last.Repositories.OrderBy(r => r.RepositoryId == web).Select(r => (r.RepositoryId, r.AnchorSha!, r.Sha!, r.IntegrationMergeCount)));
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

    [Fact]
    public async Task This_commit_and_Branch_to_here_compare_only_full_commit_ids()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;

        await reading.TreeAsync(moment, HistoricalComparison.ThisCommit);
        Assert.Equal((Sha("a1"), Sha("a2")), Range(Assert.Single(reading.Compared)));

        reading.Compared.Clear();
        var tree = await reading.TreeAsync(moment, HistoricalComparison.BranchToHere);
        Assert.Equal([(Sha("base"), Sha("a2")), (Sha("wbase"), Sha("w1"))], reading.Compared.Select(Range));
        Assert.Equal(["graymoon-api.cs", "web.cs"], tree.SelectMany(t => t.Files).Select(f => f.Path).Order());
        Assert.DoesNotContain(reading.Server.Rig.Ctx.WorkerBridge.Calls,
            c => c.Command is not (WorkerHubMethods.CompareGitRevisions or WorkerHubMethods.GetGitBranchHistory or WorkerHubMethods.GetGitChangesMonitoring));

        static (string?, string?) Range(JsonElement args) => (args.GetProperty("fromSha").GetString(), args.GetProperty("toSha").GetString());
    }

    /// <summary>With reads that hang, what is asked first is all that a person has for minutes.</summary>
    [Fact]
    public async Task The_repositories_are_read_in_the_order_that_the_view_asks_for_and_no_others()
    {
        Assert.Equal(["graymoon-api", "web"], await AskedAsync((api, web) => null));
        Assert.Equal(["web", "graymoon-api"], await AskedAsync((api, web) => [web, api]));
        Assert.Equal(["web"], await AskedAsync((api, web) => [web]));

        static async Task<List<string?>> AskedAsync(Func<int, int, IReadOnlyList<int>?> choose)
        {
            var (reading, web) = await TwoRepositoriesAsync();
            await using var _ = reading;
            var moment = (await reading.OpenAsync(2)).Value!;
            var repositories = choose(moment.Commit.RepositoryId, web);
            List<int> read = [];
            await foreach (var changes in reading.Service.GetChangeTreeAsync(moment, HistoricalComparison.BranchToHere, repositories))
                read.Add(changes.Range.RepositoryId);
            Assert.Equal((repositories ?? [moment.Commit.RepositoryId, web]).Order(), read.Order());
            return [.. reading.Compared.Select(c => c.GetProperty("repositoryName").GetString())];
        }
    }

    [Fact]
    public async Task At_most_two_comparisons_run_in_the_whole_App_and_nothing_is_read_twice()
    {
        var cache = new RevisionComparisonCache();
        var (running, most, reads) = (0, 0, 0);
        var counts = new Lock();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HistoricalAnswer<List<GitRevisionFileChange>>> ReadAsync(CancellationToken ct)
        {
            lock (counts)
            {
                reads++;
                most = Math.Max(most, ++running);
            }

            await release.Task;
            lock (counts)
                running--;
            return new(HistoricalOutcome.Ok, [File("a")]);
        }

        // Ten repositories in two tabs.
        SemaphoreSlim[] tabs = [RevisionComparisonCache.TurnsOfOneView(), RevisionComparisonCache.TurnsOfOneView()];
        var all = Enumerable.Range(0, 20).Select(i => cache.GetAsync(new(1), new HistoricalRange(i % 10, "r", null, Sha("x")), tabs[i / 10], ReadAsync, CancellationToken.None)).ToList();
        Assert.Equal(2, reads);
        release.SetResult();
        await Task.WhenAll(all);

        Assert.Equal((2, 10), (most, reads));
        Assert.All(all, a => Assert.Equal("a", Assert.Single(a.Result.Value!).Path));
    }

    /// <summary>A slot is free for the second view while the first one still reads: the order in which reads end does not matter.</summary>
    [Theory]
    [InlineData("answered")]
    [InlineData("failed")]
    [InlineData("left")]
    public async Task A_comparison_that_another_view_is_reading_is_waited_for_and_not_read_again(string first)
    {
        var cache = new RevisionComparisonCache();
        var range = new HistoricalRange(1, "r", null, Sha("x"));
        List<TaskCompletionSource<HistoricalAnswer<List<GitRevisionFileChange>>>> reads = [];
        Task<HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>> GetAsync(int context, CancellationToken ct) => cache.GetAsync(new(context), range, RevisionComparisonCache.TurnsOfOneView(), read =>
        {
            var answer = new TaskCompletionSource<HistoricalAnswer<List<GitRevisionFileChange>>>(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Add(answer);
            return answer.Task.WaitAsync(read);
        }, ct);
        using var leave = new CancellationTokenSource();

        var one = GetAsync(1, leave.Token);
        // Another context has another folder: a failure in the first one says nothing about it.
        var two = GetAsync(2, CancellationToken.None);
        Assert.Single(reads);

        // It takes no slot while it waits: another comparison starts at once.
        Assert.True(cache.GetAsync(new(1), range with { RepositoryId = 2 }, RevisionComparisonCache.TurnsOfOneView(),
            _ => Task.FromResult(new HistoricalAnswer<List<GitRevisionFileChange>>(HistoricalOutcome.Ok, [])), CancellationToken.None).IsCompletedSuccessfully);

        if (first == "answered")
        {
            reads[0].SetResult(new(HistoricalOutcome.Ok, [File("a")]));
            Assert.Equal("a", Assert.Single((await one).Value!).Path);
        }
        else
        {
            // What the first view did not get, the second one reads itself.
            if (first == "failed")
            {
                reads[0].SetResult(new(HistoricalOutcome.Failed, Error: "no"));
                Assert.Equal("no", (await one).Error);
            }
            else
            {
                await leave.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one);
            }

            for (var i = 0; i < 400 && reads.Count < 2; i++)
                await Task.Delay(25);
            reads[1].SetResult(new(HistoricalOutcome.Ok, [File("a")]));
        }

        Assert.Equal("a", Assert.Single((await two.WaitAsync(TimeSpan.FromSeconds(20))).Value!).Path);
        Assert.Equal(first == "answered" ? 1 : 2, reads.Count);
    }

    [Fact]
    public async Task The_held_comparisons_are_bounded_and_a_failure_is_not_held()
    {
        var cache = new RevisionComparisonCache { MaxComparisons = 3, MaxFiles = 5 };
        async Task AddAsync(int repository, int files) => await cache.GetAsync(
            new(1), new HistoricalRange(repository, "r", null, Sha("x")), RevisionComparisonCache.TurnsOfOneView(),
            _ => Task.FromResult(files < 0
                ? new HistoricalAnswer<List<GitRevisionFileChange>>(HistoricalOutcome.Failed, Error: "no")
                : new(HistoricalOutcome.Ok, Enumerable.Range(0, files).Select(i => File($"{i}")).ToList())),
            CancellationToken.None);

        await AddAsync(1, -1);
        Assert.Equal(0, cache.Count);
        for (var i = 1; i <= 5; i++)
            await AddAsync(i, 1);
        Assert.Equal(3, cache.Count);
        await AddAsync(6, 4);
        Assert.Equal(2, cache.Count);
        // One that is too large for the memory does not push the others out of it.
        await AddAsync(7, 6);
        Assert.Equal(2, cache.Count);
    }

    /// <summary>Three views of one context behind a read: a failure is the answer for all of them, and a view that leaves is replaced by one.</summary>
    [Theory]
    [InlineData("failed", 1)]
    [InlineData("left", 2)]
    [InlineData("threw", 2)]
    [InlineData("too large", 1)]
    public async Task Views_that_wait_for_a_comparison_do_not_read_it_one_after_the_other(string first, int expectedReads)
    {
        var cache = new RevisionComparisonCache { MaxFiles = 1 };
        var range = new HistoricalRange(1, "r", null, Sha("x"));
        var held = new TaskCompletionSource<HistoricalAnswer<List<GitRevisionFileChange>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        Task<HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>> GetAsync(CancellationToken ct) => cache.GetAsync(new(1), range, RevisionComparisonCache.TurnsOfOneView(), read =>
            Interlocked.Increment(ref reads) == 1 ? held.Task.WaitAsync(read) : Task.FromResult(new HistoricalAnswer<List<GitRevisionFileChange>>(HistoricalOutcome.Ok, [File("a")])), ct);
        using var leave = new CancellationTokenSource();

        var one = GetAsync(leave.Token);
        var others = Enumerable.Range(0, 3).Select(_ => GetAsync(CancellationToken.None)).ToList();
        Assert.Equal(1, reads);
        switch (first)
        {
            case "failed":
                held.SetResult(new(HistoricalOutcome.Failed, Error: "no"));
                break;
            case "threw":
                held.SetException(new InvalidOperationException("no"));
                await Assert.ThrowsAsync<InvalidOperationException>(() => one);
                break;
            case "left":
                await leave.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => one);
                break;
            default:
                held.SetResult(new(HistoricalOutcome.Ok, [File("a"), File("b")]));
                break;
        }

        var answers = await Task.WhenAll(others).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(expectedReads, reads);
        Assert.All(answers, a => Assert.Equal(first == "failed" ? "no" : null, a.Error));
        Assert.All(answers, a => Assert.Equal(first switch { "failed" => 0, "too large" => 2, _ => 1 }, a.Value?.Count ?? 0));
        Assert.Equal(0, cache.Asked);
    }

    [Fact]
    public async Task One_repository_that_fails_or_lost_its_commit_does_not_stop_the_other()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;
        var answer = reading.Compare;
        reading.Compare = args => args.GetProperty("repositoryName").GetString() == "web"
            ? answer(args)
            : Task.FromResult<object>(new { success = false, errorMessage = $"Commit {Sha("a2")[..7]} is not in this repository.", errorCode = "CommitMissing" });

        var tree = await reading.TreeAsync(moment, HistoricalComparison.BranchToHere);

        Assert.Equal(HistoricalOutcome.Ok, tree.Single(t => t.Range.RepositoryId == web).Outcome);
        var gone = tree.Single(t => t.Range.RepositoryId != web);
        Assert.Equal(HistoricalOutcome.CommitGone, gone.Outcome);
        Assert.Empty(gone.Files);
        Assert.NotNull(gone.Error);
    }

    [Fact]
    public async Task All_pages_of_a_comparison_are_read()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var moment = (await reading.OpenAsync(0)).Value!;
        reading.Compare = args => Task.FromResult<object>(new
        {
            success = true,
            comparison = args.GetProperty("offset").GetInt32() == 0
                ? new GitRevisionComparison { Files = [File("one"), File("two")], NextOffset = 2 }
                : new GitRevisionComparison { Files = [File("three")] },
        });

        Assert.Equal(["one", "two", "three"], Assert.Single(await reading.TreeAsync(moment, HistoricalComparison.ThisCommit)).Files.Select(f => f.Path));
    }

    [Fact]
    public async Task Whoever_stops_listening_stops_the_reads()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reading.Compare = _ =>
        {
            asked.TrySetResult();
            return new TaskCompletionSource<object>().Task;
        };
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(async () =>
        {
            await foreach (var _ in reading.Service.GetChangeTreeAsync(moment, HistoricalComparison.BranchToHere, cancellationToken: stop.Token))
            {
            }
        });
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening.WaitAsync(TimeSpan.FromSeconds(20)));

        // The turns were given back: the next read gets one.
        reading.Compare = args => Task.FromResult<object>(new { success = true, comparison = new GitRevisionComparison { Files = [] } });
        Assert.Equal(2, (await reading.TreeAsync(moment, HistoricalComparison.BranchToHere).WaitAsync(TimeSpan.FromSeconds(20))).Count);
    }

    [Fact]
    public async Task Leaving_after_the_first_answer_cancels_the_read_that_still_runs()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reading.Server.Rig.Ctx.WorkerBridge.RespondAsync(WorkerHubMethods.CompareGitRevisions, async (args, ct) =>
        {
            if (JsonSerializer.SerializeToElement(args).GetProperty("repositoryName").GetString() == "web")
            {
                using var registration = ct.Register(() => cancelled.TrySetResult());
                await Task.Delay(Timeout.Infinite, ct);
            }

            return new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(new { success = true, comparison = new GitRevisionComparison { Files = [] } }, Web), null);
        });

        await foreach (var first in reading.Service.GetChangeTreeAsync(moment, HistoricalComparison.BranchToHere))
        {
            Assert.Equal(HistoricalOutcome.Ok, first.Outcome);
            break;
        }

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_side_commit_is_compared_with_its_parent_and_is_no_moment_of_the_Workspace()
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
        await reading.TreeAsync(moment, HistoricalComparison.BranchToHere);
        Assert.Equal(Sha("a1"), Assert.Single(reading.Compared).GetProperty("fromSha").GetString());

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
    public async Task After_a_rewrite_an_old_moment_keeps_its_commits_until_Git_or_the_projection_is_gone()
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
        Assert.All(await reading.TreeAsync(again, HistoricalComparison.BranchToHere), t => Assert.Equal(HistoricalOutcome.Ok, t.Outcome));

        // Not read before, so it is not in memory, and Git has cleaned it up.
        reading.Compare = _ => Task.FromResult<object>(new { success = false, errorMessage = $"Commit {Sha("a2")[..7]} is not in this repository.", errorCode = "CommitMissing" });
        Assert.Equal(HistoricalOutcome.CommitGone, Assert.Single(await reading.TreeAsync(again, HistoricalComparison.ThisCommit)).Outcome);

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
    public async Task In_a_real_shallow_clone_no_step_is_compared_with_the_empty_tree()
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
            await reading.TreeAsync(moment, comparison);
        Assert.All(reading.Compared, c => Assert.Equal((story["c3"], story["m"]), (c.GetProperty("fromSha").GetString(), c.GetProperty("toSha").GetString())));
        Assert.Equal(["side"], story.Diff(story["c3"], story["m"]).Keys);
        Assert.Equal("The clone is cut.", Assert.Single(moment.Repositories).Notice);

        // The commit it merged is cut off too: what that one changed is not known, and nothing is compared.
        reading.Compared.Clear();
        var rig = reading.Server.Rig;
        var side = (await reading.Service.OpenSideCommitAsync(rig.Ctx.WorkspaceId, rig.Workspace, rig.Ctx.RepositoryId, story["side"])).Value!;
        Assert.True(side.Commit.IsParentMissing);
        Assert.Empty(await reading.TreeAsync(side, HistoricalComparison.ThisCommit));
        Assert.Empty(reading.Compared);
    }

    [Fact]
    public async Task A_true_root_commit_is_compared_with_the_empty_tree()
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
            await reading.TreeAsync(moment, comparison);
        Assert.Equal((JsonValueKind.Null, story["c1"]), (Assert.Single(reading.Compared).GetProperty("fromSha").ValueKind, reading.Compared[0].GetProperty("toSha").GetString()));
    }

    [Fact]
    public async Task One_view_with_many_repositories_does_not_make_another_wait_for_all_of_them()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        List<int> ids = [];
        for (var i = 0; i < 8; i++)
            ids.Add(await reading.Server.AddRepositoryAsync($"many{i}"));
        var small = (await reading.OpenAsync(2)).Value!;
        var large = small with { Repositories = ids.Select((id, i) => new HistoricalRepository { RepositoryId = id, Name = $"many{i}", Sha = Sha($"m{i}") }).ToList() };
        List<(string Name, TaskCompletionSource<object> Answer)> asked = [];
        reading.Compare = args =>
        {
            var answer = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (asked)
                asked.Add((args.GetProperty("repositoryName").GetString()!, answer));
            return answer.Task;
        };
        async Task AskedAsync(int count) => await UntilAsync(count, Count);

        static async Task UntilAsync(int count, Func<int> actual)
        {
            for (var i = 0; i < 400 && actual() < count; i++)
                await Task.Delay(25);
            Assert.Equal(count, actual());
        }

        int Count()
        {
            lock (asked)
                return asked.Count;
        }

        var many = reading.TreeAsync(large, HistoricalComparison.BranchToHere);
        await AskedAsync(2);
        // Of the eight only two stand in the queue. The small view stands there too before anything is answered, so it is next.
        var comparisons = reading.Comparisons;
        Assert.Equal(2, comparisons.Asked);
        var one = reading.TreeAsync(small, HistoricalComparison.ThisCommit);
        await UntilAsync(3, () => comparisons.Asked);
        for (var i = 0; i < 9; i++)
        {
            asked[i].Answer.SetResult(new { success = true, comparison = new GitRevisionComparison { Files = [] } });
            await AskedAsync(Math.Min(9, i + 3));
        }

        await Task.WhenAll(many, one).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, asked.FindIndex(a => a.Name == "graymoon-api"));
        Assert.Equal(0, comparisons.Asked);
        Assert.NotEqual(0, web);
    }

    [Fact]
    public async Task What_is_in_memory_is_not_given_for_a_repository_that_left_the_context()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;
        Assert.All(await reading.TreeAsync(moment, HistoricalComparison.BranchToHere), t => Assert.Equal(HistoricalOutcome.Ok, t.Outcome));

        await using (var db = await reading.Server.Rig.OpenDbAsync())
            await db.WorkspaceRepositories.Where(l => l.RepositoryId == web).ExecuteDeleteAsync();
        var tree = await reading.TreeAsync(moment, HistoricalComparison.BranchToHere);

        var left = tree.Single(t => t.Range.RepositoryId == web);
        Assert.Equal((HistoricalOutcome.NotFound, 0), (left.Outcome, left.Files.Count));
        Assert.Equal(HistoricalOutcome.Ok, tree.Single(t => t.Range.RepositoryId != web).Outcome);
    }

    /// <summary>Its folder can be gone while the one of the other context is there.</summary>
    [Fact]
    public async Task A_failure_in_one_context_is_no_answer_for_another_one()
    {
        var cache = new RevisionComparisonCache();
        var held = new TaskCompletionSource<HistoricalAnswer<List<GitRevisionFileChange>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<HistoricalAnswer<IReadOnlyList<GitRevisionFileChange>>> GetAsync(int context) => cache.GetAsync(
            new(context), new HistoricalRange(1, "r", null, Sha("x")), RevisionComparisonCache.TurnsOfOneView(),
            _ => context == 1 ? held.Task : Task.FromResult(new HistoricalAnswer<List<GitRevisionFileChange>>(HistoricalOutcome.Ok, [File("a")])), CancellationToken.None);

        var (first, same, other) = (GetAsync(1), GetAsync(1), GetAsync(2));
        held.SetResult(new(HistoricalOutcome.Failed, Error: "The folder is gone."));
        var answers = await Task.WhenAll(first, same, other).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal([HistoricalOutcome.Failed, HistoricalOutcome.Failed, HistoricalOutcome.Ok], answers.Select(a => a.Outcome));
        Assert.Equal("a", Assert.Single(answers[2].Value!).Path);
    }

    [Fact]
    public async Task What_another_view_read_is_not_given_for_a_repository_that_left_the_context_meanwhile()
    {
        var (reading, web) = await TwoRepositoriesAsync();
        await using var _ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;
        moment = moment with { Repositories = [.. moment.Repositories.Where(r => r.RepositoryId == web)] };
        var answer = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reading.Compare = _ => { asked.TrySetResult(); return answer.Task; };

        var one = reading.TreeAsync(moment, HistoricalComparison.BranchToHere);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var two = reading.TreeAsync(moment, HistoricalComparison.BranchToHere);
        await using (var db = await reading.Server.Rig.OpenDbAsync())
            await db.WorkspaceRepositories.Where(l => l.RepositoryId == web).ExecuteDeleteAsync();
        answer.SetResult(new { success = true, comparison = new GitRevisionComparison { Files = [File("web.cs")] } });

        foreach (var tree in new[] { await one, await two })
            Assert.Equal((HistoricalOutcome.NotFound, 0), (Assert.Single(tree).Outcome, tree[0].Files.Count));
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

    [Fact]
    public async Task A_missing_commit_is_known_by_its_code_and_a_Worker_that_left_by_what_it_says()
    {
        var (reading, _) = await TwoRepositoriesAsync();
        await using var __ = reading;
        var moment = (await reading.OpenAsync(2)).Value!;

        reading.Compare = _ => Task.FromResult<object>(new { success = false, errorMessage = "In other words.", errorCode = "CommitMissing" });
        Assert.Equal(HistoricalOutcome.CommitGone, Assert.Single(await reading.TreeAsync(moment, HistoricalComparison.ThisCommit)).Outcome);
        reading.Compare = _ => Task.FromResult<object>(new { success = false, errorMessage = $"Commit {Sha("a2")[..7]} is not in this repository." });
        Assert.Equal(HistoricalOutcome.Failed, Assert.Single(await reading.TreeAsync(moment, HistoricalComparison.ThisCommit)).Outcome);

        // It went away while the command was on its way: the bridge answers with this text and the next look finds a new one.
        reading.Compare = _ => Task.FromResult<object>(new { success = false, errorMessage = "Worker not connected." });
        Assert.Equal(HistoricalOutcome.WorkerUnavailable, Assert.Single(await reading.TreeAsync(moment, HistoricalComparison.ThisCommit)).Outcome);
    }
}
