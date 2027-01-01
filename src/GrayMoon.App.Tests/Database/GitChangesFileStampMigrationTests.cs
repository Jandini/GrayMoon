using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Database;

/// <summary>Strict step 39: the stamp of a changed file, and since which scan a repository has its list.</summary>
public sealed class GitChangesFileStampMigrationTests
{
    [Fact]
    public async Task An_existing_database_gets_the_columns_and_its_lists_count_as_new_at_their_last_scan()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        var (scanned, never) = await SeedAsync(ctx);
        await db.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE WorkspaceGitContextChangeEntries DROP COLUMN FileWriteTicks;
            ALTER TABLE WorkspaceGitContextChangeEntries DROP COLUMN FileLength;
            ALTER TABLE WorkspaceGitContextRepositoryStatuses DROP COLUMN ContentVersion;
            PRAGMA user_version = 38;
            """);
        db.ChangeTracker.Clear();

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));

        Assert.Equal((700L, 700L), await VersionsAsync(db, scanned));
        Assert.Equal((0L, (long?)null), await VersionsAsync(db, never));
        var entry = Assert.Single(await db.WorkspaceGitContextChangeEntries.AsNoTracking().ToListAsync());
        Assert.Equal(("a.txt", GitChangeKind.Modified, null, null), (entry.Path, entry.WorktreeChange, entry.FileWriteTicks, entry.FileLength));
        Assert.Equal([(long)Migrations.StrictSteps.Max(s => s.Version)], await db.Database.SqlQueryRaw<long>("SELECT user_version AS Value FROM pragma_user_version").ToListAsync());
    }

    /// <summary>It runs in front of older steps too. A version that a scan wrote since must stay.</summary>
    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var (scanned, _) = await SeedAsync(ctx);
        await ctx.DbContext.WorkspaceGitContextRepositoryStatuses.Where(s => s.WorkspaceFeatureContextId == scanned)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ContentVersion, 600L));

        await Migrations.MigrateGitChangesFileStampsAsync(ctx.DbContext);

        Assert.Equal((700L, 600L), await VersionsAsync(ctx.DbContext, scanned));
    }

    private static async Task<(int Scanned, int Never)> SeedAsync(GitChangesTestDbContext ctx)
    {
        var scanned = (await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(ctx.DbContext, ctx.WorkspaceId, "one")).Value;
        var never = (await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(ctx.DbContext, ctx.WorkspaceId, "two")).Value;
        foreach (var (context, version) in new[] { (scanned, 700), (never, 0) })
            ctx.DbContext.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = context, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, SnapshotVersion = version,
            });
        ctx.DbContext.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
        {
            WorkspaceFeatureContextId = scanned, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, Path = "a.txt", WorktreeChange = GitChangeKind.Modified,
        });
        await ctx.DbContext.SaveChangesAsync();
        return (scanned, never);
    }

    private static async Task<(long, long?)> VersionsAsync(AppDbContext db, int contextId)
    {
        var row = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync(s => s.WorkspaceFeatureContextId == contextId);
        return (row.SnapshotVersion, row.ContentVersion);
    }
}
