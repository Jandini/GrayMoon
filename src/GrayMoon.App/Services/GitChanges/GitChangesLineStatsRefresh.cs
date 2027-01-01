using System.Collections.Concurrent;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Silent +/- fill-in while the Changes page is open. Watcher porcelain scans stay fast; this
/// follows up with numstat in the background and persists when ready so the header can show
/// totals without a manual Refresh. Refresh still runs the same scan with line stats included.
/// </summary>
public interface IGitChangesLineStatsRefresh
{
    /// <summary>Marks this workspace as wanting background +/- while the Changes page is open.</summary>
    IDisposable Subscribe(int workspaceId);

    /// <summary>
    /// Fills +/- for every repository in the workspace. No-op when nobody is subscribed. While such a count runs, all requests together give one more
    /// at its end: a file can have changed in a context that it has passed, while nobody was subscribed.
    /// </summary>
    void RequestWorkspace(int workspaceId);

    /// <summary>
    /// Fills +/- for one repository after a porcelain-only snapshot. Debounced so a burst of
    /// watcher events becomes one numstat. No-op when nobody is subscribed.
    /// </summary>
    void RequestRepository(int workspaceId, int repositoryId, WorkspaceFeatureContextId? contextId = null);

    /// <summary>
    /// A count that covers this repository of the context waits or runs: from its request until it has ended, well or not. The count of a workspace has
    /// ended for a context when it goes on to the next one.
    /// </summary>
    bool IsCounting(int workspaceId, int repositoryId, WorkspaceFeatureContextId contextId);

    /// <summary>A count began to wait, or it has ended. What it found is stored by then. Raised on any thread. A listener that fails is logged and stops nothing.</summary>
    event Action<GitChangesCountingChange>? CountingChanged;
}

/// <summary>For which repositories <see cref="IGitChangesLineStatsRefresh.IsCounting"/> can answer differently now.</summary>
/// <param name="RepositoryId">Null for each repository of the workspace.</param>
/// <param name="ContextId">Null for each context of it.</param>
public readonly record struct GitChangesCountingChange(int WorkspaceId, int? RepositoryId = null, int? ContextId = null)
{
    public bool IsAbout(int repositoryId, WorkspaceFeatureContextId contextId) =>
        (RepositoryId is null || RepositoryId == repositoryId) && (ContextId is null || ContextId == contextId.Value);
}

public sealed class GitChangesLineStatsRefresh(
    IGitChangesWorkspaceScanner scanner,
    IServiceScopeFactory scopeFactory,
    IOptions<GitChangesOptions> options,
    ILogger<GitChangesLineStatsRefresh> logger,
    TimeProvider time) : IGitChangesLineStatsRefresh
{
    private readonly object _gate = new();
    private readonly Dictionary<int, int> _interest = [];
    /// <summary>The running Workspace refreshes. Each access is under <see cref="_gate"/>.</summary>
    private readonly Dictionary<int, WorkspaceRun> _workspaceInFlight = [];
    /// <summary>The repository requests that wait or run. A request is in here until it has ended or is cancelled.</summary>
    private readonly ConcurrentDictionary<RepoKey, CancellationTokenSource> _repoDebounce = new();

    public event Action<GitChangesCountingChange>? CountingChanged;

    public bool IsCounting(int workspaceId, int repositoryId, WorkspaceFeatureContextId contextId)
    {
        lock (_gate)
        {
            if (_workspaceInFlight.TryGetValue(workspaceId, out var run) && run.IsCounting(workspaceId, repositoryId, contextId.Value))
            {
                return true;
            }
        }

        return _repoDebounce.ContainsKey(new RepoKey(workspaceId, repositoryId, contextId.Value))
            || _repoDebounce.ContainsKey(new RepoKey(workspaceId, repositoryId, null));
    }

    public IDisposable Subscribe(int workspaceId)
    {
        lock (_gate)
        {
            _interest[workspaceId] = _interest.GetValueOrDefault(workspaceId) + 1;
        }

        return new Lease(this, workspaceId);
    }

    public void RequestWorkspace(int workspaceId)
    {
        if (!IsInterested(workspaceId))
        {
            return;
        }

        var isNew = false;
        lock (_gate)
        {
            if (_workspaceInFlight.TryGetValue(workspaceId, out var run))
            {
                run.IsRequestedAgain = true;
            }
            else
            {
                _workspaceInFlight[workspaceId] = new WorkspaceRun();
                isNew = true;
            }
        }

        if (isNew)
        {
            CancelRepositoryDebounces(workspaceId);
            _ = RunWorkspaceAsync(workspaceId);
        }

        Raise(new GitChangesCountingChange(workspaceId));
    }

    public void RequestRepository(int workspaceId, int repositoryId, WorkspaceFeatureContextId? contextId = null)
    {
        if (!IsInterested(workspaceId))
        {
            return;
        }

        var key = new RepoKey(workspaceId, repositoryId, contextId?.Value);
        var isKept = false;
        lock (_gate)
        {
            if (_workspaceInFlight.TryGetValue(workspaceId, out var run))
            {
                run.Requested.Add(key);
                isKept = true;
            }
        }

        if (isKept)
        {
            Raise(key.Change);
        }
        else
        {
            StartRepository(key);
        }
    }

    private void Raise(GitChangesCountingChange change)
    {
        foreach (var listener in Delegate.EnumerateInvocationList(CountingChanged))
        {
            try
            {
                listener(change);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A listener failed to follow the count of the lines of workspace {WorkspaceId}", change.WorkspaceId);
            }
        }
    }

    private void StartRepository(RepoKey key)
    {
        var cts = new CancellationTokenSource();
        var isNew = SwapDebounce(key, cts);
        _ = RunRepositoryDebouncedAsync(key, cts);
        if (isNew)
        {
            Raise(key.Change);
        }
    }

    /// <summary>
    /// Puts <paramref name="cts"/> in the slot and cancels whatever it replaced, as one atomic exchange. A remove
    /// followed by a separate set lets two concurrent requests both believe the slot was empty; the first one's
    /// source is then overwritten without being cancelled and its numstat runs as a duplicate.
    /// </summary>
    /// <returns>True when the slot was empty.</returns>
    private bool SwapDebounce(RepoKey key, CancellationTokenSource cts)
    {
        while (true)
        {
            if (_repoDebounce.TryGetValue(key, out var previous))
            {
                if (_repoDebounce.TryUpdate(key, cts, previous))
                {
                    CancelAndDispose(previous);
                    return false;
                }
            }
            else if (_repoDebounce.TryAdd(key, cts))
            {
                return true;
            }
        }
    }

    private bool IsInterested(int workspaceId)
    {
        lock (_gate)
        {
            return _interest.GetValueOrDefault(workspaceId) > 0;
        }
    }

    private async Task RunWorkspaceAsync(int workspaceId)
    {
        do
        {
            try
            {
                await ScanContextsAsync(workspaceId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The lines of workspace {WorkspaceId} could not be counted", workspaceId);
            }
        }
        while (!EndWorkspace(workspaceId));
    }

    private async Task ScanContextsAsync(int workspaceId)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var contextResolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();
        var contexts = await contextResolver.ListForWorkspaceAsync(workspaceId);
        foreach (var ctx in contexts)
        {
            var covered = TakeRequestedMeanwhile(workspaceId, ctx.ContextId.Value);
            var isScanned = false;
            try
            {
                isScanned = await scanner.ScanWorkspaceAsync(workspaceId, ctx.ContextId, CancellationToken.None, includeLineStats: true)
                    == GitChangesScanOutcome.Scanned;
            }
            finally
            {
                lock (_gate)
                {
                    var run = _workspaceInFlight[workspaceId];
                    if (!isScanned)
                    {
                        run.Requested.UnionWith(covered);
                    }

                    run.Passed.Add(ctx.ContextId.Value);
                }
            }

            Raise(new GitChangesCountingChange(workspaceId, ContextId: ctx.ContextId.Value));
        }
    }

    /// <summary>
    /// Takes the requests that came for a context: the scan that begins now sees what they are about. One that comes later can be about a change
    /// that the scan did not see. One without a context is never covered.
    /// </summary>
    private List<RepoKey> TakeRequestedMeanwhile(int workspaceId, int contextId)
    {
        lock (_gate)
        {
            var requestedMeanwhile = _workspaceInFlight[workspaceId].Requested;
            var taken = requestedMeanwhile.Where(key => key.ContextId == contextId).ToList();
            requestedMeanwhile.ExceptWith(taken);
            return taken;
        }
    }

    /// <summary>Makes the requests that the refresh did not cover again, and only then ends it: their repositories are counting without a break.</summary>
    /// <returns>False when the whole workspace was requested meanwhile, and is counted once more.</returns>
    private bool EndWorkspace(int workspaceId)
    {
        while (true)
        {
            List<RepoKey> notCovered;
            lock (_gate)
            {
                var run = _workspaceInFlight[workspaceId];
                run.Starting = [];
                var isWanted = _interest.GetValueOrDefault(workspaceId) > 0;
                if (isWanted && run.IsRequestedAgain)
                {
                    run.IsRequestedAgain = false;
                    run.Passed.Clear();
                    return false;
                }

                if (!isWanted || run.Requested.Count == 0)
                {
                    _workspaceInFlight.Remove(workspaceId);
                    break;
                }

                run.Starting = notCovered = [.. run.Requested];
                run.Requested.Clear();
            }

            notCovered.ForEach(StartRepository);
        }

        Raise(new GitChangesCountingChange(workspaceId));
        return true;
    }

    private async Task RunRepositoryDebouncedAsync(RepoKey key, CancellationTokenSource cts)
    {
        try
        {
            var delay = Math.Max(0, options.Value.WatcherDebounceMilliseconds);
            if (delay > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delay), time, cts.Token);
            }

            if (!IsInterested(key.WorkspaceId))
            {
                return;
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var contextResolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();
            if (key.ContextId is int attributedContextId)
            {
                await scanner.ScanWorkspaceAsync(
                    key.WorkspaceId,
                    new WorkspaceFeatureContextId(attributedContextId),
                    cts.Token,
                    includeLineStats: true,
                    repositoryId: key.RepositoryId);
            }
            else
            {
                var contexts = await contextResolver.ListForWorkspaceAsync(key.WorkspaceId, cts.Token);
                foreach (var ctx in contexts)
                {
                    await scanner.ScanWorkspaceAsync(
                        key.WorkspaceId,
                        ctx.ContextId,
                        cts.Token,
                        includeLineStats: true,
                        repositoryId: key.RepositoryId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a later request or the Changes page closed.
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "The lines of repository {RepositoryId} in workspace {WorkspaceId} could not be counted",
                key.RepositoryId,
                key.WorkspaceId);
        }
        finally
        {
            // Only dispose if we still own the slot. Cancel/replace already removed it and
            // owns cancel+dispose — disposing here would race with their Cancel().
            if (_repoDebounce.TryRemove(new KeyValuePair<RepoKey, CancellationTokenSource>(key, cts)))
            {
                cts.Dispose();
                Raise(key.Change);
            }
        }
    }

    private void Release(int workspaceId)
    {
        lock (_gate)
        {
            if (!_interest.TryGetValue(workspaceId, out var count))
            {
                return;
            }

            if (count <= 1)
            {
                _interest.Remove(workspaceId);
            }
            else
            {
                _interest[workspaceId] = count - 1;
                return;
            }
        }

        if (CancelRepositoryDebounces(workspaceId))
        {
            Raise(new GitChangesCountingChange(workspaceId));
        }
    }

    /// <returns>True when there was one to cancel.</returns>
    private bool CancelRepositoryDebounces(int workspaceId)
    {
        var isCancelled = false;
        foreach (var key in _repoDebounce.Keys)
        {
            if (key.WorkspaceId != workspaceId)
            {
                continue;
            }

            if (_repoDebounce.TryRemove(key, out var cts))
            {
                CancelAndDispose(cts);
                isCancelled = true;
            }
        }

        return isCancelled;
    }

    /// <summary>
    /// Cancels then disposes a CTS after removing it from the debounce map.
    /// Tolerates ObjectDisposedException if another path already disposed it.
    /// </summary>
    private static void CancelAndDispose(CancellationTokenSource cts)
    {
        try
        {
            if (!cts.IsCancellationRequested)
            {
                cts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private readonly record struct RepoKey(int WorkspaceId, int RepositoryId, int? ContextId)
    {
        public GitChangesCountingChange Change => new(WorkspaceId, RepositoryId, ContextId);
    }

    private sealed class WorkspaceRun
    {
        /// <summary>The whole workspace was requested since this count began.</summary>
        public bool IsRequestedAgain { get; set; }

        /// <summary>The repository requests that came meanwhile. The scan of a context covers those it got before it began. The others are made again at the end.</summary>
        public HashSet<RepoKey> Requested { get; } = [];

        /// <summary>Those that are being made again right now.</summary>
        public List<RepoKey> Starting { get; set; } = [];

        /// <summary>The contexts this count has nothing more to do in.</summary>
        public HashSet<int> Passed { get; } = [];

        public bool IsCounting(int workspaceId, int repositoryId, int contextId)
        {
            return IsRequestedAgain || !Passed.Contains(contextId) || Requested.Concat(Starting).Any(key =>
                key.WorkspaceId == workspaceId && key.RepositoryId == repositoryId && (key.ContextId is null || key.ContextId == contextId));
        }
    }

    private sealed class Lease(GitChangesLineStatsRefresh owner, int workspaceId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            owner.Release(workspaceId);
        }
    }
}
