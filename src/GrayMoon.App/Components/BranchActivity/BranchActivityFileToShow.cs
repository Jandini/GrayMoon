namespace GrayMoon.App.Components.BranchActivity;

/// <summary>What the map takes over from another view of the page when it is open: the file, and what was open and closed in the tree there.</summary>
/// <param name="Path">The file to select, or null.</param>
/// <param name="IsAsked">The person asked for this file. Else it is only the one that was selected, and a map that has it selected stays where it is.</param>
public sealed record BranchActivityFileToShow(int RepositoryId, string? Path, bool IsUncommitted, bool IsAsked = true, IReadOnlyList<BranchActivityFolder>? Folders = null);

/// <summary>A folder, or a repository with an empty path.</summary>
public sealed record BranchActivityFolder(int RepositoryId, string Path, bool IsClosed = true);
