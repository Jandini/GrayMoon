using GrayMoon.App.Components.BranchActivity;
using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.GitChanges;

namespace GrayMoon.App.Components.GitChanges;

/// <summary>The numbers of a commit in the header: in how many repositories it changed something, and its files by kind. Lines are not counted for a commit.</summary>
public sealed record GitChangesCommitNumbers(int ChangedRepositories, GitChangesSummaryStats Stats)
{
    /// <summary>Null until each repository was read: numbers of only some of them would look like those of the whole commit.</summary>
    public static GitChangesCommitNumbers? Of(CommitChangesReader? commit)
    {
        if (commit is null || commit.Ranges.Count == 0)
            return null;
        var answers = commit.Ranges.Select(r => commit.AnswerOf(r.RepositoryId)).OfType<HistoricalRepositoryChanges>().Where(a => a.Outcome == HistoricalOutcome.Ok).ToList();
        return answers.Count < commit.Ranges.Count ? null
            : new(answers.Count(a => a.Files.Count > 0), new(GitChangesSummaryStats.ChipsOf(answers.SelectMany(a => a.Files).CountBy(f => f.Kind).ToDictionary()), 0, 0, HasLineStats: false));
    }

    /// <summary>What stands in place of the numbers when repositories could not be read. Null while they are read, also again.</summary>
    public static BranchActivityNowText? NotKnownOf(CommitChangesReader? commit)
    {
        if (commit is null || commit.IsReading)
            return null;
        var failed = commit.Ranges.Count(r => commit.AnswerOf(r.RepositoryId) is { Outcome: not HistoricalOutcome.Ok });
        return failed == 0 ? null : new(BranchActivityNowKind.NotKnown, Text: $"{failed} {(failed == 1 ? "repository" : "repositories")} could not be read.", Unknown: failed);
    }
}
