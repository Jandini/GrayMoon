using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Pages;

/// <summary>
/// "Undo" (discard) actions for unstaged changes only - File, Folder, Repository, multi-selected files,
/// and the whole Changed section. Every entry point shows a destructive-action confirmation modal
/// stating how many files will be discarded before doing any git work. Only the files of that question are discarded: one that
/// came after it was never named, so it stays and the list has it afterwards. Then - unlike the lightweight
/// inline indicator used for single-file Stage/Unstage clicks - every discard runs behind the page's
/// <see cref="StartPageJob"/> strip with an "Undone x of y..." progress message, since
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
    /// confirmation - never from the rendered rows, which lack those of closed folders. While there is a text in the
    /// search, only the files that it found are counted and taken.</summary>
    private async Task ConfirmDiscardFileOrFolderAsync(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, string rowKey)
    {
        if (StartMutation(workspaceRepositoryId) is not { } mutation || !IsWorkingRow(workspaceRepositoryId, rowKey))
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

        var files = paths;
        if (scope != GitChangeOperationScope.ExplicitPaths)
        {
            if (await ReadFilesToUndoAsync(mutation, [repo], scope == GitChangeOperationScope.Folder ? paths[0] : string.Empty) is not [var read])
                return;
            files = read.Paths;
        }

        var (fileCount, details) = scope switch
        {
            GitChangeOperationScope.Repository => BuildRepositoryUndoDetails(repo, files),
            GitChangeOperationScope.Folder => BuildFolderUndoDetails(repo, paths[0], files),
            _ => BuildFileUndoDetails(repo, paths),
        };

        // The paths were read meanwhile: nothing is asked about a page that shows something else by now.
        if (fileCount == 0 || !MayConfirm(mutation))
        {
            return;
        }

        var message = $"Undo changes to {fileCount} file{(fileCount == 1 ? "" : "s")}?";

        ShowConfirm(mutation, message, () => scope == GitChangeOperationScope.Repository
            ? RunRepositoryScopedDiscardJobAsync(mutation, workspaceRepositoryId, files)
            : RunMutationAsync(mutation, workspaceRepositoryId, rowKey, isDiscard: true, async checkout =>
            {
                var result = await DiscardAsync(checkout, scope, paths, files, CancellationToken.None);
                await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage);
            }), "Undo", details, UndoFooterNote, confirmIsDanger: true);
    }

    /// <summary>
    /// The unstaged files of these repositories at or under <paramref name="folderPath"/>, as the question names them: with a search those that it found.
    /// Null when they could not be read, which is said: nothing destructive is asked, or left out without a word, when it is not known what it takes.
    /// </summary>
    private async Task<IReadOnlyList<RepositoryFiles>?> ReadFilesToUndoAsync(PageMutation mutation, IReadOnlyList<WorkspaceGitChangesRepositoryView> repositories, string folderPath)
    {
        if (IsSearched)
        {
            // The buttons are off while this is not known, but a click can be on its way.
            return FoundFiles is { } found
                ? repositories.Select(r => new RepositoryFiles(r.WorkspaceRepositoryId, r.RepositoryName, found.In(r.WorkspaceRepositoryId, isStaged: false, folderPath))).ToList()
                : null;
        }

        try
        {
            var files = new List<RepositoryFiles>();
            foreach (var repo in repositories)
                files.Add(new(repo.WorkspaceRepositoryId, repo.RepositoryName, await GetChangedPathsUnderAsync(mutation, repo, folderPath)));
            return files;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to read Git Changes paths for undo in workspace {WorkspaceId}", mutation.WorkspaceId);
            ToastService.ShowError("Could not read the files to undo.");
            return null;
        }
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

    private Task<GitChangesMutationResult> DiscardAsync(MutationCheckout checkout, GitChangeOperationScope scope, IReadOnlyList<string> paths, IReadOnlyList<string> files, CancellationToken ct) =>
        GitChangesOperations.DiscardAsync(checkout.Mutation.WorkspaceId, checkout.Mutation.ContextId, checkout.RepositoryId, scope, paths, files, ct);

    /// <summary>Repository-scope discard, mirroring <see cref="RunRepositoryScopedMutationJobAsync"/> -
    /// runs as a page job since it can touch every unstaged file/directory
    /// in the repository (via `git clean`/`git restore`).</summary>
    /// <param name="files">Those of the question.</param>
    private Task RunRepositoryScopedDiscardJobAsync(PageMutation mutation, int workspaceRepositoryId, IReadOnlyList<string> files)
    {
        StartPageJob(mutation, "Undoing changes in 1 repository...", OperationDescriptors.ChangesDiscard, async (job, ct) =>
        {
            var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId);
            if (checkout is null)
            {
                await SayFailureAsync(mutation, refusal);
                return;
            }

            var result = await DiscardAsync(checkout, GitChangeOperationScope.Repository, [], files, ct);
            if (result.Success)
                job.ReportProgress("Undone 1 of 1 repositories...");

            // reload:false - StartPageJob itself does the final LoadAsync() once this job
            // body returns, same as the repository-scoped Stage/Unstage job.
            await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage, reload: false);
        });

        return Task.CompletedTask;
    }

    /// <summary>Undo for every unstaged change across every repository in the Changed section - the discard
    /// equivalent of <see cref="StageAllChangedAsync"/>.</summary>
    private async Task ConfirmDiscardAllChangedAsync()
    {
        if (StartMutation() is not { } mutation)
            return;

        var found = FoundFiles;
        if (IsSearched && found is null)
            return;

        var (repositories, leftOut) = SplitSection(isStaged: false, isUndo: true);
        if (repositories.Count == 0)
        {
            if (leftOut.Count > 0)
            {
                ToastService.Show($"Nothing to undo: the repositories with changes are {WorkspaceCommitTargetPlanner.DescribeLocked(leftOut)}. Use Undo on the repository itself.");
            }

            return;
        }

        if (await ReadFilesToUndoAsync(mutation, repositories, string.Empty) is not { } read)
            return;

        // The files were read meanwhile: nothing is asked about a page that shows something else by now.
        var targets = read.Where(r => r.Paths.Count > 0).ToList();
        if (targets.Count == 0 || !MayConfirm(mutation))
            return;

        var fileCount = targets.Sum(r => r.Paths.Count);
        var message = found is null
            ? $"Undo all changes across {targets.Count} repositor{(targets.Count == 1 ? "y" : "ies")} ({fileCount} file{(fileCount == 1 ? "" : "s")})?"
            : $"Undo changes to {fileCount} found file{(fileCount == 1 ? "" : "s")} across {targets.Count} repositor{(targets.Count == 1 ? "y" : "ies")}?";
        var details = new List<ConfirmDetailGroup>
        {
            new("Repositories", targets
                .Select(r => new ConfirmDetailItem(r.RepositoryName, FileCountLabel(r.Paths.Count)))
                .ToList()),
        };
        if (leftOut.Count > 0)
        {
            var lockedText = WorkspaceCommitTargetPlanner.DescribeLocked(leftOut);
            details.Add(new($"{char.ToUpperInvariant(lockedText[0])}{lockedText[1..]}, left as they are", leftOut
                .Select(r => new ConfirmDetailItem(r.RepositoryName, FileCountLabel(found?.In(r.WorkspaceRepositoryId, isStaged: false).Count ?? r.ChangedCount)))
                .ToList()));
        }

        ShowConfirm(mutation, message, () =>
        {
            StartUndoJob(
                mutation,
                $"Undoing changes in {targets.Count} {(targets.Count == 1 ? "repository" : "repositories")}...",
                GitChangeOperationScope.Repository,
                targets);
            return Task.CompletedTask;
        }, "Undo", details, UndoFooterNote, confirmIsDanger: true);
    }

    private void ConfirmDiscardSelected() => ConfirmDiscardFiles(SelectedRows);

    /// <summary>Undo for these files, as the list had them at the click - the discard equivalent of <see cref="StageFiles"/>.
    /// A staged row has no Undo of its own, so those of a mixed selection are left out.</summary>
    private void ConfirmDiscardFiles(IEnumerable<GitChangesTreeRow> files)
    {
        if (StartMutation(RepositoriesOf(files)) is not { } mutation)
            return;

        var targets = ByRepository(files.Where(r => !r.IsStagedSection));
        if (targets.Count == 0)
        {
            return;
        }

        var fileCount = targets.Sum(t => t.Paths.Count);
        var message = $"Undo changes to {fileCount} selected file{(fileCount == 1 ? "" : "s")}?";
        var details = targets
            .Select(t => new ConfirmDetailGroup(t.RepositoryName, CapDetailItems(t.Paths)))
            .ToList();

        ShowConfirm(mutation, message, () =>
        {
            StartUndoJob(mutation, $"Undoing {fileCount} selected file{(fileCount == 1 ? "" : "s")}...", GitChangeOperationScope.ExplicitPaths, targets);
            return Task.CompletedTask;
        }, "Undo", details, UndoFooterNote, confirmIsDanger: true);
    }

    /// <summary>Undo in several repositories, with the limit and the scopes of <see cref="StartStageJob"/>. The targets name the files of the question for both scopes.</summary>
    private void StartUndoJob(PageMutation mutation, string label, GitChangeOperationScope scope, IReadOnlyList<RepositoryFiles> targets)
    {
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

                    var result = await DiscardAsync(checkout, scope, scope == GitChangeOperationScope.Repository ? [] : repo.Paths, repo.Paths, ct);
                    if (result.Success)
                        job.ReportProgress($"Undone {Interlocked.Increment(ref undone)} of {targets.Count} repositories...");

                    var error = $"{repo.RepositoryName}: {result.ErrorMessage ?? "the undo failed."}";
                    await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, error, reload: false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogError(ex, "Undo failed for repository {RepositoryName}", repo.RepositoryName);
                    await SayFailureAsync(mutation, $"{repo.RepositoryName}: the undo failed. See logs for details.");
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);

            if (scope == GitChangeOperationScope.ExplicitPaths)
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
