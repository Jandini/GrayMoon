namespace GrayMoon.App.Services.Documents;

/// <summary>
/// Decides when the Documents page reads the open document again after a signal that it may have changed: at once,
/// but at most every <see cref="Interval"/>, never two reads at the same time and never in a hidden tab. A signal
/// that can not be answered now is remembered, so the last change is always read.
/// </summary>
/// <remarks>
/// Owned by one page and called on its dispatcher only, except for the <c>due</c> callback, which the timer raises
/// on the thread pool: it only says "look again", and the page then asks <see cref="IsReloadDue"/> on the dispatcher.
/// </remarks>
public sealed class DocumentReloadPacer : IDisposable
{
    /// <summary>From the start of one read to the start of the next.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _clock;
    private readonly ITimer _timer;

    private long? _lastStarted;
    private bool _signalled;
    private bool _running;
    private bool _hidden;
    private bool _disposed;

    /// <param name="due">Raised on the thread pool when a read may be due.</param>
    public DocumentReloadPacer(TimeProvider clock, Action due)
    {
        _clock = clock;
        _timer = clock.CreateTimer(_ => due(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>True when the document may be read now. When it is too early the timer is set again.</summary>
    public bool IsReloadDue()
    {
        if (!CanReload)
            return false;
        if (Remaining() == TimeSpan.Zero)
            return true;

        Plan();
        return false;
    }

    /// <summary>The open document may have changed.</summary>
    public void Signal()
    {
        _signalled = true;
        Plan();
    }

    /// <summary>A hidden tab reads nothing. It reads once when it is shown, if there was a signal.</summary>
    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        Plan();
    }

    /// <summary>A read starts: it answers every signal so far.</summary>
    public void OnReloadStarted()
    {
        _signalled = false;
        _running = true;
        _lastStarted = _clock.GetTimestamp();
        Plan();
    }

    /// <summary>The read ended and is on screen, or was dropped.</summary>
    public void OnReloadEnded()
    {
        _running = false;
        Plan();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }

    private bool CanReload => !_disposed && _signalled && !_running && !_hidden;

    private void Plan()
    {
        if (!_disposed)
            _timer.Change(CanReload ? Remaining() : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private TimeSpan Remaining()
    {
        var wait = _lastStarted is { } started ? Interval - _clock.GetElapsedTime(started) : TimeSpan.Zero;
        // Whole milliseconds, rounded up: the timer drops the fraction and would fire just before the time.
        return wait <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
    }
}
