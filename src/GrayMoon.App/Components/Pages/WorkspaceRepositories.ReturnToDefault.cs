using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.Policy;
using GrayMoon.App.Services;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private async Task ShowConfirmReturnToDefaultLevel(List<int> repositoryIds)
    {
        if (workspace == null || repositoryIds == null || repositoryIds.Count == 0)
            return;

        if (_isFeatureContext)
        {
            ToastService.Show(
                "Return to Default is Workspace-only. After merges, refresh versions from default and Update Dependencies, or Remove Feature when done.");
            return;
        }

        var clicked = ShownContext;
        var freshLinks = await GetFreshLinkStatesAsync(clicked, repositoryIds.Distinct().ToList());
        if (!IsStillShown(clicked))
            return;
        var nonDefaultRepoIds = freshLinks.Values
            .Where(s => s.NeedsReturnToDefault)
            .Select(s => s.Link.RepositoryId)
            .ToList();

        if (nonDefaultRepoIds.Count == 0)
        {
            ToastService.Show("All repositories in this level are already on the default branch.");
            return;
        }

        await CheckBranchesAndConfirmReturnToDefaultLevel(nonDefaultRepoIds);
    }

    private async Task CheckBranchesAndConfirmReturnToDefaultLevel(List<int> repositoryIds)
    {
        if (workspace == null || repositoryIds == null || repositoryIds.Count == 0 || IsJobRunning)
            return;
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        var clicked = ShownContext;
        var jobContextId = RequireSelectedContextId();
        StartStructuralJob(
            repositoryIds.Count == 1 ? "Fetching latest branch state..." : $"Fetching latest branch state for {repositoryIds.Count} repositories...",
            jobContextId,
            async (job, ct) =>
            {
                try
                {
                    var plan = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, ReturnToDefaultPlan>(
                        svc => svc.AnalyzeReturnToDefaultAsync(WorkspaceId, jobContextId, repositoryIds, job.ToOperationProgress(), ct));

                    if (plan.AnalysisFailed)
                    {
                        SafeInvoke(() => ToastService.ShowError(plan.AnalysisError ?? "Failed to prepare return to default."));
                        return;
                    }

                    // Level policy: skip repos that need explicit discard confirmation; only confirm/execute the rest.
                    var blocked = plan.Repositories
                        .Where(r => !r.IsAlreadyOnDefault && r.RequiresExplicitDiscardConfirmation)
                        .ToList();
                    foreach (var r in blocked)
                        SafeInvoke(() => ToastService.Show(r.PullRequestStateUnknown
                            ? $"{r.RepositoryName}: skipped return to default ({(r.AheadOfDefaultIfKnown is null ? "commits ahead of default not known" : "commits ahead of default")}, and GitHub did not answer about its PR)."
                            : $"{r.RepositoryName}: skipped return to default (commits ahead of default, PR not merged)."));

                    var safeRepos = plan.Repositories
                        .Where(r => !r.IsAlreadyOnDefault && !r.IsOnTag && !r.RequiresExplicitDiscardConfirmation)
                        .ToList();

                    if (safeRepos.Count == 0)
                    {
                        if (blocked.Count == 0)
                            SafeInvoke(() => ToastService.Show("No repositories to sync."));
                        return;
                    }

                    var safeCount = safeRepos.Count;
                    var dialogMessage = safeCount == 1
                        ? "This will checkout the default branch, remove the current branch locally, and pull the latest. Uncommitted local changes can block checkout."
                        : $"This will return {safeCount} repositories to their default branch: checkout default, remove the current branch locally, and pull. Uncommitted local changes can block checkout for that repo.";

                    // Level dialog historically omitted ahead counts (safe set only), so countdown stays off.
                    var repoItems = safeRepos
                        .Select(r => ReturnToDefaultRepoItem.From(r) with { PrState = null, CommitsAhead = 0 })
                        .ToList();
                    var safeRepoIds = safeRepos.Select(r => r.RepositoryId).ToList();

                    await InvokeAsync(async () =>
                    {
                        if (_disposed) return;
                        await RefreshFromSync();
                        if (!IsStillShown(clicked, ContextLeftAfterReadMessage))
                            return;
                        ShowReturnToDefaultOptions(dialogMessage, repoItems, (deleteRemote, allowForce) =>
                            ReturnToDefaultLevelAsync(safeRepoIds, deleteRemote, allowForce));
                        StateHasChanged();
                    });
                }
                catch (OperationCanceledException)
                {
                    SafeInvoke(() => ToastService.Show("Fetch cancelled."));
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Error checking branches for return to default");
                    SafeInvoke(() => ToastService.ShowError("Failed to prepare return to default."));
                    throw;
                }
            });
    }

    private Task ReturnToDefaultFromModalAsync((int RepositoryId, string? RepositoryName, string CurrentBranchName, string DefaultBranch, GrayMoon.Application.Features.WorkspaceFeatureContextId? ContextId) request)
    {
        var (repositoryId, repositoryName, currentBranchName, defaultBranch, answered) = request;
        if (workspace == null || IsJobRunning || !IsAnswerForShown(answered))
            return Task.CompletedTask;
        if (_isFeatureContext)
        {
            ToastService.Show(
                "Return to Default is Workspace-only. Switch to Workspace, or Remove Feature when finished.");
            CloseSwitchBranchModal();
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(repositoryName))
            return Task.CompletedTask;
        // One named repository: a read-only repository may return to its default branch, a tag checkout may not.
        var link = TryGetLink(repositoryId);
        if (link != null && !link.Allows(RepositoryOperation.ReturnToDefault, _isFeatureContext, RepositoryOperationScope.Individual))
        {
            ToastService.Show(TagBlockedActionMessage);
            CloseSwitchBranchModal();
            return Task.CompletedTask;
        }

        CloseSwitchBranchModal();

        if (link != null && !Allows(link, RepositoryOperation.ReturnToDefaultCleanup))
            return SwitchReadOnlyRepositoryToDefaultAsync(repositoryId, currentBranchName, defaultBranch);

        // Same overlay as a level or Return all: analysis fetches branch state through the Worker,
        // and that output only reaches the loading-overlay terminal inside a page job.
        if (WorkerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;

        var clicked = ShownContext;
        var jobContextId = RequireSelectedContextId();
        var confirmed = ConfirmedReturn(repositoryId, repositoryName, currentBranchName);
        StartStructuralJob("Fetching latest branch state...", jobContextId, async (job, ct) =>
        {
            ReturnToDefaultRepositoryPlan? repo;
            try
            {
                var plan = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, ReturnToDefaultPlan>(
                    svc => svc.AnalyzeReturnToDefaultAsync(WorkspaceId, jobContextId, [repositoryId], job.ToOperationProgress(), ct));

                if (plan.AnalysisFailed)
                {
                    SafeInvoke(() => ToastService.ShowError(plan.AnalysisError ?? "Failed to prepare return to default."));
                    return;
                }

                repo = plan.Repositories.FirstOrDefault(r => r.RepositoryId == repositoryId);
                if (repo == null || repo.IsAlreadyOnDefault)
                {
                    SafeInvoke(() => ToastService.Show("Repository is already on the default branch."));
                    return;
                }

                if (repo.IsOnTag)
                {
                    SafeInvoke(() => ToastService.Show(repo.IsReference ? RepositoryOperationPolicy.ReferenceMessage : TagBlockedActionMessage));
                    return;
                }

                // Single-repo policy: skip when ahead without merged/closed PR (do not offer the destructive dialog).
                if (repo.RequiresExplicitDiscardConfirmation)
                {
                    SafeInvoke(() => ToastService.Show(repo.PullRequestStateUnknown
                        ? $"Skipped return to default: commits ahead of default branch{(repo.AheadOfDefaultIfKnown is null ? " not known" : "")}, and GitHub did not answer about its PR."
                        : "Skipped return to default: commits ahead of default branch and PR is not merged."));
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                SafeInvoke(() => ToastService.Show("Fetch cancelled."));
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error preparing return to default (repository {RepositoryId})", repositoryId);
                SafeInvoke(() => ToastService.ShowError("Failed to prepare return to default."));
                throw;
            }

            var branchName = repo.CurrentBranch ?? currentBranchName;
            if (repo.RemoteBranchCanBeDeleted || repo.CommitsAheadOfDefault > 0)
            {
                await InvokeAsync(() =>
                {
                    if (_disposed || !IsStillShown(clicked, ContextLeftAfterReadMessage)) return;
                    ShowReturnToDefaultOptions(
                        "This will checkout the default branch, remove the current branch locally, and pull the latest.",
                        [ReturnToDefaultRepoItem.From(repo) with { BranchName = branchName }],
                        (deleteRemote, allowForce) => ReturnToDefaultSingleRepoAfterCheckAsync(
                            repositoryId,
                            repositoryName,
                            branchName,
                            deleteRemote && repo.RemoteBranchCanBeDeleted,
                            defaultBranch,
                            allowForce));
                    StateHasChanged();
                });
                return;
            }

            // No second job: this check is still the running page job, so IsJobRunning would skip a new one.
            job.ReportProgress(ReturningToDefaultMessage(defaultBranch));
            try
            {
                await ExecuteReturnToDefaultSingleRepoCoreAsync(confirmed, job, ct, repositoryId, deleteRemoteBranch: false, allowForceDeleteLocalBranch: !repo.PullRequestStateUnknown);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error returning to default branch for repository {RepositoryId}", repositoryId);
                SayFailed(confirmed, repositoryId, "An error occurred while returning to default branch. The GrayMoon Worker may be offline.");
                throw;
            }
        });

        return Task.CompletedTask;
    }

    private Task ReturnToDefaultSingleRepoAfterCheckAsync(
        int repositoryId,
        string repositoryName,
        string currentBranchName,
        bool deleteRemoteBranch = false,
        string? defaultBranchName = null,
        bool allowForceDeleteLocalBranch = true)
    {
        if (workspace == null || IsJobRunning)
            return Task.CompletedTask;

        var jobContextId = RequireSelectedContextId();
        var confirmed = ConfirmedReturn(repositoryId, repositoryName, currentBranchName);
        StartPageJob(ReturningToDefaultMessage(defaultBranchName), jobContextId, (job, ct) =>
            ExecuteReturnToDefaultSingleRepoCoreAsync(confirmed, job, ct, repositoryId, deleteRemoteBranch, allowForceDeleteLocalBranch),
            new PageJobOptions
            {
                RefreshOnSuccess = false,
                OnError = ex =>
                {
                    Logger.LogError(ex, "Error returning to default branch for repository {RepositoryId}", repositoryId);
                    SayFailed(confirmed, repositoryId, "An error occurred while returning to default branch. The GrayMoon Worker may be offline.");
                }
            });

        return Task.CompletedTask;
    }

    private ConfirmedWork ConfirmedReturn(int repositoryId, string? repositoryName, string? branch) =>
        Confirmed("return-to-default", "Repository was not returned to the default branch", branch, repositoryId, repositoryName);

    /// <summary>
    /// Return to Default on a read-only repository is a plain switch to the default branch. No branch is deleted,
    /// locally or on the remote, and nothing is discarded, so there is no analysis and no options dialog.
    /// </summary>
    private Task SwitchReadOnlyRepositoryToDefaultAsync(int repositoryId, string currentBranchName, string? defaultBranchName)
    {
        var jobContextId = RequireSelectedContextId();
        var confirmed = ConfirmedReturn(repositoryId, null, currentBranchName);
        StartPageJob(ReturningToDefaultMessage(defaultBranchName), jobContextId, async (job, ct) =>
        {
            var outcome = await ScopedExecutor.ExecuteAsync<IWorkspaceBranchOperations, BranchHttpOutcome>(
                svc => svc.ReturnToDefaultAsync(
                    WorkspaceId, jobContextId, repositoryId, currentBranchName, deleteRemoteBranch: false, allowForceDeleteLocalBranch: false, ct));

            if (outcome.IsSuccessStatus)
            {
                SafeInvoke(() => ClearRepositoryError(jobContextId, repositoryId));
                SayWarnings(confirmed, ReturnedWithWarnings, [(outcome.Body as ReturnToDefaultApiResult)?.Warning], repositoryId: repositoryId);
                await InvokeAsync(async () => { if (_disposed) return; await RefreshFromSync(); });
            }
            else
            {
                SayFailed(confirmed, repositoryId, outcome.ErrorText ?? "Failed to return to default branch.");
            }
        },
        new PageJobOptions
        {
            RefreshOnSuccess = false,
            OnError = ex =>
            {
                Logger.LogError(ex, "Error returning to default branch for repository {RepositoryId}", repositoryId);
                SayFailed(confirmed, repositoryId, "An error occurred while returning to default branch. The GrayMoon Worker may be offline.");
            }
        });

        return Task.CompletedTask;
    }

    private const string ReturnedWithWarnings = "Return to the default branch finished with warnings";

    /// <summary>
    /// Says what a Return to Default that succeeded still has to report: a branch that could not be deleted (warning),
    /// otherwise the repositories it left out (information).
    /// </summary>
    private void ShowReturnToDefaultNotices(ConfirmedWork confirmed, OperationResult result)
    {
        // Also beside the failures of other repositories.
        if (result.Warnings is { Count: > 0 } warnings)
            SayWarnings(confirmed, ReturnedWithWarnings, warnings, result.WarningSummary);
        else if (result.Success && RepositorySkipSummary.Describe(result.Skipped) is { } skipped)
            SafeInvoke(() => ToastService.Show(skipped));
    }

    /// <summary>For more than one repository: the errors at their rows or in the message corner, and no error where it worked.</summary>
    private void ApplyReturnToDefaultErrors(ConfirmedWork confirmed, OperationResult result, IReadOnlyCollection<int> repositoryIds)
    {
        var errors = result.RepoErrors ?? new Dictionary<int, string>();
        if (errors.Count > 0)
            SayFailed(confirmed, errors);
        else if (!result.Success)
            SayFailed(confirmed, result.Error ?? "The repositories were not returned to the default branch.");
        if (result.Success || errors.Count > 0)
            SafeInvoke(() => ClearRepositoryErrorsFor(confirmed.ContextId, repositoryIds.Where(id => !errors.ContainsKey(id))));
    }

    private ConfirmedWork ConfirmedReturn(IReadOnlyCollection<int> repositoryIds)
    {
        var contextId = RequireSelectedContextId();
        return ConfirmedIn((contextId, ShownContextName), "return-to-default", "Repositories were not returned to the default branch", branch: null,
            repositoryIds.Select(id => (id, TryGetLink(id)?.Repository?.RepositoryName)));
    }

    private static string ReturningToDefaultMessage(string? defaultBranchName)
        => string.IsNullOrWhiteSpace(defaultBranchName)
            ? "Returning to default branch..."
            : $"Returning to {defaultBranchName}...";

    private async Task ExecuteReturnToDefaultSingleRepoCoreAsync(
        ConfirmedWork confirmed,
        BackgroundJobHandle job,
        CancellationToken ct,
        int repositoryId,
        bool deleteRemoteBranch,
        bool allowForceDeleteLocalBranch)
    {
        var jobContextId = confirmed.ContextId;
        var options = new ReturnToDefaultOptions(
            DeleteRemoteBranch: deleteRemoteBranch,
            AllowForceDeleteLocalBranch: allowForceDeleteLocalBranch,
            CloseOpenPullRequest: false);

        var result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(
            svc => svc.ExecuteReturnToDefaultAsync(WorkspaceId, jobContextId, [repositoryId], options, job.ToOperationProgress(), ct));

        if (result.Success)
        {
            SafeInvoke(() => ClearRepositoryError(jobContextId, repositoryId));
            ShowReturnToDefaultNotices(confirmed, result);
            await InvokeAsync(async () => { if (_disposed) return; await RefreshFromSync(); });
        }
        else if (result.RepoErrors != null && result.RepoErrors.TryGetValue(repositoryId, out var errMsg))
        {
            SayFailed(confirmed, repositoryId, errMsg);
        }
        else if (!string.IsNullOrWhiteSpace(result.Error))
        {
            SayFailed(confirmed, repositoryId, result.Error);
        }
    }

    private Task ReturnToDefaultLevelAsync(List<int> repositoryIds, bool deleteRemoteBranch = false, bool allowForceDeleteLocalBranch = true)
    {
        if (workspace == null || repositoryIds == null || repositoryIds.Count == 0 || IsJobRunning)
            return Task.CompletedTask;

        repositoryIds = repositoryIds.Where(id => IsRepoAllowed(id, RepositoryOperation.ReturnToDefault)).ToList();
        if (repositoryIds.Count == 0)
        {
            ToastService.Show("All repositories are on tags; checkout a branch first.");
            return Task.CompletedTask;
        }

        var confirmed = ConfirmedReturn(repositoryIds);
        var jobContextId = confirmed.ContextId;
        StartPageJob("Returning to default branch...", jobContextId, async (job, ct) =>
        {
            var options = new ReturnToDefaultOptions(
                DeleteRemoteBranch: deleteRemoteBranch,
                AllowForceDeleteLocalBranch: allowForceDeleteLocalBranch,
                CloseOpenPullRequest: false);

            var result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(
                svc => svc.ExecuteReturnToDefaultAsync(WorkspaceId, jobContextId, repositoryIds, options, job.ToOperationProgress(), ct));

            ApplyReturnToDefaultErrors(confirmed, result, repositoryIds);
            ShowReturnToDefaultNotices(confirmed, result);
        }, new PageJobOptions
        {
            OnError = ex =>
            {
                Logger.LogError(ex, "Error returning to default branch for level");
                SayFailed(confirmed, "An error occurred while returning to default branch. The GrayMoon Worker may be offline.");
            }
        });

        return Task.CompletedTask;
    }

    private async Task ReturnAllToDefaultAsync()
    {
        if (workspace == null || IsJobRunning)
            return;

        if (_isFeatureContext)
        {
            ToastService.Show(
                "Return to Default is Workspace-only. After merges, refresh versions from default and Update Dependencies, or Remove Feature when done.");
            return;
        }

        if (WorkerNotice.RefuseIfUnavailable())
            return;

        var clicked = ShownContext;
        var jobContextId = RequireSelectedContextId();
        var allLinks = await GetAllLinksForOperationAsync(clicked);
        if (!IsStillShown(clicked))
            return;
        var eligibleRepos = allLinks
            .Where(wr =>
                Allows(wr, RepositoryOperation.ReturnToDefault) &&
                !string.IsNullOrWhiteSpace(wr.BranchName) &&
                !string.IsNullOrWhiteSpace(wr.DefaultBranchName) &&
                !string.Equals(wr.BranchName, wr.DefaultBranchName, StringComparison.Ordinal))
            .ToList();

        if (eligibleRepos.Count == 0)
        {
            ToastService.Show("All repositories are already on the default branch.");
            return;
        }

        var eligibleIds = eligibleRepos.Select(wr => wr.RepositoryId).ToList();

        var totalCount = eligibleIds.Count;
        var dialogMessage = totalCount == 1
            ? "This will checkout the default branch, remove the current branch locally, and pull the latest. Uncommitted local changes can block checkout."
            : $"This will return {totalCount} repositories to their default branch: checkout default, remove the current branch locally, and pull. Uncommitted local changes can block checkout for that repo.";

        StartStructuralJob(
            totalCount == 1 ? "Fetching latest branch state..." : $"Fetching latest branch state for {totalCount} repositories...",
            jobContextId,
            async (job, ct) =>
            {
                try
                {
                    var plan = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, ReturnToDefaultPlan>(
                        svc => svc.AnalyzeReturnToDefaultAsync(WorkspaceId, jobContextId, eligibleIds, job.ToOperationProgress(), ct));

                    if (plan.AnalysisFailed)
                    {
                        SafeInvoke(() => ToastService.ShowError(plan.AnalysisError ?? "Failed to prepare return to default."));
                        return;
                    }

                    var actionable = plan.Repositories
                        .Where(r => !r.IsAlreadyOnDefault && !r.IsOnTag)
                        .ToList();

                    if (actionable.Count == 0)
                    {
                        SafeInvoke(() => ToastService.Show("All repositories are already on the default branch."));
                        return;
                    }

                    var repoItems = actionable
                        .Select(ReturnToDefaultRepoItem.From)
                        .ToList();
                    var repoIds = actionable.Select(r => r.RepositoryId).ToList();

                    await InvokeAsync(async () =>
                    {
                        if (_disposed) return;
                        await RefreshFromSync();
                        if (!IsStillShown(clicked, ContextLeftAfterReadMessage))
                            return;
                        ShowReturnToDefaultOptions(dialogMessage, repoItems, (deleteRemote, allowForce) =>
                            ExecuteReturnAllToDefaultAsync(repoIds, deleteRemote, allowForce));
                        StateHasChanged();
                    });
                }
                catch (OperationCanceledException)
                {
                    SafeInvoke(() => ToastService.Show("Fetch cancelled."));
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Error fetching branch state before return all to default");
                    SafeInvoke(() => ToastService.ShowError("Failed to prepare return to default."));
                    throw;
                }
            });
    }

    private Task ExecuteReturnAllToDefaultAsync(
        IReadOnlyList<int> repositoryIds,
        bool deleteRemoteBranch,
        bool allowForceDeleteLocalBranch)
    {
        if (workspace == null || repositoryIds.Count == 0 || IsJobRunning)
            return Task.CompletedTask;

        var total = repositoryIds.Count;
        var confirmed = ConfirmedReturn(repositoryIds);
        var jobContextId = confirmed.ContextId;
        StartPageJob("Returning to default branch...", jobContextId, async (job, ct) =>
        {
            var options = new ReturnToDefaultOptions(
                DeleteRemoteBranch: deleteRemoteBranch,
                AllowForceDeleteLocalBranch: allowForceDeleteLocalBranch,
                CloseOpenPullRequest: true);

            var result = await ScopedExecutor.ExecuteAsync<IWorkspaceSyncOperations, OperationResult>(
                svc => svc.ExecuteReturnToDefaultAsync(WorkspaceId, jobContextId, repositoryIds, options, job.ToOperationProgress(), ct));

            ApplyReturnToDefaultErrors(confirmed, result, repositoryIds);
            // A branch that could not be deleted is the more important thing to say than the count.
            if (result.Warnings is { Count: > 0 })
                ShowReturnToDefaultNotices(confirmed, result);
            else if (total > 1 && result is { Success: true, RepoErrors: null or { Count: 0 } })
                SafeInvoke(() => ToastService.Show($"Returned {total} of {total} repositories to default branch."));
        }, new PageJobOptions
        {
            OnError = ex =>
            {
                Logger.LogError(ex, "Error returning all repositories to default branch");
                SayFailed(confirmed, "An error occurred while returning to default branch. The GrayMoon Worker may be offline.");
            }
        });

        return Task.CompletedTask;
    }
}
