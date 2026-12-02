using GrayMoon.App.Models;

namespace GrayMoon.App.Services.Workspaces;

/// <summary>
/// How often the background poll of the Repositories page asks GitHub for a branch's pull request (issue 567).
/// The poll loop ticks every few seconds, but a row is asked again only when its interval has passed, so the call
/// rate follows what can still change soon and not the number of visible rows times the tick rate. Almost every
/// answer is a 304, which is free against the hourly quota but still counts toward GitHub's secondary limit.
/// A refresh after a user action or a sync is not a poll and always asks GitHub.
/// </summary>
internal static class PullRequestPollSchedule
{
    /// <summary>GitHub is still working out whether an open pull request can merge: ask on every tick.</summary>
    internal static readonly TimeSpan Settling = TimeSpan.Zero;

    /// <summary>An open pull request can be merged, closed or get new checks on GitHub at any time.</summary>
    internal static readonly TimeSpan Open = TimeSpan.FromSeconds(15);

    /// <summary>No pull request, or one that is merged or closed: only a new pull request made on GitHub changes it.</summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromSeconds(60);

    internal static TimeSpan Interval(BranchPullRequests lastResult)
    {
        var own = lastResult.Own;
        var parent = lastResult.Parent;
        if (IsSettling(own) || IsSettling(parent))
            return Settling;
        if (IsOpen(own) || IsOpen(parent))
            return Open;
        return Quiet;
    }

    /// <summary>True when a row last asked <paramref name="age"/> ago, with <paramref name="lastResult"/>, is to be asked again.</summary>
    internal static bool IsDue(BranchPullRequests lastResult, TimeSpan age) => age >= Interval(lastResult);

    private static bool IsOpen(PullRequestInfo? pr) => pr is { IsMerged: false, IsClosed: false };

    private static bool IsSettling(PullRequestInfo? pr) =>
        IsOpen(pr) && (pr!.Mergeable == null || string.Equals(pr.MergeableState, "unknown", StringComparison.OrdinalIgnoreCase));
}