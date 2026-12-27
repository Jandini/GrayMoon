using System.Globalization;
using GrayMoon.App.Services.Worker;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// How often the listening to a context has begun again. A number that is not known is 0: it proves nothing, and takes nothing back.
/// </summary>
/// <param name="Connection"><see cref="WorkerConnectionTracker.ConnectionNumber"/></param>
/// <param name="Pauses"><see cref="IWorkspaceGitChangesMonitoringPause.EndedPauses"/></param>
public readonly record struct ListeningPoint(long Connection, long Pauses)
{
    /// <summary>What two things that were heard about the same checkout, or a newer state of it, prove together.</summary>
    public ListeningPoint And(ListeningPoint other) => new(Math.Max(Connection, other.Connection), Math.Max(Pauses, other.Pauses));
}

/// <summary>
/// Knows whether the stored status of a checkout is from after the last time when nobody listened to it: the Worker was away or replaced, or the
/// monitoring of its context paused. It compares no times. The point is taken when a scan is asked for, or when the Worker sends a status by
/// itself, and noted when that status is stored: a scan that was asked for before such a time and stored after it proves nothing about it.
/// In memory only. After a start of the App nothing is known until the first scan.
/// </summary>
public sealed class WorkspaceGitChangesListening(WorkerConnectionTracker workerConnection, IWorkspaceGitChangesMonitoringPause pause)
{
    private readonly object _gate = new();

    /// <summary>By context, then by repository.</summary>
    private readonly Dictionary<int, Dictionary<int, Heard>> _heard = [];

    /// <summary>For a scan that is asked for after this call.</summary>
    public ListeningPoint Now(int contextId) => new(workerConnection.ConnectionNumber, pause.EndedPauses(contextId));

    /// <summary>
    /// For a status that arrived over this connection without being asked for. It can have been read during a pause, or before it, so it says
    /// nothing about the pauses. The end of a pause always asks for a scan, and that one does.
    /// </summary>
    public ListeningPoint Over(string connectionId) => new(workerConnection.NumberOf(connectionId), 0);

    /// <param name="version">
    /// The version that is stored now. When it is newer than the status that was heard, it proves the same: a newer state of a checkout has
    /// everything of the older one.
    /// </param>
    /// <returns>True when more is known than before.</returns>
    public bool Note(int contextId, int repositoryId, long version, ListeningPoint point)
    {
        lock (_gate)
        {
            if (!_heard.TryGetValue(contextId, out var repositories))
                _heard[contextId] = repositories = [];
            var isKnown = repositories.TryGetValue(repositoryId, out var before);
            var together = before.Point.And(point);
            if (isKnown && together == before.Point)
                return false;

            repositories[repositoryId] = new Heard(together, version);
            return true;
        }
    }

    /// <summary>
    /// The text for the present stretch of listening to this context when the status with this version is from it, else null. Compare it for
    /// equality only. Call it after the status was read: a break in between makes it an old one, and never an old one new.
    /// </summary>
    public string? GapOf(int contextId, int repositoryId, long? version)
    {
        var now = Now(contextId);
        lock (_gate)
        {
            return _heard.TryGetValue(contextId, out var repositories) && repositories.TryGetValue(repositoryId, out var heard)
                && heard.Point == now && version >= heard.Since
                ? string.Create(CultureInfo.InvariantCulture, $"{contextId}:{now.Connection}.{now.Pauses}")
                : null;
        }
    }

    /// <summary>For a context that no longer exists.</summary>
    public void ForgetContext(int contextId)
    {
        pause.Forget(contextId);
        lock (_gate)
            _heard.Remove(contextId);
    }

    /// <param name="Since">The first stored version that this was known of. An older one that a reader still has is not covered.</param>
    private readonly record struct Heard(ListeningPoint Point, long Since);
}
