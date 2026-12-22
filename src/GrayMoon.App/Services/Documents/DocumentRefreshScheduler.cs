namespace GrayMoon.App.Services.Documents;

/// <summary>
/// Decides when the Documents page scans its folder again by itself. The list is behind when a repository of the
/// context has a Git status newer than the start of the last document scan; a list that is behind is scanned once,
/// after a fixed delay and not sooner than a gap after the previous scan. Both compared times come from the
/// Worker's clock; the delay and the gap are measured here.
/// </summary>
/// <remarks>
/// Owned by one page and called on its dispatcher only. The one exception is the <c>due</c> callback, which the timer
/// raises on the thread pool: it only says "look again", and the page then asks <see cref="IsScanDue"/> on the
/// dispatcher. A callback that arrives late, after a context switch or a scan, therefore starts nothing.
/// </remarks>
public sealed class DocumentRefreshScheduler : IDisposable
{
    /// <summary>From the moment the list falls behind to its scan. Later changes do not extend it.</summary>
    internal static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);

    /// <summary>The shortest gap between the end of a scan and the next one.</summary>
    internal static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(15);

    /// <summary>A slow scan gets a gap of this many times its duration, so scans use at most about a tenth of the time.</summary>
    internal const int GapPerScanDuration = 10;

    private readonly TimeProvider _clock;
    private readonly ITimer _timer;

    private bool _catalogRead;
    private long _lastScanUtcTicks;
    private long? _newestStatusUtcTicks;

    private long? _behindSince;
    private long? _scanStarted;
    private long? _previousScanEnded;
    private TimeSpan _gap;
    private bool _held;
    private bool _hidden;
    private bool _disposed;

    /// <param name="due">Raised on the thread pool when a planned scan may be due.</param>
    public DocumentRefreshScheduler(TimeProvider clock, Action due)
    {
        _clock = clock;
        _timer = clock.CreateTimer(_ => due(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>A Git status is newer than the start of the last document scan. False until the catalog was read.</summary>
    public bool IsBehind => _catalogRead && _newestStatusUtcTicks > _lastScanUtcTicks;

    /// <summary>Why no scan starts by itself any more; null while automatic scans are on. A successful scan clears it.</summary>
    public string? StoppedReason { get; private set; }

    /// <summary>True when the planned scan may start now. When it is too early the timer is set again.</summary>
    public bool IsScanDue()
    {
        if (!CanScan)
            return false;
        if (Remaining() == TimeSpan.Zero)
            return true;

        Plan();
        return false;
    }

    /// <summary>Another session starts: nothing of the previous one is planned or remembered. The tab stays hidden or shown.</summary>
    public void Reset()
    {
        _catalogRead = false;
        _lastScanUtcTicks = 0;
        _newestStatusUtcTicks = null;
        _behindSince = null;
        _scanStarted = null;
        _previousScanEnded = null;
        _gap = TimeSpan.Zero;
        _held = false;
        StoppedReason = null;
        Plan();
    }

    /// <summary>The catalog on screen comes from a scan that started at this time; null when it was never scanned.</summary>
    public void OnCatalogRead(long? lastScanUtcTicks)
    {
        _catalogRead = true;
        _lastScanUtcTicks = lastScanUtcTicks ?? 0;
        Plan();
    }

    /// <summary>The newest Git status of the context's repositories. An older one than already seen changes nothing.</summary>
    public void OnGitStatus(long? newestStatusUtcTicks)
    {
        if (newestStatusUtcTicks is not { } ticks || ticks <= (_newestStatusUtcTicks ?? 0))
            return;

        _newestStatusUtcTicks = ticks;
        Plan();
    }

    /// <summary>A hidden tab does not scan. It stays behind, and scans when it is shown.</summary>
    public void SetHidden(bool hidden)
    {
        if (_hidden == hidden)
            return;

        _hidden = hidden;
        Plan();
    }

    /// <summary>A Refresh runs and brings its own scan: nothing is started beside it until <see cref="Release"/>.</summary>
    public void Hold()
    {
        _held = true;
        Plan();
    }

    public void Release()
    {
        _held = false;
        Plan();
    }

    /// <summary>A scan starts, whoever asked for it.</summary>
    public void OnScanStarted()
    {
        _scanStarted = _clock.GetTimestamp();
        Plan();
    }

    /// <summary>
    /// The scan ended. A failed one is not repeated by itself: automatic scans stop with its reason until a scan
    /// succeeds. A list that is still behind (a change arrived during the scan) is planned again.
    /// </summary>
    /// <param name="failure">Null when the catalog was written.</param>
    public void OnScanEnded(string? failure)
    {
        if (_scanStarted is not { } started)
            return;

        var scaled = _clock.GetElapsedTime(started) * GapPerScanDuration;
        _gap = scaled > MinimumGap ? scaled : MinimumGap;
        _previousScanEnded = _clock.GetTimestamp();
        _scanStarted = null;
        _behindSince = null;
        StoppedReason = failure;
        Plan();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }

    private bool CanScan => !_disposed && IsBehind && StoppedReason is null && !_held && !_hidden && _scanStarted is null;

    private void Plan()
    {
        if (_disposed)
            return;

        _behindSince = IsBehind ? _behindSince ?? _clock.GetTimestamp() : null;
        _timer.Change(CanScan ? Remaining() : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The time until both the delay and the gap are over; zero when they are.</summary>
    private TimeSpan Remaining()
    {
        var wait = _behindSince is { } behind ? Delay - _clock.GetElapsedTime(behind) : Delay;
        if (_previousScanEnded is { } ended && _gap - _clock.GetElapsedTime(ended) is var gap && gap > wait)
            wait = gap;
        // Whole milliseconds, rounded up: the timer drops the fraction and would fire just before the time.
        return wait <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
    }
}
