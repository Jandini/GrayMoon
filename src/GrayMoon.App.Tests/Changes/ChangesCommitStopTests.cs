using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using static GrayMoon.App.Tests.Changes.FakeHistory;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The commit at which the timeline rests: one moment and one read of its changes, for the list and for the viewer.</summary>
public sealed class ChangesCommitStopTests : IDisposable
{
    private static readonly WorkspaceFeatureContextId Context = new(3);
    private static readonly string Other = Rig.Sha("other");

    private readonly FakeHistory _history = new FakeHistory().Changed(ApiRange, Change("src/a.cs")).Changed(WebRange, Change("w.cs"));
    private readonly Recorder<IHistoricalChangesReadService> _reads;
    private readonly FakeWorkerBridge _bridge = new() { IsWorkerConnected = true };
    private readonly WorkerNoticeService _notice;
    private readonly ChangesCommitStop _stop;
    private int _heard;

    public ChangesCommitStopTests()
    {
        _reads = Recorder<IHistoricalChangesReadService>.Create(_history);
        _reads.Answers["OpenStepAsync"] = args => Ok(Moment((int)args[3]! == 0 ? Commit : Other));
        _reads.Answers["OpenSideCommitAsync"] = args => Ok(Moment((string)args[3]!, isSide: true));
        _notice = new(new WorkerConnectionTracker(appSemVer: null), _bridge);
        _stop = new(_reads.Service, new HistoricalMarkdownRenderer(_reads.Service, new MarkdownProseDiffService()), _notice, NullLogger.Instance);
        _stop.Changed += () => _heard++;
    }

    public void Dispose() => _stop.Dispose();

    private static Task<HistoricalAnswer<HistoricalMoment>> Ok(HistoricalMoment moment) => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.Ok, moment));

    private static BranchActivityReview Step(int index, string comparison = "commit", string generation = "g") =>
        new() { Generation = generation, StepIndex = index, RepositoryId = ApiId, Sha = index == 0 ? Commit : Other, Comparison = comparison };

    private Task GoToAsync(BranchActivityReview? at) => _stop.GoToAsync(1, Context, at);

    /// <summary>It has no files, and its viewer is another one than that of the commit before.</summary>
    [Fact]
    public async Task The_start_of_the_branch_ends_the_read_of_the_commit_and_has_sources_of_its_own()
    {
        var held = _history.Hold("repo:api");
        await GoToAsync(Step(0));
        var (viewer, wait) = (_stop.Viewer, WaitForApi(_stop.Reader!));

        _stop.GoToStart(1, Context);

        await AssertEndedAsync(wait);
        Assert.Null(_stop.Moment);
        Assert.IsType<StartViewerSource>(_stop.Viewer);
        Assert.NotSame(viewer, _stop.Viewer);
        Assert.Equal((ChangeListPhase.Ready, 0, null), (_stop.Files!.State.Phase, _stop.Files.State.Rows.Count, _stop.Files.State.Error));
        Assert.Equal(new ChangeListIdentity(1, Context.Value), _stop.Files.State.Identity);

        held.TrySetResult();
        await GoToAsync(null);
        Assert.Null(_stop.Files);
        Assert.Null(_stop.Viewer);
    }

    /// <summary>Somebody who waits for the repository that does not answer. The end of the read ends the wait too.</summary>
    private static Task WaitForApi(CommitChangesReader reader) => reader.GetAsync(ApiId, CancellationToken.None);

    private static Task AssertEndedAsync(Task wait) => Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(10)));

    [Fact]
    public async Task The_list_and_the_viewer_of_a_commit_share_one_read()
    {
        await GoToAsync(Step(0));

        Assert.Equal((Commit, HistoricalComparison.ThisCommit), (_stop.Moment!.Commit.Sha, _stop.Comparison));
        var answer = await _stop.Viewer!.OpenAsync(new(ApiId, "src/a.cs", null, false, Commit), isRetry: false, CancellationToken.None);
        Assert.NotEqual(HistoricalOutcome.Ok, answer.Outcome); // this history has no text; the question alone counts
        Assert.Contains(_stop.Files!.State.Rows, r => r.FilePath == "src/a.cs");
        Assert.Equal(1, _history.TreeReads);
        Assert.True(_heard > 0);
    }

    [Fact]
    public async Task Another_commit_or_comparison_has_a_read_of_its_own_and_ends_the_one_before()
    {
        _history.Hold("repo:api");
        await GoToAsync(Step(0));
        var (first, files) = (WaitForApi(_stop.Reader!), _stop.Files);
        Assert.False(first.IsCompleted);

        await GoToAsync(Step(0, "branch"));
        Assert.Equal(HistoricalComparison.BranchToHere, _stop.Comparison);
        Assert.NotSame(files, _stop.Files);
        await AssertEndedAsync(first);
        Assert.Single(_reads.Named("OpenStepAsync")); // the moment is the same

        var second = WaitForApi(_stop.Reader!);
        await GoToAsync(Step(1, "branch"));
        Assert.Equal(Other, _stop.Moment!.Commit.Sha);
        await AssertEndedAsync(second);
    }

    private Task PlayAsync(int step) => _stop.GoToAsync(1, Context, Step(step), isPlaying: true);

    /// <summary>The list goes with the playback. It is never empty in between, and each commit is one change of the page.</summary>
    [Fact]
    public async Task While_commits_are_played_each_is_shown_when_its_files_are_there()
    {
        await PlayAsync(0);
        Assert.Equal((Commit, ChangeListPhase.Ready, 1), (_stop.Moment!.Commit.Sha, _stop.Files!.State.Phase, _heard));
        var files = _stop.Files;

        var held = _history.Hold("repo:api");
        var next = PlayAsync(1);
        Assert.Same(files, _stop.Files);
        Assert.Equal(Commit, _stop.Moment!.Commit.Sha);
        Assert.Equal(1, _heard);

        held.SetResult();
        await next.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((Other, ChangeListPhase.Ready, 2), (_stop.Moment!.Commit.Sha, _stop.Files!.State.Phase, _heard));
    }

    /// <summary>A list that took longer than the next commit is shown all the same, or none would ever be.</summary>
    [Fact]
    public async Task Commits_that_come_faster_than_their_files_are_left_out_and_the_list_still_goes_on()
    {
        List<string> shown = [];
        _stop.Changed += () => shown.Add(_stop.Moment!.Commit.Sha);
        _reads.Answers["OpenStepAsync"] = args => Ok(Moment(Rig.Sha($"step {args[3]}")));
        var held = _history.Hold("repo:api");
        var all = Enumerable.Range(0, 5).Select(PlayAsync).ToList();

        _history.Held.Clear();
        held.SetResult();
        await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal([Rig.Sha("step 0"), Rig.Sha("step 4")], shown);
        Assert.Equal(2, _history.TreeReads);
    }

    /// <summary>What is still being prepared is not where the person is any more.</summary>
    [Theory]
    [InlineData("rest")]
    [InlineData("now")]
    [InlineData("start")]
    public async Task A_playback_that_ends_leaves_the_commit_that_was_being_prepared(string end)
    {
        var held = _history.Hold("repo:api");
        var played = PlayAsync(0);
        _history.Held.Clear();
        if (end == "start")
            _stop.GoToStart(1, Context);
        else
            await GoToAsync(end == "rest" ? Step(1) : null);
        held.SetResult();
        await played.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(end == "rest" ? Other : null, _stop.Moment?.Commit.Sha);
        Assert.Equal(end == "now", _stop.Files is null);
    }

    /// <summary>Play is pressed at a commit that is not open yet, and the playback goes on from there or rests there again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_commit_that_was_still_being_opened_when_the_playback_began_is_shown(bool isPlayed)
    {
        var late = new TaskCompletionSource<HistoricalAnswer<HistoricalMoment>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reads.Answers["OpenStepAsync"] = _ => late.Task;
        var opened = GoToAsync(Step(0));
        _reads.Answers["OpenStepAsync"] = _ => Ok(Moment(Commit));

        if (isPlayed)
            await PlayAsync(0);
        else
            await Task.WhenAll(PlayAsync(0), GoToAsync(Step(0)));
        late.SetResult(new(HistoricalOutcome.Ok, Moment(Commit)));
        await opened.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal((Commit, ChangeListPhase.Ready), (_stop.Moment?.Commit.Sha, _stop.Files?.State.Phase));
    }

    /// <summary>Pause and Play again, before the files of the first playback were there.</summary>
    [Fact]
    public async Task What_an_earlier_playback_prepared_is_not_shown_in_the_next_one()
    {
        List<string> shown = [];
        _stop.Changed += () => shown.Add(_stop.Moment!.Commit.Sha);
        _reads.Answers["OpenStepAsync"] = args => Ok(Moment(Rig.Sha($"step {args[3]}")));
        var held = _history.Hold("repo:api");
        var first = PlayAsync(0);
        _history.Held.Clear();

        await GoToAsync(Step(1));
        await PlayAsync(2);
        held.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal([Rig.Sha("step 1"), Rig.Sha("step 2")], shown.Distinct());
    }

    /// <summary>The list is there already: the end of the playback reads and changes nothing.</summary>
    [Fact]
    public async Task At_the_commit_where_the_playback_rests_the_list_stays_the_same()
    {
        await PlayAsync(1);
        var (files, reads) = (_stop.Files, _history.TreeReads);

        await GoToAsync(Step(1));

        Assert.Same(files, _stop.Files);
        Assert.Equal((reads, 1), (_history.TreeReads, _heard));
    }

    [Fact]
    public async Task A_commit_that_cannot_be_opened_is_passed_over_while_commits_are_played()
    {
        await PlayAsync(0);
        var files = _stop.Files;
        _reads.Answers["OpenStepAsync"] = args => (int)args[3]! == 1 ? throw new InvalidOperationException("no") : Ok(Moment(Rig.Sha("third")));

        await PlayAsync(1);
        Assert.Same(files, _stop.Files);
        await PlayAsync(2);
        Assert.Equal(Rig.Sha("third"), _stop.Moment!.Commit.Sha);
    }

    /// <summary>Now, and under the hand on the timeline.</summary>
    [Fact]
    public async Task Without_a_commit_there_is_no_list_and_the_read_ends()
    {
        _history.Hold("repo:api");
        await GoToAsync(Step(0));
        var wait = WaitForApi(_stop.Reader!);
        await GoToAsync(null);

        Assert.True(_stop is { Moment: null, Files: null, Viewer: null, Reader: null });
        await AssertEndedAsync(wait);
    }

    /// <summary>A new commit elsewhere gives every step another number. The list of this one does not move.</summary>
    [Fact]
    public async Task A_newer_history_with_the_same_moment_keeps_the_list()
    {
        await GoToAsync(Step(0));
        var (files, reads) = (_stop.Files, _history.TreeReads);

        await GoToAsync(Step(0, generation: "g2"));

        Assert.Same(files, _stop.Files);
        Assert.Equal((2, reads), (_reads.Named("OpenStepAsync").Count, _history.TreeReads));
    }

    /// <summary>Commits arrive one after the other, and the history that was asked for is an older one already. None of it is about this commit.</summary>
    [Theory]
    [InlineData(HistoricalOutcome.GenerationGone)]
    [InlineData(HistoricalOutcome.Failed)]
    [InlineData(HistoricalOutcome.WorkerUnavailable)]
    [InlineData(null)]
    public async Task A_newer_history_that_cannot_be_read_leaves_the_open_commit_as_it_is(HistoricalOutcome? outcome)
    {
        await GoToAsync(Step(0));
        var (files, viewer, reader, reads, heard) = (_stop.Files, _stop.Viewer, _stop.Reader, _history.TreeReads, _heard);

        Refuse(outcome);
        await GoToAsync(Step(0, generation: "g2"));
        _reads.Answers["OpenStepAsync"] = _ => Ok(Moment());
        await GoToAsync(Step(0, generation: "g3"));

        Assert.Equal(3, _reads.Named("OpenStepAsync").Count);
        Assert.Same(files, _stop.Files);
        Assert.Same(viewer, _stop.Viewer);
        Assert.Same(reader, _stop.Reader);
        Assert.Equal((Commit, reads, heard), (_stop.Moment!.Commit.Sha, _history.TreeReads, _heard));
    }

    /// <summary>After a rewrite of the branch the stored history does not have the commit any more, whatever the map asked for.</summary>
    [Theory]
    [InlineData(HistoricalOutcome.GenerationGone)]
    [InlineData(HistoricalOutcome.NotFound)]
    [InlineData(HistoricalOutcome.CommitGone)]
    public async Task A_commit_that_the_branch_lost_is_said_to_be_gone(HistoricalOutcome outcome)
    {
        await GoToAsync(Step(0));
        Refuse(outcome);
        _reads.Answers["IsOnBranchAsync"] = _ => Task.FromResult(false);
        await GoToAsync(Step(0, generation: "g2"));

        Assert.Null(_stop.Moment);
        Assert.Equal(Gone, _stop.Files!.State.Error);
        await _stop.Files.RetryAsync(null);
        Assert.Equal(Gone, _stop.Files!.State.Error);

        // The branch has it again.
        _reads.Answers["OpenStepAsync"] = _ => Ok(Moment());
        await GoToAsync(Step(0, generation: "g3"));
        Assert.Contains(_stop.Files!.State.Rows, r => r.FilePath == "src/a.cs");
    }

    /// <summary>That it is gone is said only when it is known.</summary>
    [Fact]
    public async Task When_nobody_can_say_whether_the_branch_has_the_commit_it_stays()
    {
        await GoToAsync(Step(0));
        var files = _stop.Files;
        Refuse(HistoricalOutcome.GenerationGone);
        _reads.Answers["IsOnBranchAsync"] = _ => throw new IOException("database is locked");
        await GoToAsync(Step(0, generation: "g2"));

        Assert.Same(files, _stop.Files);
    }

    [Fact]
    public async Task The_other_comparison_is_shown_also_when_the_newer_history_cannot_be_read()
    {
        await GoToAsync(Step(0));
        Refuse(HistoricalOutcome.GenerationGone);
        await GoToAsync(Step(0, "branch", "g2"));

        Assert.Equal((Commit, HistoricalComparison.BranchToHere), (_stop.Moment!.Commit.Sha, _stop.Comparison));
        Assert.Equal(ChangeListPhase.Ready, _stop.Files!.State.Phase);
    }

    [Fact]
    public async Task While_it_is_asked_whether_the_branch_has_the_commit_the_person_can_go_on()
    {
        await GoToAsync(Step(0));
        Refuse(HistoricalOutcome.GenerationGone);
        var held = new TaskCompletionSource<bool>();
        _reads.Answers["IsOnBranchAsync"] = _ => held.Task;
        var asking = GoToAsync(Step(0, generation: "g2"));
        _reads.Answers["OpenStepAsync"] = _ => Ok(Moment(Other));
        await GoToAsync(Step(1, generation: "g2"));
        held.SetResult(false);
        await asking;

        Assert.Equal(Other, _stop.Moment!.Commit.Sha);
    }

    /// <summary>What is known of the commit before it says nothing about the next one.</summary>
    [Fact]
    public async Task Another_commit_is_not_said_to_be_gone_because_the_one_before_is()
    {
        await GoToAsync(Step(0));
        Refuse(HistoricalOutcome.GenerationGone);
        _reads.Answers["IsOnBranchAsync"] = _ => Task.FromResult(false);
        await GoToAsync(Step(1, generation: "g2"));

        Assert.NotNull(_stop.Files!.State.Error);
        Assert.NotEqual(Gone, _stop.Files.State.Error);
    }

    private const string Gone = "This commit is no longer in the history of the branch.";

    private void Refuse(HistoricalOutcome? outcome) => _reads.Answers["OpenStepAsync"] = _ => outcome is { } known
        ? Task.FromResult(new HistoricalAnswer<HistoricalMoment>(known, Error: "no"))
        : Task.FromException<HistoricalAnswer<HistoricalMoment>>(new InvalidOperationException("no"));

    [Fact]
    public async Task The_same_stop_asks_nothing_again()
    {
        await GoToAsync(Step(0));
        var heard = _heard;
        await GoToAsync(Step(0) with { Path = "src/a.cs" }); // another selected file

        Assert.Single(_reads.Named("OpenStepAsync"));
        Assert.Equal(heard, _heard);
    }

    [Fact]
    public async Task An_answer_that_comes_after_the_person_went_on_is_not_used()
    {
        var late = new TaskCompletionSource<HistoricalAnswer<HistoricalMoment>>();
        _reads.Answers["OpenStepAsync"] = args => (int)args[3]! == 0 ? late.Task : Ok(Moment(Other));
        var first = GoToAsync(Step(0));
        Assert.Null(_stop.Files); // not known yet: the panel keeps what it has

        await GoToAsync(Step(1));
        late.SetResult(new(HistoricalOutcome.Ok, Moment()));
        await first;

        Assert.Equal(Other, _stop.Moment!.Commit.Sha);
    }

    [Fact]
    public async Task The_same_step_of_another_context_is_another_stop()
    {
        await GoToAsync(Step(0));
        await _stop.GoToAsync(1, new WorkspaceFeatureContextId(4), Step(0));

        Assert.Equal(2, _reads.Named("OpenStepAsync").Count);
    }

    [Fact]
    public async Task A_merged_commit_is_opened_by_its_id()
    {
        await GoToAsync(new() { RepositoryId = ApiId, Sha = Other });

        Assert.Equal([1, Context, ApiId, Other], _reads.Named("OpenSideCommitAsync").Single().Take(4));
        Assert.True(_stop.Moment!.Commit.IsSideCommit);
    }

    /// <summary>The reason is where the files would be, with the button that asks again.</summary>
    [Theory]
    [InlineData(HistoricalOutcome.CommitGone, null, "This commit is no longer in the history of the branch.")]
    [InlineData(HistoricalOutcome.NotFound, null, "This commit is no longer in the history of the branch.")]
    [InlineData(HistoricalOutcome.GenerationGone, null, "The history changed a moment ago. Try again when the map has it.")]
    [InlineData(HistoricalOutcome.Failed, "broken", "broken")]
    [InlineData(null, null, "The commit could not be opened. The log has the reason.")]
    public async Task A_commit_that_cannot_be_opened_says_why_in_the_list(HistoricalOutcome? outcome, string? error, string said)
    {
        _reads.Answers["OpenStepAsync"] = _ => outcome is { } known
            ? Task.FromResult(new HistoricalAnswer<HistoricalMoment>(known, Error: error))
            : Task.FromException<HistoricalAnswer<HistoricalMoment>>(new InvalidOperationException("no"));
        await GoToAsync(Step(0));

        Assert.Null(_stop.Moment);
        Assert.Equal((ChangeListPhase.Failed, said), (_stop.Files!.State.Phase, _stop.Files.State.Error));
        Assert.Equal(new ChangeListIdentity(1, Context.Value), _stop.Files.State.Identity);

        _reads.Answers["OpenStepAsync"] = _ => Ok(Moment());
        await _stop.Files.RetryAsync(null);
        Assert.Equal(Commit, _stop.Moment!.Commit.Sha);
        Assert.Contains(_stop.Files!.State.Rows, r => r.FilePath == "src/a.cs");
    }

    [Fact]
    public async Task Without_the_worker_the_card_says_why_and_a_retry_is_refused()
    {
        _reads.Answers["OpenStepAsync"] = _ => Task.FromResult(new HistoricalAnswer<HistoricalMoment>(HistoricalOutcome.WorkerUnavailable, Error: "away"));
        _bridge.IsWorkerConnected = false;
        await GoToAsync(Step(0));

        Assert.Equal("The commit was not read yet.", _stop.Files!.State.Error);
        var attention = _notice.Attention;
        Assert.True(attention > 0);
        await _stop.Files.RetryAsync(null);
        Assert.Equal(attention + 1, _notice.Attention);
        Assert.Single(_reads.Named("OpenStepAsync"));
    }

    /// <summary>The text of the search box counts at every stop, also for the list that is made later.</summary>
    [Fact]
    public async Task The_search_goes_on_at_the_next_commit()
    {
        await _stop.SearchAsync("nothing like it");
        await GoToAsync(Step(0));
        Assert.DoesNotContain(_stop.Files!.State.Rows, r => r.FilePath is not null);

        await _stop.SearchAsync("");
        Assert.Contains(_stop.Files.State.Rows, r => r.FilePath is not null);
    }

    /// <summary>S-11: closed folders come back at the commit in which they were closed. At another one all are open, as at the first visit.</summary>
    [Fact]
    public async Task Closed_folders_belong_to_their_commit()
    {
        await GoToAsync(Step(0));
        await _stop.Files!.ToggleAsync(_stop.Files.State.Rows.Single(r => r.Label == "src"));
        var closed = _stop.Closed;
        Assert.Equal((Commit, 1), (closed!.Sha, closed.Folders.Count));

        await GoToAsync(Step(1));
        Assert.Contains(_stop.Files!.State.Rows, r => r.FilePath == "src/a.cs");
        await GoToAsync(Step(0));
        Assert.DoesNotContain(_stop.Files!.State.Rows, r => r.FilePath == "src/a.cs");

        using var next = new ChangesCommitStop(_reads.Service, new HistoricalMarkdownRenderer(_reads.Service, new MarkdownProseDiffService()), _notice, NullLogger.Instance) { Closed = closed };
        await next.GoToAsync(1, Context, Step(0));
        Assert.DoesNotContain(next.Files!.State.Rows, r => r.FilePath == "src/a.cs");
    }

    [Fact]
    public async Task Nothing_is_said_after_the_end()
    {
        var late = new TaskCompletionSource<HistoricalAnswer<HistoricalMoment>>();
        _reads.Answers["OpenStepAsync"] = _ => late.Task;
        var opening = GoToAsync(Step(0));
        _stop.Dispose();
        var heard = _heard;
        late.SetResult(new(HistoricalOutcome.Ok, Moment()));
        await opening;

        Assert.Equal(heard, _heard);
        Assert.Null(_stop.Files);
    }
}
