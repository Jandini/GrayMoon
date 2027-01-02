namespace GrayMoon.App.Services.Jobs;

public enum BackgroundJobState
{
    Running,
    Completed,
    Faulted,
    Aborted,
}

/// <summary>
/// Represents a single in-progress background job. Owned by BackgroundJobService.
/// Pages capture this to report progress; the layout overlay reads it to display status.
/// When bound to a <see cref="WorkspaceOperation"/>, progress, terminal, and abort
/// are shared process-wide; disposing the handle does not cancel that operation.
/// </summary>
public sealed class BackgroundJobHandle
{
    private readonly BackgroundJobHandle? _view;
    private readonly CancellationTokenSource? _cts;
    private readonly WorkspaceOperation? _operation;
    private readonly JobTerminalBuffer? _ownedTerminal;
    private string _displayMessage;
    private OperationProgress? _progress;
    private BackgroundJobState _state = BackgroundJobState.Running;
    private Exception? _fault;

    public string JobKey { get; }
    public string DisplayMessage => _view?.DisplayMessage ?? _operation?.DisplayMessage ?? _displayMessage;

    /// <summary>The whole latest progress report (stage, wait, repositories); null before the first report or when it was a plain message.</summary>
    public OperationProgress? Progress => _view != null ? _view.Progress : _operation != null ? _operation.Progress : _progress;
    public BackgroundJobState State => _view?.State ?? _operation?.State ?? _state;
    public Exception? Fault => _view != null ? _view.Fault : _operation?.Fault ?? _fault;
    public JobTerminalBuffer Terminal => _view?.Terminal ?? _operation?.Terminal ?? _ownedTerminal!;
    public CancellationToken CancellationToken => _view?.CancellationToken ?? _operation?.CancellationToken ?? _cts!.Token;

    /// <summary>
    /// True when the work passed to the <c>StartJob</c> call that returned this handle was started. False when the
    /// start was refused (a job for the key is already running, or the Workspace or context lock is held by another
    /// operation): the work was dropped, and this handle only shows the job that is running instead. A caller
    /// must not report its own work as running or completed when this is false.
    /// </summary>
    public bool WasStarted => _view == null;

    private Action? _changed;

    public event Action? Changed
    {
        add
        {
            if (_view != null)
                _view.Changed += value;
            else
                _changed += value;
        }
        remove
        {
            if (_view != null)
                _view.Changed -= value;
            else
                _changed -= value;
        }
    }

    internal bool IsBoundTo(WorkspaceOperation operation)
        => _view == null && ReferenceEquals(_operation, operation);

    /// <summary>True when this handle shows an operation that locks the whole Workspace.</summary>
    public bool IsStructural => _view?.IsStructural ?? _operation?.IsStructural == true;

    private readonly bool _isShownInPlace;

    /// <summary>
    /// True when the page of <see cref="JobKey"/> shows this job itself (<c>JobLogStrip</c>), so the page overlay leaves it
    /// out. The one who starts the job says so.
    /// </summary>
    public bool IsShownInPlace => _view?.IsShownInPlace ?? _operation?.IsShownInPlace ?? _isShownInPlace;

    private readonly ReportedFailure _reportedFailure = new();

    /// <summary>
    /// The work goes on or ends normally, but a part of it failed: one repository of several refused the commit. It changes
    /// neither <see cref="State"/> nor the outcome; a page that shows the job in place keeps its lines and
    /// <paramref name="text"/> for the person. Several texts are shown one after the other.
    /// </summary>
    public void ReportFailure(string text)
    {
        if (_view == null)
            (_operation?.ReportedFailure ?? _reportedFailure).Add(text);
    }

    /// <summary>What <see cref="ReportFailure"/> was told; null when nothing.</summary>
    public string? FailureText => _view != null ? _view.FailureText : (_operation?.ReportedFailure ?? _reportedFailure).Text;

    /// <summary>True when the job has ended and the person has a failure to read. An aborted job has none: the person stopped it.</summary>
    public bool HasFailed => State == BackgroundJobState.Faulted
        || (State == BackgroundJobState.Completed && FailureText is not null);

    /// <summary>True when the person has closed the failure of this job in this tab.</summary>
    public bool IsFailureClosed { get; private set; }

    public void CloseFailure() => IsFailureClosed = true;

    internal BackgroundJobHandle(string jobKey, string displayMessage, bool isShownInPlace = false)
    {
        JobKey = jobKey;
        _isShownInPlace = isShownInPlace;
        _displayMessage = displayMessage;
        _cts = new CancellationTokenSource();
        _ownedTerminal = new JobTerminalBuffer();
    }

    internal BackgroundJobHandle(string jobKey, WorkspaceOperation operation)
    {
        JobKey = jobKey;
        _operation = operation;
        _displayMessage = operation.DisplayMessage;
        _operation.Changed += RaiseChanged;
    }

    /// <summary>A view of <paramref name="running"/> for a caller whose own start was refused. Holds no state and no subscription.</summary>
    private BackgroundJobHandle(BackgroundJobHandle running)
    {
        JobKey = running.JobKey;
        _view = running;
        _displayMessage = running.DisplayMessage;
    }

    /// <summary>Returns a handle that shows this running job with <see cref="WasStarted"/> false.</summary>
    internal BackgroundJobHandle AsNotStarted() => new(_view ?? this);

    public void ReportProgress(string message) => ReportProgress(new OperationProgress(message));

    /// <summary>Replaces the progress with the whole record; the message is what <see cref="DisplayMessage"/> shows.</summary>
    public void ReportProgress(OperationProgress progress)
    {
        // A refused start has no work of its own; it must not overwrite the running job's message.
        if (_view != null)
            return;

        if (_operation != null)
        {
            _operation.ReportProgress(progress);
            return;
        }

        _displayMessage = progress.Message;
        _progress = progress;
        _changed?.Invoke();
    }

    public IProgress<OperationProgress> ToOperationProgress()
        => new SynchronousOperationProgress(ReportProgress);

    /// <summary>True while the bound operation has been asked to stop and has not settled yet.</summary>
    public bool IsCancelling => _view is null && _operation?.IsCancelling == true;

    /// <summary>True while the bound operation runs a phase the user may send to the background.</summary>
    public bool CanRunInBackground => _view is null && (_operation?.CanRunInBackground ?? false);

    /// <summary>Stops watching the bound operation's background-able phase; the operation then completes.</summary>
    public void RunInBackground()
    {
        // A refused start controls nothing of the operation it shows.
        if (_view == null)
            _operation?.RunInBackground();
    }

    /// <summary>
    /// Asks the bound operation (or this circuit job) to stop. A handle returned for a refused start only shows the
    /// running operation and cannot cancel it. Any other viewer of a Workspace operation is a human who can see it,
    /// and may cancel it.
    /// </summary>
    public void Abort()
    {
        if (_view != null)
            return;

        if (_operation != null)
        {
            _operation.Abort();
            return;
        }

        _cts!.Cancel();
        _state = BackgroundJobState.Aborted;
        _changed?.Invoke();
    }

    internal void MarkCompleted()
    {
        if (_view != null || _operation != null)
            return;

        _state = BackgroundJobState.Completed;
        _changed?.Invoke();
    }

    internal void MarkFaulted(Exception ex)
    {
        if (_view != null || _operation != null)
            return;

        _fault = ex;
        _state = BackgroundJobState.Faulted;
        _changed?.Invoke();
    }

    internal void MarkAborted()
    {
        if (_view != null || _operation != null)
            return;

        _state = BackgroundJobState.Aborted;
        _changed?.Invoke();
    }

    internal void Dispose()
    {
        if (_view != null)
            return;

        if (_operation != null)
        {
            _operation.Changed -= RaiseChanged;
            return;
        }

        _cts!.Cancel();
        _cts.Dispose();
    }

    private void RaiseChanged() => _changed?.Invoke();
}
