using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

public sealed record GitChangesKindChip(string Letter, string StatusClass, int Count, string Label);

/// <summary>
/// Workspace-level kind and line totals for the Git Changes header. Kind chips are derived from
/// persisted unstaged (Changed) entries so they move when the user stages or unstages. Line
/// totals come from persisted unstaged snapshot fields. They are a sum only when each repository
/// with unstaged files has numbers; otherwise <see cref="LinesNote"/> says what is missing.
/// There are neither when no unstaged file remains or both totals are zero.
/// </summary>
public sealed record GitChangesSummaryStats(
    IReadOnlyList<GitChangesKindChip> Kinds,
    int Insertions,
    int Deletions,
    bool HasLineStats)
{
    /// <summary>What to say in place of the numbers; null when they are known, and when there is nothing to count or nothing more to say.</summary>
    public GitChangesLinesNote? LinesNote { get; init; }

    private static readonly GitChangeKind[] DisplayOrder =
    [
        GitChangeKind.Modified,
        GitChangeKind.Added,
        GitChangeKind.Deleted,
        GitChangeKind.Renamed,
        GitChangeKind.Copied,
        GitChangeKind.Unmerged,
        GitChangeKind.TypeChanged,
    ];

    /// <summary>It has files that are not staged, and nobody knows their lines. After a failed read the numbers are those of the read before it, so they are not known.</summary>
    public static bool IsWithoutLines(WorkspaceGitChangesRepositoryView repo) =>
        HasUnstagedFiles(repo) && repo is not { Insertions: not null, Deletions: not null, LastErrorCode: null, LastErrorMessage: null };

    private static bool HasUnstagedFiles(WorkspaceGitChangesRepositoryView repo) => repo.ChangedCount > 0 || repo.Changes.Any(c => c.IsChanged);

    public static GitChangesSummaryStats From(WorkspaceGitChangesView? view, GitChangesLineCountStatus? countStatus = null)
    {
        if (view == null)
        {
            return new GitChangesSummaryStats([], 0, 0, false);
        }

        var counts = new Dictionary<GitChangeKind, int>();
        foreach (var repo in view.Repositories)
        {
            if (repo.ChangedKindCounts is { } precomputed)
            {
                foreach (var (kind, count) in precomputed)
                {
                    if (kind != GitChangeKind.None && count > 0)
                        counts[kind] = counts.GetValueOrDefault(kind) + count;
                }

                continue;
            }

            foreach (var entry in repo.Changes)
            {
                var kind = Classify(entry);
                if (kind == GitChangeKind.None)
                {
                    continue;
                }

                counts[kind] = counts.GetValueOrDefault(kind) + 1;
            }
        }

        var kinds = ChipsOf(counts);
        var withoutLines = view.Repositories.Where(IsWithoutLines).ToList();
        if (withoutLines.Count > 0)
        {
            return new GitChangesSummaryStats(kinds, 0, 0, HasLineStats: false)
            {
                LinesNote = GitChangesLinesNote.For(withoutLines, countStatus ?? GitChangesLineCountStatus.Idle),
            };
        }

        var insertions = 0;
        var deletions = 0;
        foreach (var repo in view.Repositories.Where(HasUnstagedFiles))
        {
            insertions += repo.Insertions!.Value;
            deletions += repo.Deletions!.Value;
        }

        return new GitChangesSummaryStats(kinds, insertions, deletions, HasLineStats: insertions > 0 || deletions > 0);
    }

    /// <summary>Counts the kind shown in the Changed tree for this entry.
    /// Untracked counts as Added so it appears on the A chip. Staged-only
    /// entries are omitted so staging a file moves it off the chips.</summary>
    internal static GitChangeKind Classify(WorkspaceGitChangeEntryView entry)
    {
        if (!entry.IsChanged)
        {
            return GitChangeKind.None;
        }

        if (entry.IsConflicted)
        {
            return GitChangeKind.Unmerged;
        }

        var kind = entry.WorktreeChange;
        return kind == GitChangeKind.Untracked ? GitChangeKind.Added : kind;
    }

    /// <summary>The kinds that occur, in the order of the header. Letter, text and color come from <see cref="GitChangeStatusPresentation"/>.</summary>
    public static List<GitChangesKindChip> ChipsOf(IReadOnlyDictionary<GitChangeKind, int> counts) =>
        DisplayOrder
            .Where(kind => counts.GetValueOrDefault(kind) > 0)
            .Select(kind =>
            {
                var isConflict = kind == GitChangeKind.Unmerged;
                return new GitChangesKindChip(
                    GitChangeStatusPresentation.Letter(kind, isConflict), GitChangeStatusPresentation.CssClass(kind, isConflict),
                    counts[kind], GitChangeStatusPresentation.Label(kind, isConflict));
            })
            .ToList();
}
