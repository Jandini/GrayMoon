namespace GrayMoon.Worker.Models;

/// <summary>What Create Feature needs to know about a repository's refs before it starts.</summary>
/// <param name="Collisions">Short names of existing branches that stand in the way of the Feature's branch.</param>
/// <param name="CurrentBranchTrackedOnOrigin">True when the checked-out branch has a remote-tracking ref on origin.</param>
public sealed record FeatureStartRefs(IReadOnlyList<string> Collisions, bool CurrentBranchTrackedOnOrigin)
{
    public static FeatureStartRefs None { get; } = new([], false);
}
