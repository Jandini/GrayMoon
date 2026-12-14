namespace GrayMoon.Common.Ai;

/// <summary>
/// Dependency update commits in a pull request's history: <c>chore(deps)</c> commits, such as the ones Update and Push
/// writes ("chore(deps): update package versions", "chore(deps): update versions (N)"). They only move package pins and
/// repeat in every repository, so they say nothing about what the branch does. The Worker reads them apart from the other
/// commits (<see cref="RepositoryGitEvidence.DependencyCommits"/>), and <see cref="Apply"/> leaves them out of the
/// evidence unless the evidence has no other commit at all.
/// </summary>
public static class DependencyUpdateCommits
{
    /// <summary>The subject prefix, compared without case.</summary>
    public const string SubjectPrefix = "chore(deps)";

    /// <summary>
    /// The pattern for <c>git log --grep</c> with <c>--basic-regexp --regexp-ignore-case</c>: a message line that starts
    /// with <see cref="SubjectPrefix"/>. In a basic regular expression the parentheses are literal.
    /// </summary>
    public const string GitGrepPattern = "^" + SubjectPrefix;

    public static bool IsDependencyUpdate(string? subject) =>
        subject is not null && subject.TrimStart().StartsWith(SubjectPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decides once for the whole evidence. When any repository has another commit, every repository's dependency update
    /// commits are left out and counted in <see cref="RepositoryGitEvidence.DependencyCommitsLeftOut"/>. When none has,
    /// they are all there is to describe, so they become the history. Either way the separate list is emptied.
    /// </summary>
    public static void Apply(IReadOnlyList<RepositoryGitEvidence> repositories)
    {
        var hasOtherCommits = repositories.Any(r => r.Commits.Count + r.CommitsOmitted > 0);
        foreach (var repository in repositories)
        {
            if (hasOtherCommits)
            {
                repository.DependencyCommitsLeftOut = repository.DependencyCommits.Count + repository.DependencyCommitsOmitted;
            }
            else
            {
                repository.Commits = repository.DependencyCommits;
                repository.CommitsOmitted = repository.DependencyCommitsOmitted;
                repository.DependencyCommitsLeftOut = 0;
            }

            repository.DependencyCommits = [];
            repository.DependencyCommitsOmitted = 0;
        }
    }
}
