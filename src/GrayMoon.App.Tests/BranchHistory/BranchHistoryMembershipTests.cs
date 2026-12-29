using System.Data.Common;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.BranchActivity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GrayMoon.App.Tests.BranchHistory.Rig;

namespace GrayMoon.App.Tests.BranchHistory;

/// <summary>Repositories that come and go while Activity is open, and lookups that fail.</summary>
public sealed class BranchHistoryMembershipTests
{
    /// <summary>Lets the statements fail that <see cref="Fails"/> names.</summary>
    private sealed class FailingReads : DbCommandInterceptor
    {
        private int _failures;

        public Func<string, bool>? Fails { get; set; }
        public required Exception Error { get; init; }

        /// <summary>For updates; null for <see cref="Error"/>.</summary>
        public Exception? UpdateError { get; init; }
        public int Failures => Volatile.Read(ref _failures);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Fails?.Invoke(command.CommandText) != true)
                return ValueTask.FromResult(result);
            Interlocked.Increment(ref _failures);
            throw Error;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fails?.Invoke(command.CommandText) != true)
                return ValueTask.FromResult(result);
            Interlocked.Increment(ref _failures);
            throw UpdateError ?? Error;
        }
    }

    private static async Task<Rig> OpenedAsync(IInterceptor? interceptor = null)
    {
        var rig = await CreateAsync(configureDb: interceptor is null ? null : o => o.AddInterceptors(interceptor));
        rig.WorkspaceCheckout.Commits = [Commit("a", "base")];
        await rig.OpenAsync(rig.Workspace);
        rig.WorkspaceCheckout.Requests.Clear();
        return rig;
    }

    private static async Task<List<WorkspaceGitContextBranchHistory>> RowsAsync(Rig rig, int linkId)
    {
        await using var db = await rig.OpenDbAsync();
        return await db.WorkspaceGitContextBranchHistories.AsNoTracking().Where(h => h.WorkspaceRepositoryId == linkId).ToListAsync();
    }

    // ---------------------------------------------------------------- a new repository

    [Fact]
    public async Task Refresh_reads_a_repository_that_was_added_after_Activity_was_opened()
    {
        await using var rig = await OpenedAsync();
        var web = await rig.AddRepositoryAsync("web");
        var api = await rig.AddRepositoryAsync("api");
        rig.Checkout("test-ws", "web").Commits = [Commit("w", "base")];
        rig.Checkout("test-ws", "api").Commits = [Commit("p", "base")];

        await rig.Cache.RequestRefreshAsync(rig.Workspace, [web.RepositoryId]);
        await rig.SettleAsync();
        var row = Assert.Single(await RowsAsync(rig, web.WorkspaceRepositoryId));
        Assert.Equal((BranchHistoryState.Ready, Sha("w")), (row.State, row.TipSha));
        // A row that nobody reads would stay without a history.
        Assert.Empty(await RowsAsync(rig, api.WorkspaceRepositoryId));

        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        Assert.Equal(BranchHistoryState.Ready, Assert.Single(await RowsAsync(rig, api.WorkspaceRepositoryId)).State);
    }

    [Fact]
    public async Task Refresh_reads_the_first_repository_of_a_Workspace_that_was_empty_when_it_was_opened()
    {
        await using var rig = await CreateAsync();
        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceRepositories.ExecuteDeleteAsync();
        await rig.OpenAsync(rig.Workspace);
        var web = await rig.AddRepositoryAsync("web");
        rig.Checkout("test-ws", "web").Commits = [Commit("w", "base")];

        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();

        var row = Assert.Single(await RowsAsync(rig, web.WorkspaceRepositoryId));
        Assert.Equal((BranchHistoryState.Ready, rig.Clock.GetUtcNow().UtcDateTime), (row.State, row.LastViewedAtUtc));
    }

    [Theory]
    [InlineData(WorkspaceFeatureRepositoryState.Removing, true)]
    [InlineData(WorkspaceFeatureRepositoryState.Removing, false)]
    [InlineData(WorkspaceFeatureRepositoryState.Removed, true)]
    [InlineData(WorkspaceFeatureRepositoryState.Removed, false)]
    public async Task A_signal_and_a_Refresh_give_a_repository_a_history_until_it_left_the_Feature(WorkspaceFeatureRepositoryState state, bool isSignal)
    {
        await using var rig = await CreateAsync();
        var feature = await rig.AddFeatureAsync("feat");
        // Another repository is there and has a history, so the context is watched.
        await rig.AddMemberAsync(feature, "other");
        await rig.Cache.RequestRefreshAsync(feature);
        await rig.SettleAsync();
        await using (var db = await rig.OpenDbAsync())
        {
            await db.WorkspaceGitContextBranchHistories.Where(h => h.WorkspaceRepositoryId == rig.Ctx.WorkspaceRepositoryId).ExecuteDeleteAsync();
            await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.State, state));
        }

        if (isSignal)
            rig.Hydrator.RefsMayHaveMoved(rig.Ctx.WorkspaceRepositoryId);
        else
            await rig.Cache.RequestRefreshAsync(feature);
        await rig.SettleAsync();

        // A removal that stopped halfway leaves the others in Removing, and the page shows them.
        Assert.Equal(state == WorkspaceFeatureRepositoryState.Removing ? 1 : 0, (await RowsAsync(rig, rig.Ctx.WorkspaceRepositoryId)).Count);
    }

    /// <summary>
    /// A repository the Feature does not have, and one that is still being added, have no checkout to read: they are not
    /// waited for and not shown. One that is being removed is shown as before, because the removal can stop halfway.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(WorkspaceFeatureRepositoryState.Pending, false)]
    [InlineData(WorkspaceFeatureRepositoryState.Ready, true)]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair, true)]
    [InlineData(WorkspaceFeatureRepositoryState.Removing, true)]
    [InlineData(WorkspaceFeatureRepositoryState.Removed, false)]
    public async Task Branch_Activity_shows_and_reads_the_repositories_that_have_a_history_in_the_Feature(WorkspaceFeatureRepositoryState? state, bool isShown)
    {
        await using var rig = await CreateAsync();
        var feature = await rig.AddFeatureAsync("feat");
        var other = state is { } row ? await rig.AddMemberAsync(feature, "other", row) : await rig.AddRepositoryAsync("other");

        await rig.OpenAsync(feature);
        // The other repository moves in the main checkout while Activity of the Feature is open.
        rig.Hydrator.RefsMayHaveMoved(other.WorkspaceRepositoryId);
        await rig.SettleAsync();

        await using var scope = rig.Ctx.CreateScope();
        var manifest = (await scope.ServiceProvider.GetRequiredService<IWorkspaceBranchActivityQueries>().GetManifestAsync(rig.Ctx.WorkspaceId, feature)).Value!;
        int[] expected = isShown ? [rig.Ctx.RepositoryId, other.RepositoryId] : [rig.Ctx.RepositoryId];
        Assert.Equal(expected.Order(), manifest.Repositories.Select(r => r.Id).Order());
        Assert.Equal(isShown ? 1 : 0, (await RowsAsync(rig, other.WorkspaceRepositoryId)).Count);
        Assert.Equal(isShown, rig.Checkout("feat", "other").Requests.Count > 0);
    }

    [Fact]
    public async Task Refresh_reads_a_context_that_was_never_opened_and_it_is_watched_from_then_on()
    {
        await using var rig = await OpenedAsync();
        var feature = await rig.AddFeatureAsync("feat");
        rig.Checkout("feat").Branch = "feat";
        rig.Checkout("feat").Commits = [Commit("f", "base")];
        rig.Clock.Advance(TimeSpan.FromDays(1));

        await rig.Cache.RequestRefreshAsync(feature);
        await rig.SettleAsync();

        var row = await rig.RowAsync(feature);
        Assert.Equal((BranchHistoryState.Ready, Sha("f"), rig.Clock.GetUtcNow().UtcDateTime), (row.State, row.TipSha, row.LastViewedAtUtc));
        rig.Hydrator.RefsMayHaveMoved(rig.Ctx.WorkspaceRepositoryId);
        await rig.SettleAsync();
        Assert.Equal(2, rig.Checkout("feat").Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_repository_of_a_paused_context_is_read_after_the_pause(bool isSignal)
    {
        await using var rig = await OpenedAsync();
        var web = await rig.AddRepositoryAsync("web");
        rig.Checkout("test-ws", "web").Commits = [Commit("w", "base")];

        using (rig.Ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(rig.Ctx.WorkspaceId, rig.Workspace.Value))
        {
            if (isSignal)
                rig.Hydrator.RefsMayHaveMoved(web.WorkspaceRepositoryId);
            else
                await rig.Cache.RequestRefreshAsync(rig.Workspace);
            await rig.SettleAsync();
            Assert.Equal(BranchHistoryState.Stale, Assert.Single(await RowsAsync(rig, web.WorkspaceRepositoryId)).State);
            Assert.Empty(rig.Checkout("test-ws", "web").Requests);
        }

        await rig.SettleAsync();
        var row = Assert.Single(await RowsAsync(rig, web.WorkspaceRepositoryId));
        Assert.Equal((BranchHistoryState.Ready, Sha("w")), (row.State, row.TipSha));
        Assert.Single(rig.Checkout("test-ws", "web").Requests);
    }

    [Fact]
    public async Task A_repository_that_is_added_and_cloned_while_the_context_is_watched_gets_its_history_by_itself()
    {
        await using var rig = await OpenedAsync();
        await rig.AddFeatureAsync("never-opened");
        var viewedAt = rig.Clock.GetUtcNow().UtcDateTime;
        rig.Clock.Advance(TimeSpan.FromDays(1));
        var web = await rig.AddRepositoryAsync("web");
        rig.Checkout("test-ws", "web").Commits = [Commit("w", "base")];

        // What the first Sync stores after the clone.
        await using (var scope = rig.Ctx.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>().ApplyBatchAsync(
                rig.Workspace, rig.Ctx.WorkspaceId, [(web.RepositoryId, new RepositoryStateSnapshot { BranchName = "feature/x", HeadCommit = Sha("w"), IdentityProbed = true })]);
        }

        await rig.SettleAsync();
        // Only in the watched context, and nobody looked at it since: it stops being watched with the others.
        var row = Assert.Single(await RowsAsync(rig, web.WorkspaceRepositoryId));
        Assert.Equal((rig.Workspace.Value, BranchHistoryState.Ready, Sha("w"), viewedAt), (row.WorkspaceFeatureContextId, row.State, row.TipSha, row.LastViewedAtUtc));
        lock (rig.Changes)
            Assert.Contains(rig.Changes, c => c.RepositoryId == web.RepositoryId && c.Generation == 1);
    }

    [Fact]
    public async Task A_new_repository_gets_no_history_in_a_context_that_nobody_watches_any_more()
    {
        await using var rig = await OpenedAsync();
        rig.Clock.Advance(TimeSpan.FromDays(15));
        var web = await rig.AddRepositoryAsync("web");

        rig.Hydrator.RefsMayHaveMoved(web.WorkspaceRepositoryId);
        await rig.SettleAsync();

        Assert.Empty(await RowsAsync(rig, web.WorkspaceRepositoryId));
        Assert.Empty(rig.Checkout("test-ws", "web").Requests);
    }

    // ---------------------------------------------------------------- a lookup that fails

    public enum Failure { Busy, Locked, Full, NoWriteLease, Other, OtherSqlite }

    private static Exception Create(Failure failure) => failure switch
    {
        Failure.Busy => new SqliteException("database is locked", 5),
        Failure.Locked => new SqliteException("database table is locked", 6),
        Failure.Full => new SqliteException("database or disk is full", 13),
        Failure.NoWriteLease => new DatabaseWriteTimeoutException(TimeSpan.FromSeconds(30), "held by a test"),
        Failure.OtherSqlite => new SqliteException("no such column", 1),
        _ => new InvalidOperationException("A mistake in the code."),
    };

    private static LogLevel[] Problems(Rig rig) => rig.Log.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Level).ToArray();

    [Theory]
    [InlineData(Failure.Busy, false)]
    [InlineData(Failure.Locked, false)]
    [InlineData(Failure.Full, false)]
    [InlineData(Failure.Full, true)]
    [InlineData(Failure.NoWriteLease, true)]
    public async Task An_event_the_database_had_no_room_for_is_kept_and_looked_up_with_the_next_one(Failure failure, bool isWrite)
    {
        var reads = new FailingReads { Error = Create(failure) };
        await using var rig = await OpenedAsync(reads);
        var web = await rig.AddRepositoryAsync("web");
        rig.Checkout("test-ws", "web").Commits = [Commit("w", "base")];
        reads.Fails = sql => sql.Contains("WorkspaceGitContextBranchHistories") && sql.Contains("INSERT INTO") == isWrite;

        rig.Hydrator.RefsMayHaveMoved(web.WorkspaceRepositoryId);
        await Wait.UntilAsync(() => Problems(rig).Length == 1);
        Assert.Equal([LogLevel.Warning], Problems(rig));
        // No timer: only another event brings the next attempt.
        Assert.Null(rig.Clock.NextTimerDelay);
        Assert.True(rig.Hydrator.HasWaitingEvents);
        Assert.Equal(1, reads.Failures);

        reads.Fails = null;
        rig.Hydrator.RefsMayHaveMoved(int.MaxValue); // concerns nothing
        await rig.SettleAsync();

        Assert.Equal((BranchHistoryState.Ready, Sha("w")), (Assert.Single(await RowsAsync(rig, web.WorkspaceRepositoryId)).State, (await RowsAsync(rig, web.WorkspaceRepositoryId))[0].TipSha));
        Assert.Single(Problems(rig));
    }

    [Theory]
    [InlineData(Failure.Other)]
    [InlineData(Failure.OtherSqlite)]
    public async Task An_event_whose_lookup_fails_for_another_reason_is_logged_and_dropped_and_Refresh_repairs_it(Failure failure)
    {
        var reads = new FailingReads { Error = Create(failure) };
        await using var rig = await OpenedAsync(reads);
        reads.Fails = sql => sql.Contains("WorkspaceGitContextBranchHistories");
        // The parent moved: no scan shows that, only this signal says it.
        rig.WorkspaceCheckout.Excluded = [Sha("parent")];

        rig.Hydrator.RefsMayHaveMoved(rig.Ctx.WorkspaceRepositoryId);
        await rig.SettleAsync();
        Assert.Equal([LogLevel.Error], Problems(rig));
        Assert.Equal(1, reads.Failures);
        Assert.Null(rig.Clock.NextTimerDelay);

        reads.Fails = null;
        rig.Hydrator.RefsMayHaveMoved(int.MaxValue);
        await rig.SettleAsync();
        Assert.Empty(rig.WorkspaceCheckout.Requests);

        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        Assert.Equal(Sha("parent"), (await rig.RowAsync(rig.Workspace)).ExcludedShas);
    }

    [Theory]
    [InlineData(Failure.Busy)]
    [InlineData(Failure.Other)]
    public async Task A_lookup_that_fails_holds_up_no_other(Failure failure)
    {
        var reads = new FailingReads { Error = Create(failure) };
        await using var rig = await OpenedAsync(reads);
        var web = await rig.AddRepositoryAsync("web");
        rig.Checkout("test-ws", "web").Commits = [Commit("w", "base")];
        reads.Fails = sql => sql.Contains("WorkspaceGitContextBranchHistories") && sql.Contains("WorkspaceGitContextRepositoryStatuses");
        rig.WorkspaceCheckout.Commits = [Commit("b", "a"), Commit("a", "base")];

        await rig.ScanAsync(rig.Workspace, Sha("b"), "feature/x");
        rig.Hydrator.RefsMayHaveMoved(web.WorkspaceRepositoryId);
        await Wait.UntilAsync(() => rig.Checkout("test-ws", "web").Requests.Count == 1);

        Assert.NotEmpty(Problems(rig));
        Assert.Empty(rig.WorkspaceCheckout.Requests);
    }

    // ---------------------------------------------------------------- a read that the database fails

    /// <summary>The last query of what a read loads first.</summary>
    private static bool LoadsTarget(string sql) => sql.Contains("WorkspaceGitContextRepositoryStatuses") && !sql.Contains("WorkspaceGitContextBranchHistories");

    /// <summary>Not the update at the start of the App, which can still run: that one changes only the state.</summary>
    private static bool StoresHistory(string sql) => sql.Contains("UPDATE") && sql.Contains("WorkspaceGitContextBranchHistories") && sql.Contains("LastError");

    private static BranchHistoryKey KeyOf(Rig rig) => new(rig.Workspace.Value, rig.Ctx.WorkspaceRepositoryId);

    /// <summary>The row says that it is read, and nobody reads it. The map would wait for it for ever.</summary>
    private static async Task AssertIsShownAsFailedAsync(Rig rig)
    {
        await Wait.UntilAsync(() => rig.Cache.HasUnstoredRead(KeyOf(rig)));
        await using var scope = rig.Ctx.CreateScope();
        var manifest = await scope.ServiceProvider.GetRequiredService<IWorkspaceBranchActivityQueries>().GetManifestAsync(rig.Ctx.WorkspaceId, rig.Workspace);
        var repository = Assert.Single(manifest.Value!.Repositories);
        Assert.Equal(("Failed", BranchHistoryCondition.UnstoredError), (repository.State, repository.Error));
    }

    /// <summary>The first read of the Workspace, by Refresh: that brings no event of its own.</summary>
    private static async Task<Rig> ReadFirstAsync(FailingReads reads, Func<string, bool> fails)
    {
        var rig = await CreateAsync(configureDb: o => o.AddInterceptors(reads));
        rig.WorkspaceCheckout.Commits = [Commit("a", "base")];
        reads.Fails = fails;
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        return rig;
    }

    [Theory]
    [InlineData(Failure.Busy)]
    [InlineData(Failure.Full)]
    [InlineData(Failure.NoWriteLease)]
    public async Task A_read_that_cannot_start_because_the_database_is_busy_is_done_with_the_next_event(Failure failure)
    {
        var reads = new FailingReads { Error = Create(failure) };
        await using var rig = await ReadFirstAsync(reads, LoadsTarget);
        await Wait.UntilAsync(() => Problems(rig).Length == 1);
        Assert.Equal([LogLevel.Warning], Problems(rig));
        Assert.Equal(1, reads.Failures);
        Assert.Equal(BranchHistoryState.Missing, (await rig.RowAsync(rig.Workspace)).State);
        await AssertIsShownAsFailedAsync(rig);

        reads.Fails = null;
        rig.Hydrator.RefsMayHaveMoved(int.MaxValue); // concerns nothing
        await rig.SettleAsync();

        Assert.False(rig.Cache.HasUnstoredRead(KeyOf(rig)));
        Assert.Equal(BranchHistoryState.Ready, (await rig.RowAsync(rig.Workspace)).State);
        Assert.Single(Problems(rig));
    }

    [Fact]
    public async Task An_answer_that_a_full_database_does_not_take_is_read_again_with_the_next_event()
    {
        var reads = new FailingReads { Error = Create(Failure.Full) };
        await using var rig = await ReadFirstAsync(reads, sql => StoresHistory(sql) && sql.Contains("RefreshedAtUtc"));
        await Wait.UntilAsync(() => Problems(rig).Length == 1);
        Assert.Equal([LogLevel.Warning], Problems(rig));
        Assert.Equal(BranchHistoryState.Loading, (await rig.RowAsync(rig.Workspace)).State);
        await AssertIsShownAsFailedAsync(rig);

        reads.Fails = null;
        rig.Hydrator.RefsMayHaveMoved(int.MaxValue);
        await rig.SettleAsync();

        Assert.Equal(BranchHistoryState.Ready, (await rig.RowAsync(rig.Workspace)).State);
        Assert.Equal(["a"], await rig.SubjectsAsync(rig.Workspace));
    }

    [Fact]
    public async Task A_read_that_cannot_start_for_another_reason_is_failed_and_the_page_is_told()
    {
        var reads = new FailingReads { Error = Create(Failure.Other) };
        await using var rig = await ReadFirstAsync(reads, LoadsTarget);
        await rig.SettleAsync();

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Failed, "The history could not be read. The log has the details."), (row.State, row.LastError));
        Assert.Equal([LogLevel.Error], Problems(rig));
        Assert.Equal(1, reads.Failures);
        lock (rig.Changes)
            Assert.Equal(new BranchHistoryChange(rig.Ctx.WorkspaceId, rig.Workspace.Value, rig.Ctx.RepositoryId, 0), Assert.Single(rig.Changes));

        reads.Fails = null;
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        Assert.Equal(BranchHistoryState.Ready, (await rig.RowAsync(rig.Workspace)).State);
    }

    [Fact]
    public async Task What_could_not_be_stored_for_a_checkout_that_is_gone_is_forgotten_and_the_page_is_told()
    {
        var reads = new FailingReads { Error = Create(Failure.Other) };
        await using var rig = await ReadFirstAsync(reads, sql => LoadsTarget(sql) || StoresHistory(sql));
        await rig.SettleAsync();
        Assert.True(rig.Cache.HasUnstoredRead(KeyOf(rig)));
        var told = new List<int>();
        rig.Cache.UnstoredReadsChanged += told.Add;

        // One that is still there keeps it.
        rig.Hydrator.ForgetDeleted();
        await rig.SettleAsync();
        Assert.True(rig.Cache.HasUnstoredRead(KeyOf(rig)));
        Assert.Empty(told);

        reads.Fails = null;
        await using (var db = await rig.OpenDbAsync())
            await BranchHistoryRows.DeleteAsync(db, h => h.WorkspaceFeatureContextId == rig.Workspace.Value, CancellationToken.None);
        rig.Hydrator.ForgetDeleted();
        await rig.SettleAsync();

        Assert.False(rig.Cache.HasUnstoredRead(KeyOf(rig)));
        Assert.Equal([rig.Workspace.Value], told);
    }

    [Theory]
    [InlineData(Failure.Other)]
    [InlineData(Failure.Busy)]
    public async Task A_failure_that_cannot_be_stored_either_is_logged_without_a_loop(Failure whenStoring)
    {
        var reads = new FailingReads { Error = Create(Failure.Other), UpdateError = Create(whenStoring) };
        await using var rig = await ReadFirstAsync(reads, sql => LoadsTarget(sql) || StoresHistory(sql));
        await Wait.UntilAsync(() => Problems(rig).Length == 2);
        var isKept = whenStoring == Failure.Busy;
        Assert.Equal([LogLevel.Error, isKept ? LogLevel.Warning : LogLevel.Error], Problems(rig));
        if (!isKept)
            await rig.SettleAsync();
        Assert.Equal(2, reads.Failures);
        Assert.Equal(BranchHistoryState.Missing, (await rig.RowAsync(rig.Workspace)).State);
        await AssertIsShownAsFailedAsync(rig);

        // A busy database is no reason to give up: that one goes with the next event. The other one with a Refresh.
        reads.Fails = null;
        if (isKept)
            rig.Hydrator.RefsMayHaveMoved(int.MaxValue);
        else
            await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        Assert.Equal(BranchHistoryState.Ready, (await rig.RowAsync(rig.Workspace)).State);
        Assert.Equal(2, reads.Failures);
    }

    // ---------------------------------------------------------------- what is remembered

    [Fact]
    public async Task What_a_read_saw_is_forgotten_with_its_row_when_Activity_is_opened_somewhere()
    {
        await using var rig = await OpenedAsync();
        var feature = await rig.AddFeatureAsync("feat");
        rig.Checkout("feat").Commits = [Commit("a", "base")];
        await rig.OpenAsync(feature);
        Assert.Equal(2, rig.Hydrator.RememberedReads);

        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == feature.Value).ExecuteDeleteAsync();
        await rig.OpenAsync(rig.Workspace);

        Assert.Equal(1, rig.Hydrator.RememberedReads);
    }

    [Theory]
    [InlineData(Failure.Busy)]
    [InlineData(Failure.Other)]
    public async Task When_the_deleted_rows_cannot_be_found_out_the_histories_are_read_all_the_same_and_it_is_done_later(Failure failure)
    {
        var reads = new FailingReads { Error = Create(failure) };
        await using var rig = await OpenedAsync(reads);
        var feature = await rig.AddFeatureAsync("feat");
        await rig.OpenAsync(feature);
        await using (var db = await rig.OpenDbAsync())
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == feature.Value).ExecuteDeleteAsync();
        // The only query for all rows.
        reads.Fails = sql => sql.Contains("WorkspaceGitContextBranchHistories") && !sql.Contains("WHERE");

        await rig.Cache.EnsureWatchedAsync(rig.Workspace);
        await Wait.UntilAsync(() => rig.WorkspaceCheckout.Requests.Count == 1 && Problems(rig).Length == 1);
        Assert.Equal(1, reads.Failures);
        Assert.Equal(2, rig.Hydrator.RememberedReads);

        reads.Fails = null;
        rig.Hydrator.RefsMayHaveMoved(int.MaxValue);
        await rig.SettleAsync();
        Assert.Equal(failure == Failure.Busy ? 1 : 2, rig.Hydrator.RememberedReads);

        await rig.OpenAsync(rig.Workspace);
        Assert.Equal(1, rig.Hydrator.RememberedReads);
    }

    // ---------------------------------------------------------------- a failed read

    [Fact]
    public async Task Refresh_reads_a_failed_history_again_although_nothing_moved()
    {
        await using var rig = await OpenedAsync();
        rig.WorkspaceCheckout.Override = (_, _) => Task.FromResult<object>(new { success = false, errorMessage = "The log could not be read." });
        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();
        Assert.Equal(BranchHistoryState.Failed, (await rig.RowAsync(rig.Workspace)).State);
        rig.WorkspaceCheckout.Override = null;

        await rig.Cache.RequestRefreshAsync(rig.Workspace);
        await rig.SettleAsync();

        var row = await rig.RowAsync(rig.Workspace);
        Assert.Equal((BranchHistoryState.Ready, null), (row.State, row.LastError));
        Assert.Equal(["a"], await rig.SubjectsAsync(rig.Workspace));
    }
}
