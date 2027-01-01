using System.Reflection;
using GrayMoon.App.Components.Shared;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Queries;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Ui;

using RepositoriesPage = GrayMoon.App.Components.Pages.Repositories;

/// <summary>
/// Issue 619: leaving Repositories while Fetch runs disposed the page, and the canceled fetch then started a
/// grid query on the disposed loader. The <see cref="ObjectDisposedException"/> left the click handler and
/// ended the circuit. The search box's script release then failed the same way during the teardown.
/// </summary>
public sealed class LeavingPageDuringLoadTests
{
    [Fact]
    public async Task Leaving_Repositories_while_Fetch_runs_stops_the_fetch_without_an_error()
    {
        var github = new BlockingGitHubHandler();
        await using var ctx = await SyncStateTestContext.CreateAsync(userToken: "token");
        await using var scope = ctx.CreateScope();
        var fetchService = new GitHubRepositoryService(
            scope.ServiceProvider.GetRequiredService<ConnectorRepository>(),
            scope.ServiceProvider.GetRequiredService<GitHubRepositoryRepository>(),
            new GitHubService(
                new HttpClient(github),
                new ConfigurationBuilder().Build(),
                new GitHubRateLimitTracker(),
                new GitHubETagCache(),
                new FakeGitHubApiUsageRecorder(),
                NullLogger<GitHubService>.Instance),
            Options.Create(new WorkspaceOptions()),
            NullLogger<GitHubRepositoryService>.Instance);
        var listQuery = new EmptyRepositoryList();

        var services = PageServices();
        services.AddSingleton(fetchService);
        services.AddSingleton<IRepositoryListQueryService>(listQuery);
        await using var provider = services.BuildServiceProvider();
        using var renderer = new TestRenderer(provider);

        var page = (RepositoriesPage)await renderer.RenderNewRootAsync(typeof(RepositoriesPage));
        Task fetch = null!;
        await renderer.Dispatcher.InvokeAsync(() => { fetch = InvokePrivate(page, "ReloadRepositoriesAsync"); });
        await github.Requested.WaitAsync(TimeSpan.FromSeconds(10));
        var queriesBeforeLeaving = listQuery.Queries;

        // Navigating away disposes the page while the fetch still waits for GitHub.
        await renderer.Dispatcher.InvokeAsync(() => page.DisposeAsync().AsTask());

        await fetch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(github.WasCanceled);
        Assert.Equal(queriesBeforeLeaving, listQuery.Queries);
        Assert.Empty(renderer.Errors);
    }

    [Fact]
    public async Task Leaving_Repositories_before_its_first_load_starts_no_query()
    {
        var services = PageServices();
        var listQuery = new EmptyRepositoryList();
        services.AddSingleton(new GitHubRepositoryService(null!, null!, null!, Options.Create(new WorkspaceOptions()), NullLogger<GitHubRepositoryService>.Instance));
        services.AddSingleton<IRepositoryListQueryService>(listQuery);
        await using var provider = services.BuildServiceProvider();
        using var renderer = new TestRenderer(provider);
        var page = (RepositoriesPage)await renderer.RenderNewRootAsync(typeof(RepositoriesPage));
        var queriesBeforeLeaving = listQuery.Queries;
        await renderer.Dispatcher.InvokeAsync(() => page.DisposeAsync().AsTask());

        await renderer.Dispatcher.InvokeAsync(() => InvokePrivate(page, "ResetAndLoadFromTopAsync"));

        Assert.Equal(queriesBeforeLeaving, listQuery.Queries);
        Assert.Empty(renderer.Errors);
    }

    [Fact]
    public async Task The_search_box_releases_its_script_quietly_when_the_circuit_cancels_the_call()
    {
        var script = new FakeScript { ReleaseFailure = new TaskCanceledException("A task was canceled.") };
        var services = new ServiceCollection();
        services.AddSingleton<IJSRuntime>(script);
        await using var provider = services.BuildServiceProvider();
        using var renderer = new TestRenderer(provider);
        var box = (FilterSearchInput)await renderer.RenderNewRootAsync(typeof(FilterSearchInput));
        Assert.True(script.Attached);

        await renderer.Dispatcher.InvokeAsync(() => box.DisposeAsync().AsTask());

        Assert.True(script.ReleaseAttempted);
        Assert.Empty(renderer.Errors);
    }

    private static ServiceCollection PageServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(new FakeScript());
        services.AddSingleton<MessageCornerService>();
        services.AddSingleton(new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), new FakeWorkerBridge { IsWorkerConnected = true }));
        services.AddSingleton<MatrixOverlayPreferenceService>();
        services.AddSingleton<CommandTerminalOverlayPreferenceService>();
        services.AddSingleton<LoadingOverlayUiSettingsService>();
        services.AddSingleton<WorkerQueueStateService>();
        services.AddSingleton<OverlayCommandTerminalService>();
        services.AddSingleton(TimeProvider.System);
        return services;
    }

    private static Task InvokePrivate(object target, string method) =>
        (Task)target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, null)!;

    /// <summary>GitHub that never answers the repository list until the request is canceled.</summary>
    private sealed class BlockingGitHubHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Requested => _requested.Task;

        public bool WasCanceled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requested.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                WasCanceled = true;
                throw;
            }

            throw new InvalidOperationException("Unreachable.");
        }
    }

    /// <summary>An empty catalog that counts the grid queries the page starts.</summary>
    private sealed class EmptyRepositoryList : IRepositoryListQueryService
    {
        private int _queries;

        public int Queries => Volatile.Read(ref _queries);

        public Task<bool> AnyAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<int> CountAsync(RepositoryListFilter filter, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _queries);
            return Task.FromResult(0);
        }

        public Task<RepositoryListPageResult> GetPageAsync(RepositoryListRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<int>> GetMatchingIdsAsync(RepositoryListFilter filter, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<int>>([]);

        public Task<IReadOnlyList<RepositoryListItemDto>> GetByIdsAsync(IReadOnlyList<int> repositoryIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RepositoryListItemDto>>([]);

        public Task<IReadOnlyList<int>> FilterExistingIdsAsync(IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<int>>([]);

        public Task<IReadOnlyDictionary<string, int>> GetIdsByCloneUrlsAsync(IReadOnlyList<string> cloneUrls, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());
    }

    /// <summary>The browser side: every call succeeds with a default answer; the search box gets a script object.</summary>
    private sealed class FakeScript : IJSRuntime, IJSObjectReference
    {
        public Exception? ReleaseFailure { get; init; }

        public bool Attached { get; private set; }

        public bool ReleaseAttempted { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "grayMoonFilterSearch.attach")
            {
                Attached = true;
                return ValueTask.FromResult((TValue)(object)this);
            }

            if (identifier == "dispose")
            {
                ReleaseAttempted = true;
                if (ReleaseFailure is not null)
                    return ValueTask.FromException<TValue>(ReleaseFailure);
            }

            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A renderer that runs the component life cycle (including after-render) and records every
    /// exception the framework would report as an unhandled circuit error.</summary>
    private sealed class TestRenderer(IServiceProvider services) : Renderer(services, NullLoggerFactory.Instance)
    {
        private readonly List<Exception> _errors = [];

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public IReadOnlyList<Exception> Errors
        {
            get
            {
                lock (_errors)
                    return _errors.ToList();
            }
        }

        public async Task<IComponent> RenderNewRootAsync(Type componentType)
        {
            IComponent component = null!;
            await Dispatcher.InvokeAsync(async () =>
            {
                component = InstantiateComponent(componentType);
                var id = AssignRootComponentId(component);
                await RenderRootComponentAsync(id, ParameterView.Empty);
            });
            return component;
        }

        // The page declares the interactive server render mode; here it runs in this renderer as it would in a circuit.
        protected override IComponent ResolveComponentForRenderMode(
            Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) =>
            componentActivator.CreateInstance(componentType);

        protected override void HandleException(Exception exception)
        {
            lock (_errors)
                _errors.Add(exception);
        }

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
    }
}
