using GrayMoon.App.Models;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Database;

/// <summary>Strict step 45: the version of the last failed read of a repository.</summary>
public sealed class GitChangesErrorVersionMigrationTests
{
    [Fact]
    public async Task An_existing_database_gets_the_column_and_keeps_its_rows()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        var context = (await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, "one")).Value;
        db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
        {
            WorkspaceFeatureContextId = context, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, BranchName = "main", SnapshotVersion = 700, ContentVersion = 600, PathCount = 1, ChangedCount = 1,
        });
        db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
        {
            WorkspaceFeatureContextId = context, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, Path = "a.txt", WorktreeChange = GitChangeKind.Modified,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE WorkspaceGitContextRepositoryStatuses DROP COLUMN LastErrorVersion; PRAGMA user_version = 44;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));
        // A second run of the step finds the column.
        await Migrations.MigrateGitChangesErrorVersionAsync(db);

        Assert.Equivalent(before, await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync(), strict: true);
        Assert.Null(before.LastErrorVersion);
        Assert.Equal("a.txt", (await db.WorkspaceGitContextChangeEntries.AsNoTracking().SingleAsync()).Path);
        Assert.Equal([(long)Migrations.StrictSteps.Max(s => s.Version)], await db.Database.SqlQueryRaw<long>("SELECT user_version AS Value FROM pragma_user_version").ToListAsync());
    }

    /// <summary>Step 16 copies the older table through EF, which writes each column that the model has today.</summary>
    [Fact]
    public async Task A_database_from_before_the_contexts_keeps_its_status_rows()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        db.WorkspaceGitRepositoryStatuses.Add(new WorkspaceGitRepositoryStatus { WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, BranchName = "main", SnapshotVersion = 700, ChangedCount = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE WorkspaceGitContextRepositoryStatuses DROP COLUMN LastErrorVersion; PRAGMA user_version = 15;");

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));

        var copied = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync();
        Assert.Equal(("main", 700L, 1, null), (copied.BranchName, copied.SnapshotVersion, copied.ChangedCount, copied.LastErrorVersion));
    }
}
