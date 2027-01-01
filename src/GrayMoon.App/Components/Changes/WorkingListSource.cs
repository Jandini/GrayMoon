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
            var location = new MarkdownPreviewLocation(repository.WorkspaceRepositoryId, place, isStaged ?? false);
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
}
