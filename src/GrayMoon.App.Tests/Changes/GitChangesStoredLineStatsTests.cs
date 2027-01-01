using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The stored line counts are those of the stored files, or there are none. A scan without counts keeps them only when no file can have changed.</summary>
public sealed class GitChangesStoredLineStatsTests : IAsyncLifetime
{
    private static readonly GitFileStamp Saved = new(700, 10);

    private GitChangesTestDbContext _ctx = null!;
    private readonly FakeHubContext<WorkspaceSyncHub> _hub = new();
    private readonly RecordingGitChangesNotifier _notifier = new();
    private readonly Requests _requests = new();
    private GitChangesSnapshotPushHandler _handler = null!;
    private long _version;

    public async ValueTask InitializeAsync()
    {
        _ctx = await GitChangesTestDbContext.CreateAsync();
        _handler = GitChangesPushHandlerTestFactory.Create(_ctx, _hub, _requests, _notifier);
    }

    public ValueTask DisposeAsync() => _ctx.DisposeAsync();

    private static GitChangeEntry File(string path, string kinds = ".M", GitFileStamp? stamp = null, bool isSubmodule = false, string? indexId = null) => new()
    {
        Path = path, IndexChange = Kind(kinds[0]), WorktreeChange = Kind(kinds[1]), IsTracked = kinds[1] != '?', IsSubmodule = isSubmodule, Stamp = stamp, IndexId = indexId,
    };

    private static GitChangeKind Kind(char letter) => letter switch
    {
        'M' => GitChangeKind.Modified, 'D' => GitChangeKind.Deleted, '?' => GitChangeKind.Untracked, _ => GitChangeKind.None,
    };

    private static GitChangeSnapshot Plain(params GitChangeEntry[] files) => new()
    {
        Version = 0, BranchName = "main", HeadCommit = "abc", Changes = files, ScannedAt = DateTimeOffset.UtcNow,
    };

    private static GitChangeSnapshot Counted(params GitChangeEntry[] files) =>
        Plain(files) with { Insertions = 10, Deletions = 2, StagedInsertions = 4, StagedDeletions = 1 };

    private async Task<WorkspaceGitContextRepositoryStatus> StoreAsync(GitChangeSnapshot snapshot)
    {
        await _handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = _ctx.WorkspaceId, RepositoryId = _ctx.RepositoryId, Snapshot = snapshot with { Version = ++_version },
        }, CancellationToken.None);
        var status = await _ctx.DbContext.WorkspaceGitContextRepositoryStatuses.AsNoTracking().SingleAsync();
        Assert.Equal(_version, status.SnapshotVersion);
        // The older table, while it is written, has the same numbers.
        var older = await _ctx.DbContext.WorkspaceGitRepositoryStatuses.AsNoTracking().SingleAsync();
        Assert.Equal(Numbers(status), (older.Insertions, older.Deletions, older.StagedInsertions, older.StagedDeletions));
        return status;
    }

    private static (int?, int?, int?, int?) Numbers(WorkspaceGitContextRepositoryStatus status) =>
        (status.Insertions, status.Deletions, status.StagedInsertions, status.StagedDeletions);

    private string? LastDigest => (string?)_hub.ClientsImpl.AllProxy.Sent.Last(s => s.Method == "ContextGitChangesUpdated").Args[3];

    /// <summary>A file that is staged and one that is not, each with a stamp.</summary>
    private static GitChangeEntry[] TwoFiles => [File("a.txt", stamp: Saved), File("b.txt", "M.", Saved)];

    [Fact]
    public async Task An_equal_read_without_counts_keeps_them_and_asks_for_none()
    {
        await StoreAsync(Counted(TwoFiles));
        var digest = LastDigest;

        var status = await StoreAsync(Plain(TwoFiles));

        Assert.Equal((10, 2, 4, 1), Numbers(status));
        Assert.Equal(digest, LastDigest);
        Assert.Empty(_requests.Asked);
    }

    public static TheoryData<string> Changes => ["saved", "another file", "staged", "other commit", "another part staged", "no index id", "no stamp", "too many"];

    /// <summary>Each of them can go with other lines than the stored ones.</summary>
    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_read_without_counts_removes_them_when_a_file_can_have_changed(string change)
    {
        GitChangeEntry[] many = [.. Enumerable.Range(0, GitChangePaths.MostListed + 1).Select(i => File($"{i}.txt", ".D")), .. TwoFiles];
        var (before, after) = change switch
        {
            "saved" => (Plain(TwoFiles), Plain(File("a.txt", stamp: new GitFileStamp(701, 10)), TwoFiles[1])),
            "another file" => (Plain(TwoFiles), Plain([.. TwoFiles, File("c.txt", ".?", Saved)])),
            "staged" => (Plain(TwoFiles), Plain(File("a.txt", "M.", Saved), TwoFiles[1], File("c.txt", stamp: Saved))),
            "other commit" => (Plain(TwoFiles), Plain(TwoFiles) with { HeadCommit = "def" }),
            "another part staged" => (Plain([.. TwoFiles, File("c.txt", "MM", Saved, indexId: "1a")]), Plain([.. TwoFiles, File("c.txt", "MM", Saved, indexId: "2b")])),
            // From a Worker that does not send it. A part of the file can be staged without a save.
            "no index id" => (Plain([.. TwoFiles, File("c.txt", "MM", Saved)]), Plain([.. TwoFiles, File("c.txt", "MM", Saved)])),
            "no stamp" => (Plain([.. TwoFiles, File("c.txt")]), Plain([.. TwoFiles, File("c.txt")])),
            _ => (Plain(many), Plain(many)),
        };
        await StoreAsync(Counted([.. before.Changes]));

        var status = await StoreAsync(after);

        Assert.Equal((null, null, null, null), Numbers(status));
        Assert.Single(_requests.Asked);
    }

    /// <summary>They never have a stamp, so its absence says nothing.</summary>
    [Fact]
    public async Task A_row_without_a_file_does_not_remove_the_counts()
    {
        GitChangeEntry[] files = [.. TwoFiles, File("gone.txt", ".D"), File("gone too.txt", "D."), File("module", isSubmodule: true)];
        await StoreAsync(Counted(files));

        Assert.Equal((10, 2, 4, 1), Numbers(await StoreAsync(Plain(files))));
    }

    /// <summary>
    /// Each audit took the numbers of the whole repository away, asked for a count and brought them back. For a file with staged parts the id of its staged
    /// content says that nothing changed. A repository inside this one has no stamp and adds no line, whatever is in it.
    /// </summary>
    [Fact]
    public async Task A_partly_staged_file_and_a_repository_in_the_repository_keep_the_counts_over_an_audit()
    {
        GitChangeEntry[] files = [.. TwoFiles, File("part.txt", "MM", Saved, indexId: "1a"), File("inner/", ".?")];
        await StoreAsync(Counted(files));
        var digest = LastDigest;
        Task<List<int>> OlderRowsAsync() => _ctx.DbContext.WorkspaceGitChangeEntries.Select(e => e.WorkspaceGitChangeEntryId).Order().ToListAsync();
        var olderRows = await OlderRowsAsync();

        var status = await StoreAsync(Plain(files));

        Assert.Equal((10, 2, 4, 1), Numbers(status));
        Assert.Equal(digest, LastDigest);
        Assert.Empty(_requests.Asked);
        // The older table has no column for the id, and its rows are equal without it.
        Assert.Equal(4, olderRows.Count);
        Assert.Equal(olderRows, await OlderRowsAsync());
    }

    /// <summary>A link has a stamp, and its one line counts.</summary>
    [Fact]
    public async Task A_repository_in_the_repository_that_a_link_replaced_removes_the_counts()
    {
        await StoreAsync(Counted([.. TwoFiles, File("inner/", ".?")]));

        Assert.Equal((null, null, null, null), Numbers(await StoreAsync(Plain([.. TwoFiles, File("inner/", ".?", Saved)]))));
    }

    /// <summary>As after a stage: the staged lines are known at once, those of new files are counted later.</summary>
    [Fact]
    public async Task Each_pair_of_numbers_is_stored_alone()
    {
        await StoreAsync(Counted(TwoFiles));

        var status = await StoreAsync(Plain([.. TwoFiles, File("new.txt", ".?", Saved)]) with { StagedInsertions = 7, StagedDeletions = 3 });
        Assert.Equal((null, null, 7, 3), Numbers(status));
        Assert.Single(_requests.Asked);

        status = await StoreAsync(Plain([.. TwoFiles, File("new.txt", ".?", Saved)]) with { Insertions = 8, Deletions = 0, StagedLineStatsReason = GitLineStatsReasons.NumstatFailed });
        Assert.Equal((8, 0, null, null), Numbers(status));
        Assert.Equal((null, GitLineStatsReasons.NumstatFailed), (status.LineStatsReason, status.StagedLineStatsReason));
        Assert.Single(_requests.Asked);
    }

    /// <summary>A side without files has no lines, so nothing is asked for it.</summary>
    [Fact]
    public async Task Without_files_on_a_side_its_numbers_are_0()
    {
        var status = await StoreAsync(Plain(File("b.txt", "M.", Saved)) with { StagedInsertions = 7, StagedDeletions = 3 });
        Assert.Equal((0, 0, 7, 3), Numbers(status));

        Assert.Equal((0, 0, 0, 0), Numbers(await StoreAsync(Plain())));
        Assert.Empty(_requests.Asked);

        // The staged side alone is enough to ask.
        Assert.Equal((0, 0, null, null), Numbers(await StoreAsync(Plain(File("b.txt", "M.", Saved)))));
        Assert.Single(_requests.Asked);
    }

    /// <summary>Nothing counts again by itself: the audit reads an unchanged repository every few minutes.</summary>
    [Fact]
    public async Task A_reason_stays_with_an_equal_read_and_goes_with_the_next_change()
    {
        var failed = Plain(TwoFiles) with { LineStatsReason = GitLineStatsReasons.NewFileNotRead, StagedInsertions = 4, StagedDeletions = 1 };
        var status = await StoreAsync(failed);
        Assert.Equal((GitLineStatsReasons.NewFileNotRead, null), (status.LineStatsReason, status.StagedLineStatsReason));
        Assert.Equal((null, null, 4, 1), Numbers(status));

        status = await StoreAsync(Plain(TwoFiles));
        Assert.Equal(GitLineStatsReasons.NewFileNotRead, status.LineStatsReason);
        Assert.Empty(_requests.Asked);

        status = await StoreAsync(Plain(File("a.txt", stamp: new GitFileStamp(701, 10)), TwoFiles[1]));
        Assert.Null(status.LineStatsReason);
        Assert.Single(_requests.Asked);

        status = await StoreAsync(Counted(TwoFiles));
        Assert.Equal((10, 2, 4, 1), Numbers(status));
    }

    /// <summary>A page that hears of an equal digest paints nothing.</summary>
    [Fact]
    public async Task Another_reason_is_another_digest()
    {
        var digests = new List<string?>();
        foreach (var (unstaged, staged) in new[] { ("NewFileNotRead", null), ("LineCountTimedOut", null), (null, "NumstatFailed"), ((string?)null, (string?)null) })
        {
            await StoreAsync(Plain(File("a.txt", "MM", Saved)) with { LineStatsReason = unstaged, StagedLineStatsReason = staged });
            digests.Add(LastDigest);
        }

        Assert.Equal(4, digests.Distinct().Count());
    }

    /// <summary>A page that reads the status then finds the count under way, and does not say for a moment that there is none.</summary>
    [Fact]
    public async Task The_count_is_asked_for_before_anybody_hears_of_the_status()
    {
        var asked = new List<int>();
        _notifier.Changed += (_, _) => asked.Add(_requests.Asked.Count);

        await StoreAsync(Plain(TwoFiles));

        Assert.Equal([1], asked);
    }

    private sealed class Requests : IGitChangesLineStatsRefresh
    {
        public List<(int WorkspaceId, int RepositoryId, int? ContextId)> Asked { get; } = [];

        public IDisposable Subscribe(int workspaceId) => throw new NotSupportedException();

        public bool IsCounting(int workspaceId, int repositoryId, WorkspaceFeatureContextId contextId) => false;

        public event Action<GitChangesCountingChange>? CountingChanged
        {
            add { }
            remove { }
        }

        public void RequestWorkspace(int workspaceId) => throw new NotSupportedException();

        public void RequestRepository(int workspaceId, int repositoryId, WorkspaceFeatureContextId? contextId = null) =>
            Asked.Add((workspaceId, repositoryId, contextId?.Value));
    }
}
