using System.Diagnostics.CodeAnalysis;
using GrayMoon.App.Models;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.GitHub;

/// <summary>Resolves pull request for a workspace repo's current branch via GitHub API.</summary>
public sealed class GitHubPullRequestService(
    GitHubService gitHubService,
    IOptions<WorkspaceOptions> workspaceOptions,
    ILogger<GitHubPullRequestService> logger)
{
    private int MaxConcurrency => Math.Max(1, workspaceOptions.Value.MaxParallelOperations);

    /// <summary>Fetches PR info for the given repo and branch using the repo's connector. Returns null when not GitHub or no PR; throws when GitHub did not answer or could not be asked.</summary>
    public Task<PullRequestInfo?> GetPullRequestForBranchAsync(Repository repository, Connector? connector, string? branchName, CancellationToken cancellationToken = default)
    {
        if (repository == null)
            return Task.FromResult<PullRequestInfo?>(null);
        return GetPullRequestForBranchAsync(connector, repository.CloneUrl, repository.CloneUrl, branchName, cancellationToken);
    }

    /// <summary>
    /// Fetches the pull request for <paramref name="branchName"/> that lives in <paramref name="targetCloneUrl"/>'s repository,
    /// where the branch itself lives in <paramref name="headCloneUrl"/>'s repository. Both URLs are the same for the cloned repository
    /// itself; for a fork's upstream, target is the parent and head is the fork.
    /// Throws when GitHub did not answer, or could not be asked (no connector, no token, a clone URL that is not GitHub's), so the
    /// caller can tell that from "there is no pull request". A connector of another type has no pull requests: null.
    /// </summary>
    public async Task<PullRequestInfo?> GetPullRequestForBranchAsync(Connector? connector, string? targetCloneUrl, string? headCloneUrl, string? branchName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            return null;
        if (connector is { ConnectorType: not ConnectorType.GitHub })
            return null;
        var (owner, repo) = RequireGitHubRepository(connector, targetCloneUrl);
        var (headOwner, _) = RequireGitHubRepository(connector, headCloneUrl);

        var dto = await gitHubService.GetPullRequestForBranchAsync(connector, owner, repo, headOwner, branchName, cancellationToken);
        if (dto == null)
            return null;

        var mergeable = dto.Mergeable;
        var mergeableState = dto.MergeableState;
        var changedFiles = dto.ChangedFiles;

        var headSha = dto.Head?.Sha;
        if (string.Equals(dto.State, "open", StringComparison.OrdinalIgnoreCase) &&
            (mergeable == null || string.Equals(mergeableState, "unknown", StringComparison.OrdinalIgnoreCase)))
        {
            // The list already answered that the pull request is open. When this read fails, only its mergeability stays unknown.
            var fullPr = await gitHubService.GetPullRequestByNumberAsync(connector, owner, repo, dto.Number, cancellationToken);
            if (fullPr != null)
            {
                mergeable = fullPr.Mergeable;
                mergeableState = fullPr.MergeableState;
                changedFiles = fullPr.ChangedFiles ?? changedFiles;
                if (!string.IsNullOrWhiteSpace(fullPr.Head?.Sha))
                    headSha = fullPr.Head.Sha;
            }
        }

        return Map(dto, mergeable, mergeableState, changedFiles, headSha);
    }

    /// <summary>
    /// Fetches a pull request by number. When <paramref name="headBranch"/> is set, returns null unless the PR's
    /// head ref is that branch, so a leftover merged PR from a previous branch cannot be attributed to the current one.
    /// Used after merge when GitHub has already deleted the head branch and the list-by-head lookup comes back empty.
    /// A number GitHub does not know (404) is null too; every other failure throws.
    /// </summary>
    public Task<PullRequestInfo?> GetPullRequestByNumberAsync(
        Repository repository,
        Connector? connector,
        int prNumber,
        string? headBranch,
        CancellationToken cancellationToken = default)
    {
        if (repository == null)
            return Task.FromResult<PullRequestInfo?>(null);
        return GetPullRequestByNumberAsync(connector, repository.CloneUrl, prNumber, headBranch, cancellationToken);
    }

    /// <summary>Same as the <see cref="Repository"/> overload, for a pull request in the repository at <paramref name="targetCloneUrl"/> (the cloned repository or its upstream).</summary>
    public async Task<PullRequestInfo?> GetPullRequestByNumberAsync(
        Connector? connector,
        string? targetCloneUrl,
        int prNumber,
        string? headBranch,
        CancellationToken cancellationToken = default)
    {
        if (prNumber <= 0)
            return null;
        if (connector is { ConnectorType: not ConnectorType.GitHub })
            return null;
        var (owner, repo) = RequireGitHubRepository(connector, targetCloneUrl);

        var dto = await gitHubService.FindPullRequestByNumberAsync(connector, owner, repo, prNumber, cancellationToken);
        if (dto == null)
            return null;

        if (!string.IsNullOrWhiteSpace(headBranch)
            && !string.IsNullOrWhiteSpace(dto.Head?.Ref)
            && !string.Equals(dto.Head.Ref, headBranch, StringComparison.OrdinalIgnoreCase))
            return null;

        return Map(dto, dto.Mergeable, dto.MergeableState, dto.ChangedFiles, dto.Head?.Sha);
    }

    /// <summary>The owner and repository to ask GitHub about; throws when it cannot be asked. The token is checked by <see cref="GitHubService"/>.</summary>
    private static (string Owner, string Repo) RequireGitHubRepository([NotNull] Connector? connector, string? cloneUrl)
    {
        if (connector == null)
            throw new InvalidOperationException("The repository has no connector, so GitHub cannot be asked about its pull requests.");
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(cloneUrl, out var owner, out var repo) || owner == null || repo == null)
            throw new InvalidOperationException("Could not resolve the GitHub owner/repository from the clone URL.");
        return (owner, repo);
    }

    private static PullRequestInfo Map(GitHubPullRequestDto dto, bool? mergeable, string? mergeableState, int? changedFiles, string? headSha) => new()
    {
        Number = dto.Number,
        State = dto.State ?? string.Empty,
        MergedAt = dto.MergedAt,
        HeadSha = string.IsNullOrWhiteSpace(headSha) ? null : headSha.Trim(),
        HtmlUrl = dto.HtmlUrl ?? string.Empty,
        Mergeable = mergeable,
        MergeableState = mergeableState,
        ChangedFiles = changedFiles
    };

    /// <summary>Closes an open pull request for the given repository. Logs and returns silently on error - callers should not abort on close failure.</summary>
    public async Task ClosePullRequestAsync(Repository repository, Connector? connector, int prNumber, CancellationToken cancellationToken = default)
    {
        if (repository == null || prNumber <= 0)
            return;
        if (connector == null || connector.ConnectorType != ConnectorType.GitHub || string.IsNullOrWhiteSpace(connector.UserToken))
            return;
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(repository.CloneUrl, out var owner, out var repo) || owner == null || repo == null)
            return;

        try
        {
            await gitHubService.ClosePullRequestAsync(connector, owner, repo, prNumber, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "ClosePullRequest failed. Repo={Repo}, PrNumber={PrNumber}", repository.RepositoryName, prNumber);
        }
    }

    /// <summary>Fetches PR info for all workspace repo links in parallel (bounded concurrency). Returns a dictionary keyed by RepositoryId. Throws when a lookup failed.</summary>
    public async Task<IReadOnlyDictionary<int, PullRequestInfo?>> GetPullRequestsForWorkspaceAsync(
        IEnumerable<WorkspaceRepositoryLink> links,
        CancellationToken cancellationToken = default)
    {
        var linkList = links.Where(wr => wr.Repository != null && !string.IsNullOrWhiteSpace(wr.BranchName)).ToList();
        if (linkList.Count == 0)
            return new Dictionary<int, PullRequestInfo?>();

        var result = new Dictionary<int, PullRequestInfo?>();
        using var semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);
        var tasks = linkList.Select(async wr =>
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var repo = wr.Repository!;
                var connector = repo.Connector;
                var pr = await GetPullRequestForBranchAsync(repo, connector, wr.BranchName, cancellationToken);
                lock (result)
                    result[wr.RepositoryId] = pr;
            }
            finally
            {
                semaphore.Release();
            }
        });
        await Task.WhenAll(tasks);
        return result;
    }
}
