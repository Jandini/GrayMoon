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

    /// <summary>Fills +/- for every repository in the workspace. No-op when nobody is subscribed.</summary>
    void RequestWorkspace(int workspaceId);

    /// <summary>
    /// Fills +/- for one repository after a porcelain-only snapshot. Debounced so a burst of
    /// watcher events becomes one numstat. No-op when nobody is subscribed.
    /// </summary>
    void RequestRepository(int workspaceId, int repositoryId, WorkspaceFeatureContextId? contextId = null);

    /// <summary>A count that covers this repository of the context waits or runs: from its request until it has ended, well or not.</summary>
    bool IsCounting(int workspaceId, int repositoryId, WorkspaceFeatureContextId contextId);

    /// <summary>A count began to wait, or it has ended. What it found is stored by then. Raised on any thread.</summary>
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
    /// <summary>
    /// The running Workspace refreshes, with the repository requests that came meanwhile. The refresh covers a request that
    /// it got before it scanned the context. The others are made again when it ends.
    /// </summary>
    private readonly Dictionary<int, HashSet<RepoKey>> _workspaceInFlight = [];
    /// <summary>The repository requests that wait or run. A request is in here until it has ended or is cancelled.</summary>
    private readonly ConcurrentDictionary<RepoKey, CancellationTokenSource> _repoDebounce = new();

    public event Action<GitChangesCountingChange>? CountingChanged;

    public bool IsCounting(int workspaceId, int repositoryId, WorkspaceFeatureContextId contextId)
    {
        lock (_gate)
        {
            if (_workspaceInFlight.ContainsKey(workspaceId))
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

        lock (_gate)
        {
            if (!_workspaceInFlight.TryAdd(workspaceId, []))
            {
                return;
            }
        }

        CancelRepositoryDebounces(workspaceId);
        CountingChanged?.Invoke(new GitChangesCountingChange(workspaceId));
        _ = RunWorkspaceAsync(workspaceId);
    }

    public void RequestRepository(int workspaceId, int repositoryId, WorkspaceFeatureContextId? contextId = null)
    {
        if (!IsInterested(workspaceId))
        {
            return;
        }

        var key = new RepoKey(workspaceId, repositoryId, contextId?.Value);
        lock (_gate)
        {
            if (_workspaceInFlight.TryGetValue(workspaceId, out var requestedMeanwhile))
            {
                requestedMeanwhile.Add(key);
                return;
            }
        }

        StartRepository(key);
    }

    private void StartRepository(RepoKey key)
    {
        var cts = new CancellationTokenSource();
        if (SwapDebounce(key, cts))
        {
            CountingChanged?.Invoke(key.Change);
        }

        _ = RunRepositoryDebouncedAsync(key, cts);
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
        try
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
                    if (!isScanned)
                    {
                        lock (_gate)
                        {
                            _workspaceInFlight[workspaceId].UnionWith(covered);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The lines of workspace {WorkspaceId} could not be counted", workspaceId);
        }
        finally
        {
            EndWorkspace(workspaceId);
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
            var requestedMeanwhile = _workspaceInFlight[workspaceId];
            var taken = requestedMeanwhile.Where(key => key.ContextId == contextId).ToList();
            requestedMeanwhile.ExceptWith(taken);
            return taken;
        }
    }

    /// <summary>Makes the requests that the refresh did not cover again, and only then ends it: their repositories are counting without a break.</summary>
    private void EndWorkspace(int workspaceId)
    {
        while (true)
        {
            List<RepoKey> notCovered;
            lock (_gate)
            {
                var requestedMeanwhile = _workspaceInFlight[workspaceId];
                if (requestedMeanwhile.Count == 0 || _interest.GetValueOrDefault(workspaceId) == 0)
                {
                    _workspaceInFlight.Remove(workspaceId);
                    break;
                }

                notCovered = [.. requestedMeanwhile];
                requestedMeanwhile.Clear();
            }

            notCovered.ForEach(StartRepository);
        }

        CountingChanged?.Invoke(new GitChangesCountingChange(workspaceId));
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
                CountingChanged?.Invoke(key.Change);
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
            CountingChanged?.Invoke(new GitChangesCountingChange(workspaceId));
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
