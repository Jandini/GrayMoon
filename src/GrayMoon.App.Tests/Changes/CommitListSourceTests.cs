using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging.Abstractions;
using static GrayMoon.App.Tests.Changes.FakeHistory;

namespace GrayMoon.App.Tests.Changes;

/// <summary>The files of a commit as the one list has them.</summary>
public sealed class CommitListSourceTests
{
    private readonly FakeHistory _history = new();
    private readonly FakeWorkerBridge _bridge = new() { IsWorkerConnected = true };
    private readonly WorkerNoticeService _notice;

    public CommitListSourceTests() => _notice = new(new WorkerConnectionTracker(appSemVer: null), _bridge);

    private CommitListSource Open(HistoricalComparison comparison = HistoricalComparison.ThisCommit, HistoricalMoment? moment = null, IReadOnlyCollection<string>? closed = null) =>
        new(new CommitChangesReader(_history, moment ?? Moment(), comparison, NullLogger.Instance), _notice, closed);

    /// <summary>One text for each row, moved in by its depth.</summary>
    private static List<string> Rows(CommitListSource list) =>
        list.State.Rows.Select(r => new string(' ', r.Depth) + r.Label + (r.Count is { } count ? $" {count}" : "") + (r.StateText is { } state ? $": {state}" : "")).ToList();

    private static async Task UntilAsync(Func<bool> isSo)
    {
        for (var i = 0; i < 3000 && !isSo(); i++)
            await Task.Delay(10);
        Assert.True(isSo());
    }

    [Fact]
    public async Task The_repositories_are_there_from_the_start_and_each_gets_its_files_when_they_are_read()
    {
        _history.Changed(ApiRange, Change("src/a.cs"), Change("b.cs")).Changed(WebRange);
        var (api, web) = (_history.Hold("repo:api"), _history.Hold("repo:web"));
        using var list = Open(HistoricalComparison.BranchToHere);
        var heard = 0;
        list.Changed += () => heard++;

        Assert.Equal(["api: Reading...", "web: Reading..."], Rows(list));
        Assert.Equal((ChangeListPhase.Reading, "Reading 0 of 2 repositories...", 0), (list.State.Phase, list.CountText, list.State.Arrivals));

        api.SetResult();
        await UntilAsync(() => list.State.Arrivals == 1);
        Assert.Equal(["api 2", " src", "  a.cs", " b.cs", "web: Reading..."], Rows(list));
        Assert.Equal((ChangeListPhase.Ready, "Reading 1 of 2 repositories..."), (list.State.Phase, list.CountText));

        web.SetResult();
        await UntilAsync(() => list.State.Arrivals == 2);
        Assert.Equal("web: 0 files", Rows(list)[^1]);
        Assert.Equal((ChangeListPhase.Ready, null, "2 files"), (list.State.Phase, list.State.Error, list.CountText));
        Assert.True(heard >= 2);
    }

    [Fact]
    public async Task A_repository_that_could_not_be_read_keeps_the_files_of_the_others_and_is_read_again_on_request()
    {
        _history.Changed(WebRange, Change("w.cs"));
        _history.Changes.Add(new(ApiRange, HistoricalOutcome.Failed, [], "no such object"));
        using var list = Open(HistoricalComparison.BranchToHere);
        await UntilAsync(() => list.State.Arrivals == 2);

        var failed = list.State.Rows[0];
        Assert.Equal(["api: Could not be read", "web 1", " w.cs"], Rows(list));
        Assert.Equal(("no such object", true), (failed.StateTitle, failed.CanRetry));
        Assert.Equal((ChangeListPhase.Failed, "The files of 1 repository could not be read.", "1 file in 1 of 2 repositories"), (list.State.Phase, list.State.Error, list.CountText));

        _history.Changes.RemoveAll(c => c.Range.RepositoryId == ApiId);
        _history.Changed(ApiRange, Change("a.cs"));
        var held = _history.Hold("repo:api");
        var again = list.RetryAsync(failed);
        Assert.Equal("api: Reading...", Rows(list)[0]);
        Assert.True(list.State.Rows[0] is { IsRetrying: true, CanRetry: false });
        held.SetResult();
        await again;
        Assert.Equal(["api 1", " a.cs", "web 1", " w.cs"], Rows(list));
        Assert.Equal([ApiId], _history.Asked);
        Assert.Null(list.State.Error);
    }

    [Fact]
    public async Task Try_again_in_one_row_leaves_the_other_repositories_as_they_are()
    {
        _history.Changes.Add(new(ApiRange, HistoricalOutcome.Failed, [], "no"));
        _history.Changes.Add(new(WebRange, HistoricalOutcome.Failed, [], "no"));
        using var list = Open(HistoricalComparison.BranchToHere);
        await UntilAsync(() => list.State.Arrivals == 2);

        var held = _history.Hold("repo:api");
        var again = list.RetryAsync(list.State.Rows[0]);
        Assert.Equal(["api: Reading...", "web: Could not be read"], Rows(list));
        held.SetResult();
        await again;
        Assert.Equal(["api: Could not be read", "web: Could not be read"], Rows(list));
    }

    [Fact]
    public async Task Without_the_worker_a_retry_is_refused_and_the_card_says_why()
    {
        _history.Changes.Add(new(ApiRange, HistoricalOutcome.WorkerUnavailable, [], "away"));
        _bridge.IsWorkerConnected = false;
        using var list = Open();
        await UntilAsync(() => list.State.Arrivals == 1);

        Assert.Equal(["api: Not read yet"], Rows(list));
        Assert.Equal("The files of 1 repository were not read yet.", list.State.Error);
        var (attention, reads) = (_notice.Attention, _history.TreeReads);
        Assert.True(attention > 0);
        await list.RetryAsync(null);
        Assert.Equal((attention + 1, reads), (_notice.Attention, _history.TreeReads));
    }

    [Fact]
    public async Task What_is_not_known_is_never_said_to_be_unchanged()
    {
        _history.Changed(ApiRange).Changed(WebRange);
        async Task<ChangeListState> StateAsync(HistoricalMoment moment, HistoricalComparison comparison)
        {
            using var list = Open(comparison, moment);
            await UntilAsync(() => list.State.Phase == ChangeListPhase.Ready && list.CountText is null);
            Assert.Empty(list.State.Rows);
            return list.State;
        }

        var commit = Moment();
        Assert.Null((await StateAsync(commit, HistoricalComparison.ThisCommit)).Error);
        Assert.Contains("clone is shallow", (await StateAsync(commit with { Commit = commit.Commit with { ParentSha = null, IsParentMissing = true } }, HistoricalComparison.ThisCommit)).Error);
        Assert.Contains("part of the history that is known", (await StateAsync(Moment(notice: "Not complete."), HistoricalComparison.BranchToHere)).Error);
    }

    [Fact]
    public void The_notes_of_the_branch_name_the_repositories_and_a_commit_has_none()
    {
        var moment = Moment(mergedInWeb: 1, notice: "It was never read.");
        using var commit = Open(moment: moment);
        using var branch = Open(HistoricalComparison.BranchToHere, moment);

        Assert.Empty(commit.Notes);
        Assert.Equal(
            [("The history of 1 repository is not complete.", "web: It was never read."), ("Includes merged changes.", "The parent branch was merged into web, and what it brought is part of the comparison.")],
            branch.Notes);
    }

    [Fact]
    public async Task Closed_folders_stay_closed_at_the_next_commit_and_a_file_in_them_is_found()
    {
        _history.Changed(ApiRange, Change("src/a.cs"), Change("new.cs", GitChangeKind.Renamed, from: "old.cs"));
        IReadOnlyCollection<string>? closed = null;
        using (var first = Open())
        {
            first.ClosedChanged += keys => closed = keys;
            await UntilAsync(() => first.State.Arrivals == 1);
            await first.ToggleAsync(first.State.Rows.Single(r => r.Label == "src"));
        }

        using var list = Open(closed: closed);
        await UntilAsync(() => list.State.Arrivals == 1);
        Assert.Equal(["api 2", " src", " new.cs"], Rows(list));

        // The walk goes through closed folders too.
        Assert.Equal(["src/a.cs", "new.cs"], (await list.FilesInOrderAsync(CancellationToken.None)).Select(r => r.FilePath));
        Assert.Equal("src/a.cs", (await list.FindAsync(ApiId, "src/a.cs", null))?.FilePath);
        Assert.Equal(["api 2", " src", "  a.cs", " new.cs"], Rows(list));
        Assert.Equal("new.cs", (await list.FindAsync(ApiId, "old.cs", null))?.FilePath);
        Assert.Null(await list.FindAsync(ApiId, "nowhere.cs", null));
        Assert.Null(await list.FindAsync(WebId, "src/a.cs", null));
    }

    /// <summary>A comparison can have tens of thousands of files, and each step and each click looks for one.</summary>
    [Fact]
    public async Task The_files_are_gone_through_once_for_all_that_are_looked_for()
    {
        var files = new CountedFiles([.. Enumerable.Range(0, 29).Select(i => Change($"src/{i:00}.cs")), Change("new.cs", GitChangeKind.Renamed, from: "old.cs")]);
        _history.Changes.Add(new(ApiRange, HistoricalOutcome.Ok, files));
        using var list = Open();
        await UntilAsync(() => list.State.Arrivals == 1);
        files.Passes = 0;

        var found = new List<string?>();
        foreach (var path in new[] { "src/05.cs", "new.cs", "old.cs", "nowhere.cs", "src/28.cs" })
            found.Add((await list.FindAsync(ApiId, path, null))?.FilePath);

        Assert.Equal(["src/05.cs", "new.cs", "new.cs", null, "src/28.cs"], found);
        Assert.InRange(files.Passes, 0, 1);
    }

    /// <summary>A path that is there now is that file, also when another one was renamed or copied from it. The first of several copies is the one.</summary>
    [Fact]
    public async Task An_old_path_counts_only_when_no_file_has_it_now()
    {
        _history.Changed(
            ApiRange, Change("z.cs", GitChangeKind.Copied, from: "a.cs"), Change("b.cs", GitChangeKind.Renamed, from: "a.cs"),
            Change("c.cs", GitChangeKind.Renamed, from: "d.cs"), Change("d.cs"));
        using var list = Open();
        await UntilAsync(() => list.State.Arrivals == 1);

        Assert.Equal("d.cs", (await list.FindAsync(ApiId, "d.cs", null))?.FilePath);
        Assert.Equal("z.cs", (await list.FindAsync(ApiId, "a.cs", null))?.FilePath);
    }

    [Fact]
    public async Task A_file_is_found_in_the_answer_that_came_after_a_failure()
    {
        _history.Changes.Add(new(ApiRange, HistoricalOutcome.Failed, [], "no"));
        using var list = Open();
        await UntilAsync(() => list.State.Arrivals == 1);
        Assert.Null(await list.FindAsync(ApiId, "src/a.cs", null));

        _history.Changes.Clear();
        _history.Changed(ApiRange, Change("src/a.cs"));
        await list.RetryAsync(null);

        Assert.Equal("src/a.cs", (await list.FindAsync(ApiId, "src/a.cs", null))?.FilePath);
    }

    /// <summary>Counts each time that somebody begins to go through the files, also when it ends at the first one.</summary>
    private sealed class CountedFiles(List<GitRevisionFileChange> files) : IReadOnlyList<GitRevisionFileChange>
    {
        public int Passes { get; set; }
        public int Count => files.Count;
        public GitRevisionFileChange this[int index] => files[index];

        public IEnumerator<GitRevisionFileChange> GetEnumerator()
        {
            Passes++;
            return files.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The ids are of two kinds: the number of a repository can be that of another one in the Workspace.</summary>
    [Fact]
    public async Task No_row_has_the_key_or_the_number_of_a_repository_of_the_working_changes()
    {
        _history.Changed(ApiRange, Change("src/a.cs"), Change("b.cs")).Changed(WebRange);
        using var list = Open(HistoricalComparison.BranchToHere);
        await UntilAsync(() => list.State.Arrivals == 2);
        var working = GitChangesTreeBuilder.Build(new WorkspaceGitChangesView
        {
            WorkspaceId = 1,
            Repositories =
            [
                new WorkspaceGitChangesRepositoryView { WorkspaceRepositoryId = ApiId, RepositoryId = 1, RepositoryName = "other", Changes = [.. new[] { "src/a.cs", "b.cs" }.Select(p => new WorkspaceGitChangeEntryView { Path = p, WorktreeChange = GitChangeKind.Modified })] },
            ],
        }, filterQuery: null);

        Assert.Equal(5, list.State.Rows.Count);
        Assert.Empty(list.State.Rows.Select(r => r.Key).Intersect(working.Select(r => r.Key)));
        Assert.All([.. list.State.Rows, .. await list.FilesInOrderAsync(CancellationToken.None), (await list.FindAsync(ApiId, "b.cs", null))!], r => Assert.Equal(0, r.WorkspaceRepositoryId));
    }

    [Fact]
    public async Task After_the_stop_was_left_no_file_is_found()
    {
        _history.Changed(ApiRange, Change("src/a.cs"));
        var held = _history.Hold("repo:api");
        var left = new CommitChangesReader(_history, Moment(), HistoricalComparison.ThisCommit, NullLogger.Instance);
        var list = new CommitListSource(left, _notice);
        var waiting = list.FindAsync(ApiId, "src/a.cs", null);
        list.Dispose();
        left.Dispose();
        Assert.Null(await waiting);
        Assert.Null(await list.FindAsync(ApiId, "src/a.cs", null));

        // The list ends before its reader does, and then the answer comes.
        using var goesOn = new CommitChangesReader(_history, Moment(), HistoricalComparison.ThisCommit, NullLogger.Instance);
        var ended = new CommitListSource(goesOn, _notice);
        var late = ended.FindAsync(ApiId, "src/a.cs", null);
        ended.Dispose();
        held.SetResult();
        Assert.Null(await late);

        // Also when the answer was there already: nobody shows its row.
        var read = Open(closed: ["changed/7/src"]);
        await UntilAsync(() => read.State.Arrivals == 1);
        var heard = 0;
        read.Changed += () => heard++;
        read.Dispose();
        Assert.Null(await read.FindAsync(ApiId, "src/a.cs", null));
        Assert.Equal(0, heard);
    }

    [Fact]
    public async Task The_search_keeps_what_it_finds_and_the_count_says_of_how_many()
    {
        _history.Changed(ApiRange, Change("src/a.cs"), Change("src/b.cs"), Change("c.cs"));
        using var list = Open();
        await UntilAsync(() => list.State.Arrivals == 1);

        await list.SearchAsync("src/");
        Assert.Equal(["src/a.cs", "src/b.cs"], list.State.Rows.Where(r => r.Kind == GitChangesTreeRowKind.File).Select(r => r.FilePath));
        Assert.Equal("2 of 3 files", list.CountText);
        Assert.Equal(2, (await list.FilesInOrderAsync(CancellationToken.None)).Count);
        await list.SearchAsync(null);
        Assert.Equal("3 files", list.CountText);
    }

    [Fact]
    public async Task A_repository_with_very_many_files_opens_closed_unless_the_person_chose()
    {
        _history.Changed(ApiRange, [.. Enumerable.Range(0, CommitListSource.CollapsedAbove + 1).Select(i => Change($"f{i}.cs"))]);
        using var list = Open();
        using var chosen = Open(closed: []);
        await UntilAsync(() => list.State.Arrivals == 1 && chosen.State.Arrivals == 1);

        Assert.Equal(["api 2001"], Rows(list));
        Assert.Equal(CommitListSource.CollapsedAbove + 2, chosen.State.Rows.Count);
    }

    [Fact]
    public async Task The_paths_of_a_folder_are_those_in_the_repository()
    {
        _history.Changed(ApiRange, Change("src/a.cs"), Change("src/in/b.cs"), Change("srcs/c.cs"));
        using var list = Open();
        await UntilAsync(() => list.State.Arrivals == 1);

        Assert.Equal(["src/a.cs", "src/in/b.cs"], list.PathsOf(list.State.Rows.Single(r => r.Label == "src")));
        Assert.Equal(3, list.PathsOf(list.State.Rows[0]).Count);
        Assert.Equal(["srcs/c.cs"], list.PathsOf(list.State.Rows.Single(r => r.Label == "c.cs")));
    }
}
