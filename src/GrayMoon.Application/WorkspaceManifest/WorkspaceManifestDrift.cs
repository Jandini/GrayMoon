namespace GrayMoon.Application.WorkspaceManifest;

public sealed record WorkspaceManifestDrift(
    bool HasDrift,
    string? ParseError,
    IReadOnlyList<string> AddedRepositories,      // in file, not in database
    IReadOnlyList<string> RemovedRepositories,    // in database, not in file
    IReadOnlyList<string> ChangedProfileFields,
    IReadOnlyList<string> AddedConnectors,
    IReadOnlyList<string> RemovedConnectors)
{
    /// <summary>
    /// Names of repositories that are in the file and in the database with a different read-only state. The recorded
    /// <c>branch</c> and <c>commit</c> are not compared, like tag pins.
    /// </summary>
    public IReadOnlyList<string> ChangedReference { get; init; } = [];

    /// <summary>True when the read-only default for new repositories differs between the file and the database.</summary>
    public bool ReferenceDefaultChanged { get; init; }

    /// <summary>
    /// The entries behind <see cref="AddedRepositories"/>: repositories the file lists and the Workspace does not
    /// have, with what is needed to find and link them.
    /// </summary>
    public IReadOnlyList<WorkspaceManifestIncomingRepository> IncomingRepositories { get; init; } = [];

    /// <summary>The file has an entry for the Workspace repository itself. It is no pending repository: the next write removes it.</summary>
    public bool ListsWorkspaceRepository { get; init; }

    /// <summary>Those of <see cref="AddedConnectors"/> that only pending repositories refer to.</summary>
    public IReadOnlyList<string> PendingConnectors { get; init; } = [];

    /// <summary>What <c>Workspaces.ManifestDriftDetectedAt</c> holds after this comparison; null when nothing differs.</summary>
    public DateTime? DetectedAt { get; init; }

    /// <summary>
    /// Every difference is a repository that only the file lists, or a connector that only such repositories refer to. Writing
    /// the definition keeps both, so it changes nothing about them.
    /// </summary>
    public bool HasOnlyPendingDifferences =>
        HasDrift && ParseError is null && !ListsWorkspaceRepository
        && RemovedRepositories.Count == 0 && ChangedProfileFields.Count == 0
        && AddedConnectors.All(connector => PendingConnectors.Contains(connector, StringComparer.OrdinalIgnoreCase))
        && RemovedConnectors.Count == 0 && ChangedReference.Count == 0 && !ReferenceDefaultChanged;

    /// <summary>The repositories of the Workspace that the definition does not have, as text for the drift banner; null when there are none.</summary>
    public string? DescribeUnlistedRepositories() =>
        RemovedRepositories.Count == 0 ? null : $"The Workspace definition does not have {JoinNames(RemovedRepositories)}.";

    /// <summary>The first <see cref="MaxNamedRepositories"/> names, then "and N more".</summary>
    public static string JoinNames(IReadOnlyList<string> names)
    {
        var listed = string.Join(", ", names.Take(MaxNamedRepositories));
        var more = names.Count - MaxNamedRepositories;
        return more > 0 ? $"{listed} and {more} more" : listed;
    }

    /// <summary>Most repository names one sentence lists; the rest is "and N more".</summary>
    public const int MaxNamedRepositories = 5;

    /// <summary>The read-only differences as text for the drift banner; null when there is none.</summary>
    public string? DescribeReferenceDifferences()
    {
        var parts = new List<string>(2);
        if (ChangedReference.Count > 0)
            parts.Add($"The read only state differs for {JoinNames(ChangedReference)}.");
        if (ReferenceDefaultChanged)
            parts.Add("The read only default for new repositories differs.");

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }
}
/// <summary>
/// A repository that the Workspace definition lists and the Workspace does not have. <see cref="IsReference"/> is
/// the read only state the file gives it (its own <c>reference</c>, else the file's <c>workspace.reference</c>).
/// </summary>
public sealed record WorkspaceManifestIncomingRepository(
    string Name,
    string RepositoryUrl,
    string ConnectorUrl,
    bool IsReference);
