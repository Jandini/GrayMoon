namespace GrayMoon.App.Components.BranchActivity;

/// <summary>What the page gives to the <see cref="BranchActivityTimeline"/>, which it shows outside of the map.</summary>
/// <param name="Reason">Why it is unavailable, for <see cref="BranchActivityTimeline.UnavailableReason"/>.</param>
/// <param name="MapNumber">The map that the controls belong to. Another map gets controls of its own, so that the script of the last one writes in no new ones.</param>
public sealed record BranchActivityTimelineState(int MapNumber, BranchActivityTimelineStatus Status, bool IsWaiting, bool IsUnavailable, string? Reason = null)
{
    /// <summary>Until the view has said something.</summary>
    public static BranchActivityTimelineState Initial { get; } = new(0, new(), IsWaiting: true, IsUnavailable: false);
}
