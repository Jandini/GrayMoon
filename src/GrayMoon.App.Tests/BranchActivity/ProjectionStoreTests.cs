using System.Data.Common;
using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>
/// What is built, held and dropped while the histories change. Over a database file as the App has it, because reading
/// and writing at the same time is another thing in memory.
/// </summary>
public sealed class ProjectionStoreTests
{
    /// <summary>For a request that would wait without an end if the store were wrong. It is no measure of its speed: that depends on the threads that are free.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    /// <summary>The query has begun. A request that failed before it says why.</summary>
    private static async Task BeganAsync(TaskCompletionSource started, Task request)
    {
        await await Task.WhenAny(started.Task, request).WaitAsync(Patience);
        Assert.True(started.Task.IsCompleted, "The request ended without a query.");
    }

    /// <summary>A Workspace with contexts, and histories that a test writes itself.</summary>
    private sealed class StoreRig : IAsyncDisposable
    {
        private readonly DatabaseFile _file;

        private StoreRig(DatabaseFile file, FilesQuery query, long? maxWeight)
        {
            _file = file;
            Query = query;
            Store = maxWeight is { } weight ? new(file.Factory, Clock) { MaxWeight = weight } : new(file.Factory, Clock);
        }

        public ManualClock Clock { get; } = new();
        public FilesQuery Query { get; }
        public BranchActivityProjectionStore Store { get; }
        public int WorkspaceId { get; private set; }

        public static async Task<StoreRig> CreateAsync(long? maxWeight = null)
        {
            var query = new FilesQuery();
            var rig = new StoreRig(await DatabaseFile.CreateAsync(configure: s => s.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(query))), query, maxWeight);
            await using var db = rig._file.Open();
            var workspace = new Workspace { Name = "ws" };
            db.Workspaces.Add(workspace);
            db.Connectors.Add(new Connector { ConnectorName = "github", ApiBaseUrl = "https://api.github.com/" });
            await db.SaveChangesAsync();
            rig.WorkspaceId = workspace.WorkspaceId;
            return rig;
        }

        public async Task ChangeAsync(Func<AppDbContext, Task> change)
        {
            await using var db = _file.Open();
            await change(db);
            await db.SaveChangesAsync();
        }

        public async Task<int> AddContextAsync(string? feature = null)
        {
            var context = new WorkspaceFeatureContext { WorkspaceId = WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow };
            if (feature is not null)
            {
                context.Kind = WorkspaceFeatureContextKind.Feature;
                context.WorkspaceFeature = new WorkspaceFeature
                {
                    WorkspaceId = WorkspaceId, Name = feature, LifecycleState = WorkspaceFeatureLifecycleState.Ready, BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
            }

            await ChangeAsync(db => Task.FromResult(db.WorkspaceFeatureContexts.Add(context)));
            // The repositories that were added before are members of the Feature.
            if (feature is not null)
                await ChangeAsync(db => FeatureMemberRows.AddAllAsync(db, context.WorkspaceFeatureContextId));
            return context.WorkspaceFeatureContextId;
        }

        /// <summary>Returns the id of the repository.</summary>
        public async Task<int> AddRepositoryAsync(string name)
        {
            var link = new WorkspaceRepositoryLink { WorkspaceId = WorkspaceId };
            await ChangeAsync(async db =>
            {
                link.Repository = new Repository { ConnectorId = await db.Connectors.Select(c => c.ConnectorId).SingleAsync(), RepositoryName = name, OrgName = "o", CloneUrl = $"https://example/{name}.git" };
                db.WorkspaceRepositories.Add(link);
            });
            return link.RepositoryId;
        }

        /// <summary>Stores the commits as a read of the Worker would: all of them again, under the next generation.</summary>
        public Task PublishAsync(int contextId, int repositoryId, params WorkspaceGitContextCommit[] commits) => ChangeAsync(async db =>
        {
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == repositoryId);
            var history = await db.WorkspaceGitContextBranchHistories.SingleOrDefaultAsync(
                h => h.WorkspaceFeatureContextId == contextId && h.WorkspaceRepositoryId == link.WorkspaceRepositoryId);
            if (history is null)
                db.WorkspaceGitContextBranchHistories.Add(history = new WorkspaceGitContextBranchHistory { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId });
            else
                db.WorkspaceGitContextCommits.RemoveRange(await db.WorkspaceGitContextCommits.Where(c => c.HistoryId == history.Id).ToListAsync());
            history.State = BranchHistoryState.Ready;
            history.RangePolicy = GitHistoryRangePolicy.ParentBranch;
            history.BranchName = "feature/x";
            history.AnchorSha = Rig.Sha("base");
            history.RangeKey = "the same";
            history.Generation++;
            foreach (var commit in commits)
            {
                commit.History = history;
                db.WorkspaceGitContextCommits.Add(commit);
            }
        });

        public Task<CurrentActivity?> CurrentAsync(int contextId, CancellationToken cancellationToken = default) => Store.GetCurrentAsync(WorkspaceId, contextId, cancellationToken);

        public Task<(ActivityOutcome Outcome, BranchActivityProjection? Projection)> GetAsync(int contextId, string generation) =>
            Store.GetAsync(WorkspaceId, contextId, generation, default);

        /// <summary>As after a restart of the App.</summary>
        public BranchActivityProjectionStore Reopen() => new(_file.Factory, Clock);

        public async ValueTask DisposeAsync()
        {
            Store.Dispose();
            await _file.DisposeAsync();
        }
    }

    /// <summary>Runs something before each query for the files of the commits, and counts them.</summary>
    private sealed class FilesQuery : DbCommandInterceptor
    {
        private int _count;

        public Func<int, CancellationToken, Task>? Before { get; set; }
        public int Count => _count;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("OldBlob") && command.CommandText.Contains("JOIN"))
            {
                var number = Interlocked.Increment(ref _count);
                if (Before is { } before)
                    await before(number, cancellationToken);
            }

            return result;
        }
    }

    private static WorkspaceGitContextCommit Commit(string name, int spineIndex, Action<WorkspaceGitContextCommit>? change = null)
    {
        var commit = new WorkspaceGitContextCommit
        {
            Sha = Rig.Sha(name), Ordinal = spineIndex, SpineIndex = spineIndex, AuthorName = "Ada", Subject = name, FileCount = 1,
            CommittedAtUtc = new DateTime(2026, 1, 1, spineIndex, 0, 0, DateTimeKind.Utc),
            Files = [new WorkspaceGitContextCommitFile { Kind = GitChangeKind.Added, Path = $"src/{name}.cs", NewMode = "100644", NewBlob = Rig.Sha("blob " + name) }],
        };
        change?.Invoke(commit);
        return commit;
    }

    private static string Subjects(CurrentActivity activity) => string.Join(' ', Playback.Of(activity.Projection).Steps(s => s.Subject));

    [Fact]
    public async Task A_context_does_not_wait_for_the_first_read_of_another()
    {
        await using var rig = await StoreRig.CreateAsync();
        var repository = await rig.AddRepositoryAsync("api");
        var (slow, quick) = (await rig.AddContextAsync(), await rig.AddContextAsync("feat"));
        await rig.PublishAsync(slow, repository, Commit("slow", 1));
        await rig.PublishAsync(quick, repository, Commit("quick", 1));
        var (started, go) = (new TaskCompletionSource(), new TaskCompletionSource());
        rig.Query.Before = async (number, _) =>
        {
            if (number > 1)
                return;
            started.SetResult();
            await go.Task;
        };

        var first = rig.CurrentAsync(slow);
        await BeganAsync(started, first);
        try
        {
            Assert.Equal("quick", Subjects((await rig.CurrentAsync(quick).WaitAsync(Patience))!));
            Assert.False(first.IsCompleted);
        }
        finally
        {
            go.SetResult();
        }

        Assert.Equal("slow", Subjects((await first.WaitAsync(Patience))!));
    }

    [Fact]
    public async Task Histories_that_change_during_every_read_give_one_state_that_was_stored_after_one_read()
    {
        await using var rig = await StoreRig.CreateAsync();
        var (api, lib) = (await rig.AddRepositoryAsync("api"), await rig.AddRepositoryAsync("lib"));
        var context = await rig.AddContextAsync();
        await rig.PublishAsync(context, api, Commit("one", 1), Commit("two", 2));
        await rig.PublishAsync(context, lib, Commit("lib", 3));
        // The commits were read, the files were not yet.
        rig.Query.Before = (number, _) => rig.PublishAsync(context, api, Commit($"one{number}", 1), Commit($"two{number}", 2));

        using var stop = new CancellationTokenSource(Patience);
        var activity = (await rig.CurrentAsync(context, stop.Token))!;

        Assert.Equal(1, rig.Query.Count);
        var playback = Playback.Of(activity.Projection);
        var subjects = playback.Steps(s => s.Subject);
        Assert.Equal(["one", "two", "lib"], subjects);
        Assert.Equal(["src/one.cs", "src/two.cs"], playback.Touched(0).Keys);
        Assert.Equal(["src/lib.cs"], playback.Touched(1).Keys);

        // The next question gets what was stored meanwhile, and reads only the repository that changed.
        rig.Query.Before = null;
        var next = (await rig.CurrentAsync(context))!;
        Assert.Equal("one1 two1 lib", Subjects(next));
        Assert.NotEqual(activity.Projection.Generation, next.Projection.Generation);
        Assert.Same(activity.Projection.Repositories[1], next.Projection.Repositories[1]);
    }

    [Fact]
    public async Task Requests_that_come_together_read_once()
    {
        await using var rig = await StoreRig.CreateAsync();
        var repository = await rig.AddRepositoryAsync("api");
        var context = await rig.AddContextAsync();
        await rig.PublishAsync(context, repository, Commit("one", 1));
        var (started, go) = (new TaskCompletionSource(), new TaskCompletionSource());
        rig.Query.Before = async (_, _) =>
        {
            started.TrySetResult();
            await go.Task;
        };

        var requests = Task.WhenAll(Enumerable.Range(0, 5).Select(_ => rig.CurrentAsync(context)).ToList());
        await BeganAsync(started, requests);
        go.SetResult();
        var answers = await requests.WaitAsync(Patience);

        Assert.Equal(1, rig.Query.Count);
        Assert.All(answers, a => Assert.Same(answers[0]!.Projection, a!.Projection));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_first_read_that_is_cancelled_or_fails_leaves_nothing_behind_and_the_next_one_goes_on(bool isCancelled)
    {
        await using var rig = await StoreRig.CreateAsync();
        var repository = await rig.AddRepositoryAsync("api");
        var context = await rig.AddContextAsync();
        await rig.PublishAsync(context, repository, Commit("one", 1));
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var fail = new TaskCompletionSource();
        rig.Query.Before = async (number, cancellationToken) =>
        {
            if (number > 1)
                return;
            started.SetResult();
            await fail.Task.WaitAsync(cancellationToken);
        };

        var first = rig.CurrentAsync(context, cancel.Token);
        await BeganAsync(started, first);
        var waiting = rig.CurrentAsync(context);
        if (isCancelled)
            await cancel.CancelAsync();
        else
            fail.SetException(new IOException("The disk went away."));

        if (isCancelled)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        else
            await Assert.ThrowsAsync<IOException>(() => first);
        Assert.Equal("one", Subjects((await waiting.WaitAsync(Patience))!));
        Assert.Equal((2, 1), (rig.Query.Count, rig.Store.HeldCount));
    }

    [Fact]
    public async Task What_is_held_is_bounded_by_its_size_and_the_newest_stays()
    {
        await using var rig = await StoreRig.CreateAsync(maxWeight: 1);
        var repository = await rig.AddRepositoryAsync("api");
        var context = await rig.AddContextAsync();
        await rig.PublishAsync(context, repository, Commit("one", 1));
        var old = (await rig.CurrentAsync(context))!.Projection.Generation;
        await rig.PublishAsync(context, repository, Commit("other", 1));

        var current = (await rig.CurrentAsync(context))!.Projection;

        Assert.Equal(1, rig.Store.HeldCount);
        Assert.Equal(ActivityOutcome.GenerationGone, (await rig.GetAsync(context, old)).Outcome);
        Assert.Same(current, (await rig.GetAsync(context, current.Generation)).Projection);
    }

    [Fact]
    public async Task Each_projection_is_dropped_when_nobody_asked_for_it_for_a_while()
    {
        await using var rig = await StoreRig.CreateAsync();
        var repository = await rig.AddRepositoryAsync("api");
        var (left, used) = (await rig.AddContextAsync(), await rig.AddContextAsync("feat"));
        await rig.PublishAsync(left, repository, Commit("left", 1));
        await rig.PublishAsync(used, repository, Commit("used", 1));
        await rig.CurrentAsync(left);
        var generation = (await rig.CurrentAsync(used))!.Projection.Generation;

        rig.Clock.Advance(BranchActivityProjectionStore.IdleLimit / 2);
        await rig.GetAsync(used, generation);
        rig.Clock.Advance(BranchActivityProjectionStore.IdleLimit / 2);
        Assert.Equal(1, rig.Store.HeldCount);
        await rig.GetAsync(used, generation);
        Assert.Equal(2, rig.Query.Count);
        rig.Clock.Advance(BranchActivityProjectionStore.IdleLimit);
        Assert.Equal(0, rig.Store.HeldCount);
    }

    [Theory]
    [InlineData("context", ActivityOutcome.NotFound)]
    [InlineData("repository", ActivityOutcome.GenerationGone)]
    [InlineData("repository of the Feature", ActivityOutcome.GenerationGone)]
    public async Task What_was_removed_is_not_served_from_what_is_held(string what, ActivityOutcome expected)
    {
        await using var rig = await StoreRig.CreateAsync();
        var (api, lib) = (await rig.AddRepositoryAsync("api"), await rig.AddRepositoryAsync("lib"));
        var context = await rig.AddContextAsync("feat");
        await rig.PublishAsync(context, api, Commit("one", 1));
        await rig.PublishAsync(context, lib, Commit("lib", 2));
        var generation = (await rig.CurrentAsync(context))!.Projection.Generation;
        Assert.Equal(ActivityOutcome.Ok, (await rig.GetAsync(context, generation)).Outcome);

        await rig.ChangeAsync(async db =>
        {
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.RepositoryId == lib);
            if (what == "context")
                db.WorkspaceFeatureContexts.Remove(await db.WorkspaceFeatureContexts.SingleAsync(c => c.WorkspaceFeatureContextId == context));
            else if (what == "repository")
                db.WorkspaceRepositories.Remove(link);
            else
                (await db.WorkspaceFeatureRepositories.SingleAsync(r => r.WorkspaceRepositoryId == link.WorkspaceRepositoryId)).State = WorkspaceFeatureRepositoryState.Removed;
        });

        Assert.Equal((expected, null), await rig.GetAsync(context, generation));
    }

    [Fact]
    public async Task The_generation_stays_when_only_the_description_of_a_history_changes()
    {
        await using var rig = await StoreRig.CreateAsync();
        var repository = await rig.AddRepositoryAsync("api");
        var context = await rig.AddContextAsync();
        await rig.PublishAsync(context, repository, Commit("one", 1));
        var before = (await rig.CurrentAsync(context))!;

        await rig.ChangeAsync(async db =>
        {
            var history = await db.WorkspaceGitContextBranchHistories.SingleAsync();
            (history.BranchName, history.Reason, history.RangeKey) = ("feature/renamed", "Another reason.", "another");
            history.Generation++;
        });
        var after = (await rig.CurrentAsync(context))!;

        Assert.Equal(before.Projection.Generation, after.Projection.Generation);
        Assert.Equal("feature/renamed", after.Rows[0].History!.BranchName);
        Assert.Equal(1, rig.Store.HeldCount);
        // Who asks the stored rows about this generation finds the ones it has now.
        Assert.Equal(after.Rows[0].History!.Generation, after.Projection.Repositories[0].Source!.Value.Generation);
        Assert.Same(after.Projection, (await rig.GetAsync(context, before.Projection.Generation)).Projection);
    }

    /// <summary>The key of the range stays the same here, so the content alone has to make the difference.</summary>
    [Fact]
    public async Task Two_contents_never_have_one_generation()
    {
        await using var rig = await StoreRig.CreateAsync();
        var repository = await rig.AddRepositoryAsync("api");
        var context = await rig.AddContextAsync();
        static WorkspaceGitContextCommit Side(string name, int ordinal, BranchHistoryCommitFlags flags = BranchHistoryCommitFlags.None) =>
            Commit(name, ordinal, c => (c.SpineIndex, c.MergedBySha, c.Flags) = (null, Rig.Sha("two"), flags));
        var seen = new Dictionary<string, string>();
        async Task AddAsync(string what, params WorkspaceGitContextCommit[] commits)
        {
            await rig.PublishAsync(context, repository, commits);
            await AddCurrentAsync(what);
        }

        async Task AddCurrentAsync(string what)
        {
            var generation = (await rig.CurrentAsync(context))!.Projection.Generation;
            Assert.True(seen.TryAdd(generation, what), $"{what} has the generation of {seen.GetValueOrDefault(generation)}");
        }

        await AddAsync("two commits", Commit("one", 1), Commit("two", 2));
        await AddAsync("an integration", Commit("one", 1), Commit("two", 2, c => c.Flags = BranchHistoryCommitFlags.IsMerge | BranchHistoryCommitFlags.IsIntegration));
        await AddAsync("a merge", Commit("one", 1), Commit("two", 2, c => c.Flags = BranchHistoryCommitFlags.IsMerge));
        await AddAsync("a shallow start", Commit("one", 0, c => { c.Flags = BranchHistoryCommitFlags.IsShallowBoundary; c.Files = []; }), Commit("two", 1));
        await AddAsync("other files", Commit("one", 1), Commit("two", 2, c => c.Files[0].NewBlob = Rig.Sha("else")));
        await AddAsync("another kind", Commit("one", 1), Commit("two", 2, c => c.Files[0].Kind = GitChangeKind.Modified));
        await AddAsync("a side commit", Commit("one", 1), Side("side", 2), Commit("two", 2));
        await AddAsync("another side commit", Commit("one", 1), Side("other side", 2), Commit("two", 2));
        await AddAsync("a side commit at the boundary", Commit("one", 1), Side("side", 2, BranchHistoryCommitFlags.IsShallowBoundary), Commit("two", 2));
        await AddAsync("without a date", Commit("one", 1), Commit("two", 2, c => c.CommittedAtUtc = null));
        await rig.ChangeAsync(async db => (await db.Repositories.SingleAsync()).RepositoryName = "renamed");
        await AddCurrentAsync("another name");
        await rig.ChangeAsync(async db =>
        {
            var history = await db.WorkspaceGitContextBranchHistories.SingleAsync();
            history.AnchorSha = Rig.Sha("another base");
            history.Generation++;
        });
        await AddCurrentAsync("another start");
        await rig.AddRepositoryAsync("second");
        await AddCurrentAsync("another repository");

        // The same content again, after everything else was forgotten: the name is made of the content alone.
        using var fresh = rig.Reopen();
        Assert.Contains((await fresh.GetCurrentAsync(rig.WorkspaceId, context, default))!.Projection.Generation, seen.Keys);
    }
}
