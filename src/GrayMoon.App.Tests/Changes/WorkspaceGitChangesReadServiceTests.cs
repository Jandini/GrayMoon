using GrayMoon.App.Hubs;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Changes;

public class WorkspaceGitChangesReadServiceTests
{
    [Fact]
    public async Task Workspace_with_no_persisted_status_returns_an_empty_repository_list()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        var readService = new WorkspaceGitChangesReadService(factory);

        var view = await readService.GetWorkspaceAsync(ctx.WorkspaceId, CancellationToken.None);

        Assert.Equal(ctx.WorkspaceId, view.WorkspaceId);
        Assert.Empty(view.Repositories);
    }

    [Fact]
    public async Task Reading_does_not_require_any_worker_command()
    {
        // The read service's public surface is a pure SQLite query - there is no IWorkerBridge dependency
        // at all, so opening/reloading the page can never issue a worker status command by construction.
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        IWorkspaceGitChangesReadService readService = new WorkspaceGitChangesReadService(factory);

        await readService.GetWorkspaceAsync(ctx.WorkspaceId, CancellationToken.None);

        // No exception, no worker bridge required to construct the service - nothing further to assert.
    }

    /// <summary>The page counts the rows ("0 of 2 repositories"). A repository that was never read is not one without changes.</summary>
    [Fact]
    public async Task A_first_read_that_failed_gives_the_page_no_repository()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await GitChangesPushHandlerTestFactory.Create(ctx, new FakeHubContext<WorkspaceSyncHub>()).HandleFailureAsync(
            new GitChangesScanFailedNotification { WorkspaceId = ctx.WorkspaceId, RepositoryId = ctx.RepositoryId, Version = 1, ErrorCode = "NoAnswer" }, CancellationToken.None);
        var contextId = new WorkspaceFeatureContextId((await ctx.DbContext.WorkspaceGitContextRepositoryStatuses.SingleAsync()).WorkspaceFeatureContextId);
        var readService = new WorkspaceGitChangesReadService(factory);

        Assert.Empty((await readService.GetContextAsync(ctx.WorkspaceId, contextId, CancellationToken.None)).Repositories);
        Assert.Empty((await readService.GetContextSummariesAsync(ctx.WorkspaceId, contextId, CancellationToken.None)).Repositories);
        Assert.Null(await readService.GetRepositoryAsync(ctx.WorkspaceId, contextId, ctx.RepositoryId, CancellationToken.None));
        Assert.Null(await readService.GetRepositorySummaryAsync(ctx.WorkspaceId, contextId, ctx.RepositoryId, CancellationToken.None));
    }

    [Fact]
    public async Task Returns_persisted_status_and_change_entries_for_the_repository()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await PersistSnapshotAsync(ctx, factory, 1,
            new GitChangeEntry { Path = "file.txt", IndexChange = GitChangeKind.None, WorktreeChange = GitChangeKind.Modified });

        var readService = new WorkspaceGitChangesReadService(factory);
        var view = await readService.GetWorkspaceAsync(ctx.WorkspaceId, CancellationToken.None);

        var repo = Assert.Single(view.Repositories);
        Assert.Equal(ctx.WorkspaceRepositoryId, repo.WorkspaceRepositoryId);
        Assert.Equal("graymoon-api", repo.RepositoryName);
        Assert.Equal("main", repo.BranchName);
        Assert.Equal(1, repo.ChangedCount);
        Assert.Null(repo.Insertions);
        Assert.Null(repo.Deletions);

        var change = Assert.Single(repo.Changes);
        Assert.Equal("file.txt", change.Path);
        Assert.Equal(GitChangeKind.Modified, change.WorktreeChange);
    }

    [Fact]
    public async Task Does_not_return_repositories_from_a_different_workspace()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await PersistSnapshotAsync(ctx, factory, 1,
            new GitChangeEntry { Path = "file.txt", WorktreeChange = GitChangeKind.Modified });

        var readService = new WorkspaceGitChangesReadService(factory);
        var view = await readService.GetWorkspaceAsync(ctx.WorkspaceId + 1, CancellationToken.None);

        Assert.Empty(view.Repositories);
    }

    [Fact]
    public async Task Returns_persisted_line_stats()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await PersistSnapshotAsync(ctx, factory, 1,
            [new GitChangeEntry { Path = "file.txt", WorktreeChange = GitChangeKind.Modified }],
            insertions: 8,
            deletions: 3,
            stagedInsertions: 5,
            stagedDeletions: 1);

        var readService = new WorkspaceGitChangesReadService(factory);
        var view = await readService.GetWorkspaceAsync(ctx.WorkspaceId, CancellationToken.None);

        var repo = Assert.Single(view.Repositories);
        Assert.Equal(8, repo.Insertions);
        Assert.Equal(3, repo.Deletions);
        Assert.Equal(5, repo.StagedInsertions);
        Assert.Equal(1, repo.StagedDeletions);
    }

    /// <summary>Without numbers the page has to say why, in the normal list and in the one of a large workspace.</summary>
    [Fact]
    public async Task Every_view_has_the_reasons_for_line_counts_that_are_not_there()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await PersistSnapshotAsync(ctx, factory, 1, [new GitChangeEntry { Path = "file.txt", WorktreeChange = GitChangeKind.Modified }]);
        await ctx.DbContext.WorkspaceGitContextRepositoryStatuses.ExecuteUpdateAsync(s => s
            .SetProperty(x => x.LineStatsReason, GitLineStatsReasons.NewFileNotRead)
            .SetProperty(x => x.StagedLineStatsReason, GitLineStatsReasons.NumstatFailed));
        var contextId = await SpecialContextIdAsync(ctx, factory);
        var readService = new WorkspaceGitChangesReadService(factory);

        var full = Assert.Single((await readService.GetContextAsync(ctx.WorkspaceId, contextId, CancellationToken.None)).Repositories);
        var summaries = await readService.GetContextSummariesAsync(ctx.WorkspaceId, contextId, CancellationToken.None);
        var summary = Assert.Single(summaries.Repositories);
        var large = Assert.Single(GitChangesTreeBuilder.ViewFromSummaries(summaries).Repositories);

        Assert.All(
            [(full.LineStatsReason, full.StagedLineStatsReason), (summary.LineStatsReason, summary.StagedLineStatsReason), (large.LineStatsReason, large.StagedLineStatsReason)],
            reasons => Assert.Equal((GitLineStatsReasons.NewFileNotRead, GitLineStatsReasons.NumstatFailed), reasons));
        Assert.Null(full.Insertions);
    }

    [Fact]
    public async Task HasAnyChanges_is_false_when_nothing_was_persisted()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        var contextId = await SpecialContextIdAsync(ctx, factory);

        var readService = new WorkspaceGitChangesReadService(factory);

        Assert.False(await readService.HasAnyChangesAsync(ctx.WorkspaceId, contextId, CancellationToken.None));
    }

    [Fact]
    public async Task HasAnyChanges_is_false_for_a_clean_snapshot()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await PersistSnapshotAsync(ctx, factory, 1);
        var contextId = await SpecialContextIdAsync(ctx, factory);

        var readService = new WorkspaceGitChangesReadService(factory);

        Assert.False(await readService.HasAnyChangesAsync(ctx.WorkspaceId, contextId, CancellationToken.None));
    }

    [Theory]
    [InlineData(GitChangeKind.None, GitChangeKind.Modified, false)]
    [InlineData(GitChangeKind.Modified, GitChangeKind.None, false)]
    [InlineData(GitChangeKind.None, GitChangeKind.None, true)]
    public async Task HasAnyChanges_is_true_for_unstaged_staged_or_conflicted_files(
        GitChangeKind index,
        GitChangeKind worktree,
        bool conflicted)
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await PersistSnapshotAsync(ctx, factory, 1,
            new GitChangeEntry { Path = "file.txt", IndexChange = index, WorktreeChange = worktree, IsConflicted = conflicted });
        var contextId = await SpecialContextIdAsync(ctx, factory);

        var readService = new WorkspaceGitChangesReadService(factory);

        Assert.True(await readService.HasAnyChangesAsync(ctx.WorkspaceId, contextId, CancellationToken.None));
    }

    [Fact]
    public async Task HasAnyChanges_is_scoped_to_the_workspace_and_context()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await PersistSnapshotAsync(ctx, factory, 1,
            new GitChangeEntry { Path = "file.txt", WorktreeChange = GitChangeKind.Modified });
        var contextId = await SpecialContextIdAsync(ctx, factory);

        var readService = new WorkspaceGitChangesReadService(factory);

        Assert.True(await readService.HasAnyChangesAsync(ctx.WorkspaceId, contextId, CancellationToken.None));
        Assert.False(await readService.HasAnyChangesAsync(ctx.WorkspaceId + 1, contextId, CancellationToken.None));
        Assert.False(await readService.HasAnyChangesAsync(
            ctx.WorkspaceId, new WorkspaceFeatureContextId(contextId.Value + 1), CancellationToken.None));
    }

    [Fact]
    public async Task A_repository_on_a_tag_is_marked_so_the_page_treats_it_like_a_read_only_one()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        await PersistSnapshotAsync(ctx, factory, 1,
            new GitChangeEntry { Path = "file.txt", WorktreeChange = GitChangeKind.Modified });
        var contextId = await SpecialContextIdAsync(ctx, factory);
        var readService = new WorkspaceGitChangesReadService(factory);

        var onBranch = Assert.Single((await readService.GetContextAsync(ctx.WorkspaceId, contextId, CancellationToken.None)).Repositories);
        Assert.False(onBranch.IsOnTag);
        Assert.False(onBranch.IsLocked);

        await using (var db = factory.CreateDbContext())
        {
            var link = await db.WorkspaceRepositories.SingleAsync(wr => wr.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
            link.CheckedOutTag = "v1.0.0";
            await db.SaveChangesAsync();
        }

        var full = Assert.Single((await readService.GetContextAsync(ctx.WorkspaceId, contextId, CancellationToken.None)).Repositories);
        var summary = Assert.Single((await readService.GetContextSummariesAsync(ctx.WorkspaceId, contextId, CancellationToken.None)).Repositories);
        var one = await readService.GetRepositoryAsync(ctx.WorkspaceId, contextId, ctx.RepositoryId, CancellationToken.None);
        var oneSummary = await readService.GetRepositorySummaryAsync(ctx.WorkspaceId, contextId, ctx.RepositoryId, CancellationToken.None);

        Assert.True(full.IsOnTag);
        Assert.True(full.IsLocked);
        Assert.False(full.IsReference);
        Assert.True(summary.IsOnTag);
        Assert.True(one!.IsOnTag);
        Assert.True(oneSummary!.IsOnTag);
    }

    private static Task<WorkspaceFeatureContextId> SpecialContextIdAsync(
        GitChangesTestDbContext ctx,
        GitChangesTestDbContext.TestDbContextFactory factory) =>
        new WorkspaceFeatureContextResolver(factory).GetOrCreateSpecialWorkspaceContextIdAsync(ctx.WorkspaceId);

    private static Task PersistSnapshotAsync(
        GitChangesTestDbContext ctx,
        GitChangesTestDbContext.TestDbContextFactory factory,
        long version,
        params GitChangeEntry[] changes) =>
        PersistSnapshotAsync(ctx, factory, version, changes, insertions: null, deletions: null, stagedInsertions: null, stagedDeletions: null);

    private static async Task PersistSnapshotAsync(
        GitChangesTestDbContext ctx,
        GitChangesTestDbContext.TestDbContextFactory factory,
        long version,
        GitChangeEntry[] changes,
        int? insertions,
        int? deletions,
        int? stagedInsertions = null,
        int? stagedDeletions = null)
    {
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = new GitChangeSnapshot
            {
                Version = version,
                BranchName = "main",
                HeadCommit = "abc123",
                Changes = changes,
                ScannedAt = DateTimeOffset.UtcNow,
                Insertions = insertions,
                Deletions = deletions,
                StagedInsertions = stagedInsertions,
                StagedDeletions = stagedDeletions,
            },
        }, CancellationToken.None);
    }
}
