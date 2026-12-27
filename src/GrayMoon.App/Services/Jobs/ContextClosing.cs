using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// The reservation of a context whose Feature is being removed, held by <see cref="WorkspaceOperationRunner"/>. It keeps
/// what still runs there. While that is anything, the operations that ran when it began, and the <paramref name="owner"/>
/// that asked for the removal, may go on with their own steps, and a file change they begin is waited for as well. Once it
/// is quiet the removal can delete, so nobody is let in any more. Its members say when they need the runner's gate.
/// </summary>
internal sealed class ContextClosing(
    object gate,
    WorkspaceOperation? owner,
    IEnumerable<WorkspaceOperation> operations,
    IEnumerable<ContextUse> uses,
    Action<ContextClosing> end) : IContextClosing
{
    private readonly List<WorkspaceOperation> _operations = [.. operations];
    private readonly List<ContextUse> _uses = [.. uses];
    private readonly TaskCompletionSource _quiet = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _ended;

    public event Action? WaitsForChanged;

    public IReadOnlyList<string> WaitsFor
    {
        get
        {
            // A use inside one of the operations is a step of it, and the operation's own name says that already.
            lock (gate)
                return [.. _operations.Select(o => o.Descriptor.DisplayText)
                    .Concat(_uses.Where(u => u.Operation is null || !_operations.Contains(u.Operation)).Select(u => u.What))
                    .Select(OperationLabel.Plain)
                    .Distinct(StringComparer.Ordinal)];
        }
    }

    public Task WhenQuiet => _quiet.Task;

    /// <summary>Under the gate.</summary>
    public bool Admits(WorkspaceOperation? operation) =>
        operation is not null && !_quiet.Task.IsCompleted && (ReferenceEquals(operation, owner) || _operations.Contains(operation));

    /// <summary>Under the gate: a use that <see cref="Admits"/> let in.</summary>
    public void Add(ContextUse use) => _uses.Add(use);

    /// <summary>Under the gate.</summary>
    public void Remove(WorkspaceOperation operation) => _operations.Remove(operation);

    /// <summary>Under the gate.</summary>
    public void Remove(ContextUse use) => _uses.Remove(use);

    /// <summary>Under the gate, after each removal and once at the start.</summary>
    public void CompleteIfQuiet()
    {
        if (_operations.Count == 0 && _uses.Count == 0)
            _quiet.TrySetResult();
    }

    /// <summary>Outside the gate.</summary>
    public void TellChanged(ILogger logger) => Listeners.Tell(WaitsForChanged, listener => listener(), logger);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            end(this);
    }
}

/// <summary>One shared use of a context: a file change that takes no lock. <paramref name="operation"/> is the operation it is a part of, if any.</summary>
internal sealed class ContextUse(string what, WorkspaceOperation? operation, Action<ContextUse> end) : IDisposable
{
    private int _ended;

    public string What => what;

    public WorkspaceOperation? Operation => operation;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            end(this);
    }
}
