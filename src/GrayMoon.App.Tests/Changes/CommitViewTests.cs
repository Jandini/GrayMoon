using System.Text.RegularExpressions;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging.Abstractions;
using static GrayMoon.App.Tests.Changes.FakeHistory;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The view at a commit without a browser: what the list and the viewer show together, which side is read, and that there is no way to change anything.</summary>
public sealed class CommitViewTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private const HistoricalComparison Branch = HistoricalComparison.BranchToHere;
    private const string Back = "Back to the file you came from";

    private static FakeHistory TwoFiles(bool ignoresCancellation = false) => new FakeHistory { IgnoresCancellation = ignoresCancellation }
        .Changed(ApiRange, Change("src/a.cs"), Change("src/b.cs"))
        .Changed(WebRange, Change("index.html", GitChangeKind.Deleted))
        .Put(Parent, "src/a.cs", "a before").Put(Commit, "src/a.cs", "a after")
        .Put(Parent, "src/b.cs", "b before").Put(Commit, "src/b.cs", "b after")
        .Put(WebRange.FromSha!, "index.html", "web before");

    private static async Task<CommitViewRig> ReadAsync(FakeHistory history, HistoricalComparison comparison = HistoricalComparison.ThisCommit, HistoricalMoment? moment = null, bool isWorkerThere = true)
    {
        var rig = await CommitViewRig.OpenAsync(history, comparison, moment, isWorkerThere: isWorkerThere);
        await rig.ReadAsync();
        return rig;
    }

    private static IEnumerable<string?> FilesIn(CommitViewRig rig) => rig.Tree.Rows.Where(r => r.Kind == GitChangesTreeRowKind.File).Select(r => r.FilePath);

    /// <summary>The rig allows all actions, as the page would at Now.</summary>
    [Fact]
    public async Task The_files_of_the_commit_are_a_tree_that_can_only_copy_paths()
    {
        await using var rig = await ReadAsync(TwoFiles());
        var html = await rig.HtmlAsync();

        Assert.Equal(["src/a.cs", "src/b.cs"], FilesIn(rig));
        Assert.Contains("git-changes-tree__status", html);
        HistoricalMarkupTests.AssertOnlyCopies(html);
        foreach (var action in new[] { "Stage", "Undo", "Discard", "multi-selected", "Changed</", "draggable", "contextmenu", "textarea" })
            Assert.DoesNotContain(action, html);
    }

    // ---- what the list goes to

    [Fact]
    public async Task The_list_goes_to_a_file_that_was_opened_elsewhere_and_not_to_one_that_was_clicked_in_it()
    {
        await using var rig = await ReadAsync(TwoFiles(), Branch);
        await rig.WantAsync(ApiId, "src/a.cs");
        await rig.WantAsync(ApiId, "src/b.cs");
        await rig.WantAsync(WebId, "index.html");
        await rig.WantAsync(ApiId, "src/b.cs");
        Assert.Equal(["src/a.cs", "src/b.cs", "index.html", "src/b.cs"], rig.Shown);

        await rig.ClickAsync("src/a.cs");
        Assert.Equal(4, rig.Shown.Count);
    }

    [Fact]
    public async Task A_file_below_a_closed_folder_is_shown_and_marked()
    {
        await using var rig = await ReadAsync(TwoFiles());
        await rig.ToggleFolderAsync();
        Assert.Empty(FilesIn(rig));

        await rig.WantAsync(ApiId, "src/a.cs");

        Assert.Equal("src/a.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Contains(rig.Tree.Rows, r => r.Key == rig.Tree.SelectedRow!.Key);
        Assert.Equal(["src/a.cs"], rig.Shown);
    }

    // ---- what the viewer gets

    [Fact]
    public async Task A_file_shows_both_commits_and_the_Worker_is_asked_for_nothing_else()
    {
        await using var rig = await ReadAsync(TwoFiles());
        await rig.ClickAsync("src/b.cs");
        var html = await rig.HtmlAsync();

        Assert.Equal([("b before", "b after")], rig.Js.Diffs);
        Assert.Contains($"({Parent[..7]}, parent)", html);
        Assert.Contains($"({Commit[..7]})", html);
        Assert.DoesNotContain("Working Tree", html);
        Assert.Equal((ApiId, "src/b.cs"), (rig.Opened[^1].File.RepositoryId, rig.Opened[^1].File.Path));
        Assert.Empty(rig.Bridge.Calls);
    }

    [Fact]
    public async Task A_deleted_file_shows_what_it_was()
    {
        await using var rig = await ReadAsync(TwoFiles(), Branch);
        await rig.ClickAsync("index.html");

        Assert.Equal([("web before", "")], rig.Js.Diffs);
        Assert.Contains("start of the branch", await rig.HtmlAsync());
    }

    [Fact]
    public async Task A_late_diff_of_another_file_is_dropped()
    {
        var history = TwoFiles(ignoresCancellation: true);
        var held = history.Hold("src/a.cs");
        await using var rig = await ReadAsync(history);

        await rig.ClickAsync("src/a.cs");
        await rig.ClickAsync("src/b.cs");
        await rig.ReleaseAsync(held);

        Assert.Equal([("b before", "b after")], rig.Js.Diffs);
        Assert.Equal(("src/b.cs", "src/b.cs"), (rig.OpenPath, rig.MarkedPath));
    }

    /// <summary>A diagram can take long to draw. Another file does not wait for it, and the last one is the last thing that the viewer gets.</summary>
    [Fact]
    public async Task A_viewer_that_is_busy_holds_up_no_other_file()
    {
        await using var rig = await ReadAsync(TwoFiles());
        var held = rig.Js.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.ClickAsync("src/a.cs");
        await rig.ClickAsync("src/b.cs");
        await rig.ClickAsync("src/a.cs");
        Assert.Equal(("a before", "a after"), rig.Js.Diffs[^1]);

        var given = rig.Js.Diffs.Count;
        await rig.ReleaseAsync(held);
        Assert.Equal(given, rig.Js.Diffs.Count);
        Assert.Equal("src/a.cs", rig.OpenPath);
    }

    [Fact]
    public async Task Late_files_of_another_moment_are_dropped()
    {
        var history = TwoFiles(ignoresCancellation: true);
        var held = history.Hold("repo:api");
        await using var rig = await CommitViewRig.OpenAsync(history);
        Assert.Contains("Reading the commit...", await rig.HtmlAsync());

        history.Held.Clear();
        history.Changes[0] = history.Changes[0] with { Files = [Change("src/second.cs")] };
        await rig.GoToAsync(Moment(Rig.Sha("second")));
        await rig.UntilAsync(() => FilesIn(rig).Any());
        await rig.ReleaseAsync(held);

        Assert.Equal(["src/second.cs"], FilesIn(rig));
    }

    /// <summary>The person goes on while the file that was asked for is still looked for: nothing of the moment before comes to the next one.</summary>
    [Fact]
    public async Task A_file_that_was_looked_for_in_a_moment_that_was_left_is_not_found_any_more()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("src/first.cs"));
        history.Hold("repo:api");
        using var reader = new CommitChangesReader(history, Moment(), HistoricalComparison.ThisCommit, NullLogger.Instance);
        using var notice = new WorkerNoticeService(new WorkerConnectionTracker(appSemVer: null), new FakeWorkerBridge { IsWorkerConnected = true });
        using var list = new CommitListSource(reader, notice);
        var looking = list.FindAsync(ApiId, "src/first.cs", isStaged: null);
        Assert.False(looking.IsCompleted);

        reader.Dispose();

        Assert.Null(await looking.WaitAsync(Limit));
    }

    [Fact]
    public async Task A_late_document_of_another_link_is_dropped()
    {
        var history = new FakeHistory { IgnoresCancellation = true }
            .Changed(ApiRange, Change("x.md")).Put(Parent, "x.md", "one").Put(Commit, "x.md", "two [slow](slow.md) [fast](fast.md)")
            .Put(Commit, "slow.md", "the slow one").Put(Commit, "fast.md", "the fast one");
        var held = history.Hold("slow.md");
        await using var rig = await ReadAsync(history);
        await rig.ClickAsync("x.md");

        await rig.FollowAsync("slow.md");
        await rig.FollowAsync("fast.md");
        await rig.ReleaseAsync(held);

        Assert.Contains("the fast one", rig.Js.Documents[^1]);
        Assert.DoesNotContain(rig.Js.Documents, d => d.Contains("the slow one"));
    }

    /// <summary>The preview of a document waits for its pictures. One that waited longer than the next document is not shown over it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // it is drawn again in another mode
    public async Task A_preview_that_waited_longer_than_the_next_document_is_not_shown_over_it(bool isOtherMode)
    {
        var history = new FakeHistory { IgnoresCancellation = true }.Changed(ApiRange, Change("one.md"), Change("two.md")).Put(Commit, "a.png", Png)
            .Put(Parent, "one.md", "one").Put(Commit, "one.md", "first ![p](a.png)").Put(Parent, "two.md", "two").Put(Commit, "two.md", "second");
        await using var rig = await ReadAsync(history);
        if (isOtherMode)
            await rig.ClickAsync("one.md");
        var (before, reads) = (rig.Js.Documents.Count, history.FileReads.Count);
        var held = history.Hold("a.png");
        if (isOtherMode)
            await rig.PressWithoutWaitAsync("After");
        else
            await rig.ClickAsync("one.md");
        await rig.UntilAsync(() => history.FileReads.Count > reads);

        await rig.ClickAsync("two.md");
        await rig.ReleaseAsync(held);

        Assert.Contains("second", Assert.Single(rig.Js.Documents.Skip(before)));
        Assert.Equal("two.md", rig.OpenPath);
    }

    // ---- repositories that come one by one

    private static HistoricalRange Range(int id, string name) => new(id, name, Rig.Sha(name + " start"), Rig.Sha(name));

    /// <summary>With more repositories than "api" and "web". By their names they stand before and after them.</summary>
    private static HistoricalMoment MomentWith(HistoricalMoment moment, params HistoricalRange[] ranges) => moment with
    {
        Repositories = [.. moment.Repositories, .. ranges.Select(r => new HistoricalRepository { RepositoryId = r.RepositoryId, Name = r.RepositoryName, AnchorSha = r.FromSha, Sha = r.ToSha })],
    };

    private static string RepositoriesOf(CommitViewRig rig) =>
        string.Join(", ", rig.Tree.Rows.Where(r => r.Kind == GitChangesTreeRowKind.Repository).Select(r => $"{r.Label} {r.StateText ?? r.Count.ToString()}{(r.CanRetry ? " again" : "")}"));

    private static FakeHistory Thirty(FakeHistory history, HistoricalRange range) => history.Changed(range, [.. Enumerable.Range(0, 30).Select(i => Change($"f{i}.cs"))]);

    private static int ShiftOf(string html) => int.Parse(Regex.Match(html, "data-scroll-shift=\"(\\d+)\"").Groups[1].Value);

    [Fact]
    public async Task Repositories_come_in_one_by_one_and_a_failed_one_does_not_hide_the_others()
    {
        var history = TwoFiles();
        history.Changes.Add(new(Range(9, "broken"), HistoricalOutcome.Failed, [], "The repository is not on this computer."));
        var held = history.Hold("repo:web");
        await using var rig = await CommitViewRig.OpenAsync(history, Branch, MomentWith(Moment(notice: "Older commits are not in this clone."), Range(9, "broken")));

        await rig.UntilAsync(() => rig.List.State.Arrivals == 2);
        // The number says how many could be read.
        Assert.Contains("Reading 1 of 3 repositories...", await rig.HtmlAsync());
        Assert.Equal("api 2, broken Could not be read again, web Reading...", RepositoriesOf(rig));

        held.SetResult();
        await rig.ReadAsync();
        var html = await rig.HtmlAsync();
        Assert.Equal(["src/a.cs", "src/b.cs", "index.html"], FilesIn(rig));
        Assert.Contains("title=\"The repository is not on this computer.\"", html);
        Assert.Contains("web: Older commits are not in this clone.", html);
        // The number of files is not said to be of all repositories.
        Assert.Contains(">3 files in 2 of 3 repositories<", html);
    }

    /// <summary>The Worker can take minutes to give up on one. The person reads the file they came for, and everything else that is there.</summary>
    [Theory]
    [InlineData(ApiId, "src/b.cs")]
    [InlineData(WebId, "index.html")]
    public async Task What_was_read_can_be_used_while_another_repository_never_answers(int repository, string file)
    {
        var (silent, last) = (Range(9, "aaa"), Range(10, "zzz"));
        var history = Thirty(TwoFiles(), silent).Changed(last);
        var first = history.Hold(repository == ApiId ? "repo:api" : "repo:web");
        var held = history.Hold("repo:aaa");
        await using var rig = await CommitViewRig.OpenAsync(history, Branch, MomentWith(Moment(), silent, last));
        await rig.WantAsync(repository, file);

        // Every repository has its row before the first answer.
        await rig.UntilAsync(() => rig.List.State.Arrivals == 2);
        Assert.Equal(repository == ApiId ? "aaa Reading..., api Reading..., web 1, zzz 0 files" : "aaa Reading..., api 2, web Reading..., zzz 0 files", RepositoriesOf(rig));
        first.SetResult();
        await rig.UntilAsync(() => rig.Js.Diffs.Count == 1);
        Assert.Equal((file, file), (rig.OpenPath, rig.MarkedPath));
        Assert.Equal([file], rig.Shown);

        await rig.ClickAsync("src/a.cs");
        Assert.Equal(["src/a.cs", "src/b.cs", "index.html"], (await rig.List.FilesInOrderAsync(CancellationToken.None)).Select(r => r.FilePath));
        await rig.WantAsync(ApiId, "src/b.cs");
        Assert.Equal(("src/b.cs", ("b before", "b after")), (rig.MarkedPath, rig.Js.Diffs[^1]));
        Assert.Contains("Reading 3 of 4 repositories...", await rig.HtmlAsync());
        var shown = rig.Shown.Count;
        var shift = ShiftOf(await rig.HtmlAsync());

        held.SetResult();
        await rig.ReadAsync();
        Assert.Equal("aaa 30, api 2, web 1, zzz 0 files", RepositoriesOf(rig));
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Equal(shown, rig.Shown.Count);
        // Its rows are above, and what is in view goes down with them.
        Assert.Equal(shift + 30 * 28, ShiftOf(await rig.HtmlAsync()));
    }

    /// <summary>Each time the list makes all of its rows again. With a hundred repositories and a playback that goes on, that must be once.</summary>
    [Fact]
    public async Task Answers_that_are_there_together_are_told_once_and_a_late_one_when_it_comes()
    {
        List<HistoricalRange> others = [.. Enumerable.Range(20, 8).Select(i => Range(i, $"aa{i}"))];
        var history = TwoFiles();
        others.ForEach(o => history.Changed(o));
        var moment = MomentWith(Moment(), [.. others]);
        using var reader = new CommitChangesReader(new AtOnce(history, late: 27), moment, Branch, NullLogger.Instance);
        List<int> answered = [];
        reader.Changed += () => answered.Add(reader.Ranges.Count(r => reader.AnswerOf(r.RepositoryId) is not null));

        await reader.ReadAsync().WaitAsync(Limit);

        Assert.Equal([0, 9, 10], answered);
    }

    /// <summary>A history whose answers wait for nothing, but for that of one repository, which comes last.</summary>
    private sealed class AtOnce(FakeHistory history, int late) : IReviewSource
    {
        public async IAsyncEnumerable<HistoricalRepositoryChanges> GetChangeTreeAsync(
            HistoricalMoment moment, HistoricalComparison comparison, IReadOnlyList<int>? repositories = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var answer in history.Changes.OrderBy(c => c.Range.RepositoryId == late))
            {
                if (answer.Range.RepositoryId == late)
                    await Task.Delay(20, cancellationToken);
                yield return answer;
            }
        }

        public Task<HistoricalAnswer<GitRevisionFileDiff>> GetFileDiffAsync(HistoricalMoment moment, HistoricalFile file, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HistoricalAnswer<HistoricalFileContent>> GetFileAsync(HistoricalMoment moment, HistoricalSide side, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>From the first render on there are rows, and once the file is there, it is selected and stays at its place.</summary>
    [Theory]
    [InlineData(HistoricalComparison.ThisCommit)]
    [InlineData(HistoricalComparison.BranchToHere)]
    public async Task The_list_of_files_is_never_empty_while_it_is_read(HistoricalComparison comparison)
    {
        var history = TwoFiles();
        List<HistoricalRange> others = [.. Enumerable.Range(20, 8).Select(i => Range(i, $"aa{i}"))];
        others.ForEach(o => Thirty(history, o));
        var held = others.Select(o => history.Hold("repo:" + o.RepositoryName)).Prepend(history.Hold("repo:api")).ToList();
        var states = new List<(bool HasRows, bool IsSelected, int Place)>();
        await using var rig = await CommitViewRig.OpenAsync(history, comparison, MomentWith(Moment(), [.. others]));
        Assert.Contains("git-changes-tree__row", await rig.HtmlAsync());
        rig.Renderer.OnDrawn += html =>
        {
            var index = rig.Tree.Rows.ToList().FindIndex(r => r.Key == rig.Tree.SelectedRow?.Key);
            (bool, bool, int) state = (html.Contains("git-changes-tree__row", StringComparison.Ordinal), index >= 0, index * 28 - ShiftOf(html));
            if (states.Count == 0 || states[^1] != state)
                states.Add(state);
        };
        await rig.WantAsync(ApiId, "src/b.cs");
        foreach (var answer in held)
        {
            var before = rig.List.State.Arrivals;
            answer.SetResult();
            if (comparison == Branch)
                await rig.UntilAsync(() => rig.List.State.Arrivals > before);
        }

        await rig.ReadAsync();
        Assert.All(states, s => Assert.True(s.HasRows));
        Assert.Single(states.Where(s => s.IsSelected).Select(s => s.Place).Distinct());
        Assert.Equal(["src/b.cs"], rig.Shown);
    }

    /// <summary>Who comes to a commit without a file begins at the beginning of the list. The first thing that the person does in it ends that: from then on what is in view stays.</summary>
    [Theory]
    [InlineData("nothing", 0)]
    [InlineData("scrolled", 30)]
    [InlineData("scrolled and came back", 30)]
    [InlineData("closed a folder", 30)]
    [InlineData("chose a file", 30)]
    [InlineData("read one again", 30)]
    [InlineData("went into it with the keyboard", 30)]
    public async Task Without_a_file_the_list_stays_at_its_start_until_the_person_does_something(string did, int rowsDown)
    {
        var (first, broken) = (Range(9, "aaa"), Range(10, "broken"));
        var history = Thirty(TwoFiles(), first);
        history.Changes.Add(new(broken, HistoricalOutcome.Failed, [], "It took too long."));
        var held = history.Hold("repo:aaa");
        var api = history.Hold("repo:api");
        await using var rig = await CommitViewRig.OpenAsync(history, Branch, MomentWith(Moment(), first, broken));
        await rig.UntilAsync(() => rig.List.State.Arrivals == 2);
        await rig.DoAsync(() => rig.Rows.OnVirtualScroll(0, 520, 0));
        api.SetResult();
        await rig.UntilAsync(() => rig.List.State.Arrivals == 3);
        Assert.Equal(0, ShiftOf(await rig.HtmlAsync())); // its files came above "web", which was there before

        await (did switch
        {
            "scrolled" => ScrollAsync(52),
            "scrolled and came back" => ScrollAsync(52, 0),
            "closed a folder" => rig.ToggleFolderAsync(),
            "chose a file" => rig.ClickAsync("src/a.cs"),
            "went into it with the keyboard" => rig.DoAsync(rig.Rows.OnFocusIn),
            "read one again" => rig.RetryAsync("broken"),
            _ => Task.CompletedTask,
        });

        held.SetResult();
        await rig.ReadAsync();
        Assert.Equal(rowsDown * 28, ShiftOf(await rig.HtmlAsync()));
        Assert.Empty(rig.Shown);

        async Task ScrollAsync(params double[] places)
        {
            foreach (var place in places)
                await rig.DoAsync(() => rig.Rows.OnVirtualScroll(place, 104, 0));
        }
    }

    /// <summary>"Try again" below the list is something that the person does too. The file that was asked for still comes into view.</summary>
    [Fact]
    public async Task Try_again_for_all_ends_the_place_at_the_start_and_not_the_way_to_the_file()
    {
        var history = TwoFiles();
        var answer = history.Changes[0];
        history.Changes[0] = answer with { Outcome = HistoricalOutcome.Failed, Files = [], Error = "It took too long." };
        await using var rig = await ReadAsync(history, Branch);
        Assert.True(rig.Tree.StaysAtStart);

        history.Changes[0] = answer;
        await rig.Renderer.ClickWhereAsync(b => (b.GetValueOrDefault("class") as string) == "btn btn-sm btn-outline-secondary text-nowrap").WaitAsync(Limit);
        await rig.ReadAsync();

        Assert.False(rig.Tree.StaysAtStart);
        Assert.Equal(2, history.TreeReads);
        await rig.WantAsync(ApiId, "src/b.cs");
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Equal(["src/b.cs"], rig.Shown);
    }

    /// <summary>The person looks at something else by now.</summary>
    [Theory]
    [InlineData("scrolled")]
    [InlineData("closed a folder")]
    [InlineData("chose a file")]
    public async Task What_the_person_does_is_not_undone_by_a_file_that_comes_late(string did)
    {
        var history = TwoFiles();
        var held = history.Hold("repo:web");
        await using var rig = await CommitViewRig.OpenAsync(history, Branch);
        await rig.WantAsync(WebId, "index.html", isAsked: false); // as at another stop
        await rig.UntilAsync(() => rig.List.State.Arrivals == 1);
        await rig.DoAsync(() => rig.Rows.OnVirtualScroll(0, 520, 0));
        await (did switch
        {
            "scrolled" => rig.DoAsync(() => rig.Rows.OnVirtualScroll(40, 52, 0)),
            "chose a file" => rig.ClickAsync("src/a.cs"),
            _ => rig.ToggleFolderAsync(),
        });

        held.SetResult();
        await rig.ReadAsync();

        Assert.Equal(did == "chose a file" ? "src/a.cs" : "index.html", rig.Tree.SelectedRow?.FilePath);
        Assert.Empty(rig.Shown);
        if (did == "closed a folder")
            Assert.Equal(["index.html"], FilesIn(rig));
    }

    // ---- try again

    [Theory]
    [InlineData(HistoricalOutcome.WorkerUnavailable, "Not read yet")]
    [InlineData(HistoricalOutcome.Failed, "Could not be read")]
    public async Task Try_again_reads_only_what_is_missing_and_keeps_the_list(HistoricalOutcome outcome, string text)
    {
        var (other, third) = (Range(9, "other"), Range(10, "third"));
        var history = TwoFiles().Changed(other, Change("o.cs")).Changed(third, Change("t.cs"));
        var answers = history.Changes.ToList();
        history.Changes[1] = answers[1] with { Outcome = outcome, Files = [], Error = "It took too long." };
        history.Changes[2] = answers[2] with { Outcome = outcome, Files = [], Error = "It took too long." };
        await using var rig = await ReadAsync(history, Branch, MomentWith(Moment(), other, third));
        await rig.WantAsync(ApiId, "src/b.cs");
        Assert.Equal($"api 2, other {text} again, third 1, web {text} again", RepositoriesOf(rig));
        Assert.Matches($"title=\"It took too long.\"[^>]*>{text}<", await rig.HtmlAsync());
        var list = rig.Tree;
        var held = history.Hold("repo:web");
        history.Changes[1] = answers[1];
        history.Changes[2] = answers[2];

        // The one of the row, and then the other one while it is read.
        await rig.RetryAsync("web");
        Assert.Equal([WebId], history.Asked);
        Assert.Equal($"api 2, other {text} again, third 1, web Reading...", RepositoriesOf(rig));
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);
        await rig.RetryAsync("other");
        await rig.UntilAsync(() => RepositoriesOf(rig) == "api 2, other 1, third 1, web Reading...");
        Assert.Equal([9], history.Asked);

        held.SetResult();
        await rig.ReadAsync();
        Assert.Equal("api 2, other 1, third 1, web 1", RepositoriesOf(rig));
        Assert.Equal("src/b.cs", rig.Tree.SelectedRow?.FilePath);
        Assert.Same(list, rig.Tree);
        Assert.Single(rig.Js.Diffs); // the text beside it was not read again
        Assert.Equal(["src/b.cs"], rig.Shown);
        Assert.DoesNotContain("Try again", await rig.HtmlAsync());
    }

    [Fact]
    public async Task A_folder_in_the_place_of_a_file_is_another_row_and_the_file_can_be_chosen()
    {
        await using var rig = await ReadAsync(new FakeHistory().Changed(ApiRange, Change("tools", GitChangeKind.Deleted), Change("tools/a.cs", GitChangeKind.Added)));
        await rig.WantAsync(ApiId, "tools");

        Assert.Equal(["api", "tools", "a.cs", "tools"], rig.Tree.Rows.Select(r => r.Label));
        await rig.ToggleFolderAsync();
        Assert.Equal(["api", "tools", "tools"], rig.Tree.Rows.Select(r => r.Label));
        Assert.Equal(GitChangesTreeRowKind.File, rig.Tree.SelectedRow?.Kind);
        Assert.Equal(GitChangesTreeRowKind.File, rig.Tree.Rows.Single(r => r.Key == rig.Tree.SelectedRow!.Key).Kind);
    }

    /// <summary>The first read goes on with others, and its end is not the end of the second one.</summary>
    [Fact]
    public async Task What_is_read_again_while_the_first_read_goes_on_is_read_until_its_own_answer()
    {
        var other = Range(9, "other");
        var history = TwoFiles().Changed(other, Change("o.cs"));
        var answers = history.Changes.ToList();
        history.Changes[1] = answers[1] with { Outcome = HistoricalOutcome.Failed, Files = [], Error = "It took too long." };
        var first = history.Hold("repo:other");
        await using var rig = await CommitViewRig.OpenAsync(history, Branch, MomentWith(Moment(), other));
        await rig.UntilAsync(() => rig.List.State.Arrivals == 2);
        Assert.Equal("api 2, other Reading..., web Could not be read again", RepositoriesOf(rig));
        Assert.DoesNotContain("aria-disabled", RetryIn(await rig.HtmlAsync()));

        history.Changes[1] = answers[1];
        var second = history.Hold("repo:web");
        await rig.RetryAsync("web");
        // The button stays where the focus is, and says that it does nothing now.
        Assert.Contains("aria-disabled=\"true\"", RetryIn(await rig.HtmlAsync()));
        Assert.Contains("Reading 1 of 3 repositories...", await rig.HtmlAsync());
        var reads = history.TreeReads;
        first.SetResult();
        await rig.UntilAsync(() => rig.List.State.Arrivals == 3);

        Assert.Equal("api 2, other 1, web Reading...", RepositoriesOf(rig));
        Assert.Contains("Reading 2 of 3 repositories...", await rig.HtmlAsync());
        await rig.PressAsync("Try again");
        Assert.Equal(reads, history.TreeReads);

        second.SetResult();
        await rig.ReadAsync();
        Assert.Equal("api 2, other 1, web 1", RepositoriesOf(rig));
        Assert.DoesNotContain("Try again", await rig.HtmlAsync());

        static string RetryIn(string html) => Regex.Match(html, "<button[^>]*git-changes-tree__retry[^>]*>").Value;
    }

    [Fact]
    public async Task Without_a_Worker_the_files_can_be_read_again_later_and_the_file_that_waits_comes_with_them()
    {
        var history = TwoFiles();
        var answer = history.Changes[0];
        history.Changes[0] = answer with { Outcome = HistoricalOutcome.WorkerUnavailable, Files = [], Error = "The Worker is not connected." };
        await using var rig = await ReadAsync(history);
        await rig.WantAsync(ApiId, "src/b.cs");
        var html = await rig.HtmlAsync();
        Assert.Contains("The files of 1 repository were not read yet.", html);
        Assert.DoesNotContain("No changes", html);

        rig.Bridge.IsWorkerConnected = false;
        await rig.RetryAsync("api");
        Assert.Equal(1, history.TreeReads);

        rig.Bridge.IsWorkerConnected = true;
        history.Changes[0] = answer;
        await rig.RetryAsync("api");
        await rig.UntilAsync(() => rig.Js.Diffs.Count == 1);
        Assert.Equal("src/b.cs", rig.OpenPath);
    }

    // ---- links

    [Fact]
    public async Task A_link_in_a_deleted_passage_opens_the_file_of_the_side_before()
    {
        var history = new FakeHistory()
            .Changed(ApiRange, Change("docs/new.md", GitChangeKind.Renamed, from: "old/doc.md"), Change("old/other.md", GitChangeKind.Deleted))
            .Put(Parent, "old/doc.md", "Some text stays the same here.\n\n[gone](other.md) [kept](keep.md)")
            .Put(Commit, "docs/new.md", "Some text stays the same here.")
            .Put(Parent, "old/other.md", "other, deleted").Put(Parent, "old/keep.md", "keep, before").Put(Commit, "old/keep.md", "keep, after");
        await using var rig = await ReadAsync(history);
        await rig.ClickAsync("docs/new.md");

        await rig.FollowAsync(rig.Address("keep.md"));
        Assert.Contains("keep, before", rig.Js.Documents[^1]);
        var html = await rig.HtmlAsync();
        Assert.Contains($"({Parent[..7]})", html);
        Assert.Contains(">Not changed here<", html);

        await rig.PressAsync(Back);
        Assert.Contains("Some text stays", rig.Js.Documents[^1]);

        await rig.FollowAsync(rig.Address("other.md"));
        Assert.Equal(("old/other.md", "old/other.md"), (rig.OpenPath, rig.MarkedPath));
        Assert.Contains("other, deleted", rig.Js.Documents[^1]);

        await rig.PressAsync(Back);
        Assert.Equal(("docs/new.md", "docs/new.md"), (rig.OpenPath, rig.MarkedPath));
    }

    [Fact]
    public async Task A_link_to_a_file_the_commit_does_not_have_says_so_and_stays()
    {
        await using var rig = await ReadAsync(new FakeHistory().Changed(ApiRange, Change("x.md", GitChangeKind.Added)).Put(Commit, "x.md", "[later](later.md)"));
        await rig.ClickAsync("x.md");
        await rig.FollowAsync("later.md");

        Assert.Equal($"later.md is not in commit {Commit[..7]}.", rig.Toasts.Message);
        Assert.Single(rig.Js.Documents);
        Assert.Equal(("x.md", "x.md"), (rig.OpenPath, rig.MarkedPath));
    }

    [Fact]
    public async Task A_document_cannot_choose_the_side_its_links_belong_to()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("x.md"))
            .Put(Parent, "x.md", "Old.").Put(Commit, "x.md", "New. [a](keep.md?gm-side=before)")
            .Put(Parent, "keep.md", "keep, before").Put(Commit, "keep.md", "keep, after");
        await using var rig = await ReadAsync(history);
        await rig.ClickAsync("x.md");

        await rig.FollowAsync(rig.Address("keep.md"));

        Assert.Contains("keep, after", rig.Js.Documents[^1]);
    }

    [Fact]
    public async Task Back_from_a_linked_document_shows_the_document_it_was_opened_from()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("x.md"), Change("y.md"))
            .Put(Parent, "x.md", "x").Put(Commit, "x.md", "x [one](one.md)").Put(Parent, "y.md", "y").Put(Commit, "y.md", "y, changed")
            .Put(Commit, "one.md", "one [two](two.md)").Put(Commit, "two.md", "two [y](y.md)");
        await using var rig = await ReadAsync(history);
        await rig.ClickAsync("x.md");
        foreach (var link in new[] { "one.md", "two.md", "y.md" })
            await rig.FollowAsync(rig.Address(link));
        Assert.Equal(("y.md", "y.md"), (rig.OpenPath, rig.MarkedPath));

        List<string> shown = [];
        for (var i = 0; i < 3; i++)
        {
            await rig.PressAsync(Back);
            shown.Add($"{rig.OpenPath}: {Regex.Match(rig.Js.Documents[^1], "href=\"([^\"]*)\"").Groups[1].Value}");
        }

        Assert.Equal(["two.md: y.md", "one.md: two.md", "x.md: one.md"], shown);
        Assert.Equal("x.md", rig.MarkedPath);
    }

    // ---- next and previous change

    /// <summary>A comparison can have tens of thousands of files, and a held key steps many times a second: they are put in order once.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("cs")]
    public async Task The_files_in_order_are_not_gone_through_again_for_the_next_step(string? search)
    {
        var files = new CountedFiles([.. Enumerable.Range(0, 30).Select(i => Change($"src/{i:00}.cs", GitChangeKind.Added))]);
        var history = new FakeHistory();
        history.Changes.Add(new HistoricalRepositoryChanges(ApiRange, HistoricalOutcome.Ok, files));
        await using var rig = await ReadAsync(history);
        await rig.SearchAsync(search);
        var first = await rig.List.FilesInOrderAsync(CancellationToken.None);
        files.ReadToTheEnd = 0;

        for (var i = 0; i < 5; i++)
            Assert.Equal(first, await rig.List.FilesInOrderAsync(CancellationToken.None));

        Assert.Equal("src/05.cs", first[5].FilePath);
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
    public async Task The_files_in_order_follow_the_search_and_the_comparison()
    {
        await using var rig = await ReadAsync(TwoFiles(), Branch);
        Assert.Equal(["src/a.cs", "src/b.cs", "index.html"], await OrderAsync());

        await rig.SearchAsync("index");
        Assert.Equal(["index.html"], await OrderAsync());
        await rig.SearchAsync(null);
        Assert.Equal(["src/a.cs", "src/b.cs", "index.html"], await OrderAsync());

        // The file of the other repository is not in this commit.
        await rig.GoToAsync(Moment());
        await rig.ReadAsync();
        Assert.Equal(["src/a.cs", "src/b.cs"], await OrderAsync());

        async Task<IEnumerable<string?>> OrderAsync() => (await rig.List.FilesInOrderAsync(CancellationToken.None)).Select(r => r.FilePath);
    }

    /// <summary>Whether a file has a change is known only when it was read. A press before that would take the person past a file that nobody saw.</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("binary")]
    [InlineData("error")]
    [InlineData("no worker")]
    public async Task A_step_while_the_file_is_read_stays_in_the_file(string answer)
    {
        var history = TwoFiles();
        await using var rig = await ReadAsync(history, Branch);
        await rig.ClickAsync("src/a.cs");
        if (answer != "text")
        {
            history.Diffs["src/b.cs"] = answer switch
            {
                "binary" => new(HistoricalOutcome.Ok, new GitRevisionFileDiff { Document = new GitDiffDocument { Path = "src/b.cs", Comparison = GitDiffComparison.Revision, State = GitDiffContentState.Binary } }),
                "error" => new(HistoricalOutcome.Failed, Error: "It could not be read."),
                _ => new(HistoricalOutcome.WorkerUnavailable, Error: "The Worker is not connected."),
            };
        }

        var held = history.Hold("src/b.cs");
        await rig.ClickAsync("src/b.cs");
        Assert.True(await rig.StepAsync(+1));
        Assert.True(await rig.StepAsync(-1));
        Assert.Empty(rig.Passed);

        await rig.ReleaseAsync(held);
        Assert.Empty(rig.Passed);
        Assert.False(await rig.StepAsync(+1));
        Assert.Equal([+1], rig.Passed);
        Assert.Equal("src/b.cs", rig.OpenPath);
    }

    /// <summary>Until the viewer has the new text it answers for the file before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_step_before_the_viewer_has_the_file_is_not_answered_for_the_file_before(bool isTaken)
    {
        await using var rig = await ReadAsync(TwoFiles(), Branch);
        await rig.ClickAsync("src/a.cs");
        var held = rig.Js.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.ClickAsync("src/b.cs");
        Assert.Equal(2, rig.Js.Diffs.Count);

        Assert.True(await rig.StepAsync(+1));
        Assert.Empty(rig.Passed);
        Assert.Empty(rig.Js.Named("goToNextChange"));

        rig.Js.HeldDiff = null;
        await rig.ReleaseAsync(held, isTaken ? null : new Microsoft.JSInterop.JSException("no"));
        Assert.Equal(isTaken, !(await rig.HtmlAsync()).Contains("The file could not be shown."));

        // A viewer that cannot show the file holds nobody in it.
        Assert.False(await rig.StepAsync(+1));
        Assert.Equal([+1], rig.Passed);
    }

    /// <summary>A document waits for its pictures, and the preview has the one before until then.</summary>
    [Fact]
    public async Task A_step_while_the_document_is_drawn_is_not_answered_for_the_document_before()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("a.md"), Change("b.md"));
        foreach (var name in new[] { "a.md", "b.md" })
            history.Put(Parent, name, "one").Put(Commit, name, name == "b.md" ? "two ![p](a.png)" : "two");
        history.Put(Commit, "a.png", Png);
        await using var rig = await ReadAsync(history);
        await rig.ClickAsync("a.md");
        Assert.Single(rig.Js.Documents);
        var held = history.Hold("a.png");
        await rig.ClickAsync("b.md");
        await rig.UntilAsync(() => history.FileReads.Count > 0);

        Assert.True(await rig.StepAsync(+1));
        Assert.Empty(rig.Passed);
        Assert.Empty(rig.Js.Named("goToNextChange"));

        held.SetResult();
        await rig.UntilAsync(() => rig.Js.Documents.Count == 2);
        Assert.False(await rig.StepAsync(+1));
        Assert.Equal([+1], rig.Passed);
    }

    // ---- the search, the folders and the paths

    [Fact]
    public async Task The_search_the_folders_and_the_open_file_work_across_comparisons()
    {
        await using var rig = await ReadAsync(TwoFiles());
        await rig.ClickAsync("src/a.cs");
        await rig.GoToAsync(Moment(), Branch);
        await rig.ReadAsync();
        Assert.Equal(("src/a.cs", "src/a.cs"), (rig.OpenPath, rig.MarkedPath));
        Assert.Equal(2, rig.Opened.Count); // read again, for the other side before

        await rig.SearchAsync("index");
        Assert.Equal(["index.html"], FilesIn(rig));
        Assert.Contains(">1 of 3 files<", await rig.HtmlAsync());

        await rig.SearchAsync(null);
        await rig.ToggleFolderAsync();
        Assert.Equal(["index.html"], FilesIn(rig));
        Assert.Equal(2, rig.History.TreeReads);
    }

    /// <summary>As at Now: a search and a closed folder hide files, and they are files of the folder all the same.</summary>
    [Fact]
    public async Task The_paths_of_a_repository_are_also_those_that_the_search_and_closed_folders_hide_and_the_new_one_of_a_renamed_file()
    {
        await using var rig = await ReadAsync(
            new FakeHistory().Changed(ApiRange, Change("src/a.cs"), Change("src/b.cs", GitChangeKind.Deleted), Change("src/new.cs", GitChangeKind.Renamed, from: "src/old.cs")));
        await rig.ToggleFolderAsync();
        await rig.SearchAsync("a.cs");

        Assert.Equal(["src/a.cs", "src/b.cs", "src/new.cs"], rig.List.PathsOf(rig.Tree.Rows.First(r => r.Kind == GitChangesTreeRowKind.Repository)));
    }

    /// <summary>The page keeps the closed folders for the next visit. They are all of them, whatever the search shows and however far the read is.</summary>
    [Fact]
    public async Task The_page_is_told_all_closed_folders_also_during_a_search_and_of_what_is_not_read_yet()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("src/deep/a.cs"), Change("src/b.cs"), Change("docs/c.md")).Changed(WebRange, Change("site/x.cs"));
        var held = history.Hold("repo:web");
        string[] before = [$"commit/{WebId}", $"commit/{WebId}/site"];
        await using var rig = await CommitViewRig.OpenAsync(history, Branch, closed: before);
        IReadOnlyCollection<string> told = [];
        rig.List.ClosedChanged += keys => told = keys;
        await rig.UntilAsync(() => rig.List.State.Arrivals == 1);
        var deep = KeyOf("deep");
        await rig.ToggleAsync(r => r.Key == deep);
        Assert.Equal(before.Append(deep).Order(), told.Order());

        await rig.SearchAsync("c.md");
        var docs = KeyOf("docs");
        await rig.ToggleAsync(r => r.Key == docs);
        Assert.Equal(before.Append(deep).Append(docs).Order(), told.Order());

        await rig.SearchAsync(null);
        held.SetResult();
        await rig.ReadAsync();
        Assert.False(rig.Tree.Rows.Single(r => r.Label == "web").IsExpanded);

        string KeyOf(string folder) => rig.Tree.Rows.Single(r => r.Kind == GitChangesTreeRowKind.Folder && r.Label == folder).Key;
    }

    // ---- what cannot be shown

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
        await using var rig = await ReadAsync(history);

        await rig.ClickAsync("src/a.cs");
        var html = await rig.HtmlAsync();
        Assert.Contains("Binary file changed.", html);
        Assert.Matches(">The file mode changed\\.?<", html);

        await rig.ClickAsync("src/b.cs");
        Assert.Contains("Commit abcdef1 is not in this repository.", await rig.HtmlAsync());
        Assert.Empty(rig.Js.Diffs);
    }

    // ---- "No changes" is a statement about the commits: every comparison was made, and all were empty

    [Fact]
    public async Task No_changes_is_said_when_everything_was_compared_and_is_the_same()
    {
        await using var rig = await ReadAsync(new FakeHistory().Changed(ApiRange).Changed(WebRange), Branch);

        Assert.Contains("No changes", await rig.HtmlAsync());
    }

    public static TheoryData<string, string> UnknownChanges => new()
    {
        { "parent missing", "What this commit changed is not known." },
        { "no ranges", "There is nothing that can be compared." },
        { "not all answered", "The files of 1 repository could not be read." },
        { "left the context", "The files of 1 repository could not be read." },
        { "failed", "The files of 1 repository could not be read." },
        { "history cut", "Nothing changed in the part of the history that is known." },
        { "not read yet", "Nothing changed in the part of the history that is known." },
    };

    [Theory]
    [MemberData(nameof(UnknownChanges))]
    public async Task No_changes_is_not_said_when_it_is_not_known(string why, string said)
    {
        var history = new FakeHistory();
        var (moment, comparison) = (Moment(), Branch);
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

        await using var rig = await ReadAsync(history, comparison, moment);
        var html = await rig.HtmlAsync();

        Assert.DoesNotContain("No changes", html);
        Assert.Contains(said, html);
    }

    // ---- without a Worker, and with an answer whose text sounds like it

    [Fact]
    public async Task A_failed_repository_is_said_whatever_its_text_says()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("src/a.cs"));
        history.Changes.Add(new(WebRange, HistoricalOutcome.Failed, [], "Worker not connected."));
        await using var rig = await ReadAsync(history, Branch, Moment(notice: "Its history could not be read: the Worker is not connected."));
        var html = await rig.HtmlAsync();

        Assert.Contains("The files of 1 repository could not be read.", html);
        Assert.Matches("title=\"The Worker did not answer\\.\"[^>]*>Could not be read<", html);
        Assert.Matches("The history of 1 repository is not complete\\.[^<]*</div>\\s*<div class=\"gm-callout__text\">web", html);
        Assert.DoesNotContain("not connected", html);
    }

    [Fact]
    public async Task Without_a_Worker_the_card_says_it_and_no_side_is_empty()
    {
        var history = TwoFiles();
        history.Changes[1] = history.Changes[1] with { Outcome = HistoricalOutcome.WorkerUnavailable, Files = [], Error = "The Worker is not connected." };
        history.Diffs["src/a.cs"] = new(HistoricalOutcome.WorkerUnavailable, Error: "The Worker is not connected.");
        await using var rig = await ReadAsync(history, Branch, isWorkerThere: false);
        Assert.Equal(1, rig.WorkerNotice.Attention);

        await rig.ClickAsync("src/a.cs");
        var html = await rig.HtmlAsync();

        Assert.Equal(2, rig.WorkerNotice.Attention);
        Assert.Contains("The files of 1 repository were not read yet.", html);
        Assert.Contains("The file was not read yet.", html);
        Assert.DoesNotContain("not connected", html);
        Assert.DoesNotContain("No changes", html);
    }

    /// <summary>The card comes back for what the person asked of the viewer, and not for each stop that the timeline goes to.</summary>
    [Fact]
    public async Task A_link_that_needs_the_Worker_brings_its_card_back_and_another_stop_does_not()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("x.md")).Put(Parent, "x.md", "one").Put(Commit, "x.md", "[y](y.md)");
        await using var rig = await ReadAsync(history);
        await rig.ClickAsync("x.md");
        rig.Bridge.IsWorkerConnected = false;
        history.Diffs["y.md"] = history.Diffs["x.md"] = new(HistoricalOutcome.WorkerUnavailable, Error: "The Worker is not connected.");

        await rig.FollowAsync("y.md");
        Assert.Equal(1, rig.WorkerNotice.Attention);
        await rig.GoToAsync(Moment(Rig.Sha("second")));
        Assert.Contains("The file was not read yet.", await rig.HtmlAsync());
        Assert.Equal(1, rig.WorkerNotice.Attention);
    }

    /// <summary>Another Worker was there before the old one was known to be gone, so nobody is told that there was none.</summary>
    [Theory]
    [InlineData("failed repository")]
    [InlineData("failed file")]
    [InlineData("failed link")]
    [InlineData("file is read")]
    [InlineData("link is read")]
    public async Task After_another_Worker_took_over_what_failed_or_got_no_answer_is_asked_again(string what)
    {
        var history = new FakeHistory().Changed(ApiRange, Change("x.md"), Change("z.md")).Put(Parent, "x.md", "one").Put(Commit, "x.md", "[y](y.md)")
            .Put(Commit, "y.md", "linked").Put(Parent, "z.md", "z").Put(Commit, "z.md", "asked for");
        var answer = history.Changes[0];
        if (what == "failed repository")
            history.Changes[0] = answer with { Outcome = HistoricalOutcome.Failed, Files = [], Error = "It went away." };
        await using var rig = await ReadAsync(history);
        var (isLink, file) = (what.Contains("link"), what.Contains("link") ? "y.md" : "z.md");
        if (isLink)
            await rig.ClickAsync("x.md");
        if (what is "failed file" or "failed link")
            history.Diffs[file] = new(HistoricalOutcome.Failed, Error: "It went away.");
        if (what.EndsWith("is read"))
            history.Hold(file); // for ever

        await (isLink ? rig.FollowAsync(file) : rig.WantAsync(ApiId, file));
        Assert.Equal(what.StartsWith("failed"), (await rig.HtmlAsync()).Contains("It went away."));
        Assert.Equal(isLink ? 1 : 0, rig.Js.Documents.Count);

        history.Held.Clear();
        history.Diffs.Clear();
        history.Changes[0] = answer;
        await rig.ReplaceWorkerAsync();

        Assert.Contains(isLink ? "linked" : "asked for", rig.Js.Documents[^1]);
        Assert.Equal(file, rig.OpenPath);
        Assert.DoesNotContain("It went away.", await rig.HtmlAsync());
    }

    /// <summary>What a commit has does not change with the Worker.</summary>
    [Fact]
    public async Task Another_Worker_reads_no_text_again_that_is_on_screen()
    {
        await using var rig = await ReadAsync(TwoFiles());
        await rig.ClickAsync("src/a.cs");
        var (html, calls) = (await rig.HtmlAsync(), rig.Js.Calls.Count);
        rig.History.Hold("src/a.cs");

        await rig.ReplaceWorkerAsync();

        Assert.Equal((html, calls, 1), (await rig.HtmlAsync(), rig.Js.Calls.Count, rig.Opened.Count));
    }

    // ---- files with one side, a root and a merge

    [Fact]
    public async Task A_copied_file_shows_its_source_as_the_side_before()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("docs/copy.md", GitChangeKind.Copied, from: "src/source.md"))
            .Put(Parent, "src/source.md", "source, before ![p](a.png)").Put(Commit, "docs/copy.md", "copy, after ![p](a.png)")
            .Put(Parent, "src/a.png", [.. Png, 1]).Put(Commit, "docs/a.png", [.. Png, 2]);
        await using var rig = await ReadAsync(history);
        await rig.ClickAsync("docs/copy.md");
        await rig.PressAsync("Before");

        Assert.Contains("source, before", rig.Js.Documents[^1]);
        Assert.DoesNotContain("copy, after", rig.Js.Documents[^1]);
        Assert.Contains($"base64,{Convert.ToBase64String([.. Png, 1])}", rig.Js.Documents[^1]);
        Assert.Contains($"({Parent[..7]}, parent)", await rig.HtmlAsync());
    }

    [Fact]
    public async Task A_root_commit_shows_its_files_as_new()
    {
        var moment = Moment();
        moment = moment with { Commit = moment.Commit with { ParentSha = null } };
        await using var rig = await ReadAsync(new FakeHistory().Changed(ApiRange with { FromSha = null }, Change("a.cs", GitChangeKind.Added)).Put(Commit, "a.cs", "first"), moment: moment);
        await rig.ClickAsync("a.cs");
        var html = await rig.HtmlAsync();

        Assert.Equal([("", "first")], rig.Js.Diffs);
        Assert.Contains("(nothing before)", html);
        Assert.DoesNotContain("not known", html);
    }

    [Fact]
    public async Task A_merge_is_compared_with_its_first_parent()
    {
        await using var rig = await ReadAsync(TwoFiles(), moment: Moment());
        await rig.ClickAsync("src/a.cs");
        Assert.Contains($"({Parent[..7]}, parent)", await rig.HtmlAsync());
    }

    // ---- lifetime

    [Fact]
    public async Task An_error_of_the_page_while_a_file_is_shown_is_not_lost()
    {
        await using var rig = await ReadAsync(TwoFiles());
        rig.OnShown = () => throw new InvalidOperationException("The page failed.");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await rig.ClickAsync("src/a.cs");
            await rig.HtmlAsync();
        });
        Assert.Equal("The page failed.", error.Message);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("diff")]
    [InlineData("render")]
    [InlineData("viewer")]
    [InlineData("step")]
    public async Task Leaving_while_something_runs_ends_it_without_an_error_and_gives_everything_back(string running)
    {
        var history = new FakeHistory { IgnoresCancellation = true }
            .Changed(ApiRange, Change("x.md"), Change("a.cs")).Put(Parent, "x.md", "one").Put(Commit, "x.md", "two ![p](a.png)").Put(Commit, "a.png", Png)
            .Put(Parent, "a.cs", "1").Put(Commit, "a.cs", "2");
        var held = running == "list" ? history.Hold("repo:api") : null!;
        var rig = await CommitViewRig.OpenAsync(history);
        var work = Task.CompletedTask;
        if (running != "list")
        {
            await rig.ReadAsync();
            if (running == "step")
                await rig.ClickAsync("a.cs");
            held = running switch
            {
                "step" => rig.Js.HeldStep = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                "diff" => history.Hold("x.md"),
                "render" => history.Hold("a.png"),
                _ => rig.Js.HeldDiff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            };
            if (running == "step")
                work = rig.StepAsync(+1);
            else
                await rig.ClickAsync(running == "viewer" ? "a.cs" : "x.md");
            await rig.UntilAsync(() => running switch { "step" => rig.Js.Named("goToNextChange").Count > 0, "diff" => rig.OpenPath is not null, "render" => history.FileReads.Count > 0, _ => rig.Js.Diffs.Count > 0 });
        }

        var (viewer, list) = (rig.Viewer, rig.List);
        await rig.DisposeAsync();
        held.SetResult();
        await work.WaitAsync(Limit);
        await Task.Delay(50);

        Assert.Empty(rig.Js.Documents);
        Assert.Empty(rig.Passed);
        Assert.Throws<ObjectDisposedException>(() => ((CancellationTokenSource)Field(viewer, "_read")!).Token);
        Assert.Null(Field(list, "Changed")); // nobody hears them any more
        Assert.Null(Field(rig.WorkerNotice, "Changed"));

        static object? Field(object owner, string name) =>
            owner.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(owner);
    }

    [Fact]
    public async Task The_buttons_of_the_preview_say_which_one_is_pressed()
    {
        await using var rig = await ReadAsync(new FakeHistory().Changed(ApiRange, Change("x.md")).Put(Parent, "x.md", "one").Put(Commit, "x.md", "two"));
        await rig.ClickAsync("x.md");
        await rig.PressAsync("After");
        var html = await rig.HtmlAsync();
        html = html[html.IndexOf("changes-viewer__bar", StringComparison.Ordinal)..];

        Assert.Equal(
            ["Source false", "Preview true", "Changes false", "After true", "Before false"],
            Regex.Matches(html, "aria-pressed=\"(\\w+)\"[^>]*>([^<]+)</button>").Select(m => $"{m.Groups[2].Value.Trim()} {m.Groups[1].Value}"));
    }

    // ---- the head of the panel

    [Fact]
    public async Task The_head_says_what_is_compared_and_how_many_files_there_are()
    {
        var history = new FakeHistory().Changed(ApiRange, Change("src/a.cs"), Change("src/b.cs"), Change("src/new.cs", GitChangeKind.Added));
        await using var rig = await ReadAsync(history);
        Assert.Equal(("This commit", "3 files"), HeadOf(await rig.HtmlAsync()));
        await rig.SearchAsync("new.cs");
        Assert.Equal(("This commit", "1 of 3 files"), HeadOf(await rig.HtmlAsync()));

        // Nothing to count.
        await using var none = await ReadAsync(new FakeHistory().Changed(ApiRange).Changed(WebRange), Branch);
        Assert.Equal(("Branch to here", ""), HeadOf(await none.HtmlAsync()));

        // A side commit was never a state of the Workspace.
        await using var side = await ReadAsync(TwoFiles(), Branch, Moment(isSide: true));
        var html = await side.HtmlAsync();
        Assert.Equal("This commit", HeadOf(html).Compared);
        Assert.Matches("<button(?=[^>]*title=\"The Workspace was never in the state of this commit\")(?=[^>]* disabled)[^>]*>Branch to here<", html);

        static (string Compared, string Count) HeadOf(string html) => (
            Regex.Match(html, "<button(?=[^>]*aria-pressed=\"true\")[^>]*>(This commit|Branch to here)<").Groups[1].Value,
            Regex.Match(html, "role=\"status\">([^<]*files?[^<]*)</span>").Groups[1].Value);
    }

    /// <summary>The subject is text of anybody. The short id stands beside it, and the whole one is in the title, with the repository.</summary>
    [Fact]
    public async Task The_head_names_the_commit_as_text()
    {
        await using var rig = await ReadAsync(TwoFiles());
        var html = await rig.HtmlAsync(); // decoded
        Assert.Matches($"<div[^>]*title=\"api {Commit}\\s+Add <b>things</b>\"[^>]*>\\s*<span[^>]*><bdi>Add <b>things</b></bdi></span>\\s*<code[^>]*>{Commit[..7]}</code>\\s*</div>\\s*<div[^>]*>\\s*<span[^>]*><bdi>Ada</bdi></span>", html);

        await using var side = await ReadAsync(TwoFiles(), moment: Moment(isSide: true));
        Assert.Contains($"<bdi>Ada</bdi>, merged by {Rig.Sha("merge")[..7]}</span>", await side.HtmlAsync());
    }
}
