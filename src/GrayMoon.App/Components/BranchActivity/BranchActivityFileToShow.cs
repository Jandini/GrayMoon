namespace GrayMoon.App.Components.BranchActivity;

/// <summary>The file that the map selects when it is open.</summary>
/// <param name="IsAsked">The person asked for this file. Else it is only the one that was selected, and a map that has it selected stays where it is.</param>
public sealed record BranchActivityFileToShow(int RepositoryId, string Path, bool IsUncommitted, bool IsAsked = true);
