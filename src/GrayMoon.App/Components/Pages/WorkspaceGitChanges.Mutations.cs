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

    // File and folder scopes are fast, frequent clicks during diff review - keep them on the lightweight
    // inline indicator (_mutatingRepositoryIds) rather than the full LoadingOverlay. Whole-repository
    // scope stages/unstages every tracked and untracked file in one repository and can take a moment, so
    // it gets the same overlay+terminal treatment as commit and the section-wide bulk actions.
    private Task StageAsync(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, string rowKey)
    {
        if (StartMutation() is not { } mutation)
            return Task.CompletedTask;
        if (scope == GitChangeOperationScope.Repository)
            return RunRepositoryScopedMutationJobAsync(mutation, workspaceRepositoryId, isStage: true);

        return RunMutationAsync(mutation, workspaceRepositoryId, rowKey, isDiscard: false, async checkout =>
        {
            var result = await GitChangesOperations.StageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, paths, CancellationToken.None);
            await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage);
        });
    }

    private Task UnstageAsync(int workspaceRepositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, string rowKey)
    {
        if (StartMutation() is not { } mutation)
            return Task.CompletedTask;
        if (scope == GitChangeOperationScope.Repository)
            return RunRepositoryScopedMutationJobAsync(mutation, workspaceRepositoryId, isStage: false);

        return RunMutationAsync(mutation, workspaceRepositoryId, rowKey, isDiscard: false, async checkout =>
        {
            var result = await GitChangesOperations.UnstageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, scope, paths, CancellationToken.None);
            await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage);
        });
    }

    private Task RunRepositoryScopedMutationJobAsync(PageMutation mutation, int workspaceRepositoryId, bool isStage)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return Task.CompletedTask;

        if (IsJobRunning)
        {
            return Task.CompletedTask;
        }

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
                    ? await GitChangesOperations.StageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, GitChangeOperationScope.Repository, [], ct)
                    : await GitChangesOperations.UnstageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, GitChangeOperationScope.Repository, [], ct);

                // reload:false - StartPageJob's own ReloadOnSuccess (properly dispatcher-marshalled via
                // InvokeAsync) does the final LoadAsync() once this job body returns; calling LoadAsync's
                // StateHasChanged directly from here would run off the Blazor circuit's sync context.
                await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage, reload: false);
            });

        return Task.CompletedTask;
    }

    private async Task RunMutationAsync(PageMutation mutation, int workspaceRepositoryId, string rowKey, bool isDiscard, Func<MutationCheckout, Task> action)
    {
        if (WorkerNotice.RefuseIfUnavailable())
            return;

        if (!_mutatingRepositoryIds.Add(workspaceRepositoryId))
        {
            return; // A mutation for this repository is already in flight.
        }

        _mutatingRowKeyByRepository[workspaceRepositoryId] = rowKey;
        _mutatingIsDiscardByRepository[workspaceRepositoryId] = isDiscard;
        StateHasChanged();

        try
        {
            var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId);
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
    private async Task<(MutationCheckout? Checkout, string Refusal)> ResolveCheckoutAsync(PageMutation mutation, int workspaceRepositoryId)
    {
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

        mutation.Progress.Sent(checkout);
        return (checkout, string.Empty);
    }

    /// <summary>For the terminal and the log, beside the name of a repository. The person reads one message for the whole mutation.</summary>
    private const string ContextGoneReason = "This Feature was removed.";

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
    /// fails from then on, and <see cref="SayContextGoneAsync"/> says it once.
    /// </summary>
    private async Task SayFailureAsync(PageMutation mutation, string text)
    {
        if (!await IsFoundGoneAsync(mutation))
            await InvokeAsync(() => ToastService.ShowError(text));
    }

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
