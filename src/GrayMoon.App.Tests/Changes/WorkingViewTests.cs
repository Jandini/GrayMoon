using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using static GrayMoon.App.Tests.Activity.Rig;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// The viewer at Now with files that change while they are read: a person or an agent saves, commits, renames and discards. The real viewer and its real
/// source over the stores and a database; only the Worker and the browser are fakes.
/// </summary>
public sealed class WorkingViewTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private Rig _rig = default!;
    private AsyncServiceScope _scope;
    private ServiceProvider _services = default!;
    private ComponentTestRenderer _renderer = default!;
    private readonly Activator _activator = new();
    private readonly Script _js = new() { Preference = "{\"surface\":\"source\"}" };

    /// <summary>The uncommitted files of the folder, with the newest text.</summary>
    private readonly SortedDictionary<string, (string Text, GitChangeEntry Entry)> _files = new(StringComparer.Ordinal);
    private string _head = Sha("one");
    private string _last = "one";
    private long _version;
    private string? _failure;
    private TaskCompletionSource? _heldRead;

    private News _source = default!;
    private ViewerFile? _file;
    private string? _readAt;
    private int _revision;
    private readonly List<ViewerDocument> _shown = [];
    private readonly List<ViewerNews> _commits = [];
    private readonly List<int> _passed = [];
    private int _closed;

    private ChangesViewer Viewer => _activator.Created.OfType<ChangesViewer>().Single();
    private int Reads => _rig.Ctx.WorkerBridge.Calls.Count(c => c.Command == "GetGitFileDiff");

    public async ValueTask InitializeAsync()
    {
        _rig = await CreateAsync();
        _scope = _rig.Ctx.CreateScope();
        _rig.Ctx.WorkerBridge.RespondAsync("GetGitFileDiff", async (args, cancellationToken) =>
        {
            var json = JsonSerializer.SerializeToElement(args);
            var (path, comparison) = (json.GetProperty("path").GetString()!, (GitDiffComparison)json.GetProperty("comparison").GetInt32());
            var diff = _failure is not null ? new() { Path = path, Comparison = comparison, State = GitDiffContentState.Error, ErrorMessage = _failure }
                : !_files.TryGetValue(path, out var file) ? new() { Path = path, Comparison = comparison, State = GitDiffContentState.Error, ErrorMessage = "Neither.", ErrorCode = GitRevisionErrorCodes.FileMissing }
                : new GitDiffDocument { Path = path, Comparison = comparison, State = GitDiffContentState.Normal, OriginalContent = "before", ModifiedContent = file.Text };
            if (_heldRead is { } held)
                await held.Task.WaitAsync(cancellationToken);
            return new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(new { success = true, diff }, Web), null);
        });
        _rig.Ctx.WorkerBridge.Respond("GetFileContents", _ => new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(new { contentBase64 = Convert.ToBase64String(FakeHistory.Png), contentType = "image/png" }, Web), null));
        _rig.WorkspaceCheckout.Excluded = [Sha("base")];
        _rig.WorkspaceCheckout.Commits = [Commit("one", "base") with { Files = [Committed("first.cs")] }];
        await _rig.OpenAsync(_rig.Workspace);

        _source = new(new WorkingViewerSource(_rig.Ctx.WorkspaceId, _rig.Workspace, ActivatorUtilities.CreateInstance<WorkingFileReader>(
            _scope.ServiceProvider, new MarkdownProseDiffService(), ActivatorUtilities.CreateInstance<MarkdownImageEmbedder>(_scope.ServiceProvider, new NoInternet()))));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IJSRuntime>(_js);
        services.AddSingleton<IToastService>(new ToastService());
        services.AddSingleton(new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), _rig.Ctx.WorkerBridge));
        services.AddSingleton<IComponentActivator>(_activator);
        _services = services.BuildServiceProvider();
        _renderer = new ComponentTestRenderer(_services);
        Save("a.cs", "one");
        Save("b.cs", "other");
    }

    public async ValueTask DisposeAsync()
    {
        await _renderer.DisposeAsync();
        await _services.DisposeAsync();
        await _scope.DisposeAsync();
        await _rig.DisposeAsync();
    }

    private void Save(string path, string text, GitChangeKind kind = GitChangeKind.Modified) =>
        _files[path] = (text, new GitChangeEntry { Path = path, IndexChange = GitChangeKind.None, WorktreeChange = kind });

    private void Rename(string from, string to)
    {
        _files[to] = (_files[from].Text, new GitChangeEntry { Path = to, OriginalPath = from, IndexChange = GitChangeKind.None, WorktreeChange = GitChangeKind.Renamed });
        _files.Remove(from);
    }

    /// <summary>A commit that took these files.</summary>
    private async Task CommitAsync(string subject, params GitRevisionFileChange[] files)
    {
        _rig.WorkspaceCheckout.Commits = [Commit(subject, _last) with { Files = [.. files] }, .. _rig.WorkspaceCheckout.Commits];
        (_head, _last) = (Sha(subject), subject);
        await _rig.ScanAsync(_rig.Workspace, _head, "feature/x");
        await _rig.SettleAsync();
    }

    private static GitRevisionFileChange Committed(string path, string? from = null) =>
        new() { Kind = from is null ? GitChangeKind.Modified : GitChangeKind.Renamed, Path = path, OriginalPath = from };

    /// <summary>The page is opened with the file, or comes back to one that it remembers.</summary>
    private async Task OpenAsync(string? path, string? readAt = null)
    {
        _readAt = readAt;
        _file = path is null ? null : FileOf(path);
        await StoreAsync();
        await _renderer.RenderAsync<Host>(new() { ["Test"] = this }).WaitAsync(Limit);
        await SettleAsync();
    }

    private ViewerFile FileOf(string path) => new(_rig.Ctx.RepositoryId, path, null, IsStagedSide: false, Sha: null);

    private Task StoreAsync() => _rig.StoreAsync(_rig.Workspace, _version += 10, _head, [.. _files.Values.Select(f => f.Entry)]);

    /// <summary>A scan, and the page hears of it. Not awaited to the end: a read of the test can be held back.</summary>
    private async Task ScanAsync()
    {
        await StoreAsync();
        await SetAsync(() => _revision++);
    }

    private Task ClickAsync(string path) => SetAsync(() => _file = FileOf(path));

    private async Task SetAsync(Action change)
    {
        await _renderer.Dispatcher.InvokeAsync(() =>
        {
            change();
            _activator.Created.OfType<Host>().Single().Render();
        });
        await SettleAsync();
    }

    private async Task PressAsync(string button)
    {
        await _renderer.Dispatcher.InvokeAsync(() => { _ = _renderer.ClickAsync(button); });
        await SettleAsync();
    }

    private Task<bool> StepAsync() => _renderer.Dispatcher.InvokeAsync(() => Viewer.StepChangeAsync(+1)).WaitAsync(Limit);

    /// <summary>The viewer reads nothing any more, or waits for what the test holds.</summary>
    private async Task SettleAsync()
    {
        for (var quiet = 0; quiet < 5;)
        {
            await Task.Delay(10);
            quiet = _source.Running == 0 || _heldRead is { Task.IsCompleted: false } ? quiet + 1 : 0;
            await _renderer.Dispatcher.InvokeAsync(async () => await Task.Yield());
        }
    }

    /// <summary>What the line above the text says.</summary>
    private async Task<string> SaidAsync() =>
        System.Text.RegularExpressions.Regex.Match(await _renderer.HtmlAsync(), "<span class=\"changes-viewer__said\"[^>]*>([^<]*)</span>").Groups[1].Value;

    private List<string?> Updates => _js.Named("updateDiff").Select(a => (string?)a[2]).ToList();

    // ---- saves

    [Fact]
    public async Task A_save_is_shown_in_its_place_and_one_that_is_shown_already_is_no_news()
    {
        await OpenAsync("a.cs");
        Assert.Equal([("before", "one")], _js.Diffs);

        Save("a.cs", "two");
        await ScanAsync();
        Assert.Equal(["two"], Updates);
        // Another time of the file and the same text, or the scan of a save that came after the file was opened with it.
        Save("a.cs", "two");
        await ScanAsync();
        await ScanAsync();

        Assert.Equal(["two"], Updates);
        Assert.Single(_js.Diffs);
        Assert.Equal("", await SaidAsync());
    }

    /// <summary>The viewer never had the file, so there is no place in it to keep, and it cannot answer for it yet.</summary>
    [Fact]
    public async Task A_file_that_could_not_be_read_is_a_new_one_when_it_can_be()
    {
        await OpenAsync("a.cs");
        _failure = "in use";
        await ClickAsync("b.cs");
        Assert.Contains("in use", await _renderer.HtmlAsync());
        _failure = null;
        Save("b.cs", "two");
        var held = _js.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await ScanAsync();

        Assert.Equal([("before", "one", false), ("before", "two", false)], _js.Named("setDiff").Select(a => ((string)a[1]!, (string)a[2]!, (bool)a[5]!)));
        Assert.True(await StepAsync());
        Assert.Empty(_passed);
        _js.HeldDiff = null;
        held.SetResult();
        await SettleAsync();
        Assert.False(await StepAsync());
        Assert.Equal([+1], _passed);
    }

    [Fact]
    public async Task The_text_stays_until_the_newest_one_is_read_and_when_it_cannot_be()
    {
        await OpenAsync("a.cs");
        var html = await _renderer.HtmlAsync();
        Save("a.cs", "two");
        _failure = "in use";
        _heldRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ScanAsync();
        Assert.Equal(2, Reads);
        Assert.Equal(html.Replace("aria-busy=\"true\"", "aria-busy=\"false\""), (await _renderer.HtmlAsync()).Replace("aria-busy=\"true\"", "aria-busy=\"false\""));

        _heldRead.SetResult();
        await SettleAsync();
        Assert.Contains("in use", await _renderer.HtmlAsync());
        Assert.Contains("git-diff-viewer-container\" style=\"display:flex\"", await _renderer.HtmlAsync());
        Assert.DoesNotContain("committed", await SaidAsync());
        Assert.Empty(Updates);
        Assert.Single(_js.Diffs);

        (_heldRead, _failure) = (null, null);
        await PressAsync("Retry");
        Assert.Equal(["two"], Updates);
        Assert.DoesNotContain("in use", await _renderer.HtmlAsync());
    }

    // ---- commits

    [Fact]
    public async Task A_committed_file_stays_with_the_way_to_its_commit()
    {
        await OpenAsync("a.cs");
        _files.Remove("a.cs");
        await CommitAsync("two", Committed("a.cs"));
        await ScanAsync();

        Assert.Equal("This file was committed", await SaidAsync());
        Assert.Equal([("before", "one")], _js.Diffs);
        await PressAsync("Show the commit");
        Assert.Equal((Sha("two"), "a.cs"), (Assert.Single(_commits).Sha, _commits[0].Path));
    }

    /// <summary>A scan is newer than the history that is read, for a moment after every commit. To say that the changes are gone would be a guess.</summary>
    [Fact]
    public async Task Until_the_history_of_a_commit_was_read_nothing_is_said_about_the_changes()
    {
        await OpenAsync("a.cs");
        _files.Remove("a.cs");
        _head = Sha("two");
        await ScanAsync();

        Assert.Equal("", await SaidAsync());
        Assert.DoesNotContain(">Close</button>", await _renderer.HtmlAsync());
        Assert.Equal([("before", "one")], _js.Diffs);

        await CommitAsync("two", Committed("a.cs"));
        await SetAsync(() => _revision++);
        Assert.Equal("This file was committed", await SaidAsync());
        Assert.Equal([("before", "one")], _js.Diffs);

        // The commit after it says nothing new about the text, also not for the moment until its history is read.
        _head = Sha("three");
        await ScanAsync();
        Assert.Equal("This file was committed", await SaidAsync());
    }

    [Fact]
    public async Task When_the_history_of_a_commit_cannot_be_read_only_that_the_changes_are_gone_is_said()
    {
        await OpenAsync("a.cs");
        _files.Remove("a.cs");
        _rig.WorkspaceCheckout.Override = (_, _) => throw new InvalidOperationException("broken");
        await CommitAsync("two", Committed("a.cs"));
        await ScanAsync();
        Assert.Equal("No uncommitted changes any more", await SaidAsync());

        _rig.WorkspaceCheckout.Override = null;
        await CommitAsync("three", Committed("other.cs"));
        await SetAsync(() => _revision++);
        Assert.Equal("This file was committed", await SaidAsync());
    }

    [Fact]
    public async Task A_file_that_its_commit_renamed_is_shown_there_under_its_new_path()
    {
        await OpenAsync("a.cs");
        _files.Remove("a.cs");
        await CommitAsync("two", Committed("src/new.cs", from: "a.cs"));
        await ScanAsync();

        await PressAsync("Show the commit");

        Assert.Equal((Sha("two"), "src/new.cs"), (Assert.Single(_commits).Sha, _commits[0].Path));
    }

    [Fact]
    public async Task A_file_with_new_changes_after_its_commit_offers_both()
    {
        await OpenAsync("a.cs");
        Save("a.cs", "two");
        await CommitAsync("two", Committed("a.cs"));
        await ScanAsync();
        Assert.Equal("This file was committed, and it has new changes", await SaidAsync());
        Assert.Contains(">Show the commit</button>", await _renderer.HtmlAsync());
        Assert.Equal([("before", "one")], _js.Diffs);

        await ClickAsync("a.cs"); // the way to the new changes

        Assert.Equal("", await SaidAsync());
        Assert.Equal("two", Updates.Concat(_js.Diffs.Select(d => d.After)).First(t => t != "one"));
        Assert.Equal(Sha("two"), _shown[^1].ReadAt);
    }

    /// <summary>The text is the same, and it is of the new commit now. The page remembers that one.</summary>
    [Fact]
    public async Task A_commit_of_other_files_is_no_news_and_the_page_is_told_the_commit_that_the_text_is_of()
    {
        await OpenAsync("a.cs");
        Assert.Equal(Sha("one"), _shown[^1].ReadAt);

        await CommitAsync("two", Committed("b.cs"));
        await ScanAsync();
        Assert.Equal("", await SaidAsync());
        Assert.Equal(Sha("two"), _shown[^1].ReadAt);

        // And while the text stays, so does the commit that it is of.
        var told = _shown.Count;
        _files.Remove("a.cs");
        await CommitAsync("three", Committed("a.cs"));
        await ScanAsync();
        Assert.Equal("This file was committed", await SaidAsync());
        Assert.Equal(told, _shown.Count);
    }

    // ---- changes that are gone in another way

    /// <summary>Git calls a new file that was moved Added at its new place, and a stash looks the same as a discard: the work is still there, and nothing here can say so.</summary>
    [Theory]
    [InlineData("discarded")]
    [InlineData("moved")]
    public async Task Changes_that_are_gone_stay_until_the_person_leaves_them_and_are_not_said_to_be_discarded(string how)
    {
        Save("new.cs", "work", GitChangeKind.Untracked);
        await OpenAsync("new.cs");
        _files.Remove("new.cs");
        if (how == "moved")
            Save("src/new.cs", "work", GitChangeKind.Untracked);

        await ScanAsync();

        Assert.Equal("No uncommitted changes any more", await SaidAsync());
        Assert.Equal([("before", "work")], _js.Diffs);
        Assert.Equal(0, _closed);
        await PressAsync("Close");
        Assert.Equal(1, _closed);
    }

    [Fact]
    public async Task A_renamed_file_is_followed()
    {
        await OpenAsync("a.cs");
        Rename("a.cs", "z.cs");

        await ScanAsync();

        Assert.Equal(("z.cs", "a.cs"), (_shown[^1].File.Path, _shown[^1].File.OriginalPath));
        Assert.Equal("z.cs", _file!.Path);
        Assert.Equal("", await SaidAsync());
    }

    // ---- a file that is not there any more when the page comes back to it

    [Theory]
    [InlineData(true, "This file was committed")]
    [InlineData(false, "No uncommitted changes any more")]
    public async Task What_became_of_a_file_meanwhile_is_said_also_after_another_scan(bool isCommitted, string said)
    {
        await CommitAsync("two", Committed(isCommitted ? "moved.cs" : "other.cs", from: isCommitted ? "gone.cs" : null));
        await OpenAsync("gone.cs", readAt: Sha("one"));
        Assert.Equal(said, await SaidAsync());
        await ScanAsync();
        Assert.Equal(said, await SaidAsync());
        Assert.Equal("gone.cs", _file!.Path);

        if (isCommitted)
        {
            await PressAsync("Show the commit");
            Assert.Equal((Sha("two"), "moved.cs"), (Assert.Single(_commits).Sha, _commits[0].Path));
        }

        // What was said is over with another file, also after the next scan.
        await ClickAsync("b.cs");
        await ScanAsync();
        Assert.Equal("", await SaidAsync());
    }

    /// <summary>Any old commit of the file could be meant.</summary>
    [Fact]
    public async Task A_file_that_was_never_read_is_not_said_to_be_committed()
    {
        await CommitAsync("two", Committed("gone.cs"));
        await OpenAsync("gone.cs");

        Assert.DoesNotContain("committed", await _renderer.HtmlAsync());
        Assert.Contains("Not in the folder.", await _renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_file_that_was_renamed_meanwhile_is_opened_under_its_new_name()
    {
        Save("old.cs", "text");
        Rename("old.cs", "new.cs");
        await OpenAsync("old.cs", readAt: Sha("one"));

        Assert.Equal("new.cs", _file!.Path);
        Assert.Equal([("before", "text")], _js.Diffs);
        Assert.Equal("", await SaidAsync());
    }

    /// <summary>It is only gone until an agent writes it again.</summary>
    [Fact]
    public async Task A_file_that_comes_back_is_shown()
    {
        await OpenAsync("gone.cs", readAt: Sha("one"));
        Assert.Equal("No uncommitted changes any more", await SaidAsync());

        Save("gone.cs", "again");
        await ScanAsync();

        Assert.Equal("", await SaidAsync());
        Assert.Equal([("before", "again")], _js.Diffs);
    }

    /// <summary>The list has an old state then, and nothing of it is taken for what became of the file.</summary>
    [Fact]
    public async Task A_scan_that_failed_takes_nothing_away_and_says_nothing_of_the_file()
    {
        await OpenAsync("a.cs");
        await _rig.FailAsync(_rig.Workspace, _version += 10, "Broken");

        await SetAsync(() => _revision++);

        Assert.Equal("", await SaidAsync());
        Assert.Single(_js.Diffs);
        Assert.Contains("git-diff-viewer-container\" style=\"display:flex\"", await _renderer.HtmlAsync());
    }

    /// <summary>What happened to one file is not said of the next one, however late the answer comes.</summary>
    [Fact]
    public async Task The_news_is_about_the_file_that_is_open()
    {
        await OpenAsync("a.cs");
        _files.Remove("a.cs");
        await CommitAsync("two", Committed("a.cs"));
        var held = _source.Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ScanAsync();
        Assert.Equal(1, _source.Waits);

        _source.Held = null;
        await ClickAsync("b.cs");
        held.SetResult();
        await SettleAsync();

        Assert.Equal("", await SaidAsync());
        Assert.Equal(("before", "other"), _js.Diffs[^1]);
    }

    // ---- documents

    [Fact]
    public async Task A_document_is_renewed_in_place_and_its_images_come_from_the_folder()
    {
        _js.Preference = null;
        Save("read.md", "# One\n\n![i](i.png)");
        await OpenAsync("read.md");
        Assert.Contains("data:image/png", Assert.Single(_js.Documents));
        var name = (string?)_js.Named("setHtml")[^1][3];
        Assert.NotNull(name);

        Save("read.md", "# Two");
        await ScanAsync();

        var update = Assert.Single(_js.Named("updateHtml"));
        Assert.Contains("Two", (string)update[1]!);
        Assert.Equal(name, update[2]);
        Assert.Single(_js.Documents);
    }

    // ---- the fakes

    /// <summary>The real source, and its news can be held back.</summary>
    private sealed class News(IFileViewerSource source) : IFileViewerSource
    {
        private int _running;

        public TaskCompletionSource? Held { get; set; }

        /// <summary>How many were held back.</summary>
        public int Waits { get; private set; }
        public int Running => Volatile.Read(ref _running);
        public string Name => source.Name;
        public string? Comparison => source.Comparison;
        public bool IsFixed => source.IsFixed;

        public event Action<int>? Renewed
        {
            add => source.Renewed += value;
            remove => source.Renewed -= value;
        }

        public Task<ViewerAnswer<ViewerDocument>> OpenAsync(ViewerFile file, bool isRetry, CancellationToken cancellationToken) => RunAsync(() => source.OpenAsync(file, isRetry, cancellationToken));

        public Task<ViewerNews?> FindNewsAsync(ViewerFile file, string? readAt, CancellationToken cancellationToken) => RunAsync(async () =>
        {
            var news = await source.FindNewsAsync(file, readAt, CancellationToken.None);
            if (Held is not { } held)
                return news;
            Waits++;
            Interlocked.Decrement(ref _running);
            await held.Task;
            Interlocked.Increment(ref _running);
            return news;
        });

        private async Task<T> RunAsync<T>(Func<Task<T>> read)
        {
            Interlocked.Increment(ref _running);
            try
            {
                return await read();
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    private sealed class NoInternet : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("These documents have images of the folder only.");
    }

    private sealed class Host : ComponentBase
    {
        [Parameter] public WorkingViewTests Test { get; set; } = null!;

        public void Render() => StateHasChanged();

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var test = Test;
            builder.OpenComponent<ChangesViewer>(0);
            builder.AddAttribute(1, "Source", test._source);
            builder.AddAttribute(2, "File", test._file);
            builder.AddAttribute(3, "Revision", test._revision);
            builder.AddAttribute(4, "ReadAt", test._readAt);
            builder.AddAttribute(5, "OnShown", EventCallback.Factory.Create<ViewerDocument>(this, document =>
            {
                test._shown.Add(document);
                test._file = document.File;
            }));
            builder.AddAttribute(6, "OnPastLastChange", EventCallback.Factory.Create<int>(this, test._passed.Add));
            builder.AddAttribute(7, "OnShowCommit", EventCallback.Factory.Create<ViewerNews>(this, test._commits.Add));
            builder.AddAttribute(8, "OnClose", EventCallback.Factory.Create(this, () => { test._closed++; }));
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
