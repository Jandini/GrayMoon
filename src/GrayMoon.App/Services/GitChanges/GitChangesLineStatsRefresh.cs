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
}

public sealed class GitChangesLineStatsRefresh(
    IGitChangesWorkspaceScanner scanner,
    IServiceScopeFactory scopeFactory,
    IOptions<GitChangesOptions> options,
    ILogger<GitChangesLineStatsRefresh> logger) : IGitChangesLineStatsRefresh
{
    private readonly object _gate = new();
    private readonly Dictionary<int, int> _interest = [];
    /// <summary>
    /// The running Workspace refreshes, with the repository requests that came meanwhile. When a refresh ends, the
    /// requests of contexts it could not scan are made again; it covered the others.
    /// </summary>
    private readonly Dictionary<int, HashSet<RepoKey>> _workspaceInFlight = [];
    private readonly ConcurrentDictionary<RepoKey, CancellationTokenSource> _repoDebounce = new();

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

        var cts = new CancellationTokenSource();
        SwapDebounce(key, cts);
        _ = RunRepositoryDebouncedAsync(key, cts);
    }

    /// <summary>
    /// Puts <paramref name="cts"/> in the slot and cancels whatever it replaced, as one atomic exchange. A remove
    /// followed by a separate set lets two concurrent requests both believe the slot was empty; the first one's
    /// source is then overwritten without being cancelled and its numstat runs as a duplicate.
    /// </summary>
    private void SwapDebounce(RepoKey key, CancellationTokenSource cts)
    {
        while (true)
        {
            if (_repoDebounce.TryGetValue(key, out var previous))
            {
                if (_repoDebounce.TryUpdate(key, cts, previous))
                {
                    CancelAndDispose(previous);
                    return;
                }
            }
            else if (_repoDebounce.TryAdd(key, cts))
            {
                return;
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
        var scanned = new HashSet<int>();
        var scannedAll = false;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var contextResolver = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>();
            var contexts = await contextResolver.ListForWorkspaceAsync(workspaceId);
            foreach (var ctx in contexts)
            {
                var outcome = await scanner.ScanWorkspaceAsync(workspaceId, ctx.ContextId, CancellationToken.None, includeLineStats: true);
                if (outcome == GitChangesScanOutcome.Scanned)
                    scanned.Add(ctx.ContextId.Value);
            }

            scannedAll = scanned.Count == contexts.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Background +/- fill failed for workspace {WorkspaceId}", workspaceId);
        }
        finally
        {
            HashSet<RepoKey>? requestedMeanwhile;
            lock (_gate)
            {
                _workspaceInFlight.Remove(workspaceId, out requestedMeanwhile);
            }

            foreach (var key in requestedMeanwhile ?? [])
            {
                var covered = key.ContextId is { } contextId ? scanned.Contains(contextId) : scannedAll;
                if (!covered)
                    RequestRepository(key.WorkspaceId, key.RepositoryId, key.ContextId is { } id ? new WorkspaceFeatureContextId(id) : null);
            }
        }
    }

    private async Task RunRepositoryDebouncedAsync(RepoKey key, CancellationTokenSource cts)
    {
        try
        {
            var delay = Math.Max(0, options.Value.WatcherDebounceMilliseconds);
            if (delay > 0)
            {
                await Task.Delay(delay, cts.Token);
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
            logger.LogDebug(
                ex,
                "Background +/- fill failed for workspace {WorkspaceId} repo {RepositoryId}",
                key.WorkspaceId,
                key.RepositoryId);
        }
        finally
        {
            // Only dispose if we still own the slot. Cancel/replace already removed it and
            // owns cancel+dispose — disposing here would race with their Cancel().
            if (_repoDebounce.TryRemove(new KeyValuePair<RepoKey, CancellationTokenSource>(key, cts)))
            {
                cts.Dispose();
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

        CancelRepositoryDebounces(workspaceId);
    }

    private void CancelRepositoryDebounces(int workspaceId)
    {
        foreach (var key in _repoDebounce.Keys)
        {
            if (key.WorkspaceId != workspaceId)
            {
                continue;
            }

            if (_repoDebounce.TryRemove(key, out var cts))
            {
                CancelAndDispose(cts);
            }
        }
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

    private readonly record struct RepoKey(int WorkspaceId, int RepositoryId, int? ContextId);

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
