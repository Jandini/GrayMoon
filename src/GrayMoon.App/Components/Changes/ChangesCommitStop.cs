using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;

namespace GrayMoon.App.Components.Changes;

/// <param name="Sha">The commit in which they were closed.</param>
/// <param name="Folders">The keys of all closed folders.</param>
public sealed record ChangesClosedFolders(string Sha, IReadOnlyCollection<string> Folders);

/// <summary>
/// The commit at which the timeline rests: its moment, and one read of its changes that the list and the viewer share. The page has one of these and tells
/// it every stop. Another moment or comparison ends the read before. Everything is called on the circuit, and <see cref="Changed"/> is raised there.
/// </summary>
public sealed class ChangesCommitStop(IHistoricalChangesReadService history, HistoricalMarkdownRenderer documents, WorkerNoticeService workerNotice, ILogger logger) : IDisposable
{
    private (int WorkspaceId, WorkspaceFeatureContextId ContextId, BranchActivityReview At)? _asked;
    private object? _opening;
    private CommitListSource? _list;
    private Refused? _refused;
    private NoFiles? _start;
    private string? _search;
    private bool _isDisposed;

    /// <summary>What the commit of this stop was when it was opened, also after it was refused. For the question whether the branch still has it.</summary>
    private HistoricalMoment? _opened;

    /// <summary>Null until it is read, at Now, and while the playback runs.</summary>
    public HistoricalMoment? Moment { get; private set; }

    /// <summary>The choice is that of the map: its button and the one in the head of the panel are one.</summary>
    public HistoricalComparison Comparison { get; private set; }

    public CommitChangesReader? Reader { get; private set; }

    /// <summary>The files of the commit, or why it cannot be opened. None at the start of the branch. Null while that is not known.</summary>
    public IChangeListSource? Files => _list ?? _refused ?? (IChangeListSource?)_start;

    /// <summary>At the start of the branch the files as they were there.</summary>
    public IFileViewerSource? Viewer { get; private set; }

    /// <summary>The repository of the open or selected file at the moment when a commit is opened. It is read first.</summary>
    public Func<int?>? Wanted { get; init; }

    /// <summary>What the person closed last. At that commit it is closed again.</summary>
    public ChangesClosedFolders? Closed { get; set; }

    /// <summary>There are other <see cref="Files"/>, or <see cref="Closed"/> is another one. Who adds a handler removes it in Dispose.</summary>
    public event Action? Changed;

    /// <param name="at">Null at Now and while the playback runs.</param>
    public Task GoToAsync(int workspaceId, WorkspaceFeatureContextId contextId, BranchActivityReview? at)
    {
        if (_isDisposed)
            return Task.CompletedTask;
        if (at is null)
        {
            _asked = null;
            _opening = null;
            End(isTold: true);
            return Task.CompletedTask;
        }

        var before = _asked;
        _asked = (workspaceId, contextId, at);
        var isSameCommit = before is { } last && (last.WorkspaceId, last.ContextId, last.At.RepositoryId, last.At.Sha) == (workspaceId, contextId, at.RepositoryId, at.Sha);
        if (!isSameCommit || (before!.Value.At.Generation, before.Value.At.StepIndex) != (at.Generation, at.StepIndex))
            return OpenAsync(isSameCommit);

        if (Moment is { } moment && ComparisonOf(at) != Comparison)
            Show(moment, ComparisonOf(at));
        return Task.CompletedTask;
    }

    /// <summary>The start of the branch, before its first commit. It has no moment and no files, and a file is shown there as the branch began with it.</summary>
    public void GoToStart(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        if (_isDisposed)
            return;

        _asked = null;
        _opening = null;
        End(isTold: false);
        _start = new NoFiles(new([], ChangeListPhase.Ready, null, 0, new ChangeListIdentity(workspaceId, contextId.Value)));
        Viewer = new StartViewerSource(workspaceId, contextId, history, documents);
        Changed?.Invoke();
    }

    /// <summary>The text of the search box, for this list and for every later one.</summary>
    public Task SearchAsync(string? text)
    {
        _search = text;
        return _list?.SearchAsync(text) ?? Task.CompletedTask;
    }

    private static HistoricalComparison ComparisonOf(BranchActivityReview at) => at.Comparison == "branch" ? HistoricalComparison.BranchToHere : HistoricalComparison.ThisCommit;

    /// <param name="isSameCommit">Only the history around it is newer. What is shown stays until it is known whether the moment is another one.</param>
    private async Task OpenAsync(bool isSameCommit)
    {
        var (workspaceId, contextId, at) = _asked!.Value;
        var opening = _opening = new object();
        if (!isSameCommit)
        {
            _opened = null;
            End(isTold: true);
        }

        HistoricalAnswer<HistoricalMoment> answer;
        try
        {
            answer = at is { Generation: { } generation, StepIndex: { } step }
                ? await history.OpenStepAsync(workspaceId, contextId, generation, step)
                : await history.OpenSideCommitAsync(workspaceId, contextId, at.RepositoryId, at.Sha);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A commit could not be opened. WorkspaceId={WorkspaceId}, ContextId={ContextId}", workspaceId, contextId.Value);
            answer = new(HistoricalOutcome.Failed, Error: "The commit could not be opened. The log has the reason.");
        }

        if (_isDisposed || !ReferenceEquals(_opening, opening))
            return;
        if (answer.Outcome == HistoricalOutcome.GenerationGone && _opened is { } opened)
        {
            // That says nothing about the commit: commits that arrive one after the other do it, and so does a rewrite of the branch.
            if (!await IsOnBranchAsync(opened))
                answer = new(HistoricalOutcome.CommitGone);
            if (_isDisposed || !ReferenceEquals(_opening, opening))
                return;
        }

        _opening = null;
        // The choice can be another one since.
        var comparison = ComparisonOf(_asked!.Value.At);
        // The newer history could not be read, which takes nothing from a commit that is open. The next one is asked again.
        if (_list is not null && Moment is { } open && answer.Outcome is HistoricalOutcome.GenerationGone or HistoricalOutcome.WorkerUnavailable or HistoricalOutcome.Failed)
            answer = new(HistoricalOutcome.Ok, open);
        if (answer.Value is not { } moment)
            Refuse(answer, new ChangeListIdentity(workspaceId, contextId.Value));
        else if (_list is null || !moment.Equals(Moment) || comparison != Comparison)
            Show(moment, comparison);
    }

    /// <summary>True also when that could not be read: that a commit is gone is said only when it is known.</summary>
    private async Task<bool> IsOnBranchAsync(HistoricalMoment moment)
    {
        try
        {
            return await history.IsOnBranchAsync(moment);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "It could not be read whether the branch still has a commit. ContextId={ContextId}", moment.ContextId.Value);
            return true;
        }
    }

    private void Show(HistoricalMoment moment, HistoricalComparison comparison)
    {
        End(isTold: false);
        (Moment, _opened, Comparison) = (moment, moment, comparison);
        Reader = new CommitChangesReader(history, moment, comparison, logger) { Wanted = Wanted?.Invoke() };
        Viewer = new CommitViewerSource(Reader, history, documents);
        _list = new CommitListSource(Reader, workerNotice, Closed is { } closed && closed.Sha == moment.Commit.Sha ? closed.Folders : null);
        _list.ClosedChanged += OnClosedChanged;
        if (!string.IsNullOrWhiteSpace(_search))
            _ = _list.SearchAsync(_search);
        Changed?.Invoke();
    }

    private void Refuse(HistoricalAnswer<HistoricalMoment> answer, ChangeListIdentity identity)
    {
        End(isTold: false);
        // The card of the Worker says why, but only while it is away.
        var wasWorkerAway = answer.Outcome == HistoricalOutcome.WorkerUnavailable || MessageText.IsWorkerUnavailable(answer.Error);
        if (wasWorkerAway)
            workerNotice.RefuseIfUnavailable();
        _refused = new Refused(this, identity, wasWorkerAway ? "The commit was not read yet." : answer.Outcome switch
        {
            HistoricalOutcome.GenerationGone => "The history changed a moment ago. Try again when the map has it.",
            HistoricalOutcome.NotFound or HistoricalOutcome.CommitGone => "This commit is no longer in the history of the branch.",
            _ => answer.Error ?? "The commit could not be opened.",
        });
        Changed?.Invoke();
    }

    private bool IsWorkerAway() => workerNotice.RefuseIfUnavailable();

    private void OnClosedChanged(IReadOnlyCollection<string> folders)
    {
        Closed = new(Moment!.Commit.Sha, [.. folders]);
        Changed?.Invoke();
    }

    private void End(bool isTold)
    {
        var wasThere = Files is not null;
        if (_list is not null)
        {
            _list.ClosedChanged -= OnClosedChanged;
            _list.Dispose();
        }

        Reader?.Dispose();
        (Moment, Reader, Viewer, _list, _refused, _start) = (null, null, null, null, null, null);
        if (isTold && wasThere)
            Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _opening = null;
        End(isTold: false);
    }

    /// <summary>In the place of the files: why there are none, with "Try again".</summary>
    private sealed class Refused(ChangesCommitStop stop, ChangeListIdentity identity, string error) : NoFiles(new([], ChangeListPhase.Failed, error, 0, identity))
    {
        public override Task RetryAsync(GitChangesTreeRow? row) =>
            !ReferenceEquals(stop._refused, this) || stop._opening is not null || stop.IsWorkerAway() ? Task.CompletedTask : stop.OpenAsync(isSameCommit: true);
    }

    private class NoFiles(ChangeListState state) : IChangeListSource
    {
        public ChangeListState State => state;

        /// <summary>Never raised: what comes after it is another source.</summary>
        public event Action? Changed
        {
            add { }
            remove { }
        }

        public virtual Task RetryAsync(GitChangesTreeRow? row) => Task.CompletedTask;
        public Task ToggleAsync(GitChangesTreeRow folder) => Task.CompletedTask;
        public Task LoadMoreAsync(GitChangesTreeRow sentinel) => Task.CompletedTask;
        public Task SearchAsync(string? text) => Task.CompletedTask;
        public Task<GitChangesTreeRow?> FindAsync(int repositoryId, string path, bool? isStaged) => Task.FromResult<GitChangesTreeRow?>(null);
        public Task<IReadOnlyList<GitChangesTreeRow>> FilesInOrderAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<GitChangesTreeRow>>([]);
    }
}
