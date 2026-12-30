namespace GrayMoon.Application.WorkspaceManifest;

/// <summary>What one write of the shared files did to the Workspace definition.</summary>
public enum WorkspaceDefinitionOutcome
{
    /// <summary>The file has the wanted content: it was written, or it was equal already.</summary>
    WrittenOrEqual,

    /// <summary>The file is as it was before.</summary>
    NotWritten,

    /// <summary>The write was sent and the Worker did not answer, so the file may have the old or the new content.</summary>
    NotKnown,
}

/// <summary>A dependent file (<c>.gitignore</c> or <c>codegraph.json</c>) that could not be written.</summary>
public sealed record WorkspaceSharedFileFailure(string FileName, string Error);

/// <summary>
/// Result of <see cref="IWorkspaceManifestService.WriteSharedFilesAsync"/>. The dependent files are written only after the
/// definition, so <see cref="FailedFiles"/> is empty unless the outcome is <see cref="WorkspaceDefinitionOutcome.WrittenOrEqual"/>.
/// </summary>
public sealed record WorkspaceSharedFilesResult(WorkspaceDefinitionOutcome Definition, string? DefinitionError = null)
{
    /// <summary>The Workspace has no Workspace repository, so there are no shared files and nothing was written.</summary>
    public static WorkspaceSharedFilesResult NoWorkspaceRepository { get; } =
        new(WorkspaceDefinitionOutcome.WrittenOrEqual) { HasWorkspaceRepository = false };

    public bool HasWorkspaceRepository { get; init; } = true;

    public IReadOnlyList<WorkspaceSharedFileFailure> FailedFiles { get; init; } = [];

    /// <summary>One sentence for each dependent file that failed.</summary>
    public IReadOnlyList<string> DescribeFailedFiles() =>
        FailedFiles.Select(f => $"Could not update {f.FileName} in the Workspace repository: {f.Error}").ToList();

    /// <summary>What went wrong, for a person to read, or null when every file has its content.</summary>
    public string? Describe()
    {
        if (Definition != WorkspaceDefinitionOutcome.WrittenOrEqual)
            return $"Could not write the Workspace definition: {DefinitionError}";
        return FailedFiles.Count == 0 ? null : string.Join(" ", DescribeFailedFiles());
    }
}
