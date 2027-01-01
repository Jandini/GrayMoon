using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Features;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Application.Operations;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// Any service: keeps what it was asked and answers what a test says, else what <see cref="Inner"/> says, else nothing. For
/// interfaces of which a test needs one or two methods.
/// </summary>
public class Recorder<T> : DispatchProxy where T : class
{
    public Recorded<(string Name, object?[] Args)> Calls { get; } = new();
    public Dictionary<string, Func<object?[], object?>> Answers { get; } = [];
    public T? Inner { get; set; }
    public T Service => (T)(object)this;

    public static Recorder<T> Create(T? inner = null)
    {
        var recorder = (Recorder<T>)(object)DispatchProxy.Create<T, Recorder<T>>();
        recorder.Inner = inner;
        return recorder;
    }

    public List<object?[]> Named(string name) => Calls.Where(c => c.Name == name).Select(c => c.Args).ToList();

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        Calls.Add((method!.Name, args ?? []));
        if (Answers.TryGetValue(method.Name, out var answer))
            return answer(args ?? []);
        if (Inner is not null)
            return method.Invoke(Inner, args);
        var type = method.ReturnType;
        if (type == typeof(Task))
            return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type.GenericTypeArguments[0]).Invoke(null, [null]);
        if (type.IsValueType && type != typeof(void))
            return System.Activator.CreateInstance(type);
        return type == typeof(IDisposable) ? new CancellationTokenSource() : null;
    }
}

/// <summary>
/// The Changes page as a circuit shows it, over the real database, bridge, mode, jobs and read services. The Worker, the
/// scanner, the histories and the browser answer what a test says.
/// </summary>
internal sealed class ChangesPageFixture : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope;
    private readonly Activator _activator;
    private readonly Warnings _warnings;
    private long _version;
    private TaskCompletionSource _rendered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SyncStateTestContext Ctx { get; }
    public MapBrowser Browser { get; }
    public Navigation Url { get; }
    public ComponentTestRenderer Renderer { get; }
    public Recorder<IWorkspaceGitChangesOperations> Operations { get; }
    public Recorder<IGitChangesWorkerClient> Worker { get; }
    public Recorder<IGitChangesWorkspaceScanner> Scanner { get; }
    public Recorder<IWorkspacePushOperations> Pushes { get; }
    public Recorder<IWorkspaceAiGenerationOperations> Ai { get; }
    public Recorder<IBranchHistoryCache> Histories { get; }
    public Recorder<IHistoricalChangesReadService> Reviews { get; }
    public Recorder<IWorkspaceGitChangesReadService> Reads { get; }
    public Recorder<IBranchHistoryNotifier> HistoryNews { get; }
    public Recorder<IGitChangesLineStatsRefresh> LineCounts { get; }
    public ToastService Toasts { get; }
    public WorkspaceFeatureContextId Workspace { get; private set; }

    public WorkspaceGitChanges Page => _activator.Created.OfType<WorkspaceGitChanges>().Last();
    public BranchActivityView Map => _activator.Created.OfType<BranchActivityView>().Last();
    public int Maps => _activator.Created.OfType<BranchActivityView>().Count();
    public GitChangesTree Tree => _activator.Created.OfType<GitChangesTree>().Last();
    public GitChangesHeader Header => _activator.Created.OfType<GitChangesHeader>().Last();
    public HistoricalChangesView Review => _activator.Created.OfType<HistoricalChangesView>().Last();
    public BranchActivityBridge Bridge => _scope.ServiceProvider.GetRequiredService<BranchActivityBridge>();
    public T Get<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    private ChangesPageFixture(SyncStateTestContext ctx, Warnings warnings)
    {
        Ctx = ctx;
        _warnings = warnings;
        _scope = ctx.CreateScope();
        Browser = ((StoringBrowser)Get<IJSRuntime>()).Map;
        Url = (Navigation)Get<NavigationManager>();
        Toasts = (ToastService)Get<IToastService>();
        Operations = Of<IWorkspaceGitChangesOperations>();
        Worker = Of<IGitChangesWorkerClient>();
        Scanner = Of<IGitChangesWorkspaceScanner>();
        Pushes = Of<IWorkspacePushOperations>();
        Ai = Of<IWorkspaceAiGenerationOperations>();
        Histories = Of<IBranchHistoryCache>();
        Reviews = Of<IHistoricalChangesReadService>();
        Reads = Of<IWorkspaceGitChangesReadService>();
        HistoryNews = Of<IBranchHistoryNotifier>();
        LineCounts = Of<IGitChangesLineStatsRefresh>();
        _activator = (Activator)Get<IComponentActivator>();
        Renderer = new ComponentTestRenderer(_scope.ServiceProvider)
        {
            OnDrawn = _ => Interlocked.Exchange(ref _rendered, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult(),
        };
        // A job that ended is not found by its key any more.
        var jobs = Get<IBackgroundJobService>();
        jobs.Changed += () => LastJob = jobs.GetJob(WorkspaceJobKeys.ContextPageKey(new Uri(Url.Uri))) ?? LastJob;

        Recorder<T> Of<T>() where T : class => (Recorder<T>)(object)Get<T>();
    }

    public static async Task<ChangesPageFixture> CreateAsync(Action<DbContextOptionsBuilder>? configureDb = null)
    {
        var warnings = new Warnings();
        // In a file: the bridge and the page read while a scan or a job writes.
        var ctx = await SyncStateTestContext.CreateAsync(isInFile: true, configureDb: configureDb, configureServices: services =>
        {
            services.AddSingleton<ILoggerProvider>(warnings);
            services.AddBranchActivity(new ConfigurationBuilder().Build());
            services.AddSingleton<TimeProvider, DaysOnRequest>();
            services.AddSingleton<IJSRuntime>(new StoringBrowser());
            services.AddScoped<NavigationManager, Navigation>();
            services.AddScoped<IToastService, ToastService>();
            services.AddScoped<WorkerNoticeService>();
            services.AddSingleton<GrayMoon.App.Services.Ui.CommandTerminalOverlayPreferenceService>();
            services.AddSingleton<GrayMoon.App.Services.Ui.LoadingOverlayUiSettingsService>();
            services.AddScoped<WorkspaceContextNavigationService>();
            services.AddScoped<IBackgroundJobService, BackgroundJobService>();
            services.AddSingleton<HostInfoCache>();
            services.AddSingleton<OperationJournal>();
            services.AddSingleton<IOperationCoordinator>(sp => sp.GetRequiredService<OperationCoordinator>());
            services.AddSingleton<IGitChangesFileOrdering, TreeGitChangesFileOrdering>();
            services.AddSingleton<MarkdownProseDiffService>();
            services.AddHttpClient();
            services.AddScoped<MarkdownImageEmbedder>();
            services.AddScoped<WorkspaceGitChangesSelectionMemory>();
            services.AddSingleton<WorkspaceGitChangesCommitMessageMemory>();
            services.AddSingleton<WorkspaceGitChangesPushAfterCommitMemory>();
            services.AddSingleton<WorkspaceGitChangesGenerateMessageOnCommitMemory>();
            services.AddSingleton<WorkspaceGitChangesCommitGeneration>();
            services.AddSingleton<IScopedServiceExecutor, ScopedServiceExecutor>();
            services.AddSingleton<WorkspaceGitChangesWriteQueue, StoringQueue>();
            services.AddScoped<GitChangesSnapshotPushHandler>();
            services.AddScoped<WorkspaceGitChangesReadService>();
            services.AddScoped(sp => Recorder<IWorkspaceGitChangesReadService>.Create(sp.GetRequiredService<WorkspaceGitChangesReadService>()).Service);
            services.AddSingleton(Recorder<IWorkspaceGitChangesOperations>.Create().Service);
            services.AddSingleton(Recorder<IGitChangesWorkerClient>.Create().Service);
            services.AddSingleton(Recorder<IGitChangesWorkspaceScanner>.Create().Service);
            services.AddSingleton(Recorder<IWorkspacePushOperations>.Create().Service);
            services.AddSingleton(Recorder<IGitChangesLineStatsRefresh>.Create().Service);
            services.AddSingleton(Recorder<IWorkspaceAiGenerationOperations>.Create().Service);
            services.AddSingleton(Recorder<IBranchHistoryCache>.Create().Service);
            services.AddSingleton(Recorder<IBranchHistoryNotifier>.Create(new BranchHistoryNotifier(NullLogger<BranchHistoryNotifier>.Instance)).Service);
            services.AddSingleton(Recorder<IHistoricalChangesReadService>.Create(new FakeHistory()).Service);
            services.AddScoped<IComponentActivator, Activator>();
            // The dialogs of the Workspace bar stay closed: what only they use is there and never called.
            var unused = typeof(WorkspaceSettingsHost).Assembly.GetTypes()
                .Where(t => t.Namespace == typeof(WorkspaceSettingsHost).Namespace || t.Namespace == typeof(CreateFeatureModal).Namespace)
                .SelectMany(t => t.GetProperties(BindingFlags.Instance | BindingFlags.NonPublic))
                .Where(p => p.IsDefined(typeof(InjectAttribute)) && !p.PropertyType.IsGenericType).Select(p => p.PropertyType).Distinct();
            foreach (var type in unused.Where(t => services.All(s => s.ServiceType != t)).ToList())
                services.AddSingleton(type, type.IsInterface ? CreateUnused(type) : RuntimeHelpers.GetUninitializedObject(type));
        });
        var fixture = new ChangesPageFixture(ctx, warnings) { Workspace = await ctx.GetSpecialContextIdAsync() };
        fixture.Operations.Answers["StageAsync"] = fixture.Operations.Answers["UnstageAsync"] = _ => Task.FromResult(new GitChangesMutationResult { Success = true });
        fixture.Operations.Answers["CommitAsync"] = _ => Task.FromResult(new GitChangesCommitResult { Success = true });
        fixture.Operations.Answers["DiscardAsync"] = _ => Task.FromResult(new GitChangesMutationResult { Success = true });
        fixture.Worker.Answers["GetDiffAsync"] = args => Task.FromResult(new GitChangesDiffResult
        {
            Success = true,
            Diff = new GitDiffDocument { Path = (string)args[4]!, Comparison = (GitDiffComparison)args[5]!, State = GitDiffContentState.Normal, OriginalContent = "before", ModifiedContent = "after" },
        });
        fixture.Browser.Answer("init", _ => true);
        fixture.Reviews.Answers["OpenStepAsync"] = fixture.Reviews.Answers["OpenSideCommitAsync"] =
            _ => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.Ok, FakeHistory.Moment()));
        fixture.Ai.Answers["GetProvidersAsync"] = _ => Task.FromResult(AiProviderMenu.Empty);
        fixture.Scanner.Answers["ScanWorkspaceAsync"] = _ => Task.FromResult(GitChangesScanOutcome.Scanned);
        return fixture;
    }

    private static object CreateUnused(Type service) => typeof(Recorder<>).MakeGenericType(service).GetMethod("Create")!.Invoke(null, [null])!;

    // ---- the checkouts

    public static GitChangeEntry Changed(string path) => new() { Path = path, IndexChange = GitChangeKind.None, WorktreeChange = GitChangeKind.Modified };
    public static GitChangeEntry Staged(string path) => new() { Path = path, IndexChange = GitChangeKind.Modified, WorktreeChange = GitChangeKind.None };

    /// <summary>What the last commit is called that a scan finds.</summary>
    public string Head { get; set; } = "head";

    /// <summary>What a status scan of the repository found, stored and reported as in the App.</summary>
    public Task ScanAsync(WorkspaceFeatureContextId? contextId = null, string branch = "feature/x", params GitChangeEntry[] files) =>
        ScanAsync(contextId, branch, Ctx.RepositoryId, Ctx.WorkspaceRepositoryId, files);

    private async Task ScanAsync(WorkspaceFeatureContextId? contextId, string branch, int repositoryId, int linkId, GitChangeEntry[] files)
    {
        await using var scope = Ctx.CreateScope();
        var context = contextId ?? Workspace;
        await scope.ServiceProvider.GetRequiredService<GitChangesSnapshotPushHandler>().HandleAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = Ctx.WorkspaceId,
            RepositoryId = repositoryId,
            RepositoryPath = await scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>().GetRepositoryPathAsync(context, linkId),
            Snapshot = new GitChangeSnapshot { Version = ++_version, BranchName = branch, HeadCommit = Rig.Sha(Head), Changes = files, ScannedAt = DateTimeOffset.UtcNow },
        }, CancellationToken.None);
    }

    /// <summary>A status read that failed, stored and reported as in the App. The files of the read before it stay.</summary>
    public async Task FailAsync(string message, string code = "Failed", WorkspaceFeatureContextId? contextId = null)
    {
        await using var scope = Ctx.CreateScope();
        await scope.ServiceProvider.GetRequiredService<GitChangesSnapshotPushHandler>().HandleFailureAsync(new GitChangesScanFailedNotification
        {
            WorkspaceId = Ctx.WorkspaceId,
            RepositoryId = Ctx.RepositoryId,
            RepositoryPath = await scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>().GetRepositoryPathAsync(contextId ?? Workspace, Ctx.WorkspaceRepositoryId),
            Version = ++_version,
            ErrorCode = code,
            ErrorMessage = message,
        }, CancellationToken.None);
    }

    /// <summary>Another repository of the Workspace, with changes in this context.</summary>
    public async Task AddRepositoryAsync(string name, WorkspaceFeatureContextId contextId, params GitChangeEntry[] files)
    {
        int repositoryId, linkId;
        await using (var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var repository = new Repository { ConnectorId = (await db.Connectors.FirstAsync()).ConnectorId, RepositoryName = name, OrgName = "acme", Visibility = "Public", CloneUrl = $"https://github.com/acme/{name}.git" };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync();
            var link = new WorkspaceRepositoryLink { WorkspaceId = Ctx.WorkspaceId, RepositoryId = repository.RepositoryId, BranchName = "feature/x", DefaultBranchName = "main", SyncStatus = RepoSyncStatus.InSync };
            db.WorkspaceRepositories.Add(link);
            await db.SaveChangesAsync();
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = contextId.Value,
                WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                WorktreePath = $@"C:\Users\test\.graymoon\test-ws\features\{name}\{name}",
                BaseCommitSha = "",
                ParentBranchName = "main",
                State = WorkspaceFeatureRepositoryState.Ready,
            });
            await db.SaveChangesAsync();
            (repositoryId, linkId) = (repository.RepositoryId, link.WorkspaceRepositoryId);
        }

        await ScanAsync(contextId, "feature/x", repositoryId, linkId, files);
    }

    /// <summary>What git says after a mutation.</summary>
    public GitChangeSnapshot Snapshot(params GitChangeEntry[] files) =>
        new() { Version = ++_version, BranchName = "feature/x", HeadCommit = Rig.Sha("head"), Changes = files, ScannedAt = DateTimeOffset.UtcNow };

    /// <summary>What the page stored after its own mutations.</summary>
    public StoringQueue Stored => (StoringQueue)Ctx.Resolve<WorkspaceGitChangesWriteQueue>();

    public async Task<WorkspaceFeatureContextId> AddFeatureAsync(string name)
    {
        await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var context = new WorkspaceFeatureContext
        {
            WorkspaceId = Ctx.WorkspaceId,
            Kind = WorkspaceFeatureContextKind.Feature,
            CreatedAt = DateTime.UtcNow,
            WorkspaceFeature = new WorkspaceFeature
            {
                WorkspaceId = Ctx.WorkspaceId, Name = name, LifecycleState = WorkspaceFeatureLifecycleState.Ready,
                BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            },
        };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = Ctx.WorkspaceRepositoryId,
            WorktreePath = $@"C:\Users\test\.graymoon\test-ws\features\{name}\graymoon-api",
            BaseCommitSha = "",
            ParentBranchName = "main",
            State = WorkspaceFeatureRepositoryState.Ready,
        });
        await db.SaveChangesAsync();
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    /// <summary>A read of the history found this many commits of the branch itself. Stored and reported as in the App.</summary>
    public async Task StoreCommitsAsync(int commits, WorkspaceFeatureContextId? contextId = null, BranchHistoryState state = BranchHistoryState.Ready)
    {
        var context = contextId ?? Workspace;
        long generation;
        await using (var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var history = await db.WorkspaceGitContextBranchHistories.FirstOrDefaultAsync(h => h.WorkspaceFeatureContextId == context.Value);
            if (history is null)
                db.WorkspaceGitContextBranchHistories.Add(history = new WorkspaceGitContextBranchHistory { WorkspaceFeatureContextId = context.Value, WorkspaceRepositoryId = Ctx.WorkspaceRepositoryId });
            (history.BranchName, history.TipSha, history.State) = ("feature/x", Rig.Sha("tip"), state);
            history.SpineCount = history.CommitCount = commits;
            generation = ++history.Generation;
            await db.SaveChangesAsync();
        }

        Ctx.Resolve<IBranchHistoryNotifier>().Publish(new BranchHistoryChange(Ctx.WorkspaceId, context.Value, Ctx.RepositoryId, generation));
    }

    /// <summary>The branch of the Workspace has another history from now on.</summary>
    public async Task RewriteHistoryAsync()
    {
        await using (var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.WorkspaceGitContextBranchHistories.Add(new WorkspaceGitContextBranchHistory
            {
                WorkspaceFeatureContextId = Workspace.Value, WorkspaceRepositoryId = Ctx.WorkspaceRepositoryId, BranchName = "feature/x", TipSha = Rig.Sha("rewritten"), Generation = 2,
            });
            await db.SaveChangesAsync();
        }

        Ctx.Resolve<IBranchHistoryNotifier>().Publish(new BranchHistoryChange(Ctx.WorkspaceId, Workspace.Value, Ctx.RepositoryId, 2));
    }

    public async Task RemoveFeatureAsync(WorkspaceFeatureContextId contextId)
    {
        await using (var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == contextId.Value).ExecuteDeleteAsync();
        Ctx.Resolve<IWorkspaceGitChangesNotifier>().Publish(Ctx.WorkspaceId, contextId.Value);
    }

    // ---- the page

    /// <summary>The folder of the App's source.</summary>
    public static string AppSource([CallerFilePath] string file = "") => Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "GrayMoon.App");

    /// <summary>The person chose the list of the working changes at an earlier visit, in every context.</summary>
    public async Task OpenListAsync()
    {
        Remember(_ => "ExplicitWorking");
        await OpenAsync();
        await WhenAsync(ShowsWorking);
    }

    /// <summary>The browser has this intent for a context. The answer is what the script returns, read into the type the page asks for.</summary>
    public void Remember(Func<int, string> intent) =>
        Browser.Answer("grayMoonActivity.host.remembered", args => new { intent = intent((int)args[1]!), lastSeen = Array.Empty<object>() });

    /// <summary>
    /// The browser keeps what the page gives it, by context, and gives it back, as activity-host.js and the storage of the page do.
    /// </summary>
    public BrowserMemory KeepInBrowser()
    {
        var memory = new BrowserMemory();
        Browser.Answer("grayMoonActivity.host.remembered", args => memory.Of((int)args[1]!));
        Browser.Answer("grayMoonActivity.host.remember", args =>
        {
            foreach (var change in JsonSerializer.SerializeToNode(args[2], new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject().Where(c => c.Value is not null))
                memory.Of((int)args[1]!)[change.Key] = change.Value!.DeepClone();
            return true;
        });
        Browser.Answer("graymoonStorageGet", args => memory.Texts.GetValueOrDefault((string)args[0]!));
        Browser.Answer("graymoonStorageSet", args => memory.Texts[(string)args[0]!] = (string?)args[1]);
        return memory;
    }

    public sealed class BrowserMemory
    {
        private readonly Dictionary<int, JsonObject> _contexts = [];
        public Dictionary<string, string?> Texts { get; } = [];
        public JsonObject Of(int contextId) => _contexts.TryGetValue(contextId, out var kept) ? kept : _contexts[contextId] = new JsonObject { ["intent"] = "Auto", ["lastSeen"] = new JsonArray() };
    }

    /// <summary>Days go by, and the map is still open.</summary>
    public void PassDays() => ((DaysOnRequest)Get<TimeProvider>()).Pass();

    /// <summary>The time of the computer, but what waits for hours or days waits for the test.</summary>
    private sealed class DaysOnRequest : TimeProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<object, Action> _waiting = new();

        public void Pass()
        {
            foreach (var act in _waiting.Values)
                act();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime < TimeSpan.FromHours(1))
                return base.CreateTimer(callback, state, dueTime, period);
            var timer = new Waiting(this);
            _waiting[timer] = () => callback(state);
            return timer;
        }

        private sealed class Waiting(DaysOnRequest owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => owner._waiting.TryRemove(this, out _);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    public Task OpenAsync(string? query = null) => Renderer.RenderAsync<Host>(new() { ["WorkspaceId"] = Ctx.WorkspaceId, ["Query"] = query });

    /// <summary>A link to the page that is open, with another <c>?q=</c>.</summary>
    public Task FollowLinkAsync(string query) => OnPageAsync(() =>
    {
        _activator.Created.OfType<Host>().Single().Follow(query);
        return Task.CompletedTask;
    });

    /// <summary>What a change of the address does: the router gives the page the new values, and keeps or replaces it as it is marked.</summary>
    public Task FollowAddressAsync(string? address = null) => OnPageAsync(() =>
    {
        if (address is not null)
            Url.NavigateTo(address);
        _activator.Created.OfType<Host>().Single().FollowAddress(Url.Uri);
        return Task.CompletedTask;
    });

    /// <summary>A choice in the selector: the page is told, then the address changes and reaches the page.</summary>
    public async Task ChooseAsync(WorkspaceFeatureContextId context, Func<Task>? before = null)
    {
        await OnPageAsync(() => Header.SelectedContextIdChanged.InvokeAsync(context));
        if (before is not null)
            await before();
        await FollowAddressAsync("/workspaces/1/changes" + (context == Workspace ? "" : $"?context={context.Value}"));
    }

    public int Pages => _activator.Created.OfType<WorkspaceGitChanges>().Count();

    /// <summary>The next question of the page itself to the database waits until the test lets it go.</summary>
    public HeldDatabase HoldDatabase()
    {
        var property = typeof(WorkspaceGitChanges).GetProperty("DbContextFactory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var held = new HeldDatabase((IDbContextFactory<AppDbContext>)property.GetValue(Page)!);
        property.SetValue(Page, held);
        _atEnd.Add(held.Release);
        return held;
    }

    /// <summary>This happens when the page itself looks for the path of a checkout, just before the path is looked up or just after.</summary>
    public void WhenThePathIsRead(Func<Task> happens, bool isAfter = false)
    {
        var property = typeof(WorkspaceGitChanges).GetProperty("PathResolver", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var real = (IWorkspaceContextPathResolver)property.GetValue(Page)!;
        var paths = Recorder<IWorkspaceContextPathResolver>.Create(real);
        paths.Answers["GetRepositoryPathAsync"] = args => ReadAsync((WorkspaceFeatureContextId)args[0]!, (int)args[1]!);
        property.SetValue(Page, paths.Service);

        async Task<string> ReadAsync(WorkspaceFeatureContextId contextId, int linkId)
        {
            if (!isAfter)
                await happens();
            var path = await real.GetRepositoryPathAsync(contextId, linkId);
            if (isAfter)
                await happens();
            return path;
        }
    }

    private readonly List<Action> _atEnd = [];

    /// <summary>An answer the test holds back. A test that fails before it gives the answer ends all the same: the end of the page cancels it.</summary>
    public TaskCompletionSource<T> Hold<T>()
    {
        var held = new TaskCompletionSource<T>();
        _atEnd.Add(() => held.TrySetCanceled());
        return held;
    }

    /// <inheritdoc cref="Hold{T}"/>
    public TaskCompletionSource Hold()
    {
        var held = new TaskCompletionSource();
        _atEnd.Add(() => held.TrySetCanceled());
        return held;
    }

    /// <summary>The page is replaced by a new one in the same circuit, as a link to the same page does.</summary>
    public Task ReplacePageAsync() => OnPageAsync(() =>
    {
        _activator.Created.OfType<Host>().Single().Replace();
        return Task.CompletedTask;
    });

    public Task OnPageAsync(Func<Task> act) => Renderer.Dispatcher.InvokeAsync(act);

    /// <summary>Only a wait for something that never comes takes this long. A busy computer does not.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    public async Task<string> WhenAsync(Func<string, bool> ready)
    {
        var html = "";
        await AfterARenderAsync(async () => ready(html = await Renderer.HtmlAsync()), () => "The page never showed what was expected:" + Environment.NewLine + html);
        return html;
    }

    /// <summary>The page got a state of the bridge like this. It is rendered after every one that it gets.</summary>
    public Task WhenKnownAsync(Func<BranchActivityStatus, bool> isSo, string what) => AfterARenderAsync(
        () => Renderer.Dispatcher.InvokeAsync(() => Field<BranchActivityStatus?>("_activityStatus") is { } status && isSo(status)), () => "The page never knew: " + what);

    /// <summary>Looks now and after each render, for what only changes with one.</summary>
    private async Task AfterARenderAsync(Func<Task<bool>> isSo, Func<string> failure)
    {
        using var end = new CancellationTokenSource(Patience);
        while (true)
        {
            var next = Volatile.Read(ref _rendered).Task; // taken before the look: a render during it counts
            if (await isSo())
                return;
            try
            {
                await next.WaitAsync(end.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException(failure() + _warnings);
            }
        }
    }

    /// <summary>The list with its commit box, or the empty body, whatever it says: "No changes", what is not known, or that it reads. Not while a scan has that place.</summary>
    public static bool ShowsWorking(string html) => html.Contains("git-changes-commit-message") || (html.Contains("git-changes-empty ") && !html.Contains(">Loading...<"));
    public static bool ShowsActivity(string html) => html.Contains("git-changes-activity") && !html.Contains("display:none\">") && !html.Contains("historical-marker");
    public static bool ShowsReview(string html) => html.Contains("historical-marker");

    /// <summary>For what no single event tells: calls that a service got, jobs, fields of the page that change without a render. So this one asks again and again.</summary>
    public async Task UntilAsync(Func<bool> isSo, string what)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (await Renderer.Dispatcher.InvokeAsync(isSo))
                return;
            await Task.Delay(10);
        }

        Assert.Fail("It did not happen: " + what + _warnings);
    }

    /// <summary>A press of the Activity button.</summary>
    public Task ToggleAsync() => Renderer.ClickLabelledAsync("Branch Activity");

    /// <summary>"Review" in the panel, or Enter on the map.</summary>
    public Task ReviewAsync(BranchActivityReview? review = null) => OnPageAsync(() => Map.OnReviewRequested.InvokeAsync(
        review ?? new BranchActivityReview { Generation = "generation", StepIndex = 0, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit }));

    public Task TypeInSearchAsync(string text) => OnPageAsync(() => Header.FilterQueryChanged.InvokeAsync(text));

    /// <summary>Calls a method of the page as a click on an element that is gone by now would.</summary>
    public Task CallAsync(string method, params object?[] args) => OnPageAsync(() =>
        typeof(WorkspaceGitChanges).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Page, args) as Task ?? Task.CompletedTask);

    public T Field<T>(string name) => (T)typeof(WorkspaceGitChanges).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Page)!;

    /// <summary>What the open bridge knows as seen last of the repository.</summary>
    public string? LastSeen
    {
        get
        {
            var session = typeof(BranchActivityBridge).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Bridge);
            var seen = (IReadOnlyDictionary<int, BranchActivityLastSeen>?)session?.GetType().GetProperty("LastSeen")!.GetValue(session);
            return seen?.GetValueOrDefault(Ctx.RepositoryId)?.Sha;
        }
    }

    /// <summary>Everything that reached a checkout and can change it.</summary>
    public List<string> Mutations
    {
        get
        {
            string[] names = ["StageAsync", "UnstageAsync", "CommitAsync", "DiscardAsync"];
            return [.. Operations.Calls.Concat(Worker.Calls).Select(c => c.Name).Where(names.Contains)];
        }
    }

    /// <summary>The job itself is asked: in a Feature its key is not the address of the page.</summary>
    public bool IsJobRunning => JobState == BackgroundJobState.Running;

    /// <summary>
    /// Whatever the page started before is over and has left its traces: this job gets the lock of the whole Workspace only when nothing else
    /// runs in it. A job is admitted before the call that starts it returns, so none can come between.
    /// </summary>
    public async Task WaitForEarlierJobsAsync()
    {
        var jobs = Get<IBackgroundJobService>();
        var hasRun = new TaskCompletionSource();
        await UntilAsync(() => !jobs.IsRunning(WorkspaceJobKeys.RepositoriesOverlayKey(Ctx.WorkspaceId)), "the jobs before");
        var probe = jobs.StartJob(WorkspaceJobKeys.RepositoriesOverlayKey(Ctx.WorkspaceId), "Nothing", (_, _) => { hasRun.SetResult(); return Task.CompletedTask; });
        Assert.True(probe.WasStarted);
        await hasRun.Task;
        await UntilAsync(() => probe.State != BackgroundJobState.Running, "its end");
    }

    /// <summary>How the last job of the page ended.</summary>
    public BackgroundJobState? JobState => LastJob?.State;
    public BackgroundJobHandle? LastJob { get; private set; }

    /// <summary>In Activity the Refresh button does not show it.</summary>
    public bool IsScanRunning => Get<IBackgroundJobService>().IsRunning(WorkspaceJobKeys.GitChangesScanKey(Ctx.WorkspaceId));

    public async ValueTask DisposeAsync()
    {
        foreach (var end in _atEnd)
            end();
        await Renderer.DisposeAsync();
        await _scope.DisposeAsync();
        await Ctx.DisposeAsync();
    }

    /// <summary>What was logged as a warning or worse, with its exception. A wait that fails has it in its message.</summary>
    private sealed class Warnings : ILoggerProvider, ILogger
    {
        private readonly List<string> _all = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            lock (_all)
                _all.Add($"{logLevel}: {formatter(state, exception)} {exception}");
        }

        public override string ToString()
        {
            lock (_all)
                return string.Concat(_all.Select(w => Environment.NewLine + w));
        }

        public void Dispose()
        {
        }
    }

    /// <summary>What the browser stores comes back as JSON, read into the type the page asks for.</summary>
    private sealed class StoringBrowser : IJSRuntime
    {
        public MapBrowser Map { get; } = new();

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier != "grayMoonActivity.host.remembered")
                return await Map.InvokeAsync<TValue>(identifier, cancellationToken, args);
            var stored = await Map.InvokeAsync<object?>(identifier, cancellationToken, args);
            return JsonSerializer.SerializeToElement(stored).Deserialize<TValue>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
    }

    public sealed class Navigation : NavigationManager
    {
        // Port 9 is closed on every machine: the page tries its hub once and goes on without it.
        public Navigation() => Initialize("http://127.0.0.1:9/", "http://127.0.0.1:9/workspaces/1/changes");
        public List<string> Visited { get; } = [];

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Uri = ToAbsoluteUri(uri).AbsoluteUri;
            Visited.Add(uri);
        }
    }

    public sealed class Host : ComponentBase
    {
        private int _key;
        private int? _context;

        [Parameter] public int WorkspaceId { get; set; }
        [Parameter] public string? Query { get; set; }

        public void FollowAddress(string uri)
        {
            var route = GrayMoon.App.Components.PageQueryRouteData.WithQueryParameters(
                new Microsoft.AspNetCore.Components.RouteData(typeof(WorkspaceGitChanges), new Dictionary<string, object?> { ["WorkspaceId"] = WorkspaceId }), uri);
            _context = (int?)route.RouteValues[nameof(WorkspaceGitChanges.ContextQuery)];
            Query = (string?)route.RouteValues[nameof(WorkspaceGitChanges.IncomingFilterQuery)];
            // Without a key the router makes a new page for every address.
            if (GrayMoon.App.Components.PageQueryRouteData.InstanceKey(route) is null)
                _key++;
            StateHasChanged();
        }

        public void Follow(string query)
        {
            Query = query;
            StateHasChanged();
        }

        public void Replace()
        {
            _key++;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<WorkspaceGitChanges>(0);
            builder.SetKey(_key);
            builder.AddAttribute(1, nameof(WorkspaceGitChanges.WorkspaceId), WorkspaceId);
            builder.AddAttribute(2, nameof(WorkspaceGitChanges.IncomingFilterQuery), Query);
            builder.AddAttribute(3, nameof(WorkspaceGitChanges.ContextQuery), _context);
            builder.CloseComponent();
        }
    }

    /// <summary>Stores at once, and says what. The page waits for <see cref="Held"/> after that, when it is set.</summary>
    public sealed class StoringQueue(IServiceScopeFactory scopes, ILogger<WorkspaceGitChangesWriteQueue> logger) : WorkspaceGitChangesWriteQueue(scopes, logger)
    {
        private readonly IServiceScopeFactory _scopes = scopes;

        public List<GitChangesSnapshotNotification> All { get; } = [];
        public Task Held { get; set; } = Task.CompletedTask;

        public override async Task EnqueueAndWaitAsync(
            GitChangesSnapshotNotification notification, CancellationToken cancellationToken = default, ListeningPoint heardAt = default)
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<GitChangesSnapshotPushHandler>().HandleAsync(notification, cancellationToken, heardAt);
            lock (All)
                All.Add(notification);
            await Held;
        }
    }

    public sealed class HeldDatabase(IDbContextFactory<AppDbContext> inner) : IDbContextFactory<AppDbContext>
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;

        public bool IsAsked => Volatile.Read(ref _asked) > 0;
        public void Release() => _released.TrySetResult();
        public void Fail() => _released.TrySetException(new IOException("database is locked"));
        public AppDbContext CreateDbContext() => inner.CreateDbContext();

        public async Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _asked) == 1)
                await _released.Task;
            return await inner.CreateDbContextAsync(cancellationToken);
        }
    }

    private sealed class Activator(IServiceProvider services) : IComponentActivator
    {
        public CreatedComponents Created { get; } = new();

        public IComponent CreateInstance(Type componentType)
        {
            var component = componentType == typeof(WorkspaceFeatureSelector) ? new Nothing()
                : componentType == typeof(Virtualize<GitChangesTreeRow>) ? new AllRows<GitChangesTreeRow>()
                : (IComponent)ActivatorUtilities.CreateInstance(services, componentType);
            Created.Add(component);
            return component;
        }
    }

    private sealed class Nothing : IComponent
    {
        public void Attach(RenderHandle renderHandle)
        {
        }

        public Task SetParametersAsync(ParameterView parameters) => Task.CompletedTask;
    }
}
