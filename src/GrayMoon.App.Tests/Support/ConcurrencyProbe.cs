namespace GrayMoon.App.Tests;

/// <summary>
/// Counts the calls of a fan-out and how many of them are inside <see cref="RunAsync"/> at once. Each call stays until
/// <paramref name="expected"/> calls have been there together, so a call that starts late on a busy machine is waited for.
/// </summary>
internal sealed class ConcurrencyProbe(int expected = 1)
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _allThere = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _running;

    public int Calls { get; private set; }
    public int Peak { get; private set; }

    /// <param name="longer">How long the call stays after that, so one call more than the limit would be seen.</param>
    public async Task RunAsync(CancellationToken cancellationToken, TimeSpan? longer = null)
    {
        lock (_gate)
        {
            Calls++;
            Peak = Math.Max(Peak, ++_running);
            if (_running == expected)
                _allThere.TrySetResult();
        }

        try
        {
            // Only a safety limit: when the others never come, no call waits any more and the test fails at its peak.
            var limit = Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            await Task.WhenAny(_allThere.Task, limit);
            if (limit.IsCompletedSuccessfully)
                _allThere.TrySetResult();
            await Task.Delay(longer ?? TimeSpan.FromMilliseconds(75), cancellationToken);
        }
        finally
        {
            lock (_gate)
                _running--;
        }
    }

    /// <summary>The limit is never exceeded, and (when it allows overlap) it is actually reached.</summary>
    public void AssertBoundedBy(int limit)
    {
        Assert.True(Peak <= limit, $"Peak concurrency {Peak} exceeded the limit {limit}.");
        Assert.True(Peak == limit, $"Peak concurrency {Peak} never reached the limit {limit}; the calls are not running in parallel.");
    }
}
