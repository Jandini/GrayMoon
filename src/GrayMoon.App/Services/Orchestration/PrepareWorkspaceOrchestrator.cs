using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Orchestration;

/// <summary>
/// Sequences the Prepare Workspace workflow: parallel branch creation with inline state sync (hooks suppressed), then
/// - only when every targeted repository is on the new branch - the dependency update, the push, or both as the
/// shared combined Update and Push. Any branch failure, unknown outcome or cancellation stops the workflow before anything
/// is updated, committed or pushed; branches already created are left as they are.
/// </summary>
public sealed class PrepareWorkspaceOrchestrator(
    IPrepareWorkspacePhases phases,
    ILogger<PrepareWorkspaceOrchestrator> logger)
{
    public const string NoRepositoriesMessage = "Prepare Workspace stopped: no repositories were selected.";

    public const string OnlyReadOnlyRepositoriesMessage = "Prepare Workspace stopped: every selected repository is read only.";

    public const string FetchFailedMessage =
        "Prepare Workspace stopped: the repositories could not all be fetched, so a new branch could start from an old base. Nothing was created.";

    public async Task<PrepareWorkspaceResult> RunAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string newBranchName,
        string baseBranch,
        IReadOnlySet<int>? repositoryIds,
        bool updateDependencies,
        bool pushChanges,
        bool restorePackages,
        string? commitMessage,
        IProgress<OperationProgress>? progress,
        Action<int, string> setRepositoryError,
        Action<int, string> setLevelError,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "PrepareWorkspaceOrchestrator starting for workspace {WorkspaceId}: branch={Branch}, updateDeps={UpdateDeps}, push={Push}, restore={Restore}",
            workspaceId, newBranchName, updateDependencies, pushChanges, restorePackages);

        var sink = new OperationErrorSink(workspaceId, logger, setRepositoryError, setLevelError);

        // An empty selection means everything was deliberately left out; branch creation would read it as "all repos".
        if (repositoryIds is { Count: 0 })
        {
            sink.Level(0, NoRepositoriesMessage);
            return PrepareWorkspaceResult.BranchesFailed(new Dictionary<int, string>());
        }

        // Sync before prepare (plan 4A.1): each new branch starts from origin/<base>, which is only as new as the last
        // fetch. One fetch now; a failure, unknown answer or missing Worker stops here, before any branch exists.
        progress.Report("Fetching the base branches...");
        IReadOnlyDictionary<int, string> fetchErrors;
        try
        {
            fetchErrors = await phases.FetchBasesAsync(workspaceId, contextId, repositoryIds, progress, cancellationToken);
        }
        catch (GrayMoon.Abstractions.Exceptions.WorkerNotConnectedException)
        {
            sink.Level(0, FetchFailedMessage);
            return PrepareWorkspaceResult.BranchesFailed(new Dictionary<int, string>());
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (fetchErrors.Count > 0)
        {
            var failures = fetchErrors.ToDictionary(e => e.Key, e => $"Fetch failed: {e.Value}");
            foreach (var (repoId, msg) in failures)
                sink.Repository(repoId, msg);
            sink.Level(0, FetchFailedMessage);
            logger.LogWarning(
                "PrepareWorkspaceOrchestrator stopped for workspace {WorkspaceId}: the fetch before branch creation failed in {FailedCount} repositories",
                workspaceId, failures.Count);
            return PrepareWorkspaceResult.BranchesFailed(failures);
        }

        progress.Report("Creating branches...");
        var outcome = await phases.CreateBranchesAsync(
            workspaceId, contextId, newBranchName, baseBranch, repositoryIds, progress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // A branch that was already there was checked out as it is: it may not be based on the chosen base. The run
        // goes on, and the result names those repositories so every caller reports it.
        IReadOnlyList<string> alreadyExisted = [.. outcome.AlreadyExistedByRepositoryId.Values.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)];
        if (alreadyExisted.Count > 0)
        {
            logger.LogWarning(
                "PrepareWorkspaceOrchestrator: branch {Branch} already existed in {Count} repositories of workspace {WorkspaceId} and was checked out as it is: {Repositories}",
                newBranchName, alreadyExisted.Count, workspaceId, string.Join(", ", alreadyExisted));
        }

        // A branch whose branch point could not be recorded stays; it is then pushed like a branch GrayMoon did not create.
        foreach (var baselineWarning in outcome.BaselineWarnings)
        {
            logger.LogWarning("PrepareWorkspaceOrchestrator: {Warning}", baselineWarning);
            progress.Report(baselineWarning);
        }

        // Branch gate: every later phase mutates repositories, so all of them must be on the new branch first.
        var branchErrors = GetBranchFailures(repositoryIds, outcome, newBranchName);
        if (branchErrors.Count > 0 || outcome.TargetedRepositoryIds.Count == 0)
        {
            foreach (var (repoId, msg) in branchErrors)
                sink.Repository(repoId, msg);
            var stopMessage = outcome.TargetedRepositoryIds.Count > 0
                ? PrepareWorkspaceResult.BranchesStoppedMessage
                : outcome.Skipped.Count > 0 ? OnlyReadOnlyRepositoriesMessage : NoRepositoriesMessage;
            sink.Level(0, stopMessage);
            logger.LogWarning(
                "PrepareWorkspaceOrchestrator stopped for workspace {WorkspaceId}: branch creation failed in {FailedCount} of {TargetedCount} repositories",
                workspaceId, branchErrors.Count, outcome.TargetedRepositoryIds.Count);
            return PrepareWorkspaceResult.BranchesFailed(branchErrors) with { BranchSkipped = outcome.Skipped, BranchAlreadyExisted = alreadyExisted };
        }

        var noBranchErrors = new Dictionary<int, string>();

        if (updateDependencies && pushChanges)
        {
            var combined = await phases.UpdateAndPushAsync(
                workspaceId,
                contextId,
                commitMessage,
                restorePackages,
                message => progress.Report(message),
                setRepositoryError,
                setLevelError,
                cancellationToken);
            logger.LogInformation("PrepareWorkspaceOrchestrator completed for workspace {WorkspaceId} (combined). Status={Status}", workspaceId, combined.Status);
            return new PrepareWorkspaceResult(true, noBranchErrors, Combined: combined) { BranchSkipped = outcome.Skipped, BranchAlreadyExisted = alreadyExisted };
        }

        DependencyUpdateRunResult? update = null;
        if (updateDependencies)
        {
            progress.Report("Updating dependencies...");
            update = await phases.UpdateDependenciesAsync(
                workspaceId, contextId, repositoryIds, commitMessage, progress, setRepositoryError, setLevelError, cancellationToken);
        }

        logger.LogInformation("PrepareWorkspaceOrchestrator completed for workspace {WorkspaceId}", workspaceId);
        return new PrepareWorkspaceResult(
            true,
            noBranchErrors,
            Update: update,
            PushPending: pushChanges && (update?.Success ?? true))
        {
            BranchSkipped = outcome.Skipped,
            BranchAlreadyExisted = alreadyExisted,
        };
    }

    /// <summary>
    /// Every repository that is not provably on <paramref name="newBranchName"/>: reported failures, requested
    /// repositories that were never attempted, attempts with no reported outcome, and successes whose checked-out
    /// branch is unknown or different.
    /// </summary>
    internal static Dictionary<int, string> GetBranchFailures(
        IReadOnlySet<int>? requestedRepositoryIds,
        BranchCreationOutcome outcome,
        string newBranchName)
    {
        var failures = new Dictionary<int, string>(outcome.ErrorsByRepositoryId);

        if (requestedRepositoryIds != null)
        {
            // A repository the policy left out (read-only) was not attempted on purpose; it is reported as skipped, not failed.
            var skippedIds = outcome.Skipped.Select(skip => skip.RepositoryId).ToHashSet();
            foreach (var repoId in requestedRepositoryIds.Where(id => !outcome.TargetedRepositoryIds.Contains(id) && !skippedIds.Contains(id)))
                failures.TryAdd(repoId, "Branch was not created: the repository was not found in this workspace.");
        }

        foreach (var repoId in outcome.TargetedRepositoryIds)
        {
            if (failures.ContainsKey(repoId))
                continue;

            if (!outcome.CheckedOutBranchByRepositoryId.TryGetValue(repoId, out var checkedOut))
                failures[repoId] = "Branch creation did not report a result for this repository.";
            else if (string.IsNullOrWhiteSpace(checkedOut))
                failures[repoId] = $"Could not confirm that '{newBranchName}' is checked out.";
            else if (!string.Equals(checkedOut, newBranchName, StringComparison.Ordinal))
                failures[repoId] = $"Expected '{newBranchName}' to be checked out, found '{checkedOut}'.";
        }

        return failures;
    }
}
