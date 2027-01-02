using GrayMoon.App.Services.BranchActivity;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>What the map gives to the panel, which the page shows outside of it.</summary>
/// <param name="Status">What the App knows of the repositories, also without a map.</param>
/// <param name="Script">The mounted map, for the lists that stay in the browser. Null until it is open.</param>
/// <param name="NoMapText">Why a list that needs the map is empty.</param>
/// <param name="HasCommits">Also known before the map is open.</param>
/// <param name="Selection">What the lists mark. Until the map is open it is what was selected on it last.</param>
public sealed record BranchActivityPanelState(
    int MapNumber, BranchActivityReport Report, BranchActivityStatus? Status, BranchActivityScript? Script, string NoMapText, bool HasCommits, BranchActivitySelection? Selection)
{
    /// <summary>The map is open and answers.</summary>
    public bool IsMapReady => Script is not null;
}
