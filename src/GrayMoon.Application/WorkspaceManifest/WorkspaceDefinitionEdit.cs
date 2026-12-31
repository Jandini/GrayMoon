namespace GrayMoon.Application.WorkspaceManifest;

/// <summary>
/// What a person changed in the repository list of a Workspace, for one write of the Workspace definition. The
/// definition on disk owns the list: without an edit a write adds no repository and removes none.
/// </summary>
public sealed record WorkspaceDefinitionEdit
{
    /// <summary>A write that changes values only, never the repository list.</summary>
    public static WorkspaceDefinitionEdit None { get; } = new();

    /// <summary>
    /// Source repositories the person added. An id that is not a Source repository of the Workspace adds nothing.
    /// </summary>
    public IReadOnlyCollection<int> AddedRepositoryIds { get; init; } = [];

    /// <summary>
    /// URLs of the repositories the person removed, in any form of the URL. A removal wins over an addition.
    /// </summary>
    public IReadOnlyCollection<string> RemovedRepositoryUrls { get; init; } = [];

    /// <summary>Adds every Source repository of the Workspace that the definition does not list.</summary>
    public bool AddAllUnlisted { get; init; }

    /// <summary>
    /// Leaves <c>exclude</c> in <c>codegraph.json</c> as it is, whatever the build output setting says: a save of the
    /// Workspace dialog with Use CodeGraph off, and attaching a Workspace repository.
    /// </summary>
    public bool KeepCodeGraphExclude { get; init; }
}
