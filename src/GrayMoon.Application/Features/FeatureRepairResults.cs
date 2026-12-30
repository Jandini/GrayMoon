namespace GrayMoon.Application.Features;

public enum FeatureRepositoryOperationOutcome
{
    Succeeded = 0,
    Failed = 1,
    Skipped = 2
}

public sealed record FeatureRepairRepositoryResult(
    string RepositoryName,
    FeatureRepositoryOperationOutcome Outcome,
    string? Message)
{
    /// <summary>
    /// The local Feature branch a roll back did not delete, or may not have deleted; <see cref="Message"/> says why. Null when
    /// there is none to look at.
    /// </summary>
    public string? KeptBranch { get; init; }

    // The values below are for a caller of Repair that reads data; a roll back does not set them.

    public int RepositoryId { get; init; }

    /// <summary>The worktree folder. Null when there is no worktree.</summary>
    public string? Folder { get; init; }

    /// <summary>The Feature branch, or the tag of a repository on a tag. Null for a read only snapshot.</summary>
    public string? Branch { get; init; }

    /// <summary>One of <see cref="FeatureAdditionReasons"/> for a repository that failed, or null.</summary>
    public string? Reason { get; init; }

    /// <summary>One of <see cref="FeatureAdditionNextActions"/> for a repository that failed, or null.</summary>
    public string? NextAction { get; init; }
}

public sealed record RepairFeatureResult(
    bool Success,
    string? Error,
    IReadOnlyList<FeatureRepairRepositoryResult> Repositories)
{
    /// <summary>
    /// The repositories that were being added and could not be. They are not part of the Feature, so it can be repaired without
    /// them; the reason is in <see cref="Repositories"/>.
    /// </summary>
    public IReadOnlyList<string> StillAdmitting { get; init; } = [];

    /// <summary>One of <see cref="FeatureAdditionRefusals"/> when Repair was refused before any change, or null.</summary>
    public string? Refusal { get; init; }

    /// <summary>The Feature itself needed repair, or something that is stored for a member, and that is done.</summary>
    public bool IsFeatureRepaired { get; init; }

    /// <summary>The dependency levels and counts of the Feature are behind. The next sync of the Feature writes them.</summary>
    public bool IsRecomputeOwed { get; init; }

    /// <summary>With <see cref="Success"/>: the Feature is ready, and a step that follows its repair failed. For the person to read.</summary>
    public string? Warning { get; init; }

    /// <param name="refusal">One of <see cref="FeatureAdditionRefusals"/>.</param>
    public static RepairFeatureResult Refused(string refusal, string error) => new(false, error, []) { Refusal = refusal };
}

public sealed record RollbackFeatureResult(
    bool Success,
    string? Error,
    IReadOnlyList<FeatureRepairRepositoryResult> Repositories)
{
    /// <summary>The Feature folder when a roll back that succeeded kept it. Null otherwise.</summary>
    public KeptFeatureFolder? KeptFolder { get; init; }
}

public sealed record FeatureStatusRepository(
    string RepositoryName,
    string State,
    string? LastError);

public sealed record FeatureStatusSnapshot(
    string? FeatureName,
    string? LastError,
    bool IsRemoveIncomplete,
    IReadOnlyList<FeatureStatusRepository> Repositories);
