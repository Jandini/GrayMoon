namespace GrayMoon.App.Components.GitChanges;

/// <summary>A file of the working changes, in whichever section it is.</summary>
public sealed record WorkingChangesFile(int WorkspaceRepositoryId, string Path);
