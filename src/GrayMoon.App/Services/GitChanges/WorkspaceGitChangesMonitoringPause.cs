using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// The contexts whose Git Changes monitoring stands still while GrayMoon creates or removes their folders: while a
/// Feature is created, repaired, removed or rolled back (its own context), and while repositories are detached from a
/// Workspace (every context of it, the Workspace context included). A paused context gets no status scan, no audit and
/// no watcher renewal, whoever asks: the scanner itself holds the scans back. Reference-counted per context id.
/// <para>
/// When the last pause of a context ends, for any reason, the pause asks for its audit, so what was not read or watched
/// meanwhile is read once.
/// </para>
/// </summary>
public interface IWorkspaceGitChangesMonitoringPause
{
    /// <summary>
    /// A context became paused or is no longer paused (the context id). Raised on the thread that began or ended the
    /// pause; a component must marshal with <c>InvokeAsync</c> and remove its handler when it is disposed.
    /// </summary>
    event Action<int>? Changed;

    /// <summary>Pauses this context of the Workspace until the returned lease is disposed.</summary>
    IDisposable Pause(int workspaceId, int contextId);

    bool IsPaused(int contextId);

    /// <summary>Counts the pauses of this context that ended.</summary>
    long EndedPauses(int contextId);

    /// <summary>For a context that no longer exists. While it is still paused, the end of the pause leaves nothing behind either.</summary>
    void Forget(int contextId);
}

/// <param name="auditScheduler">
/// Resolved when a pause begins, not in the constructor: the scheduler itself needs the pause. Not when it ends either:
/// an operation the App stops can end its pause after the services are disposed.
/// </param>
public sealed class WorkspaceGitChangesMonitoringPause(
    Func<IGitChangesAuditScheduler> auditScheduler,
    ILogger<WorkspaceGitChangesMonitoringPause> logger) : IWorkspaceGitChangesMonitoringPause
{
    private readonly object _gate = new();
    private readonly Dictionary<int, int> _refCounts = [];
    private readonly Dictionary<int, long> _ended = [];
    private readonly HashSet<int> _forgottenWhilePaused = [];

    public event Action<int>? Changed;

    public IDisposable Pause(int workspaceId, int contextId)
    {
        var audits = auditScheduler();
        bool began;
        lock (_gate)
        {
            var count = _refCounts.GetValueOrDefault(contextId);
            began = count == 0;
            _refCounts[contextId] = count + 1;
        }

        if (began)
            RaiseChanged(contextId);

        return new Lease(this, audits, workspaceId, contextId);
    }

    public bool IsPaused(int contextId)
    {
        lock (_gate)
        {
            return _refCounts.ContainsKey(contextId);
        }
    }

    public long EndedPauses(int contextId)
    {
        lock (_gate)
        {
            return _ended.GetValueOrDefault(contextId);
        }
    }

    public void Forget(int contextId)
    {
        lock (_gate)
        {
            _ended.Remove(contextId);
            if (_refCounts.ContainsKey(contextId))
                _forgottenWhilePaused.Add(contextId);
        }
    }

    /// <summary>How many contexts something is kept for.</summary>
    internal int KeptContexts
    {
        get
        {
            lock (_gate)
            {
                return _refCounts.Keys.Concat(_ended.Keys).Concat(_forgottenWhilePaused).Distinct().Count();
            }
        }
    }

    private void Release(IGitChangesAuditScheduler audits, int workspaceId, int contextId)
    {
        lock (_gate)
        {
            var count = _refCounts[contextId] - 1;
            if (count > 0)
            {
                _refCounts[contextId] = count;
                return;
            }

            _refCounts.Remove(contextId);
            if (!_forgottenWhilePaused.Remove(contextId))
                _ended[contextId] = _ended.GetValueOrDefault(contextId) + 1;
        }

        RaiseChanged(contextId);
        audits.Request(workspaceId, new WorkspaceFeatureContextId(contextId), GitChangesAuditReason.PauseEnded);
    }

    private void RaiseChanged(int contextId)
    {
        foreach (var handler in Changed?.GetInvocationList().Cast<Action<int>>() ?? [])
        {
            try
            {
                handler(contextId);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "A subscriber to the Git Changes monitoring pause failed. ContextId={ContextId}", contextId);
            }
        }
    }

    private sealed class Lease(
        WorkspaceGitChangesMonitoringPause owner, IGitChangesAuditScheduler audits, int workspaceId, int contextId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.Release(audits, workspaceId, contextId);
        }
    }
}
