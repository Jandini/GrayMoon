using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// "Undo" (discard) actions for unstaged changes only - File, Folder, Repository, multi-selected files,
/// and the whole Changed section. Every entry point shows a destructive-action confirmation modal
/// stating how many files will be discarded before doing any git work, then - unlike the lightweight
/// inline indicator used for single-file Stage/Unstage clicks - every discard runs behind the page's
/// <see cref="StartPageJob"/> LoadingOverlay/terminal with a "Reverting x of y..." progress message, since
/// discard is destructive and should always give the user visible feedback while it runs. Reuses
/// <see cref="PersistMutationResultAsync"/> so discard's resulting snapshot flows through the same
/// write-queue pipeline as every other Git Changes mutation and cannot race with them (only one page job
/// runs at a time).
/// </summary>
public sealed partial class WorkspaceGitChanges
{
    private const int ConfirmDetailItemCap = 10;
    private const string UndoFooterNote = "This cannot be undone.";

    private ConfirmModalState _confirmModal = new();

    private void CloseConfirmModal()
    {
        _confirmModal = _confirmModal with
        {
            IsVisible = false,
            ButtonText = "Yes",
            Mutation = null,
            PendingAction = null,
            Details = Array.Empty<ConfirmDetailGroup>(),
            FooterNote = null,
            ConfirmIsDanger = false,
        };
        StateHasChanged();
    }

    private async Task OnConfirmModalYesAsync()
    {
        var action = MayConfirm(_confirmModal.Mutation) ? _confirmModal.PendingAction : null;
        CloseConfirmModal();
        if (action != null)
        {
            await action();
        }
    }

    private void ShowConfirm(
        PageMutation mutation,
        string message,
        Func<Task> onConfirm,
        string confirmButtonText = "Yes",
        IReadOnlyList<ConfirmDetailGroup>? details = null,
        string? footerNote = null,
        bool confirmIsDanger = false)
    {
        _confirmModal = _confirmModal with
        {
            IsVisible = true,
            Message = message,
            ButtonText = confirmButtonText,
            Mutation = mutation,
            PendingAction = onConfirm,
            Details = details ?? Array.Empty<ConfirmDetailGroup>(),
            FooterNote = footerNote,
            ConfirmIsDanger = confirmIsDanger,
        };
        StateHasChanged();
    }

    /// <summary>Undo for a single File (<see cref="GitChangeOperationScope.ExplicitPaths"/>), Folder, or
    /// Repository row. Computes the affected file count from the persisted view before asking for
    /// confirmation - never from the rendered/filtered tree - so the count is accurate even under an
    /// active filter.</summary>
    private async Task ConfirmDiscardFileOrFolderAsync(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, string rowKey)
    {
        if (StartMutation() is not { } mutation)
            return;

        if (WorkerNotice.RefuseIfUnavailable())
            return;

        if (IsMutating(workspaceRepositoryId))
        {
            return;
        }

        var repo = _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == workspaceRepositoryId);
        if (repo == null)
        {
            return;
        }

        IReadOnlyList<string> affectedFiles = [];
        if (scope != GitChangeOperationScope.ExplicitPaths)
        {
            try
            {
                affectedFiles = await GetChangedPathsUnderAsync(
                    mutation, repo, scope == GitChangeOperationScope.Folder ? paths[0] : string.Empty);
            }
            catch (Exception ex)
            {
                // Never confirm (or silently skip) a destructive action without knowing what it will touch.
                Logger.LogWarning(ex, "Failed to read Git Changes paths for undo in workspace {WorkspaceId}", WorkspaceId);
                ToastService.ShowError("Could not read the files to undo.");
                return;
            }
        }

        var (fileCount, details) = scope switch
        {
            GitChangeOperationScope.Repository => BuildRepositoryUndoDetails(repo, affectedFiles),
            GitChangeOperationScope.Folder => BuildFolderUndoDetails(repo, paths[0], affectedFiles),
            _ => BuildFileUndoDetails(repo, paths),
        };

        // The paths were read meanwhile: nothing is asked about a page that shows something else by now.
        if (fileCount == 0 || !MayConfirm(mutation))
        {
            return;
        }

        var message = $"Undo changes to {fileCount} file{(fileCount == 1 ? "" : "s")}?";

        ShowConfirm(mutation, message, () => scope == GitChangeOperationScope.Repository
            ? RunRepositoryScopedDiscardJobAsync(mutation, workspaceRepositoryId)
            : RunMutationAsync(mutation, workspaceRepositoryId, rowKey, isDiscard: true, async checkout =>
            {
                var result = await DiscardAsync(checkout, scope, paths, CancellationToken.None);
                await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage);
            }), "Undo", details, UndoFooterNote, confirmIsDanger: true);
    }

    /// <summary>
    /// Every unstaged path in <paramref name="repo"/> at or under <paramref name="folderPath"/> (empty = whole
    /// repository). Summary mode reads Layer B because the circuit holds no entries; the list is transient.
    /// </summary>
    private async Task<IReadOnlyList<string>> GetChangedPathsUnderAsync(PageMutation mutation, WorkspaceGitChangesRepositoryView repo, string folderPath)
    {
        if (_hydrationMode == GitChangesHydrationMode.Summary
            && repo.Changes.Count == 0)
        {
            return await ReadService.GetEntryPathsAsync(
                mutation.WorkspaceId, mutation.ContextId, repo.WorkspaceRepositoryId, isStagedSection: false, folderPath, CancellationToken.None);
        }

        return repo.Changes
            .Where(c => c.IsChanged && (folderPath.Length == 0 || IsUnderFolder(c.Path, folderPath)))
            .Select(c => c.Path)
            .ToList();
    }

    private static (int FileCount, IReadOnlyList<ConfirmDetailGroup> Details) BuildRepositoryUndoDetails(
        WorkspaceGitChangesRepositoryView repo,
        IReadOnlyList<string> files)
    {
        IReadOnlyList<ConfirmDetailGroup> details =
        [
            new("Repository", [new ConfirmDetailItem(repo.RepositoryName, FileCountLabel(files.Count))]),
            new("Files", CapDetailItems(files)),
        ];
        return (files.Count, details);
    }

    private static (int FileCount, IReadOnlyList<ConfirmDetailGroup> Details) BuildFolderUndoDetails(
        WorkspaceGitChangesRepositoryView repo,
        string folderPath,
        IReadOnlyList<string> files)
    {
        var lastSegment = LastPathSegment(folderPath);
        var folderItem = lastSegment == folderPath
            ? new ConfirmDetailItem(folderPath)
            : new ConfirmDetailItem(lastSegment, folderPath);
        IReadOnlyList<ConfirmDetailGroup> details =
        [
            new("Repository", [new ConfirmDetailItem(repo.RepositoryName)]),
            new("Folder", [folderItem]),
            new("Files", CapDetailItems(files)),
        ];
        return (files.Count, details);
    }

    private static (int FileCount, IReadOnlyList<ConfirmDetailGroup> Details) BuildFileUndoDetails(
        WorkspaceGitChangesRepositoryView repo,
        IReadOnlyList<string> paths)
    {
        IReadOnlyList<ConfirmDetailGroup> details =
        [
            new("Repository", [new ConfirmDetailItem(repo.RepositoryName)]),
            new(paths.Count == 1 ? "File" : "Files", CapDetailItems(paths)),
        ];
        return (paths.Count, details);
    }

    private static bool IsUnderFolder(string path, string folderPath) =>
        path == folderPath || path.StartsWith(folderPath + "/", StringComparison.Ordinal);

    private static string LastPathSegment(string path)
    {
        var normalized = path.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized[(slash + 1)..] : normalized;
    }

    private static string FileCountLabel(int count) =>
        $"{count} file{(count == 1 ? "" : "s")}";

    private static IReadOnlyList<ConfirmDetailItem> CapDetailItems(IReadOnlyList<string> texts)
    {
        if (texts.Count > ConfirmDetailItemCap)
        {
            return [new ConfirmDetailItem(FileCountLabel(texts.Count))];
        }

        return texts.Select(t => new ConfirmDetailItem(t)).ToList();
    }

    private Task<GitChangesMutationResult> DiscardAsync(MutationCheckout checkout, GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken ct) =>
        GitChangesOperations.DiscardAsync(checkout.Mutation.WorkspaceId, checkout.Mutation.ContextId, checkout.RepositoryId, scope, paths, ct);

    /// <summary>Repository-scope discard, mirroring <see cref="RunRepositoryScopedMutationJobAsync"/> -
    /// runs behind the page's LoadingOverlay/terminal job since it can touch every unstaged file/directory
    /// in the repository (via `git clean`/`git restore`).</summary>
    private Task RunRepositoryScopedDiscardJobAsync(PageMutation mutation, int workspaceRepositoryId)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;

        if (IsJobRunning)
        {
            return Task.CompletedTask;
        }

        StartPageJob(mutation, "Undoing changes in 1 repository...", OperationDescriptors.ChangesDiscard, async (job, ct) =>
        {
            var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId);
            if (checkout is null)
            {
                await SayFailureAsync(mutation, refusal);
                return;
            }

            var result = await DiscardAsync(checkout, GitChangeOperationScope.Repository, [], ct);
            if (result.Success)
                job.ReportProgress("Undone 1 of 1 repositories...");

            // reload:false - StartPageJob's own ReloadOnSuccess does the final LoadAsync() once this job
            // body returns, same as the repository-scoped Stage/Unstage job.
            await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage, reload: false);
        });

        return Task.CompletedTask;
    }

    /// <summary>Undo for every unstaged change across every repository in the Changed section - the discard
    /// equivalent of <see cref="StageAllChangedAsync"/>. Same bounded fan-out idiom (shared
    /// <see cref="GitChangesOptions"/> concurrency limit, LoadingOverlay job) as <see cref="BulkSectionActionAsync"/>.</summary>
    private void ConfirmDiscardAllChanged()
    {
        if (StartMutation() is not { } mutation)
            return;

        if (WorkerNotice.RefuseIfUnavailable())
            return;

        // Undo across all repositories never touches one that is read only or on a tag; its own Undo action still does.
        var plan = WorkspaceDiscardTargetPlanner.PlanAll(_view?.Repositories ?? []);
        var leftOut = plan.LeftOut;
        var targets = plan.Targets.ToList();
        if (IsJobRunning)
        {
            return;
        }

        if (targets.Count == 0)
        {
            if (leftOut.Count > 0)
            {
                ToastService.Show($"Nothing to undo: the repositories with changes are {WorkspaceCommitTargetPlanner.DescribeLocked(leftOut)}. Use Undo on the repository itself.");
            }

            return;
        }

        var fileCount = targets.Sum(r => r.ChangedCount);
        var message = $"Undo all changes across {targets.Count} repositor{(targets.Count == 1 ? "y" : "ies")} ({fileCount} file{(fileCount == 1 ? "" : "s")})?";
        var details = new List<ConfirmDetailGroup>
        {
            new("Repositories", targets
                .Select(r => new ConfirmDetailItem(r.RepositoryName, FileCountLabel(r.ChangedCount)))
                .ToList()),
        };
        if (leftOut.Count > 0)
        {
            var lockedText = WorkspaceCommitTargetPlanner.DescribeLocked(leftOut);
            details.Add(new($"{char.ToUpperInvariant(lockedText[0])}{lockedText[1..]}, left as they are", leftOut
                .Select(r => new ConfirmDetailItem(r.RepositoryName, FileCountLabel(r.ChangedCount)))
                .ToList()));
        }

        ShowConfirm(mutation, message, () =>
        {
            RunDiscardAllChangedJob(mutation, targets);
            return Task.CompletedTask;
        }, "Undo", details, UndoFooterNote, confirmIsDanger: true);
    }

    private void RunDiscardAllChangedJob(PageMutation mutation, List<WorkspaceGitChangesRepositoryView> targets)
    {
        if (IsJobRunning)
        {
            return;
        }

        var label = $"Undoing changes in {targets.Count} {(targets.Count == 1 ? "repository" : "repositories")}...";

        StartPageJob(mutation, label, OperationDescriptors.ChangesDiscard, async (job, ct) =>
        {
            var undone = 0;
            using var semaphore = new SemaphoreSlim(Math.Max(1, GitChangesOptions.Value.MaxParallelRepositoryOperations));

            var tasks = targets.Select(async repo =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    var (checkout, refusal) = await ResolveCheckoutAsync(mutation, repo.WorkspaceRepositoryId);
                    if (checkout is null)
                    {
                        await SayFailureAsync(mutation, $"{repo.RepositoryName}: {refusal}");
                        return;
                    }

                    var result = await DiscardAsync(checkout, GitChangeOperationScope.Repository, [], ct);
                    if (result.Success)
                        job.ReportProgress($"Undone {Interlocked.Increment(ref undone)} of {targets.Count} repositories...");

                    var error = $"{repo.RepositoryName}: {result.ErrorMessage ?? "the undo failed."}";
                    await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, error, reload: false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogError(ex, "Discard-all-changed failed for repository {RepositoryName}", repo.RepositoryName);
                    await SayFailureAsync(mutation, $"{repo.RepositoryName}: the undo failed. See logs for details.");
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);
        });
    }

    /// <summary>Undo for every currently multi-selected unstaged File row - the discard equivalent of
    /// <see cref="RunSelectedSectionMutationAsync"/>. Multi-selection only ever contains unstaged rows for
    /// discard since the undo icon does not exist on Staged rows, so no section filter is needed here.</summary>
    private void ConfirmDiscardSelected()
    {
        if (StartMutation() is not { } mutation)
            return;

        if (WorkerNotice.RefuseIfUnavailable())
            return;

        if (IsJobRunning)
        {
            return;
        }

        var targets = _rows
            .Where(r => r.Kind == GitChangesTreeRowKind.File && !r.IsStagedSection && _multiSelectedKeys.Contains(r.Key))
            .GroupBy(r => r.WorkspaceRepositoryId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(r => r.FilePath!).ToList());

        if (targets.Count == 0)
        {
            return;
        }

        var fileCount = targets.Sum(t => t.Value.Count);
        var message = $"Undo changes to {fileCount} selected file{(fileCount == 1 ? "" : "s")}?";
        var names = NamesOf(targets.Keys);
        var details = targets
            .Select(kvp => new ConfirmDetailGroup(names[kvp.Key], CapDetailItems(kvp.Value)))
            .ToList();

        ShowConfirm(mutation, message, () =>
        {
            RunDiscardSelectedJob(mutation, targets, names);
            return Task.CompletedTask;
        }, "Undo", details, UndoFooterNote, confirmIsDanger: true);
    }

    private void RunDiscardSelectedJob(PageMutation mutation, Dictionary<int, IReadOnlyList<string>> targets, IReadOnlyDictionary<int, string> names)
    {
        if (IsJobRunning)
        {
            return;
        }

        var fileCount = targets.Sum(t => t.Value.Count);
        var label = $"Undoing {fileCount} selected file{(fileCount == 1 ? "" : "s")}...";

        StartPageJob(mutation, label, OperationDescriptors.ChangesDiscard, async (job, ct) =>
        {
            var undone = 0;
            using var semaphore = new SemaphoreSlim(Math.Max(1, GitChangesOptions.Value.MaxParallelRepositoryOperations));

            var tasks = targets.Select(async kvp =>
            {
                var (workspaceRepositoryId, paths) = (kvp.Key, kvp.Value);
                await semaphore.WaitAsync(ct);
                try
                {
                    var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId);
                    if (checkout is null)
                    {
                        await SayFailureAsync(mutation, $"{names[workspaceRepositoryId]}: {refusal}");
                        return;
                    }

                    var result = await DiscardAsync(checkout, GitChangeOperationScope.ExplicitPaths, paths, ct);
                    if (result.Success)
                        job.ReportProgress($"Undone {Interlocked.Increment(ref undone)} of {targets.Count} repositories...");

                    var error = $"{names[workspaceRepositoryId]}: {result.ErrorMessage ?? "the undo failed."}";
                    await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, error, reload: false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogError(ex, "Multi-select discard failed for workspace-repository {WorkspaceRepositoryId}", workspaceRepositoryId);
                    await SayFailureAsync(mutation, $"{names[workspaceRepositoryId]}: the undo failed. See logs for details.");
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);

            SafeInvoke(ClearMultiSelection);
        });
    }

    private sealed record ConfirmModalState
    {
        public bool IsVisible { get; init; }
        public string Message { get; init; } = "";
        public string ButtonText { get; init; } = "Yes";
        public IReadOnlyList<ConfirmDetailGroup> Details { get; init; } = Array.Empty<ConfirmDetailGroup>();
        public string? FooterNote { get; init; }
        public bool ConfirmIsDanger { get; init; }
        public PageMutation? Mutation { get; init; }
        public Func<Task>? PendingAction { get; init; }
    }
}
