namespace GrayMoon.App.Services.Orchestration;

/// <summary>
/// Merges the progress of the update lane and the push lane into the overlay's single report. The overlay keeps its
/// one-operation layout: whichever lane reported last is what is shown, and the overlay transitions to it. When a lane
/// ends, the other lane's latest report is shown again. Each report is forwarded whole, with its stage, wait and
/// repository rows. Both lanes report from thread-pool threads, so every change is serialized and published in order.
/// </summary>
public sealed class TwoLaneProgress(Action<OperationProgress> report)
{
    private readonly object _gate = new();
    private OperationProgress? _update;
    private OperationProgress? _push;

    /// <summary>The update lane's sink.</summary>
    public IProgress<OperationProgress> UpdateLane => new SynchronousOperationProgress(Update);

    /// <summary>The push lane's sink.</summary>
    public IProgress<OperationProgress> PushLane => new SynchronousOperationProgress(Push);

    public void Update(string message) => Update(new OperationProgress(message));

    public void Update(OperationProgress progress) { lock (_gate) { _update = progress; Show(progress); } }

    public void Push(string message) => Push(new OperationProgress(message));

    public void Push(OperationProgress progress) { lock (_gate) { _push = progress; Show(progress); } }

    /// <summary>Drops the update lane once it has finished and shows the push lane's latest report.</summary>
    public void EndUpdate() { lock (_gate) { _update = null; Show(_push); } }

    /// <summary>Drops the push lane once it has finished and shows the update lane's latest report.</summary>
    public void EndPush() { lock (_gate) { _push = null; Show(_update); } }

    private void Show(OperationProgress? progress)
    {
        if (progress is not null && !string.IsNullOrWhiteSpace(progress.Message))
            report(progress with { Message = progress.Message.Trim() });
    }
}

/// <summary>
/// <see cref="IProgress{T}"/> that runs the callback on the reporting thread with the message only. <see cref="Progress{T}"/>
/// posts to the thread pool when there is no synchronization context, which can reorder messages; the lanes need them
/// in order. A caller that keeps the whole record uses <see cref="SynchronousOperationProgress"/>.
/// </summary>
public sealed class SynchronousProgress(Action<string> report) : IProgress<OperationProgress>
{
    public void Report(OperationProgress value) => report(value.Message);
}
