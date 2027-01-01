using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// One Workspace operation admitted by <see cref="OperationCoordinator"/> and locked by <see cref="WorkspaceOperationRunner"/>.
/// Its state has three independent parts: <see cref="ExecutionState"/> (where the work is), <see cref="Outcome"/> (what
/// it did, once settled) and <see cref="CancelRequest"/> (who asked to stop it). <see cref="State"/> projects them onto
/// the UI's <see cref="BackgroundJobState"/>. Circuit job handles attach to this instance for overlay and progress.
/// </summary>
public sealed class WorkspaceOperation : IWorkspaceLockedOperation, IOperationContext
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly List<OperationTargetResult> _targets = [];
    private string _displayMessage;
    private OperationProgress? _progress;
    private ExecutionState _executionState = ExecutionState.Running;
    private OperationOutcomeStatus? _outcome;
    private string? _outcomeMessage;
    private OperationReportDetail? _outcomeDetail;
    private bool _unclassified;
    private OperationCancelRequest? _cancelRequest;
    private DateTimeOffset? _settledAt;
    private long _sequence;
    private Exception? _fault;
    private CancellationTokenSource? _backgroundCts;

    public OperationId Id { get; } = OperationId.New();
    public int WorkspaceId { get; }
    public WorkspaceFeatureContextId? ContextId { get; }
    public bool IsStructural { get; }
    public string OperationKind { get; }
    public string OverlayKey { get; }
    public OperationDescriptor Descriptor { get; }
    public OperationActor Actor { get; }
    public OperationScope Scope => new(WorkspaceId, ContextId);
    public DateTimeOffset StartedAt { get; }
    public JobTerminalBuffer Terminal { get; } = new();
    public CancellationToken CancellationToken => _cts.Token;
    public Task WhenCompleted => _completed.Task;

    public IProgress<OperationProgress> ToOperationProgress()
        => new SynchronousOperationProgress(ReportProgress);

    public string DisplayMessage => _displayMessage;

    /// <summary>The whole latest progress report, with its stage, wait and repository rows; null before the first report.</summary>
    public OperationProgress? Progress
    {
        get
        {
            lock (_sync)
                return _progress;
        }
    }

    public ExecutionState ExecutionState => _executionState;
    public OperationOutcomeStatus? Outcome => _outcome;
    public OperationCancelRequest? CancelRequest => _cancelRequest;
    public long Sequence => Interlocked.Read(ref _sequence);

    /// <summary>
    /// The UI projection: Running until the operation settled (also while it is Cancelling, so the overlay stays until
    /// the work has really stopped); then Completed for Succeeded, NoOp, Skipped and Partial, Aborted for Cancelled,
    /// Faulted for everything else.
    /// </summary>
    public BackgroundJobState State => !_executionState.IsFinished()
        ? BackgroundJobState.Running
        : _outcome switch
        {
            OperationOutcomeStatus.Succeeded or OperationOutcomeStatus.NoOp or OperationOutcomeStatus.Skipped or OperationOutcomeStatus.Partial => BackgroundJobState.Completed,
            OperationOutcomeStatus.Cancelled => BackgroundJobState.Aborted,
            _ => BackgroundJobState.Faulted,
        };

    /// <summary>True from the first cancel request until the operation settles.</summary>
    public bool IsCancelling => _executionState == ExecutionState.Cancelling;

    public Exception? Fault => _fault;

    public event Action? Changed;

    internal WorkspaceOperation(
        OperationDescriptor descriptor,
        OperationActor actor,
        int workspaceId,
        string overlayKey,
        string displayMessage,
        WorkspaceFeatureContextId? contextId,
        TimeProvider time,
        ILogger logger)
    {
        Descriptor = descriptor;
        Actor = actor;
        WorkspaceId = workspaceId;
        OperationKind = descriptor.Intent;
        OverlayKey = overlayKey;
        _displayMessage = displayMessage;
        ContextId = contextId;
        IsStructural = contextId is null;
        _time = time;
        _logger = logger;
        StartedAt = time.GetUtcNow();
    }

    public void ReportProgress(string message) => ReportProgress(new OperationProgress(message));

    /// <summary>
    /// Replaces the progress with <paramref name="progress"/>, as a whole. A report equal to the current one changes
    /// nothing, so <see cref="Sequence"/> moves only when the state really changed.
    /// </summary>
    public void ReportProgress(OperationProgress progress)
    {
        lock (_sync)
        {
            if (progress.SameAs(_progress))
                return;
            _progress = progress;
            _displayMessage = progress.Message;
        }

        RaiseChanged();
    }

    public void ReportTarget(OperationTargetResult result)
    {
        lock (_sync)
            _targets.Add(result);
        RaiseChanged();
    }

    /// <summary>True while a <see cref="RunBackgroundableAsync"/> phase runs: the overlay shows Background instead of Abort.</summary>
    public bool CanRunInBackground => Volatile.Read(ref _backgroundCts) is not null && _executionState == ExecutionState.Running;

    /// <inheritdoc />
    /// <remarks>
    /// One way only for now: once in the background, the work is out of sight. Background is not cancellation: it
    /// records no cancel request and only stops watching.
    /// </remarks>
    public async Task RunBackgroundableAsync(Func<CancellationToken, Task> work)
    {
        using var background = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        Volatile.Write(ref _backgroundCts, background);
        RaiseChanged();
        try
        {
            await work(background.Token);
        }
        catch (OperationCanceledException) when (background.IsCancellationRequested && !_cts.IsCancellationRequested)
        {
            // Sent to the background: the work goes on without us watching.
        }
        finally
        {
            Volatile.Write(ref _backgroundCts, null);
            RaiseChanged();
        }
    }

    /// <summary>Stops watching the current <see cref="RunBackgroundableAsync"/> phase; no-op outside one.</summary>
    public void RunInBackground()
    {
        try
        {
            Volatile.Read(ref _backgroundCts)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The phase ended meanwhile.
        }
    }

    /// <summary>A human's Abort in this App: a cancel request by <see cref="OperationActor.Human"/>.</summary>
    public void Abort() => RequestCancel(OperationActor.Human, reason: null);

    /// <summary>
    /// Records the first cancel request and cancels the work's token once. The operation stays Cancelling, and keeps
    /// its lock, until the work returns; its outcome then comes from what the work did.
    /// </summary>
    internal CancelResult RequestCancel(OperationActor by, string? reason)
    {
        lock (_sync)
        {
            if (_executionState.IsFinished() || _outcome is not null)
                return CancelResult.AlreadySettled;
            if (_cancelRequest is not null)
                return CancelResult.AlreadyRequested;

            _cancelRequest = new OperationCancelRequest(by, reason, _time.GetUtcNow());
            _executionState = ExecutionState.Cancelling;
        }

        // Before the work hears it and before the caller is answered: a person's cancel of AI work places the AI hold.
        BeforeCancel?.Invoke(this, by);

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Settled meanwhile.
        }

        RaiseChanged();
        return CancelResult.Requested;
    }

    /// <summary>Records the outcome (settle step one). The state stays unsettled until <see cref="PublishSettled"/>.</summary>
    internal void RecordOutcome(OperationOutcomeReport report, Exception? fault)
    {
        lock (_sync)
        {
            _outcome = report.Status;
            _outcomeMessage = report.Message;
            _outcomeDetail = report.Detail;
            _unclassified = report.Unclassified;
            _fault = fault;
            if (report.Targets is { Count: > 0 } targets)
                _targets.AddRange(targets);
        }
    }

    /// <summary>True when a target reported a change, so a cancelled run is Partial rather than Cancelled.</summary>
    internal bool AnyTargetChanged()
    {
        lock (_sync)
            return _targets.Any(t => t.Status is OperationOutcomeStatus.Succeeded or OperationOutcomeStatus.Partial);
    }

    /// <summary>
    /// Set by the coordinator at admission: runs once, on the first cancel request, before the token is cancelled and
    /// before <see cref="RequestCancel"/> returns.
    /// </summary>
    internal Action<WorkspaceOperation, OperationActor>? BeforeCancel { get; set; }

    /// <summary>
    /// Set by the coordinator at admission: runs after the outcome is recorded and before the lock is released
    /// (the journal's settled write). A failure is logged and does not keep the lock.
    /// </summary>
    internal Func<WorkspaceOperation, Task>? BeforeRelease { get; set; }

    /// <summary>See <see cref="BackgroundJobHandle.IsShownInPlace"/>; set at admission, so every tab on the page reads the same.</summary>
    internal bool IsShownInPlace { get; set; }

    /// <summary>See <see cref="BackgroundJobHandle.ReportFailure"/>.</summary>
    internal ReportedFailure ReportedFailure { get; } = new();

    /// <summary>The MCP caller's retry key and argument fingerprint, set at admission; journaled with the operation.</summary>
    internal string? IdempotencyKey { get; set; }

    internal string? ArgumentsFingerprint { get; set; }

    /// <summary>The context an MCP operation works for, set at admission; also known when it locks the whole Workspace.</summary>
    internal int? WorkContextId { get; set; }

    /// <summary>The work authorization an MCP operation was admitted by, set at admission; journaled with the operation.</summary>
    internal string? WorkAuthorizationId { get; set; }

    /// <summary>
    /// True when a Worker command of this operation was sent and its reply never came (connection lost, timeout, or a
    /// cancel after the send). A failure is then Unknown: the command may have run.
    /// </summary>
    public bool ReplyLost => Volatile.Read(ref _replyLost);

    private bool _replyLost;

    /// <summary>Called by the Worker bridge for a command sent on this operation's flow whose reply was lost.</summary>
    internal void MarkReplyLost() => Volatile.Write(ref _replyLost, true);

    /// <summary>The outcome recorded in settle step one; null before.</summary>
    internal OperationOutcomeStatus? RecordedOutcome
    {
        get
        {
            lock (_sync)
                return _outcome;
        }
    }

    internal string? OutcomeMessage
    {
        get
        {
            lock (_sync)
                return _outcomeMessage;
        }
    }

    internal OperationReportDetail? OutcomeDetail
    {
        get
        {
            lock (_sync)
                return _outcomeDetail;
        }
    }

    internal bool Unclassified
    {
        get
        {
            lock (_sync)
                return _unclassified;
        }
    }

    internal DateTimeOffset? SettledAt => _settledAt;

    internal IReadOnlyList<OperationTargetResult> Targets
    {
        get
        {
            lock (_sync)
                return _targets.ToArray();
        }
    }

    /// <summary>
    /// Settle step three, after the lock was released: the operation is Settled (or RecoveryRequired when its outcome
    /// is Unknown) and its waiters wake, whatever the listeners do: a Feature removal waits for this.
    /// </summary>
    internal void PublishSettled()
    {
        lock (_sync)
        {
            _executionState = _outcome == OperationOutcomeStatus.Unknown ? ExecutionState.RecoveryRequired : ExecutionState.Settled;
            _settledAt = _time.GetUtcNow();
        }

        try
        {
            RaiseChanged();
        }
        finally
        {
            _completed.TrySetResult();
        }
    }

    public OperationSnapshot ToSnapshot()
    {
        lock (_sync)
        {
            return new OperationSnapshot(
                Id,
                Descriptor.Intent,
                Scope,
                Actor,
                _executionState,
                _executionState.IsFinished() ? _outcome : null,
                _unclassified,
                _outcomeMessage,
                _cancelRequest,
                _displayMessage,
                Interlocked.Read(ref _sequence),
                StartedAt,
                _settledAt,
                _targets.ToArray(),
                _progress,
                _outcomeDetail);
        }
    }

    private void RaiseChanged()
    {
        Interlocked.Increment(ref _sequence);
        Listeners.Tell(Changed, listener => listener(), _logger);
    }

    internal void Dispose()
    {
        _completed.TrySetResult();
        _cts.Dispose();
    }
}
