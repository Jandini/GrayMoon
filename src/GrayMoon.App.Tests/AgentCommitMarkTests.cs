using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static GrayMoon.App.Tests.Policy.Characterization.PolicyHarness;

namespace GrayMoon.App.Tests;

/// <summary>
/// The stored mark of the agent commits at the top of a branch: when it covers what there is to push, how the next agent
/// commit changes it, and that only its one writer touches it.
/// </summary>
public sealed class AgentCommitMarkTests
{
    private static readonly string Base = new('0', 40);
    private static readonly string First = new('1', 40);
    private static readonly string Second = new('2', 40);
    private static readonly string Other = new('9', 40);

    private static WorkspaceRepositoryLinkListItemDto Row(string? head, int? outgoing, string? marked = null, int? count = null) =>
        Dto(1, "a") with { VersionHeadCommit = head, OutgoingCommits = outgoing, AgentHeadCommit = marked, AgentOutgoingCommits = count };

    // ---- the rule

    [Fact]
    public void A_mark_covers_only_the_stored_last_commit_with_no_more_commits_than_it_counted()
    {
        Assert.True(AgentCommitMark.Covers(Row(First, 1, First, 1)));
        Assert.True(AgentCommitMark.Covers(Row(First, 1, First, 3)));
        Assert.False(AgentCommitMark.Covers(Row(First, 2, First, 1)));
        Assert.False(AgentCommitMark.Covers(Row(Other, 1, First, 1)));
        Assert.False(AgentCommitMark.Covers(Row(First, null, First, 1)));
        Assert.False(AgentCommitMark.Covers(Row(First, 1, First, null)));
        Assert.False(AgentCommitMark.Covers(Row(First, 1)));
        Assert.False(AgentCommitMark.Covers(Row(null, 1)));
    }

    [Fact]
    public void An_agent_commit_starts_continues_or_ends_the_mark()
    {
        // Line 1: no single parent.
        Assert.Null(AgentCommitMark.After(Row(null, 0), First, null));
        // Line 2: on a stored last commit with nothing to push, also when an old mark has the same commit.
        Assert.Equal(new AgentCommitMark(First, 1), AgentCommitMark.After(Row(Base, 0), First, Base));
        Assert.Equal(new AgentCommitMark(Second, 1), AgentCommitMark.After(Row(First, 0, First, 4), Second, First));
        // Line 3: on the marked commit, whatever the stored last commit is.
        Assert.Equal(new AgentCommitMark(Second, 2), AgentCommitMark.After(Row(First, 1, First, 1), Second, First));
        Assert.Equal(new AgentCommitMark(Second, 2), AgentCommitMark.After(Row(Base, 0, First, 1), Second, First));
        // Line 4: anything else.
        Assert.Null(AgentCommitMark.After(Row(Base, 1), First, Base));
        Assert.Null(AgentCommitMark.After(Row(Base, null), First, Base));
        Assert.Null(AgentCommitMark.After(Row(Base, 0), First, Other));
        Assert.Null(AgentCommitMark.After(Row(First, 1, First, 1), Second, Other));
        Assert.Null(AgentCommitMark.After(null, First, Base));
    }

    // ---- the writer

    [Fact]
    public async Task The_writer_changes_the_rows_of_one_context_bumps_its_revision_and_null_removes_the_mark()
    {
        await using var s = await Scenario.CreateAsync();
        var before = await s.RevisionAsync(s.Feature);

        Assert.Equal(1, await s.MarkAsync(s.Feature, new AgentCommitMark(First, 1)));
        Assert.Equal(0, await s.MarkAsync(s.Feature, new AgentCommitMark(First, 1)));

        Assert.Equal((First, 1), await s.ReadMarkAsync(s.Feature));
        Assert.Equal((null, null), await s.ReadMarkAsync(s.Workspace));
        Assert.Equal(before + 1, await s.RevisionAsync(s.Feature));

        Assert.Equal(1, await s.MarkAsync(s.Feature, null));
        Assert.Equal((null, null), await s.ReadMarkAsync(s.Feature));
    }

    [Fact]
    public async Task The_writer_creates_no_row()
    {
        await using var s = await Scenario.CreateAsync();
        await s.WithDbAsync(db => db.WorkspaceRepositoryContextStates.Where(r => r.WorkspaceFeatureContextId == s.Feature.Value).ExecuteDeleteAsync());

        Assert.Equal(0, await s.MarkAsync(s.Feature, new AgentCommitMark(First, 1)));

        await s.WithDbAsync(async db => Assert.False(await db.WorkspaceRepositoryContextStates.AnyAsync(r => r.WorkspaceFeatureContextId == s.Feature.Value)));
    }

    [Fact]
    public async Task A_late_hook_stores_the_commit_and_the_counts_and_keeps_the_mark()
    {
        await using var s = await Scenario.CreateAsync();
        await s.SetAsync(s.Feature, head: Base, outgoing: 0);
        await s.MarkAsync(s.Feature, new AgentCommitMark(First, 1));

        await using (var scope = s.Ctx.CreateScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>().ApplyAsync(
                s.Feature, s.Ctx.WorkspaceId, s.Ctx.RepositoryId,
                new RepositoryStateSnapshot { BranchName = "work", HeadCommit = First, IdentityProbed = true, OutgoingCommits = 1, IncomingCommits = 0, CommitCountsProbed = true },
                new RepositoryStateWriteOptions { ReconcilePullRequest = false }));
        }

        Assert.Equal((First, 1), await s.ReadMarkAsync(s.Feature));
        Assert.Null(await s.CardAsync(s.Feature, NotificationRefreshTrigger.StateChange));
    }

    // ---- the card of a context, from the database

    [Theory]
    [InlineData(NotificationRefreshTrigger.Initial)]
    [InlineData(NotificationRefreshTrigger.Navigation)]
    [InlineData(NotificationRefreshTrigger.StateChange)]
    public async Task The_same_stored_state_gives_no_card_whatever_asks_for_it_also_in_a_new_tab(NotificationRefreshTrigger trigger)
    {
        await using var s = await Scenario.CreateAsync();
        await s.SetAsync(s.Feature, head: First, outgoing: 1);
        Assert.NotNull(await s.CardAsync(s.Feature, NotificationRefreshTrigger.StateChange));
        await s.MarkAsync(s.Feature, new AgentCommitMark(First, 1));

        Assert.Null(await s.CardAsync(s.Feature, trigger));
        Assert.Null(await s.CardAsync(s.Feature, trigger));
    }

    [Fact]
    public async Task A_Feature_is_judged_by_its_own_row_and_another_context_without_a_mark_shows_its_card()
    {
        await using var s = await Scenario.CreateAsync();
        // The shared link says something else than the row of the Feature.
        await s.Ctx.MutateLinkAsync(l => l.OutgoingCommits = 5);
        await s.SetAsync(s.Workspace, head: First, outgoing: 5);
        await s.SetAsync(s.Feature, head: First, outgoing: 1);
        await s.MarkAsync(s.Feature, new AgentCommitMark(First, 1));

        Assert.Null(await s.CardAsync(s.Feature, NotificationRefreshTrigger.StateChange));
        var card = await s.CardAsync(s.Workspace, NotificationRefreshTrigger.StateChange);

        Assert.NotNull(card);
        Assert.Equal(5, Assert.Single(card.Repos).OutgoingCommits);
    }

    [Fact]
    public async Task In_the_main_checkouts_the_count_is_from_the_link_and_the_commit_and_the_mark_from_the_row()
    {
        await using var s = await Scenario.CreateAsync();
        await s.SetAsync(s.Workspace, head: First, outgoing: 7);
        await s.Ctx.MutateLinkAsync(l => l.OutgoingCommits = 1);
        await s.MarkAsync(s.Workspace, new AgentCommitMark(First, 1));

        Assert.Null(await s.CardAsync(s.Workspace, NotificationRefreshTrigger.StateChange));

        await s.Ctx.MutateLinkAsync(l => l.OutgoingCommits = 2);
        Assert.NotNull(await s.CardAsync(s.Workspace, NotificationRefreshTrigger.StateChange));
    }

    // ---- migration

    [Fact]
    public async Task A_version_42_database_gets_the_columns_and_keeps_its_rows_and_the_step_can_run_again()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var db = await SeedDatabaseAsync(connection);
        await ExecuteAsync(connection, """
            ALTER TABLE WorkspaceRepositoryContextStates DROP COLUMN AgentHeadCommit;
            ALTER TABLE WorkspaceRepositoryContextStates DROP COLUMN AgentOutgoingCommits;
            PRAGMA user_version = 42;
            """);

        var step = Migrations.StrictSteps.Single(x => x.Version == 43);
        Assert.Equal("Agent commit mark", step.Name);
        await Migrations.RunStrictStepAsync(db, step.Version, step.Name, step.Action, null, NullLogger.Instance);
        await step.Action(db);

        Assert.Equal(43L, await ScalarAsync(connection, "PRAGMA user_version;"));
        var row = await db.WorkspaceRepositoryContextStates.AsNoTracking().SingleAsync();
        Assert.Equal(("work", First, (int?)3), (row.BranchName, row.HeadCommit, row.OutgoingCommits));
        Assert.Equal((null, null), (row.AgentHeadCommit, row.AgentOutgoingCommits));
    }

    /// <summary>Strict step 16 inserts context state rows through EF, whose model has the columns of step 43 already.</summary>
    [Fact]
    public async Task An_older_database_gets_the_columns_before_an_older_step_writes_rows_through_the_model()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await using var db = await SeedDatabaseAsync(connection);
        await ExecuteAsync(connection, """
            DELETE FROM WorkspaceRepositoryContextStates;
            ALTER TABLE WorkspaceRepositoryContextStates DROP COLUMN AgentHeadCommit;
            ALTER TABLE WorkspaceRepositoryContextStates DROP COLUMN AgentOutgoingCommits;
            PRAGMA user_version = 15;
            """);

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));

        Assert.Equal((long)Migrations.StrictSteps.Max(x => x.Version), await ScalarAsync(connection, "PRAGMA user_version;"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM WorkspaceRepositoryContextStates"));
    }

    private static async Task<AppDbContext> SeedDatabaseAsync(SqliteConnection connection)
    {
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.CreateSchemaAsync();
        var connector = new Connector { ConnectorName = "gh", ConnectorType = ConnectorType.GitHub, ApiBaseUrl = "https://api.github.com", IsActive = true };
        var workspace = new Workspace { Name = "ws" };
        db.Connectors.Add(connector);
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync();
        var repository = new Repository { ConnectorId = connector.ConnectorId, RepositoryName = "r", OrgName = "acme", CloneUrl = "https://example/r.git" };
        db.Repositories.Add(repository);
        await db.SaveChangesAsync();
        var link = new WorkspaceRepositoryLink { WorkspaceId = workspace.WorkspaceId, RepositoryId = repository.RepositoryId };
        var context = new WorkspaceFeatureContext { WorkspaceId = workspace.WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow };
        db.WorkspaceRepositories.Add(link);
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "work", HeadCommit = First, OutgoingCommits = 3,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return db;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    /// <summary>One repository in the main checkouts and in a Feature, with a state row in each.</summary>
    private sealed class Scenario : IAsyncDisposable
    {
        public required SyncStateTestContext Ctx { get; init; }
        public required WorkspaceFeatureContextId Workspace { get; init; }
        public required WorkspaceFeatureContextId Feature { get; init; }

        public static async Task<Scenario> CreateAsync()
        {
            var ctx = await SyncStateTestContext.CreateAsync();
            var workspace = await ctx.GetSpecialContextIdAsync();
            await ctx.MutateLinkAsync(l => (l.OutgoingCommits, l.IncomingCommits, l.UnmatchedDeps, l.OutOfDateFileRepos) = (0, 0, 0, 0));
            await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var context = new WorkspaceFeatureContext
            {
                WorkspaceId = ctx.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, CreatedAt = DateTime.UtcNow,
                WorkspaceFeature = new WorkspaceFeature
                {
                    WorkspaceId = ctx.WorkspaceId, Name = "feat", LifecycleState = WorkspaceFeatureLifecycleState.Ready,
                    BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                },
            };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, WorktreePath = @"C:\features\feat\r",
                BaseCommitSha = "", ParentBranchName = "main", State = WorkspaceFeatureRepositoryState.Ready,
            });
            await db.WorkspaceRepositoryContextStates.ExecuteDeleteAsync();
            foreach (var id in new[] { workspace.Value, context.WorkspaceFeatureContextId })
            {
                db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = id, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, BranchName = "work", HeadCommit = Base,
                    OutgoingCommits = 0, IncomingCommits = 0, BranchHasUpstream = true, SyncStatus = RepoSyncStatus.InSync,
                });
            }

            await db.SaveChangesAsync();
            return new Scenario { Ctx = ctx, Workspace = workspace, Feature = new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId) };
        }

        public async Task WithDbAsync(Func<AppDbContext, Task> work)
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            await work(db);
        }

        public Task SetAsync(WorkspaceFeatureContextId context, string head, int outgoing) => WithDbAsync(db => db.WorkspaceRepositoryContextStates
            .Where(r => r.WorkspaceFeatureContextId == context.Value)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.HeadCommit, head).SetProperty(r => r.OutgoingCommits, outgoing)));

        public async Task<int> MarkAsync(WorkspaceFeatureContextId context, AgentCommitMark? mark)
        {
            await using var scope = Ctx.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>()
                .WriteAgentCommitMarksAsync(context, new Dictionary<int, AgentCommitMark?> { [Ctx.RepositoryId] = mark });
        }

        public async Task<(string? Head, int? Count)> ReadMarkAsync(WorkspaceFeatureContextId context)
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            var row = await db.WorkspaceRepositoryContextStates.AsNoTracking().SingleAsync(r => r.WorkspaceFeatureContextId == context.Value);
            return (row.AgentHeadCommit, row.AgentOutgoingCommits);
        }

        public async Task<long> RevisionAsync(WorkspaceFeatureContextId context)
        {
            await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            return await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == context.Value).Select(c => c.StateRevision).SingleAsync();
        }

        /// <summary>The card a new tab gets for the context, or null.</summary>
        public async Task<WorkspaceNotification?> CardAsync(WorkspaceFeatureContextId context, NotificationRefreshTrigger trigger)
        {
            await using var scope = Ctx.CreateScope();
            var services = scope.ServiceProvider;
            await services.GetRequiredService<IWorkspaceSelectedFeatureContextService>().SetSelectedAsync(Ctx.WorkspaceId, context);
            var cards = ActivatorUtilities.CreateInstance<WorkspacePendingActionsService>(services);
            await cards.RefreshAsync(
                Ctx.WorkspaceId, services.GetRequiredService<GrayMoon.App.Repositories.WorkspaceRepository>(),
                services.GetRequiredService<GrayMoon.App.Repositories.WorkspaceProjectRepository>(), trigger);
            return cards.Notifications.SingleOrDefault();
        }

        public ValueTask DisposeAsync() => Ctx.DisposeAsync();
    }
}
