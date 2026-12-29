namespace GrayMoon.Application.Features;

/// <summary>What one repository of a Workspace is to one context. Decided in one place, <c>FeatureMembership</c> of the App.</summary>
public enum FeatureRepositoryMembership
{
    /// <summary>In the context, with a usable checkout. Every repository of the Workspace is a member of the special Workspace context.</summary>
    Member,

    /// <summary>Being added: it has a destination and no finished checkout yet.</summary>
    Admitting,

    /// <summary>It belongs to the Feature and its worktree is not usable until Repair has run.</summary>
    NeedsRepair,

    /// <summary>A removal of the Feature is taking it out, or took it out.</summary>
    Leaving,

    /// <summary>The Workspace has it and the Feature does not.</summary>
    Absent,
}

/// <summary>
/// An operation named a repository that has no usable checkout in the Feature. It has no path there: neither the main
/// checkout nor a calculated folder stands in for it. <see cref="Code"/> and <see cref="Hint"/> are for a caller that reads
/// data, <see cref="Exception.Message"/> holds both parts for one that shows a text.
/// </summary>
public sealed class RepositoryNotInFeatureException(
    WorkspaceFeatureContextId contextId,
    string featureName,
    string repositoryName,
    FeatureRepositoryMembership membership,
    bool isRemovalIncomplete = false)
    : InvalidOperationException($"{FactOf(featureName, repositoryName, membership)} {HintOf(membership, isRemovalIncomplete)}")
{
    /// <summary>The code of an absent repository.</summary>
    public const string NotInFeatureCode = "RepositoryNotInFeature";

    /// <summary>The code of a repository whose worktree Repair has to restore first.</summary>
    public const string NeedsRepairCode = "FeatureRepositoryNeedsRepair";

    public WorkspaceFeatureContextId ContextId { get; } = contextId;
    public string FeatureName { get; } = featureName;
    public string RepositoryName { get; } = repositoryName;
    public FeatureRepositoryMembership Membership { get; } = membership;

    /// <summary>A removal of the Feature began and did not finish, so Repair is refused.</summary>
    public bool IsRemovalIncomplete { get; } = isRemovalIncomplete;

    public string Code { get; } = membership switch
    {
        FeatureRepositoryMembership.Absent => NotInFeatureCode,
        FeatureRepositoryMembership.Admitting => "FeatureRepositoryAdmitting",
        FeatureRepositoryMembership.NeedsRepair => NeedsRepairCode,
        FeatureRepositoryMembership.Leaving => "FeatureRepositoryLeaving",
        _ => throw new ArgumentOutOfRangeException(nameof(membership), membership, "A member is not refused."),
    };

    /// <summary>What the caller does next.</summary>
    public string Hint { get; } = HintOf(membership, isRemovalIncomplete);

    private static string FactOf(string featureName, string repositoryName, FeatureRepositoryMembership membership) => membership switch
    {
        FeatureRepositoryMembership.Admitting => $"Repository '{repositoryName}' is still being added to Feature '{featureName}'.",
        FeatureRepositoryMembership.NeedsRepair => $"Repository '{repositoryName}' of Feature '{featureName}' needs repair.",
        FeatureRepositoryMembership.Leaving => $"Repository '{repositoryName}' is being removed from Feature '{featureName}'.",
        _ => $"Repository '{repositoryName}' is not in Feature '{featureName}'.",
    };

    /// <summary>
    /// What comes first for a Feature that needs repair. Repair refuses a Feature whose removal is not finished, so it is not
    /// the next step there.
    /// </summary>
    public static string RepairHint(bool isRemovalIncomplete) => isRemovalIncomplete
        ? "The removal of the Feature is not finished: remove the Feature again to finish it."
        : "Run Repair for the Feature first.";

    private static string HintOf(FeatureRepositoryMembership membership, bool isRemovalIncomplete) => membership switch
    {
        FeatureRepositoryMembership.Admitting => "Call gm_feature_add_repositories again to finish the addition.",
        FeatureRepositoryMembership.NeedsRepair => RepairHint(isRemovalIncomplete),
        FeatureRepositoryMembership.Leaving => "If the removal does not run any more, remove the Feature again to finish it.",
        _ => "Call gm_feature_add_repositories to add it.",
    };
}
