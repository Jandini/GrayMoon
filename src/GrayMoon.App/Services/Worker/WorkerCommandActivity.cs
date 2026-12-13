namespace GrayMoon.App.Services.Worker;

/// <summary>
/// Tracks whether the App is waiting for any Worker command (<see cref="WorkerBridge.SendCommandAsync"/>), so the
/// Worker badge can show activity for direct commands (status, fetch, commit, push) and not only for queued sync jobs
/// (<see cref="WorkerQueueStateService"/>). <see cref="IsBusy"/> stays true for <see cref="HoldTime"/> after the last
/// command ends, so a run of short commands reads as one burst instead of a flicker. Raises
/// <see cref="OnChanged"/> handlers only when <see cref="IsBusy"/> changes. Singleton: every subscriber removes its
/// handler in Dispose.
/// </summary>
public sealed class WorkerCommandActivity(TimeProvider? timeProvider = null)
{
    internal static readonly TimeSpan HoldTime = TimeSpan.FromMilliseconds(1200);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _lock = new();
    private int _inFlight;
    private bool _busy;
    private int _generation;
    private ITimer? _holdTimer;
    private event EventHandler? _changed;

    public bool IsBusy
    {
        get { lock (_lock) return _busy; }
    }

    internal int InFlightCount
    {
        get { lock (_lock) return _inFlight; }
    }

    /// <summary>Counts one command as in flight until the returned handle is disposed (once).</summary>
    public IDisposable Begin()
    {
        bool raise;
        lock (_lock)
        {
            _inFlight++;
            _generation++;
            _holdTimer?.Dispose();
            _holdTimer = null;
            raise = !_busy;
            _busy = true;
        }

        if (raise)
            RaiseChanged();
        return new Handle(this);
    }

    private void End()
    {
        lock (_lock)
        {
            if (_inFlight == 0)
                return;
            _inFlight--;
            if (_inFlight > 0)
                return;

            var generation = ++_generation;
            _holdTimer?.Dispose();
            _holdTimer = _time.CreateTimer(_ => EndHold(generation), null, HoldTime, Timeout.InfiniteTimeSpan);
        }
    }

    private void EndHold(int generation)
    {
        lock (_lock)
        {
            if (generation != _generation || _inFlight > 0 || !_busy)
                return;
            _busy = false;
            _holdTimer?.Dispose();
            _holdTimer = null;
        }

        RaiseChanged();
    }

    public void OnChanged(EventHandler handler)
    {
        lock (_lock)
            _changed += handler;
    }

    public void RemoveChanged(EventHandler handler)
    {
        lock (_lock)
            _changed -= handler;
    }

    /// <summary>Raised on the reporting thread, outside the lock. Handlers must not touch page state directly.</summary>
    private void RaiseChanged()
    {
        EventHandler? handlers;
        lock (_lock)
            handlers = _changed;

        handlers?.Invoke(this, EventArgs.Empty);
    }

    private sealed class Handle(WorkerCommandActivity owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.End();
        }
    }
}
