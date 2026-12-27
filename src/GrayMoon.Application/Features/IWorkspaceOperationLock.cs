using System.Diagnostics.CodeAnalysis;
using GrayMoon.Application.Operations;

namespace GrayMoon.Application.Features;

/// <summary>
/// Hierarchical lock: ordinary mutations lock per <see cref="WorkspaceFeatureContextId"/>;
/// structural Workspace mutations lock the whole Workspace and block all contexts.
/// Beside the lock a context has two marks that block nobody else in the Workspace: shared uses
/// (<see cref="TryEnterContextUse"/>) and, while its Feature is being removed, a reservation
/// (<see cref="TryBeginClosing"/>) that keeps every new start and use out of it.
/// </summary>
public interface IWorkspaceOperationLock
{
    bool IsWorkspaceStructurallyBusy(int workspaceId);

    bool IsContextBusy(WorkspaceFeatureContextId contextId);

    bool TryStartContext(
        WorkspaceFeatureContextId contextId,
        int workspaceId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        out IWorkspaceLockedOperation operation);

    bool TryStartStructural(
        int workspaceId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        out IWorkspaceLockedOperation operation);

    /// <summary>
    /// A structural start whose work changes <paramref name="workingContextId"/> (Repair, Roll back). It is refused as
    /// <see cref="AdmissionRefusal.ContextRemoving"/>, with no operation, while that Feature is being removed.
    /// </summary>
    bool TryStartStructural(
        int workspaceId,
        WorkspaceFeatureContextId workingContextId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        [NotNullWhen(true)] out IWorkspaceLockedOperation? operation,
        [NotNullWhen(false)] out AdmissionRefusal? refusal);

    /// <summary>
    /// Marks a short change of a context's files that takes no lock, until <paramref name="use"/> is disposed. Uses exclude
    /// neither each other nor an operation. False when the Feature is being removed; the caller then changes nothing. The
    /// remaining steps of an operation the removal still waits for are let in, and waited for as well.
    /// </summary>
    /// <param name="what">What a person reads as the reason a removal waits, like an operation's label ("Staging...").</param>
    bool TryEnterContextUse(WorkspaceFeatureContextId contextId, string what, [NotNullWhen(true)] out IDisposable? use);

    /// <summary>
    /// Reserves a context for the removal of its Feature: from now on every new start and use in it is refused, and
    /// <see cref="IContextClosing.WhenQuiet"/> completes when all that ran there has ended. An operation that asks for
    /// this itself, and waits for the removal, is not waited for. Nothing is cancelled, and the rest of the Workspace is not
    /// affected. Disposing <paramref name="closing"/> ends the reservation. False when the context is already reserved.
    /// </summary>
    bool TryBeginClosing(WorkspaceFeatureContextId contextId, int workspaceId, [NotNullWhen(true)] out IContextClosing? closing);

    /// <summary>True from <see cref="TryBeginClosing"/> until its reservation ends: derived work of the context can wait or be left out.</summary>
    bool IsContextClosing(WorkspaceFeatureContextId contextId);
}

/// <summary>The reservation of a context whose Feature is being removed. Dispose ends it; a second time does nothing.</summary>
public interface IContextClosing : IDisposable
{
    /// <summary>The work that still runs in the context, as a person reads it; empty when there is none.</summary>
    IReadOnlyList<string> WaitsFor { get; }

    /// <summary><see cref="WaitsFor"/> may have changed. Raised on any thread.</summary>
    event Action? WaitsForChanged;

    /// <summary>
    /// Completes, never with a failure, when that work has ended. There is no deadline. From then on the context takes no
    /// step of any operation until the reservation ends, also not of the one that asked for the removal.
    /// </summary>
    Task WhenQuiet { get; }
}

public interface IWorkspaceLockedOperation
{
    int WorkspaceId { get; }
    WorkspaceFeatureContextId? ContextId { get; }
    string OperationKind { get; }
    string OverlayKey { get; }
    string DisplayMessage { get; }

    /// <summary>Completes only after the lock has been released, so a caller can hand control back with the lock free.</summary>
    Task WhenCompleted { get; }
    CancellationToken CancellationToken { get; }
    void ReportProgress(string message);

    /// <summary>Reports the whole progress record (stage, wait, repositories). The default keeps only the message.</summary>
    void ReportProgress(OperationProgress progress) => ReportProgress(progress.Message);

    /// <summary>
    /// Runs <paramref name="work"/> as a phase the user may send to the background: while it runs the overlay offers
    /// Background instead of Abort. Background cancels only the token passed to <paramref name="work"/>, and this
    /// returns normally, so the operation completes and its overlay closes. <paramref name="work"/> must therefore
    /// only watch something that keeps going on its own (such as a Worker build).
    /// </summary>
    Task RunBackgroundableAsync(Func<CancellationToken, Task> work);
}
