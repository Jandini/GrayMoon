namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>What to do with an OS watcher that reported an error.</summary>
internal enum WatcherErrorAction
{
    Restart,

    /// <summary>It only lost events, was restarted for that a moment ago, and goes on by itself.</summary>
    KeepRunning,

    /// <summary>It stays off until the next renewal.</summary>
    StayOff,
}

/// <summary>
/// How often an OS watcher that reports errors is started again. A failure that comes back within a short time has a cause
/// that a restart does not remove (a limit of the system, a drive that is gone). Lost events are no such failure: a large
/// checkout can cause them many times in a row, and the watcher works on. Not thread safe: each owner asks under its own lock.
/// </summary>
internal sealed class WatcherRestartLimit(TimeProvider time)
{
    private static readonly TimeSpan ShortTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LostEventsDistance = TimeSpan.FromSeconds(1);

    private long? _lastFailureAt;
    private long? _lastLossAt;

    public WatcherErrorAction Decide(Exception error)
    {
        if (error is InternalBufferOverflowException)
        {
            if (IsWithin(LostEventsDistance, _lastLossAt))
            {
                return WatcherErrorAction.KeepRunning;
            }

            _lastLossAt = time.GetTimestamp();
            return WatcherErrorAction.Restart;
        }

        var isRepeated = IsWithin(ShortTime, _lastFailureAt);
        _lastFailureAt = time.GetTimestamp();
        return isRepeated ? WatcherErrorAction.StayOff : WatcherErrorAction.Restart;
    }

    /// <summary>The cause of the failures is gone.</summary>
    public void Reset() => _lastFailureAt = null;

    private bool IsWithin(TimeSpan distance, long? last) => last is { } at && time.GetElapsedTime(at) < distance;
}
