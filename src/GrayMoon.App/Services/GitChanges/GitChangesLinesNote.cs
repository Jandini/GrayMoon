using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>What a count of the lines can do now in the shown context.</summary>
/// <param name="CountingRepositoryIds">The <c>RepositoryId</c> of those with a count that waits or runs (<see cref="IGitChangesLineStatsRefresh.IsCounting"/>).</param>
/// <param name="IsPaused">GrayMoon creates or removes the folders of the context and scans nothing there.</param>
/// <param name="IsWorkerAway">No Worker that can be used is connected.</param>
/// <param name="IsDoubtShown">The same place names the repositories whose state is not known, and why. A failed read, a pause and an absent Worker are then not said a second time.</param>
public sealed record GitChangesLineCountStatus(
    IReadOnlySet<int> CountingRepositoryIds, bool IsPaused = false, bool IsWorkerAway = false, bool IsDoubtShown = false)
{
    public static readonly GitChangesLineCountStatus Idle = new(new HashSet<int>());
}

/// <summary>
/// What the header of Changes says in place of the numbers of lines while they are not known of each repository. The one place for these texts.
/// </summary>
/// <param name="Title">The reason, and the repositories it is about.</param>
public sealed record GitChangesLinesNote(string Text, string Title)
{
    public const string Counting = "counting lines";
    public const string NotRead = "lines not read";
    private const int MostNames = 3;

    /// <param name="withoutNumbers">The repositories with files that are not staged and without numbers of lines.</param>
    /// <returns>Null when there are none, and when what there is to say is said already.</returns>
    public static GitChangesLinesNote? For(IReadOnlyList<WorkspaceGitChangesRepositoryView> withoutNumbers, GitChangesLineCountStatus status)
    {
        var counting = withoutNumbers.Where(r => status.CountingRepositoryIds.Contains(r.RepositoryId)).ToList();
        if (counting.Count > 0)
            return new(Counting, TitleOf(counting.Select(r => ("The lines are being counted", r.RepositoryName)).ToList()));

        var notRead = (from r in withoutNumbers let reason = ReasonOf(r, status) where reason is not null select (reason, r.RepositoryName)).ToList();
        return notRead.Count > 0 ? new(NotRead, TitleOf(notRead)) : null;
    }

    /// <summary>Names at most <see cref="MostNames"/> repositories, one line for each reason, and then the number of the others.</summary>
    private static string TitleOf(IReadOnlyList<(string Reason, string Name)> repositories)
    {
        var reasons = repositories.GroupBy(r => r.Reason).ToList();
        var lines = reasons.SelectMany(g => g).Take(MostNames).GroupBy(r => r.Reason).Select(g => $"{g.Key}: {string.Join(", ", g.Select(r => r.Name))}").ToList();
        var others = repositories.Count - MostNames;
        if (others <= 0)
            return string.Join(Environment.NewLine, lines);

        var number = $"and {others} {(others == 1 ? "other" : "others")}";
        // Of several reasons, the one of the others is not said: the number stands on its own line.
        return reasons.Count == 1 ? $"{lines[0]} {number}" : string.Join(Environment.NewLine, [.. lines, number]);
    }

    /// <returns>Null when it is said already (<see cref="GitChangesLineCountStatus.IsDoubtShown"/>).</returns>
    private static string? ReasonOf(WorkspaceGitChangesRepositoryView repository, GitChangesLineCountStatus status) => repository switch
    {
        { LineStatsReason: GitLineStatsReasons.NewFileNotRead } => "A new file could not be read",
        { LineStatsReason: GitLineStatsReasons.LineCountTimedOut } => "The count of the new files took too long",
        { LineStatsReason: not null } => "The count failed",
        { LastErrorCode: not null } or { LastErrorMessage: not null } => status.IsDoubtShown ? null : "The repository could not be read",
        _ when status.IsPaused => status.IsDoubtShown ? null : "Monitoring is paused while GrayMoon creates or removes folders",
        _ when status.IsWorkerAway => status.IsDoubtShown ? null : "The Worker is not connected",
        _ => "Not counted yet",
    };
}
