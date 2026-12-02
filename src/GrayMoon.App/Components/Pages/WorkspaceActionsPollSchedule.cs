namespace GrayMoon.App.Components.Pages;

/// <summary>
/// Delay between two polls of the running rows on the Actions page (issue 567). Each running row costs
/// <see cref="CallsPerRow"/> GitHub calls per poll, so with a fixed delay the call rate grows with the number of
/// running rows (a Run on a whole Workspace) until it nears GitHub's secondary limit of about 900 requests a
/// minute. The delay is the activity-based one for a few rows and grows with the row count so the poll never
/// makes more than <see cref="MaxCallsPerSecond"/> calls a second.
/// </summary>
internal static class WorkspaceActionsPollSchedule
{
    internal const int ActiveMs = 2000;
    internal const int IdleMs = 5000;
    internal const int HiddenMs = 30000;

    /// <summary>The two run lists of <c>GitHubService.GetWorkflowRunsForBranchAsync</c>.</summary>
    internal const int CallsPerRow = 2;

    /// <summary>4 calls a second is 240 a minute, well under GitHub's secondary limit, and leaves room for the rest of the App.</summary>
    internal const int MaxCallsPerSecond = 4;

    internal static int DelayMs(AppActivityState state, int runningRowCount)
    {
        var activityMs = state switch
        {
            AppActivityState.Active => ActiveMs,
            AppActivityState.Hidden => HiddenMs,
            _ => IdleMs,
        };
        var budgetMs = (int)Math.Min(int.MaxValue, (long)Math.Max(0, runningRowCount) * CallsPerRow * 1000 / MaxCallsPerSecond);
        return Math.Max(activityMs, budgetMs);
    }
}