namespace GrayMoon.Application.Workspaces;

/// <summary>
/// The one place that changes which Source repositories of a Workspace are read-only, and the default for
/// repositories added later. Every change runs under the Workspace's structural lock, so it never overlaps a
/// running operation. The Workspace repository is never read-only and is never part of a change.
/// </summary>
public interface IWorkspaceReferenceOperations
{
    Task<WorkspaceReferenceState> GetStateAsync(int workspaceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes every Source repository read-only or writable for the team (<see cref="WorkspaceReferenceScope.Shared"/>).
    /// </summary>
    Task<WorkspaceReferenceChangeResult> SetAllAsync(
        int workspaceId,
        bool reference,
        bool alsoSetDefault,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        SetAllAsync(workspaceId, reference, alsoSetDefault, WorkspaceReferenceScope.Shared, progress, cancellationToken);

    /// <summary>
    /// Makes every Source repository read-only or writable. <see cref="WorkspaceReferenceScope.Shared"/> is the explicit
    /// team action: it writes <c>reference</c> of every entry of graymoon.json, and an override of this computer still
    /// wins. <see cref="WorkspaceReferenceScope.Local"/> writes graymoon.local.json only. With
    /// <paramref name="alsoSetDefault"/> the default for repositories added later is set to the same value in the same
    /// scope. Any repository that would become read-only here is checked first (every checkout of it); one blocked
    /// repository refuses the whole call and nothing is changed.
    /// </summary>
    Task<WorkspaceReferenceChangeResult> SetAllAsync(
        int workspaceId,
        bool reference,
        bool alsoSetDefault,
        WorkspaceReferenceScope scope,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Sets only the shared default for repositories added later. No repository changes.</summary>
    Task<WorkspaceReferenceChangeResult> SetDefaultAsync(int workspaceId, bool referenceDefault, CancellationToken cancellationToken = default) =>
        SetDefaultAsync(workspaceId, referenceDefault, WorkspaceReferenceScope.Shared, cancellationToken);

    /// <summary>Sets only the default for repositories added later, for the team or on this computer. No repository changes.</summary>
    Task<WorkspaceReferenceChangeResult> SetDefaultAsync(int workspaceId, bool referenceDefault, WorkspaceReferenceScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes one Source repository read-only or writable on this computer (graymoon.local.json); the shared definition does
    /// not change. Choosing the shared value removes the override. A Workspace without a Workspace repository has no
    /// local file and keeps the state in its database as before. The default and the other repositories do not change.
    /// </summary>
    Task<WorkspaceReferenceChangeResult> SetRepositoryAsync(
        int workspaceId,
        int repositoryId,
        bool reference,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes this computer's overrides: of one repository, or with null of every repository and of the default. The
    /// shared state then applies again; a repository that becomes read-only that way is checked first like any other.
    /// </summary>
    Task<WorkspaceReferenceChangeResult> ResetLocalAsync(
        int workspaceId,
        int? repositoryId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Who a read only change is for.</summary>
public enum WorkspaceReferenceScope
{
    /// <summary>This computer only: graymoon.local.json, never committed.</summary>
    Local,

    /// <summary>Everyone who uses the Workspace definition: graymoon.json, committed by the user.</summary>
    Shared,
}

/// <summary>How many Source repositories of a Workspace are read-only.</summary>
public enum WorkspaceReferenceAggregate
{
    /// <summary>The Workspace has no Source repository.</summary>
    NoSources,
    None,
    Mixed,
    All,
}

/// <param name="IsReference">The effective state on this computer.</param>
public sealed record WorkspaceReferenceRepositoryState(int RepositoryId, string RepositoryName, bool IsReference)
{
    /// <summary>The state in the shared Workspace definition.</summary>
    public bool SharedIsReference { get; init; }

    /// <summary>This computer's override, or null when the shared state applies.</summary>
    public bool? LocalIsReference { get; init; }

    /// <summary>This computer overrides the shared state.</summary>
    public bool IsLocal => LocalIsReference is not null;
    /// <summary>
    /// True when the provider reported the repository as archived at the last fetch of repositories. It can be out of
    /// date, so it only drives a suggestion and never a rule.
    /// </summary>
    public bool Archived { get; init; }

    /// <summary>Archived on the provider but still writable here: GrayMoon suggests to make it read-only.</summary>
    public bool SuggestReference => WorkspaceReferenceSuggestions.SuggestForArchived(Archived, IsReference);
}

/// <summary>When GrayMoon suggests read-only. A suggestion is never applied without the user.</summary>
public static class WorkspaceReferenceSuggestions
{
    public const string ArchivedSingle = "This repository is archived on the provider, so pushes are rejected. Make it read only?";

    public const string ArchivedList = "Archived on the provider, so pushes are rejected. Make them read only?";

    public static bool SuggestForArchived(bool archived, bool isReference) => archived && !isReference;
}

/// <param name="ReferenceDefault">Whether a repository added later starts read-only.</param>
/// <param name="HasWorkspaceRepository">False when there is no Workspace definition to record the state in.</param>
public sealed record WorkspaceReferenceState(
    bool ReferenceDefault,
    WorkspaceReferenceAggregate Aggregate,
    IReadOnlyList<WorkspaceReferenceRepositoryState> Repositories,
    bool HasWorkspaceRepository)
{
    /// <summary>The default for repositories added later in the shared Workspace definition.</summary>
    public bool SharedReferenceDefault { get; init; }

    /// <summary>This computer's default, or null when the shared one applies.</summary>
    public bool? LocalReferenceDefault { get; init; }

    /// <summary>Why this computer's settings are not in effect as written (unreadable, tracked, pending), or null.</summary>
    public string? LocalSettingsProblem { get; init; }

    /// <summary>The none / mixed / all summary of the shared state only.</summary>
    public WorkspaceReferenceAggregate SharedAggregate { get; init; }

    /// <summary>This computer overrides at least one repository or the default.</summary>
    public bool HasLocalOverrides => LocalReferenceDefault is not null || Repositories.Any(repository => repository.IsLocal);
}

/// <summary>
/// One checkout that stops a repository from becoming read-only. <paramref name="FeatureName"/> is null for the
/// Workspace checkout. <paramref name="Message"/> names the repository, the checkout and the reason.
/// </summary>
public sealed record WorkspaceReferenceFinding(int RepositoryId, string RepositoryName, string? FeatureName, string Message);

/// <summary>
/// Outcome of a change. Not <see cref="Success"/> means nothing was changed: <see cref="Error"/> says why, and
/// <see cref="Blocks"/> lists every checkout that stopped it. On success <see cref="Warnings"/> holds what the user
/// should know (uncommitted changes that stay, a checkout that was not checked, a file that could not be written)
/// and <see cref="Notice"/> a standing limitation.
/// </summary>
public sealed record WorkspaceReferenceChangeResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<WorkspaceReferenceFinding> Blocks { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? Notice { get; init; }

    /// <summary>Repositories whose shared or local state changed.</summary>
    public int ChangedRepositoryCount { get; init; }

    /// <summary>After a shared change: repositories whose override on this computer still wins over the new shared state.</summary>
    public int OverriddenRepositoryCount { get; init; }

    public static WorkspaceReferenceChangeResult Failed(string error) => new() { Success = false, Error = error };
}

/// <summary>The none / mixed / all summary of the Source repositories of a Workspace, and its short text.</summary>
public static class WorkspaceReferenceAggregates
{
    public static WorkspaceReferenceAggregate Of(int sourceCount, int referenceCount) =>
        sourceCount <= 0 ? WorkspaceReferenceAggregate.NoSources
        : referenceCount <= 0 ? WorkspaceReferenceAggregate.None
        : referenceCount >= sourceCount ? WorkspaceReferenceAggregate.All
        : WorkspaceReferenceAggregate.Mixed;

    /// <summary>One word for a list cell. Never a count.</summary>
    public static string Label(WorkspaceReferenceAggregate aggregate) => aggregate switch
    {
        WorkspaceReferenceAggregate.All => "All",
        WorkspaceReferenceAggregate.Mixed => "Some",
        WorkspaceReferenceAggregate.None => "None",
        _ => "-",
    };
}
