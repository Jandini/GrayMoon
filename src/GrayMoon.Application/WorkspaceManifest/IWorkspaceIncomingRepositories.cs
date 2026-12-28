namespace GrayMoon.Application.WorkspaceManifest;

/// <summary>
/// Repositories that the Workspace definition (<c>graymoon.json</c> of the special Workspace) lists and the Workspace
/// does not have, for example after a pull of the Workspace repository brought a definition with a new repository.
/// </summary>
public interface IWorkspaceIncomingRepositories
{
    /// <summary>
    /// Links every incoming repository that GrayMoon can reach as a Source repository of the Workspace, with the read
    /// only state the definition gives it. A repository GrayMoon does not know yet is looked for with the repository
    /// fetch of the Repositories page (reported through <paramref name="progress"/>), which runs only when a
    /// connector for the repository's host is configured. Nothing is added while the Workspace has a Feature.
    /// After adding, the definition's version files are merged and the managed <c>.gitignore</c> section is
    /// rewritten; <c>graymoon.json</c> is never written. The caller syncs <see cref="IncomingRepositoriesResult.AddedRepositoryIds"/>.
    /// <paramref name="handledRepositoryIds"/> are the repositories the calling operation worked on: the step runs
    /// only when they include the Workspace repository (null means every repository). Does nothing when the Workspace
    /// has no Workspace repository. Throws only on cancellation; any other failure is returned as a warning.
    /// </summary>
    Task<IncomingRepositoriesResult> AddAsync(
        int workspaceId,
        IReadOnlyCollection<int>? handledRepositoryIds = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Text for the drift banner about the incoming repositories of <paramref name="drift"/>: which ones the next
    /// Sync adds, and which could not be added and why. Computed from what is stored now; nothing is fetched or
    /// changed. Null when there is nothing to say.
    /// </summary>
    Task<string?> DescribeAsync(int workspaceId, WorkspaceManifestDrift drift, CancellationToken cancellationToken = default);

    /// <summary>
    /// For an operation that pulled <paramref name="handledRepositoryIds"/> and adds nothing itself: the sentence that names
    /// the repositories the Workspace definition lists and the Workspace does not have. Null when there are none or the
    /// Workspace repository was not pulled. Throws only on cancellation; any other failure is the sentence.
    /// </summary>
    Task<string?> DescribeMissingAsync(int workspaceId, IReadOnlyCollection<int> handledRepositoryIds, CancellationToken cancellationToken = default);
}

/// <summary>What <see cref="IWorkspaceIncomingRepositories.AddAsync"/> did.</summary>
public sealed record IncomingRepositoriesResult
{
    public static IncomingRepositoriesResult None { get; } = new();

    /// <summary>Repositories now linked to the Workspace and not synced yet.</summary>
    public IReadOnlyList<int> AddedRepositoryIds { get; init; } = [];

    public IReadOnlyList<string> AddedNames { get; init; } = [];

    /// <summary>Incoming repositories that are still not in the Workspace, each with the reason.</summary>
    public IReadOnlyList<IncomingRepositoryNotAdded> NotAdded { get; init; } = [];

    /// <summary>A follow-up step that failed after repositories were added, or the reason the step could not run.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>One incoming repository that was not added. <see cref="Reason"/> completes "... could not be added: ".</summary>
public sealed record IncomingRepositoryNotAdded(string Name, string Reason);
