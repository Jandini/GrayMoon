using GrayMoon.Application.Features;
using GrayMoon.App.Services.Policy;
using GrayMoon.App.Components.Modals;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Models;
using GrayMoon.App.Services;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// Merge confirmation dialog opened from the "merge" segment of the open-PR chip. Every piece of mergeability
/// data shown here (and the merge action itself) is fetched fresh from GitHub via WorkspacePullRequestService -
/// never derived from the polled/cached PR badge state - so GitHub remains the sole authority on whether and how
/// the merge can proceed. The initial open is split into a fast snapshot phase (title/branches/conflicts, seeded
/// from the polled PR badge state and then confirmed by an ETag-cheap GitHub call) and a background review-details
/// phase (reviews/checks/allowed methods), so the dialog renders progressively instead of behind one blocking spinner.
/// </summary>
public sealed partial class WorkspaceRepositories
{
    private MergePullRequestModalState _mergePrModal = new();
    private int _mergeReviewDetailsRequestId;

    /// <summary>The dialog on screen is still the one of this pull request. It is not after it was closed, or opened for another one.</summary>
    private bool IsMergeDialogOf(int repositoryId, int prNumber) =>
        !_disposed && _mergePrModal.IsVisible && _mergePrModal.RepositoryId == repositoryId && _mergePrModal.PrNumber == prNumber;

    /// <summary>A repository has the same id in every context, and the list can be open for another one by now.</summary>
    private bool IsDrillInOf(WorkspaceFeatureContextId contextId, int repositoryId) =>
        _bulkMergeModal.ContextId == contextId && _bulkMergeModal.DrillInRepositoryId == repositoryId;

    /// <summary>Why a pull request was not merged or closed: in its dialog, or in the message corner when that or the page is gone.</summary>
    private void ShowMergeFailure(ConfirmedWork confirmed, int repositoryId, int prNumber, string message)
    {
        if (_disposed || !IsMergeDialogOf(repositoryId, prNumber))
            PostToCorner(confirmed, [new CornerLine(confirmed.NameOf(repositoryId), message)]);
        else
            _mergePrModal = _mergePrModal with { IsMerging = false, ErrorMessage = message };
        if (!_disposed)
            StateHasChanged();
    }

    private ConfirmedWork ConfirmedInMergeDialog(string action, string failure) =>
        Confirmed($"{action}:{_mergePrModal.PrNumber}", failure, _mergePrModal.Details?.HeadRef, _mergePrModal.RepositoryId, _mergePrModal.RepositoryName);

    private async Task OpenMergeDialogAsync(WorkspaceRepositoryLink link)
    {
        var prInfo = GetPrInfoForRepository(link.RepositoryId);
        // A pull request that lives in the upstream repository is link-only: merging targets the cloned repository.
        if (prInfo is null or { IsInParentRepository: true })
            return;
        var prNumber = prInfo.Number;
        if (prNumber <= 0)
            return;

        var contextId = RequireSelectedContextId();
        _mergePrModal = new MergePullRequestModalState
        {
            IsVisible = true,
            ContextId = contextId,
            RepositoryId = link.RepositoryId,
            RepositoryName = link.Repository?.RepositoryName,
            PrNumber = prNumber,
            MergeBlockedReason = link.BlockedReason(RepositoryOperation.MergePullRequest, _isFeatureContext),
            // Already known from the polled PR badge state - link the header immediately and seed the Conflicts
            // row so it doesn't render blank while the (now ETag-cheap) snapshot call below confirms it.
            PrHtmlUrl = string.IsNullOrWhiteSpace(prInfo?.HtmlUrl) ? null : prInfo.HtmlUrl,
            Details = new PullRequestMergeDetails
            {
                Number = prNumber,
                HtmlUrl = prInfo?.HtmlUrl ?? string.Empty,
                ChangedFiles = prInfo?.ChangedFiles,
                Mergeable = prInfo?.Mergeable,
                MergeableState = prInfo?.MergeableState
            },
            IsLoading = true,
            IsLoadingReviewDetails = true
        };
        StateHasChanged();

        PullRequestMergeSnapshot? snapshot = null;
        try
        {
            snapshot = await ScopedExecutor.ExecuteAsync<WorkspacePullRequestService, PullRequestMergeSnapshot?>(
                svc => svc.GetMergeSnapshotAsync(WorkspaceId, link.RepositoryId, prNumber));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to load merge snapshot for repo {RepositoryId}, PR #{PrNumber}", link.RepositoryId, prNumber);
        }

        if (!IsMergeDialogOf(link.RepositoryId, prNumber))
            return;

        _mergePrModal = _mergePrModal with
        {
            IsLoading = false,
            Details = snapshot == null
                ? _mergePrModal.Details
                : _mergePrModal.Details! with
                {
                    Number = snapshot.Number,
                    Title = snapshot.Title,
                    HeadRef = snapshot.HeadRef,
                    BaseRef = snapshot.BaseRef,
                    HeadSha = snapshot.HeadSha,
                    HtmlUrl = snapshot.HtmlUrl,
                    ChangedFiles = snapshot.ChangedFiles,
                    Mergeable = snapshot.Mergeable,
                    MergeableState = snapshot.MergeableState
                },
            ErrorMessage = snapshot == null ? "Could not load pull request details from GitHub." : null
        };
        StateHasChanged();

        if (snapshot == null)
        {
            _mergePrModal = _mergePrModal with { IsLoadingReviewDetails = false };
            StateHasChanged();
            return;
        }

        await RefreshMergeDialogReviewDetailsAsync();
    }

    /// <summary>
    /// Re-runs only the review-details phase (reviews/checks/allowed methods/local-state) - the same
    /// background load that follows the snapshot when the dialog opens. Leaves title and branches
    /// untouched so a just-edited title is not overwritten. Pass <paramref name="showLoading"/> as
    /// false after a title save so the status rows stay visible while the refresh runs.
    /// </summary>
    private async Task RefreshMergeDialogReviewDetailsAsync(bool showLoading = true)
    {
        var repositoryId = _mergePrModal.RepositoryId;
        var prNumber = _mergePrModal.PrNumber;
        var headSha = _mergePrModal.Details?.HeadSha;
        var contextId = _mergePrModal.ContextId;
        if (repositoryId <= 0 || prNumber <= 0 || !_mergePrModal.IsVisible || _mergePrModal.IsMerging)
            return;

        var requestId = ++_mergeReviewDetailsRequestId;
        if (showLoading)
        {
            _mergePrModal = _mergePrModal with { IsLoadingReviewDetails = true, ErrorMessage = null };
            StateHasChanged();
        }

        PullRequestMergeReviewDetails? review = null;
        try
        {
            review = await ScopedExecutor.ExecuteAsync<WorkspacePullRequestService, PullRequestMergeReviewDetails?>(
                svc => svc.GetMergeReviewDetailsAsync(WorkspaceId, contextId, repositoryId, prNumber, headSha));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to load merge review details for repo {RepositoryId}, PR #{PrNumber}", repositoryId, prNumber);
        }

        if (!IsMergeDialogOf(repositoryId, prNumber) || requestId != _mergeReviewDetailsRequestId)
            return;

        _mergePrModal = _mergePrModal with
        {
            IsLoadingReviewDetails = false,
            Details = review == null || _mergePrModal.Details == null
                ? _mergePrModal.Details
                : _mergePrModal.Details with
                {
                    ApprovedCount = review.ApprovedCount,
                    ChangesRequestedCount = review.ChangesRequestedCount,
                    OutstandingReviewers = review.OutstandingReviewers,
                    ApprovedByUsers = review.ApprovedByUsers,
                    HasReviewerComments = review.HasReviewerComments,
                    Checks = review.Checks,
                    AllowedMergeMethods = review.AllowedMergeMethods,
                    DefaultMergeMethod = review.DefaultMergeMethod,
                    IsLocalStateKnown = review.Local.IsKnown,
                    HasUncommittedChanges = review.Local.UncommittedChangesCount > 0,
                    UncommittedChangesCount = review.Local.UncommittedChangesCount,
                    UnpushedCommitsCount = review.Local.UnpushedCommitsCount,
                    IncomingCommitsCount = review.Local.IncomingCommitsCount
                },
            ErrorMessage = review == null ? "Could not load review/check status from GitHub." : null
        };
        StateHasChanged();
    }

    private async Task HandleMergeDialogTitleChangedAsync(string title)
    {
        var repositoryId = _mergePrModal.RepositoryId;
        var prNumber = _mergePrModal.PrNumber;
        if (repositoryId <= 0 || prNumber <= 0 || !_mergePrModal.IsVisible || _mergePrModal.IsMerging)
            return;

        var confirmed = ConfirmedInMergeDialog("pull-request-title", $"The title of pull request #{prNumber} was not changed");
        MergeResult result;
        try
        {
            result = await ScopedExecutor.ExecuteAsync<IWorkspacePullRequestOperations, MergeResult>(
                svc => svc.UpdateTitleAsync(WorkspaceId, repositoryId, prNumber, title, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to update PR title for repo {RepositoryId}, PR #{PrNumber}", repositoryId, prNumber);
            result = new MergeResult(false, ex.Message);
        }

        if (!result.Success)
        {
            ShowMergeFailure(confirmed, repositoryId, prNumber, result.Message ?? "Could not update the pull request title on GitHub.");
            return;
        }

        if (_disposed || !IsMergeDialogOf(repositoryId, prNumber))
            return;

        if (_mergePrModal.Details != null)
        {
            _mergePrModal = _mergePrModal with
            {
                Details = _mergePrModal.Details with { Title = title },
                ErrorMessage = null
            };
            StateHasChanged();
        }

        await RefreshMergeDialogReviewDetailsAsync(showLoading: false);
    }

    private void CloseMergeModal()
    {
        _mergePrModal = _mergePrModal with { IsVisible = false };
        StateHasChanged();

        if (_bulkMergeModal.DrillInRepositoryId is int repositoryId)
        {
            _bulkMergeModal.DrillInRepositoryId = null;
            _ = RefreshBulkMergeRowAfterDrillInAsync(repositoryId);
        }
    }

    /// <summary>
    /// Local-state row's commits text, "unpushed only" case: keeps the dialog open, runs the same push flow as the
    /// grid's CommitsBadge (dependency-aware push, default-branch warning included) for this one repository, then
    /// refreshes the dialog's own details once the underlying page job finishes.
    /// </summary>
    private Task HandleMergeDialogPushRequestedAsync()
    {
        var repositoryId = _mergePrModal.RepositoryId;
        var branchName = _mergePrModal.Details?.HeadRef;
        if (repositoryId <= 0)
            return Task.CompletedTask;
        return RunMergeDialogLocalActionAsync(() => OnPushBadgeClickAsync(repositoryId, branchName));
    }

    /// <summary>
    /// Local-state row's commits text when incoming commits exist (pull-only or pull+push sync): keeps the dialog
    /// open, runs the same commit-sync flow as the grid's CommitsBadge for this one repository, then refreshes the
    /// dialog's own details once the underlying page job finishes.
    /// </summary>
    private Task HandleMergeDialogPullRequestedAsync()
    {
        var repositoryId = _mergePrModal.RepositoryId;
        if (repositoryId <= 0)
            return Task.CompletedTask;
        return RunMergeDialogLocalActionAsync(() =>
        {
            OnPullBadgeClickAsync(repositoryId);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Runs a push/pull action that is itself implemented as a page-level background job (StartPageJob/JobService).
    /// The dialog stays mounted and visible the whole time - MergePullRequestModal drops its own z-index below
    /// BackgroundJobOverlay's LoadingOverlay while IsSyncingLocalState, so that overlay visually covers the dialog
    /// instead of the dialog itself disappearing and reappearing. Details refresh in place once the job finishes.
    /// </summary>
    private async Task RunMergeDialogLocalActionAsync(Func<Task> action)
    {
        if (_mergePrModal.IsSyncingLocalState)
            return;

        var repositoryId = _mergePrModal.RepositoryId;
        var prNumber = _mergePrModal.PrNumber;

        _mergePrModal = _mergePrModal with { IsSyncingLocalState = true };
        StateHasChanged();

        try
        {
            await action();
            await WaitForPageJobToFinishAsync();
        }
        finally
        {
            if (IsMergeDialogOf(repositoryId, prNumber))
                await RefreshMergeDialogDetailsAsync(repositoryId, prNumber);
        }
    }

    /// <summary>
    /// Waits for the page job (StartPageJob/JobService, keyed by PageJobKey) to reach a terminal state. The push/
    /// commit-sync handlers this feeds from start their job synchronously before their triggering method returns,
    /// so by the time this is called the job (if any) already exists and is Running.
    /// </summary>
    private Task WaitForPageJobToFinishAsync()
    {
        var tcs = new TaskCompletionSource();

        void OnChanged()
        {
            var job = JobService.GetJob(PageJobKey);
            if (job == null || job.State != BackgroundJobState.Running)
                tcs.TrySetResult();
        }

        JobService.Changed += OnChanged;
        OnChanged();

        return tcs.Task.ContinueWith(_ => JobService.Changed -= OnChanged, TaskScheduler.Default);
    }

    /// <summary>
    /// Called from the background PR polling loop (WorkspaceRepositories.PrPolling.cs) on every tick so an open
    /// merge dialog's checks/reviews/mergeability - e.g. "2 checks still running" - stay in step with the same
    /// GitHub state that just updated the row's PR badge, instead of going stale the moment the dialog opens.
    /// Skipped while the dialog is closed, loading its first fetch, mid-merge, or mid local sync so this never
    /// races those other in-flight updates to the same state.
    /// </summary>
    private Task RefreshOpenMergeDialogIfDueAsync()
    {
        if (_disposed || !_mergePrModal.IsVisible || _mergePrModal.IsLoading || _mergePrModal.IsLoadingReviewDetails || _mergePrModal.IsMerging || _mergePrModal.IsSyncingLocalState)
            return Task.CompletedTask;

        return RefreshMergeDialogDetailsAsync(_mergePrModal.RepositoryId, _mergePrModal.PrNumber);
    }

    /// <summary>Re-fetches merge details in place after a push/pull triggered from within the (still-open) dialog completes.</summary>
    private async Task RefreshMergeDialogDetailsAsync(int repositoryId, int prNumber)
    {
        PullRequestMergeDetails? details = null;
        var contextId = _mergePrModal.ContextId;
        try
        {
            details = await ScopedExecutor.ExecuteAsync<WorkspacePullRequestService, PullRequestMergeDetails?>(
                svc => svc.GetMergeDetailsAsync(WorkspaceId, contextId, repositoryId, prNumber));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to refresh merge details after local sync action for repo {RepositoryId}, PR #{PrNumber}", repositoryId, prNumber);
        }

        // If the user closed the dialog mid-sync, IsVisible is already false - leave it closed rather than
        // reopening it once the background job finishes.
        if (!IsMergeDialogOf(repositoryId, prNumber))
            return;

        _mergePrModal = _mergePrModal with
        {
            IsSyncingLocalState = false,
            Details = details ?? _mergePrModal.Details,
            ErrorMessage = details == null ? _mergePrModal.ErrorMessage : null
        };
        StateHasChanged();
    }

    /// <summary>
    /// Entry point for the modal's merge button. When the button is rendering as the orange "proceed with caution"
    /// warning (<see cref="PullRequestMergeDetails.HasMergeWarning"/> - uncommitted changes and/or unpushed/incoming
    /// commits in the local clone), interrupts with a confirm dialog that names the specific reason(s) before
    /// continuing on to <see cref="HandleMergeRequestedAsync"/> (which may itself confirm return-to-default), since
    /// that local state would otherwise silently not be reflected in the merge. Proceeds straight through when
    /// there's no warning.
    /// </summary>
    private Task HandleMergeButtonClickedAsync(MergePullRequestChoice choice)
    {
        var details = _mergePrModal.Details;
        if (details == null || _mergePrModal.IsMerging)
            return Task.CompletedTask;

        if (!details.HasMergeWarning)
            return HandleMergeRequestedAsync(choice);

        ShowConfirm(
            $"This branch has {BuildMergeWarningReason(details)}, which will not be reflected in the merge.\nMerge anyway?",
            () => HandleMergeRequestedAsync(choice),
            "Merge anyway");
        return Task.CompletedTask;
    }

    /// <summary>Human-readable list of why the local-state row is flagged, e.g. "2 uncommitted changes and 1 unpushed commit".</summary>
    private static string BuildMergeWarningReason(PullRequestMergeDetails details)
    {
        var parts = new List<string>();
        if (details.UncommittedChangesCount > 0)
            parts.Add($"{details.UncommittedChangesCount} uncommitted change{(details.UncommittedChangesCount == 1 ? "" : "s")}");
        if (details.UnpushedCommitsCount > 0)
            parts.Add($"{details.UnpushedCommitsCount} unpushed commit{(details.UnpushedCommitsCount == 1 ? "" : "s")}");
        if (details.IncomingCommitsCount > 0)
            parts.Add($"{details.IncomingCommitsCount} incoming commit{(details.IncomingCommitsCount == 1 ? "" : "s")}");

        if (parts.Count == 0)
            return "unsynced local work";
        if (parts.Count == 1)
            return parts[0];
        return string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
    }

    private Task HandleClosePullRequestClickedAsync()
    {
        if (_mergePrModal.IsMerging)
            return Task.CompletedTask;

        var prNumber = _mergePrModal.PrNumber;
        ShowConfirm(
            $"Close pull request #{prNumber} without merging?",
            ExecuteClosePullRequestAsync,
            "Close pull request");
        return Task.CompletedTask;
    }

    private async Task ExecuteClosePullRequestAsync()
    {
        var repositoryId = _mergePrModal.RepositoryId;
        var prNumber = _mergePrModal.PrNumber;
        if (repositoryId <= 0 || prNumber <= 0 || _mergePrModal.IsMerging || IsJobRunning)
            return;

        var jobContextId = RequireSelectedContextId();
        var confirmed = ConfirmedInMergeDialog("pull-request-close", $"Pull request #{prNumber} was not closed");
        _mergePrModal = _mergePrModal with { IsMerging = true, ErrorMessage = null };
        StateHasChanged();

        MergeResult result;
        try
        {
            result = await ScopedExecutor.ExecuteAsync<IWorkspacePullRequestOperations, MergeResult>(
                svc => svc.CloseAsync(WorkspaceId, repositoryId, prNumber, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Close PR failed for repo {RepositoryId}, PR #{PrNumber}", repositoryId, prNumber);
            result = new MergeResult(false, ex.Message);
        }

        if (!result.Success)
        {
            ShowMergeFailure(confirmed, repositoryId, prNumber, result.Message ?? "The pull request could not be closed.");
            return;
        }

        if (_disposed)
            return;

        if (IsMergeDialogOf(repositoryId, prNumber))
            _mergePrModal = new MergePullRequestModalState();
        ClearRepositoryError(jobContextId, repositoryId);
        ToastService.Show($"Closed pull request #{prNumber}.");
        if (IsDrillInOf(jobContextId, repositoryId))
        {
            ReflectBulkMergeDrillInResult(repositoryId, BulkMergeRowStatus.Skipped);
            _bulkMergeModal.DrillInRepositoryId = null;
        }
        StateHasChanged();

        await RefreshFromSync();
    }

    private Task HandleMergeRequestedAsync(MergePullRequestChoice choice)
    {
        var returnToDefault = !_isFeatureContext && choice.ReturnToDefault;
        if (returnToDefault)
        {
            var prNumber = _mergePrModal.PrNumber;
            ShowConfirm(
                $"Merge pull request #{prNumber} and then sync to the default branch?\n\nThis will checkout the default branch, remove the current branch locally, and pull the latest.",
                () => ExecuteMergeAsync(choice.Method, returnToDefault: true),
                "Merge");
            return Task.CompletedTask;
        }

        return ExecuteMergeAsync(choice.Method, returnToDefault: false);
    }

    /// <summary>
    /// Runs the merge (and optional return-to-default) as a single page job so the standard full-page LoadingOverlay
    /// covers both steps back-to-back without ever hiding and reappearing in between - the modal itself stays
    /// mounted throughout (see IsMerging's z-index handling in MergePullRequestModal) rather than closing the
    /// instant the merge call returns. "Merged 1 of 1 pull requests…" is written for a single PR today but keeps
    /// the same completed/total shape a future multi-PR merge would report incrementally through job.ReportProgress.
    /// </summary>
    private Task ExecuteMergeAsync(MergeMethod method, bool returnToDefault)
    {
        var repositoryId = _mergePrModal.RepositoryId;
        var prNumber = _mergePrModal.PrNumber;
        var headSha = _mergePrModal.Details?.HeadSha;
        if (repositoryId <= 0 || prNumber <= 0 || _mergePrModal.IsMerging || IsJobRunning)
            return Task.CompletedTask;

        var confirmed = ConfirmedInMergeDialog("pull-request-merge", $"Pull request #{prNumber} was not merged");
        var confirmedReturn = ConfirmedReturn(repositoryId, _mergePrModal.RepositoryName, _mergePrModal.Details?.HeadRef);
        var isMerged = false;
        _mergePrModal = _mergePrModal with { IsMerging = true, ErrorMessage = null };
        StateHasChanged();

        var jobContextId = RequireSelectedContextId();
        StartPageJob("Merging pull requests…", jobContextId, async (job, ct) =>
        {
            try
            {
                MergeResult result;
                try
                {
                    result = await ScopedExecutor.ExecuteAsync<IWorkspacePullRequestOperations, MergeResult>(
                        svc => svc.MergeAsync(WorkspaceId, repositoryId, prNumber, method, headSha, ct, jobContextId));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogError(ex, "Merge PR failed for repo {RepositoryId}, PR #{PrNumber}", repositoryId, prNumber);
                    result = new MergeResult(false, ex.Message);
                }

                if (!result.Success)
                {
                    ApplyAlso(() => ShowMergeFailure(confirmed, repositoryId, prNumber, result.Message ?? "The merge could not be completed."));
                    return;
                }

                isMerged = true;
                job.ReportProgress("Merged 1 of 1 pull requests…");
                SafeInvoke(() =>
                {
                    if (IsMergeDialogOf(repositoryId, prNumber))
                        _mergePrModal = new MergePullRequestModalState();
                    ClearRepositoryError(jobContextId, repositoryId);
                    ToastService.Show($"Merged pull request #{prNumber}.");
                    if (IsDrillInOf(jobContextId, repositoryId))
                    {
                        ReflectBulkMergeDrillInResult(repositoryId, BulkMergeRowStatus.Merged);
                        if (!returnToDefault)
                            _bulkMergeModal.DrillInRepositoryId = null;
                    }
                    StateHasChanged();
                });

                if (returnToDefault)
                {
                    SafeInvoke(() =>
                    {
                        if (IsDrillInOf(jobContextId, repositoryId))
                            ReflectBulkMergeDrillInResult(repositoryId, BulkMergeRowStatus.ReturningToDefault);
                    });

                    var syncResult = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, UnattendedReturnToDefaultResult>(
                        svc => svc.ReturnToDefaultAsync(WorkspaceId, jobContextId, [repositoryId], job.ToOperationProgress(), ct));

                    if (!syncResult.Completed && syncResult.AbortReason != null)
                        SayFailed(confirmedReturn, repositoryId, syncResult.AbortReason);
                    else
                        SayWarnings(confirmedReturn, ReturnedWithWarnings, syncResult.Warnings, repositoryId: repositoryId);
                    SafeInvoke(() =>
                    {
                        var isBulkMergeDrillIn = IsDrillInOf(jobContextId, repositoryId);
                        if (!syncResult.Completed && syncResult.AbortReason != null)
                        {
                            if (isBulkMergeDrillIn)
                                ReflectBulkMergeDrillInResult(repositoryId, BulkMergeRowStatus.ReturnFailed, syncResult.AbortReason);
                        }
                        else if (isBulkMergeDrillIn && syncResult.Completed)
                        {
                            ReflectBulkMergeDrillInResult(repositoryId, BulkMergeRowStatus.ReturnedToDefault);
                        }

                        // Without a warning, name a repository that was left out.
                        if (syncResult is { Completed: true, Warnings.Count: 0 } && RepositorySkipSummary.Describe(syncResult.Skipped) is { } returnSkipped)
                            ToastService.Show(returnSkipped);

                        if (isBulkMergeDrillIn)
                            _bulkMergeModal.DrillInRepositoryId = null;
                    });
                }

                await InvokeAsync(async () =>
                {
                    if (_disposed) return;
                    await RefreshFromSync();
                });
            }
            catch (OperationCanceledException)
            {
                // The merge call itself has no cancellation checkpoint until it completes - cancelling here only
                // ever interrupts the optional return-to-default step, never a half-completed merge.
                SafeInvoke(() =>
                {
                    if (IsMergeDialogOf(repositoryId, prNumber))
                        _mergePrModal = _mergePrModal with { IsMerging = false };
                    StateHasChanged();
                });
                throw;
            }
        }, new PageJobOptions
        {
            NeedsWorker = false,
            RefreshOnSuccess = false,
            CancelToast = "Merge cancelled.",
            OnNotRun = () =>
            {
                if (IsMergeDialogOf(repositoryId, prNumber))
                    _mergePrModal = _mergePrModal with { IsMerging = false };
                StateHasChanged();
            },
            OnError = ex =>
            {
                Logger.LogError(ex, "Merge pull request job failed for repo {RepositoryId}, PR #{PrNumber}", repositoryId, prNumber);
                // The merge reports its own failure; what is left is the return after it.
                if (isMerged && returnToDefault)
                    SayFailed(confirmedReturn, repositoryId, ex.Message);
            }
        });

        return Task.CompletedTask;
    }

    private sealed record MergePullRequestModalState
    {
        public bool IsVisible { get; init; }
        /// <summary>The context whose checkout the dialog describes.</summary>
        public WorkspaceFeatureContextId ContextId { get; init; }
        public int RepositoryId { get; init; }
        public string? RepositoryName { get; init; }
        public int PrNumber { get; init; }
        /// <summary>PR HTML URL known immediately from the polled PR badge state, before Details.HtmlUrl loads.</summary>
        public string? PrHtmlUrl { get; init; }
        public bool IsLoading { get; init; }
        /// <summary>True while the background review-details phase (reviews/checks/allowed methods/local-state) is in flight. The snapshot phase (title/branches/conflicts) has already completed by then, so the dialog stays visible - only the Review/Checks/local-state rows and the merge button show a loading state.</summary>
        public bool IsLoadingReviewDetails { get; init; }
        public bool IsMerging { get; init; }
        /// <summary>True while a push/pull triggered from the local-state row's commits text is running.</summary>
        public bool IsSyncingLocalState { get; init; }
        public PullRequestMergeDetails? Details { get; init; }
        public string? ErrorMessage { get; init; }
        /// <summary>The policy message when this repository's pull request may not be merged (a read only repository), else null. The dialog stays open for inspection with its merge action disabled.</summary>
        public string? MergeBlockedReason { get; init; }
    }
}
