using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The browser of a view: answers what a test says and keeps what it was asked.</summary>
internal sealed class MapBrowser : IJSRuntime, IJSObjectReference
{
    private readonly Dictionary<string, Func<object?[], object?>> _answers = [];

    public List<(string Name, object?[] Args)> Calls { get; } = [];

    /// <summary>The calls without a token of their own: Blazor gives those up after a minute.</summary>
    public List<string> Limited { get; } = [];

    /// <summary>What the calls of a name throw.</summary>
    public Dictionary<string, Exception> Failures { get; } = [];

    /// <summary>The map is mounted only after this, when it is set.</summary>
    public TaskCompletionSource? HeldMount { get; set; }

    /// <summary>What an answer waits for, by the name of the question.</summary>
    public Func<string, Task>? Wait { get; set; }

    public MapBrowser Answer(string name, Func<object?[], object?> answer)
    {
        _answers[name] = answer;
        return this;
    }

    /// <summary>The calls of the map as text, those of other scripts left out.</summary>
    public List<string> Commands
    {
        get
        {
            lock (Calls)
                return Calls.Where(c => c.Name != "import" && c.Name != "grayMoonActivity.host.mount").Select(c => $"{c.Name}({string.Join(", ", c.Args.Select(a => JsonSerializer.Serialize(a)))})").ToList();
        }
    }

    public int Count(string name)
    {
        lock (Calls)
            return Calls.Count(c => c.Name == name);
    }

    public void Forget()
    {
        lock (Calls)
            Calls.Clear();
    }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
    {
        lock (Calls)
            Limited.Add(identifier);
        return InvokeAsync<TValue>(identifier, default, args);
    }

    public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        lock (Calls)
            Calls.Add((identifier, args ?? []));
        if (identifier == "grayMoonActivity.host.mount" && HeldMount is { } held)
            await held.Task;
        if (Wait is { } wait)
            await wait(identifier);
        if (Failures.TryGetValue(identifier, out var failure))
            throw failure;
        if (_answers.TryGetValue(identifier, out var answer))
            return (TValue)answer(args ?? [])!;
        return typeof(TValue) == typeof(IJSObjectReference) ? (TValue)(object)this : default!;
    }

    /// <summary>How many scripts were given back.</summary>
    public int Ended { get; private set; }

    public ValueTask DisposeAsync()
    {
        Ended++;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Answers what a test says about symbols, and can hold an answer back.</summary>
internal sealed class FakeSymbols : ICodeSymbolWorkerClient
{
    public List<string> Asked { get; } = [];
    public CodeSymbolResult File { get; set; } = new(CodeSymbolAvailability.NotIndexed);
    public CodeSymbolResult Other { get; set; } = new(CodeSymbolAvailability.NotIndexed);
    public TaskCompletionSource? Held { get; set; }
    public Exception? Failure { get; set; }
    public bool IgnoresCancellation { get; set; }
    public int Cancelled { get; private set; }

    private async Task<CodeSymbolResult> AnswerAsync(string question, CodeSymbolResult result, CancellationToken cancellationToken)
    {
        Asked.Add(question);
        try
        {
            if (Held is { } held)
                await held.Task.WaitAsync(IgnoresCancellation ? CancellationToken.None : cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Cancelled++;
            throw;
        }

        return Failure is null ? result : throw Failure;
    }

    public Task<CodeSymbolResult> SearchAsync(WorkspaceFeatureContextId contextId, string text, CancellationToken cancellationToken) => AnswerAsync("search " + text, Other, cancellationToken);
    public Task<CodeSymbolResult> GetFileSymbolsAsync(WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string? sha, CancellationToken cancellationToken) => AnswerAsync($"file {repositoryName} {filePath} {sha}", File, cancellationToken);
    public Task<CodeSymbolResult> GetCallersAsync(WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string symbol, CancellationToken cancellationToken) => AnswerAsync("callers " + symbol, Other, cancellationToken);
    public Task<CodeSymbolResult> GetCalleesAsync(WorkspaceFeatureContextId contextId, string repositoryName, string filePath, string symbol, CancellationToken cancellationToken) => AnswerAsync("callees " + symbol, Other, cancellationToken);
}

/// <summary>The real cache, whose refresh a test can hold.</summary>
internal sealed class HeldCache(IBranchHistoryCache cache) : IBranchHistoryCache
{
    public TaskCompletionSource? Held { get; set; }

    public Task EnsureWatchedAsync(WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default) =>
        cache.EnsureWatchedAsync(contextId, firstRepositoryIds, cancellationToken);

    public async Task RequestRefreshAsync(WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? repositoryIds = null, CancellationToken cancellationToken = default)
    {
        if (Held is { } held)
            await held.Task;
        await cache.RequestRefreshAsync(contextId, repositoryIds, cancellationToken);
    }
}

/// <summary>Creates components as Blazor does and keeps them, for what only a browser can raise.</summary>
internal sealed class KeepingActivator(IServiceProvider services) : IComponentActivator
{
    public List<IComponent> Created { get; } = [];

    public IComponent CreateInstance(Type componentType)
    {
        var component = (IComponent)ActivatorUtilities.CreateInstance(services, componentType);
        Created.Add(component);
        return component;
    }
}

/// <summary>A component of the view over the real bridge and database, with a browser and a CodeGraph that answer what the test says.</summary>
internal sealed class MapFixture : IAsyncDisposable
{
    private ServiceProvider _services = null!;

    public required Rig Rig { get; init; }
    public MapBrowser Browser { get; } = new();
    public FakeSymbols Symbols { get; } = new();
    public KeepingActivator Components { get; private set; } = null!;
    public ComponentTestRenderer Page { get; private set; } = null!;
    public HeldCache Cache { get; private set; } = null!;
    public BranchActivityBridge Bridge { get; private set; } = null!;
    public BranchActivityScript Script { get; private set; } = null!;
    public WorkerNoticeService Notice { get; private set; } = null!;
    /// <summary>The time of the components. That of the bridge is the one of the rig.</summary>
    public ManualClock Clock { get; } = new();
    public CapturingLogger<BranchActivityView> Log { get; } = new();

    public static async Task<MapFixture> CreateAsync()
    {
        var fixture = new MapFixture { Rig = await Rig.CreateAsync() };
        var context = fixture.Rig.Ctx;
        fixture.Bridge = ActivatorUtilities.CreateInstance<BranchActivityBridge>(context.Resolve<IServiceProvider>(), fixture.Cache = new HeldCache(fixture.Rig.Cache));
        fixture._services = new ServiceCollection().AddLogging()
            .AddSingleton<IJSRuntime>(fixture.Browser)
            .AddSingleton<ICodeSymbolWorkerClient>(fixture.Symbols)
            .AddSingleton<ILogger<BranchActivityView>>(fixture.Log)
            .AddSingleton(fixture.Bridge)
            .AddSingleton<TimeProvider>(fixture.Clock)
            .AddSingleton(fixture.Notice = new WorkerNoticeService(context.Resolve<WorkerConnectionTracker>(), context.WorkerBridge))
            .AddSingleton<IComponentActivator>(sp => fixture.Components = new KeepingActivator(sp))
            .BuildServiceProvider();
        fixture.Page = new ComponentTestRenderer(fixture._services);
        fixture.Script = new BranchActivityScript(fixture.Browser, fixture.Log);
        return fixture;
    }

    public BranchActivityView View => Components.Created.OfType<BranchActivityView>().Single();

    public Task OnPageAsync(Func<Task> act) => Page.Dispatcher.InvokeAsync(act);

    public async Task<string> ReportAsync(BranchActivityReport report, int number = 0)
    {
        await OnPageAsync(() => View.OnReport(number, report));
        return await Page.HtmlAsync();
    }

    /// <summary>Clicks the one button that a person reads as <paramref name="label"/>. The renderer compares the text as it was written, with its icon and line breaks.</summary>
    public async Task ClickAsync(string label)
    {
        var texts = Regex.Matches(await Page.HtmlAsync(), "<button\\b[^>]*>(.*?)</button>", RegexOptions.Singleline).Select(m => Regex.Replace(m.Groups[1].Value, "<(?!/?i\\b)[^>]*>", "").Trim());
        await Page.ClickAsync(Assert.Single(texts, text => Regex.Replace(Regex.Replace(text, "<[^>]*>", ""), "\\s+", " ").Trim() == label));
    }

    /// <summary>The components have what they do after this time behind them.</summary>
    public async Task PassAsync(TimeSpan time)
    {
        await OnPageAsync(() => { Clock.Advance(time); return Task.CompletedTask; });
        await OnPageAsync(() => Task.CompletedTask);
    }

    /// <summary>Lets the bridge read, until something is so.</summary>
    public async Task UntilAsync(Func<bool> isSo)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!isSo())
        {
            Assert.True(DateTime.UtcNow < deadline, "It did not happen. The browser was asked: " + string.Join("; ", Browser.Commands));
            if (Bridge.IsReading && Rig.Clock.NextTimerDelay <= BranchActivityBridge.CollectTime)
                Rig.Clock.Advance(BranchActivityBridge.CollectTime);
            await Task.Delay(1);
        }
    }

    /// <summary>
    /// As <see cref="UntilAsync"/>, for what an update of the bridge brings. It counts no time: as long as the bridge reads or tells, it can still come, however
    /// long the threads of a busy computer let that wait. When the bridge is done and it is not so, it never will be.
    /// The end after minutes is only against a hang.
    /// </summary>
    public async Task UntilToldAsync(Func<bool> isSo)
    {
        var hangs = DateTime.UtcNow.AddMinutes(5);
        while (!isSo())
        {
            Assert.True((Bridge.IsBusy && DateTime.UtcNow < hangs) || isSo(), "The bridge is done or hangs, and it did not happen. The browser was asked: " + string.Join("; ", Browser.Commands));
            if (Bridge.IsReading && Rig.Clock.NextTimerDelay <= BranchActivityBridge.CollectTime)
                Rig.Clock.Advance(BranchActivityBridge.CollectTime);
            await Task.Delay(1);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Page.DisposeAsync();
        await _services.DisposeAsync();
        Bridge.Dispose();
        await Rig.DisposeAsync();
    }
}
