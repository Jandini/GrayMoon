using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Models;
using GrayMoon.App.Services;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceRepositories
{
    private SwitchBranchModalState _switchBranchModal = new();
    private BranchModalState _branchModal = new();
    private UpdateBranchModalState _updateBranchModal = new();

    private void ShowSwitchBranchModal(int repositoryId, string? currentBranch, string? cloneUrl)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        var wr = TryGetLink(repositoryId);
        var repo = wr?.Repository;

        if (repo == null)
            return;

        _switchBranchModal = _switchBranchModal with
        {
            IsVisible = true,
            RepositoryId = repositoryId,
            WorkspaceRepositoryId = wr?.WorkspaceRepositoryId ?? 0,
            RepositoryName = repo.RepositoryName,
            CurrentBranch = currentBranch,
            RepositoryUrl = cloneUrl ?? repo.CloneUrl
        };
        StateHasChanged();
    }

    private void CloseSwitchBranchModal()
    {
        _switchBranchModal = _switchBranchModal with
        {
            IsVisible = false,
            RepositoryId = 0,
            RepositoryName = null,
            CurrentBranch = null,
            RepositoryUrl = null,
            InitialTab = null
        };
    }

    private void ShowSwitchBranchModalOnTagsTab(WorkspaceRepositoryLink link)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        var wr = TryGetLink(link.RepositoryId);
        var repo = wr?.Repository;
        if (repo == null)
            return;

        _switchBranchModal = _switchBranchModal with
        {
            IsVisible = true,
            RepositoryId = link.RepositoryId,
            WorkspaceRepositoryId = wr?.WorkspaceRepositoryId ?? 0,
            RepositoryName = repo.RepositoryName,
            CurrentBranch = link.BranchName,
            RepositoryUrl = repo.CloneUrl,
            InitialTab = "tags"
        };
        StateHasChanged();
    }

    /// <summary>When every non-tag workspace repo has the same non-empty <see cref="WorkspaceRepositoryLink.BranchName"/>, returns that name; otherwise null.</summary>
    private static string? GetUnifiedWorkspaceCurrentBranch(IReadOnlyList<WorkspaceRepositoryLink> links)
    {
        var branchLinks = links.Where(l => !l.IsOnTag).ToList();
        if (branchLinks.Count == 0)
            return null;
        string? first = null;
        foreach (var link in branchLinks)
        {
            var name = link.BranchName?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                return null;
            first ??= name;
            if (!string.Equals(first, name, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        return first;
    }

    private async Task ShowBranchModalAsync(string initialTab = "newbranch")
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
            Logger.LogWarning(ex, "Could not load common branches for branch modal");
        }
        var allLinks = await GetAllLinksForOperationAsync(clicked);
        if (!IsStillShown(clicked))
            return;
        _branchModal = _branchModal with
        {
            IsVisible = true,
            WorkspaceUnifiedCurrentBranch = GetUnifiedWorkspaceCurrentBranch(allLinks),
            InitialTab = string.Equals(initialTab, "switchbranch", StringComparison.OrdinalIgnoreCase) ? "switchbranch" : "newbranch"
        };
        StateHasChanged();
    }

    private void CloseBranchModal()
    {
        _branchModal = _branchModal with { IsVisible = false };
    }

    private async Task LoadCommonBranchesForBranchModalAsync(ContextView context, CancellationToken cancellationToken)
    {
        var data = await WorkspaceBranchHandler.GetCommonBranchesAsync(
            WorkspaceId,
            cancellationToken);

        if (data == null)
            return;

        var commonLocal = data.CommonLocalBranchNames ?? data.CommonBranchNames ?? new List<string>();
        var commonRemote = data.CommonRemoteBranchNames ?? new List<string>();
        var allLinks = await GetAllLinksForOperationAsync(context);
        if (!IsShown(context))
            return;
        _branchModal = _branchModal with
        {
            CommonBranchNames = commonLocal,
            CommonLocalBranchNames = commonLocal,
            CommonRemoteBranchNames = commonRemote,
            DefaultDisplayText = data.DefaultDisplayText ?? "multiple",
            WorkspaceUnifiedCurrentBranch = GetUnifiedWorkspaceCurrentBranch(allLinks)
        };
    }

    private Task FetchSwitchBranchModalAsync()
    {
        if (workspace == null || IsJobRunning)
            return Task.CompletedTask;

        var repositoryId = _switchBranchModal.RepositoryId;
        if (repositoryId <= 0)
            return Task.CompletedTask;

        var jobContextId = RequireSelectedContextId();
        StartContextPageJob("Fetching branches...", OperationDescriptors.RepositoriesFetchBranches, jobContextId, async (job, ct) =>
        {
            var outcome = await ScopedExecutor.ExecuteAsync<IWorkspaceBranchOperations, BranchHttpOutcome>(
                svc => svc.RefreshBranchesAsync(WorkspaceId, jobContextId, repositoryId, ct));

            if (!outcome.IsSuccessStatus)
            {
                SafeInvoke(() => SetRepositoryError(jobContextId, 
                    repositoryId,
                    outcome.ErrorText ?? "Failed to fetch branches."));
            }
            else
            {
                SafeInvoke(() => ClearRepositoryError(jobContextId, repositoryId));
            }
        }, new PageJobOptions
        {
            CancelToast = "Fetch branches cancelled.",
            OnError = ex =>
            {
                Logger.LogError(ex, "Error fetching branches for repository {RepositoryId}", repositoryId);
                SafeInvoke(() => SetRepositoryError(jobContextId, repositoryId, "Failed to fetch branches."));
            }
        });

        return Task.CompletedTask;
    }

    private async Task FetchCommonBranchesAcrossWorkspaceAsync()
    {
        if (workspace == null || IsJobRunning)
            return;

        // Captured before the first await: the user can switch context while the links load.
        var clicked = ShownContext;
        var jobContextId = RequireSelectedContextId();
        var allLinks = await GetAllLinksForOperationAsync(clicked);
        if (!IsStillShown(clicked))
            return;
        var repoIds = allLinks
            .Select(wr => wr.RepositoryId)
            .Distinct()
            .ToList();
        if (repoIds.Count == 0)
            return;

        StartContextPageJob("Fetching branches...", OperationDescriptors.RepositoriesFetchBranches, jobContextId, async (job, ct) =>
        {
            var result = await ScopedExecutor.ExecuteAsync<WorkspaceBranchHandler, WorkspaceBranchBulkResult>(
                svc => svc.FetchBranchesForWorkspaceAsync(
                    WorkspaceId, jobContextId,
                    repoIds,
                    (done, total) => job.ReportProgress($"Fetched branches in {done} of {total} repositories..."),
                    ct));

            await InvokeAsync(async () =>
            {
                if (_disposed) return;
                await RefreshFromSync();
                await LoadCommonBranchesForBranchModalAsync(clicked, CancellationToken.None);
                StateHasChanged();
            });

            SafeInvoke(() =>
            {
                if (result.ErrorsByRepositoryId.Count > 0)
                    ApplyRepositoryErrors(jobContextId, result.ErrorsByRepositoryId);
                ClearRepositoryErrorsFor(jobContextId, repoIds.Where(id => !result.ErrorsByRepositoryId.ContainsKey(id)));
            });
        }, new PageJobOptions
        {
            RefreshOnSuccess = false,
            CancelToast = "Fetch branches cancelled.",
            OnError = ex =>
            {
                Logger.LogError(ex, "Error fetching branches across workspace {WorkspaceId}", WorkspaceId);
                SafeInvoke(() => SetPageError(jobContextId, "Failed to fetch branches across workspace."));
            }
        });

    }

    private async Task CheckoutCommonBranchAcrossWorkspaceAsync((string BranchName, bool SkipReposOnTags, WorkspaceFeatureContextId? ContextId) args)
    {
        var (branchName, skipReposOnTags, answered) = args;
        if (workspace == null || string.IsNullOrWhiteSpace(branchName) || IsJobRunning || !IsAnswerForShown(answered))
            return;

        var jobContextId = RequireSelectedContextId();
        var place = (jobContextId, ShownContextName);
        var allLinks = await GetAllLinksForOperationAsync(ShownContext);
        var selectedLinks = allLinks
            .Where(wr => !skipReposOnTags || !wr.IsOnTag)
            .ToList();
        var repoIds = selectedLinks.Select(wr => wr.RepositoryId).Distinct().ToList();
        // A context without any repository is a Feature that was removed meanwhile: starting the job says so.
        if (repoIds.Count == 0 && allLinks.Count > 0)
            return;
        var workspaceRepositoryIdsByRepositoryId = selectedLinks
            .GroupBy(wr => wr.RepositoryId)
            .ToDictionary(g => g.Key, g => g.First().WorkspaceRepositoryId);

        var confirmed = ConfirmedIn(place, "checkout", "Branch was not checked out everywhere", branchName, selectedLinks.Select(wr => (wr.RepositoryId, wr.Repository?.RepositoryName)));
        StartPageJob("Checking out...", jobContextId, async (job, ct) =>
        {
            var result = await ScopedExecutor.ExecuteAsync<WorkspaceBranchHandler, WorkspaceBranchBulkResult>(
                svc => svc.CheckoutBranchForWorkspaceAsync(
                    WorkspaceId,
                    jobContextId,
                    workspaceRepositoryIdsByRepositoryId,
                    branchName,
                    (completed, total) =>
                    {
                        job.ReportProgress(completed <= 0
                            ? "Checking out..."
                            : $"Checked out {completed} of {total} branches");
                    },
                    ct));

            SayFailed(confirmed, result.ErrorsByRepositoryId);
            SafeInvoke(() =>
            {
                ClearRepositoryErrorsFor(jobContextId, repoIds.Where(id => !result.ErrorsByRepositoryId.ContainsKey(id)));
                if (result.OccupancyCheckDegraded)
                    ToastService.Show("Could not check worktrees. Branch switch was attempted for every repository.");
                else if (RepositorySkipSummary.Describe(result.Skipped) is { } skipped)
                    ToastService.Show(skipped);
            });

        }, new PageJobOptions
        {
            CancelToast = "Checkout cancelled.",
            OnError = ex =>
            {
                Logger.LogError(ex, "Error checking out branch {BranchName} across workspace {WorkspaceId}", branchName, WorkspaceId);
                SayFailed(confirmed, "Failed to check out branch across workspace.");
            }
        });

    }

    private const string CreatedWithWarnings = "Branch creation finished with warnings";

    private async Task CreateBranchesAsync((string NewBranchName, string BaseBranch, bool SkipReposOnTags, WorkspaceFeatureContextId? ContextId) args)
    {
        var (newBranchName, baseBranch, skipReposOnTags, answered) = args;
        if (workspace == null || string.IsNullOrWhiteSpace(newBranchName) || IsJobRunning || !IsAnswerForShown(answered))
            return;

        CloseBranchModal();

        var jobContextId = RequireSelectedContextId();
        var place = (jobContextId, ShownContextName);
        var allLinks = await GetAllLinksForOperationAsync(ShownContext);
        var tagFilteredRepoIds = skipReposOnTags
            ? allLinks.Where(wr => !wr.IsOnTag).Select(wr => wr.RepositoryId).ToHashSet()
            : (IReadOnlySet<int>?)null;
        var targetRepoIds = tagFilteredRepoIds ?? allLinks.Select(wr => wr.RepositoryId).ToHashSet();

        var confirmed = ConfirmedIn(place, "create-branches", "Branch was not created everywhere", newBranchName, allLinks.Select(wr => (wr.RepositoryId, wr.Repository?.RepositoryName)));
        StartPageJob("Creating branches...", jobContextId, async (job, ct) =>
        {
            var outcome = await ScopedExecutor.ExecuteAsync<WorkspaceBranchHandler, BranchCreationOutcome>(svc =>
                svc.CreateBranchesWithOutcomeAsync(
                    WorkspaceId, jobContextId,
                    newBranchName,
                    baseBranch,
                    tagFilteredRepoIds,
                    job.ToOperationProgress(),
                    syncState: false,
                    cancellationToken: ct));
            var errors = outcome.ErrorsByRepositoryId;
            SayFailed(confirmed, errors);
            SafeInvoke(() => ClearRepositoryErrorsFor(jobContextId, targetRepoIds.Where(id => !errors.ContainsKey(id))));
            // Where the branch was already there nothing was created; the existing branch was checked out.
            SayWarnings(confirmed, CreatedWithWarnings,
                [BranchAlreadyExistedWarning.Describe(newBranchName, [.. outcome.AlreadyExistedByRepositoryId.Values]), .. outcome.BaselineWarnings]);
        }, new PageJobOptions
        {
            RefreshOnCancel = true,
            OnError = ex =>
            {
                Logger.LogError(ex, "Error creating branches for workspace {WorkspaceId}", WorkspaceId);
                SayFailed(confirmed, "Create branches failed. The GrayMoon Worker may be offline. Start the Worker and try again.");
            }
        });

    }

    private async Task OnBranchChangedAsync()
    {
        // Refresh workspace data to show updated branch
        await RefreshFromSync();
    }

    private Task CreateSingleBranchAsync((int RepositoryId, string? RepositoryName, string NewBranchName, string BaseBranch, bool SetUpstream, WorkspaceFeatureContextId? ContextId) request)
    {
        var (repositoryId, repositoryName, newBranchName, baseBranch, setUpstream, answered) = request;
        if (workspace == null || IsJobRunning || !IsAnswerForShown(answered))
            return Task.CompletedTask;

        CloseSwitchBranchModal();

        var jobContextId = RequireSelectedContextId();
        var confirmed = Confirmed("create-branch", "Branch was not created", newBranchName, repositoryId, repositoryName);
        StartPageJob("Creating branch...", jobContextId, async (job, ct) =>
        {
            var (success, err, alreadyExisted) = await ScopedExecutor.ExecuteAsync<WorkspaceBranchHandler, (bool Success, string? Error, bool AlreadyExisted)>(
                svc => svc.CreateSingleBranchAsync(WorkspaceId, jobContextId, repositoryId, newBranchName, baseBranch, setUpstream, ct));

            if (!success)
            {
                SayFailed(confirmed, repositoryId, err ?? "Create branch failed. The GrayMoon Worker may be offline. Start the Worker and try again.");
            }
            else
            {
                // Nothing was created: the existing branch was checked out, and it may not be based on the chosen base.
                if (alreadyExisted)
                    SayWarnings(confirmed, CreatedWithWarnings, [BranchAlreadyExistedWarning.Describe(newBranchName, [repositoryName ?? string.Empty])], repositoryId: repositoryId);

                if (err != null)
                    SayFailed(confirmed with { Title = "Branch was created with an error" }, repositoryId, err);
                else
                    SafeInvoke(() => ClearRepositoryError(jobContextId, repositoryId));

                await InvokeAsync(async () =>
                {
                    if (_disposed) return;
                    await RefreshFromSync();
                });
            }
        }, new PageJobOptions
        {
            RefreshOnSuccess = false,
            OnError = ex =>
            {
                Logger.LogError(ex, "Error creating branch for repository {RepositoryId}", repositoryId);
                SayFailed(confirmed, repositoryId, "An error occurred while creating branch.");
            }
        });

        return Task.CompletedTask;
    }

    private Task CheckoutBranchAsync((int RepositoryId, string BranchName, bool IsTag, WorkspaceFeatureContextId? ContextId) request)
    {
        var (repositoryId, branchName, isTag, answered) = request;
        if (workspace == null || IsJobRunning || !IsAnswerForShown(answered))
            return Task.CompletedTask;

        var jobContextId = RequireSelectedContextId();
        var confirmed = Confirmed("checkout", isTag ? "Tag was not checked out" : "Branch was not checked out", branchName, repositoryId);
        StartPageJob(isTag ? "Checking out tag..." : "Checking out branch...", jobContextId, async (job, ct) =>
        {
            var (success, errMsg, warning) = await ScopedExecutor.ExecuteAsync<WorkspaceBranchHandler, (bool Success, string? ErrorMessage, string? Warning)>(
                svc => svc.CheckoutBranchAsync(WorkspaceId, jobContextId, repositoryId, branchName, isTag, ct));

            if (!success)
            {
                SayFailed(confirmed, repositoryId, errMsg ?? (isTag ? "Failed to checkout tag." : "Failed to checkout branch."));
                return;
            }

            SafeInvoke(() => ClearRepositoryError(jobContextId, repositoryId));
            // The switch is done; the warning says what beside it did not work (a read only repository whose
            // new branch could not be recorded in the Workspace definition).
            SayWarnings(confirmed, isTag ? "Tag was checked out with a warning" : "Branch was checked out with a warning", [warning], repositoryId: repositoryId);
        }, new PageJobOptions
        {
            RefreshOnCancel = true,
            OnError = ex =>
            {
                Logger.LogError(ex, "Error checking out {Kind} for repository {RepositoryId}", isTag ? "tag" : "branch", repositoryId);
                var message = isTag
                    ? "Failed to checkout tag. The GrayMoon Worker may be offline. Start the Worker and try again."
                    : "Failed to checkout branch. The GrayMoon Worker may be offline. Start the Worker and try again.";
                SayFailed(confirmed, repositoryId, message);
            }
        });

        return Task.CompletedTask;
    }

    private sealed record BranchModalState
    {
        public bool IsVisible { get; init; }
        public IReadOnlyList<string> CommonBranchNames { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> CommonLocalBranchNames { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> CommonRemoteBranchNames { get; init; } = Array.Empty<string>();
        public string DefaultDisplayText { get; init; } = "multiple";
        /// <summary>Local branch name when every linked repo reports the same current branch; otherwise null.</summary>
        public string? WorkspaceUnifiedCurrentBranch { get; init; }
        public string InitialTab { get; init; } = "newbranch";
    }

    private sealed record SwitchBranchModalState
    {
        public bool IsVisible { get; init; }
        public int RepositoryId { get; init; }
        public int WorkspaceRepositoryId { get; init; }
        public string? RepositoryName { get; init; }
        public string? CurrentBranch { get; init; }
        public string? RepositoryUrl { get; init; }
        public string? InitialTab { get; init; }
    }

    private sealed record UpdateBranchModalState
    {
        public bool IsVisible { get; init; }
        public int RepositoryId { get; init; }
        public string? RepositoryName { get; init; }
        public string? CurrentBranch { get; init; }
        public string? DefaultBranch { get; init; }
        public int CommitsBehind { get; init; }
        public string? GitHubCompareUrl { get; init; }
    }

    private void ShowUpdateBranchModal(int repositoryId)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        var wr = TryGetLink(repositoryId);
        var repo = wr?.Repository;
        if (wr == null || repo == null || string.IsNullOrWhiteSpace(wr.BranchName) || !Allows(wr, RepositoryOperation.UpdateBranchFromDefault))
            return;
        if (!string.IsNullOrWhiteSpace(wr.DefaultBranchName)
            && string.Equals(wr.BranchName, wr.DefaultBranchName, StringComparison.OrdinalIgnoreCase))
            return;

        var repoUrl = RepositoryUrlHelper.GetRepositoryUrl(repo.CloneUrl);
        var currentBranch = wr.BranchName;
        var defaultBranch = wr.DefaultBranchName ?? "default";
        string? compareUrl = null;
        if (!string.IsNullOrWhiteSpace(repoUrl) && !string.IsNullOrWhiteSpace(currentBranch))
        {
            var encBranch = Uri.EscapeDataString(currentBranch);
            var encDefault = Uri.EscapeDataString(defaultBranch);
            compareUrl = $"{repoUrl}/compare/{encBranch}...{encDefault}";
        }

        _updateBranchModal = _updateBranchModal with
        {
            IsVisible = true,
            RepositoryId = repositoryId,
            RepositoryName = repo.RepositoryName,
            CurrentBranch = currentBranch,
            DefaultBranch = defaultBranch,
            CommitsBehind = wr.DefaultBranchBehindCommits ?? 0,
            GitHubCompareUrl = compareUrl
        };
        StateHasChanged();
    }

    private void CloseUpdateBranchModal()
    {
        _updateBranchModal = _updateBranchModal with
        {
            IsVisible = false,
            RepositoryId = 0,
            RepositoryName = null,
            CurrentBranch = null,
            DefaultBranch = null,
            CommitsBehind = 0,
            GitHubCompareUrl = null
        };
    }

    private Task OnUpdateBranchConfirmedAsync()
    {
        var repositoryId = _updateBranchModal.RepositoryId;
        if (workspace == null || repositoryId <= 0)
        {
            CloseUpdateBranchModal();
            return Task.CompletedTask;
        }

        CloseUpdateBranchModal();

        var jobContextId = RequireSelectedContextId();
        var confirmed = Confirmed("update-branch", "Branch was not updated from the default branch", TryGetLink(repositoryId)?.BranchName, repositoryId);
        StartPageJob("Updating 1 repository...", jobContextId, async (job, ct) =>
        {
            var result = await ScopedExecutor.ExecuteAsync<WorkspaceBranchUpdateHandler, UpdateBranchFromDefaultResult>(
                svc => svc.UpdateBranchFromDefaultAsync(WorkspaceId, jobContextId, repositoryId, ct));

            if (result.Success)
                job.ReportProgress("Updated 1 of 1 repositories");

            if (result.HasConflicts)
            {
                var fileList = result.ConflictFiles.Count > 0
                    ? string.Join(", ", result.ConflictFiles)
                    : "unknown files";
                var conflictCount = result.ConflictFiles.Count;
                SayFailed(confirmed, repositoryId,
                    $"Merge conflict in {conflictCount} {(conflictCount == 1 ? "file" : "files")}: {fileList}. " +
                    "Resolve the conflicts in your IDE, then commit.");
            }
            else if (!result.Success)
            {
                SayFailed(confirmed, repositoryId, result.ErrorMessage ?? "Failed to update branch. The GrayMoon Worker may be offline.");
            }
            else
            {
                SafeInvoke(() =>
                {
                    ClearRepositoryError(jobContextId, repositoryId);
                    ToastService.Show($"Branch updated successfully.");
                });
            }
        }, new PageJobOptions
        {
            OnError = ex =>
            {
                Logger.LogError(ex, "Error updating branch from default for repository {RepositoryId}", repositoryId);
                SayFailed(confirmed, repositoryId, "An error occurred while updating branch.");
            }
        });

        return Task.CompletedTask;
    }
}
