using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Documents;

/// <summary>
/// Circuit-scoped memory of what the Documents page showed last, per Workspace: the search, the status toggles
/// and the document that was open. Leaving the page and coming back in the same tab shows the same thing again.
/// Nothing is stored in the browser or the database; a new tab starts with the list.
/// </summary>
public sealed class WorkspaceDocumentsViewMemory
{
    private readonly Dictionary<int, View> _byWorkspace = new();

    /// <param name="ContextId">The Workspace or Feature the view belongs to. The document is opened again only there.</param>
    /// <param name="DocumentPath">The open document, relative to the context root; null when the list was shown.</param>
    /// <param name="Staged">The staged side of the document was shown.</param>
    public sealed record View(
        WorkspaceFeatureContextId ContextId, string? DocumentPath, bool Staged, string Query, IReadOnlySet<string> StatusLetters);

    public void Set(int workspaceId, View view) => _byWorkspace[workspaceId] = view;

    public View? Get(int workspaceId) => _byWorkspace.GetValueOrDefault(workspaceId);
}
