using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// Circuit-scoped memory of the Changes page for each Workspace and Feature: the selected file of the list, the search texts and the open review, so that
/// going to another page or another Feature and back finds them again. It ends with the circuit: after a reload no old search hides files. What outlives a
/// reload is in the browser (<c>activity-state.js</c>, and the folders and the selected file of the list in <c>WorkspaceGitChanges.TreeState.cs</c>).
/// </summary>
public sealed class WorkspaceGitChangesSelectionMemory
{
    /// <summary>The contexts in which something was changed longest ago are forgotten first.</summary>
    internal const int MostContexts = 50;

    private readonly Dictionary<(int WorkspaceId, WorkspaceFeatureContextId ContextId), Visit> _visits = [];
    private readonly List<(int WorkspaceId, WorkspaceFeatureContextId ContextId)> _order = []; // the one changed last at the end
    private readonly Dictionary<int, Selection> _lastOfWorkspace = [];

    public sealed record Selection(int WorkspaceRepositoryId, string FilePath, bool IsStagedSection);

    /// <summary>The review of a commit. The moment holds commit ids only, so it means the same later.</summary>
    /// <param name="FileRepositoryId">With <paramref name="FilePath"/>: the selected file, or null.</param>
    /// <param name="FileSha">The last commit that the text of an uncommitted file was of, so that it can be said later that the file was committed.</param>
    /// <param name="ClosedFolders">The keys of its closed folders; null while the person closed and opened none.</param>
    /// <param name="HasFoldersOfMap">It opened with the folders of the outline of the map, and gives them back. Else that was not on the screen, and the review has its own.</param>
    public sealed record Review(
        HistoricalMoment Moment, HistoricalComparison Comparison, int? FileRepositoryId = null, string? FilePath = null, string? FileSha = null,
        IReadOnlyCollection<string>? ClosedFolders = null, string Search = "", bool HasFoldersOfMap = false);

    /// <param name="ListSearch">Null while the person searched nothing in this context. A text that came along from another one is not its own.</param>
    /// <param name="HasNoFile">The person left the map with no file selected. The list then opens without one, also not with that of another context.</param>
    public sealed record Visit(Selection? File = null, string? ListSearch = null, string MapSearch = "", Review? Review = null, bool HasNoFile = false);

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

    public void Set(int workspaceId, WorkspaceFeatureContextId contextId, Selection selection)
    {
        Change(workspaceId, contextId, v => v with { File = selection, HasNoFile = false });
        _lastOfWorkspace[workspaceId] = selection;
    }

    public bool TryGet(int workspaceId, WorkspaceFeatureContextId contextId, out Selection selection) =>
        (selection = Of(workspaceId, contextId).File!) is not null;

    /// <summary>The file that was selected last in any context of the Workspace: a context without one of its own opens with the same file.</summary>
    public Selection? LastOf(int workspaceId) => _lastOfWorkspace.GetValueOrDefault(workspaceId);

    /// <summary>No file is selected any more.</summary>
    public void Clear(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        if (!TryGet(workspaceId, contextId, out var file))
            return;
        Change(workspaceId, contextId, v => v with { File = null });
        if (LastOf(workspaceId) == file)
            _lastOfWorkspace.Remove(workspaceId);
    }

    /// <summary>Every context that something is remembered of.</summary>
    public IReadOnlyList<(int WorkspaceId, WorkspaceFeatureContextId ContextId)> Contexts => [.. _order];

    /// <summary>The Feature or Workspace is gone.</summary>
    public void Forget(int workspaceId, WorkspaceFeatureContextId contextId)
    {
        _visits.Remove((workspaceId, contextId));
        _order.Remove((workspaceId, contextId));
        if (_order.All(k => k.WorkspaceId != workspaceId))
            _lastOfWorkspace.Remove(workspaceId);
    }
}
