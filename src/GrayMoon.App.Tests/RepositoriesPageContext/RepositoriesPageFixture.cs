using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using GrayMoon.App.Components.Pages;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchActivity;
using GrayMoon.App.Tests.ChangesPage;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.RepositoriesPageContext;

/// <summary>
/// The Repositories page over the real database, read service, contexts and jobs. Its header, rows and dialogs are left
/// out: a test calls what they call. What changes a checkout only notes what it was asked, and a test can hold back what
/// the page reads.
/// </summary>
internal sealed class RepositoriesPageFixture : IAsyncDisposable
{
    public const int WorkspacePullRequest = 7, FeaturePullRequest = 8;

    private readonly AsyncServiceScope _scope;
    private readonly PageActivator _activator;
    private readonly List<Action> _atEnd = [];

    public SyncStateTestContext Ctx { get; }
    public ComponentTestRenderer Renderer { get; }
    public ToastService Toasts { get; }
    public Recorder<IWorkspaceRepositoryLinkListQueryService> Reads { get; }
    public Recorder<IWorkspaceFeatureContextResolver> Contexts { get; }
    public Recorder<IWorkspaceUpdateOperations> Updates { get; }
    public Recorder<IWorkspacePushOperations> Pushes { get; }
    public Recorder<IWorkspaceSyncOperations> Syncs { get; }
    public Recorder<IWorkspacePullRequestOperations> PullRequests { get; }
    public WorkspaceFeatureContextId Workspace { get; private set; }
    public WorkspaceFeatureContextId Feature { get; private set; }

    public WorkspaceRepositories Page => _activator.Created.OfType<WorkspaceRepositories>().Last();
    public T Get<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    private RepositoriesPageFixture(SyncStateTestContext ctx)
    {
        Ctx = ctx;
        _scope = ctx.CreateScope();
        Toasts = (ToastService)Get<IToastService>();
        Reads = Of<IWorkspaceRepositoryLinkListQueryService>();
        Contexts = Of<IWorkspaceFeatureContextResolver>();
        Updates = Of<IWorkspaceUpdateOperations>();
        Pushes = Of<IWorkspacePushOperations>();
        Syncs = Of<IWorkspaceSyncOperations>();
        PullRequests = Of<IWorkspacePullRequestOperations>();
        _activator = (PageActivator)Get<IComponentActivator>();
        Renderer = new ComponentTestRenderer(_scope.ServiceProvider);
    }

    public Recorder<T> Of<T>() where T : class => (Recorder<T>)(object)Get<T>();

    /// <summary>The reading of this computer's settings, which the page starts in the background when it opens.</summary>
    public OpeningReconcile Reconcile => (OpeningReconcile)Get<IWorkspaceOperationLock>();

    /// <summary>A Workspace with one repository, and a Feature in which that repository is on another branch, with another pull request.</summary>
    /// <param name="github">What answers for GitHub; without it the connector has no token, and nothing is asked.</param>
    public static async Task<RepositoriesPageFixture> CreateAsync(HttpMessageHandler? github = null)
    {
        var ctx = await SyncStateTestContext.CreateAsync(userToken: github is null ? null : "test-token", configureServices: services =>
        {
            if (github is not null)
                services.AddSingleton(new HttpClient(github));
            services.AddSingleton<IJSRuntime>(new MapBrowser());
            services.AddScoped<NavigationManager, Navigation>();
            services.AddScoped<IToastService, ToastService>();
            services.AddScoped<WorkerNoticeService>();
            services.AddScoped<MessageCornerService>();
            services.AddScoped<WorkspaceContextNavigationService>();
            services.AddScoped<IBackgroundJobService, BackgroundJobService>();
            services.AddSingleton<OperationJournal>();
            services.AddSingleton<IOperationCoordinator>(sp => sp.GetRequiredService<OperationCoordinator>());
            services.AddSingleton<IScopedServiceExecutor, ScopedServiceExecutor>();
            services.AddSingleton(sp => OpeningReconcile.Over(sp.GetRequiredService<OperationCoordinator>()));
            services.AddSingleton<WorkspaceOperationOutcomeStore>();
            services.AddSingleton<WorkerQueueStateService>();
            services.AddSingleton<AppBackgroundWorkStateService>();
            services.AddScoped<AppActivityStateService>();
            services.AddScoped<WorkspacePendingActionsService>();
            services.AddSingleton<MergePullRequestReturnToDefaultPreferenceService>();
            services.AddScoped<WorkspaceBranchHandler>();
            services.AddScoped<WorkspacePageService>();
            services.AddScoped(sp =>
            {
                var page = Recorder<IWorkspacePageService>.Create();
                page.Answers["get_WorkspaceRepository"] = _ => sp.GetRequiredService<GrayMoon.App.Repositories.WorkspaceRepository>();
                page.Answers["get_WorkspacePullRequestService"] = _ => sp.GetRequiredService<WorkspacePullRequestService>();
                return page.Service;
            });
            services.AddScoped(sp => Recorder<IWorkspaceRepositoryLinkListQueryService>.Create(sp.GetRequiredService<WorkspaceRepositoryLinkListQueryService>()).Service);
            services.AddScoped<WorkspaceFeatureContextResolver>();
            services.AddScoped(sp => Recorder<IWorkspaceFeatureContextResolver>.Create(sp.GetRequiredService<WorkspaceFeatureContextResolver>()).Service);
            services.AddSingleton(Recorder<IWorkspaceUpdateOperations>.Create().Service);
            services.AddSingleton(Recorder<IWorkspacePushOperations>.Create().Service);
            services.AddSingleton(Recorder<IWorkspaceSyncOperations>.Create().Service);
            services.AddSingleton(Recorder<IWorkspacePullRequestOperations>.Create().Service);
            services.AddSingleton(Recorder<IWorkspaceBranchOperations>.Create().Service);
            services.AddSingleton(Recorder<IWorkspaceFileOperations>.Create().Service);
            services.AddSingleton(Recorder<IWorkspacePreparationOperations>.Create().Service);
            services.AddSingleton(Recorder<IWorkspaceUpdateAndPushOperations>.Create().Service);
            services.AddSingleton(Recorder<IWorkspaceBranchOccupancyService>.Create().Service);
            services.AddScoped(sp => Recorder<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>.Create(
                ActivatorUtilities.CreateInstance<GrayMoon.App.Services.WorkspaceManifest.WorkspaceManifestService>(sp)).Service);
            services.AddScoped<IComponentActivator, PageActivator>();
            // What a test does not need is there and says nothing.
            AddWhatIsMissing(services, typeof(WorkspaceRepositories));
        });
        await ctx.UseDotNetDependencyProfileAsync();
        var fixture = new RepositoriesPageFixture(ctx) { Workspace = await ctx.GetSpecialContextIdAsync() };
        fixture.Feature = await AddFeatureAsync(ctx, "other");
        await fixture.SeedPullRequestsAsync();
        // The page asks for pull requests less often then; a test calls that by itself.
        fixture.Get<AppActivityStateService>().SetState(AppActivityState.Hidden);
        fixture.Updates.Answers["GetUpdatePlanAsync"] = _ => Task.FromResult<(IReadOnlyList<SyncDependenciesRepoPayload>, bool)>(
            ([new SyncDependenciesRepoPayload(ctx.RepositoryId, "graymoon-api", 0, [])], false));
        fixture.Reads.Answers["GetHeaderStateAsync"] = args => fixture.HeaderAsync(args);
        fixture.Syncs.Answers["AnalyzeReturnToDefaultAsync"] = _ => Task.FromResult(new ReturnToDefaultPlan(ctx.WorkspaceId,
            [new ReturnToDefaultRepositoryPlan(ctx.RepositoryId, "graymoon-api", "feature/x", "main", false, false, 0, true, null, null, true, true, false, null)],
            true, true, false, [], false, false, null));
        fixture.Syncs.Answers["PullAsync"] = fixture.Syncs.Answers["PullLevelAsync"] = fixture.Syncs.Answers["QuickFetchAsync"] =
            fixture.Syncs.Answers["ExecuteReturnToDefaultAsync"] = fixture.Syncs.Answers["UndoPushAsync"] = _ => Task.FromResult(new OperationResult(true));
        fixture.Pushes.Answers["PushAsync"] = fixture.Pushes.Answers["PushSingleAsync"] = _ => Task.FromResult(new OperationResult(true));
        fixture.Pushes.Answers["GetPlanAsync"] = _ => Task.FromResult(new WorkspacePushPlan(new HashSet<int> { ctx.RepositoryId }, new HashSet<string>(), true));
        return fixture;
    }

    internal static void AddWhatIsMissing(IServiceCollection services, Type page)
    {
        foreach (var type in page.GetProperties(BindingFlags.Instance | BindingFlags.NonPublic)
                     .Where(p => p.IsDefined(typeof(InjectAttribute)) && !p.PropertyType.IsGenericType).Select(p => p.PropertyType)
                     .Where(t => services.All(s => s.ServiceType != t)).ToList())
            services.AddSingleton(type, type.IsInterface
                ? typeof(Recorder<>).MakeGenericType(type).GetMethod("Create")!.Invoke(null, [null])!
                : RuntimeHelpers.GetUninitializedObject(type));
    }

    private async Task<WorkspaceRepositoryHeaderStateDto> HeaderAsync(object?[] args) =>
        await Reads.Inner!.GetHeaderStateAsync((int)args[0]!, (WorkspaceFeatureContextId?)args[1], (bool)args[2]!, (GrayMoon.Application.Workspaces.WorkspaceCapabilities?)args[3], (CancellationToken)args[4]!)
            with { LowestLevelNeedingWork = 0 };

    internal static async Task<WorkspaceFeatureContextId> AddFeatureAsync(SyncStateTestContext ctx, string name)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var context = new WorkspaceFeatureContext
        {
            WorkspaceId = ctx.WorkspaceId,
            Kind = WorkspaceFeatureContextKind.Feature,
            CreatedAt = DateTime.UtcNow,
            WorkspaceFeature = new WorkspaceFeature
            {
                WorkspaceId = ctx.WorkspaceId, Name = name, LifecycleState = WorkspaceFeatureLifecycleState.Ready,
                BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            },
        };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            WorktreePath = $@"C:\Users\test\.graymoon\test-ws\features\{name}\graymoon-api",
            BaseCommitSha = "",
            ParentBranchName = "main",
            State = WorkspaceFeatureRepositoryState.Ready,
        });
        db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            BranchName = name,
            HeadCommit = new string('f', 40),
            GitVersion = "9.9.9",
            OutgoingCommits = 1,
            IncomingCommits = 1,
            DefaultBranchAheadCommits = 1,
            BranchHasUpstream = true,
            SyncStatus = RepoSyncStatus.InSync,
        });
        await db.SaveChangesAsync();
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    private async Task SeedPullRequestsAsync()
    {
        await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        db.Set<WorkspaceRepositoryPullRequest>().Add(new WorkspaceRepositoryPullRequest
        {
            WorkspaceRepositoryId = Ctx.WorkspaceRepositoryId, PullRequestNumber = WorkspacePullRequest, State = "open", Mergeable = true, HtmlUrl = "https://github.com/acme/graymoon-api/pull/7", LastCheckedAt = DateTime.UtcNow,
        });
        db.Set<WorkspaceRepositoryContextPullRequest>().Add(new WorkspaceRepositoryContextPullRequest
        {
            WorkspaceFeatureContextId = Feature.Value, WorkspaceRepositoryId = Ctx.WorkspaceRepositoryId, PullRequestNumber = FeaturePullRequest, State = "open", Mergeable = true, HtmlUrl = "https://github.com/acme/graymoon-api/pull/8", LastCheckedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>A checkout in a terminal, already stored.</summary>
    public async Task CheckOutInWorkspaceAsync(string branch)
    {
        await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.WorkspaceRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.BranchName, branch));
    }

    public List<string> CornerTexts => Get<MessageCornerService>().Results.Select(r => r.Title + " " + string.Join(" ", r.Lines.Select(l => $"{l.Name}: {l.Detail}"))).ToList();

    /// <summary>The Workspace's pull request is gone: its branch can get a new one.</summary>
    public async Task WithoutWorkspacePullRequestAsync()
    {
        await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.Set<WorkspaceRepositoryPullRequest>().ExecuteDeleteAsync();
        await db.WorkspaceRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.DefaultBranchAheadCommits, 2));
    }

    public async Task RemoveFeatureAsync()
    {
        await using var db = await Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeatureContextId == Feature.Value).ExecuteDeleteAsync();
    }

    /// <summary>The reconcile of the page that is opened next runs until the test lets it go.</summary>
    public HeldAnswer HoldReconcile()
    {
        var held = Reconcile.Held = new HeldAnswer();
        _atEnd.Add(held.Release);
        return held;
    }

    // ---- the page

    /// <summary>Opens the page and waits for its grid and for its reconcile: while that runs, the page starts nothing a test clicks.</summary>
    public async Task OpenAsync(WorkspaceFeatureContextId? context = null)
    {
        var before = Reconcile.Asked.Count;
        await Renderer.RenderAsync<Host>(new() { ["WorkspaceId"] = Ctx.WorkspaceId, ["Context"] = context?.Value });
        await UntilAsync(() => Field<bool>("hasLoadedOnce") && !Field<bool>("isInitialLoading"), "the grid is loaded");
        await UntilAsync(() => Reconcile.Asked.Count > before, "the settings of this computer are read");
        await Task.WhenAll(Reconcile.Asked);
    }

    /// <summary>What the selector does.</summary>
    public Task SelectAsync(WorkspaceFeatureContextId context) => CallAsync("OnSelectedContextChangedAsync", context);

    /// <summary>What Back does: the address changes, and the page follows it.</summary>
    public Task FollowAsync(WorkspaceFeatureContextId? context) => OnPageAsync(() =>
    {
        _activator.Created.OfType<Host>().Single().Follow(context?.Value);
        return Task.CompletedTask;
    });

    public Task LeaveAsync() => OnPageAsync(() =>
    {
        _activator.Created.OfType<Host>().Single().Leave();
        return Task.CompletedTask;
    });

    /// <summary>What the page gave a component of the App that is left out here.</summary>
    public T Given<T>(Type component, string parameter) => (T)_activator.Created.OfType<Nothing>().Last(c => c.InPlaceOf == component).Parameters[parameter]!;

    public Task OnPageAsync(Func<Task> act) => Renderer.Dispatcher.InvokeAsync(act);

    /// <summary>Calls a method of the page as its header, a row or a dialog does.</summary>
    public Task CallAsync(string method, params object?[] args) => OnPageAsync(() => Start(method, args));

    private Task Start(string method, object?[] args)
    {
        var called = typeof(WorkspaceRepositories).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Single(m => m.Name == method);
        var all = called.GetParameters().Select((p, i) => i < args.Length ? args[i] : p.HasDefaultValue ? (p.DefaultValue is null && p.ParameterType == typeof(CancellationToken) ? default(CancellationToken) : p.DefaultValue) : throw new ArgumentException(p.Name)).ToArray();
        return called.Invoke(Page, all) as Task ?? Task.CompletedTask;
    }

    public T Field<T>(string name) => (T)typeof(WorkspaceRepositories).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Page)!;

    /// <summary>The names of the dialogs that are open.</summary>
    public List<string> Dialogs => typeof(WorkspaceRepositories).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
        .Where(f => f.Name.EndsWith("Modal", StringComparison.Ordinal) && f.FieldType.GetProperty("IsVisible")?.GetValue(f.GetValue(Page)) is true)
        .Select(f => f.Name).ToList();

    /// <summary>Shows a dialog as its opener does, with nothing in it: what matters is that it is open.</summary>
    public Task ShowDialogAsync(string name) => OnPageAsync(() =>
    {
        var dialog = Field<object>(name);
        dialog.GetType().GetProperty("IsVisible")!.SetValue(dialog, true);
        return Task.CompletedTask;
    });

    /// <summary>The branch of the repository's row; null while no row is loaded.</summary>
    public string? Branch => Field<Dictionary<int, WorkspaceRepositoryLink>>("_linkByRepoId").GetValueOrDefault(Ctx.RepositoryId)?.BranchName;

    /// <summary>The errors a person sees: above the grid, at the level and at the repository.</summary>
    public string Errors => string.Join("|", new object?[]
    {
        typeof(WorkspaceRepositories).GetProperty("PageErrorText", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Page),
        Of("GetLevelError", [null]), Of("GetRepositoryError", [Ctx.RepositoryId]),
    }.Where(e => e is not null));

    private object? Of(string method, object?[] args) => typeof(WorkspaceRepositories).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Page, args);

    public WorkspaceFeatureContextId? Selected => Field<WorkspaceFeatureContextId?>("_selectedContextId");

    public async Task UntilIdleAsync()
    {
        await UntilAsync(() => !Get<IBackgroundJobService>().IsRunning($"/workspaces/{Ctx.WorkspaceId}"), "the job ended");
        // The question can stand in the queue of the page before the last words of the job. After one more turn they are said.
        await OnPageAsync(() => Task.CompletedTask);
    }

    public async Task UntilAsync(Func<bool> isSo, string what)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (await Renderer.Dispatcher.InvokeAsync(isSo))
                return;
            await Task.Delay(10);
        }

        Assert.Fail("It did not happen: " + what);
    }

    /// <summary>The next answer of a service waits until the test lets it go. What it says is read before the wait, as an answer that is on its way.</summary>
    public HeldAnswer HoldNext<T>(Recorder<T> service, string method) where T : class
    {
        var held = Hold(service, method);
        _atEnd.Add(held.Release);
        return held;
    }

    internal static HeldAnswer Hold<T>(Recorder<T> service, string method) where T : class
    {
        var held = new HeldAnswer();
        var before = service.Answers.GetValueOrDefault(method);
        var real = typeof(T).GetMethods().Single(m => m.Name == method);
        service.Answers[method] = args =>
        {
            var answer = before is not null ? before(args) : real.Invoke(service.Inner, args);
            return held.Take() ? AfterAsync((dynamic)answer!, held) : answer;
        };
        return held;
    }

    private static async Task<TAnswer> AfterAsync<TAnswer>(Task<TAnswer> answer, HeldAnswer held)
    {
        var said = await answer;
        await held.Released;
        return said;
    }

    /// <summary>Everything that would change a checkout or a pull request: what, and in which context (null: the call names none).</summary>
    public List<(string What, WorkspaceFeatureContextId? Context)> Mutations
    {
        get
        {
            string[] reads = ["GetUpdatePlanAsync", "GetPlanAsync", "AnalyzeReturnToDefaultAsync", "GetCommonBranchesAsync", "GetMergeMethodsAsync", "GetRepositoryIdsNeedingPushAsync"];
            object[] services = [Updates, Pushes, Syncs, PullRequests, Of<IWorkspaceBranchOperations>(), Of<IWorkspaceFileOperations>(), Of<IWorkspacePreparationOperations>(), Of<IWorkspaceUpdateAndPushOperations>()];
            var calls = services.SelectMany(s => ((List<(string Name, object?[] Args)>)s.GetType().GetProperty("Calls")!.GetValue(s)!).ToList())
                .Where(c => !reads.Contains(c.Name))
                .Select(c => (c.Name, c.Args.OfType<WorkspaceFeatureContextId?>().FirstOrDefault() ?? c.Args.OfType<UpdateAndPushCommand>().FirstOrDefault()?.ContextId));
            var worker = Ctx.WorkerBridge.Calls.ToList().Where(c => c.Command is "CreateBranch" or "CheckoutBranch" or "FetchRepository")
                .Select(c => (c.Command, (WorkspaceFeatureContextId?)(JsonSerializer.Serialize(c.Args).Contains("features") ? Feature : Workspace)));
            return [.. calls, .. worker];
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var end in _atEnd)
            end();
        await Renderer.DisposeAsync();
        await _scope.DisposeAsync();
        await Ctx.DisposeAsync();
    }

    /// <summary>
    /// The real lock of the Workspace. It notes when the reconcile of an opened page has ended, and can hold it: while it
    /// runs the whole Workspace is locked, and the page starts nothing.
    /// </summary>
    public class OpeningReconcile : DispatchProxy
    {
        private readonly List<Task> _asked = [];
        private IWorkspaceOperationLock _real = null!;

        public HeldAnswer? Held { get; set; }

        /// <summary>One for each reconcile that was asked for; complete when it has ended and the lock is free, or when it was refused.</summary>
        public IReadOnlyList<Task> Asked
        {
            get
            {
                lock (_asked)
                    return [.. _asked];
            }
        }

        public bool IsLocked(int workspaceId) => _real.IsWorkspaceStructurallyBusy(workspaceId);

        public static IWorkspaceOperationLock Over(IWorkspaceOperationLock real)
        {
            var proxy = DispatchProxy.Create<IWorkspaceOperationLock, OpeningReconcile>();
            ((OpeningReconcile)(object)proxy)._real = real;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var isReconcile = args is [_, "local-settings-reconcile", ..];
            if (isReconcile && Held is { } held)
            {
                var work = (Func<IWorkspaceLockedOperation, CancellationToken, Task>)args![4]!;
                args[4] = (Func<IWorkspaceLockedOperation, CancellationToken, Task>)(async (operation, ct) =>
                {
                    held.Take();
                    await held.Released;
                    await work(operation, ct);
                });
            }

            var answer = method!.Invoke(_real, BindingFlags.DoNotWrapExceptions, null, args, null);
            if (isReconcile)
                lock (_asked)
                    _asked.Add(answer is true ? ((IWorkspaceLockedOperation)args![5]!).WhenCompleted : Task.CompletedTask);
            return answer;
        }
    }

    public sealed class HeldAnswer
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;

        public bool IsAsked => Volatile.Read(ref _asked) > 0;
        public Task Released => _released.Task;
        public void Release() => _released.TrySetResult();
        public bool Take() => Interlocked.Increment(ref _asked) == 1;
    }

    public sealed class Navigation : NavigationManager
    {
        // Port 9 is closed on every machine: the page tries its hub once and goes on without it.
        public Navigation() => Initialize("http://127.0.0.1:9/", "http://127.0.0.1:9/workspaces/1");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
    }

    public sealed class Host : ComponentBase
    {
        private bool _isLeft;

        [Parameter] public int WorkspaceId { get; set; }
        [Parameter] public int? Context { get; set; }

        public void Follow(int? context)
        {
            Context = context;
            StateHasChanged();
        }

        public void Leave()
        {
            _isLeft = true;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            if (_isLeft)
                return;
            builder.OpenComponent<WorkspaceRepositories>(0);
            builder.AddAttribute(1, nameof(WorkspaceRepositories.WorkspaceId), WorkspaceId);
            builder.AddAttribute(2, nameof(WorkspaceRepositories.ContextQuery), Context);
            builder.CloseComponent();
        }
    }

    /// <summary>The page is real, the components of the App on it are left out.</summary>
    internal sealed class PageActivator(IServiceProvider services, Type page) : IComponentActivator
    {
        public PageActivator(IServiceProvider services) : this(services, typeof(WorkspaceRepositories))
        {
        }

        public List<IComponent> Created { get; } = [];

        public IComponent CreateInstance(Type componentType)
        {
            var isLeftOut = componentType.Assembly == page.Assembly && componentType != page && componentType != typeof(GrayMoon.App.Components.Shared.Callout) && !componentType.IsAssignableTo(typeof(GrayMoon.App.Components.GitChanges.ScriptViewer));
            var component = isLeftOut ? new Nothing(componentType) : (IComponent)ActivatorUtilities.CreateInstance(services, componentType);
            Created.Add(component);
            return component;
        }
    }

    private sealed class Nothing(Type inPlaceOf) : IComponent
    {
        public Type InPlaceOf => inPlaceOf;
        public IReadOnlyDictionary<string, object?> Parameters { get; private set; } = new Dictionary<string, object?>();

        public void Attach(RenderHandle renderHandle)
        {
        }

        public Task SetParametersAsync(ParameterView parameters)
        {
            Parameters = parameters.ToDictionary()!;
            return Task.CompletedTask;
        }
    }
}
