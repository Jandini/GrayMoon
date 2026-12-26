using GrayMoon.Abstractions.Exceptions;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Services;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private PrepareWorkspaceModalState _prepareWorkspaceModal = new();

    private async Task ShowPrepareWorkspaceModalAsync()
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        if (workspace == null || !HasRepositories)
            return;
        var clicked = ShownContext;
        try
        {
            await LoadCommonBranchesForBranchModalAsync(clicked, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not load common branches for prepare workspace modal");
        }
        if (!IsStillShown(clicked))
            return;
        _prepareWorkspaceModal = _prepareWorkspaceModal with
        {
            IsVisible = true,
            WorkspaceName = workspace?.Name,
            CommonBranchNames = _branchModal.CommonBranchNames,
            DefaultDisplayText = _branchModal.DefaultDisplayText,
        };
        StateHasChanged();
    }

    private void ClosePrepareWorkspaceModal()
    {
        _prepareWorkspaceModal = _prepareWorkspaceModal with { IsVisible = false };
    }

    private async Task HandlePrepareWorkspaceAsync(PrepareWorkspaceRequest request)
    {
        if (workspace == null || IsJobRunning || !IsAnswerForShown(request.ContextId))
            return;

        ClosePrepareWorkspaceModal();

        var jobContextId = RequireSelectedContextId();
        var place = (jobContextId, ShownContextName);
        var allLinks = await GetAllLinksForOperationAsync(ShownContext);
        var tagFilteredRepoIds = request.SkipReposOnTags
            ? allLinks.Where(wr => !wr.IsOnTag).Select(wr => wr.RepositoryId).ToHashSet()
            : (IReadOnlySet<int>?)null;

        var confirmed = ConfirmedIn(place, "prepare", "Prepare Workspace stopped", request.NewBranchName, allLinks.Select(wr => (wr.RepositoryId, wr.Repository?.RepositoryName)));
        // What the run reports while it goes. Its result can leave a part of that out, and the page can be gone.
        var reported = new ContextErrors();

        // Branch creation (hooks suppressed, state persisted inline), then - only when every targeted repository is on
        // the new branch - the update, the push, or both as the shared combined Update and Push. A branch failure stops the
        // orchestrator before anything else runs and is reported through the error callbacks.
        StartPageJob("Creating branches...", jobContextId, async (job, ct) =>
        {
            var startedUtc = DateTime.UtcNow;
            string? stopped = null;
            try
            {
                await RunAsync(job, ct, message => stopped = message);
                SayPrepareFailed(confirmed, reported, startedUtc, stopped);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SayPrepareFailed(confirmed, reported, startedUtc, ex.Message);
                throw;
            }
        }, new PageJobOptions { RefreshOnSuccess = false });

        async Task RunAsync(BackgroundJobHandle job, CancellationToken ct, Action<string> onStopped)
        {
            IReadOnlySet<int> syncedRepoIds = new HashSet<int>();
            var pipelined = false;
            try
            {
                var result = await ScopedExecutor.ExecuteAsync<IWorkspacePreparationOperations, PrepareWorkspaceResult>(
                    svc => svc.PrepareAsync(
                        WorkspaceId, jobContextId,
                        request.NewBranchName,
                        request.BaseBranch,
                        tagFilteredRepoIds,
                        request.UpdateDependencies && _presentation.ShowDependencyUpdateActions,
                        request.PushChanges,
                        request.RestorePackages,
                        commitMessage: null,
                        progress: job.ToOperationProgress(),
                        setRepositoryError: (repoId, msg) => ApplyAlso(() => { reported.AddRepository(repoId, msg); SetRepositoryError(jobContextId, repoId, msg); }),
                        setLevelError: (level, msg) => ApplyAlso(() => { reported.AddLevel(level, msg); SetLevelError(jobContextId, level, msg); }),
                        cancellationToken: ct));

                if (result.Combined is { } combined)
                {
                    pipelined = true;
                    await ApplyUpdateAndPushExecutionResultAsync(jobContextId, combined);
                    await PresentUpdateAndPushNoticeAsync(jobContextId, combined);
                    var notice = UpdateAndPushResultPresenter.Present(combined, errorsShownOnGrid: false);
                    // A question needs the page. Without it the run ends there.
                    if (notice.Kind == UpdateAndPushNoticeKind.Error || (notice.Kind == UpdateAndPushNoticeKind.Approval && _disposed))
                        onStopped(notice.Message);
                    // After the notice, so a run that worked still says the branch was not created here.
                    if (combined.Success)
                        ShowBranchAlreadyExisted(request.NewBranchName, result);
                    return;
                }

                // Unconditional reload so the grid shows the branches actually created (even after a branch failure)
                // and workspaceRepositories is current for the push below.
                await ReloadWorkspaceDataFromFreshScopeAsync();
                _ = InvokeAsync(() => { if (!_disposed) { ApplySyncStateFromLoadedItems(); StateHasChanged(); } });

                if (!result.BranchesCreated)
                    return;

                if (result.Success)
                {
                    SafeInvoke(() => ClearRepositoryErrorsFor(jobContextId, result.SyncedRepoIds));
                    // A branch that was already there is a warning; the repositories left out are information only.
                    if (!ShowBranchAlreadyExisted(request.NewBranchName, result))
                        ShowSkippedRepositories(result.Skipped);
                }

                if (!result.PushPending)
                    return;

                syncedRepoIds = result.SyncedRepoIds;
            }
            catch (OperationCanceledException)
            {
                await ReloadWorkspaceDataAfterCancelAsync();
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Prepare Workspace: orchestration failed for workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => SetLevelError(jobContextId, 0, ex.Message));
                await ReloadWorkspaceDataAfterCancelAsync();
                throw;
            }
            finally
            {
                if (pipelined)
                    await RefreshAfterPipelinedRunAsync();
            }

            await PreparePushOnlyAsync(jobContextId, job, ct, syncedRepoIds, request.RestorePackages, onStopped);
        }
    }

    /// <summary>
    /// For a run whose rows nobody sees now. A run that got as far as an update or a push stored its own account, which the page
    /// shows as the same card when it is opened again.
    /// </summary>
    private void SayPrepareFailed(ConfirmedWork confirmed, ContextErrors reported, DateTime startedUtc, string? stopped) => ApplyAlso(() =>
    {
        if (IsShowing(confirmed.ContextId))
            return;

        if (OperationOutcomes.Get(WorkspaceId, confirmed.ContextId) is { } outcome && outcome.StartedUtc >= startedUtc)
        {
            PostOutcome(confirmed.ContextId, outcome, confirmed.NameOf);
            return;
        }

        var lines = reported.Levels.OrderBy(level => level.Key).Select(level => level.Key > 0 ? new CornerLine($"Level {level.Key}", level.Value) : new CornerLine(level.Value))
            .Concat(reported.Repositories.Select(error => new CornerLine(confirmed.NameOf(error.Key), error.Value)))
            .ToList();
        if (lines.Count == 0 && !string.IsNullOrWhiteSpace(stopped))
            lines.Add(new CornerLine(stopped));
        PostToCorner(confirmed, lines);
    });

    /// <summary>
    /// Warns that the branch was already there in some repositories and was checked out as it is. Returns false when
    /// every branch was created.
    /// </summary>
    private bool ShowBranchAlreadyExisted(string newBranchName, PrepareWorkspaceResult result)
    {
        if (BranchAlreadyExistedWarning.Describe(newBranchName, result.BranchAlreadyExisted) is not { } warning)
            return false;

        SafeInvoke(() => ToastService.ShowWarning(warning));
        return true;
    }

    /// <summary>
    /// Prepare Workspace with Push only: the standalone synchronized push after the branches exist. Update and Push never
    /// reaches here - it runs as the shared combined operation, including its approval for a normal push.
    /// <paramref name="restorePackages"/> is the dialog's Restore packages choice.
    /// </summary>
    private async Task PreparePushOnlyAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId jobContextId, BackgroundJobHandle job, CancellationToken ct, IReadOnlySet<int> syncedRepoIds, bool restorePackages, Action<string> onStopped)
    {
        // Phase 3: determine push plan and execute push. A local restore runs only when the dialog asked for one.
        job.ReportProgress("Preparing push...");
        IReadOnlySet<int> pushRepoIds;
        IReadOnlySet<string> requiredPackageIds;
        try
        {
            var plan = await BuildPushPlanAsync(jobContextId, "No repositories to push.", ct, progress: job.ToOperationProgress(), onStopped: onStopped);
            if (plan == null) return;
            (pushRepoIds, requiredPackageIds) = plan.Value;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Prepare Workspace: failed to get push plan for workspace {WorkspaceId}", WorkspaceId);
            SafeInvoke(() => SetLevelError(jobContextId, 0, ex.Message));
            throw;
        }

        try
        {
            await ExecutePushCoreAsync(jobContextId, job, ct, pushRepoIds, synchronizedPush: true, requiredPackageIds, syncedRepoIds, restorePackages: restorePackages);
        }
        catch (SynchronizedPushNotPossibleException ex)
        {
            Logger.LogError(ex, "Prepare Workspace: synchronized push not possible for workspace {WorkspaceId}", WorkspaceId);
            onStopped(ex.Message);
            SafeInvoke(() => SetLevelError(jobContextId, 0, ex.Message));
            return;
        }
    }

    private sealed record PrepareWorkspaceModalState
    {
        public bool IsVisible { get; init; }
        public string? WorkspaceName { get; init; }
        public IReadOnlyList<string> CommonBranchNames { get; init; } = Array.Empty<string>();
        public string DefaultDisplayText { get; init; } = "multiple";
    }
}
