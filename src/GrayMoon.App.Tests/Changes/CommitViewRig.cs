using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// The list and the viewer at a commit, over one read as the page has them, and with the real viewers over a script runtime that records its calls. It stands in
/// for the page only where a click becomes the open file and the marked row. What the page decides, for example which file is the next one, is not in it.
/// </summary>
internal sealed class CommitViewRig : IAsyncDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private readonly ServiceProvider _services;
    private readonly Activator _activator = new();
    private readonly WorkerConnectionTracker _tracker = new(appSemVer: null);
    private HistoricalMoment _moment = null!;
    private HistoricalComparison _comparison;
    private CommitChangesReader? _reader;
    private ViewerFile? _file;
    private GitChangesTreeRow? _row;
    private GitChangesTreeReveal _reveal;
    private int _marks;
    private string? _search;
    private string _lastShown = "";

    public FakeHistory History { get; }
    public Script Js { get; } = new();
    public ToastService Toasts { get; } = new();
    public FakeWorkerBridge Bridge { get; } = new() { IsWorkerConnected = true };
    public WorkerNoticeService WorkerNotice { get; }
    public ComponentTestRenderer Renderer { get; }

    public CommitListSource List { get; private set; } = null!;
    public CommitViewerSource Source { get; private set; } = null!;

    /// <summary>The documents that the page was told of, in order, and how often the walk left the open file.</summary>
    public List<ViewerDocument> Opened { get; } = [];
    public List<int> Passed { get; } = [];
    public Action? OnShown { get; set; }

    /// <summary>The files that the list went to, in order.</summary>
    public List<string?> Shown { get; } = [];

    public GitChangesTree Tree => _activator.Created.OfType<GitChangesTree>().Last();
    public HistoricalChangesRows Rows => _activator.Created.OfType<HistoricalChangesRows>().Last();
    public ChangesViewer Viewer => _activator.Created.OfType<ChangesViewer>().Last();
    public string? OpenPath => _file?.Path;
    public string? MarkedPath => _row?.FilePath;
    private Host Page => _activator.Created.OfType<Host>().Single();

    private CommitViewRig(FakeHistory history)
    {
        History = history;
        WorkerNotice = new WorkerNoticeService(_tracker, Bridge);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(Js);
        services.AddSingleton<IToastService>(Toasts);
        services.AddSingleton(WorkerNotice);
        services.AddSingleton<IComponentActivator>(_activator);
        _services = services.BuildServiceProvider();
        Renderer = new ComponentTestRenderer(_services) { OnDrawn = Hear };
    }

    private void Hear(string html)
    {
        var place = System.Text.RegularExpressions.Regex.Match(html, "data-scroll-row=\"(\\d+):(\\d+):28\"");
        // As the script: each number once. The place of a number changes when rows come above.
        if (!place.Success || place.Groups[1].Value == _lastShown)
            return;
        _lastShown = place.Groups[1].Value;
        Shown.Add(Tree.Rows.ElementAt(int.Parse(place.Groups[2].Value) / 28).FilePath);
    }

    /// <summary>The first stop, with no file open. It does not wait for the files: a read of the test can be held back.</summary>
    public static async Task<CommitViewRig> OpenAsync(
        FakeHistory history, HistoricalComparison comparison = HistoricalComparison.ThisCommit, HistoricalMoment? moment = null, IReadOnlyCollection<string>? closed = null, bool isWorkerThere = true)
    {
        var rig = new CommitViewRig(history);
        rig.Bridge.IsWorkerConnected = isWorkerThere;
        await rig.Renderer.Dispatcher.InvokeAsync(() => rig.Take(moment ?? FakeHistory.Moment(), comparison, closed));
        await rig.Renderer.RenderAsync<Host>(new() { ["Rig"] = rig }).WaitAsync(Limit);
        await rig.SettleAsync();
        return rig;
    }

    /// <summary>Another moment or comparison: the files of the one before end, as the page does it. The open file stays, and is marked in the next list.</summary>
    public async Task GoToAsync(HistoricalMoment moment, HistoricalComparison comparison = HistoricalComparison.ThisCommit)
    {
        await Renderer.Dispatcher.InvokeAsync(() =>
        {
            Take(moment, comparison, closed: null);
            _row = null;
            Page.Render();
            if (_file is { } open)
                _ = MarkAsync(open.RepositoryId, open.Path, isAsked: false);
        });
        await SettleAsync();
    }

    private void Take(HistoricalMoment moment, HistoricalComparison comparison, IReadOnlyCollection<string>? closed)
    {
        List?.Dispose();
        _reader?.Dispose();
        (_moment, _comparison) = (moment, comparison);
        _reader = new CommitChangesReader(History, moment, comparison, NullLogger.Instance);
        Source = new CommitViewerSource(_reader, History, new HistoricalMarkdownRenderer(History, new MarkdownProseDiffService()));
        List = new CommitListSource(_reader, WorkerNotice, closed);
        _ = List.SearchAsync(_search);
    }

    /// <summary>A file that was not chosen in the list: the map or the walk went to it.</summary>
    public async Task WantAsync(int repositoryId, string path, bool isAsked = true)
    {
        await Renderer.Dispatcher.InvokeAsync(() =>
        {
            _file = new ViewerFile(repositoryId, path, null, IsStagedSide: false, _moment.Commit.Sha);
            Page.Render();
            _ = MarkAsync(repositoryId, path, isAsked);
        });
        await SettleAsync();
    }

    private async Task MarkAsync(int repositoryId, string path, bool isAsked)
    {
        var (list, number) = (List, ++_marks);
        if (await list.FindAsync(repositoryId, path, isStaged: null) is not { } row || number != _marks || !ReferenceEquals(list, List))
            return;
        _reveal = new(_reveal.Number + 1, isAsked);
        _row = row;
        Page.Render();
    }

    /// <summary>A click on the file in the list.</summary>
    public async Task ClickAsync(string path)
    {
        await Renderer.Dispatcher.InvokeAsync(() =>
        {
            var row = Tree.Rows.Single(r => r.Kind == GitChangesTreeRowKind.File && r.FilePath == path);
            return Tree.OnSelectFile.InvokeAsync(new GitChangesFileSelectEventArgs(row, false, false));
        }).WaitAsync(Limit);
        await SettleAsync();
    }

    private void Open(GitChangesFileSelectEventArgs args)
    {
        _marks++;
        _row = args.Row;
        _file = new ViewerFile(args.Row.RepositoryId, args.Row.FilePath!, args.Row.OriginalPath, IsStagedSide: false, _moment.Commit.Sha);
        Page.Render();
    }

    /// <summary>A press on the arrow of a folder or a repository.</summary>
    public async Task ToggleAsync(Func<GitChangesTreeRow, bool> isFolder)
    {
        await Renderer.Dispatcher.InvokeAsync(() => Tree.OnToggleExpand.InvokeAsync(Tree.Rows.First(isFolder))).WaitAsync(Limit);
        await SettleAsync();
    }

    public Task ToggleFolderAsync() => ToggleAsync(r => r.Kind == GitChangesTreeRowKind.Folder);

    /// <summary>"Try again" in the row of a repository. The read can be held back, so it is not waited for.</summary>
    public async Task RetryAsync(string repository)
    {
        await Renderer.Dispatcher.InvokeAsync(() => { _ = Tree.OnRetry.InvokeAsync(Tree.Rows.Single(r => r.Label == repository)); });
        await SettleAsync();
    }

    public async Task SearchAsync(string? text)
    {
        await Renderer.Dispatcher.InvokeAsync(() =>
        {
            _search = text;
            _ = List.SearchAsync(text);
            Page.Render();
        });
        await SettleAsync();
    }

    /// <returns>False when the walk left the file.</returns>
    public Task<bool> StepAsync(int way) => Renderer.Dispatcher.InvokeAsync(() => Viewer.StepChangeAsync(way)).WaitAsync(Limit);

    public async Task PressAsync(string button)
    {
        await (button.StartsWith("Back") ? Renderer.ClickLabelledAsync(button) : Renderer.ClickAsync(button)).WaitAsync(Limit);
        await SettleAsync();
    }

    /// <summary>A press whose work the test holds back.</summary>
    public async Task PressWithoutWaitAsync(string button)
    {
        await Renderer.Dispatcher.InvokeAsync(() => { _ = Renderer.ClickAsync(button); });
        await SettleAsync();
    }

    /// <summary>The address in the document on screen that starts like this. Some of them are marked, so a test takes them from there.</summary>
    public string Address(string start) => System.Text.RegularExpressions.Regex.Matches(Js.Documents[^1], "href=\"([^\"]*)\"")
        .Select(m => System.Net.WebUtility.HtmlDecode(m.Groups[1].Value)).Single(a => a.StartsWith(start, StringComparison.Ordinal));

    /// <summary>What a click on a link of the document makes the script call. The read can be held back, so it is not waited for.</summary>
    public async Task FollowAsync(string href)
    {
        await Renderer.Dispatcher.InvokeAsync(() => { _ = _activator.Created.OfType<MarkdownDiffViewer>().Last().OnOpenLink.InvokeAsync(href); });
        await SettleAsync();
    }

    public async Task DoAsync(Action act)
    {
        await Renderer.Dispatcher.InvokeAsync(act);
        await SettleAsync();
    }

    /// <summary>A restarted Worker connects before its old connection closes: the page is told, and the Worker was never away.</summary>
    public async Task ReplaceWorkerAsync()
    {
        await Renderer.Dispatcher.InvokeAsync(() => { _ = Viewer.FollowNewWorkerAsync(); });
        await SettleAsync();
    }

    public Task<string> HtmlAsync() => Renderer.HtmlAsync();

    public async Task UntilAsync(Func<bool> isReached)
    {
        var end = DateTime.UtcNow + Limit;
        while (!await Renderer.Dispatcher.InvokeAsync(isReached))
        {
            Assert.True(DateTime.UtcNow < end, "It was waited for in vain.");
            await Task.Delay(10);
        }

        await SettleAsync();
    }

    /// <summary>All repositories answered.</summary>
    public Task ReadAsync() => UntilAsync(() => !_reader!.IsReading);

    /// <summary>What was begun and waits for nobody is over after a few turns of the dispatcher.</summary>
    public async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++)
            await Renderer.Dispatcher.InvokeAsync(async () => await Task.Yield());
    }

    /// <summary>What the test held back goes on, and the viewer did what follows from it. It goes on beside the dispatcher, so turns alone are not enough.</summary>
    public async Task ReleaseAsync(TaskCompletionSource held, Exception? error = null)
    {
        if (error is null)
            held.SetResult();
        else
            held.SetException(error);
        await Task.Delay(50);
        await UntilAsync(() => !(bool)Field("_isReading") && (int)Field("_entering") == 0);

        object Field(string name) => typeof(ChangesViewer).GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(Viewer)!;
    }

    public async ValueTask DisposeAsync()
    {
        await Renderer.DisposeAsync();
        List.Dispose();
        _reader!.Dispose();
        await _services.DisposeAsync();
    }

    private sealed class Host : ComponentBase
    {
        private static readonly ChangesStop AtCommit = new(IsNow: false, IsArrived: true, IsPlaying: false, Moment: null);

        [Parameter] public CommitViewRig Rig { get; set; } = null!;

        public void Render() => StateHasChanged();

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var rig = Rig;
            builder.OpenComponent<ChangesListPanel>(0);
            builder.AddMultipleAttributes(1, new Dictionary<string, object>
            {
                ["Stop"] = AtCommit, ["Files"] = rig.List, ["WorkspaceId"] = rig._moment.WorkspaceId, ["ContextId"] = rig._moment.ContextId, ["Actions"] = ChangeListActions.All,
                ["Moment"] = rig._moment, ["Comparison"] = rig._comparison, ["Now"] = new BranchActivityNowText(BranchActivityNowKind.Files), ["Report"] = new BranchActivityReport(),
                ["Reveal"] = rig._reveal,
                ["OnSelectFile"] = EventCallback.Factory.Create<GitChangesFileSelectEventArgs>(this, rig.Open),
                ["OnCopyPath"] = EventCallback.Factory.Create<GitChangesTreeRow>(this, _ => { }),
            });
            builder.AddAttribute(2, "SelectedRow", rig._row);
            builder.AddAttribute(3, "SearchText", rig._search);
            builder.CloseComponent();

            builder.OpenComponent<ChangesViewer>(4);
            builder.AddAttribute(5, "Source", rig.Source);
            builder.AddAttribute(6, "File", rig._file);
            builder.AddAttribute(7, "OnShown", EventCallback.Factory.Create<ViewerDocument>(this, document =>
            {
                rig.Opened.Add(document);
                rig.OnShown?.Invoke();
                var isOther = rig._file?.Path != document.File.Path;
                rig._file = document.File;
                if (isOther)
                    _ = rig.MarkAsync(document.File.RepositoryId, document.File.Path, isAsked: true);
            }));
            builder.AddAttribute(8, "OnPastLastChange", EventCallback.Factory.Create<int>(this, rig.Passed.Add));
            builder.CloseComponent();
        }
    }

    private sealed class Activator : IComponentActivator
    {
        public CreatedComponents Created { get; } = new();

        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)System.Activator.CreateInstance(componentType)!;
            Created.Add(component);
            return component;
        }
    }
}
