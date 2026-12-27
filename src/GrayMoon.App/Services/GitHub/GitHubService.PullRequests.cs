using System.Net;
using System.Text.Json;
using GrayMoon.Abstractions.Models;
using GrayMoon.App.Models;

namespace GrayMoon.App.Services.GitHub;

/// <summary>Pull requests, reviews, merge, teams/collaborators, and check-run status.</summary>
public sealed partial class GitHubService
{
    /// <summary>Gets the pull request for the given branch in the repo, if any. Fetches up to 5 and returns the first one opened by a human (user.type != "Bot"), falling back to the first match when all are bots. Returns null only when GitHub answered and listed none; throws when it did not answer.</summary>
    public Task<GitHubPullRequestDto?> GetPullRequestForBranchAsync(Connector connector, string owner, string repo, string branch, CancellationToken cancellationToken = default) =>
        GetPullRequestForBranchAsync(connector, owner, repo, owner, branch, cancellationToken);

    /// <summary>
    /// Same as the overload without <paramref name="headOwner"/>, but the branch may live in a different repository owner than
    /// the repository that is searched: the pull request is looked up in <c>{owner}/{repo}</c> with head <c>{headOwner}:{branch}</c>.
    /// This is how a fork's branch is found as a pull request into its upstream repository.
    /// Every answer that is not a list throws (any error status, 404 included: a token that lost access to the repository gets
    /// one too; a timeout or network error; a body that is not a list), so a failure is never read as "no pull request".
    /// </summary>
    public async Task<GitHubPullRequestDto?> GetPullRequestForBranchAsync(Connector connector, string owner, string repo, string headOwner, string branch, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (string.IsNullOrWhiteSpace(headOwner))
            throw new ArgumentException("Head owner is required.", nameof(headOwner));
        if (string.IsNullOrWhiteSpace(branch))
            return null;

        EnsureConnectorConfigured(connector);

        var head = $"{Uri.EscapeDataString(headOwner)}:{Uri.EscapeDataString(branch)}";
        var requestUri = $"repos/{owner}/{repo}/pulls?state=all&head={head}&per_page=5";

        var list = await GetETaggedAsync<List<GitHubPullRequestDto>>(connector, requestUri, cancellationToken)
            ?? throw new InvalidOperationException($"GitHub returned an empty response when listing the pull requests of {owner}/{repo}.");

        var matching = list.Where(pr => pr.Head == null || string.Equals(pr.Head.Ref, branch, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matching.Count == 0)
            return null;

        // Prefer a PR opened by a human; fall back to first match if all are bots
        return matching.FirstOrDefault(pr => !string.Equals(pr.User?.Type, "Bot", StringComparison.OrdinalIgnoreCase))
            ?? matching[0];
    }

    /// <summary>
    /// Reads a single pull request by number. Null only when GitHub says there is no such pull request (404); every other
    /// failure throws. A 404 is also what a token without access to the repository gets, so call this only after another read
    /// of the same repository succeeded.
    /// </summary>
    public async Task<GitHubPullRequestDto?> FindPullRequestByNumberAsync(Connector connector, string owner, string repo, int pullNumber, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (pullNumber <= 0)
            return null;

        EnsureConnectorConfigured(connector);

        try
        {
            return await GetETaggedAsync<GitHubPullRequestDto>(connector, $"repos/{owner}/{repo}/pulls/{pullNumber}", cancellationToken)
                ?? throw new InvalidOperationException($"GitHub returned an empty response for pull request {pullNumber} of {owner}/{repo}.");
        }
        catch (GitHubHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// Gets a single pull request by number. Uses GET /repos/{owner}/{repo}/pulls/{pull_number}. Returns null on API error, so null
    /// means "could not be read", never "there is none"; use <see cref="FindPullRequestByNumberAsync"/> where that matters.
    /// </summary>
    public async Task<GitHubPullRequestDto?> GetPullRequestByNumberAsync(Connector connector, string owner, string repo, int pullNumber, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (pullNumber <= 0)
            return null;

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}/pulls/{pullNumber}";

        try
        {
            return await GetETaggedAsync<GitHubPullRequestDto>(connector, requestUri, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "GitHub API get PR by number failed. Owner={Owner}, Repo={Repo}, PullNumber={PullNumber}", owner, repo, pullNumber);
            return null;
        }
    }

    /// <summary>Closes an open pull request via PATCH /repos/{owner}/{repo}/pulls/{pull_number}. Throws on non-success.</summary>
    public async Task ClosePullRequestAsync(
        Connector connector,
        string owner,
        string repo,
        int pullNumber,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (pullNumber <= 0)
            throw new ArgumentOutOfRangeException(nameof(pullNumber));

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}/pulls/{pullNumber}";
        var payload = "{\"state\":\"closed\"}";
        await PatchAsync(connector, requestUri, payload, cancellationToken);
    }

    /// <summary>Updates only the pull request title via PATCH /repos/{owner}/{repo}/pulls/{pull_number}. Throws on non-success.</summary>
    public async Task UpdatePullRequestTitleAsync(
        Connector connector,
        string owner,
        string repo,
        int pullNumber,
        string title,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (pullNumber <= 0)
            throw new ArgumentOutOfRangeException(nameof(pullNumber));
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Title is required.", nameof(title));

        EnsureConnectorConfigured(connector);

        var body = new GitHubUpdatePullRequestTitleRequestDto { Title = title.Trim() };
        var requestUri = $"repos/{owner}/{repo}/pulls/{pullNumber}";
        var payload = JsonSerializer.Serialize(body);
        await PatchAsync(connector, requestUri, payload, cancellationToken);
    }

    /// <summary>Creates a pull request via POST /repos/{owner}/{repo}/pulls. Throws on non-success.</summary>
    public async Task<GitHubPullRequestDto> CreatePullRequestAsync(
        Connector connector,
        string owner,
        string repo,
        GitHubCreatePullRequestRequestDto body,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        ArgumentNullException.ThrowIfNull(body);

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}/pulls";
        var payload = JsonSerializer.Serialize(body);

        var dto = await PostAsync<GitHubPullRequestDto>(connector, requestUri, payload, cancellationToken);
        if (dto == null)
            throw new InvalidOperationException("GitHub returned an empty response when creating a pull request.");
        return dto;
    }

    /// <summary>Requests reviewers via POST /repos/{owner}/{repo}/pulls/{pull_number}/requested_reviewers. Throws on non-success.</summary>
    public async Task RequestReviewersAsync(
        Connector connector,
        string owner,
        string repo,
        int pullNumber,
        IReadOnlyList<string> reviewers,
        IReadOnlyList<string> teamReviewers,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (pullNumber <= 0)
            throw new ArgumentOutOfRangeException(nameof(pullNumber));

        EnsureConnectorConfigured(connector);

        var body = new GitHubRequestReviewersRequestDto
        {
            Reviewers = reviewers?.Where(static r => !string.IsNullOrWhiteSpace(r)).ToList() ?? new List<string>(),
            TeamReviewers = teamReviewers?.Where(static r => !string.IsNullOrWhiteSpace(r)).ToList() ?? new List<string>()
        };
        if (body.Reviewers.Count == 0 && body.TeamReviewers.Count == 0)
            return;

        var requestUri = $"repos/{owner}/{repo}/pulls/{pullNumber}/requested_reviewers";
        var payload = JsonSerializer.Serialize(body);
        await PostAsync(connector, requestUri, payload, cancellationToken);
    }

    /// <summary>Lists teams via GET /repos/{owner}/{repo}/teams. Returns empty list on 403/404.</summary>
    public async Task<List<GitHubTeamDto>> GetTeamsAsync(
        Connector connector,
        string owner,
        string repo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}/teams?per_page=100";

        try
        {
            return await GetAsync<List<GitHubTeamDto>>(connector, requestUri, cancellationToken)
                ?? new List<GitHubTeamDto>();
        }
        catch (GitHubHttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            _logger.LogDebug(ex, "GitHub API list teams failed (treated as empty). Owner={Owner}, Repo={Repo}", owner, repo);
            return new List<GitHubTeamDto>();
        }
    }

    /// <summary>Lists collaborators via GET /repos/{owner}/{repo}/collaborators. Returns empty list on 403/404.</summary>
    public async Task<List<GitHubCollaboratorDto>> GetCollaboratorsAsync(
        Connector connector,
        string owner,
        string repo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}/collaborators?affiliation=all&per_page=100";

        try
        {
            return await GetAsync<List<GitHubCollaboratorDto>>(connector, requestUri, cancellationToken)
                ?? new List<GitHubCollaboratorDto>();
        }
        catch (GitHubHttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            _logger.LogDebug(ex, "GitHub API list collaborators failed (treated as empty). Owner={Owner}, Repo={Repo}", owner, repo);
            return new List<GitHubCollaboratorDto>();
        }
    }

    /// <summary>Gets the repository's permitted merge methods via GET /repos/{owner}/{repo}, ETag-conditional so repeat calls (dialog re-open, in-dialog poll refresh) come back as a cheap 304 when settings haven't changed. Returns null on API error - callers must not assume any method is allowed when this fails.</summary>
    public async Task<GitHubRepositoryMergeSettingsDto?> GetRepositoryMergeSettingsAsync(
        Connector connector,
        string owner,
        string repo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}";

        try
        {
            return await GetETaggedAsync<GitHubRepositoryMergeSettingsDto>(connector, requestUri, cancellationToken, skipRateLimitRetry: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GitHub API get repository merge settings failed. Owner={Owner}, Repo={Repo}", owner, repo);
            return null;
        }
    }

    /// <summary>
    /// The active ruleset rules of a branch via GET /repos/{owner}/{repo}/rules/branches/{branch}, ETag-conditional. A 404 is
    /// an empty list (no rulesets). Null when they cannot be read (for example 403 for a private repository on a plan
    /// without rulesets); the caller says so instead of reading it as "no rules".
    /// </summary>
    public async Task<IReadOnlyList<GitHubBranchRuleDto>?> GetBranchRulesAsync(
        Connector connector,
        string owner,
        string repo,
        string branch,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (string.IsNullOrWhiteSpace(branch))
            throw new ArgumentException("Branch is required.", nameof(branch));

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}/rules/branches/{Uri.EscapeDataString(branch)}?per_page=100";

        try
        {
            return await GetETaggedAsync<List<GitHubBranchRuleDto>>(connector, requestUri, cancellationToken, skipRateLimitRetry: true) ?? [];
        }
        catch (GitHubHttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "GitHub API get branch rules failed. Owner={Owner}, Repo={Repo}, Branch={Branch}", owner, repo, branch);
            return null;
        }
    }

    /// <summary>Lists reviews via GET /repos/{owner}/{repo}/pulls/{pull_number}/reviews, ETag-conditional so repeat calls (dialog re-open, in-dialog poll refresh) come back as a cheap 304 when reviews haven't changed. Returns empty list on API error.</summary>
    public async Task<List<GitHubPullRequestReviewDto>> GetPullRequestReviewsAsync(
        Connector connector,
        string owner,
        string repo,
        int pullNumber,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (pullNumber <= 0)
            return new List<GitHubPullRequestReviewDto>();

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}/pulls/{pullNumber}/reviews?per_page=100";

        try
        {
            return await GetETaggedAsync<List<GitHubPullRequestReviewDto>>(connector, requestUri, cancellationToken, skipRateLimitRetry: true)
                ?? new List<GitHubPullRequestReviewDto>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GitHub API list PR reviews failed. Owner={Owner}, Repo={Repo}, PullNumber={PullNumber}", owner, repo, pullNumber);
            return new List<GitHubPullRequestReviewDto>();
        }
    }

    /// <summary>
    /// Gets the check runs of a commit via GET /repos/{owner}/{repo}/commits/{ref}/check-runs (every page, ETag-conditional, so
    /// a repeated read comes back as a cheap 304). Returns null on API error and when the list could not be read whole -
    /// callers must treat checks as unknown, not as passing.
    /// </summary>
    public Task<List<GitHubCheckRunDto>?> GetCheckRunsForRefAsync(
        Connector connector, string owner, string repo, string sha, CancellationToken cancellationToken = default) =>
        ReadCommitListAsync<GitHubCheckRunsResponse, GitHubCheckRunDto>(
            connector, owner, repo, sha, $"commits/{sha}/check-runs?per_page={CommitListPerPage}",
            r => r.TotalCount, r => r.CheckRuns, r => r.Id, cancellationToken);

    /// <summary>
    /// Gets the workflow runs whose head is a commit, from two lists as <see cref="GetWorkflowRunsForBranchAsync"/> does and for
    /// the same reason: a filtered list (<c>?head_sha=</c>, every page) gets a new run minutes late, the repository's newest runs
    /// have it at once but only the last <see cref="RecentRunsPerPage"/>. A run in both is taken from the newest runs. Null when
    /// either list is unknown, never "no workflow runs". <paramref name="sha"/> is the full SHA.
    /// </summary>
    public async Task<List<GitHubWorkflowRunDto>?> GetWorkflowRunsForCommitAsync(
        Connector connector, string owner, string repo, string sha, CancellationToken cancellationToken = default)
    {
        var ofCommitTask = ReadCommitListAsync<GitHubWorkflowRunsResponse, GitHubWorkflowRunDto>(
            connector, owner, repo, sha, $"actions/runs?head_sha={sha}&per_page={CommitListPerPage}",
            r => r.TotalCount, r => r.WorkflowRuns, r => r.Id, cancellationToken);
        var recentTask = ReadRecentAsync();
        await Task.WhenAll(ofCommitTask, recentTask);
        if (await ofCommitTask is not { } ofCommit || await recentTask is not { } recent)
            return null;

        return [.. recent.Where(r => string.Equals(r.HeadSha, sha, StringComparison.OrdinalIgnoreCase)).Concat(ofCommit).DistinctBy(r => r.Id)];

        async Task<List<GitHubWorkflowRunDto>?> ReadRecentAsync()
        {
            try
            {
                return (await GetRecentRunsAsync(connector, owner, repo, cancellationToken, skipRateLimitRetry: true))?.WorkflowRuns;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "GitHub API newest workflow runs failed. Owner={Owner}, Repo={Repo}", owner, repo);
                return null;
            }
        }
    }
    private const int CommitListPerPage = 100;

    /// <summary>
    /// Reads every page of a list; a page that is not full is the last one. Null when a page failed, when the list changed
    /// between two pages (another total, or an item seen twice), and when fewer items came than <c>total_count</c> names:
    /// an item was then missed. GitHub's total counts what the request lists (measured 2026-12-23), not every attempt.
    /// </summary>
    private async Task<List<TItem>?> ReadCommitListAsync<TResponse, TItem>(
        Connector connector, string owner, string repo, string sha, string path,
        Func<TResponse, int> totalOf, Func<TResponse, List<TItem>> itemsOf, Func<TItem, long> idOf, CancellationToken cancellationToken)
        where TResponse : class
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (string.IsNullOrWhiteSpace(sha))
            return null;

        EnsureConnectorConfigured(connector);

        var requestUri = $"repos/{owner}/{repo}/{path}";
        try
        {
            var all = new List<TItem>();
            var seen = new HashSet<long>();
            int? total = null;
            for (var page = 1; ; page++)
            {
                var response = await GetETaggedAsync<TResponse>(
                    connector, page == 1 ? requestUri : $"{requestUri}&page={page}", cancellationToken, skipRateLimitRetry: true);
                if (response is null)
                    return null;

                var items = itemsOf(response);
                total ??= totalOf(response);
                if (totalOf(response) != total || !items.All(item => seen.Add(idOf(item))))
                {
                    _logger.LogDebug("GitHub API list changed while it was read. Url={Url}, Page={Page}", requestUri, page);
                    return null;
                }

                all.AddRange(items);
                if (items.Count < CommitListPerPage)
                {
                    if (all.Count >= total)
                        return all;
                    _logger.LogDebug("GitHub API list is not whole. Url={Url}, Read={Read}, Total={Total}", requestUri, all.Count, total);
                    return null;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "GitHub API list of a commit failed. Url={Url}", requestUri);
            return null;
        }
    }

    /// <summary>
    /// Merges a pull request via PUT /repos/{owner}/{repo}/pulls/{pull_number}/merge. GitHub is the sole authority on whether
    /// the merge succeeds - this call performs no local mergeability check and passes the expected head <paramref name="expectedHeadSha"/>
    /// (when known) so GitHub rejects (409) if the branch changed since it was last read. Throws <see cref="GitHubHttpRequestException"/>
    /// with GitHub's own message on failure (e.g. 405 not mergeable, 409 sha mismatch/conflict, 404 unknown PR).
    /// </summary>
    public async Task<GitHubMergePullRequestResponseDto> MergePullRequestAsync(
        Connector connector,
        string owner,
        string repo,
        int pullNumber,
        string mergeMethod,
        string? expectedHeadSha,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner is required.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repository is required.", nameof(repo));
        if (pullNumber <= 0)
            throw new ArgumentOutOfRangeException(nameof(pullNumber));
        if (string.IsNullOrWhiteSpace(mergeMethod))
            throw new ArgumentException("Merge method is required.", nameof(mergeMethod));

        EnsureConnectorConfigured(connector);

        var body = new GitHubMergePullRequestRequestDto
        {
            MergeMethod = mergeMethod,
            Sha = string.IsNullOrWhiteSpace(expectedHeadSha) ? null : expectedHeadSha
        };
        var requestUri = $"repos/{owner}/{repo}/pulls/{pullNumber}/merge";
        var payload = JsonSerializer.Serialize(body);

        var dto = await PutAsync<GitHubMergePullRequestResponseDto>(connector, requestUri, payload, cancellationToken);
        if (dto == null)
            throw new InvalidOperationException("GitHub returned an empty response when merging the pull request.");
        return dto;
    }
}
