using GrayMoon.App.Components.GitChanges;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Pages;

// While there is a text in the search, a button of a section, a repository or a folder takes only the files that the search found below it, also those in
// closed folders and those whose rows are not read yet. The number in its tooltip and the files it takes are both asked here.
public sealed partial class WorkspaceGitChanges
{
    private (WorkspaceGitChangesView View, string Filter, GitChangesFoundFiles Found)? _foundInView;

    /// <summary>
    /// For found files of a repository: they are part of it, and not files that the person named one by one. So a single one that is in conflict is refused,
    /// as it is when its folder or its repository is staged.
    /// </summary>
    private const GitChangeOperationScope FoundScope = GitChangeOperationScope.Folder;

    private bool IsSearched => !string.IsNullOrWhiteSpace(_filterQuery);

    /// <summary>
    /// What the search found that the list shows. In a large inventory that can still be the search before. Null while the list shows no search, and while the
    /// search is read again because the files are others: its numbers and those of the repositories do not belong together then.
    /// </summary>
    private GitChangesFoundFiles? FoundInList
    {
        get
        {
            if (!IsSearched || _view is not { } view)
                return null;
            if (_hydrationMode == GitChangesHydrationMode.Summary)
                return _search is { } search && search.ViewNumber == _viewNumber ? search.Found : null;

            if (_foundInView is not { } known || !ReferenceEquals(known.View, view) || known.Filter != _filterQuery)
                _foundInView = known = (view, _filterQuery, FindIn(view, _filterQuery));
            return known.Found;
        }
    }

    /// <summary>All files that the text in the search finds, or null while they are not known.</summary>
    private GitChangesFoundFiles? FoundFiles =>
        _hydrationMode == GitChangesHydrationMode.Summary && (_searchInFlight || _search?.Filter != _filterQuery) ? null : FoundInList;

    private static GitChangesFoundFiles FindIn(WorkspaceGitChangesView view, string filter)
    {
        var matches = WorkspaceGitChangeSearchMatcher.Compile(filter);
        return new(
            from repository in view.Repositories
            from entry in repository.Changes
            where matches(repository.RepositoryName, entry)
            from isStaged in new[] { true, false }
            where isStaged ? entry.IsStaged : entry.IsChanged
            select (repository.WorkspaceRepositoryId, isStaged, entry.Path));
    }

    /// <summary>What a button of this row takes, or null without a search and at a commit: then it takes everything below the row.</summary>
    private GitChangesFoundAction? FoundActionOf(GitChangesTreeRow row, GitChangesRowAction action)
    {
        if (!IsSearched || !_page.Stop.IsNow || row.IsOfCommit)
            return null;
        if (FoundFiles is not { } found)
            return new(null);
        if (action == GitChangesRowAction.CopyPaths)
        {
            return new(RepositoriesBelow(row).Sum(r =>
            {
                var (files, folders) = found.CountIn(r.WorkspaceRepositoryId, row.IsStagedSection, FolderOf(row));
                return files + folders;
            }));
        }

        var isStaged = row.IsStagedSection;
        if (row.Kind != GitChangesTreeRowKind.Section)
        {
            var (files, folders) = found.CountIn(row.WorkspaceRepositoryId, isStaged, FolderOf(row));
            return new(files, folders);
        }

        var (targets, leftOut) = SplitSection(isStaged, action == GitChangesRowAction.Undo);
        return new(
            targets.Sum(r => found.CountIn(r.WorkspaceRepositoryId, isStaged).Files),
            _view!.Repositories.Except(leftOut).Sum(r => found.CountIn(r.WorkspaceRepositoryId, isStaged).Folders));
    }

    private static string FolderOf(GitChangesTreeRow row) => row.Kind == GitChangesTreeRowKind.Folder ? GitChangesTreeBuilder.FolderRelativePathOf(row) : "";

    private IEnumerable<WorkspaceGitChangesRepositoryView> RepositoriesBelow(GitChangesTreeRow row) =>
        _view!.Repositories.Where(r => row.Kind == GitChangesTreeRowKind.Section || r.WorkspaceRepositoryId == row.WorkspaceRepositoryId);

    /// <summary>What "Copy" of a row copies: every found path below it, in the order of the repositories. To copy changes nothing, so nothing is left out.</summary>
    private List<(string RepositoryName, string Path)> EntriesBelow(GitChangesTreeRow row, GitChangesFoundFiles found) =>
    [
        .. from repository in RepositoriesBelow(row)
           orderby repository.RepositoryName.ToUpperInvariant()
           from path in found.EntriesIn(repository.WorkspaceRepositoryId, row.IsStagedSection, FolderOf(row))
           select (repository.RepositoryName, path),
    ];

    /// <summary>
    /// The found files that Stage or Unstage of a repository or a folder takes, as they are at the click. <paramref name="found"/> is null without a search.
    /// </summary>
    /// <returns>False when the search found nothing there, or is not complete.</returns>
    private bool TryTakeFound(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, bool isStaged, out IReadOnlyList<string>? found)
    {
        found = null;
        if (!IsSearched || scope == GitChangeOperationScope.ExplicitPaths)
            return true;

        found = FoundFiles?.In(workspaceRepositoryId, isStaged, scope == GitChangeOperationScope.Folder ? paths[0] : "");
        return found is { Count: > 0 };
    }

    /// <summary>
    /// The repositories that a button of a whole section takes, and those that it leaves out because they are read only or on a tag. With a search only
    /// those in which it found a file of the section.
    /// </summary>
    private (IReadOnlyList<WorkspaceGitChangesRepositoryView> Targets, IReadOnlyList<WorkspaceGitChangesRepositoryView> LeftOut) SplitSection(bool isStaged, bool isUndo)
    {
        var inSection = (_view?.Repositories ?? [])
            .Where(r => (isStaged ? r.StagedCount : r.ChangedCount) > 0)
            .Where(r => !IsSearched || FoundFiles?.CountIn(r.WorkspaceRepositoryId, isStaged).Files > 0)
            .ToList();
        if (isUndo)
        {
            // Undo across all repositories never touches one that is read only or on a tag; its own Undo action still does.
            var plan = WorkspaceDiscardTargetPlanner.PlanAll(inSection);
            return (plan.Targets, plan.LeftOut);
        }

        // Across several repositories one that is read only or on a tag is left out. Alone in the section it is the
        // repository the user means, and its own stage/unstage action does the same.
        var leftOut = inSection.Count > 1 ? inSection.Where(r => r.IsLocked).ToList() : [];
        return (inSection.Except(leftOut).ToList(), leftOut);
    }

    /// <summary>
    /// How many files the offered commit takes that the list does not show because of the search. A commit takes nothing of a repository that is read only,
    /// on a tag or in conflict.
    /// </summary>
    private int FilesHiddenFromCommit
    {
        get
        {
            if (FoundInList is not { } found)
                return 0;
            var isStaged = OfferedCommitMode == WorkspaceCommitMode.Staged;
            return _view!.Repositories
                .Where(r => !r.IsLocked && r.ConflictCount == 0)
                .Sum(r =>
                {
                    var (files, folders) = found.CountIn(r.WorkspaceRepositoryId, isStaged);
                    return (isStaged ? r.StagedCount : r.ChangedCount) - files - folders;
                });
        }
    }
}
