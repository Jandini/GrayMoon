using GrayMoon.App.Components.Changes;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Circuit-scoped memory of the Changes page for each Workspace and Feature: the search and the closed folders of the last commit, so that going to another
/// page or another Feature and back finds them again. It ends with the circuit: after a reload no old search hides files. What outlives a reload is in the
/// browser: the stop and the map (<c>activity-state.js</c>), the open file (<see cref="ChangesStoredView"/>) and the folders of the working files
/// (<c>WorkspaceGitChanges.TreeState.cs</c>).
/// </summary>
public sealed class WorkspaceGitChangesSelectionMemory
{
    /// <summary>The contexts in which something was changed longest ago are forgotten first.</summary>
    internal const int MostContexts = 50;

    private readonly Dictionary<(int WorkspaceId, WorkspaceFeatureContextId ContextId), Visit> _visits = [];
    private readonly List<(int WorkspaceId, WorkspaceFeatureContextId ContextId)> _order = []; // the one changed last at the end

    /// <param name="Search">Null while the person searched nothing in this context. A text that came along from another one is not its own.</param>
    public sealed record Visit(string? Search = null, ChangesClosedFolders? Closed = null);

    public Visit Of(int workspaceId, WorkspaceFeatureContextId contextId) => _visits.GetValueOrDefault((workspaceId, contextId)) ?? new Visit();

    public void Change(int workspaceId, WorkspaceFeatureContextId contextId, Func<Visit, Visit> change)
    {
        var key = (workspaceId, contextId);
        _visits[key] = change(Of(workspaceId, contextId));
        _order.Remove(key);
        _order.Add(key);
        if (_order.Count > MostContexts)
            Forget(_order[0].WorkspaceId, _order[0].ContextId);
    }

    /// <summary>Every context that something is remembered of.</summary>
    public IReadOnlyList<(int WorkspaceId, WorkspaceFeatureContextId ContextId)> Contexts => [.. _order];

    /// <summary>The Feature or Workspace is gone.</summary>
    public void Forget(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        _visits.Remove((workspaceId, contextId));
        _order.Remove((workspaceId, contextId));
    }
}
