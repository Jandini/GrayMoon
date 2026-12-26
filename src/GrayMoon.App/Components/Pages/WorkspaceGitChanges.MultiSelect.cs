using GrayMoon.App.Services.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Components.Pages;

public sealed partial class WorkspaceGitChanges
{
    private readonly HashSet<string> _multiSelectedKeys = [];
    private string? _multiSelectAnchorKey;

    private bool IsMultiSelected(GitChangesTreeRow row) => _multiSelectedKeys.Contains(row.Key);

    private void ClearMultiSelection()
    {
        _multiSelectedKeys.Clear();
        _multiSelectAnchorKey = null;
    }

    /// <summary>The names as the page shows them at the click. A job does not ask the page: it can show something else by then.</summary>
    private Dictionary<int, string> NamesOf(IEnumerable<int> workspaceRepositoryIds) => workspaceRepositoryIds.ToDictionary(
        id => id,
        id => _view?.Repositories.FirstOrDefault(r => r.WorkspaceRepositoryId == id)?.RepositoryName ?? $"repository {id}");

    private void StageSelectedAsync() => RunSelectedSectionMutationAsync(unstage: false);

    private void UnstageSelectedAsync() => RunSelectedSectionMutationAsync(unstage: true);

    /// <summary>
    /// Stages/unstages every currently multi-selected File row that belongs to the section matching the
    /// clicked action (Changed for Stage, Staged for Unstage) - rows selected in the other section are
    /// ignored for this click. Groups the selected paths by repository and fans out with the same bounded
    /// concurrency + LoadingOverlay job pattern as <see cref="BulkSectionActionAsync"/>.
    /// </summary>
    private void RunSelectedSectionMutationAsync(bool unstage)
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
            .Where(r => r.Kind == GitChangesTreeRowKind.File
                && r.IsStagedSection == unstage
                && _multiSelectedKeys.Contains(r.Key))
            .GroupBy(r => r.WorkspaceRepositoryId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(r => r.FilePath!).ToList());

        if (targets.Count == 0)
        {
            return;
        }

        var fileCount = targets.Sum(t => t.Value.Count);
        var label = unstage
            ? $"Unstaging {fileCount} selected file{(fileCount == 1 ? "" : "s")}..."
            : $"Staging {fileCount} selected file{(fileCount == 1 ? "" : "s")}...";

        var names = NamesOf(targets.Keys);
        StartPageJob(mutation, label, unstage ? OperationDescriptors.ChangesUnstage : OperationDescriptors.ChangesStage, async (job, ct) =>
        {
            var outcomes = new RepositoryOutcomes(targets.Keys.Select(id => (id, names[id])));
            var completed = 0;
            using var semaphore = new SemaphoreSlim(Math.Max(1, GitChangesOptions.Value.MaxParallelRepositoryOperations));

            var tasks = targets.Select(async kvp =>
            {
                var (workspaceRepositoryId, paths) = (kvp.Key, kvp.Value);
                var name = names[workspaceRepositoryId];
                try
                {
                    await semaphore.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    outcomes.Failed(workspaceRepositoryId, name, "Cancelled before it started.");
                    throw;
                }

                try
                {
                    var (checkout, refusal) = await ResolveCheckoutAsync(mutation, workspaceRepositoryId);
                    if (checkout is null)
                    {
                        outcomes.Failed(workspaceRepositoryId, name, refusal);
                        return;
                    }

                    var result = unstage
                        ? await GitChangesOperations.UnstageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, GitChangeOperationScope.ExplicitPaths, paths, ct)
                        : await GitChangesOperations.StageAsync(mutation.WorkspaceId, mutation.ContextId, checkout.RepositoryId, GitChangeOperationScope.ExplicitPaths, paths, ct);

                    await PersistMutationResultAsync(checkout, result.Success, result.Snapshot, result.ErrorMessage, reload: false, showError: false);

                    if (result.Success)
                        outcomes.Succeeded(workspaceRepositoryId, name);
                    else
                        outcomes.Failed(workspaceRepositoryId, name, result.ErrorMessage ?? "Operation failed.");
                }
                catch (OperationCanceledException)
                {
                    outcomes.Failed(workspaceRepositoryId, name, "Cancelled.");
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Multi-select {Action} failed for workspace-repository {WorkspaceRepositoryId}", unstage ? "unstage" : "stage", workspaceRepositoryId);
                    outcomes.Failed(workspaceRepositoryId, name, $"Unexpected error ({ex.GetType().Name}) - see logs.");
                }
                finally
                {
                    semaphore.Release();
                    var done = Interlocked.Increment(ref completed);
                    job.ReportProgress(unstage
                        ? $"Unstaged {done} of {targets.Count} repositories..."
                        : $"Staged {done} of {targets.Count} repositories...");
                }
            });

            await Task.WhenAll(tasks);

            await ReportBulkOutcomesAsync(mutation, job, outcomes, unstage ? "Unstaged" : "Staged", unstage ? "Not unstaged" : "Not staged");
            SafeInvoke(ClearMultiSelection);
        });
    }
}
