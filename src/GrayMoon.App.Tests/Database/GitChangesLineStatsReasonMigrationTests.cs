using GrayMoon.App.Models;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Database;

/// <summary>Strict step 46: why lines could not be counted, and the end of the counts from before, which could be too low.</summary>
public sealed class GitChangesLineStatsReasonMigrationTests
{
    private const string WithoutColumns =
        "ALTER TABLE WorkspaceGitContextRepositoryStatuses DROP COLUMN LineStatsReason; ALTER TABLE WorkspaceGitContextRepositoryStatuses DROP COLUMN StagedLineStatsReason;";

    private static async Task<int> AddStatusAsync(GitChangesTestDbContext ctx, string feature, int changed, int staged)
    {
        var context = (await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(ctx.DbContext, ctx.WorkspaceId, feature)).Value;
        ctx.DbContext.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
        {
            WorkspaceFeatureContextId = context, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, BranchName = feature, SnapshotVersion = 700, ContentVersion = 600,
            ChangedCount = changed, StagedCount = staged, Insertions = changed * 10, Deletions = changed, StagedInsertions = staged * 10, StagedDeletions = staged,
        });
        return context;
    }

    [Fact]
    public async Task An_existing_database_keeps_its_files_and_loses_the_counts_of_changed_repositories()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        var context = await AddStatusAsync(ctx, "changed", 1, 0);
        await AddStatusAsync(ctx, "staged", 0, 1);
        await AddStatusAsync(ctx, "clean", 0, 0);
        db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
        {
            WorkspaceFeatureContextId = context, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, Path = "a.txt", WorktreeChange = GitChangeKind.Modified,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync(WithoutColumns + "PRAGMA user_version = 45;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));

        var rows = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().OrderBy(s => s.BranchName).ToListAsync();
        Assert.Equal(
            [("changed", 1, 0, null, null, null, null), ("clean", 0, 0, 0, 0, 0, 0), ("staged", 0, 1, null, null, null, null)],
            rows.Select(s => (s.BranchName!, s.ChangedCount, s.StagedCount, s.Insertions, s.Deletions, s.StagedInsertions, s.StagedDeletions)));
        Assert.All(rows, s => Assert.Equal((700, 600L, null, null), (s.SnapshotVersion, s.ContentVersion, s.LineStatsReason, s.StagedLineStatsReason)));
        Assert.Equal("a.txt", (await db.WorkspaceGitContextChangeEntries.AsNoTracking().SingleAsync()).Path);
        Assert.Equal([(long)Migrations.StrictSteps.Max(s => s.Version)], await db.Database.SqlQueryRaw<long>("SELECT user_version AS Value FROM pragma_user_version").ToListAsync());
    }

    /// <summary>As after a start that added the columns and did not get to the step. Later starts find the counts of today, and they stay.</summary>
    [Fact]
    public async Task The_step_removes_the_counts_once_also_when_the_columns_are_there()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        await AddStatusAsync(ctx, "changed", 1, 0);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        async Task<int?> InsertionsAfterRunAsync()
        {
            await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));
            return (await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync()).Insertions;
        }

        await db.Database.ExecuteSqlRawAsync("PRAGMA user_version = 45;");
        Assert.Null(await InsertionsAfterRunAsync());
        await db.WorkspaceGitContextRepositoryStatuses.ExecuteUpdateAsync(s => s.SetProperty(x => x.Insertions, 7));
        await db.Database.ExecuteSqlRawAsync("PRAGMA user_version = 46;");
        Assert.Equal(7, await InsertionsAfterRunAsync());
        // That run ended at the newest version, and the next start begins there.
        Assert.Equal(7, await InsertionsAfterRunAsync());
    }

    /// <summary>Strict step 47: the id of the staged content, which the next scan brings.</summary>
    [Fact]
    public async Task The_files_of_an_existing_database_get_the_column_of_the_index_id()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        var context = await AddStatusAsync(ctx, "changed", 1, 0);
        db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
        {
            WorkspaceFeatureContextId = context, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, Path = "a.txt", WorktreeChange = GitChangeKind.Modified,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE WorkspaceGitContextChangeEntries DROP COLUMN IndexId; PRAGMA user_version = 46;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));

        var file = await db.WorkspaceGitContextChangeEntries.AsNoTracking().SingleAsync();
        Assert.Equal(("a.txt", null), (file.Path, file.IndexId));
    }

    /// <summary>The columns are added before each later step too, which may not remove the counts of today again.</summary>
    [Fact]
    public async Task Adding_the_columns_again_removes_nothing()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        await AddStatusAsync(ctx, "changed", 1, 0);
        await ctx.DbContext.SaveChangesAsync();
        ctx.DbContext.ChangeTracker.Clear();

        await Migrations.AddGitChangesLineStatsReasonColumnsAsync(ctx.DbContext);

        Assert.Equal(10, (await ctx.DbContext.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync()).Insertions);
    }

    /// <summary>Step 16 copies the older table through EF, which writes each column that the model has today. Its counts are as old as the others.</summary>
    [Fact]
    public async Task A_database_from_before_the_contexts_keeps_its_status_rows_without_the_counts()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        db.WorkspaceGitRepositoryStatuses.Add(new WorkspaceGitRepositoryStatus
        {
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, BranchName = "main", SnapshotVersion = 700, ChangedCount = 1, Insertions = 5, Deletions = 1,
        });
        db.WorkspaceGitChangeEntries.Add(new WorkspaceGitChangeEntry { WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, Path = "a.txt", WorktreeChange = GitChangeKind.Modified });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync(WithoutColumns + "ALTER TABLE WorkspaceGitContextChangeEntries DROP COLUMN IndexId; PRAGMA user_version = 15;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));

        var copied = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync();
        Assert.Equal(("main", 700L, 1, null), (copied.BranchName, copied.SnapshotVersion, copied.ChangedCount, copied.Insertions));
        Assert.Equal("a.txt", (await db.WorkspaceGitContextChangeEntries.AsNoTracking().SingleAsync()).Path);
    }
}
