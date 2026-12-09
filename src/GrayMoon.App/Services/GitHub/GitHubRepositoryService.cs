using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.GitHub;

public sealed class GitHubRepositoryService(
    ConnectorRepository connectorRepository,
    GitHubRepositoryRepository repositoryRepository,
    GitHubService gitHubService,
    IOptions<WorkspaceOptions> workspaceOptions,
    ILogger<GitHubRepositoryService> logger) : IRepositoryCatalogRefresher
{
    public async Task<List<GitHubRepositoryEntry>> GetRepositoriesAsync()
    {
        var persisted = await repositoryRepository.GetAllEntriesAsync();
        if (persisted.Count > 0)
        {
            return persisted;
        }

        await RefreshRepositoriesAsync();
        return await repositoryRepository.GetAllEntriesAsync();
    }

    public async Task<List<GitHubRepositoryEntry>> GetPersistedRepositoriesAsync()
    {
        return await repositoryRepository.GetAllEntriesAsync();
    }

    public async Task<RefreshRepositoriesResult> RefreshRepositoriesAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("User triggered fetch repositories from GitHub");
        var allFetched = new List<Repository>();
        var connectorErrors = new List<ConnectorFetchError>();
        var uniqueCloneUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connectors = await connectorRepository.GetAllAsync();
        var activeConnectors = connectors.Where(connector => connector.IsActive && connector.ConnectorType == ConnectorType.GitHub).ToList();

        progress?.Report(0);

        // Connectors are fetched in parallel, so every touch of the shared clone-url set and of the progress
        // callback goes through one lock.
        var sharedStateLock = new object();
        var batchProgress = progress == null ? null : new Progress<IReadOnlyList<GitHubRepositoryDto>>(batch =>
        {
            lock (sharedStateLock)
            {
                foreach (var repo in batch)
                {
                    var url = (repo.CloneUrl ?? string.Empty).Trim();
                    if (!string.IsNullOrWhiteSpace(url))
                        uniqueCloneUrls.Add(url);
                }
                progress.Report(uniqueCloneUrls.Count);
            }
        });

        // Read once, before the parallel fan-out: the repository repository shares this scoped DbContext.
        var knownForkParents = await repositoryRepository.GetKnownForkParentsAsync(cancellationToken);

        using var gate = new SemaphoreSlim(Math.Max(1, workspaceOptions.Value.MaxParallelOperations));
        var fetches = await Task.WhenAll(activeConnectors.Select(connector =>
            FetchConnectorAsync(connector, gate, batchProgress, sharedStateLock, uniqueCloneUrls, progress, knownForkParents, cancellationToken)));

        // Apply the results in connector order. The status writes share this service's scoped DbContext, so they stay sequential.
        HashSet<int>? connectorIdsWithStoredRepositories = null;
        var incompleteConnectorIds = new HashSet<int>();
        for (var i = 0; i < activeConnectors.Count; i++)
        {
            var connector = activeConnectors[i];
            var fetch = fetches[i];
            if (fetch.ErrorMessage == null)
            {
                allFetched.AddRange(fetch.Repositories);
                if (fetch.SsoOmittedOrganizations != null)
                {
                    // GitHub left organizations out (X-GitHub-SSO: partial-results). What came back is merged, but
                    // nothing the list did not return is evidence of anything: none of the connector's stored
                    // repositories is deleted or marked missing from the provider.
                    incompleteConnectorIds.Add(connector.ConnectorId);
                    logger.LogWarning(
                        "Connector {ConnectorName} returned an incomplete repository list: {OrganizationCount} organization(s) need the token authorized for SSO. Its repositories that were not returned were left unchanged.",
                        connector.ConnectorName, fetch.SsoOmittedOrganizationCount);
                    connectorErrors.Add(new ConnectorFetchError
                    {
                        ConnectorName = connector.ConnectorName,
                        Message = $"GitHub left out the repositories of {fetch.SsoOmittedOrganizations}: the token must be authorized for their single sign-on. "
                            + "Repositories of this connector that were not returned were left unchanged. Test the connector in Edit for the Authorize SSO link."
                    });
                    continue;
                }

                if (fetch.Repositories.Count > 0)
                    continue;

                // A 200 with an empty list is what a token that lost its organization grant returns. It is no
                // evidence that the stored repositories are gone, so the merge leaves them alone (it only cleans
                // up for a connector that returned at least one repository) and the user is told.
                connectorIdsWithStoredRepositories ??= await repositoryRepository.GetConnectorIdsWithRepositoriesAsync(cancellationToken);
                if (connectorIdsWithStoredRepositories.Contains(connector.ConnectorId))
                {
                    logger.LogWarning(
                        "Connector {ConnectorName} returned no repositories in the repository refresh. Its stored repositories were left unchanged.",
                        connector.ConnectorName);
                    connectorErrors.Add(new ConnectorFetchError
                    {
                        ConnectorName = connector.ConnectorName,
                        Message = "The connector returned no repositories. Its stored repositories were left unchanged. Check what the token can access."
                    });
                }

                continue;
            }

            // A connector that did not answer is skipped: it contributes no repositories and so, in the merge,
            // no deletions either. Its stored repositories, links and rows stay as they are.
            logger.LogWarning(
                "Connector {ConnectorName} skipped in the repository refresh: {Reason}. Its stored repositories were left unchanged.",
                connector.ConnectorName, fetch.ErrorMessage);
            connectorErrors.Add(new ConnectorFetchError
            {
                ConnectorName = connector.ConnectorName,
                Message = $"Skipped: {fetch.ErrorMessage} Its repositories were left unchanged."
            });
            await connectorRepository.UpdateStatusAsync(connector.ConnectorId, "Error", fetch.ErrorMessage);
        }

        IReadOnlyList<RenamedRepositoryInfo> renamedRepositories = [];
        IReadOnlyDictionary<int, int> mergedIdMap = new Dictionary<int, int>();
        IReadOnlyList<KeptRepositoryInfo> keptMissingFromProvider = [];
        if (allFetched.Count > 0)
        {
            var mergeResult = await repositoryRepository.MergeRepositoriesAsync(allFetched, incompleteConnectorIds);
            renamedRepositories = mergeResult.Renames;
            mergedIdMap = mergeResult.MergedRepositoryIdMap;
            keptMissingFromProvider = mergeResult.KeptMissingFromProvider;
        }

        return new RefreshRepositoriesResult
        {
            ConnectorErrors = connectorErrors,
            RenamedRepositories = renamedRepositories,
            MergedRepositoryIdMap = mergedIdMap,
            KeptMissingFromProvider = keptMissingFromProvider
        };
    }

    /// <summary>
    /// Fills <see cref="Repository.ParentCloneUrl"/> for every fork in <paramref name="repositories"/>. The list endpoint does not return the
    /// parent, so a stored parent is reused (zero extra calls on a normal refresh) and only forks with an unknown parent are asked about,
    /// with bounded concurrency. A failed lookup leaves the parent empty (it is retried on the next fetch) and never fails the fetch.
    /// </summary>
    private async Task ResolveForkParentsAsync(
        Connector connector,
        IReadOnlyList<Repository> repositories,
        IReadOnlyDictionary<(int ConnectorId, long ProviderRepositoryId), string> knownForkParents,
        CancellationToken cancellationToken)
    {
        var pending = new List<Repository>();
        foreach (var repository in repositories.Where(r => r.IsFork))
        {
            if (knownForkParents.TryGetValue((repository.ConnectorId, repository.GitHubRepositoryId), out var known))
                repository.ParentCloneUrl = known;
            else
                pending.Add(repository);
        }

        if (pending.Count == 0)
            return;

        using var gate = new SemaphoreSlim(Math.Max(1, workspaceOptions.Value.MaxParallelOperations));
        await Task.WhenAll(pending.Select(async repository =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(repository.CloneUrl, out var owner, out var name) || owner == null || name == null)
                    return;
                repository.ParentCloneUrl = await gitHubService.GetForkParentCloneUrlAsync(connector, owner, name, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not resolve the fork parent for {Owner}/{Repository} on connector {ConnectorName}", repository.OrgName, repository.RepositoryName, connector.ConnectorName);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private async Task<ConnectorFetch> FetchConnectorAsync(
        Connector connector,
        SemaphoreSlim gate,
        IProgress<IReadOnlyList<GitHubRepositoryDto>>? batchProgress,
        object sharedStateLock,
        HashSet<string> uniqueCloneUrls,
        IProgress<int>? progress,
        IReadOnlyDictionary<(int ConnectorId, long ProviderRepositoryId), string> knownForkParents,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var listing = await gitHubService.GetRepositoriesAsync(connector, progress: null, batchProgress, cancellationToken);
            string? ssoOmitted = null;
            if (listing.IsIncomplete)
            {
                var organizations = await gitHubService.GetSsoOrganizationsAsync(connector, listing.SsoOmittedOrganizationIds, cancellationToken);
                ssoOmitted = GitHubSsoHeader.DescribeOrganizations(organizations, listing.SsoOmittedOrganizationIds.Count);
            }

            var persisted = listing.Repositories.Select(repo => new Repository
            {
                ConnectorId = connector.ConnectorId,
                OrgName = repo.Owner?.Login,
                RepositoryName = repo.Name,
                Visibility = repo.Private ? "Private" : "Public",
                Archived = repo.Archived,
                CloneUrl = (repo.CloneUrl ?? string.Empty).Trim(),
                GitHubRepositoryId = repo.Id,
                NodeId = string.IsNullOrWhiteSpace(repo.NodeId) ? null : repo.NodeId,
                Topics = repo.Topics != null && repo.Topics.Count > 0
                    ? string.Join(",", repo.Topics.Where(t => !string.IsNullOrWhiteSpace(t)))
                    : null,
                IsFork = repo.Fork
            }).ToList();

            await ResolveForkParentsAsync(connector, persisted, knownForkParents, cancellationToken);

            lock (sharedStateLock)
            {
                foreach (var r in persisted)
                {
                    if (!string.IsNullOrWhiteSpace(r.CloneUrl))
                        uniqueCloneUrls.Add(r.CloneUrl);
                }
                progress?.Report(uniqueCloneUrls.Count);
            }

            return new ConnectorFetch(persisted, null)
            {
                SsoOmittedOrganizations = ssoOmitted,
                SsoOmittedOrganizationCount = listing.SsoOmittedOrganizationIds.Count
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading repositories for connector {ConnectorName}", connector.ConnectorName);
            var message = ex is InvalidOperationException ? ex.Message : "Failed to fetch repositories. Please check the connector configuration.";
            return new ConnectorFetch([], message);
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed record ConnectorFetch(List<Repository> Repositories, string? ErrorMessage)
    {
        /// <summary>The organizations GitHub left out for SSO, as display text; null when the list was complete.</summary>
        public string? SsoOmittedOrganizations { get; init; }

        public int SsoOmittedOrganizationCount { get; init; }
    }
}
