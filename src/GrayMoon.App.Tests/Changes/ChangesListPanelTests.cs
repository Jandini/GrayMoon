using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The left side of the one view: its two heads, and one list for Now and for a commit.</summary>
public sealed class ChangesListPanelTests
{
    private static readonly ChangesStop AtNow = new(IsNow: true, IsArrived: true, IsPlaying: false, Moment: null);
    private static readonly ChangesStop AtCommit = new(IsNow: false, IsArrived: true, IsPlaying: false, Moment: null);
    private static readonly RenderFragment CommitBox = builder => builder.AddMarkupContent(0, "<textarea id=\"box\"></textarea>");

    private const string HiddenBox = "<div hidden[^>]*>\\s*<textarea id=\"box\"";

    private sealed class Files(params string[] paths) : IChangeListSource
    {
        public int Handlers { get; private set; }
        public List<GitChangesTreeRow?> Retried { get; } = [];
        public ChangeListState State { get; private set; } = Ready(paths);
        public bool CanBeChanged => true;
        private Action? _changed;

        public event Action? Changed
        {
            add { _changed += value; Handlers++; }
            remove { _changed -= value; Handlers--; }
        }

        public static ChangeListState Ready(params string[] paths) => new(
            [.. paths.Select(p => new GitChangesTreeRow { Key = "changed/7/" + p, Kind = GitChangesTreeRowKind.File, Depth = 0, Label = p, FilePath = p, WorkspaceRepositoryId = 7 })],
            ChangeListPhase.Ready, null, 1, new ChangeListIdentity(1, 3));

        public Files With(ChangeListState state)
        {
            State = state;
            return this;
        }

        public void Become(ChangeListState state)
        {
            State = state;
            _changed?.Invoke();
        }

        public Task ToggleAsync(GitChangesTreeRow folder) => Task.CompletedTask;
        public Task LoadMoreAsync(GitChangesTreeRow sentinel) => Task.CompletedTask;
        public Task SearchAsync(string? text) => Task.CompletedTask;
        public Task<GitChangesTreeRow?> FindAsync(int repositoryId, string path, bool? isStaged) => Task.FromResult<GitChangesTreeRow?>(null);
        public Task<IReadOnlyList<GitChangesTreeRow>> FilesInOrderAsync(CancellationToken ct) => Task.FromResult(State.Rows);

        public Task RetryAsync(GitChangesTreeRow? row)
        {
            Retried.Add(row);
            return Task.CompletedTask;
        }
    }

    /// <summary>In the Workspace the repository has another number than among all repositories.</summary>
    private static readonly List<GitChangesTreeRow> WorkingRows = GitChangesTreeBuilder.Build(new WorkspaceGitChangesView
    {
        WorkspaceId = 1,
        Repositories =
        [
            new WorkspaceGitChangesRepositoryView
            {
                WorkspaceRepositoryId = 70, RepositoryId = FakeHistory.ApiId, RepositoryName = "api", ChangedCount = 2,
                Changes = [.. new[] { "src/a.cs", "src/b.cs" }.Select(p => new WorkspaceGitChangeEntryView { Path = p, IndexChange = p.EndsWith("b.cs") ? GrayMoon.Common.Git.GitChangeKind.Modified : default, WorktreeChange = GrayMoon.Common.Git.GitChangeKind.Modified, IsTracked = true })],
            },
        ],
    }, filterQuery: null);

    private static WorkerNoticeService Notice() => new(new WorkerConnectionTracker(appSemVer: null), new FakeWorkerBridge { IsWorkerConnected = true });

    private static ChangeListState Reading(int context = 3) => new([], ChangeListPhase.Reading, null, 0, new ChangeListIdentity(1, context));

    private sealed class Host : ComponentBase
    {
        [Parameter] public Dictionary<string, object?> Values { get; set; } = [];
        [Parameter] public Action<Host>? OnMade { get; set; }
        public ChangesListPanel? Panel { get; private set; }

        protected override void OnInitialized() => OnMade?.Invoke(this);

        public void Set(string name, object? value)
        {
            Values[name] = value;
            StateHasChanged();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<ChangesListPanel>(0);
            builder.AddMultipleAttributes(1, Values!);
            builder.AddComponentReferenceCapture(2, panel => Panel = (ChangesListPanel)panel);
            builder.CloseComponent();
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private Host _host = null!;
        public ComponentTestRenderer Renderer { get; }
        public List<IComponent> Created { get; } = [];

        private Rig()
        {
            var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(new Script());
            services.AddSingleton(Notice());
            services.AddSingleton<IComponentActivator>(new Activator(Created));
            _services = services.BuildServiceProvider();
            Renderer = new ComponentTestRenderer(_services);
        }

        public static async Task<Rig> OpenAsync(ChangesStop stop, IChangeListSource? files, params (string Name, object? Value)[] more)
        {
            var rig = new Rig();
            var values = new Dictionary<string, object?>
            {
                ["Stop"] = stop, ["Files"] = files, ["WorkspaceId"] = 1, ["ContextId"] = new WorkspaceFeatureContextId(3), ["Actions"] = ChangeListActions.All,
                ["CommitBox"] = CommitBox, ["Now"] = new BranchActivityNowText(BranchActivityNowKind.Files), ["Report"] = new BranchActivityReport(), ["NoMapText"] = "The map loads",
            };
            foreach (var (name, value) in more)
                values[name] = value;
            await rig.Renderer.RenderAsync<Host>(new() { ["Values"] = values, ["OnMade"] = (Action<Host>)(h => rig._host = h) });
            return rig;
        }

        public Task SetAsync(string name, object? value) => Renderer.Dispatcher.InvokeAsync(() => _host.Set(name, value));
        public Task DoAsync(Action act) => Renderer.Dispatcher.InvokeAsync(act);
        public Task<string> HtmlAsync() => Renderer.HtmlAsync();

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            await _services.DisposeAsync();
        }
    }

    private sealed class Activator(List<IComponent> created) : IComponentActivator
    {
        public IComponent CreateInstance(Type componentType)
        {
            created.Add((IComponent)System.Activator.CreateInstance(componentType)!);
            return created[^1];
        }
    }

    private static bool HasActions(string html) => Regex.IsMatch(html, "title=\"(Stage|Unstage|Undo)\"");

    [Fact]
    public async Task At_now_the_head_is_the_commit_box_alone_and_the_files_have_their_actions()
    {
        await using var rig = await Rig.OpenAsync(AtNow, new Files("a.cs"));
        var html = await rig.HtmlAsync();

        Assert.Contains("id=\"box\"", html);
        Assert.DoesNotMatch(HiddenBox, html);
        Assert.DoesNotContain("Details", html); // what they say of a commit and of its files is there at the commit
        Assert.DoesNotContain("branch-activity-panel__switches", html);
        Assert.DoesNotContain("branch-activity-switch__option", html); // neither Files/Commits nor the comparison
        Assert.True(HasActions(html));
        Assert.Contains(">a.cs<", html);
    }

    [Fact]
    public async Task At_a_commit_the_head_says_what_it_is_and_the_files_have_no_actions()
    {
        await using var rig = await Rig.OpenAsync(AtCommit, new Files("a.cs"), ("Moment", FakeHistory.Moment()));
        var html = await rig.HtmlAsync();

        Assert.Contains("Add <b>things</b>", html);
        Assert.Contains("Ada", html);
        foreach (var text in new[] { "This commit", "Branch to here", "Files", "Commits", "Details" })
            Assert.Contains($">{text}<", html);
        // The box keeps its message and is not seen.
        Assert.Matches(HiddenBox, html);
        Assert.False(HasActions(html));
    }

    [Fact]
    public async Task The_actions_go_at_once_when_the_person_leaves_now_and_the_rows_stay_until_the_next_are_read()
    {
        await using var rig = await Rig.OpenAsync(AtNow, new Files("a.cs"));
        var commit = new Files().With(Reading());

        await rig.SetAsync("Stop", AtCommit);
        Assert.False(HasActions(await rig.HtmlAsync()));
        await rig.SetAsync("Files", commit);
        var kept = await rig.HtmlAsync();
        Assert.Contains(">a.cs<", kept);
        Assert.Matches("class=\"changes-list-panel__list mx-2\" inert", kept);

        await rig.DoAsync(() => commit.Become(Files.Ready("b.cs")));
        var html = await rig.HtmlAsync();
        Assert.Contains(">b.cs<", html);
        Assert.DoesNotContain(">a.cs<", html);
        Assert.DoesNotContain(" inert", html);
    }

    [Fact]
    public async Task On_the_way_back_to_now_the_files_of_the_commit_get_no_actions()
    {
        await using var rig = await Rig.OpenAsync(AtCommit, new Files("a.cs"));
        await rig.SetAsync("Files", new Files().With(Reading()));
        await rig.SetAsync("Stop", AtNow);

        var html = await rig.HtmlAsync();
        Assert.Contains(">a.cs<", html);
        Assert.False(HasActions(html));
    }

    /// <summary>The stop and the list are two values, and either can come first.</summary>
    [Theory]
    [InlineData("leaves Now, and the files come first", true)]
    [InlineData("goes to Now, and the stop comes first", false)]
    public async Task The_files_of_a_commit_have_no_actions_whatever_the_stop_says(string order, bool isLeaving)
    {
        var history = new FakeHistory().Changed(FakeHistory.ApiRange, FakeHistory.Change("src/a.cs"));
        using var commit = new CommitListSource(new CommitChangesReader(history, FakeHistory.Moment(), HistoricalComparison.ThisCommit, NullLogger.Instance), Notice());
        await using var rig = await Rig.OpenAsync(isLeaving ? AtNow : AtCommit, isLeaving ? new Files("a.cs") : commit);
        await rig.SetAsync(isLeaving ? "Files" : "Stop", isLeaving ? commit : AtNow);

        var html = await rig.Renderer.HtmlWhenAsync(h => h.Contains("git-changes-tree__row--folder"));
        Assert.Contains("git-changes-tree__row--file", html);
        Assert.Equal(ChangeListActions.None, rig.Created.OfType<GitChangesTree>().Last().Actions);
        Assert.False(HasActions(html) || Regex.IsMatch(html, "title=\"(Stage|Undo) [^\"]*(folder|repository)"), order);
    }

    /// <summary>Also when a list says that its files can be changed.</summary>
    [Fact]
    public async Task A_row_of_a_commit_has_no_actions_in_any_list()
    {
        var rows = GitChangesTreeBuilder.BuildOfCommit(7, "api", [new WorkspaceGitChangeEntryView { Path = "src/a.cs" }], null, new HashSet<string>());
        await using var rig = await Rig.OpenAsync(AtNow, new Files().With(new ChangeListState(rows, ChangeListPhase.Ready, null, 1, new ChangeListIdentity(1, 3))));

        var html = await rig.HtmlAsync();
        Assert.Contains("git-changes-tree__row--file", html);
        Assert.DoesNotContain("git-changes-tree__action-btn", html);
    }

    [Fact]
    public async Task The_same_file_stays_marked_when_the_list_is_that_of_a_commit_and_back()
    {
        var history = new FakeHistory().Changed(FakeHistory.ApiRange, FakeHistory.Change("src/a.cs"), FakeHistory.Change("src/b.cs"));
        using var commit = new CommitListSource(new CommitChangesReader(history, FakeHistory.Moment(), HistoricalComparison.ThisCommit, NullLogger.Instance), Notice());
        var working = new Files().With(new ChangeListState(WorkingRows, ChangeListPhase.Ready, null, 1, new ChangeListIdentity(1, 3)));
        var atNow = WorkingRows.Single(r => r.FilePath == "src/a.cs");
        await using var rig = await Rig.OpenAsync(AtNow, working, ("SelectedRow", atNow), ("OpenFileKey", atNow.Key),
            ("OnOpenFile", EventCallback.Factory.Create<GitChangesTreeRow>(new object(), _ => { })), ("OnShowOnMap", EventCallback.Factory.Create<GitChangesTreeRow>(new object(), _ => { })));
        await rig.SetAsync("Stop", AtCommit);
        await rig.SetAsync("Files", commit);

        // The page still has the row of Now.
        AssertMarked(await rig.Renderer.HtmlWhenAsync(h => !h.Contains("bi-pencil")), "a.cs");

        await rig.SetAsync("SelectedRow", (await commit.FindAsync(FakeHistory.ApiId, "src/b.cs", null))!);
        await rig.SetAsync("OpenFileKey", (await commit.FindAsync(FakeHistory.ApiId, "src/b.cs", null))!.Key);
        AssertMarked(await rig.HtmlAsync(), "b.cs");
        await rig.SetAsync("Stop", AtNow);
        await rig.SetAsync("Files", working);
        AssertMarked(await rig.HtmlAsync(), "b.cs");
        // It is staged too, and what a commit has is compared with the changed one.
        Assert.Equal("changed/70/src//src/b.cs", rig.Created.OfType<GitChangesTree>().Last().SelectedRow?.Key);

        static void AssertMarked(string html, string file)
        {
            Assert.Matches($"(?s)^(?:(?!row--selected).)*row--selected(?:(?!row--selected).)*$", html);
            Assert.Matches($"(?s)row--selected[^>]*>(?:(?!git-changes-tree__row ).)*aria-label=\"Show on the map: {Regex.Escape(file)}\"", html);
        }
    }

    /// <summary>The list goes by the object: another one is other files, and then the place in view can change.</summary>
    [Fact]
    public async Task A_render_of_the_page_gives_the_list_the_same_rows()
    {
        var files = new Files("a.cs", "b.cs");
        await using var rig = await Rig.OpenAsync(AtNow, files);
        var before = rig.Created.OfType<HistoricalChangesRows>().Single().Rows;

        await rig.SetAsync("IsSearching", true);
        Assert.Same(before, rig.Created.OfType<HistoricalChangesRows>().Single().Rows);
        await rig.DoAsync(() => files.Become(Files.Ready("c.cs")));
        Assert.Equal("c.cs", rig.Created.OfType<HistoricalChangesRows>().Single().Rows.Single().Label);
    }

    [Fact]
    public async Task Another_context_empties_the_list_at_once()
    {
        await using var rig = await Rig.OpenAsync(AtNow, new Files("a.cs"));

        await rig.SetAsync("ContextId", new WorkspaceFeatureContextId(4));
        Assert.DoesNotContain(">a.cs<", await rig.HtmlAsync());
        await rig.SetAsync("Files", new Files().With(Reading(context: 4)));
        Assert.DoesNotContain(">a.cs<", await rig.HtmlAsync());
    }

    [Fact]
    public async Task Rows_that_were_kept_for_the_next_stop_go_when_it_is_of_another_context()
    {
        await using var rig = await Rig.OpenAsync(AtNow, new Files("a.cs"));

        await rig.SetAsync("Files", new Files().With(Reading(context: 4)));
        Assert.Contains(">a.cs<", await rig.HtmlAsync());
        await rig.SetAsync("ContextId", new WorkspaceFeatureContextId(4));
        Assert.DoesNotContain(">a.cs<", await rig.HtmlAsync());
    }

    [Fact]
    public async Task Files_commits_and_details_are_one_choice_and_each_has_the_place_of_the_others()
    {
        var asked = new List<ChangesPanelView>();
        await using var rig = await Rig.OpenAsync(AtCommit, new Files("a.cs"), ("ViewChanged", EventCallback.Factory.Create<ChangesPanelView>(new object(), asked.Add)));
        Assert.Equal("Files", Chosen(await rig.HtmlAsync()));
        foreach (var text in new[] { "Details", "Commits", "Files" })
            await rig.Renderer.ClickAsync(text);
        Assert.Equal([ChangesPanelView.Details, ChangesPanelView.Commits, ChangesPanelView.Files], asked);

        foreach (var view in new[] { ChangesPanelView.Details, ChangesPanelView.Commits })
        {
            await rig.SetAsync("View", view);
            var html = await rig.HtmlAsync();
            Assert.Equal(view.ToString(), Chosen(html));
            Assert.DoesNotContain(">a.cs<", html);
            Assert.Contains("The map loads", html);

            // At Now there is the list again, and the choice comes back with the next commit.
            await rig.SetAsync("Stop", AtNow);
            Assert.Contains(">a.cs<", await rig.HtmlAsync());
            await rig.SetAsync("Stop", AtCommit);
            Assert.DoesNotContain(">a.cs<", await rig.HtmlAsync());
        }

        static string Chosen(string html) => Assert.Single(Regex.Matches(html, "aria-pressed=\"true\"[^>]*>(Files|Commits|Details)<")).Groups[1].Value;
    }

    /// <summary>A button that changes nothing in the panel is not in it: the details are about one commit, and the commits are always those of the branch.</summary>
    [Fact]
    public async Task What_is_compared_is_asked_for_the_files_only()
    {
        await using var rig = await Rig.OpenAsync(AtCommit, new Files("a.cs"));
        var files = await rig.HtmlAsync();
        Assert.Contains(">Branch to here<", files);
        Assert.True(files.IndexOf(">Details<", StringComparison.Ordinal) < files.IndexOf(">This commit<", StringComparison.Ordinal)); // the first line stays where it is

        foreach (var view in new[] { ChangesPanelView.Details, ChangesPanelView.Commits })
        {
            await rig.SetAsync("View", view);
            Assert.DoesNotMatch(">(This commit|Branch to here)<", await rig.HtmlAsync());
        }
    }

    [Fact]
    public async Task A_clean_context_says_only_that_there_is_nothing_to_commit()
    {
        await using var rig = await Rig.OpenAsync(AtNow, new Files(), ("Now", new BranchActivityNowText(BranchActivityNowKind.Clean)));

        var html = await rig.HtmlAsync();
        Assert.Contains("Nothing to commit", html);
        Assert.DoesNotMatch("<h\\d[^>]*>\\s*Nothing to commit", html); // a line of text, and no heading
        Assert.Matches("<div class=\"gm-moon gm-moon--panel\"[^>]*>\\s*<i class=\"bi bi-moon gm-moon__bg\" aria-hidden=\"true\"", html);
        Assert.DoesNotContain("<button", html);
    }

    /// <summary>The moon is for a context that is proven clean. What is not known has its words at the top, and no picture that looks like all is well.</summary>
    [Fact]
    public async Task What_is_not_known_has_no_moon()
    {
        await using var rig = await Rig.OpenAsync(AtNow, new Files(), ("Now", new BranchActivityNowText(BranchActivityNowKind.HistoryFailed, "The history was not read", "Git said no.")));

        var html = await rig.HtmlAsync();
        Assert.Contains("The history was not read", html);
        Assert.DoesNotContain("gm-moon", html);
    }

    [Fact]
    public async Task What_could_not_be_read_is_said_below_the_files_and_asked_for_again()
    {
        var files = new Files();
        files.With(Files.Ready("a.cs") with { Phase = ChangeListPhase.Failed, Error = "The files of 1 repository could not be read." });
        await using var rig = await Rig.OpenAsync(AtCommit, files);

        Assert.Matches("(?s)>a\\.cs<.*The files of 1 repository could not be read\\.", await rig.HtmlAsync());
        await rig.Renderer.ClickAsync("Try again");
        Assert.Null(Assert.Single(files.Retried));
    }

    [Fact]
    public async Task The_icon_opens_a_file_and_that_of_the_open_file_leads_to_the_map()
    {
        var (opened, shown) = (new List<string?>(), new List<string?>());
        await using var rig = await Rig.OpenAsync(AtNow, new Files("a.cs", "b.cs"), ("OpenFileKey", "changed/7/b.cs"),
            ("OnOpenFile", EventCallback.Factory.Create<GitChangesTreeRow>(new object(), r => opened.Add(r.FilePath))),
            ("OnShowOnMap", EventCallback.Factory.Create<GitChangesTreeRow>(new object(), r => shown.Add(r.FilePath))));

        await rig.Renderer.ClickLabelledAsync("Open: a.cs");
        await rig.Renderer.ClickLabelledAsync("Show on the map: b.cs");
        Assert.Equal(["a.cs"], opened);
        Assert.Equal(["b.cs"], shown);
    }

    [Fact]
    public async Task A_closed_panel_keeps_its_element_and_the_list_it_left_is_not_heard_any_more()
    {
        var (first, second) = (new Files("a.cs"), new Files("b.cs"));
        var rig = await Rig.OpenAsync(AtNow, first, ("IsOpen", false));
        Assert.Matches("(?s)data-activity=\"panel\".*class=\"changes-list-panel\"[^>]* hidden", await rig.HtmlAsync());

        await rig.SetAsync("Files", second);
        Assert.Equal((0, 1), (first.Handlers, second.Handlers));
        await rig.DisposeAsync();
        Assert.Equal(0, second.Handlers);
    }
}
