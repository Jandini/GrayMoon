using GrayMoon.Application.Features;

namespace GrayMoon.Application.Repositories.Policy;

/// <summary>Which row a repository's checkout state is read from.</summary>
public enum RepositorySubjectSource
{
    /// <summary>
    /// The state of the context itself. The Workspace reads the shared link; a Feature reads its own state row, and
    /// a repository it has no state row for is on no branch and no tag (never borrowed from the Workspace).
    /// </summary>
    Context,

    /// <summary>
    /// The context's state row when one exists, in the Workspace too; without one the Workspace falls back to the
    /// shared link and a Feature has no state. Kept because the push plan has always read it this way.
    /// </summary>
    ContextStateFirst,
}

/// <summary>The source each path reads. One place, so a path cannot read two different rows by accident.</summary>
public static class RepositorySubjectSources
{
    /// <summary>The push plan.</summary>
    public const RepositorySubjectSource PushPlan = RepositorySubjectSource.ContextStateFirst;
}

/// <summary>
/// Loads the policy subjects of a Workspace's repositories for one context and applies
/// <see cref="RepositoryOperationPolicy"/> to them.
/// </summary>
public interface IWorkspaceRepositoryOperationPolicy
{
    /// <summary>The subject of every repository of the context, by repository id: every repository of the Workspace, or the members of a Feature.</summary>
    Task<IReadOnlyDictionary<int, RepositoryPolicySubject>> GetSubjectsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        RepositorySubjectSource source = RepositorySubjectSource.Context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Splits the candidates of a bulk operation. <paramref name="repositoryIds"/> null means every repository of
    /// the context. Ids that are not in the Workspace are dropped. A repository that is not a member of the Feature is never
    /// eligible: it is skipped with <see cref="RepositoryOperationReason.NotInFeature"/> when the caller asked for it or when
    /// it has a row there, and not mentioned otherwise.
    /// </summary>
    Task<RepositoryEligibility> PartitionAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        RepositoryOperation operation,
        IReadOnlyCollection<int>? repositoryIds = null,
        RepositorySubjectSource source = RepositorySubjectSource.Context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Decides one operation the user asked for on one repository. A repository that is not in the Workspace has
    /// no state to object with and is allowed; the caller reports the missing repository itself. One that is not a member of
    /// the Feature is refused with <see cref="RepositoryOperationReason.NotInFeature"/>.
    /// </summary>
    Task<RepositoryOperationDecision> EvaluateAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        RepositoryOperation operation,
        int repositoryId,
        RepositorySubjectSource source = RepositorySubjectSource.Context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Why the Feature cannot be merged, published or updated now, or null: a member lost its worktree and can hold work, so
    /// the operation is refused and not narrowed to the others. The text names each such repository and what to do.
    /// </summary>
    Task<string?> GetPublishingRefusalAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default);
}
