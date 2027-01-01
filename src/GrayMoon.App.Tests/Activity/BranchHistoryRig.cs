using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App.Tests.Activity;

/// <summary>What the Worker says about one checkout. Answers as the real Worker does, <c>notModified</c> included.</summary>
internal sealed class FakeCheckout
{
    public string? Branch { get; set; } = "feature/x";
    public GitHistoryCoverage Coverage { get; set; } = GitHistoryCoverage.Complete;
    public GitHistoryRangePolicy Policy { get; set; } = GitHistoryRangePolicy.ParentBranch;
    public string? Reason { get; set; }
    public string[] Excluded { get; set; } = [];
    public string[] Boundary { get; set; } = [];
    public string[] Integration { get; set; } = [];

    /// <summary>Newest first.</summary>
    public GitHistoryCommit[] Commits { get; set; } = [];
    public string? Head { get; set; }

    /// <summary>Replaces the whole answer when set. The number is the call, from 1.</summary>
    public Func<GitBranchHistoryRequest, int, Task<object>>? Override { get; set; }
    public Recorded<GitBranchHistoryRequest> Requests { get; } = new();

    public string? HeadSha => Head ?? Commits.FirstOrDefault()?.Sha;

    public GitBranchHistory Answer(GitBranchHistoryRequest request)
    {
        var isUnresolved = Coverage is GitHistoryCoverage.Deferred or GitHistoryCoverage.Unavailable;
        if (isUnresolved)
            return new GitBranchHistory { RangeKey = "", Coverage = Coverage, Reason = Reason, BranchName = Branch, HeadSha = HeadSha };

        var key = Rig.Sha($"{Policy}|{(Policy == GitHistoryRangePolicy.None ? Coverage : null)}|{HeadSha}|{string.Join('|', Excluded)}|{string.Join('|', Boundary)}");
        var notModified = key == request.KnownRangeKey;
        return new GitBranchHistory
        {
            NotModified = notModified,
            RangeKey = key,
            Coverage = Coverage,
            Reason = Reason,
            RangePolicy = Policy,
            ParentSource = request.ParentBranch is null ? GitHistoryParentSource.DetectedDefault : GitHistoryParentSource.Recorded,
            BranchName = Branch,
            HeadSha = HeadSha,
            ParentRef = "refs/remotes/origin/" + (request.ParentBranch ?? "main"),
            ExcludedShas = Excluded,
            ShallowBoundaryShas = Boundary,
            IntegrationMergeShas = notModified ? [] : Integration,
            Commits = notModified ? [] : Commits,
        };
    }
}

/// <summary>
/// The real services over the in-memory database, with a Worker that answers from <see cref="FakeCheckout"/>s and a clock
/// that stands still.
/// </summary>
internal sealed class Rig : IAsyncDisposable
{
    private readonly Dictionary<(string Folder, string Repository), FakeCheckout> _checkouts = [];

    public required SyncStateTestContext Ctx { get; init; }
    public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero));

    /// <summary>How far the clock of the Worker is ahead of the one of the App: they can be two computers.</summary>
    public TimeSpan WorkerClockOffset { get; set; }
    public WorkspaceFeatureContextId Workspace { get; private set; }
    public List<BranchHistoryChange> Changes { get; } = [];
    public CapturingLogger<BranchHistoryHydrator> Log { get; } = new();

    public BranchHistoryHydrator Hydrator => Ctx.Resolve<BranchHistoryHydrator>();
    public BranchHistoryStore Store => Ctx.Resolve<BranchHistoryStore>();
    public IBranchHistoryCache Cache => Ctx.Resolve<IBranchHistoryCache>();

    public static async Task<Rig> CreateAsync(bool start = true, Action<DbContextOptionsBuilder>? configureDb = null)
    {
        Rig? rig = null;
        var ctx = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            services.AddBranchActivity(new ConfigurationBuilder().Build());
            services.AddScoped<GrayMoon.App.Services.GitChanges.IGitChangesWorkerClient, GrayMoon.App.Services.GitChanges.GitChangesWorkerClient>();
            services.AddSingleton<TimeProvider>(_ => rig!.Clock);
            services.AddSingleton<ILogger<BranchHistoryHydrator>>(_ => rig!.Log);
        }, configureDb: configureDb);
        rig = new Rig { Ctx = ctx };
        rig.Workspace = await ctx.GetSpecialContextIdAsync();
        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.GetGitBranchHistory, rig.RespondAsync);
        ctx.Resolve<IBranchHistoryNotifier>().Changed += change =>
        {
            lock (rig.Changes)
                rig.Changes.Add(change);
        };
        if (start)
            await rig.Hydrator.StartAsync(CancellationToken.None);
        return rig;
    }

    /// <summary>The checkout of the seeded repository in the Workspace.</summary>
    public FakeCheckout WorkspaceCheckout => Checkout("test-ws");

    public FakeCheckout Checkout(string contextFolder, string repository = "graymoon-api")
    {
        lock (_checkouts)
        {
            if (!_checkouts.TryGetValue((contextFolder, repository), out var checkout))
                _checkouts[(contextFolder, repository)] = checkout = new FakeCheckout();
            return checkout;
        }
    }

    private async Task<WorkerCommandResponse> RespondAsync(object args, CancellationToken cancellationToken)
    {
        // Over JSON, as on the hub.
        var json = JsonSerializer.SerializeToElement(args);
        var request = json.GetProperty("range").Deserialize<GitBranchHistoryRequest>()!;
        var checkout = Checkout(json.GetProperty("workspaceName").GetString()!, json.GetProperty("repositoryName").GetString()!);
        int call;
        lock (checkout.Requests)
        {
            checkout.Requests.Add(request);
            call = checkout.Requests.Count;
        }

        var answer = checkout.Override is { } respond ? await respond(request, call).WaitAsync(cancellationToken) : checkout.Answer(request);
        return answer switch
        {
            WorkerCommandResponse response => response,
            GitBranchHistory history => Success(history),
            _ => new WorkerCommandResponse(true, answer, null),
        };
    }

    public static WorkerCommandResponse Success(GitBranchHistory? history) =>
        new(true, JsonSerializer.SerializeToElement(new { success = true, history }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), null);

    /// <summary>Opens Activity for the context and waits until everything is read.</summary>
    public async Task OpenAsync(WorkspaceFeatureContextId contextId)
    {
        await Cache.EnsureWatchedAsync(contextId);
        await SettleAsync();
    }

    /// <summary>
    /// Waits until the hydrator has nothing to do. The limit only ends a wait that would never end. It counts turns and not only time: on a busy
    /// computer a minute can pass in which this process hardly ran.
    /// </summary>
    public async Task SettleAsync()
    {
        var idle = Hydrator.WhenIdleAsync();
        var began = DateTime.UtcNow;
        for (var turns = 0; !idle.IsCompleted; turns++)
        {
            if (turns >= 1000 && DateTime.UtcNow - began > TimeSpan.FromMinutes(1))
                throw new TimeoutException($"The hydrator is still busy. Its log: {string.Join(" | ", Log.Entries.Select(e => $"{e.Level} {e.Message}"))}");
            await Task.WhenAny(idle, Task.Delay(20));
        }

        await idle;
    }

    /// <summary>Stores what a status scan of the checkout saw and reports it, as the snapshot handler does.</summary>
    public async Task ScanAsync(WorkspaceFeatureContextId contextId, string? head, string? branch, bool isDetached = false, int changedFiles = 0)
    {
        var listening = Ctx.Resolve<WorkspaceGitChangesListening>();
        var heardAt = listening.Now(contextId.Value);
        await using (var db = await OpenDbAsync())
        {
            var status = await db.WorkspaceGitContextRepositoryStatuses.SingleOrDefaultAsync(
                s => s.WorkspaceFeatureContextId == contextId.Value && s.WorkspaceRepositoryId == Ctx.WorkspaceRepositoryId);
            if (status is null)
            {
                status = new WorkspaceGitContextRepositoryStatus { WorkspaceFeatureContextId = contextId.Value, WorkspaceRepositoryId = Ctx.WorkspaceRepositoryId };
                db.WorkspaceGitContextRepositoryStatuses.Add(status);
            }

            var isSame = status.SnapshotVersion > 0 && (status.HeadCommit, status.ChangedCount) == (head, changedFiles);
            status.HeadCommit = head;
            status.BranchName = branch;
            status.IsDetachedHead = isDetached;
            status.IsUnbornBranch = head is null;
            status.ChangedCount = changedFiles;
            status.SnapshotVersion++;
            if (!isSame)
                status.ContentVersion = status.SnapshotVersion;
            status.WorkerScannedAt = Clock.GetUtcNow() + WorkerClockOffset;
            await db.SaveChangesAsync();
            listening.Note(contextId.Value, Ctx.RepositoryId, status.SnapshotVersion, heardAt);
        }

        Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(Ctx.WorkspaceId, contextId.Value);
    }

    /// <summary>A snapshot of the Worker through the real handler. Only the paths are given for modified files.</summary>
    public Task StoreAsync(WorkspaceFeatureContextId contextId, long version, string? head, params string[] modified) =>
        StoreAsync(contextId, version, head, [.. modified.Select(p => new GitChangeEntry { Path = p, WorktreeChange = GitChangeKind.Modified })]);

    public async Task StoreAsync(WorkspaceFeatureContextId contextId, long version, string? head, IReadOnlyList<GitChangeEntry> changes, int? repositoryId = null, int? insertions = null)
    {
        await using var scope = Ctx.CreateScope();
        var handler = ActivatorUtilities.CreateInstance<GitChangesSnapshotPushHandler>(
            scope.ServiceProvider, new Attributor(contextId), new NoopGitChangesLineStatsRefresh());
        await handler.HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = Ctx.WorkspaceId,
            RepositoryId = repositoryId ?? Ctx.RepositoryId,
            Snapshot = new GitChangeSnapshot
            {
                Version = version, BranchName = "feature/x", HeadCommit = head, IsUnbornBranch = head is null, Changes = changes, Insertions = insertions, ScannedAt = Clock.GetUtcNow(),
            },
        }, CancellationToken.None, Ctx.Resolve<WorkspaceGitChangesListening>().Now(contextId.Value));
    }

    /// <summary>A failed read through the real handler.</summary>
    public async Task FailAsync(WorkspaceFeatureContextId contextId, long version, string code, string? message = null, int? repositoryId = null)
    {
        await using var scope = Ctx.CreateScope();
        var handler = ActivatorUtilities.CreateInstance<GitChangesSnapshotPushHandler>(
            scope.ServiceProvider, new Attributor(contextId), new NoopGitChangesLineStatsRefresh());
        await handler.HandleFailureAsync(new GitChangesScanFailedNotification
        {
            WorkspaceId = Ctx.WorkspaceId, RepositoryId = repositoryId ?? Ctx.RepositoryId, Version = version, ErrorCode = code, ErrorMessage = message,
        }, CancellationToken.None);
    }

    private sealed class Attributor(WorkspaceFeatureContextId contextId) : IWorkspaceHookContextAttributor
    {
        public Task<WorkspaceFeatureContextId?> ResolveAsync(
            int workspaceId, int repositoryId, string? repositoryPath, int? claimedContextId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkspaceFeatureContextId?>(contextId);
    }

    public async Task<WorkspaceFeatureContextId> AddFeatureAsync(
        string name, string? parentBranch = "main", string baseSha = "", string? pinnedTag = null, bool isSnapshot = false)
    {
        await using var db = await OpenDbAsync();
        var feature = new WorkspaceFeature
        {
            WorkspaceId = Ctx.WorkspaceId,
            Name = name,
            LifecycleState = WorkspaceFeatureLifecycleState.Ready,
            BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        var context = new WorkspaceFeatureContext { WorkspaceId = Ctx.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeature = feature, CreatedAt = DateTime.UtcNow };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = Ctx.WorkspaceRepositoryId,
            WorktreePath = $@"C:\Users\test\.graymoon\test-ws\features\{name}\graymoon-api",
            BaseCommitSha = baseSha,
            ParentBranchName = parentBranch,
            PinnedTag = pinnedTag,
            IsReferenceSnapshot = isSnapshot,
            State = WorkspaceFeatureRepositoryState.Ready,
        });
        await db.SaveChangesAsync();
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    /// <summary>Adds a repository to the Workspace, as adding it on the page does. Returns its link.</summary>
    public async Task<WorkspaceRepositoryLink> AddRepositoryAsync(string name)
    {
        await using var db = await OpenDbAsync();
        var connectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync();
        var link = new WorkspaceRepositoryLink
        {
            WorkspaceId = Ctx.WorkspaceId,
            Repository = new Repository { ConnectorId = connectorId, RepositoryName = name, OrgName = "acme", CloneUrl = $"https://example/{name}.git" },
        };
        db.WorkspaceRepositories.Add(link);
        await db.SaveChangesAsync();
        return link;
    }

    /// <summary>Another repository, with a row in the Feature.</summary>
    public async Task<WorkspaceRepositoryLink> AddMemberAsync(
        WorkspaceFeatureContextId feature, string name, WorkspaceFeatureRepositoryState state = WorkspaceFeatureRepositoryState.Ready)
    {
        var link = await AddRepositoryAsync(name);
        await using var db = await OpenDbAsync();
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = feature.Value,
            WorkspaceRepositoryId = link.WorkspaceRepositoryId,
            WorktreePath = $@"C:\Users\test\.graymoon\test-ws\features\feat\{name}",
            BaseCommitSha = "",
            ParentBranchName = "main",
            State = state,
        });
        await db.SaveChangesAsync();
        return link;
    }

    public Task<AppDbContext> OpenDbAsync() => Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

    public async Task<WorkspaceGitContextBranchHistory> RowAsync(WorkspaceFeatureContextId contextId)
    {
        await using var db = await OpenDbAsync();
        return await db.WorkspaceGitContextBranchHistories.AsNoTracking().SingleAsync(h => h.WorkspaceFeatureContextId == contextId.Value);
    }

    /// <summary>The stored commits of the context, oldest first, with their files.</summary>
    public async Task<List<WorkspaceGitContextCommit>> CommitsAsync(WorkspaceFeatureContextId contextId)
    {
        await using var db = await OpenDbAsync();
        return await db.WorkspaceGitContextCommits.AsNoTracking()
            .Include(c => c.Files.OrderBy(f => f.Seq))
            .Where(c => c.History!.WorkspaceFeatureContextId == contextId.Value)
            .OrderBy(c => c.Ordinal)
            .ToListAsync();
    }

    public async Task<string[]> SubjectsAsync(WorkspaceFeatureContextId contextId) => (await CommitsAsync(contextId)).Select(c => c.Subject).ToArray();

    public async Task SetRowAsync(WorkspaceFeatureContextId contextId, Action<WorkspaceGitContextBranchHistory> change)
    {
        await using var db = await OpenDbAsync();
        change(await db.WorkspaceGitContextBranchHistories.SingleAsync(h => h.WorkspaceFeatureContextId == contextId.Value));
        await db.SaveChangesAsync();
    }

    /// <summary>A full commit id that is always the same for a name.</summary>
    public static string Sha(string name) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(name)));

    /// <summary>A commit named <paramref name="name"/> that changed one file of the same name.</summary>
    public static GitHistoryCommit Commit(string name, params string[] parents) => new()
    {
        Sha = Sha(name),
        Parents = parents.Select(Sha).ToList(),
        AuthorName = "Ada",
        AuthoredAt = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
        CommittedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
        Subject = name,
        Files = [File($"src/{name}.cs")],
    };

    public static GitRevisionFileChange File(string path) => new() { Kind = GitChangeKind.Added, Path = path, NewMode = "100644", NewBlob = Sha("blob " + path) };

    public async ValueTask DisposeAsync()
    {
        await Hydrator.StopAsync(CancellationToken.None);
        await Ctx.DisposeAsync();
    }
}
