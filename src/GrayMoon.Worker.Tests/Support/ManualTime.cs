namespace GrayMoon.Worker.Tests;

/// <summary>Time that moves only when it is told to; timers that are due run inside <see cref="Advance"/>.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private long _now = 1;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Volatile.Read(ref _now);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_timers)
            _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref _now, by.Ticks);
        List<ManualTimer> timers;
        lock (_timers)
            timers = [.. _timers];
        timers.ForEach(t => t.RunWhenDue());
    }

    /// <summary>How long until the first timer is due; null when none is set.</summary>
    public TimeSpan? NextTimer
    {
        get
        {
            lock (_timers)
                return _timers.Min(t => t.DueAt) is var due && due < long.MaxValue ? TimeSpan.FromTicks(due - GetTimestamp()) : null;
        }
    }

    public void RunTimersNow()
    {
        List<ManualTimer> timers;
        lock (_timers)
            timers = [.. _timers];
        timers.ForEach(t => t.RunNow());
    }

    private sealed class ManualTimer(ManualTime time, TimerCallback callback, object? state) : ITimer
    {
        private long _dueAt = long.MaxValue;

        public long DueAt => Volatile.Read(ref _dueAt);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Volatile.Write(ref _dueAt, dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : time.GetTimestamp() + dueTime.Ticks);
            return true;
        }

        public void RunWhenDue()
        {
            var dueAt = Volatile.Read(ref _dueAt);
            if (dueAt <= time.GetTimestamp() && Interlocked.CompareExchange(ref _dueAt, long.MaxValue, dueAt) == dueAt)
                callback(state);
        }

        public void RunNow() => callback(state);

        public void Dispose() => Volatile.Write(ref _dueAt, long.MaxValue);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
