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

        var clicked = ShownContext;
        var allLinks = await GetAllLinksForOperationAsync(clicked);
        if (!IsStillShown(clicked))
            return;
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

        var jobContextId = RequireSelectedContextId();
        var confirmed = ConfirmedIn((jobContextId, ShownContextName), "undo-push", "The push was not undone", branch: null,
            _undoPushModal.RepositoryLinks.Select(link => (link.RepositoryId, link.Repository?.RepositoryName)));
        CloseUndoPushModal();

        StartStructuralJob("Reverting outgoing commits...", jobContextId, async (job, ct) =>
        {
            OperationResult result;
            try
            {
                result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(svc =>
                    svc.UndoPushAsync(WorkspaceId, jobContextId, keepChanges, job.ToOperationProgress(), ct));
                if (result.RepoErrors is { Count: > 0 } errors)
                    SayFailed(confirmed, errors);
                else if (!result.Success)
                    SayFailed(confirmed, result.Error ?? "The push was not undone.");
                ShowSkippedRepositories(result.Skipped);
            }
            catch (OperationCanceledException)
            {
                await ReloadWorkspaceDataAfterCancelAsync();
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Undo push failed for workspace {WorkspaceId}", WorkspaceId);
                SayFailed(confirmed, $"Undo Push Failed: {ex.Message}");
                throw;
            }

            // Only the look at what is there now: a failure of it says nothing about the push.
            await InvokeAsync(() => RefreshFromSync(() => SayWarnings(confirmed, "Not everything could be read again",
                [(result.Success ? "The push was undone. " : "") + "The repositories could not be read again."])));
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
