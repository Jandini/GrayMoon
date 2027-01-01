using GrayMoon.App.Services.GitChanges;
using Microsoft.AspNetCore.Components;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// The page follows what is stored of its context. It hears that from <see cref="IWorkspaceGitChangesNotifier"/> in its own process, as the map beside it does, and
/// then compares what it shows with what is stored. So no lost message can leave it behind: the next look finds everything that is different.
/// </summary>
public sealed partial class WorkspaceGitChanges
{
    [Inject] private IWorkspaceGitChangesNotifier GitChangesNotifier { get; set; } = default!;

    private bool _isFollowing;
    private bool _isNewsWaiting;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender && !_disposed)
        {
            GitChangesNotifier.Changed += OnChangesStored;
            // What was stored between the first load and this moment.
            _ = FollowStoredChangesAsync();
        }

        LeaveRemovedContext();
        await FollowShownViewAsync();
        await CompletePendingPaintAsync();
        await ScrollSelectionIntoViewIfPendingAsync();
        await OpenActivityAsync();
    }

    /// <summary>On the thread of whoever stored it.</summary>
    private void OnChangesStored(int workspaceId, int contextId)
    {
        if (!_disposed && workspaceId == WorkspaceId)
            _ = HearAsync(contextId);
    }

    private async Task HearAsync(int contextId)
    {
        try
        {
            await InvokeAsync(() => contextId == IWorkspaceGitChangesNotifier.AllContexts || _selectedContextId?.Value == contextId ? FollowStoredChangesAsync() : Task.CompletedTask);
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
    }

    /// <summary>
    /// Reads the repositories that are stored differently than they are shown. One look at a time: what is stored during one is found by the one after it. A load
    /// ends with a look, so nothing is done while one runs.
    /// </summary>
    private async Task FollowStoredChangesAsync()
    {
        _isNewsWaiting = true;
        if (_isFollowing)
            return;

        _isFollowing = true;
        try
        {
            while (_isNewsWaiting && !_disposed && !_isLoadRunning && _selectedContextId is { } contextId)
            {
                _isNewsWaiting = false;
                // Nothing to compare with: the load before this failed.
                if (_view is null || !IsTreeOfShownContext || _errorMessage is not null)
                {
                    await LoadAsync();
                    if (_errorMessage is not null)
                        return;
                    continue;
                }

                var stored = (await ReadService.GetContextStampsAsync(WorkspaceId, contextId, CancellationToken.None)).ToDictionary(s => s.RepositoryId);
                if (_disposed || _isLoadRunning || _selectedContextId != contextId || !IsTreeOfShownContext || _view is not { } view)
                    continue;

                var shown = view.Repositories.ToDictionary(r => r.RepositoryId, r => new GitChangesRepositoryStamp(r.RepositoryId, r.ContentDigest, r.LastErrorCode, r.LastErrorMessage));
                foreach (var repositoryId in stored.Keys.Union(shown.Keys).Where(id => stored.GetValueOrDefault(id) != shown.GetValueOrDefault(id)).ToList())
                    await PatchRepositoryLiveAsync(WorkspaceId, contextId.Value, repositoryId);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "What is stored of the changes of workspace {WorkspaceId} could not be compared", WorkspaceId);
            // The whole load reads the same database, and says what is wrong.
            if (!_disposed)
                await LoadAsync();
        }
        finally
        {
            _isFollowing = false;
        }
    }
}
