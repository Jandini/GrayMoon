using GrayMoon.App.Components.Changes;
using GrayMoon.App.Services.GitChanges;

namespace GrayMoon.App.Components.Pages;

// A part of the page: the files, the folders, the pages and the search of the working changes are its state, which more than the list reads.
public sealed partial class WorkspaceGitChanges
{
    private WorkingListSource? _workingList;

    /// <summary>The uncommitted files for the one list.</summary>
    internal IChangeListSource WorkingList => _workingList ??= new WorkingListSource(this);

    private sealed class WorkingListSource(WorkspaceGitChanges page) : IChangeListSource
    {
        public event Action? Changed;

        public bool CanBeChanged => true;

        public void Raise() => Changed?.Invoke();

        public ChangeListState State
        {
            get
            {
                // The files of the context before are nobody's rows from the choice on.
                var isThere = page.IsTreeOfShownContext && page._view is not null;
                var phase = page._errorMessage is not null ? ChangeListPhase.Failed : isThere ? ChangeListPhase.Ready : ChangeListPhase.Reading;
                return new(isThere ? page._rows : [], phase, page._errorMessage, page._arrivals, new ChangeListIdentity(page.WorkspaceId, page._selectedContextId?.Value));
            }
        }

        public Task ToggleAsync(GitChangesTreeRow folder) => page.ToggleExpandedAsync(folder);

        public Task LoadMoreAsync(GitChangesTreeRow sentinel) => page.LoadMoreAsync(sentinel);

        public Task RetryAsync(GitChangesTreeRow? row) => row is null ? page.LoadAsync() : page.RetryListRowAsync(row);

        public Task SearchAsync(string? text)
        {
            page.OnFilterChanged(text ?? string.Empty);
            return Task.CompletedTask;
        }

        /// <summary>Opens the folders above the file, so that its row can be shown.</summary>
        public async Task<GitChangesTreeRow?> FindAsync(int repositoryId, string path, bool? isStaged)
        {
            var contextId = page._treeContextId;
            if (!page.IsTreeOfShownContext || page._view?.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId) is not { } repository)
                return null;

            // The map has the old place of a renamed file too.
            var place = repository.Changes.Any(c => c.Path == path) ? path : repository.Changes.FirstOrDefault(c => c.OriginalPath == path)?.Path ?? path;
            var location = new FileLocation(repository.WorkspaceRepositoryId, place, isStaged ?? false);
            if (await page.FindChangeSectionAsync(location) is not { } section || (isStaged ?? section) != section || !IsStillShown())
                return null;

            var row = await page.FindOrBuildChangeRowAsync(location with { IsStagedSection = section });
            return IsStillShown() ? row : null;

            bool IsStillShown() => !page._disposed && page.IsTreeOfShownContext && page._treeContextId == contextId;
        }

        public async Task<IReadOnlyList<GitChangesTreeRow>> FilesInOrderAsync(CancellationToken ct)
        {
            var contextId = page._treeContextId;
            var files = page.IsTreeOfShownContext ? await page.GetWalkableFilesAsync() : [];
            ct.ThrowIfCancellationRequested();
            return page.IsTreeOfShownContext && page._treeContextId == contextId ? files : [];
        }
    }

    private sealed record FileLocation(int WorkspaceRepositoryId, string FilePath, bool IsStagedSection);

    /// <summary>
    /// The section the file is a change in: the section of <paramref name="location"/> when it is a change there,
    /// otherwise the other one. Null when the file is not a change.
    /// </summary>
    private async Task<bool?> FindChangeSectionAsync(FileLocation location)
    {
        var repo = _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == location.WorkspaceRepositoryId);
        if (repo is null)
        {
            return null;
        }

        if (_hydrationMode == GitChangesHydrationMode.Full)
        {
            var entry = repo.Changes.FirstOrDefault(c => c.Path == location.FilePath);
            if (entry is null)
            {
                return null;
            }

            if (location.IsStagedSection ? entry.IsStaged : entry.IsChanged)
            {
                return location.IsStagedSection;
            }

            return (location.IsStagedSection ? entry.IsChanged : entry.IsStaged) ? !location.IsStagedSection : null;
        }

        if (_treeContextId is not { } contextId)
        {
            return null;
        }

        // Large inventories are not held in the circuit: one indexed lookup per section.
        foreach (var isStagedSection in new[] { location.IsStagedSection, !location.IsStagedSection })
        {
            if ((isStagedSection ? repo.StagedCount : repo.ChangedCount) <= 0)
            {
                continue;
            }

            if (await ReadService.EntryExistsAsync(
                    WorkspaceId, contextId, location.WorkspaceRepositoryId, isStagedSection, location.FilePath, CancellationToken.None))
            {
                return isStagedSection;
            }
        }

        return null;
    }

    /// <summary>
    /// The tree row of a change, with its ancestors opened. A change the active filter hides has no row in the
    /// tree; it gets a row of its own so its diff is shown all the same.
    /// </summary>
    private async Task<GitChangesTreeRow?> FindOrBuildChangeRowAsync(FileLocation location)
    {
        await EnsureAncestorsExpandedAsync(location.FilePath, location.WorkspaceRepositoryId, location.IsStagedSection);
        if (FindFileRow(location.WorkspaceRepositoryId, location.FilePath, location.IsStagedSection) is { } rendered)
        {
            return rendered;
        }

        var repo = _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == location.WorkspaceRepositoryId);
        if (repo is null)
        {
            return null;
        }

        var entry = repo.Changes.FirstOrDefault(c => c.Path == location.FilePath);
        if (entry is null && _hydrationMode == GitChangesHydrationMode.Summary)
        {
            await HydrateAncestorsForSelectionAsync(location.FilePath, location.WorkspaceRepositoryId, location.IsStagedSection);
            var prefix = MarkdownLinkResolver.DirectoryOf(location.FilePath);
            entry = _treeNodeCache.TryGet(location.WorkspaceRepositoryId, location.IsStagedSection, prefix)?.Children
                .FirstOrDefault(c => !c.IsFolder && c.Entry is not null && c.Entry.Path == location.FilePath)?.Entry;
        }

        if (entry is null)
        {
            return null;
        }

        return new GitChangesTreeRow
        {
            Key = $"linked/{SectionKeyOf(location.IsStagedSection)}/{location.WorkspaceRepositoryId}/{entry.Path}",
            Kind = GitChangesTreeRowKind.File,
            Depth = 0,
            Label = Path.GetFileName(entry.Path),
            IsStagedSection = location.IsStagedSection,
            WorkspaceRepositoryId = location.WorkspaceRepositoryId,
            RepositoryId = repo.RepositoryId,
            RepositoryName = repo.RepositoryName,
            FilePath = entry.Path,
            OriginalPath = entry.OriginalPath,
            IndexChange = entry.IndexChange,
            WorktreeChange = entry.WorktreeChange,
            IsConflicted = entry.IsConflicted,
            HasChildren = false,
        };
    }

    /// <summary>
    /// For a large inventory, whose entries are not in <c>_view</c>: the files in walk order, until the files or the search change. Held weakly: the list is as
    /// long as all files, and the next walk reads it again when it is gone.
    /// </summary>
    private WeakReference<List<GitChangesTreeRow>>? _walkableFilesCache;

    /// <summary>All File rows in walk order, ignoring which folders are collapsed but honouring the filter.</summary>
    private async Task<List<GitChangesTreeRow>> GetWalkableFilesAsync()
    {
        if (_view == null)
        {
            return [];
        }

        if (_hydrationMode == GitChangesHydrationMode.Full)
        {
            var fileRows = GitChangesTreeBuilder.Build(_view, _filterQuery)
                .Where(r => r.Kind == GitChangesTreeRowKind.File)
                .ToList();
            return [.. FileOrdering.Order(fileRows)];
        }

        if (_walkableFilesCache != null && _walkableFilesCache.TryGetTarget(out var cached))
        {
            return cached;
        }

        if (_treeContextId is not { } ctxId)
        {
            return [];
        }

        // Paged read of the matching entries for walk order only (non-matching rows are never materialised),
        // not retained as the circuit tree inventory.
        var rows = await CollectWalkableFilesFromSearchAsync();
        if (_treeContextId != ctxId)
        {
            return [];
        }

        var ordered = new List<GitChangesTreeRow>(FileOrdering.Order(rows));
        _walkableFilesCache = new WeakReference<List<GitChangesTreeRow>>(ordered);
        return ordered;
    }

    private void InvalidateWalkableFilesCache() => _walkableFilesCache = null;
}
