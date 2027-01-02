using GrayMoon.App.Services;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Components.Pages;

/// <summary>Stage and unstage of a file, a folder or a repository, and what every mutation of the page shares: its checkout, its result and its failure.</summary>
public sealed partial class WorkspaceGitChanges
{
    // While a page job (bulk stage/unstage, commit, manual refresh) is running, disable every action
    // button - not just the affected repository - since only one page job can run at a time anyway.
    private bool IsMutating(int workspaceRepositoryId) => _mutatingRepositoryIds.Contains(workspaceRepositoryId) || IsJobRunning;

    // True only for the exact row (and exact action - Undo vs Stage/Unstage) that was clicked - never its
    // descendants, siblings, the row's other action button, or any other row in the repository.
    // GitChangesTree calls this to decide whether a File/Folder action button shows a spinner instead of
    // its icon.
    private bool IsRowMutating(GitChangesTreeRow row, bool isDiscard) =>
        _mutatingRowKeyByRepository.TryGetValue(row.WorkspaceRepositoryId, out var mutatingKey)
        && row.Key == mutatingKey
        && _mutatingIsDiscardByRepository.GetValueOrDefault(row.WorkspaceRepositoryId) == isDiscard;

    /// <summary>Stage, unstage and undo are for the rows of the working files that are shown, and for no row of a commit.</summary>
    private bool IsWorkingRow(int workspaceRepositoryId, string rowKey) =>
        _page.Stop.IsNow && _rows.Any(r => r.Key == rowKey && r.WorkspaceRepositoryId == workspaceRepositoryId);

    // File and folder scopes are fast, frequent clicks during diff review - keep them on the lightweight
    // inline indicator (_mutatingRepositoryIds) rather than a job. Whole-repository
    // scope stages/unstages every tracked and untracked file in one repository and can take a moment, so
    // it is a job with a strip, as are a commit and the section-wide bulk actions.
    private Task StageAsync(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, string rowKey)
    {
        if (StartMutation(workspaceRepositoryId) is not { } mutation || !IsWorkingRow(workspaceRepositoryId, rowKey))
            return Task.CompletedTask;
        if (!TryTakeFound(workspaceRepositoryId, scope, paths, isStaged: false, out var found))
            return Task.CompletedTask;
        if (scope == GitChangeOperationScope.Repository)
            return RunRepositoryScopedMutationJobAsync(mutation, workspaceRepositoryId, isStage: true, found);

        return RunMutationAsync(mutation, workspaceRepositoryId, rowKey, isDiscard: false, async checkout =>
        {
            var result = await GitChangesOperations.StageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, found ?? paths, CancellationToken.None);
            await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage);
        });
    }

    private Task UnstageAsync(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, string rowKey)
    {
        if (StartMutation(workspaceRepositoryId) is not { } mutation || !IsWorkingRow(workspaceRepositoryId, rowKey))
            return Task.CompletedTask;
        if (!TryTakeFound(workspaceRepositoryId, scope, paths, isStaged: true, out var found))
            return Task.CompletedTask;
        if (scope == GitChangeOperationScope.Repository)
            return RunRepositoryScopedMutationJobAsync(mutation, workspaceRepositoryId, isStage: false, found);

        return RunMutationAsync(mutation, workspaceRepositoryId, rowKey, isDiscard: false, async checkout =>
        {
            var result = await GitChangesOperations.UnstageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, found ?? paths, CancellationToken.None);
            await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage);
        });
    }

    /// <param name="found">With a search the files that it found in the repository, else null.</param>
    private Task RunRepositoryScopedMutationJobAsync(PageMutation mutation, int workspaceRepositoryId, bool isStage, IReadOnlyList<string>? found)
    {
        var (scope, paths) = found is null ? (GitChangeOperationScope.Repository, []) : (FoundScope, found);
        StartPageJob(
            mutation,
            isStage ? "Staging repository..." : "Unstaging repository...",
            isStage ? OperationDescriptors.ChangesStage : OperationDescriptors.ChangesUnstage,
            async (job, ct) =>
            {
                var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId);
                if (checkout is null)
                {
                    await SayFailureAsync(mutation, refusal);
                    return;
                }

                var result = isStage
                    ? await GitChangesOperations.StageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, paths, ct)
                    : await GitChangesOperations.UnstageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, paths, ct);

                // reload:false - StartPageJob itself (dispatcher-marshalled via
                // InvokeAsync) does the final LoadAsync() once this job body returns; calling LoadAsync's
                // StateHasChanged directly from here would run off the Blazor circuit's sync context.
                await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage, reload: false);
            });

        return Task.CompletedTask;
    }

    private async Task RunMutationAsync(PageMutation mutation, int workspaceRepositoryId, string rowKey, bool isDiscard, Func<MutationCheckout, Task> action)
    {
        if (!_mutatingRepositoryIds.Add(workspaceRepositoryId))
        {
            return; // A mutation for this repository is already in flight.
        }

        _mutatingRowKeyByRepository[workspaceRepositoryId] = rowKey;
        _mutatingIsDiscardByRepository[workspaceRepositoryId] = isDiscard;
        StateHasChanged();

        try
        {
            var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId, isWithoutJob: true);
            if (checkout is null)
                await SayFailureAsync(mutation, refusal);
            else
                await action(checkout);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Git Changes mutation failed for workspace-repository {WorkspaceRepositoryId}", workspaceRepositoryId);
            await SayFailureAsync(mutation, "Operation failed. See logs for details.");
        }
        finally
        {
            _mutatingRepositoryIds.Remove(workspaceRepositoryId);
            _mutatingRowKeyByRepository.Remove(workspaceRepositoryId);
            _mutatingIsDiscardByRepository.Remove(workspaceRepositoryId);
            StateHasChanged();
        }

        await SayContextGoneAsync(mutation);
    }

    /// <summary>What a job for several repositories does in one of them. <paramref name="Paths"/> is empty for all of its files; an undo always names them.</summary>
    private sealed record RepositoryFiles(int WorkspaceRepositoryId, string RepositoryName, IReadOnlyList<string> Paths);

    private static IEnumerable<int> RepositoriesOf(IEnumerable<GitChangesTreeRow> files) => files.Select(r => r.WorkspaceRepositoryId);

    /// <summary>With the names as the page shows them at the click. A job does not ask the page: it can show something else by then.</summary>
    private List<RepositoryFiles> ByRepository(IEnumerable<GitChangesTreeRow> files) => files
        .Where(r => r.Kind == GitChangesTreeRowKind.File)
        .GroupBy(r => r.WorkspaceRepositoryId)
        .Select(g => new RepositoryFiles(
            g.Key,
            _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == g.Key)?.RepositoryName ?? $"repository {g.Key}",
            g.Select(r => r.FilePath!).ToList()))
        .ToList();

    private static List<RepositoryFiles> AllFilesOf(IEnumerable<WorkspaceGitChangesRepositoryView> repositories) =>
        repositories.Select(r => new RepositoryFiles(r.WorkspaceRepositoryId, r.RepositoryName, [])).ToList();

    /// <summary>Stages or unstages these files, as the list had them at the click.</summary>
    private void StageFiles(IEnumerable<GitChangesTreeRow> files, bool unstage)
    {
        if (StartMutation(RepositoriesOf(files)) is not { } mutation)
            return;

        var targets = ByRepository(files.Where(r => r.IsStagedSection == unstage));
        if (targets.Count == 0)
            return;

        var fileCount = targets.Sum(t => t.Paths.Count);
        StartStageJob(
            mutation,
            $"{(unstage ? "Unstaging" : "Staging")} {fileCount} selected file{(fileCount == 1 ? "" : "s")}...",
            unstage,
            GitChangeOperationScope.ExplicitPaths,
            targets);
    }

    /// <summary>
    /// Stage or unstage in several repositories, as many at a time as <see cref="GitChangesOptions.MaxParallelRepositoryOperations"/> lets, which is also the
    /// limit of a commit and of a scan. What fails in one of them stops no other one.
    /// </summary>
    /// <param name="scope">The whole repositories, or the paths that the targets name. <see cref="GitChangeOperationScope.ExplicitPaths"/> is the selection, which is done then.</param>
    private void StartStageJob(PageMutation mutation, string label, bool unstage, GitChangeOperationScope scope, IReadOnlyList<RepositoryFiles> targets)
    {
        StartPageJob(mutation, label, unstage ? OperationDescriptors.ChangesUnstage : OperationDescriptors.ChangesStage, async (job, ct) =>
        {
            var outcomes = new RepositoryOutcomes(targets.Select(t => (t.WorkspaceRepositoryId, t.RepositoryName)));
            var completed = 0;
            using var semaphore = new SemaphoreSlim(Math.Max(1, GitChangesOptions.Value.MaxParallelRepositoryOperations));

            var tasks = targets.Select(async repo =>
            {
                try
                {
                    await semaphore.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    outcomes.Failed(repo.WorkspaceRepositoryId, repo.RepositoryName, "Cancelled before it started.");
                    throw;
                }

                try
                {
                    var (checkout, refusal) = await ResolveCheckoutAsync(mutation, repo.WorkspaceRepositoryId);
                    if (checkout is null)
                    {
                        outcomes.Failed(repo.WorkspaceRepositoryId, repo.RepositoryName, refusal);
                        return;
                    }

                    var result = unstage
                        ? await GitChangesOperations.UnstageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, repo.Paths, ct)
                        : await GitChangesOperations.StageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, repo.Paths, ct);

                    await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage, reload: false, showError: false);

                    if (result.Success)
                        outcomes.Succeeded(repo.WorkspaceRepositoryId, repo.RepositoryName);
                    else
                        outcomes.Failed(repo.WorkspaceRepositoryId, repo.RepositoryName, result.ErrorMessage ?? "Operation failed.");
                }
                catch (OperationCanceledException)
                {
                    outcomes.Failed(repo.WorkspaceRepositoryId, repo.RepositoryName, "Cancelled.");
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "{Action} failed for repository {RepositoryName}", unstage ? "Unstage" : "Stage", repo.RepositoryName);
                    outcomes.Failed(repo.WorkspaceRepositoryId, repo.RepositoryName, $"Unexpected error ({ex.GetType().Name}) - see logs.");
                }
                finally
                {
                    semaphore.Release();
                    var done = Interlocked.Increment(ref completed);
                    job.ReportProgress($"{(unstage ? "Unstaged" : "Staged")} {done} of {targets.Count} repositories...");
                }
            });

            await Task.WhenAll(tasks);

            await ReportBulkOutcomesAsync(mutation, job, outcomes, unstage ? "Unstaged" : "Staged", unstage ? "Not unstaged" : "Not staged");
            if (scope == GitChangeOperationScope.ExplicitPaths)
                SafeInvoke(ClearMultiSelection);
        });
    }

    /// <summary>
    /// Persists a mutation's returned snapshot through the same handler used for Worker-pushed
    /// snapshots, so stage/unstage/commit never create a separate optimistic front-end truth - the tree
    /// always re-renders from the persisted SQLite projection, reloaded once the write completes.
    /// <paramref name="reload"/> is false for multi-repository fan-out, which reloads once after every
    /// repository's result has been persisted rather than once per repository.
    /// </summary>
    /// <param name="showError">False for the multi-repository operations, which name the repository and the reason in
    /// their own summary instead of one anonymous toast per failure.</param>
    private async Task PersistMutationResultAsync(MutationCheckout checkout, bool success, GitChangeSnapshot? snapshot, string? errorMessage, bool reload = true, bool showError = true)
    {
        if (success)
        {
            checkout.Mutation.Progress.Done(checkout);
        }
        else if (showError)
        {
            await SayFailureAsync(checkout.Mutation, errorMessage ?? "Operation failed.");
        }

        if (snapshot == null)
        {
            return;
        }

        // The path says which context the snapshot belongs to: it is the one the mutation was made in, resolved before it.
        await GitChangesWriteQueue.EnqueueAndWaitAsync(new GitChangesSnapshotNotification
        {
            WorkspaceId = checkout.Mutation.WorkspaceId,
            RepositoryId = checkout.RepositoryId,
            RepositoryPath = checkout.Path,
            Snapshot = snapshot,
        }, CancellationToken.None);

        if (reload)
            await LoadAsync();
    }

    /// <summary>The checkout a mutation is for, with everything that is needed to reach it and to store what came of it.</summary>
    private sealed record MutationCheckout(PageMutation Mutation, int RepositoryId, string RepositoryName, string Path, WorkerWorkspaceArgs Worker);

    /// <summary>
    /// The checkout in the context of the click, or why there is none. A context that is gone meanwhile is a refusal: the
    /// repository exists in the Workspace too, where nobody asked for anything.
    /// </summary>
    /// <param name="isWithoutJob">A job asked <see cref="HasLeftAsync"/> at its start, and this does it for what has none.</param>
    private async Task<(MutationCheckout? Checkout, string Refusal)> ResolveCheckoutAsync(PageMutation mutation, int workspaceRepositoryId, bool isWithoutJob = false)
    {
        // The click was refused for the same reason; it can have come true since.
        if (mutation.IsFeature && MonitoringPause.IsPaused(mutation.ContextId.Value))
            return (null, PausedReason);

        MutationCheckout checkout;
        try
        {
            if (await ResolveRepositoryAsync(mutation.ContextId, workspaceRepositoryId) is not { } repository)
                return (null, "Repository not found or workspace root is not configured.");

            checkout = new MutationCheckout(
                mutation,
                repository.RepositoryId,
                repository.RepositoryName,
                await PathResolver.GetRepositoryPathAsync(mutation.ContextId, workspaceRepositoryId),
                new WorkerWorkspaceArgs(repository.Root, repository.WorkspaceName, repository.WorkspaceRepositoryName));
        }
        catch (InvalidOperationException ex)
        {
            // A context that is gone has no path, and neither has a repository the Feature does not have. Everything else is
            // an error of its own.
            if (!await IsContextGoneAsync(mutation))
            {
                if (ex is RepositoryNotInFeatureException)
                    return (null, ex.Message);
                throw;
            }

            Logger.LogInformation(ex, "The context {ContextId} was removed before its repository could be found", mutation.ContextId.Value);
            return (null, ContextGoneReason);
        }

        // Asked after everything was read, so what was read was still true.
        if (await IsContextGoneAsync(mutation))
            return (null, ContextGoneReason);
        if (isWithoutJob && await HasLeftAsync(mutation))
            return (null, LeftReason);

        mutation.Progress.Sent(checkout);
        return (checkout, string.Empty);
    }

    /// <summary>For the terminal and the log, beside the name of a repository. The person reads one message for the whole mutation.</summary>
    private const string ContextGoneReason = "This Feature was removed.";

    private const string PausedReason = "GrayMoon is creating or removing these folders. Nothing was changed here.";

    private async Task<bool> IsContextGoneAsync(PageMutation mutation)
    {
        if (mutation.Progress.IsContextGone)
            return true;

        await using var db = await DbContextFactory.CreateDbContextAsync();
        var isThere = await db.WorkspaceFeatureContexts.AsNoTracking()
            .AnyAsync(c => c.WorkspaceFeatureContextId == mutation.ContextId.Value && c.WorkspaceId == mutation.WorkspaceId);
        if (!isThere)
            mutation.Progress.ContextIsGone();
        return !isThere;
    }

    /// <summary>
    /// What went wrong in a mutation, in words for the person. When the context is gone that is the reason for everything that
    /// fails from then on, and <see cref="SayContextGoneAsync"/> says it once. A job keeps the text, and the strip of the page shows it
    /// with the lines of the work (<see cref="SayWhereNoStripIsAsync"/>); a file or a folder has no job, so it has a toast.
    /// </summary>
    private async Task SayFailureAsync(PageMutation mutation, string text)
    {
        if (await IsFoundGoneAsync(mutation))
            return;

        if (mutation.Job is { } job)
            job.ReportFailure(text);
        else
            await InvokeAsync(() => ToastService.ShowError(text));
    }

    /// <summary>
    /// The end of a job with a failure. The strip says it while the person is on this page and in this context. Anywhere else a toast does, and
    /// the strip does not say it again when the person comes back. Where the person is at the end counts: a part can fail long before.
    /// </summary>
    /// <param name="hasNoStrip">The person stopped the job, and the strip goes with such a one.</param>
    private Task SayWhereNoStripIsAsync(PageMutation mutation, BackgroundJobHandle? job, string? text, bool hasNoStrip = false) =>
        text is null || mutation.Progress.IsContextGone ? Task.CompletedTask : InvokeAsync(() =>
        {
            if (!hasNoStrip && !_disposed && _pageContext == (mutation.WorkspaceId, mutation.ContextId))
                return;
            job?.CloseFailure();
            ToastService.ShowError(text);
        });

    /// <summary><see cref="IsContextGoneAsync"/> while something failed already: a question that fails does not replace that failure.</summary>
    private async Task<bool> IsFoundGoneAsync(PageMutation mutation)
    {
        try
        {
            return await IsContextGoneAsync(mutation);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not find out whether the context {ContextId} still exists", mutation.ContextId.Value);
            return false;
        }
    }

    /// <summary>
    /// The last thing a mutation does. On the dispatcher, and also when the page was left meanwhile: the message belongs to the
    /// work and not to the page. How the mutation ended does not depend on it: when it cannot be shown, the log has it.
    /// </summary>
    private async Task SayContextGoneAsync(PageMutation mutation)
    {
        if (!mutation.Progress.IsContextGone)
            return;

        var text = mutation.Progress.ContextGoneText();
        try
        {
            await InvokeAsync(() => ToastService.ShowError(text));
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Could not show the message: {Message}", text);
        }
    }
}
