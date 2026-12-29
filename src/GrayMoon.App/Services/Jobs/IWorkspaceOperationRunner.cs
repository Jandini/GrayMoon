namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// Read side of the process-wide Workspace lock. Starting work goes through <see cref="OperationCoordinator"/>
/// (<see cref="GrayMoon.Application.Operations.IOperationCoordinator"/>); this interface only reports what runs.
/// </summary>
public interface IWorkspaceOperationRunner
{
    /// <summary>Fires when any workspace operation starts, progresses, or ends, and when the reservation of a context for a removal ends. The lock or the reservation is free by then. Raised on a background thread.</summary>
    event Action? Changed;

    /// <summary>The structural operation of the Workspace, else the context operation with the lowest context id.</summary>
    WorkspaceOperation? GetRunning(int workspaceId);

    /// <summary>Every unsettled operation of the Workspace: the structural one, or one per busy context.</summary>
    IReadOnlyList<WorkspaceOperation> ListActive(int workspaceId);

    WorkspaceOperation? GetRunningForContext(GrayMoon.Application.Features.WorkspaceFeatureContextId contextId);

    bool IsBusy(int workspaceId);
}
