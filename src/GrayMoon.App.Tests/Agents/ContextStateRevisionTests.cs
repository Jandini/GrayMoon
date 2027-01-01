using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Agents;

/// <summary>
/// <c>WorkspaceFeatureContexts.StateRevision</c> moves when a context's repository state or Git Changes projection is
/// written, and only then, so an MCP reader can tell "unchanged since revision N" from "changed".
/// </summary>
public sealed class ContextStateRevisionTests
{
    [Fact]
    public async Task A_state_write_that_changes_a_row_bumps_the_revision_and_an_identical_write_does_not()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var contextId = await ctx.GetSpecialContextIdAsync();
        var before = await RevisionAsync(ctx, contextId);

        await ApplyBranchAsync(ctx, contextId, "main");
        var afterFirst = await RevisionAsync(ctx, contextId);
        await ApplyBranchAsync(ctx, contextId, "main");
        var afterSame = await RevisionAsync(ctx, contextId);
        await ApplyBranchAsync(ctx, contextId, "topic");
        var afterChange = await RevisionAsync(ctx, contextId);

        Assert.True(afterFirst > before);
        Assert.Equal(afterFirst, afterSame);
        Assert.True(afterChange > afterSame);
    }

    [Fact]
    public async Task Head_commit_writes_bump_only_the_written_context()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var contextId = await ctx.GetSpecialContextIdAsync();
        await ApplyBranchAsync(ctx, contextId, "main");
        var before = await RevisionAsync(ctx, contextId);

        await using (var scope = ctx.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>();
            Assert.Equal(1, await writer.WriteHeadCommitsAsync(contextId, new Dictionary<int, string> { [ctx.RepositoryId] = "0123456789abcdef" }));
            Assert.Equal(0, await writer.WriteHeadCommitsAsync(contextId, new Dictionary<int, string> { [ctx.RepositoryId] = "0123456789abcdef" }));
        }

        Assert.Equal(before + 1, await RevisionAsync(ctx, contextId));
    }

    [Fact]
    public async Task Concurrent_bumps_are_never_lost()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var contextId = await ctx.GetSpecialContextIdAsync();
        var factory = ctx.Resolve<IDbContextFactory<AppDbContext>>();
        var before = await RevisionAsync(ctx, contextId);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var db = await factory.CreateDbContextAsync();
            await ContextStateRevision.BumpAsync(db, contextId.Value, CancellationToken.None);
        }));

        Assert.Equal(before + 8, await RevisionAsync(ctx, contextId));
    }

    [Fact]
    public async Task A_persisted_git_changes_snapshot_bumps_the_revision_and_a_rejected_older_one_does_not()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, new FakeHubContext<WorkspaceSyncHub>());
        var revision = () => ctx.DbContext.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceId == ctx.WorkspaceId).Select(c => c.StateRevision).SingleAsync();
        var before = await revision();

        await handler.HandleAsync(Notification(ctx, 2), CancellationToken.None);
        var afterNew = await revision();
        await handler.HandleAsync(Notification(ctx, 1), CancellationToken.None);

        Assert.Equal(before + 1, afterNew);
        Assert.Equal(afterNew, await revision());
    }

    private static GitChangesSnapshotNotification Notification(GitChangesTestDbContext ctx, long version) => new()
    {
        WorkspaceId = ctx.WorkspaceId,
        RepositoryId = ctx.RepositoryId,
        Snapshot = new GitChangeSnapshot
        {
            Version = version,
            BranchName = "main",
            HeadCommit = "abc123",
            Changes = [new GitChangeEntry { Path = "file.txt", WorktreeChange = GitChangeKind.Modified }],
            ScannedAt = DateTimeOffset.UtcNow,
        },
    };

    private static async Task ApplyBranchAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId, string branch)
    {
        await using var scope = ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>().ApplyAsync(
            contextId, ctx.WorkspaceId, ctx.RepositoryId,
            new RepositoryStateSnapshot { BranchName = branch, IdentityProbed = true },
            new RepositoryStateWriteOptions { ReconcilePullRequest = false });
    }

    private static async Task<long> RevisionAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == contextId.Value).Select(c => c.StateRevision).SingleAsync();
    }
}
