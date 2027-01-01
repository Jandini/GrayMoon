using GrayMoon.App.Hubs;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Changes;

public class GitChangesSnapshotPushHandlerTests
{
    private static GitChangeSnapshot MakeSnapshot(long version, params GitChangeEntry[] changes) => new()
    {
        Version = version,
        BranchName = "main",
        HeadCommit = "abc123",
        Changes = changes,
        ScannedAt = DateTimeOffset.UtcNow,
    };

    private static GitChangeEntry MakeEntry(string path, GitChangeKind index = GitChangeKind.None, GitChangeKind worktree = GitChangeKind.Modified) => new()
    {
        Path = path,
        IndexChange = index,
        WorktreeChange = worktree,
    };

    [Fact]
    public async Task First_snapshot_creates_status_and_entries()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        var notification = new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")),
        };

        await handler.HandleAsync(notification, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(ctx.WorkspaceRepositoryId, status.WorkspaceRepositoryId);
        Assert.Equal(1, status.SnapshotVersion);
        Assert.Equal("main", status.BranchName);
        Assert.Equal(1, status.ChangedCount);

        var entry = Assert.Single(ctx.DbContext.WorkspaceGitChangeEntries);
        Assert.Equal("file.txt", entry.Path);

        Assert.Single(hubContext.ClientsImpl.AllProxy.Sent, s => s.Method == "GitChangesUpdated");
    }

    [Fact]
    public async Task Context_only_writes_skip_legacy_tables()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(
            ctx,
            hubContext,
            options: new GitChangesOptions { WriteLegacyGitChangesTables = false });

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")),
        }, CancellationToken.None);

        Assert.Empty(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Empty(ctx.DbContext.WorkspaceGitChangeEntries);
        var status = Assert.Single(ctx.DbContext.WorkspaceGitContextRepositoryStatuses);
        Assert.Equal(1, status.SnapshotVersion);
        Assert.Single(ctx.DbContext.WorkspaceGitContextChangeEntries);
        Assert.DoesNotContain(hubContext.ClientsImpl.AllProxy.Sent, s => s.Method == "GitChangesUpdated");
        Assert.Contains(hubContext.ClientsImpl.AllProxy.Sent, s => s.Method == "ContextGitChangesUpdated");
    }

    [Fact]
    public async Task Legacy_row_ahead_of_the_context_row_skips_only_the_legacy_write()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(5, MakeEntry("old.txt")),
        }, CancellationToken.None);

        // The legacy row is ahead of the context row (dual-write was toggled, or the row is left over).
        await ctx.DbContext.WorkspaceGitRepositoryStatuses.ExecuteUpdateAsync(s => s.SetProperty(x => x.SnapshotVersion, 10L));
        hubContext.ClientsImpl.AllProxy.Sent.Clear();

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(6, MakeEntry("new.txt")),
        }, CancellationToken.None);

        var context = Assert.Single(ctx.DbContext.WorkspaceGitContextRepositoryStatuses.AsNoTracking());
        Assert.Equal(6, context.SnapshotVersion);
        Assert.Equal("new.txt", Assert.Single(ctx.DbContext.WorkspaceGitContextChangeEntries.AsNoTracking()).Path);
        Assert.Contains(hubContext.ClientsImpl.AllProxy.Sent, s => s.Method == "ContextGitChangesUpdated");

        var legacy = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses.AsNoTracking());
        Assert.Equal(10, legacy.SnapshotVersion);
        Assert.Equal("old.txt", Assert.Single(ctx.DbContext.WorkspaceGitChangeEntries.AsNoTracking()).Path);
        Assert.DoesNotContain(hubContext.ClientsImpl.AllProxy.Sent, s => s.Method == "GitChangesUpdated");
    }

    [Fact]
    public async Task Newer_snapshot_replaces_status_and_entries()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("old.txt")),
        }, CancellationToken.None);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(2, MakeEntry("new.txt"), MakeEntry("new2.txt")),
        }, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(2, status.SnapshotVersion);

        var entries = ctx.DbContext.WorkspaceGitChangeEntries.ToList();
        Assert.Equal(2, entries.Count);
        Assert.DoesNotContain(entries, e => e.Path == "old.txt");
    }

    [Fact]
    public async Task Older_or_equal_snapshot_version_is_rejected()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(5, MakeEntry("current.txt")),
        }, CancellationToken.None);

        hubContext.ClientsImpl.AllProxy.Sent.Clear();

        // Equal version: rejected
        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(5, MakeEntry("stale-equal.txt")),
        }, CancellationToken.None);

        // Older version: rejected
        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(3, MakeEntry("stale-older.txt")),
        }, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(5, status.SnapshotVersion);

        var entry = Assert.Single(ctx.DbContext.WorkspaceGitChangeEntries);
        Assert.Equal("current.txt", entry.Path);

        Assert.Empty(hubContext.ClientsImpl.AllProxy.Sent);
    }

    [Fact]
    public async Task Snapshot_with_no_changes_clears_previous_entries()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")),
        }, CancellationToken.None);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(2),
        }, CancellationToken.None);

        Assert.Empty(ctx.DbContext.WorkspaceGitChangeEntries);
        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(0, status.ChangedCount);
    }

    [Fact]
    public async Task Unknown_workspace_repository_is_a_no_op()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = 999_999,
            RepositoryId = 999_999,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")),
        }, CancellationToken.None);

        Assert.Empty(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Empty(hubContext.ClientsImpl.AllProxy.Sent);
    }

    [Fact]
    public async Task Staged_changed_and_conflict_counts_are_computed_from_entries()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        var snapshot = MakeSnapshot(
            1,
            new GitChangeEntry { Path = "staged.txt", IndexChange = GitChangeKind.Added, WorktreeChange = GitChangeKind.None },
            new GitChangeEntry { Path = "changed.txt", IndexChange = GitChangeKind.None, WorktreeChange = GitChangeKind.Modified },
            new GitChangeEntry { Path = "both.txt", IndexChange = GitChangeKind.Modified, WorktreeChange = GitChangeKind.Modified },
            new GitChangeEntry { Path = "conflict.txt", IndexChange = GitChangeKind.Unmerged, WorktreeChange = GitChangeKind.Unmerged, IsConflicted = true });

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = snapshot,
        }, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(3, status.StagedCount); // staged.txt, both.txt, conflict.txt (unmerged counts as an index change too)
        Assert.Equal(3, status.ChangedCount); // changed.txt, both.txt, conflict.txt
        Assert.Equal(1, status.ConflictCount); // conflict.txt
    }

    [Fact]
    public async Task Line_stats_are_persisted_when_present()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        var snapshot = MakeSnapshot(1, MakeEntry("file.txt")) with
        {
            Insertions = 10,
            Deletions = 2,
            StagedInsertions = 4,
            StagedDeletions = 1,
        };
        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = snapshot,
        }, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(10, status.Insertions);
        Assert.Equal(2, status.Deletions);
        Assert.Equal(4, status.StagedInsertions);
        Assert.Equal(1, status.StagedDeletions);
    }

    [Fact]
    public async Task Watcher_snapshot_without_line_stats_does_not_clear_persisted_totals()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")) with { Insertions = 10, Deletions = 2 },
        }, CancellationToken.None);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(2, MakeEntry("file.txt"), MakeEntry("other.txt")),
        }, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(2, status.SnapshotVersion);
        Assert.Equal(2, status.ChangedCount);
        Assert.Equal(10, status.Insertions);
        Assert.Equal(2, status.Deletions);
    }

    [Fact]
    public async Task Computed_zero_line_stats_overwrite_previous_totals()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")) with { Insertions = 10, Deletions = 2 },
        }, CancellationToken.None);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(2) with { Insertions = 0, Deletions = 0 },
        }, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(0, status.Insertions);
        Assert.Equal(0, status.Deletions);
    }

    [Fact]
    public async Task Clean_snapshot_without_line_stats_clears_persisted_totals()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")) with { Insertions = 10, Deletions = 2, StagedInsertions = 4, StagedDeletions = 1 },
        }, CancellationToken.None);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(2),
        }, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitRepositoryStatuses);
        Assert.Equal(0, status.ChangedCount);
        Assert.Equal(0, status.StagedCount);
        Assert.Equal(0, status.Insertions);
        Assert.Equal(0, status.Deletions);
        Assert.Equal(0, status.StagedInsertions);
        Assert.Equal(0, status.StagedDeletions);
    }

    [Fact]
    public async Task Porcelain_snapshot_with_changes_requests_background_line_stats()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var refresh = new RecordingLineStatsRefresh();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext, refresh);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")),
        }, CancellationToken.None);

        Assert.Equal(1, refresh.RepositoryCalls);
        Assert.Equal(ctx.WorkspaceId, refresh.LastWorkspaceId);
        Assert.Equal(ctx.RepositoryId, refresh.LastRepositoryId);
    }

    [Fact]
    public async Task Snapshot_with_line_stats_does_not_request_another_fill()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var refresh = new RecordingLineStatsRefresh();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext, refresh);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")) with { Insertions = 4, Deletions = 1 },
        }, CancellationToken.None);

        Assert.Equal(0, refresh.RepositoryCalls);
    }

    [Fact]
    public async Task Clean_porcelain_snapshot_does_not_request_line_stats()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var factory = new GitChangesTestDbContext.TestDbContextFactory(ctx.Options);
        var hubContext = new FakeHubContext<WorkspaceSyncHub>();
        var refresh = new RecordingLineStatsRefresh();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, hubContext, refresh);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1),
        }, CancellationToken.None);

        Assert.Equal(0, refresh.RepositoryCalls);
    }

    [Fact]
    public async Task Persisted_snapshot_publishes_once_with_workspace_and_context()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var notifier = new RecordingGitChangesNotifier();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, new FakeHubContext<WorkspaceSyncHub>(), notifier: notifier);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")),
        }, CancellationToken.None);

        var status = Assert.Single(ctx.DbContext.WorkspaceGitContextRepositoryStatuses);
        var published = Assert.Single(notifier.Published);
        Assert.Equal((ctx.WorkspaceId, status.WorkspaceFeatureContextId), published);
    }

    [Fact]
    public async Task Stale_snapshot_does_not_publish()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var notifier = new RecordingGitChangesNotifier();
        var handler = GitChangesPushHandlerTestFactory.Create(ctx, new FakeHubContext<WorkspaceSyncHub>(), notifier: notifier);

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(5, MakeEntry("current.txt")),
        }, CancellationToken.None);
        notifier.Published.Clear();

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            Snapshot = MakeSnapshot(3, MakeEntry("stale.txt")),
        }, CancellationToken.None);

        Assert.Empty(notifier.Published);
    }

    [Fact]
    public async Task Unattributed_repository_path_does_not_publish()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var notifier = new RecordingGitChangesNotifier();
        var handler = GitChangesPushHandlerTestFactory.Create(
            ctx,
            new FakeHubContext<WorkspaceSyncHub>(),
            notifier: notifier,
            attributor: new NullContextAttributor());

        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = ctx.RepositoryId,
            RepositoryPath = @"C:\elsewhere\graymoon-api",
            Snapshot = MakeSnapshot(1, MakeEntry("file.txt")),
        }, CancellationToken.None);

        Assert.Empty(ctx.DbContext.WorkspaceGitContextRepositoryStatuses);
        Assert.Empty(notifier.Published);
    }

    private sealed class NullContextAttributor : IWorkspaceHookContextAttributor
    {
        public Task<WorkspaceFeatureContextId?> ResolveAsync(
            int workspaceId,
            int repositoryId,
            string? repositoryPath,
            int? claimedContextId = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<WorkspaceFeatureContextId?>(null);
    }

    private sealed class RecordingLineStatsRefresh : IGitChangesLineStatsRefresh
    {
        public int RepositoryCalls;
        public int? LastWorkspaceId;
        public int? LastRepositoryId;

        public IDisposable Subscribe(int workspaceId) => new NoopGitChangesLineStatsRefresh().Subscribe(workspaceId);

        public void RequestWorkspace(int workspaceId)
        {
        }

        public void RequestRepository(int workspaceId, int repositoryId, WorkspaceFeatureContextId? contextId = null)
        {
            LastWorkspaceId = workspaceId;
            LastRepositoryId = repositoryId;
            RepositoryCalls++;
        }
    }
}
