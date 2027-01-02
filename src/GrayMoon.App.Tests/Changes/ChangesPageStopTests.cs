using System.Reflection;
using System.Text.RegularExpressions;
using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.Components;
using static GrayMoon.App.Tests.Changes.ChangesPageFixture;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The page at Now and at a commit: the list, the open file and the steps belong to the stop at which the timeline is.</summary>
[Trait("Category", "Slow")]
public sealed class ChangesPageStopTests
{
    private const string Work = "src/work.cs", Old = "src/old.cs";
    private const string Action = "title=\"(Stage|Unstage|Undo)\\b";

    private static FakeHistory History(ChangesPageFixture page) => (FakeHistory)page.Reviews.Inner!;

    /// <summary>The page at Now with one changed file, and a commit with these.</summary>
    private static async Task<ChangesPageFixture> OpenAsync(params string[] ofTheCommit)
    {
        var page = await CreateAsync();
        await page.ScanAsync(files: Changed(Work));
        var history = History(page).Changed(FakeHistory.ApiRange, [.. ofTheCommit.Select(path => FakeHistory.Change(path))]);
        foreach (var path in ofTheCommit)
            history.Put(FakeHistory.Parent, path, "before").Put(FakeHistory.Commit, path, "after of " + path);
        await page.OpenListAsync();
        await page.OpenMapAsync();
        return page;
    }

    private static Task ShowsRowAsync(ChangesPageFixture page, string path) =>
        page.UntilAsync(() => page.Tree.Rows.Any(r => r.FilePath == path), "the row of " + path);

    private static (string? Path, bool IsShown) Open(ChangesPageFixture page) => page.Field<ChangesPageState>("_page") is var state ? (state.File?.Path, state.IsFileShown) : default;

    /// <summary>The files of the commit come late, once before the page is back at Now and once after it. Every render is looked at, and a render of both lists, or of one with the actions of the other, would be seen.</summary>
    [Fact]
    public async Task From_a_commit_to_now_and_back_no_render_has_an_action_on_a_row_of_the_commit()
    {
        await using var page = await OpenAsync(Old);
        Assert.Matches(Action, await page.Renderer.HtmlAsync()); // what is looked for is there at Now
        var renders = new Recorded<string>();
        var before = page.Renderer.OnDrawn!;
        page.Renderer.OnDrawn = html =>
        {
            renders.Add(html);
            before(html);
        };

        for (var i = 0; i < 4; i++)
        {
            var files = History(page).Hold("repo:api");
            await page.TellAsync(At());
            await page.WhenAsync(h => h.Contains("Add &lt;b&gt;things", StringComparison.Ordinal) || h.Contains("Add <b>things", StringComparison.Ordinal)); // the head of the commit
            var isLate = i % 2 == 1;
            if (!isLate)
            {
                files.SetResult();
                await ShowsRowAsync(page, Old);
            }

            await page.TellAsync(AtNow);
            files.TrySetResult();
            await ShowsRowAsync(page, Work);
            await page.WhenAsync(h => Regex.IsMatch(h, Action));
        }

        await page.Renderer.HtmlAsync();
        var all = renders.ToList();
        Assert.Contains(all, h => h.Contains(">old.cs<", StringComparison.Ordinal));
        Assert.Contains(all, h => Regex.IsMatch(h, Action));
        // Of a render that is wrong: what it has of both stops.
        Assert.Empty(all.Where(h => h.Contains(">old.cs<", StringComparison.Ordinal) && (Regex.IsMatch(h, Action) || h.Contains(">work.cs<", StringComparison.Ordinal) || !Regex.IsMatch(h, HiddenBox)))
            .Select(h => string.Join(" | ", Regex.Matches(h, Action + "[^\"]*\"|>(old|work)\\.cs<|git-changes-workspace-commit\"|inert").Select(m => m.Value))));
    }

    /// <summary>The search hides the open file. The steps go on from its place among all files, and it stays open.</summary>
    [Theory]
    [InlineData("src/b.cs", "a.cs or index", +1, "index.html")]
    [InlineData("src/b.cs", "a.cs or index", -1, "src/a.cs")]
    [InlineData("src/a.cs", "b.cs or index", +1, "src/b.cs")]
    [InlineData("index.html", "src", -1, "src/b.cs")]
    public async Task The_steps_go_on_from_a_file_that_the_search_hides(string open, string search, int way, string expected)
    {
        await using var page = await OpenAsync("index.html", "src/a.cs", "src/b.cs");
        await page.GoToCommitAsync();
        await ShowsRowAsync(page, open);
        await page.OpenFileAsync(open);
        await page.TypeInSearchAsync(search);
        await page.UntilAsync(() => page.Tree.Rows.All(r => r.FilePath != open), "the file is hidden");
        Assert.Equal((open, true), Open(page));

        await page.CallAsync("WalkOnAsync", way);

        Assert.Equal((expected, true), Open(page));
        Assert.Equal(expected, page.Tree.SelectedRow?.FilePath);
    }

    /// <summary>None is shown after it, so the walk leaves this stop: it does not begin again with the first one.</summary>
    [Fact]
    public async Task After_the_last_file_that_the_search_shows_the_walk_goes_to_the_next_stop()
    {
        await using var page = await OpenAsync("index.html", "src/a.cs", "src/b.cs");
        await page.GoToCommitAsync();
        await ShowsRowAsync(page, "src/b.cs");
        await page.OpenFileAsync("src/b.cs");
        await page.TypeInSearchAsync("a.cs");
        await page.UntilAsync(() => page.Tree.Rows.All(r => r.FilePath != "src/b.cs"), "the file is hidden");

        var walk = page.CallAsync("WalkOnAsync", +1);
        await page.UntilAsync(() => page.Browser.Commands.Contains("next()"), "the map goes on");
        Assert.Equal("src/b.cs", Open(page).Path);
        await page.TypeInSearchAsync("");
        await page.ReportAsync(AtNow);
        await walk;

        Assert.Equal((Work, true), Open(page));
    }

    [Fact]
    public async Task At_now_a_step_goes_to_a_file_that_came_while_another_one_was_open()
    {
        await using var page = await OpenAsync(Old);
        await page.OpenFileAsync(Work);
        await page.ScanAsync(files: [Changed(Work), Changed("src/zebra.cs")]);
        await ShowsRowAsync(page, "src/zebra.cs");

        await page.CallAsync("WalkOnAsync", +1);

        Assert.Equal(("src/zebra.cs", true), Open(page));
        Assert.Equal("src/zebra.cs", page.Tree.SelectedRow?.FilePath);
    }

    private static readonly string Another = GrayMoon.App.Tests.Activity.Rig.Sha("another");

    /// <summary>The second step is another commit, and it has this file and not that of the commit before.</summary>
    private static void NextCommitHas(ChangesPageFixture page, string path)
    {
        page.Reviews.Answers["OpenStepAsync"] = args => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.Ok, FakeHistory.Moment((int)args[3]! == 2 ? Another : FakeHistory.Commit) with
        {
            WorkspaceId = (int)args[0]!, ContextId = (GrayMoon.Application.Features.WorkspaceFeatureContextId)args[1]!,
        }));
        var changes = History(page).Changes;
        changes[0] = changes[0] with { Files = [FakeHistory.Change(path)] };
    }

    /// <summary>The list goes from commit to commit in one change each: it is never empty or blocked in between, and it is the same one on the screen, so it stays where it was scrolled.</summary>
    [Fact]
    public async Task While_commits_are_played_the_list_goes_with_them()
    {
        const string next = "src/next.cs";
        await using var page = await OpenAsync(Old);
        await page.ReportAsync(Playing());
        await ShowsRowAsync(page, Old);
        var tree = page.Tree;
        var renders = new Recorded<string>();
        var before = page.Renderer.OnDrawn!;
        page.Renderer.OnDrawn = html =>
        {
            renders.Add(html);
            before(html);
        };

        NextCommitHas(page, next);
        var files = History(page).Hold("repo:api");
        await page.TellAsync(Playing(2, Another));
        Assert.Contains(page.Tree.Rows, r => r.FilePath == Old);
        files.SetResult();
        await ShowsRowAsync(page, next);

        await page.Renderer.HtmlAsync();
        Assert.Same(tree, page.Tree);
        Assert.All(renders.ToList(), h => Assert.True(h.Contains(">old.cs<", StringComparison.Ordinal) ^ h.Contains(">next.cs<", StringComparison.Ordinal)));
        Assert.DoesNotContain(renders.ToList(), h => h.Contains("aria-busy=\"true\"", StringComparison.Ordinal));

        // It rests there: the same list.
        await page.ReportAsync(At(2, Another));
        Assert.Same(tree, page.Tree);
        Assert.Contains(page.Tree.Rows, r => r.FilePath == next);
    }

    /// <summary>The next commit would take the file away. So the map goes to the commit of the list, which can be one that it has passed, and rests there.</summary>
    [Fact]
    public async Task A_file_that_is_opened_while_commits_are_played_is_that_of_the_list_and_the_playback_waits_there()
    {
        await using var page = await OpenAsync(Old);
        page.Browser.Answer("goTo", _ => true);
        await page.ReportAsync(Playing());
        await ShowsRowAsync(page, Old);
        NextCommitHas(page, Old);
        var files = History(page).Hold("repo:api");
        await page.TellAsync(Playing(2, Another));

        await page.OpenFileAsync(Old);

        Assert.Equal([FakeHistory.ApiId, FakeHistory.Commit], page.Browser.Calls.Single(c => c.Name == "goTo").Args);
        await page.ReportAsync(Playing(2, Another)); // one that was on its way
        files.SetResult();
        await page.ReportAsync(At());
        Assert.Equal((Old, true), Open(page));
        await page.UntilAsync(() => page.ShownTexts.LastOrDefault() == "after of " + Old, "the text of the commit");
    }

    /// <summary>The browser can tell a double click as two presses of the icon.</summary>
    [Fact]
    public async Task The_same_file_that_is_opened_twice_is_read_once()
    {
        await using var page = await OpenAsync(Old);
        await page.WhenHistoriesAreKnownAsync();
        await page.OpenFileAsync(Work);
        await page.OpenFileAsync(Work);
        Assert.Single(page.Worker.Named("GetDiffAsync"));

        await page.GoToCommitAsync();
        await ShowsRowAsync(page, Old);
        await page.OpenFileAsync(Old);
        await page.OpenFileAsync(Old);
        await page.UntilAsync(() => page.ShownTexts.Contains("after of " + Old), "the file of the commit");

        Assert.Single(page.Reviews.Named("GetFileDiffAsync"), args => ((HistoricalFile)args[1]!).Change.Path == Old);
    }

    /// <summary>What a commit has is at no place on this computer, so the path is the one in the repository.</summary>
    [Fact]
    public async Task At_a_commit_the_path_in_the_repository_is_copied()
    {
        await using var page = await OpenAsync(Old, "src/other.cs");
        await page.GoToCommitAsync();
        await ShowsRowAsync(page, Old);

        await page.OnPageAsync(() => page.Tree.OnCopyPath.InvokeAsync(page.RowOf(Old)));
        await page.OnPageAsync(() => page.Tree.OnCopyPath.InvokeAsync(page.Tree.Rows.Single(r => r.Kind == GitChangesTreeRowKind.Folder)));

        Assert.Equal([Old, $"{Old}\nsrc/other.cs"], page.Browser.Calls.Where(c => c.Name == "navigator.clipboard.writeText").Select(c => (string)c.Args[0]!));
    }

    /// <summary>The commit was amended while its file was read. The message is above the file, and its button can be pressed there.</summary>
    [Fact]
    public async Task A_message_of_the_map_is_above_the_open_file_too()
    {
        await using var page = await OpenAsync(Old);
        await page.GoToCommitAsync();
        await ShowsRowAsync(page, Old);
        await page.OpenFileAsync(Old);

        await page.ReportAsync(At(0) with { Notice = "rewritten" });

        var html = await page.WhenAsync(h => h.Contains("is no longer on the branch: its history was rewritten"));
        Assert.True(ShowsFile(html));
        var (message, map) = (html.IndexOf("is no longer on the branch: its history", StringComparison.Ordinal), html.IndexOf("class=\"branch-activity__view\" inert", StringComparison.Ordinal));
        Assert.True(message >= 0 && map > message, "the message is not in the covered map");
        Assert.Matches("class=\"changes-stage__map\">", html);

        // One row for the messages, and one for the map and the file.
        static string Rule(string file, string selector) => Documents.FileTreeLookTests.Rule(Documents.FileTreeLookTests.Css(file), selector);
        Assert.Contains("grid-template: auto minmax(0, 1fr) / minmax(0, 1fr);", Rule("git-changes.css", ".changes-stage"), StringComparison.Ordinal);
        Assert.Contains("grid-row: 2;", Rule("git-changes.css", ".changes-stage__file"), StringComparison.Ordinal);
        Assert.Contains("grid-row: 2;", Rule("branch-activity.css", ".branch-activity__view"), StringComparison.Ordinal);
        Assert.Contains("grid-row: 1;", Rule("branch-activity.css", ".branch-activity > .gm-strips"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The list of a commit that was left is not the one that is looked through for the file. The report of the map is answered while the repository is still read:
    /// the script sends the next one only after that, and the page would not hear of the next step.
    /// </summary>
    [Fact]
    public async Task A_file_that_waits_for_its_repository_stays_open_and_is_marked_when_it_is_read()
    {
        await using var page = await OpenAsync(Work);
        await page.GoToCommitAsync();
        await ShowsRowAsync(page, Work);
        await page.OpenFileAsync(Work);
        var files = History(page).Hold("repo:api");

        await page.GoToCommitAsync(At(comparison: "branch")).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((Work, true), Open(page));
        Assert.Null(page.Tree.SelectedRow);

        files.SetResult();
        await page.UntilAsync(() => page.Tree.SelectedRow is { FilePath: Work, IsOfCommit: true }, "the row is marked");
        await page.UntilAsync(() => page.ShownTexts.LastOrDefault() == "after of " + Work, "the file as it was in the commit");
    }

    /// <summary>"First" goes there from any commit, and "Previous" from the first one. The list and the text of the commit before do not stay.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    public async Task The_start_of_the_branch_is_a_stop_of_its_own(int from, bool isFileOpen)
    {
        await using var page = await OpenAsync(Old);
        History(page).Put(FakeHistory.Parent, Old, "as the branch began");
        await page.GoToCommitAsync(At(from));
        await ShowsRowAsync(page, Old);
        if (isFileOpen)
        {
            await page.OpenFileAsync(Old);
            await page.UntilAsync(() => page.ShownTexts.LastOrDefault() == "after of " + Old, "the file of the commit");
        }

        await page.ReportAsync(AtStart);

        var html = await page.WhenAsync(h => h.Contains(">Before the first commit<", StringComparison.Ordinal) && h.Contains(">Start of the branch<", StringComparison.Ordinal));
        Assert.DoesNotContain("git-changes-tree__row", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(Action, html);
        if (!isFileOpen)
            return;

        Assert.Equal((Old, false), Open(page)); // it was a file of the commit
    }

    /// <summary>The open file belongs to its stop. At another one no file is selected, and the map shows what the stop is. A newer comparison of the same commit is no other stop.</summary>
    [Theory]
    [InlineData("next commit")]
    [InlineData("now")]
    [InlineData("start")]
    [InlineData("playing")]
    public async Task At_another_stop_the_map_takes_the_place_of_the_file(string to)
    {
        await using var page = await OpenAsync(Old);
        await page.GoToCommitAsync();
        await ShowsRowAsync(page, Old);
        await page.OpenFileAsync(Old);
        await page.ReportAsync(At(comparison: "branch"));
        Assert.Equal((Old, true), Open(page));

        await page.ReportAsync(to switch { "now" => AtNow, "start" => AtStart, "playing" => Playing(), _ => At(2, GrayMoon.App.Tests.Activity.Rig.Sha("another")) });

        Assert.Equal((Old, false), Open(page));
        Assert.False(ShowsFile(await page.Renderer.HtmlAsync()));
    }

    /// <summary>The icon in the details does what the one in the list does, and the name opens a file only while the viewer is shown.</summary>
    [Fact]
    public async Task A_file_of_the_details_is_opened_by_its_icon_and_leads_back_to_the_map()
    {
        await using var page = await OpenAsync(Old, "src/other.cs");
        await page.GoToCommitAsync();
        await ShowsRowAsync(page, Old);
        Task ClickAsync(string path, bool isIcon) => page.CallAsync("OnFileOfDetailsAsync", new BranchActivityFileClick(FakeHistory.ApiId, path, isIcon));

        await ClickAsync(Old, isIcon: false);
        Assert.Null(Open(page).Path); // the map selects it
        Assert.Contains(page.Browser.Commands, c => c.StartsWith("select(", StringComparison.Ordinal) && c.Contains(Old, StringComparison.Ordinal));
        await ClickAsync(Old, isIcon: true);
        Assert.Equal((Old, true), Open(page));
        await ClickAsync("src/other.cs", isIcon: false);
        Assert.Equal(("src/other.cs", true), Open(page));
        await ClickAsync("src/other.cs", isIcon: true);
        Assert.Equal(("src/other.cs", false), Open(page));
    }

    /// <summary>It is the choice of the map, and its button is there over an open file too.</summary>
    [Fact]
    public async Task Theatre_can_be_switched_over_an_open_file_and_in_full_page()
    {
        await using var page = await OpenAsync(Old);
        await page.OpenFileAsync(Work);
        await page.Renderer.ClickLabelledAsync("Full page");

        await page.Renderer.ClickLabelledAsync("Theatre");

        Assert.Equal(["setTheatre(false)"], page.Browser.Commands.Where(c => c.StartsWith("setTheatre", StringComparison.Ordinal)));
        Assert.Equal((Work, true), Open(page));
    }

    [Fact]
    public async Task A_working_file_is_left_when_the_page_leaves_now_and_stays_when_commits_arrive()
    {
        await using var page = await OpenAsync(Old);
        await page.OpenFileAsync(Work);
        await page.ReportAsync(AtNow with { IsNow = false, Stop = new(true, false, true, null) });
        await page.ReportAsync(AtNow);
        Assert.Equal((Work, true), Open(page));

        await page.GoToCommitAsync();

        Assert.Equal((Work, false), Open(page));
    }

    /// <summary>The Worker takes its time at Now. The text on screen is the one of Now meanwhile, so nothing says that it is of another stop.</summary>
    [Fact]
    public async Task Back_at_now_nothing_says_that_the_text_is_from_another_stop()
    {
        const string NotHere = "Not in this commit";
        await using var page = await OpenAsync(Old);
        await page.OpenFileAsync(Work);
        await page.GoToCommitAsync();
        await page.Renderer.ClickLabelledAsync("File");
        await page.WhenAsync(h => h.Contains(NotHere + " - shown as at")); // with the last text
        await page.ReportAsync(At(comparison: "branch"));
        Assert.Equal((Work, true), Open(page)); // it is a file of this commit now
        var held = page.Hold<GitChangesDiffResult>();
        page.Worker.Answers["GetDiffAsync"] = _ => held.Task;
        var reads = page.Worker.Named("GetDiffAsync").Count;

        await page.TellAsync(AtNow);
        await page.WhenAsync(h => !ShowsFile(h));
        await page.OnPageAsync(() => { _ = page.Buttons.IsFileShownChanged.InvokeAsync(true); return Task.CompletedTask; });
        await page.UntilAsync(() => page.Worker.Named("GetDiffAsync").Count > reads, "the file is read again");

        Assert.DoesNotContain(NotHere, await page.Renderer.HtmlAsync(), StringComparison.Ordinal);
        Assert.Equal((Work, true), Open(page));
    }

    /// <summary>A commit that is played reports many times a second. Only the timeline and the panel are rendered for that, and the text that is typed stays as it is.</summary>
    [Fact]
    public async Task Steps_that_are_played_do_not_render_the_page()
    {
        await using var page = await OpenAsync(Old);
        await page.ReportAsync(Playing());
        await ShowsRowAsync(page, Old); // the list of the commit is one render of the page
        // What the page does when it opens renders it too.
        await page.WhenHistoriesAreKnownAsync();
        await page.WaitForEarlierJobsAsync();
        var renders = CountRenders(page);

        for (var step = 1; step <= 3; step++)
            await page.ReportAsync(Playing() with { Playback = Playing().Playback with { StepCount = 3 + step } });

        Assert.Equal(0, renders());
        await page.OnPageAsync(() => page.Buttons.IsFullPageChanged.InvokeAsync(true));
        Assert.NotEqual(0, renders()); // it counts
    }

    /// <summary>In the same turn as the list, and before the files of the commit are there: what is selected is what an action would take.</summary>
    [Fact]
    public async Task What_is_selected_ends_in_the_turn_in_which_the_page_leaves_now()
    {
        const string more = "lib/more.cs";
        await using var page = await CreateAsync();
        await page.ScanAsync(files: [Changed(Work), Changed(more)]);
        History(page).Changed(FakeHistory.ApiRange, FakeHistory.Change(Old));
        await page.OpenListAsync();
        await page.OpenMapAsync();
        await page.SelectAsync(Work);
        await page.SelectAsync(more, isMore: true);
        Assert.Equal(2, page.Field<HashSet<string>>("_multiSelectedKeys").Count);
        Assert.NotNull(page.Field<GitChangesTreeRow?>("_selectedRow"));
        var files = History(page).Hold("repo:api");

        await page.OnPageAsync(() =>
        {
            _ = page.Map.OnReport(page.MapNumber, At());
            Assert.False(page.Field<ChangesPageState>("_page").Stop.IsNow);
            Assert.Empty(page.Field<HashSet<string>>("_multiSelectedKeys"));
            Assert.Null(page.Field<GitChangesTreeRow?>("_selectedRow"));
            return Task.CompletedTask;
        });

        files.SetResult();
        await ShowsRowAsync(page, Old);
        await page.GoToNowAsync();
        Assert.Empty(page.Field<HashSet<string>>("_multiSelectedKeys"));
    }

    /// <summary>Commits arrive at Now: the list is still the one of the working files, and the person can be in the middle of a choice.</summary>
    [Fact]
    public async Task Commits_that_arrive_at_now_leave_the_selection_and_the_closed_folders()
    {
        const string more = "lib/more.cs", closed = "docs/closed.md";
        await using var page = await CreateAsync();
        await page.ScanAsync(files: [Changed(Work), Changed(more), Changed(closed)]);
        await page.OpenListAsync();
        await page.OpenMapAsync();
        await page.SelectAsync(closed);
        await page.OnPageAsync(() => page.Tree.OnToggleExpand.InvokeAsync(page.Tree.Rows.Single(r => r.Kind == GitChangesTreeRowKind.Folder && r.Label == "docs")));
        await page.SelectAsync(Work);
        await page.SelectAsync(more, isMore: true);
        var (selected, reveal) = (page.Field<HashSet<string>>("_multiSelectedKeys").ToHashSet(), page.Field<GitChangesTreeReveal>("_reveal"));
        Assert.Equal(2, selected.Count);
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == closed);

        await page.ReportAsync(AtNow with { IsNow = false, Stop = new(true, false, true, null) });
        Assert.Equal((true, false, true), page.Field<ChangesPageState>("_page").Stop is var stop ? (stop.IsNow, stop.IsArrived, stop.IsPlaying) : default);
        await page.ReportAsync(AtNow);
        await page.WaitForEarlierJobsAsync();

        Assert.Equal(selected, page.Field<HashSet<string>>("_multiSelectedKeys"));
        Assert.Equal(reveal, page.Field<GitChangesTreeReveal>("_reveal"));
        Assert.DoesNotContain(page.Tree.Rows, r => r.FilePath == closed);
    }

    private static Func<int> CountRenders(ChangesPageFixture page)
    {
        var (count, field) = (0, typeof(ComponentBase).GetField("_renderFragment", BindingFlags.Instance | BindingFlags.NonPublic)!);
        var render = (RenderFragment)field.GetValue(page.Page)!;
        field.SetValue(page.Page, (RenderFragment)(builder =>
        {
            count++;
            render(builder);
        }));
        return () => count;
    }
}
