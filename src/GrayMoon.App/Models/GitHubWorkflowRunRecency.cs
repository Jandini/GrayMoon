namespace GrayMoon.App.Models;

/// <summary>
/// Orders workflow runs by when they were created, the order GitHub's own runs list uses. Never order runs by
/// <see cref="GitHubWorkflowRunDto.UpdatedAt"/> to find the latest one: GitHub rewrites it on runs months old,
/// which made the Actions page show such a run as the last run (issue 560).
/// </summary>
public static class GitHubWorkflowRunRecency
{
    /// <summary>Newest run first: by <c>created_at</c>, then by run id, which GitHub assigns in increasing order.</summary>
    public static IOrderedEnumerable<GitHubWorkflowRunDto> NewestFirst(this IEnumerable<GitHubWorkflowRunDto> runs) =>
        runs.OrderByDescending(run => run.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(run => run.Id);
}
