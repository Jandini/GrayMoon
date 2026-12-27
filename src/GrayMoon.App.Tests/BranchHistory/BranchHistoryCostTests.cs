using System.Data.Common;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static GrayMoon.App.Tests.BranchHistory.Rig;

namespace GrayMoon.App.Tests.BranchHistory;

/// <summary>What the histories cost while nothing changes: a history without an answer, an edit, a sync, a start of the App.</summary>
public sealed class BranchHistoryCostTests
{
    /// <summary>Records what is written to the history tables, with the number of rows, and lets a test act before a statement.</summary>
    private sealed class HistoryWrites : DbCommandInterceptor
    {
        private readonly List<(string Statement, int Rows)> _written = [];

        public Func<string, Task>? Before { get; set; }

        public (string Statement, int Rows)[] Take()
        {
            lock (_written)
            {
                var written = _written.ToArray();
                _written.Clear();
                return written;
            }
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Before is { } before && IsHistory(command))
                await before(command.CommandText);
            return result;
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (IsHistory(command))
            {
                lock (_written)
                    _written.Add((command.CommandText, result));
            }

            return ValueTask.FromResult(result);
        }

        private static bool IsHistory(DbCommand command) =>
            command.CommandText.Contains("WorkspaceGitContextBranchHistories") || command.CommandText.Contains("WorkspaceGitContextCommit");
    }

    private sealed class Commits : DbTransactionInterceptor
    {
        public Func<Task>? AfterNext { get; set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (AfterNext is not { } after)
                return;
            AfterNext = null;
            await after();
        }
    }

    private static async Task<Rig> OpenedAsync(HistoryWrites? writes = null, TimeSpan workerClockOffset = default)
    {
        var rig = await CreateAsync(configureDb: writes is null ? null : o => o.AddInterceptors(writes));
        rig.WorkerClockOffset = workerClockOffset;
        rig.WorkspaceCheckout.Commits = [Commit("b", "a"), Commit("a", "base")];
        await rig.OpenAsync(rig.Workspace);
        await rig.ScanAsync(rig.Workspace, Sha("b"), "feature/x");
        await rig.SettleAsync();
        return rig;
    }

    private static async Task EditAsync(Rig rig, int times)
    {
        for (var edit = 1; edit <= times; edit++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(10));
            await rig.ScanAsync(rig.Workspace, rig.WorkspaceCheckout.HeadSha, "feature/x", changedFiles: edit);
            await rig.SettleAsync();
        }
    }

    // ---------------------------------------------------------------- a history without an answer

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_an_old_Git_edits_cost_no_reads_and_no_writes_and_a_commit_costs_one_read(bool wasRead)
    {
        var writes = new HistoryWrites();
        await using var rig = await CreateAsync(configureDb: o => o.AddInterceptors(writes));
        rig.WorkspaceCheckout.Commits = [Commit("b", "a"), Commit("a", "base")];
        if (wasRead)
            await rig.OpenAsync(rig.Workspace);
        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Unavailable;
        rig.WorkspaceCheckout.Reason = "Branch Activity needs Git 2.31 or newer.";
        await rig.OpenAsync(rig.Workspace);

        // The first scan after the answer could mean that the checkout is back. It is not that, and the scans that follow say nothing new.
        await EditAsync(rig, 1);
        rig.WorkspaceCheckout.Requests.Clear();
        rig.Changes.Clear();
        writes.Take();
        await EditAsync(rig, 5);

        Assert.Empty(rig.WorkspaceCheckout.Requests);
        Assert.Empty(rig.Changes);
        Assert.Empty(writes.Take());

        rig.WorkspaceCheckout.Commits = [Commit("c", "b"), .. rig.WorkspaceCheckout.Commits];
        await EditAsync(rig, 3);
        Assert.Single(rig.WorkspaceCheckout.Requests);
        Assert.Equal("Branch Activity needs Git 2.31 or newer.", (await rig.RowAsync(rig.Workspace)).Reason);
    }

    [Fact]
    public async Task A_failed_history_is_not_read_again_for_an_edit_but_for_a_commit_a_refresh_and_an_opened_page()
    {
        await using var rig = await OpenedAsync();
        rig.WorkspaceCheckout.Override = (_, _) => Task.FromResult<object>(new { success = false, errorMessage = "The log could not be read." });
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        rig.WorkspaceCheckout.Requests.Clear();
        rig.Changes.Clear();

        await EditAsync(rig, 5);
        Assert.Empty(rig.WorkspaceCheckout.Requests);
        Assert.Empty(rig.Changes);
        Assert.Equal((BranchHistoryState.Failed, "The log could not be read."), ((await rig.RowAsync(rig.Workspace)).State, (await rig.RowAsync(rig.Workspace)).LastError));

        rig.WorkspaceCheckout.Commits = [Commit("c", "b"), .. rig.WorkspaceCheckout.Commits];
        await EditAsync(rig, 2);
        Assert.Single(rig.WorkspaceCheckout.Requests);

        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        Assert.Equal(2, rig.WorkspaceCheckout.Requests.Count);

        rig.WorkspaceCheckout.Override = null;
        await rig.OpenAsync(rig.Workspace);
        Assert.Equal(BranchHistoryState.Ready, (await rig.RowAsync(rig.Workspace)).State);
        Assert.Equal(["a", "b", "c"], await rig.SubjectsAsync(rig.Workspace));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task A_missing_checkout_costs_nothing_while_others_are_edited_and_is_read_when_a_scan_finds_it_again(int hoursTheWorkerIsAhead)
    {
        await using var rig = await OpenedAsync(workerClockOffset: TimeSpan.FromHours(hoursTheWorkerIsAhead));
        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Unavailable;
        rig.WorkspaceCheckout.Reason = "The repository is not on this computer.";
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        rig.WorkspaceCheckout.Requests.Clear();

        // A folder that is not there is not scanned. These are edits in other repositories of the context.
        for (var edit = 0; edit < 5; edit++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(10));
            rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(rig.Ctx.WorkspaceId, rig.Workspace.Value);
            await rig.SettleAsync();
        }

        Assert.Empty(rig.WorkspaceCheckout.Requests);

        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Complete;
        rig.WorkspaceCheckout.Reason = null;
        await EditAsync(rig, 1);
        Assert.Equal((BranchHistoryState.Ready, null), ((await rig.RowAsync(rig.Workspace)).State, (await rig.RowAsync(rig.Workspace)).Reason));
        Assert.Single(rig.WorkspaceCheckout.Requests);
    }

    [Fact]
    public async Task A_history_that_stays_deferred_is_asked_for_but_not_written_again()
    {
        var writes = new HistoryWrites();
        await using var rig = await OpenedAsync(writes);
        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Deferred;
        rig.WorkspaceCheckout.Reason = "A merge is in progress.";
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        rig.Changes.Clear();
        writes.Take();

        await EditAsync(rig, 3);
        Assert.Empty(writes.Take());
        Assert.Empty(rig.Changes);

        rig.WorkspaceCheckout.Coverage = GitHistoryCoverage.Complete;
        rig.WorkspaceCheckout.Reason = null;
        await EditAsync(rig, 1);
        Assert.Equal(BranchHistoryState.Ready, (await rig.RowAsync(rig.Workspace)).State);
    }

    [Theory]
    [InlineData(BranchHistoryState.Failed)]
    [InlineData(BranchHistoryState.Deferred)]
    public async Task A_read_that_cannot_start_keeps_the_state_and_its_reason_and_starts_when_the_Worker_is_back(BranchHistoryState state)
    {
        await using var rig = await OpenedAsync();
        await rig.SetRowAsync(rig.Workspace, row =>
        {
            row.State = state;
            row.LastError = state == BranchHistoryState.Failed ? "The log could not be read." : null;
            row.Reason = state == BranchHistoryState.Deferred ? "A merge is in progress." : null;
        });
        rig.Ctx.WorkerBridge.IsWorkerConnected = false;
        await rig.OpenAsync(rig.Workspace);

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal(state, row.State);
        Assert.Equal(state == BranchHistoryState.Failed ? "The log could not be read." : null, row.LastError);
        Assert.Equal(state == BranchHistoryState.Deferred ? "A merge is in progress." : null, row.Reason);

        rig.Ctx.WorkerBridge.IsWorkerConnected = true;
        rig.Ctx.Resolve<WorkerConnectionTracker>().OnWorkerConnected("worker-1");
        await rig.SettleAsync();
        Assert.Equal((BranchHistoryState.Ready, null), ((await rig.RowAsync(rig.Workspace)).State, (await rig.RowAsync(rig.Workspace)).LastError));
    }

    // ---------------------------------------------------------------- a sync

    [Fact]
    public async Task A_check_that_finds_nothing_new_writes_nothing()
    {
        var writes = new HistoryWrites();
        await using var rig = await OpenedAsync(writes);
        var before = await rig.RowAsync(rig.Workspace);
        rig.WorkspaceCheckout.Requests.Clear();
        writes.Take();

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Hydrator.RefsMayHaveMoved(rig.Ctx.WorkspaceRepositoryId);
        await rig.SettleAsync();

        Assert.Single(rig.WorkspaceCheckout.Requests);
        Assert.Empty(writes.Take());
        // The time belongs to what is stored, so it stays with it.
        Assert.Equal((before.RefreshedAtUtc, before.Generation), ((await rig.RowAsync(rig.Workspace)).RefreshedAtUtc, (await rig.RowAsync(rig.Workspace)).Generation));
    }

    [Fact]
    public async Task A_history_that_is_ahead_of_the_last_scan_is_read_again_for_its_own_scans_only()
    {
        await using var rig = await OpenedAsync();
        // The scan is from before the commit that the read already found.
        await rig.ScanAsync(rig.Workspace, Sha("a"), "feature/x");
        await rig.SettleAsync();
        rig.WorkspaceCheckout.Requests.Clear();

        for (var edit = 0; edit < 3; edit++)
        {
            rig.Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(rig.Ctx.WorkspaceId, rig.Workspace.Value);
            await rig.SettleAsync();
        }

        Assert.Empty(rig.WorkspaceCheckout.Requests);
        await rig.ScanAsync(rig.Workspace, Sha("a"), "feature/x");
        await rig.SettleAsync();
        Assert.Single(rig.WorkspaceCheckout.Requests);
    }

    // ---------------------------------------------------------------- a start of the App

    /// <summary>A history nobody opened for 91 days, with more commits than one transaction deletes.</summary>
    private static async Task<WorkspaceFeatureContextId> SeedExpiredAsync(Rig rig, int commits)
    {
        var context = await rig.AddFeatureAsync("expired");
        await using var db = await rig.OpenDbAsync();
        db.WorkspaceGitContextBranchHistories.Add(new WorkspaceGitContextBranchHistory
        {
            WorkspaceFeatureContextId = context.Value,
            WorkspaceRepositoryId = rig.Ctx.WorkspaceRepositoryId,
            State = BranchHistoryState.Ready,
            RangeKey = "stored",
            Generation = 3,
            CommitCount = commits,
            LastViewedAtUtc = rig.Clock.GetUtcNow().UtcDateTime.AddDays(-91),
        });
        await db.SaveChangesAsync();
        var history = await db.WorkspaceGitContextBranchHistories.SingleAsync(h => h.WorkspaceFeatureContextId == context.Value);
        db.WorkspaceGitContextCommits.AddRange(Enumerable.Range(1, commits).Select(i => new WorkspaceGitContextCommit
        {
            HistoryId = history.Id,
            Sha = Sha($"c{i}"),
            Ordinal = i,
            FileCount = 1,
            Files = [new WorkspaceGitContextCommitFile { Path = $"{i}.cs" }],
        }));
        await db.SaveChangesAsync();
        return context;
    }

    [Fact]
    public async Task A_large_unused_history_is_deleted_in_pieces()
    {
        var writes = new HistoryWrites();
        await using var rig = await CreateAsync(start: false, configureDb: o => o.AddInterceptors(writes));
        await SeedExpiredAsync(rig, commits: 950);
        writes.Take();

        await rig.Store.DeleteUnusedAsync(CancellationToken.None);

        var deletes = writes.Take().Where(w => w.Statement.StartsWith("DELETE", StringComparison.Ordinal)).ToList();
        Assert.All(deletes, d => Assert.InRange(d.Rows, 0, 200));
        await using var db = await rig.OpenDbAsync();
        Assert.Equal((0, 0, 0), (await db.WorkspaceGitContextBranchHistories.CountAsync(), await db.WorkspaceGitContextCommits.CountAsync(), await db.WorkspaceGitContextCommitFiles.CountAsync()));
    }

    [Fact]
    public async Task A_history_that_is_opened_while_it_is_being_deleted_stays_and_is_read_whole()
    {
        var commits = new Commits();
        await using var rig = await CreateAsync(start: false, configureDb: o => o.AddInterceptors(commits));
        var context = await SeedExpiredAsync(rig, commits: 450);
        // Between two pieces: the page is opened as soon as the first one is stored.
        commits.AfterNext = () => rig.Store.EnsureViewedAsync(context.Value, CancellationToken.None);
        rig.Checkout("expired").Branch = "expired";
        rig.Checkout("expired").Commits = Enumerable.Range(1, 450).Reverse().Select(i => Commit($"c{i}", $"c{i - 1}")).ToArray();

        await rig.Store.DeleteUnusedAsync(CancellationToken.None);
        Assert.Null(commits.AfterNext);
        await using (var db = await rig.OpenDbAsync())
        {
            Assert.Equal(250, await db.WorkspaceGitContextCommits.CountAsync());
        }

        Assert.Equal((BranchHistoryState.Missing, ""), ((await rig.RowAsync(context)).State, (await rig.RowAsync(context)).RangeKey));
        await rig.Hydrator.StartAsync(CancellationToken.None);
        await rig.OpenAsync(context);
        var stored = await rig.CommitsAsync(context);
        Assert.Equal(450, stored.Count);
        Assert.All(stored, c => Assert.Single(c.Files));
        Assert.True((await rig.RowAsync(context)).Generation > 3);
    }

    /// <summary>The answer of that read is dropped: the cleanup raised the generation. Who opened it asked for another read, and that one has the result.</summary>
    [Fact]
    public async Task A_history_that_is_opened_while_it_is_being_deleted_and_read_does_not_stay_without_an_answer()
    {
        var commits = new Commits();
        await using var rig = await CreateAsync(start: false, configureDb: o => o.AddInterceptors(commits));
        // The cleanup of the start is over when this one is gone, and does not meet the one below.
        var bait = await rig.AddFeatureAsync("bait");
        await rig.Store.EnsureViewedAsync(bait.Value, CancellationToken.None);
        await rig.SetRowAsync(bait, row => row.LastViewedAtUtc = rig.Clock.GetUtcNow().UtcDateTime.AddDays(-91));
        await rig.Hydrator.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => rig.Log.Entries.Any(e => e.Message.StartsWith("Deleted branch histories", StringComparison.Ordinal)));

        var context = await SeedExpiredAsync(rig, commits: 450);
        var checkout = rig.Checkout("expired");
        checkout.Branch = "expired";
        checkout.Commits = Enumerable.Range(1, 450).Reverse().Select(i => Commit($"c{i}", $"c{i - 1}")).ToArray();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        checkout.Override = async (request, _) =>
        {
            await release.Task;
            return checkout.Answer(request);
        };
        await rig.Cache.RequestRefreshAsync(context); // does not count as opened
        await Wait.UntilAsync(() => checkout.Requests.Count == 1);
        commits.AfterNext = () => rig.Cache.EnsureWatchedAsync(context);

        await rig.Store.DeleteUnusedAsync(CancellationToken.None);
        Assert.Equal(BranchHistoryState.Missing, (await rig.RowAsync(context)).State);
        release.SetResult();
        await rig.SettleAsync();

        Assert.Equal(2, checkout.Requests.Count);
        Assert.Equal((BranchHistoryState.Ready, 450), ((await rig.RowAsync(context)).State, (await rig.CommitsAsync(context)).Count));
    }

    [Fact]
    public async Task The_start_of_the_App_does_not_wait_for_the_stored_histories()
    {
        var writes = new HistoryWrites();
        await using var rig = await CreateAsync(start: false, configureDb: o => o.AddInterceptors(writes));
        using var release = new ManualResetEventSlim();
        // Blocks the thread, as a slow disk does with SQLite, where nothing is asynchronous.
        writes.Before = _ =>
        {
            release.Wait();
            return Task.CompletedTask;
        };

        try
        {
            await Task.Run(() => rig.Hydrator.StartAsync(CancellationToken.None)).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task A_Worker_that_connected_before_the_hydrator_listened_is_not_missed()
    {
        await using var rig = await CreateAsync(start: false);
        rig.WorkspaceCheckout.Commits = [Commit("a", "base")];
        await rig.Store.EnsureViewedAsync(rig.Workspace.Value, CancellationToken.None);
        rig.Ctx.Resolve<WorkerConnectionTracker>().OnWorkerConnected("worker-1");

        await rig.Hydrator.StartAsync(CancellationToken.None);
        await Wait.UntilAsync(() => rig.RowAsync(rig.Workspace).GetAwaiter().GetResult().State == BranchHistoryState.Ready);
        Assert.Equal(["a"], await rig.SubjectsAsync(rig.Workspace));
    }

    // ---------------------------------------------------------------- a removed repository

    [Fact]
    public async Task A_repository_that_left_a_Feature_takes_its_history_along_while_the_others_stay()
    {
        await using var rig = await CreateAsync(start: false);
        var feature = await rig.AddFeatureAsync("feat");
        int otherLink;
        await using (var db = await rig.OpenDbAsync())
        {
            var connectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync();
            var other = new WorkspaceRepositoryLink { WorkspaceId = rig.Ctx.WorkspaceId, Repository = new Repository { ConnectorId = connectorId, RepositoryName = "other", OrgName = "acme", CloneUrl = "https://example/other.git" } };
            db.WorkspaceRepositories.Add(other);
            await db.SaveChangesAsync();
            otherLink = other.WorkspaceRepositoryId;
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = feature.Value,
                WorkspaceRepositoryId = otherLink,
                WorktreePath = @"C:\Users\test\.graymoon\test-ws\features\feat\other",
                BaseCommitSha = "",
                State = WorkspaceFeatureRepositoryState.Ready,
            });
            foreach (var link in new[] { rig.Ctx.WorkspaceRepositoryId, otherLink })
            {
                db.WorkspaceGitContextCommits.Add(new WorkspaceGitContextCommit
                {
                    Sha = Sha("a"),
                    History = new WorkspaceGitContextBranchHistory { WorkspaceFeatureContextId = feature.Value, WorkspaceRepositoryId = link, LastViewedAtUtc = rig.Clock.GetUtcNow().UtcDateTime },
                    Files = [new WorkspaceGitContextCommitFile { Path = $"{link}" }],
                });
            }

            await db.SaveChangesAsync();
        }

        // The folder of "other" is in use, so the Feature stays with that one repository.
        rig.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, hasUpstream = true, branch = "feat", featureBranchHasUpstream = true });
        rig.Ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        rig.Ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, args =>
            System.Text.Json.JsonSerializer.Serialize(args).Contains("other")
                ? new WorkerCommandResponse(false, new { success = false, failureKind = "PathInUse", errorMessage = "The folder is in use." }, "The folder is in use.")
                : new WorkerCommandResponse(true, new { success = true }, null));
        await using (var scope = rig.Ctx.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RemoveFeatureAsync(
                feature, new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });
        }

        await using var read = await rig.OpenDbAsync();
        Assert.Equal(
            [WorkspaceFeatureRepositoryState.Removed],
            await read.WorkspaceFeatureRepositories.Where(r => r.WorkspaceFeatureContextId == feature.Value && r.WorkspaceRepositoryId == rig.Ctx.WorkspaceRepositoryId).Select(r => r.State).ToListAsync());
        Assert.Equal([otherLink], await read.WorkspaceGitContextBranchHistories.Select(h => h.WorkspaceRepositoryId).ToListAsync());
        Assert.Equal([$"{otherLink}"], await read.WorkspaceGitContextCommitFiles.Select(f => f.Path).ToListAsync());
        Assert.Equal(1, await read.WorkspaceGitContextCommits.CountAsync());
    }

    [Fact]
    public async Task A_history_of_a_removed_repository_is_neither_listed_nor_read_and_goes_at_the_next_start()
    {
        await using var rig = await CreateAsync();
        var feature = await rig.AddFeatureAsync("feat");
        rig.Checkout("feat").Branch = "feat";
        rig.Checkout("feat").Commits = [Commit("a", "base")];
        await rig.OpenAsync(feature);
        rig.Checkout("feat").Requests.Clear();
        // As the removal of an earlier version left it.
        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.State, WorkspaceFeatureRepositoryState.Removed));
        await rig.SetRowAsync(feature, row => row.State = BranchHistoryState.Failed);

        await rig.OpenAsync(feature);
        await rig.Cache.RequestRefreshAsync(feature);
        await rig.ScanAsync(feature, Sha("z"), "feat");
        rig.Hydrator.RefsMayHaveMoved(rig.Ctx.WorkspaceRepositoryId);
        rig.Ctx.Resolve<WorkerConnectionTracker>().OnWorkerConnected("worker-1");
        await rig.SettleAsync();

        Assert.Empty(rig.Checkout("feat").Requests);
        Assert.Empty(await rig.Store.ListAsync(feature.Value, null, CancellationToken.None));
        Assert.Equal((1, 0), await rig.Store.DeleteUnusedAsync(CancellationToken.None));
    }
}
