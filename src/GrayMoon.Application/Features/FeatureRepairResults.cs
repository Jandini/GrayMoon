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
}

public sealed record RepairFeatureResult(
    bool Success,
    string? Error,
    IReadOnlyList<FeatureRepairRepositoryResult> Repositories);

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
