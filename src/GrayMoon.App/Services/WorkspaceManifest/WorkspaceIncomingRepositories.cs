using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.GitHub;
using GrayMoon.Application;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.WorkspaceManifest;

// Inside the namespace, so the manifest records bind to the types and not to this namespace.
using GrayMoon.Common.Manifest;

/// <summary>
/// Adds the repositories a Workspace definition lists and the Workspace does not have (issue 590). Sync and Pull
/// call <see cref="AddAsync"/> after their own work through <c>WorkspaceSyncOperations</c>; the drift banner asks
/// <see cref="DescribeAsync"/> for its text. Every database change uses a factory-created context.
/// </summary>
public sealed class WorkspaceIncomingRepositories(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceManifestService manifestService,
    IRepositoryCatalogRefresher catalogRefresher,
    ILogger<WorkspaceIncomingRepositories> logger) : IWorkspaceIncomingRepositories
{
    /// <summary>The message the Repositories page shows while it fetches, so the overlay reads the same here.</summary>
    public const string FetchingMessage = "Fetching repositories...";

    /// <summary>
    /// The overlay text while the repositories of the definition are added. It names no repository (issue 603):
    /// the names are in the result and on the rows that appear.
    /// </summary>
    public const string AddingMessage = "Adding missing repositories...";

    /// <summary>The overlay text while the added repositories are synced (cloned): how many are there, of how many.</summary>
    public static string AddedMessage(int added, int total) =>
        $"Added {added} of {total} {(total == 1 ? "repository" : "repositories")}...";

    /// <summary>
    /// The progress of the first sync of the added repositories, in the words of this step: the sync reports
    /// "Synchronized x of y", and the overlay shows "Added x of y repositories...". A report without a count is passed on.
    /// </summary>
    public static IProgress<OperationProgress>? AddedProgress(IProgress<OperationProgress>? progress) =>
        progress is null ? null : new AddedRepositoriesProgress(progress);

    private sealed class AddedRepositoriesProgress(IProgress<OperationProgress> inner) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) =>
            inner.Report(value is { Completed: { } completed, Total: { } total }
                ? new OperationProgress(AddedMessage(completed, total), completed, total)
                : value);
    }

    public const string FeatureExistsReason =
        "a Feature exists. The repositories of a Workspace cannot change until its Features are removed.";

    public static string NoConnectorReason(string host) => $"no active connector for {host} is configured.";

    public static string NotReturnedReason(string host) =>
        $"the connector for {host} did not return it. Check what its token can access.";

    public static string ConnectorErrorReason(string connectorName, string error) =>
        $"connector {connectorName} reported an error: {error.Trim().TrimEnd('.')}.";

    public static string FetchFailedReason(string error) =>
        $"fetching repositories failed: {error.Trim().TrimEnd('.')}.";

    public static string FolderNameTakenReason(string folderName) =>
        $"a repository with the folder name {folderName} is already in this Workspace.";

    public async Task<IncomingRepositoriesResult> AddAsync(
        int workspaceId,
        IReadOnlyCollection<int>? handledRepositoryIds = null,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await AddCoreAsync(workspaceId, handledRepositoryIds, progress, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Adding the repositories of the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
            return new IncomingRepositoriesResult
            {
                Warnings = [$"The repositories of the Workspace definition could not be checked: {ex.Message}"],
            };
        }
    }

    public async Task<string?> DescribeAsync(int workspaceId, WorkspaceManifestDrift drift, CancellationToken cancellationToken = default)
    {
        if (drift.IncomingRepositories.Count == 0)
            return null;

        var candidates = await ClassifyAsync(workspaceId, drift.IncomingRepositories, fetchError: null, cancellationToken);
        var parts = new List<string>();

        var pending = candidates.Where(c => c.State == CandidateState.Known).Select(c => c.DisplayName).ToList();
        if (pending.Count > 0)
            parts.Add($"Sync adds {Names(pending)}.");

        // One sentence per reason, in the order the definition lists the repositories.
        foreach (var group in candidates.Where(c => c.Reason is not null).GroupBy(c => c.Reason!, StringComparer.Ordinal))
            parts.Add($"{Names(group.Select(c => c.DisplayName).ToList())} could not be added: {group.Key}");

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    public async Task<string?> DescribeMissingAsync(int workspaceId, IReadOnlyCollection<int> handledRepositoryIds, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await HandledTheDefinitionAsync(workspaceId, handledRepositoryIds, cancellationToken))
                return null;

            var missing = (await manifestService.DetectDriftAsync(workspaceId, cancellationToken)).AddedRepositories;
            return missing.Count == 0
                ? null
                : $"The Workspace definition now also lists {Names(missing)}. Run Sync to add {(missing.Count == 1 ? "it" : "them")}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The repositories of the Workspace definition could not be read. WorkspaceId={WorkspaceId}", workspaceId);
            return $"The repositories of the Workspace definition could not be checked: {ex.Message}";
        }
    }

    /// <summary>The definition can only have changed when the operation touched the repository that holds it.</summary>
    private async Task<bool> HandledTheDefinitionAsync(int workspaceId, IReadOnlyCollection<int>? handledRepositoryIds, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspaceRepositoryId = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && l.Role == WorkspaceRepositoryRole.Workspace)
            .Select(l => (int?)l.RepositoryId)
            .FirstOrDefaultAsync(cancellationToken);
        return workspaceRepositoryId is not null
            && (handledRepositoryIds is null || handledRepositoryIds.Contains(workspaceRepositoryId.Value));
    }

    private async Task<IncomingRepositoriesResult> AddCoreAsync(
        int workspaceId,
        IReadOnlyCollection<int>? handledRepositoryIds,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!await HandledTheDefinitionAsync(workspaceId, handledRepositoryIds, cancellationToken))
            return IncomingRepositoriesResult.None;

        var drift = await manifestService.DetectDriftAsync(workspaceId, cancellationToken);
        if (drift.IncomingRepositories.Count == 0)
            return IncomingRepositoriesResult.None;

        var candidates = await ClassifyAsync(workspaceId, drift.IncomingRepositories, fetchError: null, cancellationToken);

        // The fetch runs only when it can change the answer: a repository GrayMoon does not know, on a host it has a
        // connector for. A known repository needs no fetch, and one without a connector cannot be found by it.
        string? fetchError = null;
        if (candidates.Any(c => c.State == CandidateState.NotReturned))
        {
            progress.Report(FetchingMessage);
            try
            {
                await catalogRefresher.RefreshRepositoriesAsync(new FetchProgress(progress), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The repository fetch for the Workspace definition failed. WorkspaceId={WorkspaceId}", workspaceId);
                fetchError = FetchFailedReason(ex.Message);
            }

            candidates = await ClassifyAsync(workspaceId, drift.IncomingRepositories, fetchError, cancellationToken);
        }

        var known = candidates.Where(c => c.State == CandidateState.Known).ToList();
        if (known.Count > 0)
            progress.Report(AddingMessage);

        var added = known.Count == 0 ? [] : await LinkAsync(workspaceId, known, cancellationToken);
        var warnings = new List<string>();
        if (added.Count > 0)
        {
            logger.LogInformation(
                "Persistence: saved WorkspaceRepository links. Action=AddIncomingRepositories, WorkspaceId={WorkspaceId}, Added={AddedCount}, RepositoryIds=[{RepositoryIds}]",
                workspaceId, added.Count, string.Join(", ", added.Select(c => c.RepositoryId)));

            // The definition's version files of a repository that was not linked were skipped until now.
            var merged = await manifestService.MergeVersionFilesFromDefinitionAsync(workspaceId, cancellationToken);
            if (!merged.Success)
                warnings.Add($"The version files of the Workspace definition were not imported: {merged.Error}");

            // Membership changed: the new folders must be ignored by the Workspace repository. The definition itself
            // is not written. When everything was added it already matches; when not, a write would drop what is missing.
            var gitIgnore = await manifestService.WriteManagedGitIgnoreAsync(workspaceId, cancellationToken);
            if (!gitIgnore.Success)
                warnings.Add($"Could not update .gitignore in the Workspace repository: {gitIgnore.Error}");

            await manifestService.DetectDriftAsync(workspaceId, cancellationToken);

            // Read once more, so what was not linked (a Feature created meanwhile) carries its real reason.
            candidates = await ClassifyAsync(workspaceId, drift.IncomingRepositories, fetchError, cancellationToken);
        }

        return new IncomingRepositoriesResult
        {
            AddedRepositoryIds = added.Select(c => c.RepositoryId!.Value).ToList(),
            AddedNames = added.Select(c => c.DisplayName).ToList(),
            NotAdded = candidates
                .Where(c => c.Reason is not null)
                .Select(c => new IncomingRepositoryNotAdded(c.DisplayName, c.Reason!))
                .ToList(),
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Links the known candidates as Source repositories. Read, decide and save in one factory context, repeated when
    /// another writer linked the same repository first; a Feature created since the classification adds nothing.
    /// </summary>
    private Task<List<Candidate>> LinkAsync(int workspaceId, IReadOnlyList<Candidate> known, CancellationToken cancellationToken) =>
        DbWriteConflict.RetryAsync(
            async () =>
            {
                await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
                if (await db.WorkspaceFeatures.AnyAsync(f => f.WorkspaceId == workspaceId, cancellationToken))
                    return [];

                var linkedIds = (await db.WorkspaceRepositories
                        .AsNoTracking()
                        .Where(l => l.WorkspaceId == workspaceId)
                        .Select(l => l.RepositoryId)
                        .ToListAsync(cancellationToken))
                    .ToHashSet();
                var knownIds = known.Select(c => c.RepositoryId!.Value).ToList();
                var storedIds = (await db.Repositories
                        .AsNoTracking()
                        .Where(r => knownIds.Contains(r.RepositoryId))
                        .Select(r => r.RepositoryId)
                        .ToListAsync(cancellationToken))
                    .ToHashSet();

                var linked = new List<Candidate>();
                foreach (var candidate in known)
                {
                    var repositoryId = candidate.RepositoryId!.Value;
                    if (!storedIds.Contains(repositoryId) || !linkedIds.Add(repositoryId))
                        continue;

                    // Set before the first Sync, so a read only repository is never cloned as a writable one. The
                    // definition's state is the shared state; this computer's overrides are reconciled afterwards.
                    db.WorkspaceRepositories.Add(WorkspaceReferenceProjection.NewSource(workspaceId, repositoryId, candidate.Entry.IsReference));
                    linked.Add(candidate);
                }

                if (linked.Count > 0)
                    await db.SaveChangesAsync(cancellationToken);
                return linked;
            },
            cancellationToken);

    private enum CandidateState
    {
        /// <summary>In the stored repository list and free to link.</summary>
        Known,
        /// <summary>Known, but not to be linked now (a Feature exists, the folder name is taken).</summary>
        Blocked,
        /// <summary>Not known, and no active connector covers its host: a fetch cannot find it.</summary>
        NoConnector,
        /// <summary>Not known, although a connector covers its host: a fetch may find it.</summary>
        NotReturned,
    }

    /// <summary><see cref="Reason"/> is null for <see cref="CandidateState.Known"/> and set for every other state.</summary>
    private sealed record Candidate(
        WorkspaceManifestIncomingRepository Entry,
        string DisplayName,
        CandidateState State,
        int? RepositoryId,
        string? Reason);

    /// <summary>
    /// What can be done with each incoming repository, from what is stored now. A repository that is already linked
    /// (the Workspace repository listed as its own Source, or an entry listed twice) is left out.
    /// </summary>
    private async Task<List<Candidate>> ClassifyAsync(
        int workspaceId,
        IReadOnlyList<WorkspaceManifestIncomingRepository> incoming,
        string? fetchError,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var hasFeatures = await db.WorkspaceFeatures.AnyAsync(f => f.WorkspaceId == workspaceId, cancellationToken);
        var linked = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && l.Repository != null)
            .Select(l => new { l.RepositoryId, l.Repository!.RepositoryName })
            .ToListAsync(cancellationToken);
        var linkedIds = linked.Select(l => l.RepositoryId).ToHashSet();
        var folderNames = linked.Select(l => l.RepositoryName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var connectorsByHost = (await db.Connectors
                .AsNoTracking()
                .Where(c => c.RemovedAtUtc == null && c.IsActive && c.ConnectorType == ConnectorType.GitHub)
                .OrderBy(c => c.ConnectorName)
                .ToListAsync(cancellationToken))
            .GroupBy(
                c => RepositoryUrlIdentity.NormalizeConnectorUrl(RepositoryUrlHelper.GetWebRootFromConnectorApiBase(c.ApiBaseUrl)),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        // A repository whose connector was removed has no token to clone with, so it does not count as known.
        var catalog = new Dictionary<string, (int RepositoryId, string RepositoryName)>(StringComparer.OrdinalIgnoreCase);
        var stored = await db.Repositories
            .AsNoTracking()
            .Where(r => r.Connector != null && r.Connector.RemovedAtUtc == null)
            .OrderBy(r => r.RepositoryId)
            .Select(r => new { r.RepositoryId, r.RepositoryName, r.CloneUrl })
            .ToListAsync(cancellationToken);
        foreach (var repository in stored)
            catalog.TryAdd(RepositoryUrlIdentity.NormalizeRepositoryUrl(repository.CloneUrl), (repository.RepositoryId, repository.RepositoryName));

        var candidates = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in incoming)
        {
            var key = RepositoryUrlIdentity.NormalizeRepositoryUrl(entry.RepositoryUrl);
            if (!seen.Add(key))
                continue;

            var displayName = RestoreDefinitionEvaluator.RepositoryDisplayName(
                new WorkspaceManifestRepository(entry.Name, entry.RepositoryUrl, entry.ConnectorUrl));

            if (catalog.TryGetValue(key, out var known))
            {
                if (linkedIds.Contains(known.RepositoryId))
                    continue;

                if (hasFeatures)
                    candidates.Add(new Candidate(entry, displayName, CandidateState.Blocked, known.RepositoryId, FeatureExistsReason));
                else if (!folderNames.Add(known.RepositoryName))
                    candidates.Add(new Candidate(entry, displayName, CandidateState.Blocked, known.RepositoryId, FolderNameTakenReason(known.RepositoryName)));
                else
                    candidates.Add(new Candidate(entry, displayName, CandidateState.Known, known.RepositoryId, null));
                continue;
            }

            if (hasFeatures)
            {
                candidates.Add(new Candidate(entry, displayName, CandidateState.Blocked, null, FeatureExistsReason));
                continue;
            }

            var connectorKey = ConnectorKey(entry, key);
            var host = RestoreDefinitionEvaluator.ConnectorDisplayName(connectorKey);
            if (!connectorsByHost.TryGetValue(connectorKey, out var connectors))
            {
                candidates.Add(new Candidate(entry, displayName, CandidateState.NoConnector, null, NoConnectorReason(host)));
                continue;
            }

            var failed = connectors.FirstOrDefault(c =>
                string.Equals(c.Status, "Error", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.LastError));
            var reason = fetchError
                ?? (failed is null ? NotReturnedReason(host) : ConnectorErrorReason(failed.ConnectorName, failed.LastError!));
            candidates.Add(new Candidate(entry, displayName, CandidateState.NotReturned, null, reason));
        }

        return candidates;
    }

    /// <summary>The connector identity of an entry: its <c>connectorUrl</c>, else scheme and host of its repository URL.</summary>
    private static string ConnectorKey(WorkspaceManifestIncomingRepository entry, string normalizedRepositoryUrl)
    {
        var fromEntry = RepositoryUrlIdentity.NormalizeConnectorUrl(entry.ConnectorUrl);
        if (fromEntry.Length > 0)
            return fromEntry;

        return Uri.TryCreate(normalizedRepositoryUrl, UriKind.Absolute, out var uri)
            ? RepositoryUrlIdentity.NormalizeConnectorUrl(uri.GetLeftPart(UriPartial.Authority))
            : string.Empty;
    }

    private static string Names(IReadOnlyList<string> names)
    {
        var listed = string.Join(", ", names.Take(WorkspaceManifestDrift.MaxNamedRepositories));
        var more = names.Count - WorkspaceManifestDrift.MaxNamedRepositories;
        return more > 0 ? $"{listed} and {more} more" : listed;
    }

    /// <summary>Turns the fetch's repository count into the messages the Repositories page shows. Reports in the caller's order.</summary>
    private sealed class FetchProgress(IProgress<OperationProgress>? progress) : IProgress<int>
    {
        public void Report(int count) =>
            progress.Report(count == 0
                ? FetchingMessage
                : $"Fetched {count} {(count == 1 ? "repository" : "repositories")}");
    }
}
