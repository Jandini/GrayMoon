using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using static GrayMoon.App.Tests.HistoricalChanges.FakeHistory;

namespace GrayMoon.App.Tests.HistoricalChanges;

/// <summary>The historical Changes view without a browser: what it shows, which side it reads, and that it offers no way to change anything.</summary>
public sealed class HistoricalChangesViewTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private static FakeHistory TwoFiles(bool ignoresCancellation = false) => new FakeHistory { IgnoresCancellation = ignoresCancellation }
        .Changed(ApiRange, Change("src/a.cs"), Change("src/b.cs"))
        .Changed(WebRange, Change("index.html", GitChangeKind.Deleted))
        .Put(Parent, "src/a.cs", "a before").Put(Commit, "src/a.cs", "a after")
        .Put(Parent, "src/b.cs", "b before").Put(Commit, "src/b.cs", "b after")
        .Put(WebRange.FromSha!, "index.html", "web before");

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++)
            await Task.Delay(25);
        Assert.True(condition());
    }

    [Fact]
    public async Task The_files_of_the_commit_are_a_tree_without_any_action()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();

        Assert.Contains("a.cs", html);
        Assert.DoesNotContain("index.html", html);
        Assert.Contains("git-changes-tree__status", html);
        foreach (var action in new[] { "git-changes-tree__actions", "Stage", "Undo", "Discard", "multi-selected", "Changed</", "draggable", "contextmenu", "textarea" })
            Assert.DoesNotContain(action, html);
        Assert.False(rig.Tree.OnStage.HasDelegate || rig.Tree.OnUnstage.HasDelegate || rig.Tree.OnDiscard.HasDelegate || rig.Tree.OnStageSelected.HasDelegate
            || rig.Tree.OnUnstageSelected.HasDelegate || rig.Tree.OnDiscardSelected.HasDelegate || rig.Tree.OnStageAllChanged.HasDelegate
            || rig.Tree.OnUnstageAllStaged.HasDelegate || rig.Tree.OnDiscardAllChanged.HasDelegate);
    }

    /// <summary>The text of the line above the tree, as it is read aloud; empty without the line.</summary>
    private static string HeadOf(string html)
    {
        var head = System.Text.RegularExpressions.Regex.Match(html, "<div class=\"branch-activity-panel__switches\">(.*?</button>)\\s*</div>\\s*<div", System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value;
        var heard = System.Text.RegularExpressions.Regex.Replace(head, "<span[^>]*aria-hidden=\"true\"[^>]*>[^<]*</span>", "");
        return System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(heard, "<[^>]*>", " "), "\\s+", " ").Trim();
    }

    [Fact]
    public async Task The_line_above_the_tree_has_the_comparison_the_number_of_files_and_the_way_back()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("src/a.cs"), Change("src/b.cs"), Change("src/new.cs", GitChangeKind.Added));
        await using var rig = new ViewRig(history);
        var moment = Moment();
        await rig.ShowAsync(moment).WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();

        // The letters are in the header of the page.
        Assert.Equal("This commit Branch to here 3 files Back", HeadOf(html));
        Assert.Matches("title=\"What the commit changed\"[^>]*aria-pressed=\"true\"|aria-pressed=\"true\"[^>]*title=\"What the commit changed\"", html);
        Assert.Matches("<button[^>]*title=\"Back \\(Esc\\)\" aria-label=\"Back to Branch Activity\" aria-keyshortcuts=\"Escape\"", html);

        // A search shows some of them, and the line says so.
        await rig.ChangeAsync(moment, filter: "new.cs").WaitAsync(Limit);
        Assert.Equal("This commit Branch to here 1 of 3 files Back", HeadOf(await rig.Renderer.HtmlAsync()));
        // Nothing to count, and the way back is there all the same.
        await using var none = new ViewRig(new FakeHistory().Changed(ApiRange));
        await none.ShowAsync(Moment()).WaitAsync(Limit);
        Assert.Equal("This commit Branch to here Back", HeadOf(await none.Renderer.HtmlAsync()));
    }

    [Fact]
    public async Task While_the_files_are_read_the_way_back_is_there()
    {
        var history = TwoFiles();
        var held = history.Hold("repo:api");
        await using var rig = new ViewRig(history);
        var showing = rig.ShowAsync(Moment());
        await WaitAsync(() => history.TreeReads == 1);

        Assert.Equal("This commit Branch to here Back", HeadOf(await rig.Renderer.HtmlAsync()));
        held.SetResult();
        await showing.WaitAsync(Limit);
    }

    [Fact]
    public async Task A_side_commit_cannot_be_compared_with_the_branch()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment(isSide: true), HistoricalComparison.BranchToHere).WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();

        Assert.Matches("<button[^>]*(title=\"The Workspace was never in the state of this commit\"[^>]* disabled|disabled[^>]*title=\"The Workspace was never)[^>]*>Branch to here<", html);
        Assert.Matches("<button[^>]*aria-pressed=\"true\"[^>]*>This commit<", html);
    }

    /// <summary>The index of the row the tree was asked to scroll to, and that row.</summary>
    private static List<string?> Shown(ViewRig rig) =>
        rig.Js.Named("scrollSelectedGitChangesRowIntoView").Select(a => rig.Tree.Rows.ElementAt((int)a[0]!).FilePath).ToList();

    [Fact]
    public async Task The_tree_shows_the_file_that_next_and_previous_change_go_to()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment(), HistoricalComparison.BranchToHere).WaitAsync(Limit);

        for (var i = 0; i < 3; i++)
            await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
        await rig.DoAsync(v => v.GoToPreviousChangeAsync()).WaitAsync(Limit);

        Assert.Equal(["src/a.cs", "src/b.cs", "index.html", "src/b.cs"], Shown(rig));
        // A file the person clicked is in view already.
        await rig.ClickFileAsync("src/a.cs").WaitAsync(Limit);
        Assert.Equal(4, Shown(rig).Count);
    }

    [Fact]
    public async Task The_next_file_is_shown_also_when_its_folder_is_closed()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.Renderer.Dispatcher.InvokeAsync(() => rig.Tree.OnToggleExpand.InvokeAsync(rig.Tree.Rows.First(r => r.Kind == GitChangesTreeRowKind.Folder)));
        Assert.DoesNotContain(rig.Tree.Rows, r => r.Kind == GitChangesTreeRowKind.File);

        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);

        Assert.Equal("src/a.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Equal(["src/a.cs"], Shown(rig));
    }

    [Fact]
    public async Task The_file_that_Activity_opens_is_shown_in_the_tree()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment(), file: new(ApiId, "src/b.cs")).WaitAsync(Limit);

        Assert.Equal("src/b.cs", Shown(rig)[^1]);
    }

    [Fact]
    public async Task A_file_shows_both_commits_and_the_Worker_is_asked_for_nothing_else()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("src/b.cs").WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();

        Assert.Equal([("b before", "b after")], rig.Js.Diffs);
        Assert.Contains($"({Parent[..7]}, parent)", html);
        Assert.Contains($"({Commit[..7]})", html);
        Assert.DoesNotContain("Working Tree", html);
        Assert.Equal(new(ApiId, "src/b.cs"), rig.Selected[^1]);
        Assert.Empty(rig.Bridge.Calls);
    }

    [Fact]
    public async Task A_deleted_file_shows_what_it_was()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment(), HistoricalComparison.BranchToHere).WaitAsync(Limit);
        await rig.ClickFileAsync("index.html").WaitAsync(Limit);

        Assert.Equal([("web before", "")], rig.Js.Diffs);
        Assert.Contains("start of the branch", await rig.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_late_diff_of_another_file_is_dropped()
    {
        var history = TwoFiles(ignoresCancellation: true);
        var held = history.Hold("src/a.cs");
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);

        var first = rig.ClickFileAsync("src/a.cs");
        await rig.ClickFileAsync("src/b.cs").WaitAsync(Limit);
        held.SetResult();
        await first.WaitAsync(Limit);

        Assert.Equal([("b before", "b after")], rig.Js.Diffs);
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task While_the_viewer_is_busy_only_the_last_file_waits_for_it()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        rig.Js.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = rig.ClickFileAsync("src/a.cs");
        await WaitAsync(() => rig.Js.Diffs.Count == 1);
        var second = rig.ClickFileAsync("src/b.cs");
        var third = rig.ClickFileAsync("src/a.cs");
        rig.Js.HeldDiff.SetResult();
        await Task.WhenAll(first, second, third).WaitAsync(Limit);

        Assert.Equal([("a before", "a after"), ("a before", "a after")], rig.Js.Diffs);
    }

    [Fact]
    public async Task Late_files_of_another_moment_are_dropped()
    {
        var history = TwoFiles(ignoresCancellation: true);
        var held = history.Hold("repo:api");
        await using var rig = new ViewRig(history);
        var showing = rig.ShowAsync(Moment());
        await rig.Renderer.HtmlWhenAsync(h => h.Contains("Reading the commit"));

        history.Held.Clear();
        history.Changes[0] = history.Changes[0] with { Files = [Change("src/second.cs")] };
        await rig.ChangeAsync(Moment(Rig.Sha("second")));
        await rig.Renderer.HtmlWhenAsync(h => h.Contains("second.cs"));
        held.SetResult();
        await showing.WaitAsync(Limit);

        Assert.Equal(["src/second.cs"], rig.Tree.Rows.Where(r => r.FilePath is not null).Select(r => r.FilePath));
    }

    /// <summary>The page can go on to another moment while it takes the counts of this one. The file it wants to see there is not given up for it.</summary>
    [Fact]
    public async Task A_moment_that_was_left_while_its_counts_were_told_takes_no_file_from_the_next_one()
    {
        var history = new FakeHistory().Changed(ApiRange).Put(Parent, "src/second.cs", "before").Put(Rig.Sha("second"), "src/second.cs", "after");
        await using var rig = new ViewRig(history);
        var second = new HistoricalFileKey(ApiId, "src/second.cs");
        var first = history.Hold("repo:api");
        TaskCompletionSource? held = null;
        rig.OnSummary = summary =>
        {
            if (summary is null || held is not null)
                return;
            held = history.Hold("repo:api");
            history.Changes[0] = history.Changes[0] with { Files = [Change("src/second.cs")] };
            _ = rig.ChangeAsync(Moment(Rig.Sha("second")), file: second);
        };

        var showing = rig.ShowAsync(Moment(), file: new HistoricalFileKey(ApiId, "src/first.cs"));
        await WaitAsync(() => history.TreeReads == 1);
        first.SetResult();
        await WaitAsync(() => history.TreeReads == 2);
        await rig.Renderer.Dispatcher.InvokeAsync(() => held!.SetResult()); // after the first one went on
        await showing.WaitAsync(Limit);
        await rig.Renderer.HtmlWhenAsync(h => h.Contains("second.cs")).WaitAsync(Limit);

        Assert.Equal([second], rig.Selected);
    }

    [Fact]
    public async Task A_late_document_of_another_mode_or_link_is_dropped()
    {
        var history = new FakeHistory { IgnoresCancellation = true }
            .Changed(ApiRange, Change("x.md")).Put(Parent, "x.md", "one").Put(Commit, "x.md", "two [slow](slow.md) [fast](fast.md)")
            .Put(Commit, "slow.md", "the slow one").Put(Commit, "fast.md", "the fast one");
        var held = history.Hold("slow.md");
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("x.md").WaitAsync(Limit);

        var slow = rig.FollowLinkAsync("slow.md");
        await rig.FollowLinkAsync("fast.md").WaitAsync(Limit);
        held.SetResult();
        await slow.WaitAsync(Limit);

        Assert.Contains("the fast one", rig.Js.Documents[^1]);
        Assert.DoesNotContain(rig.Js.Documents, d => d.Contains("the slow one"));
    }

    [Fact]
    public async Task Repositories_come_in_one_by_one_and_a_failed_one_does_not_hide_the_others()
    {
        var history = TwoFiles();
        history.Changes.Add(new(new HistoricalRange(9, "broken", null, Rig.Sha("x")), HistoricalOutcome.Failed, [], "The repository is not on this computer."));
        var held = history.Hold("repo:web");
        await using var rig = new ViewRig(history);
        var showing = rig.ShowAsync(Moment(mergedInWeb: 2, notice: "Older commits are not in this clone."), HistoricalComparison.BranchToHere);

        var early = await rig.Renderer.HtmlWhenAsync(h => h.Contains("a.cs"));
        Assert.Contains("Reading 1 of 2 repositories", early);
        Assert.DoesNotContain("index.html", early);

        held.SetResult();
        await showing.WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();
        Assert.Contains("a.cs", html);
        Assert.Contains("index.html", html);
        Assert.Contains("broken: The repository is not on this computer.", html);
        Assert.Contains("web: Older commits are not in this clone.", html);
        Assert.Contains("Includes merged changes.", html);
    }

    [Fact]
    public async Task Without_a_Worker_the_files_can_be_read_again_later()
    {
        var history = TwoFiles();
        var answer = history.Changes[0];
        history.Changes[0] = answer with { Outcome = HistoricalOutcome.WorkerUnavailable, Files = [], Error = "The Worker is not connected." };
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment(), file: new(ApiId, "src/b.cs")).WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();
        Assert.Contains("The files of 1 repository were not read yet.", html);
        Assert.DoesNotContain("No changes", html);

        rig.Bridge.IsWorkerConnected = false;
        await rig.Renderer.ClickAsync("Try again").WaitAsync(Limit);
        Assert.Equal(1, history.TreeReads);

        rig.Bridge.IsWorkerConnected = true;
        history.Changes[0] = answer;
        await rig.Renderer.ClickAsync("Try again").WaitAsync(Limit);
        await WaitAsync(() => rig.Js.Diffs.Count == 1);
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task A_commit_that_left_the_branch_stays_and_offers_the_way_back()
    {
        await using var rig = new ViewRig(TwoFiles());
        var moment = Moment();
        await rig.ShowAsync(moment).WaitAsync(Limit);
        await rig.ChangeAsync(moment, gone: true);
        var html = await rig.Renderer.HtmlAsync();

        Assert.Contains("This commit is no longer on the branch.", html);
        Assert.Contains("Return to current branch", html);
        Assert.Contains("a.cs", html);
        Assert.Equal(1, rig.History.TreeReads);
    }

    [Fact]
    public async Task A_link_in_a_deleted_passage_opens_the_file_of_the_side_before()
    {
        var history = new FakeHistory()
            .Changed(ApiRange, Change("docs/new.md", GitChangeKind.Renamed, from: "old/doc.md"), Change("old/other.md", GitChangeKind.Deleted))
            .Put(Parent, "old/doc.md", "Some text stays the same here.\n\n[gone](other.md) [kept](keep.md)")
            .Put(Commit, "docs/new.md", "Some text stays the same here.")
            .Put(Parent, "old/other.md", "other, deleted").Put(Parent, "old/keep.md", "keep, before").Put(Commit, "old/keep.md", "keep, after");
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("docs/new.md").WaitAsync(Limit);

        await rig.FollowLinkAsync(rig.Address("keep.md")).WaitAsync(Limit);
        Assert.Contains("keep, before", rig.Js.Documents[^1]);
        Assert.Contains($"(at {Parent[..7]}, not changed here)", await rig.Renderer.HtmlAsync());

        await rig.Renderer.ClickLabelledAsync("Back to the file you came from").WaitAsync(Limit);
        Assert.Contains("Some text stays", rig.Js.Documents[^1]);

        await rig.FollowLinkAsync(rig.Address("other.md")).WaitAsync(Limit);
        Assert.Equal("old/other.md", rig.Tree.SelectedRow?.FilePath);
        Assert.Contains("other, deleted", rig.Js.Documents[^1]);

        await rig.Renderer.ClickLabelledAsync("Back to the file you came from").WaitAsync(Limit);
        Assert.Equal("docs/new.md", rig.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task A_link_to_a_file_the_commit_does_not_have_says_so_and_stays()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("x.md", GitChangeKind.Added)).Put(Commit, "x.md", "[later](later.md)");
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("x.md").WaitAsync(Limit);
        await rig.FollowLinkAsync("later.md").WaitAsync(Limit);

        Assert.Equal($"The file is not in commit {Commit[..7]}: later.md", rig.Toasts.Message);
        Assert.Single(rig.Js.Documents);
        Assert.Equal("x.md", rig.Tree.SelectedRow?.FilePath);
    }

    /// <summary>The search hides the open file. The steps go on from its place among all files.</summary>
    [Theory]
    [InlineData("src/b.cs", "a.cs or index", +1, "index.html")]
    [InlineData("src/b.cs", "a.cs or index", -1, "src/a.cs")]
    [InlineData("src/a.cs", "b.cs or index", +1, "src/b.cs")]
    [InlineData("index.html", "src", -1, "src/b.cs")]
    [InlineData("src/b.cs", "a.cs", +1, "src/b.cs")] // none is shown after it
    public async Task Next_and_previous_file_go_on_from_a_file_that_the_search_hides(string open, string search, int direction, string expected)
    {
        await using var rig = new ViewRig(TwoFiles());
        var file = new HistoricalFileKey(open == "index.html" ? WebId : ApiId, open);
        await rig.ShowAsync(Moment(), HistoricalComparison.BranchToHere, file).WaitAsync(Limit);
        await rig.ChangeAsync(Moment(), HistoricalComparison.BranchToHere, file, search).WaitAsync(Limit);
        Assert.DoesNotContain(rig.Tree.Rows, r => r.FilePath == open);

        await rig.DoAsync(v => direction > 0 ? v.GoToNextChangeAsync() : v.GoToPreviousChangeAsync()).WaitAsync(Limit);

        Assert.Equal(expected, rig.Tree.SelectedRow?.FilePath);
    }

    /// <summary>A comparison can have tens of thousands of files, and a held key steps many times a second: they are put in order once.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("cs")]
    public async Task A_step_to_the_next_file_does_not_go_through_all_files_again(string? search)
    {
        var files = new CountedFiles([.. Enumerable.Range(0, 30).Select(i => FakeHistory.Change($"src/{i:00}.cs", GitChangeKind.Added))]);
        var history = new FakeHistory();
        foreach (var file in files)
            history.Put(Commit, file.Path, "text");
        history.Changes.Add(new HistoricalRepositoryChanges(FakeHistory.ApiRange, HistoricalOutcome.Ok, files));
        await using var rig = new ViewRig(history) { InitialFilter = search };
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
        files.ReadToTheEnd = 0;

        for (var i = 0; i < 5; i++)
            await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);

        Assert.Equal("src/05.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Equal(0, files.ReadToTheEnd);
    }

    private sealed class CountedFiles(List<GitRevisionFileChange> files) : IReadOnlyList<GitRevisionFileChange>
    {
        public int ReadToTheEnd { get; set; }
        public int Count => files.Count;
        public GitRevisionFileChange this[int index] => files[index];

        public IEnumerator<GitRevisionFileChange> GetEnumerator()
        {
            foreach (var file in files)
                yield return file;
            ReadToTheEnd++;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task The_steps_follow_another_search_and_another_comparison()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment(), HistoricalComparison.BranchToHere).WaitAsync(Limit);
        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
        Assert.Equal("src/a.cs", rig.Tree.SelectedRow?.FilePath);

        await rig.ChangeAsync(Moment(), HistoricalComparison.BranchToHere, filter: "index").WaitAsync(Limit);
        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
        Assert.Equal("index.html", rig.Tree.SelectedRow?.FilePath);
        await rig.ChangeAsync(Moment(), HistoricalComparison.BranchToHere).WaitAsync(Limit);
        await rig.DoAsync(v => v.GoToPreviousChangeAsync()).WaitAsync(Limit);
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);

        // The file of the other repository is not in this commit.
        await rig.ChangeAsync(Moment(), HistoricalComparison.ThisCommit).WaitAsync(Limit);
        await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task Next_change_goes_on_to_the_next_file_and_stops_at_the_last()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment(), HistoricalComparison.BranchToHere).WaitAsync(Limit);

        List<string?> visited = [];
        for (var i = 0; i < 4; i++)
        {
            await rig.DoAsync(v => v.GoToNextChangeAsync()).WaitAsync(Limit);
            visited.Add(rig.Tree.SelectedRow?.FilePath);
        }

        Assert.Equal(["src/a.cs", "src/b.cs", "index.html", "index.html"], visited);
        rig.Js.HasMoreChanges = true;
        await rig.DoAsync(v => v.GoToPreviousChangeAsync()).WaitAsync(Limit);
        Assert.Equal("index.html", rig.Tree.SelectedRow?.FilePath);
        rig.Js.HasMoreChanges = false;
        await rig.DoAsync(v => v.GoToPreviousChangeAsync()).WaitAsync(Limit);
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);
    }

    [Fact]
    public async Task The_filter_folders_and_the_selection_across_comparisons_work_as_in_Changes()
    {
        await using var rig = new ViewRig(TwoFiles());
        var moment = Moment();
        await rig.ShowAsync(moment).WaitAsync(Limit);
        await rig.ClickFileAsync("src/a.cs").WaitAsync(Limit);
        await rig.ChangeAsync(moment, HistoricalComparison.BranchToHere);
        await WaitAsync(() => rig.Js.Diffs.Count == 2);
        Assert.Equal("src/a.cs", rig.Tree.SelectedRow?.FilePath);

        await rig.ChangeAsync(moment, HistoricalComparison.BranchToHere, filter: "index");
        Assert.Equal(["index.html"], rig.Tree.Rows.Where(r => r.FilePath is not null).Select(r => r.FilePath));

        await rig.ChangeAsync(moment, HistoricalComparison.BranchToHere);
        await rig.Renderer.Dispatcher.InvokeAsync(() => rig.Tree.OnToggleExpand.InvokeAsync(rig.Tree.Rows.First(r => r.Kind == GitChangesTreeRowKind.Folder)));
        Assert.Equal(["index.html"], rig.Tree.Rows.Where(r => r.FilePath is not null).Select(r => r.FilePath));
        Assert.Equal(2, rig.History.TreeReads);
    }

    [Fact]
    public async Task Copying_a_path_copies_the_path_in_the_repository()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.Renderer.Dispatcher.InvokeAsync(() => rig.Tree.OnCopyPath.InvokeAsync(rig.Tree.Rows.First(r => r.Kind == GitChangesTreeRowKind.Folder)));

        Assert.Equal("src/a.cs\nsrc/b.cs", Assert.Single(rig.Js.Named("navigator.clipboard.writeText"))[0]);
    }

    [Fact]
    public async Task A_file_without_text_and_a_failed_diff_say_what_is_wrong()
    {
        var history = TwoFiles();
        history.Diffs["src/a.cs"] = new(HistoricalOutcome.Ok, new GitRevisionFileDiff
        {
            Document = new GitDiffDocument { Path = "src/a.cs", Comparison = GitDiffComparison.Revision, State = GitDiffContentState.Binary, OriginalSizeBytes = 5, ModifiedSizeBytes = 6 },
            Note = "The file mode changed.",
        });
        history.Diffs["src/b.cs"] = new(HistoricalOutcome.CommitGone, Error: "Commit abcdef1 is not in this repository.");
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);

        await rig.ClickFileAsync("src/a.cs").WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();
        Assert.Contains("Binary file changed.", html);
        Assert.Contains("The file mode changed.", html);

        await rig.ClickFileAsync("src/b.cs").WaitAsync(Limit);
        Assert.Contains("Commit abcdef1 is not in this repository.", await rig.Renderer.HtmlAsync());
        Assert.Empty(rig.Js.Diffs);
    }

    // ---- "No changes" is a statement about the commits: every comparison was made, and all were empty

    [Fact]
    public async Task No_changes_is_said_when_everything_was_compared_and_is_the_same()
    {
        await using var rig = new ViewRig(new FakeHistory().Changed(ApiRange).Changed(WebRange));
        await rig.ShowAsync(Moment(), HistoricalComparison.BranchToHere).WaitAsync(Limit);

        Assert.Contains("No changes", await rig.Renderer.HtmlAsync());
    }

    public static TheoryData<string> UnknownChanges => ["parent missing", "no ranges", "not all answered", "left the context", "failed", "history cut", "not read yet"];

    [Theory]
    [MemberData(nameof(UnknownChanges))]
    public async Task No_changes_is_not_said_when_it_is_not_known(string why)
    {
        var history = new FakeHistory();
        var (moment, comparison) = (Moment(), HistoricalComparison.BranchToHere);
        switch (why)
        {
            case "parent missing":
                moment = Moment(isSide: true);
                moment = moment with { Commit = moment.Commit with { ParentSha = null, IsParentMissing = true } };
                comparison = HistoricalComparison.ThisCommit;
                break;
            case "no ranges":
                moment = moment with { Repositories = [.. moment.Repositories.Select(r => r with { Sha = null, AnchorSha = null })] };
                break;
            case "not all answered":
                history.Changed(ApiRange);
                break;
            case "left the context" or "failed":
                history.Changed(ApiRange).Changes.Add(new(WebRange, why == "failed" ? HistoricalOutcome.Failed : HistoricalOutcome.NotFound, [], "It cannot be read."));
                break;
            case "history cut":
                history.Changed(ApiRange).Changed(WebRange);
                moment = Moment(notice: "The clone is cut.");
                break;
            case "not read yet":
                history.Changed(ApiRange);
                moment = moment with { Repositories = [moment.Repositories[0], moment.Repositories[1] with { Sha = null, AnchorSha = null, Notice = "Its history was not read yet." }] };
                break;
        }

        await using var rig = new ViewRig(history);
        await rig.ShowAsync(moment, comparison).WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();

        Assert.DoesNotContain("No changes", html);
        // And the pane is not empty either: below its header it says why.
        Assert.Matches("(?s)>Back</button>\\s*</div>\\s*<div class=\"text-muted[^>]*>[^<]*\\w", html);
    }

    // ---- without a Worker, and with an answer whose text sounds like it

    [Fact]
    public async Task A_failed_repository_stays_in_the_strip_whatever_the_text_says()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("src/a.cs"));
        history.Changes.Add(new(WebRange, HistoricalOutcome.Failed, [], "Worker not connected."));
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment(notice: "Its history could not be read: the Worker is not connected."), HistoricalComparison.BranchToHere).WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();

        Assert.Matches("1 repository could not be read\\.[^<]*</div>\\s*<div class=\"gm-callout__text\">web", html);
        Assert.Matches("The history of 1 repository is not complete\\.[^<]*</div>\\s*<div class=\"gm-callout__text\">web", html);
        Assert.DoesNotContain("not connected", html);
    }

    [Fact]
    public async Task Without_a_Worker_the_card_says_it_and_no_pane_is_empty()
    {
        var history = TwoFiles();
        history.Changes[1] = history.Changes[1] with { Outcome = HistoricalOutcome.WorkerUnavailable, Files = [], Error = "The Worker is not connected." };
        history.Diffs["src/a.cs"] = new(HistoricalOutcome.WorkerUnavailable, Error: "The Worker is not connected.");
        await using var rig = new ViewRig(history);
        rig.Bridge.IsWorkerConnected = false;
        await rig.ShowAsync(Moment(), HistoricalComparison.BranchToHere).WaitAsync(Limit);
        Assert.Equal(1, rig.WorkerNotice.Attention);

        await rig.ClickFileAsync("src/a.cs").WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();

        Assert.Equal(2, rig.WorkerNotice.Attention);
        Assert.Contains("The files of 1 repository were not read yet.", html);
        Assert.Contains("The diff was not read yet.", html);
        Assert.DoesNotContain("not connected", html);
        Assert.DoesNotContain("No changes", html);
    }

    // ---- the side of a link

    [Fact]
    public async Task A_document_cannot_choose_the_side_its_links_belong_to()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("x.md"))
            .Put(Parent, "x.md", "Old.").Put(Commit, "x.md", "New. [a](keep.md?gm-side=before)")
            .Put(Parent, "keep.md", "keep, before").Put(Commit, "keep.md", "keep, after");
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("x.md").WaitAsync(Limit);

        await rig.FollowLinkAsync(rig.Address("keep.md")).WaitAsync(Limit);

        Assert.Contains("keep, after", rig.Js.Documents[^1]);
    }

    [Fact]
    public async Task Back_from_a_linked_document_shows_the_document_it_was_opened_from()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("x.md"), Change("y.md"))
            .Put(Parent, "x.md", "x").Put(Commit, "x.md", "x [one](one.md)").Put(Parent, "y.md", "y").Put(Commit, "y.md", "y, changed")
            .Put(Commit, "one.md", "one [two](two.md)").Put(Commit, "two.md", "two [y](y.md)");
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("x.md").WaitAsync(Limit);
        foreach (var link in new[] { "one.md", "two.md", "y.md" })
            await rig.FollowLinkAsync(rig.Address(link)).WaitAsync(Limit);
        Assert.Equal("y.md", rig.Tree.SelectedRow?.FilePath);

        List<string> shown = [];
        for (var i = 0; i < 3; i++)
        {
            await rig.Renderer.ClickLabelledAsync("Back to the file you came from").WaitAsync(Limit);
            shown.Add($"{rig.Tree.SelectedRow?.FilePath}: {System.Text.RegularExpressions.Regex.Match(rig.Js.Documents[^1], "href=\"([^\"]*)\"").Groups[1].Value}");
        }

        Assert.Equal(["x.md: y.md", "x.md: two.md", "x.md: one.md"], shown);
    }

    // ---- files with one side, a root and a merge

    [Fact]
    public async Task A_copied_file_shows_its_source_as_the_side_before()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("docs/copy.md", GitChangeKind.Copied, from: "src/source.md"))
            .Put(Parent, "src/source.md", "source, before ![p](a.png)").Put(Commit, "docs/copy.md", "copy, after ![p](a.png)")
            .Put(Parent, "src/a.png", [.. Png, 1]).Put(Commit, "docs/a.png", [.. Png, 2]);
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("docs/copy.md").WaitAsync(Limit);
        await rig.Renderer.ClickAsync("Before").WaitAsync(Limit);

        Assert.Contains("source, before", rig.Js.Documents[^1]);
        Assert.DoesNotContain("copy, after", rig.Js.Documents[^1]);
        Assert.Contains($"base64,{Convert.ToBase64String([.. Png, 1])}", rig.Js.Documents[^1]);
        Assert.Contains($"({Parent[..7]}, parent)", await rig.Renderer.HtmlAsync());
    }

    [Fact]
    public async Task A_root_commit_shows_its_files_as_new()
    {
        var moment = Moment();
        moment = moment with { Commit = moment.Commit with { ParentSha = null } };
        var range = ApiRange with { FromSha = null };
        await using var rig = new ViewRig(new FakeHistory().Changed(range, Change("a.cs", GitChangeKind.Added)).Put(Commit, "a.cs", "first"));
        await rig.ShowAsync(moment, file: new(ApiId, "a.cs")).WaitAsync(Limit);
        await WaitAsync(() => rig.Js.Diffs.Count > 0);
        var html = await rig.Renderer.HtmlAsync();

        Assert.Equal([("", "first")], rig.Js.Diffs);
        Assert.Contains("(nothing before)", html);
        Assert.DoesNotContain("is not known", html);
    }

    [Fact]
    public async Task A_merge_is_compared_with_its_first_parent()
    {
        var history = TwoFiles();
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment(mergedInWeb: 1)).WaitAsync(Limit);
        Assert.DoesNotContain("Includes merged changes.", await rig.Renderer.HtmlAsync());
        await rig.ClickFileAsync("src/a.cs").WaitAsync(Limit);
        Assert.Contains($"({Parent[..7]}, parent)", await rig.Renderer.HtmlAsync());

        await rig.ChangeAsync(Moment(mergedInWeb: 1), HistoricalComparison.BranchToHere);
        Assert.Contains("The parent branch was merged into web", await rig.Renderer.HtmlWhenAsync(h => h.Contains("Includes merged changes.")));
    }

    // ---- lifetime

    [Fact]
    public async Task An_equal_moment_is_the_same_moment()
    {
        await using var rig = new ViewRig(TwoFiles());
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("src/a.cs").WaitAsync(Limit);
        await rig.ChangeAsync(Moment());
        await rig.ChangeAsync(Moment());

        Assert.Equal(1, rig.History.TreeReads);
        Assert.Equal("src/a.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Single(rig.Js.Diffs);
    }

    [Fact]
    public async Task An_error_while_the_first_file_is_selected_is_not_lost()
    {
        await using var rig = new ViewRig(TwoFiles()) { OnSelected = () => throw new InvalidOperationException("The page failed.") };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.ShowAsync(Moment(), file: new(ApiId, "src/a.cs")).WaitAsync(Limit));
        Assert.Equal("The page failed.", error.Message);
    }

    [Theory]
    [InlineData("load")]
    [InlineData("diff")]
    [InlineData("render")]
    [InlineData("viewer")]
    [InlineData("step")]
    public async Task Leaving_while_something_runs_ends_it_without_an_error_and_gives_everything_back(string running)
    {
        var history = new FakeHistory { IgnoresCancellation = true }
            .Changed(ApiRange, Change("x.md"), Change("a.cs")).Put(Parent, "x.md", "one").Put(Commit, "x.md", "two ![p](a.png)").Put(Commit, "a.png", Png)
            .Put(Parent, "a.cs", "1").Put(Commit, "a.cs", "2");
        var rig = new ViewRig(history);
        Task work;
        TaskCompletionSource held;
        if (running == "load")
        {
            held = history.Hold("repo:api");
            work = rig.ShowAsync(Moment());
            await rig.Renderer.HtmlWhenAsync(h => h.Contains("Reading the commit"));
        }
        else
        {
            await rig.ShowAsync(Moment()).WaitAsync(Limit);
            if (running == "step")
                await rig.ClickFileAsync("a.cs").WaitAsync(Limit);
            held = running switch
            {
                "step" => rig.Js.HeldStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                "diff" => history.Hold("x.md"),
                "render" => history.Hold("a.png"),
                _ => rig.Js.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            work = running == "step" ? rig.DoAsync(v => v.GoToNextChangeAsync()) : rig.ClickFileAsync(running == "viewer" ? "a.cs" : "x.md");
            await WaitAsync(() => running switch { "step" => rig.Js.Named("goToNextChange").Count > 0, "diff" => rig.Tree.SelectedRow is not null, "render" => history.FileReads.Count > 0, _ => rig.Js.Diffs.Count > 0 });
        }

        var view = rig.View;
        await rig.DisposeAsync();
        held.SetResult();
        await work.WaitAsync(Limit);

        Assert.Empty(rig.Js.Documents);
        foreach (var name in new[] { "_load", "_file", "_content" })
            Assert.Throws<ObjectDisposedException>(() => ((CancellationTokenSource)Field(name)).Token);
        Assert.Throws<ObjectDisposedException>(() => ((SemaphoreSlim)Field("_viewers")).AvailableWaitHandle);

        object Field(string name) => view.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(view)!;
    }

    [Fact]
    public async Task The_buttons_of_the_preview_say_which_one_is_pressed()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("x.md")).Put(Parent, "x.md", "one").Put(Commit, "x.md", "two");
        await using var rig = new ViewRig(history);
        await rig.ShowAsync(Moment()).WaitAsync(Limit);
        await rig.ClickFileAsync("x.md").WaitAsync(Limit);
        await rig.Renderer.ClickAsync("After").WaitAsync(Limit);
        var html = await rig.Renderer.HtmlAsync();
        html = html[html.IndexOf("git-diff-chrome__tools", StringComparison.Ordinal)..];

        Assert.Equal(
            ["Source false", "Preview true", "Changes false", "After true", "Before false"],
            System.Text.RegularExpressions.Regex.Matches(html, "aria-pressed=\"(\\w+)\"[^>]*>([^<]+)</button>").Select(m => $"{m.Groups[2].Value.Trim()} {m.Groups[1].Value}"));
    }
}
