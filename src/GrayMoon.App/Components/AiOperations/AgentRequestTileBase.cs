using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Operations;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.AiOperations;

/// <summary>
/// What the request tiles share: one decision at a time, the two-step approval, and the way back to the component that
/// shows them. The Agents page and the corner cards render the same tiles, so a person reads and confirms the same
/// thing in both places.
/// </summary>
public abstract class AgentRequestTileBase : ComponentBase
{
    [Inject] protected AiOperationsControls Controls { get; set; } = null!;
    [Inject] private IToastService ToastService { get; set; } = null!;
    [Inject] private ILogger<AgentRequestTileBase> Logger { get; set; } = null!;

    /// <summary>The names of the Workspaces, contexts and clients the tile shows.</summary>
    [Parameter, EditorRequired] public AiOperationsView View { get; set; } = null!;

    /// <summary>The Workspace whose page shows the tile, which then leaves its name out; 0 names the Workspace too.</summary>
    [Parameter] public int WorkspaceId { get; set; }

    /// <summary>Raised after a decision was made or refused: what waits may have changed.</summary>
    [Parameter] public EventCallback OnDecided { get; set; }

    /// <summary>
    /// Raised with true when the confirm step starts and with false when it ends, by Cancel or by a decision, also one that
    /// failed. The Agents page keeps the tile in its place in between. A tile that is removed meanwhile raises nothing.
    /// </summary>
    [Parameter] public EventCallback<bool> OnConfirming { get; set; }

    protected bool Busy { get; private set; }

    /// <summary>The person pressed Approve... and has not said yes; nothing is approved before that.</summary>
    protected bool Confirming { get; private set; }

    protected async Task SetConfirmingAsync(bool confirming)
    {
        if (Confirming == confirming)
            return;
        Confirming = confirming;
        await OnConfirming.InvokeAsync(confirming);
    }

    protected string? Place(OperationScope scope) => Place(scope.WorkspaceId, scope.ContextId?.Value);

    protected string? Place(int workspaceId, int? contextId) => View.PlaceSeenFrom(WorkspaceId, workspaceId, contextId);

    protected async Task DecideAsync(Func<Task<bool>> decide)
    {
        Busy = true;
        await AgentRequestDecision.RunAsync(decide, ToastService, Logger);
        Busy = false;
        await SetConfirmingAsync(false);
        await OnDecided.InvokeAsync();
    }
}

/// <summary>Runs a person's decision and says so when it changed nothing or failed.</summary>
internal static class AgentRequestDecision
{
    public static async Task RunAsync(Func<Task<bool>> decide, IToastService toasts, ILogger logger)
    {
        try
        {
            if (!await decide())
                toasts.ShowWarning("Nothing changed: it was already decided, used or expired, or GrayMoon released it.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "An Agents decision failed");
            toasts.ShowError("That did not work: " + ex.Message);
        }
    }
}
