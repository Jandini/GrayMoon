using GrayMoon.App.Services.Worker;

namespace GrayMoon.App.Services.Ui;

/// <summary>
/// The Worker card in the bottom-right corner of one circuit (browser tab). While the Worker cannot run commands
/// the card shows once; the user can close it. Buttons that need the Worker stay enabled: a click calls
/// <see cref="RefuseIfUnavailable"/>, which refuses the action and brings the card back with a short outline. When
/// the Worker is back the card goes away by itself, and a closed card counts as new for the next time it drops.
/// Scoped: it subscribes to the singleton <see cref="WorkerConnectionTracker"/> and removes that in Dispose.
/// </summary>
public sealed class WorkerNoticeService : IDisposable
{
    private readonly WorkerConnectionTracker _tracker;
    private readonly IWorkerBridge _bridge;
    private readonly Action<WorkerConnectionState> _onStateChanged;
    private readonly object _gate = new();
    private bool _closed;
    private bool _armed;
    private int _attention;

    public WorkerNoticeService(WorkerConnectionTracker tracker, IWorkerBridge bridge)
    {
        _tracker = tracker;
        _bridge = bridge;
        _onStateChanged = OnStateChanged;
        _tracker.OnStateChanged(_onStateChanged);
    }

    public event Action? Changed;

    /// <summary>Why the Worker cannot run commands, or null when it can.</summary>
    public string? UnavailableReason => _bridge.GetUnavailableReason();

    /// <summary>True when the Worker is connected but must be updated first.</summary>
    public bool NeedsUpdate => _tracker.State == WorkerConnectionState.VersionMismatch;

    /// <summary>Counts refused actions; the card replays its outline when it changes.</summary>
    public int Attention
    {
        get
        {
            lock (_gate)
                return _attention;
        }
    }

    /// <summary>
    /// Whether the card shows: the Worker is unavailable, no update of it is running, and the card is neither closed
    /// nor still waiting out the first seconds of the tab (the Worker usually connects right after the App starts).
    /// </summary>
    public bool IsVisible
    {
        get
        {
            if (UnavailableReason is null || _tracker.IsSelfUpdateInProgress)
                return false;
            lock (_gate)
                return _armed && !_closed;
        }
    }

    /// <summary>The tab has been open long enough: an unavailable Worker now shows the card.</summary>
    public void Arm()
    {
        lock (_gate)
        {
            if (_armed)
                return;
            _armed = true;
        }

        Changed?.Invoke();
    }

    /// <summary>The user closed the card.</summary>
    public void Close()
    {
        lock (_gate)
            _closed = true;
        Changed?.Invoke();
    }

    /// <summary>
    /// Call first in an action that needs the Worker. When the Worker cannot run commands the action must not run:
    /// this returns true and brings the card back with its outline. Returns false when the Worker is available.
    /// </summary>
    public bool RefuseIfUnavailable()
    {
        if (UnavailableReason is null)
            return false;

        lock (_gate)
        {
            _closed = false;
            _armed = true;
            _attention++;
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Call before showing a message. A message that says the Worker is not connected is not shown: this returns true
    /// and, while the Worker is still unavailable, brings the card back with its outline (as a refused action does).
    /// Any other message returns false and shows as usual; when it is an error and the Worker is
    /// unavailable, the card comes back beside it too, because the missing Worker is the likely cause
    /// ("Fetch failed. Return to default was aborted.").
    /// </summary>
    public bool TakeOver(string? message, MessageSeverity severity)
    {
        if (MessageText.IsWorkerUnavailable(message))
        {
            RefuseIfUnavailable();
            return true;
        }

        if (severity == MessageSeverity.Error)
            RefuseIfUnavailable();
        return false;
    }

    private void OnStateChanged(WorkerConnectionState state)
    {
        if (state == WorkerConnectionState.Online)
        {
            // Back: the card goes, and the next drop shows it again even if the user had closed it.
            lock (_gate)
                _closed = false;
        }

        Changed?.Invoke();
    }

    public void Dispose() => _tracker.RemoveStateChanged(_onStateChanged);
}
