using System.Globalization;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests;

public sealed class BranchActivityHistoryStoreTests
{
    [Fact]
    public async Task Cache_is_context_scoped_and_does_not_replace_a_newer_range_with_a_late_read()
    {
        await using var fixture = await GitChangesTestDbContext.CreateAsync();
        var db = fixture.DbContext;
        var context = await db.WorkspaceFeatureContexts.AsNoTracking().FirstOrDefaultAsync(c => c.WorkspaceId == fixture.WorkspaceId);
        if (context is null)
        {
            context = new WorkspaceFeatureContext { WorkspaceId = fixture.WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
        }
        var contextId = new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
        var link = fixture.WorkspaceRepositoryId;
        var tip = new string('a', 40);
        db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
        {
            WorkspaceFeatureContextId = contextId.Value, WorkspaceRepositoryId = link, HeadCommit = tip,
            WorkerScannedAt = DateTimeOffset.UtcNow, PersistedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var store = new BranchActivityHistoryStore(new GitChangesTestDbContext.TestDbContextFactory(fixture.Options));
        var id = link.ToString(CultureInfo.InvariantCulture);
        var history = new BranchActivityRepositoryHistory(id, "graymoon-api", tip, tip, "complete", [], []) { ParentTip = tip };
        await store.SaveAsync(fixture.WorkspaceId, contextId, [history], 20, CancellationToken.None);
        await store.SaveAsync(fixture.WorkspaceId, contextId, [history with { ParentTip = new string('b', 40) }], 10, CancellationToken.None);
        var rows = await store.ReadAsync(fixture.WorkspaceId, contextId, CancellationToken.None);
        Assert.Equal(tip, Assert.Single(rows).Value.ParentTip);
        Assert.Empty(await store.ReadAsync(fixture.WorkspaceId + 1, contextId, CancellationToken.None));
        await store.SaveAsync(fixture.WorkspaceId, contextId, [history with { Coverage = "partial" }], 30, CancellationToken.None);
        Assert.Equal("complete", (await store.ReadAsync(fixture.WorkspaceId, contextId, CancellationToken.None))[id].Coverage);
    }
}
