using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Abstractions.Exceptions;
using GrayMoon.App.Models;
using GrayMoon.App.Services;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private PushWithDependenciesModalState _pushWithDependenciesModal = new();

    /// <summary>
    /// Push button click. The plan (archived check, effective version check with one GitVersion run per repository on its
    /// branch point, registry lookups, selection, dependency info) is built inside the page job, so the loading overlay
    /// shows each step and the Worker's output from the click on, and Abort stops it. Without a dialog the same job goes
    /// on into the push; when the synchronized-push dialog is needed the job ends and the dialog opens with the plan, and
    /// Proceed starts the push job without building the plan again.
    /// </summary>
    private async Task OnPushClickAsync()
    {
        if (workspace == null || !HasRepositories || IsJobRunning)
            return;
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        var clicked = ShownContext;
        var jobContextId = RequireSelectedContextId();
        var dependencyAware = PushClickRouter.ForCapabilities(_capabilities) != PushClickRoute.StartDirect;
        IReadOnlySet<int> repoIdsThatNeedPush;
        try
        {
            var allLinks = await GetAllLinksForOperationAsync(clicked);
            if (!IsStillShown(clicked))
                return;
            repoIdsThatNeedPush = allLinks
                .Where(wr => Allows(wr, RepositoryOperation.Push) && (wr.OutgoingCommits ?? 0) > 0)
                .Select(wr => wr.RepositoryId)
                .ToHashSet();
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error loading repositories for push in workspace {WorkspaceId}", WorkspaceId);
            if (!IsStillShown(clicked))
                return;
            SetLevelError(jobContextId, 0, ex.Message);
            StateHasChanged();
            return;
        }

        StartStructuralJob(GrayMoon.App.Services.Application.WorkspacePushOperations.CheckingVersionsMessage, jobContextId, async (job, ct) =>
        {
            PreparedPush? prepared;
            try
            {
                prepared = await PreparePushAsync(jobContextId, dependencyAware, repoIdsThatNeedPush, job, ct);
            }
            catch (OperationCanceledException)
            {
                SafeInvoke(() => ToastService.Show("Push cancelled."));
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error getting push plan for workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => SetLevelError(jobContextId, 0, ex.Message));
                throw;
            }

            if (prepared is null)
                return;

            if (prepared.ShowDependencyDialog)
            {
                SafeInvoke(() =>
                {
                    if (!IsStillShown(clicked, ContextLeftAfterReadMessage))
                        return;
                    _pushWithDependenciesModal = _pushWithDependenciesModal with
                    {
                        IsVisible = true,
                        Info = prepared.DependencyInfo,
                        RepoIdsToPush = prepared.RepositoryIds,
                        RepoId = 0,
                        RepoName = null
                    };
                    StateHasChanged();
                });
                return;
            }

            await RunPushInJobAsync(jobContextId, job, ct, prepared.RepositoryIds, synchronizedPush: false, prepared.RequiredPackageIds);
        });
    }

    /// <summary>What <see cref="PreparePushAsync"/> decided: push these repositories now, or open the dependency dialog for them.</summary>
    private sealed record PreparedPush(
        IReadOnlySet<int> RepositoryIds,
        IReadOnlySet<string> RequiredPackageIds,
        bool ShowDependencyDialog,
        PushDependencyInfoForRepo? DependencyInfo);

    /// <summary>
    /// Builds the push plan inside a job, in scopes of its own, reporting each step to the overlay. Returns null when there
    /// is nothing to push or the plan stopped; the reason has then been shown as a toast.
    /// </summary>
    private async Task<PreparedPush?> PreparePushAsync(
        GrayMoon.Application.Features.WorkspaceFeatureContextId jobContextId,
        bool dependencyAware,
        IReadOnlySet<int> repoIdsThatNeedPush,
        BackgroundJobHandle job,
        CancellationToken ct)
    {
        var plan = await ScopedExecutor.ExecuteAsync<IWorkspacePushOperations, WorkspacePushPlan>(svc =>
            svc.GetPlanAsync(WorkspaceId, jobContextId, maxLevel: null, ct, job.ToOperationProgress()));
        if (plan.StopMessage is { } stopMessage)
        {
            SafeInvoke(() => ToastService.ShowError(stopMessage));
            return null;
        }

        if (!plan.HasUnpushed || plan.RepositoryIds.Count == 0)
        {
            SafeInvoke(() => ToastService.Show(NothingToPushMessage(plan.NoWork.Count)));
            return null;
        }

        if (!dependencyAware)
            return new PreparedPush(plan.RepositoryIds, plan.RequiredPackageIds, ShowDependencyDialog: false, DependencyInfo: null);

        var depInfo = await ScopedExecutor.ExecuteAsync<WorkspaceDependencyService, PushDependencyInfoForRepo?>(svc =>
            svc.GetPushDependencyInfoForRepoSetAsync(WorkspaceId, jobContextId.Value, plan.RepositoryIds, ct));
        var route = PushClickRouter.ForDependencies(
            dependencyInfoLoaded: depInfo != null,
            hasNoDependencies: depInfo != null
                && depInfo.PayloadForRepo.RequiredPackages.Count == 0 && depInfo.DependencyRepoIds.Count == 0,
            anyDependencyNeedsPush: WorkspaceDependencyService.ShouldShowSynchronizedPushModal(depInfo, repoIdsThatNeedPush));
        if (route == PushClickRoute.LoadFailed)
        {
            SafeInvoke(() => ToastService.ShowError("Could not load push plan. Try again."));
            return null;
        }

        // Without the dialog the push uses the dependency info's required packages, as Proceed from the dialog does.
        return new PreparedPush(
            plan.RepositoryIds,
            RequiredPackageIdsOf(depInfo!),
            ShowDependencyDialog: route == PushClickRoute.ShowDependencyModal,
            depInfo);
    }

    /// <summary>
    /// The brief toast when nothing is pushed. Repositories without an upstream that need no push ("no work": no commits,
    /// and their packages are reused or nobody needs them) are counted, not listed; each one's sentence is in the log.
    /// </summary>
    internal static string NothingToPushMessage(int noWorkCount) => noWorkCount switch
    {
        0 => "No repositories to push.",
        1 => "No repositories to push. 1 branch without an upstream has no commits and needs no push.",
        _ => $"No repositories to push. {noWorkCount} branches without an upstream have no commits and need no push.",
    };

    private static IReadOnlySet<string> RequiredPackageIdsOf(PushDependencyInfoForRepo info) =>
        info.PayloadForRepo.RequiredPackages
            .Select(r => r.PackageId?.Trim())
            .Where(id => !string.IsNullOrEmpty(id))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>When user clicks the not-upstreamed badge: check dependencies. Show modal only if at least one dependency repo needs push; otherwise push directly.</summary>
    private async Task OnPushBadgeClickAsync(int repositoryId, string? branchName)
    {
        if (workspace == null || IsJobRunning)
            return;
        if (WorkerNotice.RefuseIfUnavailable())
            return;
        if (!IsRepoAllowed(repositoryId, RepositoryOperation.Push))
        {
            ToastService.Show(TryGetLink(repositoryId) is { IsOnTag: false, Repository.Archived: true }
                ? RepositoryOperationPolicy.ArchivedMessage
                : TagBlockedActionMessage);
            return;
        }

        var repo = TryGetLink(repositoryId);
        if (repo != null && GrayMoon.App.Services.Policy.UnpublishedBranchRules.HasNoUpstreamAndNoCommits(repo.BranchHasUpstream, repo.OutgoingCommits))
        {
            ShowConfirm(
                UpstreamOnlyPushMessage(repo.Repository?.RepositoryName ?? $"repo {repositoryId}", branchName),
                () => PushBadgeClickConfirmedAsync(repositoryId, branchName),
                "Set upstream");
            return;
        }

        await PushBadgeClickConfirmedAsync(repositoryId, branchName);
    }

    /// <summary>Confirmation for the gray cloud badge: the branch has no commits, so the push only sets its upstream.</summary>
    internal static string UpstreamOnlyPushMessage(string repositoryName, string? branchName) =>
        string.IsNullOrWhiteSpace(branchName)
            ? $"No commits were made in {repositoryName}. Push the branch anyway to set its upstream?"
            : $"No commits were made on {branchName} in {repositoryName}. Push the branch anyway to set its upstream?";

    private async Task PushBadgeClickConfirmedAsync(int repositoryId, string? branchName)
    {
        var repo = TryGetLink(repositoryId);
        if (repo != null
            && !string.IsNullOrWhiteSpace(repo.DefaultBranchName)
            && string.Equals(repo.BranchName, repo.DefaultBranchName, StringComparison.Ordinal))
        {
            var repoName = repo.Repository?.RepositoryName ?? $"repo {repositoryId}";
            ShowDefaultBranchWarning(
                "The following repository is on its default branch. Pushing will commit directly to the default (protected) branch.",
                new[] { new DefaultBranchWarningItem(repoName, repo.DefaultBranchName!) },
                () => PushBadgeClickCoreAsync(repositoryId, branchName));
            return;
        }

        await PushBadgeClickCoreAsync(repositoryId, branchName);
    }

    private async Task PushBadgeClickCoreAsync(int repositoryId, string? branchName)
    {
        try
        {
            // The context the badge was clicked in, not the one selected when the links have loaded.
            var clicked = ShownContext;
            var contextId = RequireSelectedContextId();
            var allLinks = await GetAllLinksForOperationAsync(clicked);
            if (!IsStillShown(clicked))
                return;
            var repoIdsThatNeedPush = allLinks
                .Where(wr => Allows(wr, RepositoryOperation.Push) && (wr.OutgoingCommits ?? 0) > 0)
                .Select(wr => wr.RepositoryId)
                .ToHashSet();
            if (_capabilities is null || !_capabilities.UsesDependencyAwarePush)
            {
                await PushSingleRepositoryWithUpstreamAsync(repositoryId, branchName);
                return;
            }

            var depInfo = await WorkspaceDependencyService.GetPushDependencyInfoForRepoAsync(
                WorkspaceId,
                contextId.Value,
                repositoryId,
                CancellationToken.None);
            if (!IsStillShown(clicked))
                return;

            if (depInfo == null || !WorkspaceDependencyService.ShouldShowSynchronizedPushModal(depInfo, repoIdsThatNeedPush))
            {
                await PushSingleRepositoryWithUpstreamAsync(repositoryId, branchName);
                return;
            }

            var repoName = TryGetLink(repositoryId)?.Repository?.RepositoryName;
            _pushWithDependenciesModal = _pushWithDependenciesModal with
            {
                IsVisible = true,
                Info = depInfo,
                RepoIdsToPush = null,
                RepoId = repositoryId,
                BranchName = branchName,
                RepoName = repoName
            };
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error getting push dependency info for repository {RepositoryId}", repositoryId);
            ToastService.ShowError("Could not load dependency info. Try again.");
        }
    }

    private void ClosePushWithDependenciesModal()
    {
        _pushWithDependenciesModal = _pushWithDependenciesModal with { IsVisible = false, Info = null, RepoIdsToPush = null };
    }

    /// <summary>Proceed from PushWithDependencies modal: synchronized push = sync registries then level-order push with wait; otherwise push all repos in parallel (MaxParallelOperations).</summary>
    private Task OnPushWithDependenciesProceedAsync(bool synchronizedPush)
    {
        if (_pushWithDependenciesModal.Info == null || workspace == null)
            return Task.CompletedTask;

        var repoIds = _pushWithDependenciesModal.RepoIdsToPush != null
            ? _pushWithDependenciesModal.RepoIdsToPush
            : _pushWithDependenciesModal.Info.DependencyRepoIds.Concat(new[] { _pushWithDependenciesModal.RepoId }).ToHashSet();
        var requiredPackageIds = RequiredPackageIdsOf(_pushWithDependenciesModal.Info);
        ClosePushWithDependenciesModal();

        StartPushJob(repoIds, synchronizedPush, requiredPackageIds);
        return Task.CompletedTask;
    }

    /// <summary>Starts the page push job. Shared by the dependency modal flow and the Basic (non-dependency-aware) Push click, which has no modal state.</summary>
    private void StartPushJob(IReadOnlySet<int> repoIds, bool synchronizedPush, IReadOnlySet<string> requiredPackageIds)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        var jobContextId = RequireSelectedContextId();
        StartStructuralJob("Preparing push...", jobContextId, (job, ct) =>
            RunPushInJobAsync(jobContextId, job, ct, repoIds, synchronizedPush, requiredPackageIds));
    }

    /// <summary>The push itself, inside a running page job. A synchronized push that is not possible asks whether to continue with a normal push.</summary>
    private async Task RunPushInJobAsync(
        GrayMoon.Application.Features.WorkspaceFeatureContextId jobContextId,
        BackgroundJobHandle job,
        CancellationToken ct,
        IReadOnlySet<int> repoIds,
        bool synchronizedPush,
        IReadOnlySet<string> requiredPackageIds)
    {
        try
        {
            await ExecutePushCoreAsync(jobContextId, job, ct, repoIds, synchronizedPush, requiredPackageIds);
        }
        catch (SynchronizedPushNotPossibleException ex)
        {
            // Job completes normally; user confirms to start a new push job without synchronized mode.
            await ShowConfirmForAsync(
                jobContextId,
                $"Synchronized push could not be completed because {ex.MissingPackagesCount} required package mappings are missing. Check NuGet connector configuration and token, then retry. Continue with normal push?",
                () =>
                {
                    if (WorkerNotice.RefuseIfUnavailable())
                        return Task.CompletedTask;
                    StartStructuralJob("Preparing push...", jobContextId, (j, c) =>
                        ExecutePushCoreAsync(jobContextId, j, c, repoIds, synchronizedPush: false, requiredPackageIds));
                    return Task.CompletedTask;
                },
                confirmButtonText: "Continue");
        }
    }

    private async Task<(IReadOnlySet<int> PushRepoIds, IReadOnlySet<string> RequiredPackageIds)?> BuildPushPlanAsync(
        GrayMoon.Application.Features.WorkspaceFeatureContextId jobContextId, string emptyMessage, CancellationToken ct, int? maxLevel = null, IProgress<OperationProgress>? progress = null, Action<string>? onStopped = null)
    {
        await using var planScope = ServiceScopeFactory.CreateAsyncScope();
        var planOps = planScope.ServiceProvider.GetRequiredService<IWorkspacePushOperations>();
        var plan = await planOps.GetPlanAsync(WorkspaceId, jobContextId, maxLevel, ct, progress);
        if (plan.StopMessage is { } stopMessage)
        {
            SafeInvoke(() => ToastService.ShowError(stopMessage));
            onStopped?.Invoke(stopMessage);
            return null;
        }

        if (!plan.HasUnpushed || plan.RepositoryIds.Count == 0)
        {
            SafeInvoke(() => ToastService.Show(emptyMessage));
            return null;
        }
        return (plan.RepositoryIds, plan.RequiredPackageIds);
    }

    /// <summary>Tells the user which repositories a bulk action left out (read-only, on a tag). Information only.</summary>
    private void ShowSkippedRepositories(IReadOnlyList<RepositorySkip> skipped)
    {
        if (RepositorySkipSummary.Describe(skipped) is { } message)
            SafeInvoke(() => ToastService.Show(message));
    }

    private async Task ExecutePushCoreAsync(
        GrayMoon.Application.Features.WorkspaceFeatureContextId jobContextId,
        BackgroundJobHandle job,
        CancellationToken ct,
        IReadOnlySet<int> repoIds,
        bool synchronizedPush,
        IReadOnlySet<string> requiredPackageIds,
        IReadOnlySet<int>? syncedRepoIds = null,
        string? runId = null,
        bool restorePackages = true)
    {
        try
        {
            var result = await ScopedExecutor.ExecuteAsync<IWorkspacePushOperations, OperationResult>(svc =>
                svc.PushAsync(
                    WorkspaceId, jobContextId,
                    repoIds,
                    synchronizedPush,
                    requiredPackageIds,
                    job.ToOperationProgress(),
                    syncedRepoIds: syncedRepoIds,
                    cancellationToken: ct,
                    runId: runId,
                    restorePackages: restorePackages));
            ApplyPushResult(jobContextId, repoIds, result);
            if (result.Success && !result.HasWarnings)
                ShowSkippedRepositories(result.Skipped);
        }
        catch (OperationCanceledException)
        {
            SafeInvoke(() => ToastService.Show("Push cancelled."));
            throw;
        }
        catch (SynchronizedPushNotPossibleException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Push failed for workspace {WorkspaceId}", WorkspaceId);
            SafeInvoke(() => SetLevelError(jobContextId, 0, ex.Message));
            throw;
        }
        finally
        {
            _pendingRefreshAfterJob = false;
            await InvokeAsync(async () =>
            {
                if (_disposed) return;
                await RefreshFromSync();
            });
        }
    }

    private void ApplyPushResult(WorkspaceFeatureContextId jobContextId, IReadOnlySet<int> repoIds, OperationResult result)
    {
        SafeInvoke(() =>
        {
            ApplyRepositoryErrors(jobContextId, result.RepoErrors);
            ApplyLevelErrors(jobContextId, result.LevelErrors);

            // A LevelError can abort a level before every repo in it is attempted, leaving some
            // repoIds with no per-repo verdict at all - only clear when RepoErrors is a complete
            // per-repo account of this run (i.e. no level was aborted without attribution).
            if (result.LevelErrors is not { Count: > 0 })
            {
                var failedRepoIds = result.RepoErrors?.Keys;
                ClearRepositoryErrorsFor(jobContextId, failedRepoIds is null ? repoIds : repoIds.Where(id => !failedRepoIds.Contains(id)));
            }

            // Done with a warning: the push landed, a package restore after it failed. The repository rows above
            // carry the reason; the toast says the push itself finished.
            if (result.HasWarnings)
                ToastService.ShowWarning(result.WarningSummary ?? "Push finished with warnings.");

            if (result.RepoErrors is { Count: > 0 } || result.LevelErrors is { Count: > 0 })
                return;
            if (!result.Success && !string.IsNullOrWhiteSpace(result.Error))
                SetLevelError(jobContextId, 0, result.Error);
        });
    }

    /// <summary>Push with upstream for a single repository (e.g. when user clicks the not-upstreamed badge). Uses the page overlay.</summary>
    private Task PushSingleRepositoryWithUpstreamAsync(int repositoryId, string? branchName)
    {
        if (workspace == null || IsJobRunning)
            return Task.CompletedTask;

        var jobContextId = RequireSelectedContextId();
        StartPageJob("Setting upstream...", jobContextId, async (job, ct) =>
        {
            var result = await ScopedExecutor.ExecuteAsync<IWorkspacePushOperations, OperationResult>(
                svc => svc.PushSingleAsync(WorkspaceId, jobContextId, repositoryId, branchName, job.ToOperationProgress(), ct));

            if (result.Success)
            {
                SafeInvoke(() => ClearRepositoryError(jobContextId, repositoryId));
                await InvokeAsync(async () => { if (_disposed) return; await RefreshFromSync(); });
            }
            else
                SafeInvoke(() => SetRepositoryError(jobContextId, repositoryId, result.Error ?? "Push failed."));
        }, new PageJobOptions
        {
            RefreshOnSuccess = false,
            CancelToast = "Push cancelled.",
            OnError = ex =>
            {
                Logger.LogError(ex, "Push with upstream failed for repository {RepositoryId}", repositoryId);
                SafeInvoke(() => SetRepositoryError(jobContextId, repositoryId, ex.Message));
            }
        });

        return Task.CompletedTask;
    }

    private async Task RestorePackagesAsync()
    {
        if (workspace == null || IsJobRunning || !(_capabilities?.UsesPackageRestore ?? false))
            return;

        var jobContextId = RequireSelectedContextId();
        var allLinks = await GetAllLinksForOperationAsync(ShownContext);
        var repoIds = allLinks.Select(wr => wr.RepositoryId).ToHashSet();

        StartPageJob("Restoring packages...", jobContextId, (job, ct) => RestorePackagesCoreAsync(jobContextId, repoIds, job, ct), new PageJobOptions { RefreshOnSuccess = false });
    }

    private async Task RestorePackagesCoreAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId jobContextId, IReadOnlySet<int> repoIds, BackgroundJobHandle job, CancellationToken ct)
    {
        job.ReportProgress("Restoring packages...");
        try
        {
            var count = await ScopedExecutor.ExecuteAsync<IWorkspaceUpdateOperations, int>(
                svc => svc.RestorePackagesAsync(WorkspaceId, jobContextId, job.ToOperationProgress(), ct));

            SafeInvoke(() =>
            {
                ClearRepositoryErrorsFor(jobContextId, repoIds);
                if (count > 0)
                    ToastService.Show($"Restored packages in {count} {(count == 1 ? "project" : "projects")}");
            });
        }
        catch (OperationCanceledException)
        {
            SafeInvoke(() => ToastService.Show("Restore cancelled."));
            throw;
        }
        catch (WorkerNotConnectedException ex)
        {
            Logger.LogError(ex, "Restore packages failed (worker not connected) for workspace {WorkspaceId}", WorkspaceId);
            SafeInvoke(() => ToastService.ShowError($"Restore failed. {ex.Message}"));
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Restore packages failed for workspace {WorkspaceId}", WorkspaceId);
            SafeInvoke(() => ToastService.ShowError($"Restore failed: {ex.Message}"));
            throw;
        }
    }

    private Task RestorePackagesLevelAsync(int? levelKey) => ForLevelAsync(levelKey, RestorePackagesForIdsAsync);

    /// <summary>Header-menu "Restore Packages" over an explicit repository id set.</summary>
    private Task RestorePackagesForIdsAsync(IReadOnlyList<int> repositoryIds)
    {
        if (workspace == null || IsJobRunning || !(_capabilities?.UsesPackageRestore ?? false)) return Task.CompletedTask;
        var repoIds = repositoryIds.ToHashSet();
        if (repoIds.Count == 0) return Task.CompletedTask;

        var label = $"Restoring packages in {repoIds.Count} {(repoIds.Count == 1 ? "repository" : "repositories")}...";
        var jobContextId = RequireSelectedContextId();
        StartPageJob(label, jobContextId, async (job, ct) =>
        {
            job.ReportProgress("Restoring packages...");
            var count = await ScopedExecutor.ExecuteAsync<IWorkspaceUpdateOperations, int>(
                svc => svc.RestoreSyncedPackagesAsync(WorkspaceId, jobContextId, repoIds, job.ToOperationProgress(), ct));

            SafeInvoke(() =>
            {
                ClearRepositoryErrorsFor(jobContextId, repoIds);
                if (count > 0)
                    ToastService.Show($"Restored packages in {count} {(count == 1 ? "project" : "projects")}");
            });
        }, new PageJobOptions
        {
            RefreshOnSuccess = false,
            CancelToast = "Restore cancelled.",
            OnError = ex =>
            {
                Logger.LogError(ex, "Restore packages failed for a dependency level in workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => ToastService.ShowError($"Restore failed: {ex.Message}"));
            }
        });
        return Task.CompletedTask;
    }

    private sealed record PushWithDependenciesModalState
    {
        public bool IsVisible { get; init; }
        public PushDependencyInfoForRepo? Info { get; init; }
        public IReadOnlySet<int>? RepoIdsToPush { get; init; }
        public int RepoId { get; init; }
        public string? BranchName { get; init; }
        public string? RepoName { get; init; }
    }
}
