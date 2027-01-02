using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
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
    private readonly CancellationTokenSource _followingEnd = new();

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender && !_disposed)
        {
            GitChangesNotifier.Changed += OnChangesStored;
            // What was stored between the first load and this moment.
            _ = FollowStoredChangesAsync();
        }

        LeaveRemovedContext();
        ShowHistories();
        await FollowEscapeAsync();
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
            await InvokeAsync(() =>
            {
                if (_disposed || (contextId != IWorkspaceGitChangesNotifier.AllContexts && _selectedContextId?.Value != contextId))
                    return Task.CompletedTask;
                _revision++;
                if (_page.IsFileShown)
                    StateHasChanged(); // the open file can be another one, also when its repository counts the same
                return FollowStoredChangesAsync();
            });
        }
        catch (ObjectDisposedException)
        {
            // The circuit ended.
        }
    }

    private Task FollowStoredChangesAsync()
    {
        _isNewsWaiting = true;
        return LookForNewsAsync();
    }

    private void StopFollowing()
    {
        GitChangesNotifier.Changed -= OnChangesStored;
        _followingEnd.Cancel();
        _followingEnd.Dispose();
    }

    /// <summary>
    /// Reads the repositories that are stored differently than they are shown. One look at a time: what is stored during one is found by the one after it. Each
    /// load ends with this, so nothing is done while one runs. Without news there is no look, so one that keeps failing is not repeated.
    /// </summary>
    private async Task LookForNewsAsync()
    {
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
                    continue;
                }

                try
                {
                    await TakeNewsAsync(contextId);
                }
                catch (Exception) when (_disposed)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "What is stored of the changes of workspace {WorkspaceId} could not be compared", WorkspaceId);
                    // The whole load reads the same database, and says what is wrong.
                    await LoadAsync();
                }
            }
        }
        finally
        {
            _isFollowing = false;
        }
    }

    private async Task TakeNewsAsync(WorkspaceFeatureContextId contextId)
    {
        var stored = (await ReadService.GetContextStampsAsync(WorkspaceId, contextId, _followingEnd.Token)).ToDictionary(s => s.RepositoryId);
        // A load that began meanwhile reads all of it.
        if (_disposed || _isLoadRunning || _selectedContextId != contextId || !IsTreeOfShownContext || _view is not { } view)
            return;

        var shown = view.Repositories.ToDictionary(r => r.RepositoryId, r => new GitChangesRepositoryStamp(r.RepositoryId, r.ContentDigest, r.LastErrorCode, r.LastErrorMessage));
        foreach (var repositoryId in stored.Keys.Union(shown.Keys).Where(id => stored.GetValueOrDefault(id) != shown.GetValueOrDefault(id)).ToList())
            await PatchRepositoryLiveAsync(WorkspaceId, contextId.Value, repositoryId);
    }
}
