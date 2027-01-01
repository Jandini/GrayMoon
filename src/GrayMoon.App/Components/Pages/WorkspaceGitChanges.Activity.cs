using GrayMoon.App.Services.GitChanges;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    [Inject] private IGitChangesWorkspaceScanner Scanner { get; set; } = default!;
    [Inject] private IGitChangesLineStatsRefresh LineStatsRefresh { get; set; } = default!;

    private IDisposable? _lineStatsLease;
    private int? _lineStatsLeaseWorkspaceId;

    /// <summary>
    /// Subscribes to silent +/- fill-in while Changes is open. Workspace activity / watcher renewal is
    /// owned by the layout <c>WorkspaceGitChangesActivityBinder</c> for any workspace route.
    /// </summary>
    private void EnsureActivitySubscription()
    {
        if (_lineStatsLeaseWorkspaceId == WorkspaceId)
        {
            return;
        }

        _lineStatsLease?.Dispose();
        _lineStatsLease = null;
        _lineStatsLeaseWorkspaceId = WorkspaceId;
        LineStatsRefresh.CountingChanged -= OnCountingChanged;
        LineStatsRefresh.CountingChanged += OnCountingChanged;
        _lineStatsLease = LineStatsRefresh.Subscribe(WorkspaceId);

        // Cold-start warm-up (layout binder) already includes line stats when the workspace was cold.
        // When already active (no local Changes scan/job), fill +/- in the background and show them
        // when the snapshot lands. Do not gate on workspace-wide IsBusy (Push Updated elsewhere).
        _isCountOwed = true;
        _isScanShown = IsScanRunning;
        RequestOwedCount();
    }

    /// <summary>This visit has not asked for the count yet, because local work ran. Only used on the dispatcher.</summary>
    private bool _isCountOwed;

    /// <summary>Called at each visit and whenever a job changes, also after its end.</summary>
    private void RequestOwedCount()
    {
        if (!_isCountOwed || _disposed || IsLocalGitChangesWorkRunning)
            return;

        _isCountOwed = false;
        LineStatsRefresh.RequestWorkspace(WorkspaceId);
    }

    /// <summary>The repositories whose count runs, as far as their shown rows are from before its end. So "not counted" never shows between the end and the numbers.</summary>
    private readonly HashSet<int> _countingRepositoryIds = [];

    /// <summary>Grows with each news of a count. Written on any thread.</summary>
    private int _countNews;

    private int _countNewsBeforeLoad;

    /// <summary>A scan is shown as a count until its end was heard.</summary>
    private bool _isScanShown;

    /// <summary>Called whenever a job changes. A scan stores its rows before it ends, and the page can still have those of before: they are counting until they were read again.</summary>
    private void FollowScan()
    {
        var hasEnded = _isScanShown && !IsScanRunning;
        _isScanShown = IsScanRunning;
        if (!hasEnded || _disposed || _view is not { } view)
            return;

        Interlocked.Increment(ref _countNews);
        _countingRepositoryIds.UnionWith(view.Repositories.Where(GitChangesSummaryStats.IsWithoutLines).Select(r => r.RepositoryId));
        _ = FollowCountingAsync(new GitChangesCountingChange(WorkspaceId));
    }

    /// <summary>For the header. A scan of this page counts the lines too.</summary>
    private GitChangesLineCountStatus LineCount => new(
        (_isScanShown || IsScanRunning) && _view is { } view ? view.Repositories.Select(r => r.RepositoryId).ToHashSet() : _countingRepositoryIds,
        IsPaused: IsShownContextPaused,
        IsWorkerAway: !WorkerBridge.IsWorkerConnected);

    /// <summary>On the thread of the count.</summary>
    private void OnCountingChanged(GitChangesCountingChange change)
    {
        if (_disposed || change.WorkspaceId != WorkspaceId)
            return;

        Interlocked.Increment(ref _countNews);
        _ = InvokeAsync(() => FollowCountingAsync(change));
    }

    /// <summary>A count that began is shown at once. One that ended is shown with what it stored, also when it stored nothing.</summary>
    private async Task FollowCountingAsync(GitChangesCountingChange change)
    {
        if (_disposed || change.WorkspaceId != WorkspaceId || _view is not { } view || !IsTreeOfShownContext || _treeContextId is not { } contextId)
            return;

        var ended = new List<int>();
        foreach (var repository in view.Repositories.Where(r => GitChangesSummaryStats.IsWithoutLines(r) && change.IsAbout(r.RepositoryId, contextId)))
        {
            if (LineStatsRefresh.IsCounting(WorkspaceId, repository.RepositoryId, contextId))
                _countingRepositoryIds.Add(repository.RepositoryId);
            else
                ended.Add(repository.RepositoryId);
        }

        StateHasChanged();
        foreach (var repositoryId in ended)
        {
            if (_disposed || change.WorkspaceId != WorkspaceId || _treeContextId != contextId)
                return;

            await PatchRepositoryLiveAsync(change.WorkspaceId, contextId.Value, repositoryId);
        }
    }

    /// <summary>The files of a load are shown. A count that ended while it read can have stored its numbers after that: such a repository is read again at the end of the load.</summary>
    private void ShowCountsOfLoad()
    {
        _countingRepositoryIds.Clear();
        if (_view is not { } view || _treeContextId is not { } contextId)
            return;

        var isNewsOfLoad = Volatile.Read(ref _countNews) != _countNewsBeforeLoad;
        foreach (var repository in view.Repositories.Where(GitChangesSummaryStats.IsWithoutLines))
        {
            var isCounting = LineStatsRefresh.IsCounting(view.WorkspaceId, repository.RepositoryId, contextId);
            if (!isCounting && !isNewsOfLoad)
                continue;

            _countingRepositoryIds.Add(repository.RepositoryId);
            if (!isCounting)
                _reportedWhileLoading.Add(repository.RepositoryId);
        }
    }

    private void ReleaseActivitySubscription()
    {
        LineStatsRefresh.CountingChanged -= OnCountingChanged;
        _lineStatsLease?.Dispose();
        _lineStatsLease = null;
        _lineStatsLeaseWorkspaceId = null;
    }
}
