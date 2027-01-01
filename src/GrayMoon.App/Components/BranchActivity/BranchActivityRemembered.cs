namespace GrayMoon.App.Components.BranchActivity;

/// <summary>What the browser remembers of the map of a context and the panel needs before the map is there (<c>remembered</c> in <c>activity-host.js</c>).</summary>
/// <param name="IsNow">The map was left at Now, or on the way there. Also at the first visit.</param>
/// <param name="Selected">The selected file, folder or repository.</param>
public sealed record BranchActivityRemembered(
    bool IsNow = true, BranchActivityPlace? Selected = null, bool IsInspectorOpen = true, bool ShowsOutline = false, bool ListsCommits = false)
{
    public static readonly BranchActivityRemembered Nothing = new();
}

/// <param name="Path">Empty for the repository itself.</param>
public sealed record BranchActivityPlace(int RepositoryId, string Path);

/// <summary>What the page has of the uncommitted files of the context. It has them without the map.</summary>
public enum BranchActivityWorkingFiles
{
    /// <summary>They are not here yet.</summary>
    Reading,

    /// <summary>They could not be loaded.</summary>
    Failed,

    /// <summary>None is known. That alone does not say that there is none.</summary>
    None,
    Some,
}
