using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Models;
using GrayMoon.App.Services;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private UndoPushModalState _undoPushModal = new();

    /// <summary>Opens the Undo Push modal showing all repositories that have outgoing commits.</summary>
    private async Task OnUndoPushClickAsync()
    {
        if (workspace == null || IsJobRunning)
            return;
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        var allLinks = await GetAllLinksForOperationAsync();
        var reposWithOutgoing = allLinks
            .Where(wr => Allows(wr, RepositoryOperation.UndoPush) && (wr.OutgoingCommits ?? 0) > 0)
            .ToList();

        if (reposWithOutgoing.Count == 0)
        {
            ToastService.Show("No outgoing commits to undo.");
            return;
        }

        _undoPushModal = _undoPushModal with
        {
            IsVisible = true,
            RepositoryLinks = reposWithOutgoing,
            Repos = reposWithOutgoing
                .Select(wr => (wr.Repository?.RepositoryName ?? $"repo {wr.RepositoryId}", wr.OutgoingCommits ?? 0))
                .ToList()
        };
        StateHasChanged();
    }

    private Task OnUndoPushProceedAsync(bool keepChanges)
    {
        if (workspace == null || IsJobRunning || _undoPushModal.RepositoryLinks.Count == 0)
            return Task.CompletedTask;

        if (WorkerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;

        CloseUndoPushModal();

        var jobContextId = RequireSelectedContextId();
        JobService.StartJob(PageJobKey, "Reverting outgoing commits...", async (job, ct) =>
        {
            try
            {
                var result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(svc =>
                    svc.UndoPushAsync(WorkspaceId, jobContextId, keepChanges, job.ToOperationProgress(), ct));
                SafeInvoke(() =>
                {
                    ApplyRepositoryErrors(result.RepoErrors);
                    if (result.RepoErrors is not { Count: > 0 }
                        && !result.Success
                        && !string.IsNullOrWhiteSpace(result.Error))
                    {
                        SetPageError(result.Error);
                    }
                });

                await InvokeAsync(async () =>
                {
                    if (_disposed) return;
                    await RefreshFromSync();
                });
            }
            catch (OperationCanceledException)
            {
                await ReloadWorkspaceDataAfterCancelAsync();
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Undo push failed for workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => ShowOperationError("Undo Push Failed", ex.Message));
                throw;
            }
        });

        return Task.CompletedTask;
    }

    private void CloseUndoPushModal()
    {
        _undoPushModal = _undoPushModal with
        {
            IsVisible = false,
            RepositoryLinks = Array.Empty<WorkspaceRepositoryLink>(),
            Repos = Array.Empty<(string, int)>()
        };
        StateHasChanged();
    }

    private sealed record UndoPushModalState
    {
        public bool IsVisible { get; init; }
        public IReadOnlyList<WorkspaceRepositoryLink> RepositoryLinks { get; init; } = Array.Empty<WorkspaceRepositoryLink>();
        public IReadOnlyList<(string RepoName, int OutgoingCommits)> Repos { get; init; } = Array.Empty<(string, int)>();
    }
}
