namespace GrayMoon.Application.WorkspaceManifest;

public enum WorkspaceVersionFilesStatus
{
    /// <summary>The Workspace has no Workspace repository: the database is the only copy.</summary>
    NoWorkspaceRepository,

    InSync,

    /// <summary>The file was edited outside GrayMoon, or an earlier write of it failed.</summary>
    Differs,

    /// <summary>The Workspace repository has no <c>graymoon.json</c>.</summary>
    Missing,

    /// <summary>The file could not be read or parsed; <see cref="WorkspaceVersionFilesState.Error"/> says why.</summary>
    Unreadable,
}

/// <summary>
/// How <c>versionFiles</c> of the <c>graymoon.json</c> on disk compares with the version configurations in the
/// database. Entries are <c>repository/path</c>; entries of repositories not linked to the Workspace are not compared.
/// </summary>
public sealed record WorkspaceVersionFilesState(WorkspaceVersionFilesStatus Status)
{
    /// <summary>The hash of the content that was compared: a write is allowed only while the file still has it.</summary>
    public string? Sha256 { get; init; }

    public IReadOnlyList<string> OnlyOnDisk { get; init; } = [];

    public IReadOnlyList<string> Changed { get; init; } = [];

    public IReadOnlyList<string> OnlyInGrayMoon { get; init; } = [];

    public string? Error { get; init; }

    /// <summary>True when the version configurations may be changed: the next write loses nothing that is only on disk.</summary>
    public bool AllowsChanges => Status is WorkspaceVersionFilesStatus.InSync or WorkspaceVersionFilesStatus.NoWorkspaceRepository;

    /// <summary>Most entries one sentence lists; the rest is "and N more".</summary>
    public const int MaxNamedFiles = 3;

    /// <summary>The differences as text for the Files page banner; null when there is none.</summary>
    public string? DescribeDifferences()
    {
        var parts = new List<string>(3);
        Add("Changed", Changed);
        Add("Only on disk", OnlyOnDisk);
        Add("Only in GrayMoon", OnlyInGrayMoon);
        return parts.Count == 0 ? null : string.Join(" ", parts);

        void Add(string label, IReadOnlyList<string> files)
        {
            if (files.Count == 0)
                return;
            var names = string.Join(", ", files.Take(MaxNamedFiles));
            var more = files.Count - MaxNamedFiles;
            parts.Add(more > 0 ? $"{label}: {names} and {more} more." : $"{label}: {names}.");
        }
    }
}
