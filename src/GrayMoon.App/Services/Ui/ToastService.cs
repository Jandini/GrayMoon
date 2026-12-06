namespace GrayMoon.App.Services.Ui;

/// <summary>
/// Scoped service for showing toast notifications: one instance per Blazor circuit (browser tab), so a toast
/// shows only in the tab that raised it. Never inject it into a singleton or hosted service; process-wide
/// work raises an event that a per-circuit component turns into a toast (see <c>MessageCorner.razor</c>).
/// Toasts stack in the bottom-right corner instead of replacing each other; each closes after its own time.
/// Show, Dismiss and Hide may be called from any thread (job bodies, timers).
/// </summary>
public sealed class ToastService : IToastService
{
    /// <summary>How long a plain toast shows.</summary>
    public const int PlainDurationMs = 2_500;

    /// <summary>How long an error or warning toast shows: long enough to read a reason.</summary>
    public const int LongDurationMs = 6_000;

    /// <summary>Toasts kept at once; an older one is dropped when a newer one would exceed it.</summary>
    public const int MaxToasts = 5;

    private readonly object _gate = new();
    private readonly List<ToastItem> _toasts = [];
    private readonly WorkerNoticeService? _workerNotice;
    private long _shownId;

    public ToastService()
    {
    }

    /// <summary>A toast that says the Worker is not connected is not shown: the Worker card says it.</summary>
    public ToastService(WorkerNoticeService workerNotice) => _workerNotice = workerNotice;

    public event Action? OnShow;

    public IReadOnlyList<ToastItem> Toasts
    {
        get
        {
            lock (_gate)
                return _toasts.ToArray();
        }
    }

    private ToastItem? Newest
    {
        get
        {
            lock (_gate)
                return _toasts.Count > 0 ? _toasts[^1] : null;
        }
    }

    public string? Message => Newest?.Message;

    public bool IsVisible => Newest is not null;

    public bool IsError => Newest?.Severity == MessageSeverity.Error;

    public bool IsWarning => Newest?.Severity == MessageSeverity.Warning;

    public long ShownId
    {
        get
        {
            lock (_gate)
                return _shownId;
        }
    }

    public static int DurationFor(MessageSeverity severity) =>
        severity is MessageSeverity.Error or MessageSeverity.Warning ? LongDurationMs : PlainDurationMs;

    /// <summary>A plain toast is neutral (the Info look): most say that something was done or copied.</summary>
    public void Show(string message) => Add(message, MessageSeverity.Info);

    public void ShowError(string message) => Add(message, MessageSeverity.Error);

    public void ShowWarning(string message) => Add(message, MessageSeverity.Warning);

    private void Add(string message, MessageSeverity severity)
    {
        if (_workerNotice?.TakeOver(message, severity) == true)
            return;

        lock (_gate)
        {
            _shownId++;
            _toasts.Add(new ToastItem(_shownId, message, severity, DurationFor(severity)));
            if (_toasts.Count > MaxToasts)
                _toasts.RemoveAt(0);
        }

        OnShow?.Invoke();
    }

    public void Dismiss(long id)
    {
        bool removed;
        lock (_gate)
            removed = _toasts.RemoveAll(t => t.Id == id) > 0;

        if (removed)
            OnShow?.Invoke();
    }

    public void Hide()
    {
        lock (_gate)
            _toasts.Clear();

        OnShow?.Invoke();
    }
}
