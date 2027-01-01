using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The list of the uncommitted files: what it reads of many files, the search in them, and several selected files.</summary>
public sealed class ChangesListTests
{
    // ---- more files than the page reads at once

    [Fact]
    public async Task Above_the_limit_a_folder_comes_in_pages_while_the_person_scrolls()
    {
        await using var page = await OpenLargeAsync();
        Assert.Empty(page.Reads.Named("GetEntryPageAsync")); // every repository is closed
        Assert.Empty(page.Reads.Named("GetContextAsync"));

        await ToggleAsync(page, GitChangesTreeRowKind.Repository, "graymoon-api");
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.Label == "src"), "the folders of the repository");
        Assert.Empty(PagesOf(page, "src"));
        await ToggleAsync(page, GitChangesTreeRowKind.Folder, "src");
        await ScrollUntilAsync(page, () => FilesOf(page).Count == 450, "every file of the folder");

        var pages = PagesOf(page, "src");
        Assert.Equal(3, pages.Count);
        Assert.All(pages, args => Assert.Equal(200, args[6]));
        Assert.Null(pages[0][5]);
        Assert.Equal(3, pages.Select(args => args[5]).Distinct().Count());
        // None is missing and none is there twice, in the order of a tree that was read as a whole.
        Assert.Equal(Enumerable.Range(0, 450).Select(i => $"src/f{i:0000}.cs"), FilesOf(page));
        Assert.DoesNotContain(page.Tree.Rows, r => r.Kind == GitChangesTreeRowKind.More);
        Assert.Empty(PagesOf(page, "docs"));
        Assert.Empty(page.Reads.Named("GetContextAsync"));
    }

    [Fact]
    public async Task Up_to_the_limit_every_file_is_there_at_once()
    {
        await using var page = await CreateAsync();
        await page.ScanAsync(files: [.. Enumerable.Range(0, 1500).Select(i => Changed($"src/f{i:0000}.cs"))]);
        await page.OpenListAsync();

        Assert.Equal(1500, FilesOf(page).Count);
        Assert.Empty(page.Reads.Named("GetEntryPageAsync"));
    }

    // ---- what the list shows while it reads, and when it could not

    [Fact]
    public async Task A_folder_opens_when_its_first_page_is_there_and_a_still_sign_says_that_it_is_asked_for()
    {
        await using var page = await OpenLargeAsync();
        var held = HoldPages(page);
        var before = Keys(page);

        var opening = ToggleAsync(page, GitChangesTreeRowKind.Repository, "graymoon-api");
        var html = await page.WhenAsync(h => h.Contains("git-changes-tree__wait"));
        Assert.Equal(before, Keys(page));
        Assert.False(page.Tree.Rows.Single(r => r.Label == "graymoon-api").IsExpanded);
        Assert.DoesNotContain("spinner", html[html.IndexOf("git-changes-tree", StringComparison.Ordinal)..]);

        held.SetResult();
        await opening;
        Assert.Contains(page.Tree.Rows, r => r.Label == "src");
        Assert.True(page.Tree.Rows.Single(r => r.Label == "graymoon-api").IsExpanded);
        Assert.DoesNotContain("git-changes-tree__wait", await page.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_second_press_takes_the_first_one_back()
    {
        await using var page = await OpenLargeAsync();
        var held = HoldPages(page);
        var before = Keys(page);

        var opening = ToggleAsync(page, GitChangesTreeRowKind.Repository, "graymoon-api");
        await page.WhenAsync(h => h.Contains("git-changes-tree__wait"));
        await ToggleAsync(page, GitChangesTreeRowKind.Repository, "graymoon-api");
        held.SetResult();
        await opening;

        Assert.Equal(before, Keys(page));
        Assert.False(page.Tree.Rows.Single(r => r.Label == "graymoon-api").IsExpanded);
    }

    [Fact]
    public async Task A_folder_that_could_not_be_read_says_so_in_its_row_and_is_read_again_on_request()
    {
        await using var page = await OpenLargeAsync();
        page.Reads.Answers["GetEntryPageAsync"] = _ => throw new IOException("database is locked");

        await ToggleAsync(page, GitChangesTreeRowKind.Repository, "graymoon-api");
        var failed = page.Tree.Rows.Single(r => r.Label == "graymoon-api");
        Assert.Equal((GitChangesTreeBuilder.NotRead, true, false), (failed.StateText, failed.CanRetry, failed.IsExpanded));
        Assert.Empty(page.Toasts.Toasts);

        page.Reads.Answers.Remove("GetEntryPageAsync");
        await page.OnPageAsync(() => List(page).RetryAsync(failed));
        Assert.Contains(page.Tree.Rows, r => r.Label == "src");
        Assert.DoesNotContain(page.Tree.Rows, r => r.CanRetry || r.StateText is not null);
    }

    [Fact]
    public async Task A_next_page_that_could_not_be_read_keeps_the_files_and_is_not_asked_for_again_by_itself()
    {
        await using var page = await OpenLargeAsync();
        await ToggleAsync(page, GitChangesTreeRowKind.Repository, "graymoon-api");
        await ToggleAsync(page, GitChangesTreeRowKind.Folder, "src");
        page.Reads.Answers["GetEntryPageAsync"] = _ => throw new IOException("database is locked");

        await page.OnPageAsync(() => List(page).LoadMoreAsync(More(page)));
        Assert.Equal((true, 200), (More(page).CanRetry, FilesOf(page).Count));
        var asked = PagesOf(page, "src").Count;
        await ScrollToEndAsync(page);
        Assert.Matches("More files</span>\\s*<span class=\"git-changes-tree__state\"[^>]*>Could not be read<", await page.Renderer.HtmlAsync());
        Assert.Equal(asked, PagesOf(page, "src").Count);

        page.Reads.Answers.Remove("GetEntryPageAsync");
        await page.OnPageAsync(() => List(page).RetryAsync(More(page)));
        Assert.True(FilesOf(page).Count >= 400);
    }

    [Fact]
    public async Task A_search_that_failed_says_so_in_the_list_and_is_made_again_on_request()
    {
        await using var page = await OpenLargeAsync();
        page.Reads.Answers["SearchEntriesAsync"] = _ => throw new IOException("database is locked");

        await page.TypeInSearchAsync("src/");
        await page.WhenAsync(h => h.Contains("The search failed"));
        Assert.Empty(page.Toasts.Toasts);

        page.Reads.Answers.Remove("SearchEntriesAsync");
        await page.OnPageAsync(() => List(page).RetryAsync(Assert.Single(page.Tree.Rows)));
        await page.WhenAsync(h => h.Contains("450 matches"));
        Assert.True(FilesOf(page).Count >= 200);
    }

    [Fact]
    public async Task The_rows_stay_while_the_same_context_is_read_again()
    {
        await using var page = await OpenLargeAsync();
        await ToggleAsync(page, GitChangesTreeRowKind.Repository, "graymoon-api");
        var before = Keys(page);
        var held = HoldPages(page);

        var reading = page.OnPageAsync(() => List(page).RetryAsync(null));
        await page.UntilAsync(() => held.IsAsked, "the question for the pages");
        Assert.Equal(before, await page.Renderer.Dispatcher.InvokeAsync(() => List(page).State.Rows.Select(r => r.Key).ToList()));
        held.SetResult();
        await reading;
        Assert.Equal(before, Keys(page));
    }

    [Fact]
    public async Task The_files_of_a_context_are_gone_at_the_moment_another_one_is_chosen()
    {
        await using var page = await OpenSmallAsync();
        var feature = await page.AddFeatureAsync("other");
        var was = List(page).State;
        Assert.NotEmpty(was.Rows);
        var held = page.Hold<WorkspaceGitChangesSummariesView>();
        page.Reads.Answers["GetContextSummariesAsync"] = _ => held.Task;

        await page.ChooseAsync(feature, () =>
        {
            Assert.Empty(List(page).State.Rows);
            Assert.NotEqual(was.Identity, List(page).State.Identity);
            Assert.Equal(ChangeListPhase.Reading, List(page).State.Phase);
            return Task.CompletedTask;
        });
    }

    // ---- what the list finds

    [Fact]
    public async Task A_file_is_found_in_closed_folders_and_only_on_the_side_that_is_asked_for()
    {
        await using var page = await OpenLargeAsync();
        var id = RepositoryIdOf(page);
        Task<GitChangesTreeRow?> FindAsync(string path, bool? isStaged = null) => page.Renderer.Dispatcher.InvokeAsync(() => List(page).FindAsync(id, path, isStaged));

        Assert.Equal("src/f0007.cs", (await FindAsync("src/f0007.cs"))?.FilePath);
        Assert.Contains(page.Tree.Rows, r => r is { Label: "src", IsExpanded: true });
        Assert.NotNull(await FindAsync("src/f0007.cs", isStaged: false));
        Assert.Null(await FindAsync("src/f0007.cs", isStaged: true));
        Assert.Null(await FindAsync("src/nowhere.cs"));
    }

    // ---- the search in the database

    [Fact]
    public async Task Above_the_limit_the_search_asks_the_database_and_says_how_many_it_found()
    {
        await using var page = await OpenLargeAsync();

        await page.TypeInSearchAsync("src/");
        await page.WhenAsync(h => h.Contains("450 matches"));
        await ScrollUntilAsync(page, () => FilesOf(page).Count == 450, "every match");

        var asked = page.Reads.Named("SearchEntriesAsync");
        Assert.Equal(3, asked.Count);
        Assert.All(asked, args => Assert.Equal(("src/", 200), ((string)args[2]!, (int)args[4]!)));
        Assert.Equal(Enumerable.Range(0, 450).Select(i => $"src/f{i:0000}.cs"), FilesOf(page));
        Assert.Empty(page.Reads.Named("GetContextAsync"));
    }

    [Fact]
    public async Task A_search_that_finds_nothing_says_so_and_without_it_the_tree_is_as_before()
    {
        await using var page = await OpenLargeAsync();
        await ToggleAsync(page, GitChangesTreeRowKind.Repository, "graymoon-api");
        await page.UntilAsync(() => page.Tree.Rows.Any(r => r.Label == "src"), "the folders of the repository");
        var before = page.Tree.Rows.Select(r => r.Key).ToList();

        await page.TypeInSearchAsync("nowhere");
        await page.WhenAsync(h => h.Contains("No changes match the current filter.") && h.Contains("0 matches"));
        Assert.Empty(page.Tree.Rows);

        await page.TypeInSearchAsync("");
        await page.WhenAsync(h => !h.Contains("matches"));
        Assert.Equal(before, page.Tree.Rows.Select(r => r.Key));
    }

    // ---- several selected files

    [Fact]
    public async Task Ctrl_adds_a_file_to_the_selected_one_and_takes_it_away_again()
    {
        await using var page = await OpenSmallAsync();

        await PressAsync(page, "src/a.cs");
        Assert.Empty(await SelectedAsync(page));
        await PressAsync(page, "src/c.cs", ctrl: true);
        Assert.Equal(["src/a.cs", "src/c.cs"], await SelectedAsync(page));
        await PressAsync(page, "src/c.cs", ctrl: true);
        Assert.Equal(["src/a.cs"], await SelectedAsync(page));
        await PressAsync(page, "src/d.cs");
        Assert.Empty(await SelectedAsync(page));
        Assert.Equal("src/d.cs", page.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task Shift_selects_from_the_last_press_to_this_one_and_again_from_the_same_start()
    {
        await using var page = await OpenSmallAsync();

        await PressAsync(page, "src/b.cs");
        await PressAsync(page, "src/d.cs", shift: true);
        Assert.Equal(["src/b.cs", "src/c.cs", "src/d.cs"], await SelectedAsync(page));
        await PressAsync(page, "src/a.cs", shift: true);
        Assert.Equal(["src/a.cs", "src/b.cs"], await SelectedAsync(page));
        // The open file is the one that was pressed last.
        Assert.Equal("src/a.cs", page.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task The_button_of_a_selected_file_stands_for_all_of_them_and_that_of_another_one_for_itself()
    {
        await using var page = await OpenSmallAsync();
        await PressAsync(page, "src/a.cs");
        Assert.DoesNotContain("Stage selected", await page.Renderer.HtmlAsync());

        await PressAsync(page, "src/b.cs", ctrl: true);
        var html = await page.Renderer.HtmlAsync();
        Assert.Equal(2, html.Split("title=\"Stage selected\"").Length - 1);
        Assert.Equal(2, html.Split("title=\"Undo selected\"").Length - 1);
        Assert.Equal(2, html.Split("title=\"Stage\"").Length - 1);

        await page.OnPageAsync(() => page.Tree.OnStageSelected.InvokeAsync());
        await page.UntilAsync(() => page.Mutations.Count > 0, "the stage");
        Assert.Equal(["src/a.cs", "src/b.cs"], ((IReadOnlyList<string>)Assert.Single(page.Operations.Named("StageAsync"))[4]!).Order());
    }

    // ---- what the tests do

    private static IChangeListSource List(ChangesPageFixture page) => page.Page.WorkingList;

    private static int RepositoryIdOf(ChangesPageFixture page) => page.Field<WorkspaceGitChangesView>("_view").Repositories.Single().RepositoryId;

    private static List<string> Keys(ChangesPageFixture page) => page.Tree.Rows.Select(r => r.Key).ToList();

    private static GitChangesTreeRow More(ChangesPageFixture page) => page.Tree.Rows.Single(r => r.Kind == GitChangesTreeRowKind.More);

    /// <summary>The pages wait for the test. Later ones do not.</summary>
    private static HeldPages HoldPages(ChangesPageFixture page)
    {
        var held = new HeldPages(page.Hold());
        page.Reads.Answers["GetEntryPageAsync"] = args => ReadAsync(args);
        return held;

        async Task<GitChangesEntryPage> ReadAsync(object?[] args)
        {
            held.IsAsked = true;
            await held.Source.Task;
            return await page.Reads.Inner!.GetEntryPageAsync((int)args[0]!, (WorkspaceFeatureContextId)args[1]!, (int)args[2]!, (bool)args[3]!, (string)args[4]!, (string?)args[5], (int)args[6]!, (string?)args[7], (CancellationToken)args[8]!);
        }
    }

    private sealed class HeldPages(TaskCompletionSource source)
    {
        public TaskCompletionSource Source => source;
        public bool IsAsked { get; set; }
        public void SetResult() => source.SetResult();
    }


    private static async Task<ChangesPageFixture> OpenSmallAsync()
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: [Changed("src/a.cs"), Changed("src/b.cs"), Changed("src/c.cs"), Changed("src/d.cs")]);
        await page.OpenListAsync();
        return page;
    }

    private static async Task<ChangesPageFixture> OpenLargeAsync()
    {
        var page = await CreateAsync();
        Assert.Equal((1500, 200), (Options(page).FullHydrationMaxEntries, Options(page).TreePageSize));
        page.KeepInBrowser();
        await page.ScanAsync(files: [.. Enumerable.Range(0, 450).Select(i => Changed($"src/f{i:0000}.cs")), .. Enumerable.Range(0, 1051).Select(i => Changed($"docs/d{i:0000}.md"))]);
        await page.OpenListAsync();
        return page;
    }

    private static GitChangesOptions Options(ChangesPageFixture page) => page.Ctx.Resolve<IOptions<GitChangesOptions>>().Value;

    private static List<object?[]> PagesOf(ChangesPageFixture page, string prefix) =>
        page.Reads.Named("GetEntryPageAsync").Where(args => (string)args[4]! == prefix).ToList();

    private static List<string> FilesOf(ChangesPageFixture page) =>
        page.Tree.Rows.Where(r => r.Kind == GitChangesTreeRowKind.File).Select(r => r.FilePath!).ToList();

    private static Task ToggleAsync(ChangesPageFixture page, GitChangesTreeRowKind kind, string label) =>
        page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(page.Tree.Rows.Single(r => r.Kind == kind && r.Label == label)));

    private static Task PressAsync(ChangesPageFixture page, string path, bool ctrl = false, bool shift = false) =>
        page.OnPageAsync(() => page.Tree.OnSelectFile.InvokeAsync(new GitChangesFileSelectEventArgs(page.Tree.Rows.Single(r => r.FilePath == path), ctrl, shift)));

    /// <summary>The files that the page draws as some of several.</summary>
    private static async Task<List<string>> SelectedAsync(ChangesPageFixture page)
    {
        var marked = (await page.Renderer.HtmlAsync()).Split("git-changes-tree__row--multi-selected").Length - 1;
        var selected = page.Tree.Rows.Where(page.Tree.IsMultiSelected).Select(r => r.FilePath!).ToList();
        Assert.Equal(selected.Count, marked);
        return selected;
    }

    /// <summary>The person scrolls to the end, again and again, as long as the list gets longer.</summary>
    private static async Task ScrollUntilAsync(ChangesPageFixture page, Func<bool> isSo, string what)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (await page.Renderer.Dispatcher.InvokeAsync(isSo))
                return;
            await ScrollToEndAsync(page);
            await Task.Delay(10);
        }

        Assert.Fail("It did not happen: " + what);
    }

    private static Task ScrollToEndAsync(ChangesPageFixture page) => page.OnPageAsync(() =>
    {
        if (page.Browser.Calls.LastOrDefault(c => c.Name == "grayMoonVirtualScroll.attach").Args?[1] is DotNetObjectReference<HistoricalChangesRows> list)
            list.Value.OnVirtualScroll(Math.Max(0, page.Tree.Rows.Count * 28 - 560), 560, 0);
        return Task.CompletedTask;
    });
}
