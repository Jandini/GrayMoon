using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// The letter, the text and the color class of a change, as the Changes tree and the Documents grid show it.
/// One place, so the two never disagree.
/// </summary>
public static class GitChangeStatusPresentation
{
    public static string Letter(GitChangeKind kind, bool isConflicted)
    {
        if (isConflicted)
        {
            return "U";
        }

        return kind switch
        {
            GitChangeKind.Added or GitChangeKind.Untracked => "A",
            GitChangeKind.Modified => "M",
            GitChangeKind.Deleted => "D",
            GitChangeKind.Renamed => "R",
            GitChangeKind.Copied => "C",
            GitChangeKind.TypeChanged => "T",
            GitChangeKind.Unmerged => "U",
            _ => "",
        };
    }

    public static string Label(GitChangeKind kind, bool isConflicted)
    {
        if (isConflicted)
        {
            return "Conflict";
        }

        return kind switch
        {
            GitChangeKind.Added => "Added",
            GitChangeKind.Untracked => "New file",
            GitChangeKind.Modified => "Modified",
            GitChangeKind.Deleted => "Deleted",
            GitChangeKind.Renamed => "Renamed",
            GitChangeKind.Copied => "Copied",
            GitChangeKind.TypeChanged => "Type changed",
            GitChangeKind.Unmerged => "Unmerged",
            _ => "Unchanged",
        };
    }

    /// <summary>The modifier of <c>git-changes-tree__status--</c>.</summary>
    public static string CssClass(GitChangeKind kind, bool isConflicted)
    {
        if (isConflicted)
        {
            return "conflict";
        }

        return kind switch
        {
            GitChangeKind.Added or GitChangeKind.Untracked => "added",
            GitChangeKind.Deleted => "deleted",
            GitChangeKind.Renamed => "renamed",
            _ => "modified",
        };
    }
}
