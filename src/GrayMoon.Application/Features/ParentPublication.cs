namespace GrayMoon.Application.Features;

/// <summary>
/// A parent branch that is only on this computer, with the commit its name is published at. The remote already has that
/// commit: publishing uploads no commits.
/// </summary>
public sealed record ParentBranchPublication(int RepositoryId, string RepositoryName, string BranchName, string CommitSha)
{
    /// <summary>"engineering in A, B; release/1.0 in C", for messages and receipts.</summary>
    public static string Describe(IEnumerable<ParentBranchPublication> publications) =>
        string.Join("; ", publications
            .GroupBy(p => p.BranchName, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} in {string.Join(", ", g.Select(p => p.RepositoryName).Order(StringComparer.OrdinalIgnoreCase))}"));
}

/// <summary>A parent branch that stopped Create Feature, and why.</summary>
public sealed record ParentBranchProblem(int RepositoryId, string RepositoryName, string BranchName, string Reason);

/// <summary>
/// Whether Create Feature may publish parent branches that are not on the remote. No consent (null) makes it stop with
/// <see cref="CreateFeatureResult.ParentPublicationRequiredCondition"/> when one has to be published.
/// </summary>
public sealed class ParentPublicationConsent
{
    private readonly IReadOnlyList<ParentBranchPublication>? _reviewed;

    private ParentPublicationConsent(IReadOnlyList<ParentBranchPublication>? reviewed) => _reviewed = reviewed;

    /// <summary>Whatever the check finds. For <c>gm_feature_create</c>: the permission to create a Feature covers it.</summary>
    public static ParentPublicationConsent All { get; } = new(null);

    /// <summary>
    /// Only what the person was shown, at the commit it had then. When the check finds anything else, nothing is
    /// published and the new list comes back to be shown.
    /// </summary>
    public static ParentPublicationConsent Reviewed(IReadOnlyList<ParentBranchPublication> reviewed)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        return new([.. reviewed]);
    }

    public bool Covers(ParentBranchPublication publication) => _reviewed is null || _reviewed.Contains(publication);
}
