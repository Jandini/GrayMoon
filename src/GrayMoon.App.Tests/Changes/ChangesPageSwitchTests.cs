using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The list, the map and a review show the same tree: what one of them gives to the next when the person switches. The browser is the map here.</summary>
public sealed class ChangesPageSwitchTests
{
    private const string A = "src/a.cs", B = "src/b.cs", C = "docs/c.md";

    private static async Task<ChangesPageFixture> OpenAsync(bool isList, params GitChangeEntry[] files)
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: files);
        if (isList)
        {
            await page.OpenListAsync();
        }
        else
        {
            await page.OpenAsync();
            await page.WhenAsync(ShowsActivity);
        }

        await page.UntilAsync(() => page.Field<Task?>("_initialLoadTask") is { IsCompleted: true }, "the files");
        return page;
    }

    private static GitChangesTreeRow RowOf(ChangesPageFixture page, string path, bool isStaged = false) => page.Tree.Rows.Single(r => r.FilePath == path && r.IsStagedSection == isStaged);

    private static Task SelectAsync(ChangesPageFixture page, string path, bool isStaged = false, bool isMore = false) =>
        page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(RowOf(page, path, isStaged), isMore, false)));

    private static Task ToggleFolderAsync(ChangesPageFixture page, string name) => page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(page.Tree.Rows.Single(r => r.Label == name)));

    private static Task PressIconAsync(ChangesPageFixture page, string path) => page.OnPageAsync(() => page.Tree.OnShowOnMap.InvokeAsync(RowOf(page, path)));

    private static BranchActivityFileToShow? Waiting(ChangesPageFixture page) => page.Field<BranchActivityFileToShow?>("_fileToShow");

    /// <summary>The map is open, and takes what waits for it.</summary>
    private static async Task MapOpensAsync(ChangesPageFixture page, bool hasPlace = true)
    {
        page.Browser.Answer("showFile", _ => hasPlace);
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") > 0, "the map");
        await page.OnPageAsync(() => page.Map.OnReport(0, new BranchActivityReport { Phase = BranchActivityPhase.Open, RepositoryCount = 1, IsNow = true, HasUncommitted = true, OpensChanges = true }));
        await page.UntilAsync(() => Waiting(page) is null, "the map took the file");
    }

    /// <summary>The Activity button beside a map with this file selected. As in the browser, the map tells the page what is selected while it is asked.</summary>
    private static async Task LeaveMapAsync(ChangesPageFixture page, string? selected)
    {
        AnswerLeaving(page, selected);
        await page.ToggleAsync();
        await page.WhenAsync(ShowsWorking);
    }

    private static void AnswerLeaving(ChangesPageFixture page, string? selected) => page.Browser.Answer("leaveToChanges", args =>
    {
        _ = page.OnPageAsync(() => page.Map.OnChanges(0, new(selected is null ? null : page.Ctx.RepositoryId, selected)));
        return true;
    });

    /// <summary>The commit has two files, and none of them can be read: no test here looks at a difference of a commit.</summary>
    private static FakeHistory AnswerReviews(ChangesPageFixture page)
    {
        var history = new FakeHistory().Changed(FakeHistory.ApiRange, FakeHistory.Change("src/x.cs"), FakeHistory.Change("docs/y.cs"));
        page.Reviews.Answers["GetChangeTreeAsync"] = args => history.GetChangeTreeAsync((HistoricalMoment)args[0]!, (HistoricalComparison)args[1]!, (IReadOnlyList<int>?)args[2], (CancellationToken)args[3]!);
        page.Reviews.Answers["GetFileDiffAsync"] = _ => Task.FromResult(new HistoricalAnswer<GitRevisionFileDiff>(HistoricalOutcome.Failed, Error: "not here"));
        return history;
    }

    private static BranchActivityReview Commit(string? path = null, IReadOnlyList<BranchActivityFolder>? closed = null) =>
        new() { Generation = "g", StepIndex = 3, RepositoryId = FakeHistory.ApiId, Sha = FakeHistory.Commit, Path = path, Closed = closed };

    // ---- the list and the map

    [Fact]
    public async Task The_icon_of_a_file_shows_it_on_the_map_and_the_way_back_opens_it()
    {
        await using var page = await OpenAsync(isList: true, Changed(A), Changed(B));
        await SelectAsync(page, A);

        await PressIconAsync(page, B);

        await page.WhenAsync(ShowsActivity);
        Assert.Equal(new BranchActivityFileToShow(page.Ctx.RepositoryId, B, IsUncommitted: true, IsAsked: true), page.Map.FileToShow);
        await MapOpensAsync(page);
        // Not from Commands, which writes the arguments of all calls: some of the list are disposed by now.
        var shown = Assert.Single(page.Browser.Calls, c => c.Name == "showFile").Args;
        Assert.Equal(new object?[] { page.Ctx.RepositoryId, B, true, true }, shown);
        Assert.Empty(page.Toasts.Toasts);

        await LeaveMapAsync(page, B);
        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == B, "the file");
    }

    /// <summary>Only a file whose icon was pressed is spoken of. In both cases it is the selected one again in the list.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_without_a_place_on_the_map_is_still_the_one_of_the_list(bool isAsked)
    {
        await using var page = await OpenAsync(isList: true, Changed(A));
        await SelectAsync(page, A);
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference");

        await (isAsked ? PressIconAsync(page, A) : page.ToggleAsync());
        await page.WhenAsync(ShowsActivity);
        await MapOpensAsync(page, hasPlace: false);

        string[] said = isAsked ? ["a.cs has no place on the map."] : [];
        Assert.Equal(said, page.Toasts.Toasts.Select(t => t.Message));
        await LeaveMapAsync(page, null);
        Assert.Equal(A, page.Tree.SelectedRow?.FilePath);
        Assert.Single(page.Worker.Named("GetDiffAsync"));
    }

    /// <summary>The map has one mark for a file in both sections. The row stays the same, and its difference is not read again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_stays_selected_keeps_its_row_and_its_difference(bool isStaged)
    {
        await using var page = await OpenAsync(isList: true, new GitChangeEntry { Path = A, IndexChange = GitChangeKind.Modified, WorktreeChange = GitChangeKind.Modified }, Changed(B));
        await SelectAsync(page, A, isStaged);
        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference");

        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        Assert.False(page.Map.FileToShow!.IsAsked);
        await MapOpensAsync(page);
        page.Browser.Forget();
        await LeaveMapAsync(page, A);

        await page.UntilAsync(() => page.Browser.Count("setDiff") > 0, "the difference in the new viewer");
        Assert.Equal((A, isStaged), (page.Tree.SelectedRow?.FilePath, page.Tree.SelectedRow!.IsStagedSection));
        Assert.Single(page.Worker.Named("GetDiffAsync"));
    }

    /// <summary>None on the map is none in the list, also after the files were read again. What another Feature has open is not touched.</summary>
    [Fact]
    public async Task With_no_file_on_the_map_none_is_selected_in_the_list_of_this_context()
    {
        await using var page = await OpenAsync(isList: true, Changed(A), Changed(B));
        var memory = page.Get<WorkspaceGitChangesSelectionMemory>();
        var feature = await page.AddFeatureAsync("other");
        await SelectAsync(page, A);
        await SelectAsync(page, B, isMore: true);
        Assert.Equal(2, page.Field<HashSet<string>>("_multiSelectedKeys").Count);
        memory.Set(page.Ctx.WorkspaceId, feature, new(page.Ctx.WorkspaceRepositoryId, A, false));

        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await MapOpensAsync(page);
        await LeaveMapAsync(page, null);

        Assert.Null(page.Tree.SelectedRow);
        Assert.Empty(page.Field<HashSet<string>>("_multiSelectedKeys"));
        Assert.False(memory.TryGet(page.Ctx.WorkspaceId, page.Workspace, out _));
        Assert.True(memory.TryGet(page.Ctx.WorkspaceId, feature, out var other) && other.FilePath == A);
        await page.CallAsync("LoadAsync");
        Assert.Null(page.Tree.SelectedRow);
    }

    /// <summary>The page opened with the map, whose search leaves out the file of the list. An open map that has none selected says so, and the list follows it.</summary>
    [Fact]
    public async Task An_open_map_without_a_file_drops_the_one_that_its_search_left_out()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: [Changed(A), Changed(B)]);
        var memory = page.Get<WorkspaceGitChangesSelectionMemory>();
        memory.Set(page.Ctx.WorkspaceId, page.Workspace, new(page.Ctx.WorkspaceRepositoryId, A, false));
        memory.Change(page.Ctx.WorkspaceId, page.Workspace, v => v with { MapSearch = "b.cs" });
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Field<bool>("_isRestoreOwed"), "the file is left out");
        await MapOpensAsync(page);

        await LeaveMapAsync(page, null);

        Assert.False(page.Field<bool>("_isRestoreOwed"));
        Assert.Null(page.Tree.SelectedRow);
        Assert.Empty(page.Worker.Named("GetDiffAsync"));
    }

    /// <summary>The file that was open is not shown in place of the one that is no change any more.</summary>
    [Fact]
    public async Task A_file_that_was_committed_meanwhile_leaves_none_open()
    {
        await using var page = await OpenAsync(isList: true, Changed(A));
        await SelectAsync(page, A);
        await page.ToggleAsync();
        await page.WhenAsync(ShowsActivity);
        await MapOpensAsync(page);

        await LeaveMapAsync(page, "src/gone.cs");

        await page.UntilAsync(() => page.Tree.SelectedRow is null, "no file");
    }

    [Fact]
    public async Task What_is_remembered_stays_while_the_files_of_the_context_are_still_read()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed(A));
        page.Get<WorkspaceGitChangesSelectionMemory>().Set(page.Ctx.WorkspaceId, page.Workspace, new(page.Ctx.WorkspaceRepositoryId, A, false));
        var held = page.Hold();
        page.Reads.Answers["GetContextAsync"] = args => ReadAsync(args);
        await page.OpenAsync();
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Reads.Named("GetContextAsync").Count > 0, "the read");

        await page.OnPageAsync(() => page.Map.OnChanges(0, new(null, null)));
        held.SetResult();

        await page.UntilAsync(() => page.Field<GitChangesTreeRow?>("_selectedRow")?.FilePath == A, "the file");

        async Task<WorkspaceGitChangesView> ReadAsync(object?[] args)
        {
            await held.Task;
            return await page.Get<WorkspaceGitChangesReadService>().GetContextAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_file_that_waits_for_the_map_does_not_reach_another_context()
    {
        await using var page = await OpenAsync(isList: true, Changed(A));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, files: Changed(A));
        page.Remember(_ => "Auto");
        await PressIconAsync(page, A);
        await page.WhenAsync(ShowsActivity);
        Assert.NotNull(Waiting(page));

        await page.ChooseAsync(feature);

        await page.UntilAsync(() => page.Field<BranchActivityView?>("_activityView")?.ContextId == feature, "the map of the Feature");
        await page.WhenAsync(ShowsActivity);
        Assert.Null(Waiting(page));
        Assert.Null(page.Map.FileToShow);
        Assert.Null(page.Field<GitChangesTreeRow?>("_outlineRow"));
    }

    /// <summary>The person goes back before the map took the file: it does not answer yet, or it does and has nothing selected.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_that_the_map_did_not_take_is_open_in_the_list(bool doesMapAnswer)
    {
        await using var page = await OpenAsync(isList: true, Changed(A), Changed(B));
        await SelectAsync(page, A);
        await PressIconAsync(page, B);
        await page.WhenAsync(ShowsActivity);
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") > 0, "the map");

        if (doesMapAnswer)
            await LeaveMapAsync(page, null);
        else
            await page.ToggleAsync();

        await page.WhenAsync(ShowsWorking);
        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == B, "the file");
        Assert.Null(Waiting(page));
    }

    /// <summary>The second press does not lead back to the map when the first one has left it.</summary>
    [Fact]
    public async Task Two_presses_of_the_button_go_to_the_list_once()
    {
        await using var page = await OpenAsync(isList: false, Changed(A));
        await MapOpensAsync(page);
        var held = page.Hold();
        page.Browser.Wait = name => name == "leaveToChanges" ? held.Task : Task.CompletedTask;

        var presses = new[] { page.ToggleAsync(), page.ToggleAsync() };
        await page.UntilAsync(() => page.Browser.Count("leaveToChanges") == 2, "both questions");
        held.SetResult();
        await Task.WhenAll(presses);

        await page.WhenAsync(ShowsWorking);
    }

    [Fact]
    public async Task The_commit_message_stays_when_the_view_changes()
    {
        await using var page = await OpenAsync(isList: true, Changed(A));
        await page.CallAsync("OnWorkspaceCommitMessageInput", new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "half a mess" });

        await PressIconAsync(page, A);
        await page.WhenAsync(ShowsActivity);
        await MapOpensAsync(page);
        await LeaveMapAsync(page, null);

        Assert.Equal("half a mess", page.Field<string>("_workspaceCommitMessage"));
    }

    // ---- the list before the map

    private static void RememberPanel(ChangesPageFixture page, string? selected = null, bool isNow = true, bool isOpen = true) => page.Browser.Answer("grayMoonActivity.host.remembered", _ => new
    {
        intent = "Auto", lastSeen = Array.Empty<object>(), isNow, inspectorOpen = isOpen, showsOutline = true, listsCommits = false,
        selected = selected is null ? null : new { repositoryId = page.Ctx.RepositoryId, path = selected },
    });

    private static async Task<ChangesPageFixture> OpenEarlyAsync(string? selected, params GitChangeEntry[] files)
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: files);
        RememberPanel(page, selected);
        await page.OpenAsync();
        await page.WhenAsync(h => ShowsActivity(h) && h.Contains("git-changes-tree__row--section"));
        return page;
    }

    private static Task SelectRowAsync(ChangesPageFixture page, string path) => page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new(RowOf(page, path), false, false)));

    [Fact]
    public async Task The_remembered_file_is_marked_before_the_map_is_open()
    {
        await using var page = await OpenEarlyAsync(B, Changed(A), Changed(B));
        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == B, "the mark");
        Assert.True(page.Tree.IsReadOnly);
    }

    /// <summary>The choice counts more than what was remembered, and the map gets it when it opens.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_row_that_is_selected_early_is_marked_at_once_and_reaches_the_map(bool hasPlace)
    {
        await using var page = await OpenEarlyAsync(B, Changed(A), Changed(B));

        await SelectRowAsync(page, A);

        Assert.Equal(A, page.Tree.SelectedRow?.FilePath);
        Assert.Empty(page.Toasts.Toasts);
        Assert.Equal(0, page.Browser.Count("visit"));
        var held = page.Hold();
        page.Browser.Answer("showFile", _ => hasPlace);
        page.Browser.Wait = name => name == "showFile" ? held.Task : Task.CompletedTask;
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") > 0, "the map");
        await ReportAsync(B); // as it was left
        Assert.Equal(A, page.Tree.SelectedRow?.FilePath);
        Assert.Equal(new object?[] { page.Ctx.RepositoryId, A, true, true }, Assert.Single(page.Browser.Calls, c => c.Name == "showFile").Args);
        await ReportAsync(hasPlace ? A : null);
        held.SetResult();
        await page.UntilAsync(() => Waiting(page) is null, "the answer");

        await page.OnPageAsync(() => Task.CompletedTask);
        Assert.Equal(A, page.Tree.SelectedRow?.FilePath);
        Assert.Equal(hasPlace ? 0 : 1, page.Toasts.Toasts.Count);

        Task ReportAsync(string? selected) => page.OnPageAsync(() => page.Map.OnReport(0, new BranchActivityReport
        {
            Phase = BranchActivityPhase.Open, RepositoryCount = 1, IsNow = true, HasUncommitted = true, OpensChanges = true, Panel = new(true, false),
            Selection = selected is null ? null : new() { Kind = BranchActivityNodeKind.File, RepositoryId = page.Ctx.RepositoryId, Path = selected },
        }));
    }

    /// <summary>It is committed, and has a place on the map, or it is gone from everywhere.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_that_was_selected_early_and_is_not_changed_any_more_is_asked_of_the_map_once(bool isCommitted)
    {
        await using var page = await OpenEarlyAsync(B, Changed(A), Changed(B));
        await SelectRowAsync(page, A);
        await page.ScanAsync(files: Changed(B));
        await page.CallAsync("LoadAsync");
        Assert.Null(page.Tree.SelectedRow);
        page.Browser.Answer("showFile", _ => isCommitted);
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") > 0, "the map");

        for (var i = 0; i < 2; i++)
        {
            await page.OnPageAsync(() => page.Map.OnReport(0, Open() with
            {
                Selection = isCommitted ? new() { Kind = BranchActivityNodeKind.File, RepositoryId = page.Ctx.RepositoryId, Path = A } : null,
            }));
        }

        await page.UntilAsync(() => Waiting(page) is null, "the answer");
        Assert.Single(page.Browser.Calls, c => c.Name == "showFile");
        Assert.Null(page.Tree.SelectedRow);
        Assert.Equal(isCommitted ? 0 : 1, page.Toasts.Toasts.Count);
    }

    private static BranchActivityReport Open() =>
        new() { Phase = BranchActivityPhase.Open, RepositoryCount = 1, IsNow = true, HasUncommitted = true, OpensChanges = true, Panel = new(true, false) };

    /// <summary>A search never ends in an empty panel: what is found in the commits is below, and said to be there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_search_without_an_uncommitted_file_shows_what_the_map_found(bool hasFiles)
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: hasFiles ? [Changed(A)] : []);
        RememberPanel(page);
        await page.OpenAsync();
        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") > 0, "the map");
        await page.OnPageAsync(() => page.Map.OnReport(0, Open()));

        await page.TypeInSearchAsync("old");
        var html = await page.WhenAsync(h => h.Contains(">No uncommitted file matches<"));
        Assert.DoesNotContain("No changes", html);

        await ReportAsync(new("old", 1, 0, [new("file", "src/old.cs", "api", null)], 1));
        html = await page.Renderer.HtmlAsync();
        Assert.Contains(">No uncommitted file matches<", html);
        Assert.Contains(">1 result in the commits<", html);
        Assert.Contains("old.cs", html);

        await ReportAsync(new("old", 0, -1, []));
        html = await page.Renderer.HtmlAsync();
        Assert.Contains(">No file matches<", html);
        Assert.DoesNotContain("No uncommitted file matches", html);
        Assert.DoesNotContain("in the commits", html);

        // The answer to the text before says nothing about this one.
        await page.TypeInSearchAsync("older");
        await page.WhenAsync(h => h.Contains(">No uncommitted file matches<"));

        await page.TypeInSearchAsync("");
        await page.OnPageAsync(() => page.Map.OnReport(0, Open()));
        await page.WhenAsync(h => !h.Contains("file matches") && h.Contains("git-changes-tree__row--section") == hasFiles);

        Task ReportAsync(BranchActivitySearch search) => page.OnPageAsync(() => page.Map.OnReport(0, Open() with { Search = search }));
    }

    /// <summary>The button for the panel is one of the map. Without a map it is not there, so none can be pressed in vain.</summary>
    [Fact]
    public async Task With_a_closed_panel_and_no_history_there_is_no_button_for_the_panel()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: Changed(A));
        RememberPanel(page, isOpen: false);
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        await page.OpenAsync();

        var html = await page.WhenAsync(h => h.Contains("could not be opened"));

        Assert.DoesNotContain("aria-label=\"Details and outline\" aria-pressed", html);
        Assert.DoesNotContain("What the panel shows", html);
        await page.ToggleAsync(); // the way to the files
        await page.WhenAsync(ShowsWorking);
    }

    /// <summary>The tree is the same one and is not asked to scroll again.</summary>
    [Fact]
    public async Task The_list_stays_where_it_is_when_the_map_is_ready()
    {
        await using var page = await OpenEarlyAsync(A, Changed(A), Changed(B));
        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == A, "the mark");
        var (tree, reveal) = (page.Tree, page.Tree.Reveal);

        await page.UntilAsync(() => page.Browser.Count("grayMoonActivity.host.mount") > 0, "the map");
        await page.OnPageAsync(() => page.Map.OnReport(0, new BranchActivityReport
        {
            Phase = BranchActivityPhase.Open, RepositoryCount = 1, IsNow = true, HasUncommitted = true, OpensChanges = true, Panel = new(true, false),
            Selection = new() { Kind = BranchActivityNodeKind.File, RepositoryId = page.Ctx.RepositoryId, Path = A },
        }));

        Assert.Same(tree, page.Tree);
        Assert.Equal(reveal, page.Tree.Reveal);
    }

    [Fact]
    public async Task Folders_search_and_the_icon_work_without_a_map()
    {
        await using var page = await OpenEarlyAsync(null, Changed(A), Changed(C));
        await ToggleFolderAsync(page, "src");
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == A);
        await page.TypeInSearchAsync("c.md");
        await page.UntilAsync(() => page.Tree.Rows.Count(r => r.FilePath is not null) == 1, "the search");
        await page.TypeInSearchAsync("nowhere");
        await page.WhenAsync(h => h.Contains("No uncommitted file matches"));
        await page.TypeInSearchAsync("");

        await page.OnPageAsync(() => page.Tree.OnShowOnMap.InvokeAsync(RowOf(page, C)));

        await page.WhenAsync(ShowsWorking);
        await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == C, "the file");
    }

    /// <summary>Above the limit the files come by folder, in pages.</summary>
    [Fact]
    public async Task More_rows_load_beside_a_map_that_is_not_ready()
    {
        await using var page = await CreateAsync();
        var options = page.Ctx.Resolve<Microsoft.Extensions.Options.IOptions<GitChangesOptions>>().Value;
        (options.FullHydrationMaxEntries, options.TreePageSize) = (0, 2);
        await page.ScanAsync(files: [.. Enumerable.Range(1, 5).Select(i => Changed($"src/f{i}.cs"))]);
        RememberPanel(page);
        await page.OpenAsync();
        await page.WhenAsync(h => ShowsActivity(h) && h.Contains("git-changes-tree__row--section"));
        // A page is asked for when its last row comes into view. Here the test does it where no browser scrolls.
        for (var i = 0; i < 200 && page.Tree.Rows.Count(r => r.FilePath is not null) < 5; i++)
        {
            await page.OnPageAsync(() => page.Tree.Rows.LastOrDefault(r => r.Kind == GitChangesTreeRowKind.More) is { } more ? page.Tree.OnLoadMore.InvokeAsync(more)
                : page.Tree.Rows.FirstOrDefault(r => r is { HasChildren: true, IsExpanded: false }) is { } closed ? page.Tree.OnToggleExpand.InvokeAsync(closed) : Task.CompletedTask);
            await Task.Delay(10);
        }

        Assert.Equal(5, page.Tree.Rows.Count(r => r.FilePath is not null));
    }

    /// <summary>The map keeps its record while it ends, so the page reads it again for the next one.</summary>
    [Fact]
    public async Task What_the_panel_shows_first_is_as_the_map_was_left_last()
    {
        await using var page = await OpenEarlyAsync(null, Changed(A));
        RememberPanel(page, isOpen: false);
        await page.ToggleAsync();
        await page.WhenAsync(ShowsWorking);
        await page.ToggleAsync();
        var html = await page.WhenAsync(h => ShowsActivity(h) && h.Contains("activity-splitter"));
        Assert.Contains("git-changes-splitter--review-expanded", html);
    }

    [Fact]
    public async Task The_list_of_another_context_has_no_file_of_the_one_before()
    {
        await using var page = await OpenEarlyAsync(A, Changed(A));
        var feature = await page.AddFeatureAsync("other");
        await page.ScanAsync(feature, files: Changed(B));
        var old = page.Map;
        await page.ChooseAsync(feature);
        await page.WhenAsync(h => ShowsActivity(h) && h.Contains("b.cs"));
        await page.OnPageAsync(() => old.OnReport(0, new BranchActivityReport { Phase = BranchActivityPhase.Open, IsNow = false }));
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == A);
        Assert.Contains("b.cs", await page.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task The_list_works_when_the_history_cannot_be_opened()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: [Changed(A), Changed(B)]);
        RememberPanel(page, isNow: false);
        page.HistoryNews.Answers["add_Changed"] = _ => throw new InvalidOperationException("no");
        await page.OpenAsync();
        await page.WhenAsync(h => h.Contains("Branch Activity could not be opened.") && h.Contains("git-changes-tree__row--section"));
        await SelectRowAsync(page, B);
        Assert.Equal(B, page.Tree.SelectedRow?.FilePath);
        Assert.Empty(page.Toasts.Toasts);
        await page.TypeInSearchAsync("a.cs");
        await page.UntilAsync(() => page.Tree.Rows.All(r => r.FilePath != B), "the search");
        Assert.Equal(0, page.Browser.Count("grayMoonActivity.host.mount"));
    }

    // ---- a review and the map

    [Fact]
    public async Task A_review_opens_with_the_closed_folders_of_the_map_and_gives_its_own_back()
    {
        await using var page = await OpenAsync(isList: false);
        AnswerReviews(page);
        await page.ReviewAsync(Commit("src/x.cs", [new(FakeHistory.ApiId, "docs")]));
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("2 files"));
        Assert.Equal([$"changed/{FakeHistory.ApiId}/docs"], page.Review.InitialClosed!);
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == "docs/y.cs");

        await ToggleFolderAsync(page, "docs");
        await SelectAsync(page, "docs/y.cs");
        await ToggleFolderAsync(page, "src");
        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");

        var given = page.Map.FileToShow!;
        Assert.Equal((FakeHistory.ApiId, "docs/y.cs", false, false), (given.RepositoryId, given.Path, given.IsUncommitted, given.IsAsked));
        Assert.Contains(new BranchActivityFolder(FakeHistory.ApiId, "docs", IsClosed: false), given.Folders!);
        Assert.Contains(new BranchActivityFolder(FakeHistory.ApiId, "src", IsClosed: true), given.Folders!);
    }

    /// <summary>The outline was not on the screen, so the review has its own folders. They would open or close those of the outline, which nobody touched.</summary>
    [Fact]
    public async Task A_review_that_opened_with_its_own_folders_keeps_them()
    {
        await using var page = await OpenAsync(isList: false);
        AnswerReviews(page);
        await page.ReviewAsync(Commit("src/x.cs", closed: null));
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("2 files"));
        await ToggleFolderAsync(page, "docs");

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");

        Assert.Equal("src/x.cs", page.Map.FileToShow!.Path);
        Assert.Null(page.Map.FileToShow.Folders);
    }

    /// <summary>What was not read is not known: the map gets no open folder, only the ones that it gave itself.</summary>
    [Fact]
    public async Task A_review_that_still_reads_its_files_gives_its_file_and_no_unknown_folder()
    {
        await using var page = await OpenAsync(isList: false);
        AnswerReviews(page).Hold("repo:api");
        await page.ReviewAsync(Commit("src/x.cs", [new(FakeHistory.ApiId, "docs")]));
        await page.WhenAsync(ShowsReview);

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");

        var given = page.Map.FileToShow!;
        Assert.Equal((FakeHistory.ApiId, "src/x.cs", false), (given.RepositoryId, given.Path, given.IsAsked));
        Assert.All(given.Folders!, f => Assert.Equal(new BranchActivityFolder(FakeHistory.ApiId, "docs", IsClosed: true), f));
    }

    [Fact]
    public async Task The_icon_in_a_review_leads_to_that_file_on_the_map()
    {
        await using var page = await OpenAsync(isList: false);
        AnswerReviews(page);
        await page.ReviewAsync(Commit("src/x.cs"));
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("2 files"));

        await PressIconAsync(page, "docs/y.cs");

        await page.WhenAsync(ShowsActivity);
        var given = page.Map.FileToShow!;
        Assert.Equal((FakeHistory.ApiId, "docs/y.cs", false, true), (given.RepositoryId, given.Path, given.IsUncommitted, given.IsAsked));
        await MapOpensAsync(page, hasPlace: false);
        Assert.Contains(page.Toasts.Toasts, t => t.Message == "y.cs has no place on the map.");
    }

    /// <summary>This review has no commit, so the map has to look for the file among the uncommitted ones.</summary>
    [Fact]
    public async Task The_icon_in_a_review_of_uncommitted_files_leads_to_the_uncommitted_file()
    {
        await using var page = await OpenAsync(isList: false, Changed(A), Changed(C));
        await page.ReviewAsync(new() { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = A });
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("Not committed yet.") && h.Contains("2 files"));

        await PressIconAsync(page, C);

        await page.WhenAsync(ShowsActivity);
        Assert.Equal(new BranchActivityFileToShow(page.Ctx.RepositoryId, C, IsUncommitted: true, IsAsked: true), page.Map.FileToShow);
    }

    /// <summary>The outline of what is not committed is the tree of the list, so the folders of this review go there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_review_of_uncommitted_files_has_the_folders_of_the_list_and_gives_them_back(bool isToMap)
    {
        await using var page = await OpenAsync(isList: false, Changed(A), Changed(C));
        var (closed, docs) = (page.Field<HashSet<string>>("_collapsedKeys"), $"changed/{page.Ctx.WorkspaceRepositoryId}/docs");
        await page.OnPageAsync(() => { closed.Add(docs); return Task.CompletedTask; });

        await page.ReviewAsync(new() { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = A });
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("Not committed yet.") && h.Contains("2 files"));
        Assert.Equal([$"changed/{page.Ctx.RepositoryId}/docs"], page.Review.InitialClosed!);
        await ToggleFolderAsync(page, "docs");
        await SelectAsync(page, C);

        if (isToMap)
        {
            await page.Renderer.ClickLabelledAsync("Back to Branch Activity");
            Assert.Equal(new BranchActivityFileToShow(page.Ctx.RepositoryId, C, IsUncommitted: true, IsAsked: false), page.Map.FileToShow);
        }
        else
        {
            await page.OnPageAsync(() => page.Header.OnWorkingChanges.InvokeAsync());
            await page.WhenAsync(ShowsWorking);
            await page.UntilAsync(() => page.Tree.SelectedRow?.FilePath == C, "the file");
        }

        Assert.DoesNotContain(docs, closed);
    }

    /// <summary>The keys are kept. One of a section that does not have the folder would close it there when it appears.</summary>
    [Fact]
    public async Task A_folder_that_is_closed_in_a_review_of_uncommitted_files_is_closed_only_in_its_section()
    {
        await using var page = await OpenAsync(isList: false, Changed(A), Staged(C));
        await page.ReviewAsync(new() { RepositoryId = page.Ctx.RepositoryId, IsUncommitted = true, Path = A });
        await page.WhenAsync(h => ShowsReview(h) && h.Contains("Not committed yet.") && h.Contains("2 files"));
        await ToggleFolderAsync(page, "docs");

        await page.Renderer.ClickLabelledAsync("Back to Branch Activity");

        var closed = page.Field<HashSet<string>>("_collapsedKeys");
        Assert.Contains($"staged/{page.Ctx.WorkspaceRepositoryId}/docs", closed);
        Assert.DoesNotContain($"changed/{page.Ctx.WorkspaceRepositoryId}/docs", closed);
    }
}
