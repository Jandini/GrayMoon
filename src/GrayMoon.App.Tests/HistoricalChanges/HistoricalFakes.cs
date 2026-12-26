using System.Runtime.CompilerServices;
using System.Text;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.HistoricalChanges;

/// <summary>Commits as a table of files. What is not in it is not in the commit. A read can be held back.</summary>
internal sealed class FakeHistory : IHistoricalChangesReadService
{
    public const int ApiId = 7;
    public const int WebId = 8;

    public static readonly string Parent = Rig.Sha("parent");
    public static readonly string Commit = Rig.Sha("commit");
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47];

    private readonly Dictionary<(string Sha, string Path), byte[]> _files = [];
    public Dictionary<string, HistoricalAnswer<GitRevisionFileDiff>> Diffs { get; } = [];
    public List<HistoricalRepositoryChanges> Changes { get; } = [];
    public List<HistoricalSide> FileReads { get; } = [];
    public int TreeReads { get; private set; }

    /// <summary>Awaited before the answer about a path, or before the answer of a repository ("repo:name").</summary>
    public Dictionary<string, TaskCompletionSource> Held { get; } = [];

    /// <summary>Set when no file can be read at all.</summary>
    public HistoricalAnswer<HistoricalFileContent>? NoFiles { get; init; }

    /// <summary>A read that does not listen to its cancellation: the Worker can answer all the same.</summary>
    public bool IgnoresCancellation { get; init; }

    public FakeHistory Put(string sha, string path, string text) => Put(sha, path, Encoding.UTF8.GetBytes(text));

    public FakeHistory Put(string sha, string path, byte[] content)
    {
        _files[(sha, path)] = content;
        return this;
    }

    public TaskCompletionSource Hold(string key) => Held[key] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task WaitAsync(string key, CancellationToken cancellationToken) =>
        Held.TryGetValue(key, out var held) ? IgnoresCancellation ? held.Task : held.Task.WaitAsync(cancellationToken) : Task.CompletedTask;

    public async IAsyncEnumerable<HistoricalRepositoryChanges> GetChangeTreeAsync(
        HistoricalMoment moment, HistoricalComparison comparison, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        TreeReads++;
        var answers = Changes.Where(c => comparison == HistoricalComparison.BranchToHere || c.Range.RepositoryId == moment.Commit.RepositoryId).ToList();
        foreach (var changes in answers)
        {
            await WaitAsync("repo:" + changes.Range.RepositoryName, cancellationToken);
            yield return changes with { Range = changes.Range with { ToSha = changes.Range.RepositoryId == moment.Commit.RepositoryId ? moment.Commit.Sha : changes.Range.ToSha } };
        }
    }

    public async Task<HistoricalAnswer<GitRevisionFileDiff>> GetFileDiffAsync(HistoricalMoment moment, HistoricalFile file, CancellationToken cancellationToken = default)
    {
        await WaitAsync(file.Change.Path, cancellationToken);
        if (Diffs.TryGetValue(file.Change.Path, out var set))
            return set;
        var (before, after) = (Text(file.Before), Text(file.After));
        return new(HistoricalOutcome.Ok, new GitRevisionFileDiff
        {
            Document = new GitDiffDocument
            {
                Path = file.Change.Path,
                OriginalPath = file.Change.OriginalPath,
                Comparison = GitDiffComparison.Revision,
                State = file.Before is null ? GitDiffContentState.NewFile : file.After is null ? GitDiffContentState.DeletedFile : GitDiffContentState.Normal,
                OriginalContent = before,
                ModifiedContent = after,
            },
        });

        string Text(HistoricalSide? side) => side is null ? "" : Encoding.UTF8.GetString(_files[(side.Sha, side.Path)]);
    }

    public async Task<HistoricalAnswer<HistoricalFileContent>> GetFileAsync(HistoricalMoment moment, HistoricalSide side, CancellationToken cancellationToken = default)
    {
        lock (FileReads)
            FileReads.Add(side);
        await WaitAsync(side.Path, cancellationToken);
        if (NoFiles is not null)
            return NoFiles;
        return _files.TryGetValue((side.Sha, side.Path), out var bytes)
            ? new(HistoricalOutcome.Ok, new HistoricalFileContent(bytes, null))
            : new(HistoricalOutcome.Failed, Error: $"The file is not in commit {side.Sha[..7]}: {side.Path}");
    }

    public Task<bool> IsOnBranchAsync(HistoricalMoment moment, CancellationToken cancellationToken = default) => Task.FromResult(true);

    public Task<HistoricalAnswer<HistoricalMoment>> OpenStepAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, string generation, int stepIndex, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<HistoricalAnswer<HistoricalMoment>> OpenSideCommitAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string sha, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public static HistoricalMoment Moment(string? sha = null, bool isSide = false, int mergedInWeb = 0, string? notice = null) => new()
    {
        WorkspaceId = 1,
        ContextId = new WorkspaceFeatureContextId(3),
        Commit = new HistoricalCommit
        {
            RepositoryId = ApiId, RepositoryName = "api", Sha = sha ?? Commit, ParentSha = Parent, Subject = "Add <b>things</b>", Author = "Ada",
            IsSideCommit = isSide, MergedBySha = isSide ? Rig.Sha("merge") : null,
        },
        Repositories = isSide ? [] :
        [
            new HistoricalRepository { RepositoryId = ApiId, Name = "api", AnchorSha = Rig.Sha("start"), Sha = sha ?? Commit },
            new HistoricalRepository { RepositoryId = WebId, Name = "web", AnchorSha = Rig.Sha("web start"), Sha = Rig.Sha("web"), IntegrationMergeCount = mergedInWeb, Notice = notice },
        ],
    };

    public static HistoricalRange ApiRange => new(ApiId, "api", Parent, Commit);
    public static HistoricalRange WebRange => new(WebId, "web", Rig.Sha("web start"), Rig.Sha("web"));

    public static GitRevisionFileChange Change(string path, GitChangeKind kind = GitChangeKind.Modified, string? from = null) => new() { Kind = kind, Path = path, OriginalPath = from };

    public FakeHistory Changed(HistoricalRange range, params GitRevisionFileChange[] files)
    {
        Changes.Add(new HistoricalRepositoryChanges(range, HistoricalOutcome.Ok, files));
        return this;
    }

}

/// <summary>The historical view as a circuit would show it, with the real viewers over a script runtime that records its calls.</summary>
internal sealed class ViewRig : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly Activator _activator = new();

    public FakeHistory History { get; }
    public Script Js { get; } = new();
    public ToastService Toasts { get; } = new();
    public FakeWorkerBridge Bridge { get; } = new() { IsWorkerConnected = true };
    public ComponentTestRenderer Renderer { get; }
    public List<HistoricalFileKey?> Selected { get; } = [];
    public Action? OnSelected { get; set; }
    public Action<HistoricalSummary?>? OnSummary { get; set; }
    public WorkerNoticeService WorkerNotice { get; }

    public HistoricalChangesView View => _activator.Created.OfType<HistoricalChangesView>().Last();
    public GitChangesTree Tree => _activator.Created.OfType<GitChangesTree>().Last();
    private Host Page => _activator.Created.OfType<Host>().Single();

    public ViewRig(FakeHistory history)
    {
        History = history;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(Js);
        services.AddSingleton<IToastService>(Toasts);
        services.AddSingleton(WorkerNotice = new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), Bridge));
        services.AddSingleton<IHistoricalChangesReadService>(history);
        services.AddSingleton(new HistoricalMarkdownRenderer(history, new MarkdownProseDiffService()));
        services.AddSingleton<IComponentActivator>(_activator);
        _services = services.BuildServiceProvider();
        Renderer = new ComponentTestRenderer(_services);
    }

    public Task ShowAsync(HistoricalMoment moment, HistoricalComparison comparison = HistoricalComparison.ThisCommit, HistoricalFileKey? file = null) =>
        Renderer.RenderAsync<Host>(new() { ["Values"] = Values(moment, comparison, file) });

    /// <summary>The page gives other parameters. Not awaited: a read of the test can be held back.</summary>
    public Task ChangeAsync(HistoricalMoment moment, HistoricalComparison comparison = HistoricalComparison.ThisCommit, HistoricalFileKey? file = null, string? filter = null, bool gone = false) =>
        Renderer.Dispatcher.InvokeAsync(() =>
        {
            var values = Values(moment, comparison, file);
            values["FilterQuery"] = filter;
            values["IsNoLongerOnBranch"] = gone;
            Page.Set(values);
        });

    /// <summary>A click on the file in the tree.</summary>
    public Task ClickFileAsync(string path) => Renderer.Dispatcher.InvokeAsync(() =>
    {
        var row = Tree.Rows.Single(r => r.Kind == GitChangesTreeRowKind.File && r.FilePath == path);
        return Tree.OnSelectFile.InvokeAsync(new GitChangesFileSelectEventArgs(row, false, false));
    });

    public Task DoAsync(Func<HistoricalChangesView, Task> act) => Renderer.Dispatcher.InvokeAsync(() => act(View));

    /// <summary>The address in the document on screen that starts like this. The view marks some of them, so a test takes them from there.</summary>
    public string Address(string start) => System.Text.RegularExpressions.Regex.Matches(Js.Documents[^1], "href=\"([^\"]*)\"")
        .Select(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value)).Single(a => a.StartsWith(start, StringComparison.Ordinal));

    /// <summary>What a click on a link of the document makes the script call.</summary>
    public Task FollowLinkAsync(string href) => Renderer.Dispatcher.InvokeAsync(() => _activator.Created.OfType<MarkdownDiffViewer>().Last().OnOpenLink.InvokeAsync(href));

    private Dictionary<string, object?> Values(HistoricalMoment moment, HistoricalComparison comparison, HistoricalFileKey? file) => new()
    {
        ["Moment"] = moment,
        ["Comparison"] = comparison,
        ["InitialFile"] = file,
        ["SelectedFileChanged"] = EventCallback.Factory.Create<HistoricalFileKey?>(this, key =>
        {
            Selected.Add(key);
            OnSelected?.Invoke();
        }),
        ["SummaryChanged"] = EventCallback.Factory.Create<HistoricalSummary?>(this, summary => OnSummary?.Invoke(summary)),
    };

    public async ValueTask DisposeAsync()
    {
        await Renderer.DisposeAsync();
        await _services.DisposeAsync();
    }

    private sealed class Host : ComponentBase
    {
        [Parameter] public Dictionary<string, object?> Values { get; set; } = [];

        public void Set(Dictionary<string, object?> values)
        {
            Values = values;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<HistoricalChangesView>(0);
            builder.AddMultipleAttributes(1, Values!);
            builder.CloseComponent();
        }
    }

    private sealed class Activator : IComponentActivator
    {
        public List<IComponent> Created { get; } = [];

        public IComponent CreateInstance(Type componentType)
        {
            var component = componentType == typeof(Virtualize<GitChangesTreeRow>) ? new AllRows() : (IComponent)System.Activator.CreateInstance(componentType)!;
            Created.Add(component);
            return component;
        }
    }
}

/// <summary>In place of the virtualized list, which draws nothing before a browser reports its size.</summary>
internal sealed class AllRows : ComponentBase
{
    [Parameter] public ICollection<GitChangesTreeRow> Items { get; set; } = [];
    [Parameter] public RenderFragment<GitChangesTreeRow>? ChildContent { get; set; }
    [Parameter(CaptureUnmatchedValues = true)] public Dictionary<string, object>? Rest { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        foreach (var row in Items)
            builder.AddContent(0, ChildContent!(row));
    }
}

/// <summary>Answers the scripts of the viewers and keeps what they were given.</summary>
internal sealed class Script : IJSRuntime, IJSObjectReference
{
    public List<(string Name, object?[] Args)> Calls { get; } = [];

    /// <summary>What the script answers when asked to go to another change of the file.</summary>
    public bool HasMoreChanges { get; set; }
    public string? Preference { get; set; }

    /// <summary>Monaco takes a diff only after this, when it is set.</summary>
    public TaskCompletionSource? HeldDiff { get; set; }

    /// <summary>The answer to a step to another change comes only after this, when it is set.</summary>
    public TaskCompletionSource? HeldStep { get; set; }

    /// <summary>The documents given to the preview, in order.</summary>
    public List<string> Documents => Named("setHtml").Select(a => (string)a[1]!).ToList();

    /// <summary>Both sides of every diff given to Monaco, in order.</summary>
    public List<(string Before, string After)> Diffs => Named("setDiff").Select(a => ((string)a[1]!, (string)a[2]!)).ToList();

    public List<object?[]> Named(string name)
    {
        lock (Calls)
            return Calls.Where(c => c.Name == name).Select(c => c.Args).ToList();
    }

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

    public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        lock (Calls)
            Calls.Add((identifier, args ?? []));
        object? answer = identifier switch
        {
            "import" => this,
            "graymoonStorageGet" => Preference,
            "goToNextChange" or "goToPreviousChange" => HasMoreChanges,
            _ when typeof(TValue) == typeof(bool) => true,
            _ => default(TValue),
        };
        var waits = identifier switch { "setDiff" => HeldDiff, "goToNextChange" => HeldStep, _ => null };
        return waits is { } held ? new(held.Task.ContinueWith(_ => (TValue)answer!)) : ValueTask.FromResult((TValue)answer!);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
