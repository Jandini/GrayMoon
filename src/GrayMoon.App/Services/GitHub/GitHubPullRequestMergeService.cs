using GrayMoon.App.Models;

namespace GrayMoon.App.Services.GitHub;

/// <summary>Title/branches/conflicts fields resolved by the fast snapshot phase - just one (now ETag-conditional) GitHub call, everything the dialog's header and Conflicts row need.</summary>
public sealed record PullRequestMergeSnapshot(
    int Number,
    string Title,
    string HeadRef,
    string BaseRef,
    string? HeadSha,
    string HtmlUrl,
    int? ChangedFiles,
    bool? Mergeable,
    string? MergeableState);

/// <summary>Reviews/checks/allowed-methods fields resolved by the background review-details phase (the 3-call `Task.WhenAll` fan-out).</summary>
public sealed record PullRequestMergeReviewData(
    int ApprovedCount,
    int ChangesRequestedCount,
    IReadOnlyList<string> OutstandingReviewers,
    IReadOnlyList<string> ApprovedByUsers,
    bool HasReviewerComments,
    ChecksSummary Checks,
    IReadOnlyList<MergeMethod> AllowedMergeMethods,
    MergeMethod? DefaultMergeMethod);

/// <summary>
/// Assembles a fresh, on-demand mergeability snapshot for the merge confirmation dialog and performs the merge itself.
/// Every call in this service hits GitHub live (ETag-conditional, never served from an app-level read cache) so the
/// dialog and the merge action always reflect GitHub's current authoritative state - branch protection, required
/// reviews, checks, conflicts, and merge queues are never re-derived locally; a cheap 304 is still a live answer,
/// just one that costs almost nothing when nothing changed.
/// </summary>
public sealed class GitHubPullRequestMergeService(
    GitHubService gitHubService,
    IGitHubRateLimitTracker rateLimitTracker,
    ILogger<GitHubPullRequestMergeService> logger)
{
    private static readonly MergeMethod[] DefaultMethodPriority = [MergeMethod.Squash, MergeMethod.Merge, MergeMethod.Rebase];

    /// <summary>
    /// How long the review details (read again on every refresh of the dialog and every poll of a merge run) do not ask
    /// again for rulesets that could not be read: a private repository on a plan without rulesets answers 403 each time.
    /// </summary>
    private static readonly TimeSpan UnreadableRulesRetry = TimeSpan.FromMinutes(10);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _unreadableRules = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Fetches everything the merge dialog needs in one call (used by the periodic silent in-dialog refresh, which has no spinner to split around). Returns null when the repository/connector is not GitHub-backed or the PR cannot be found.</summary>
    public async Task<PullRequestMergeDetails?> GetMergeDetailsAsync(
        Repository repository,
        Connector? connector,
        int prNumber,
        bool hasUncommittedChanges = false,
        int uncommittedChangesCount = 0,
        int unpushedCommitsCount = 0,
        int incomingCommitsCount = 0,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetPullRequestSnapshotAsync(repository, connector, prNumber, cancellationToken);
        if (snapshot == null)
            return null;

        var review = await GetMergeReviewDetailsInternalAsync(repository, connector, prNumber, snapshot.HeadSha, cancellationToken);
        if (review == null)
            return null;

        return new PullRequestMergeDetails
        {
            Number = snapshot.Number,
            Title = snapshot.Title,
            HeadRef = snapshot.HeadRef,
            BaseRef = snapshot.BaseRef,
            HeadSha = snapshot.HeadSha,
            HtmlUrl = snapshot.HtmlUrl,
            ChangedFiles = snapshot.ChangedFiles,
            Mergeable = snapshot.Mergeable,
            MergeableState = snapshot.MergeableState,
            ApprovedCount = review.ApprovedCount,
            ChangesRequestedCount = review.ChangesRequestedCount,
            OutstandingReviewers = review.OutstandingReviewers,
            ApprovedByUsers = review.ApprovedByUsers,
            HasReviewerComments = review.HasReviewerComments,
            Checks = review.Checks,
            AllowedMergeMethods = review.AllowedMergeMethods,
            DefaultMergeMethod = review.DefaultMergeMethod,
            HasUncommittedChanges = hasUncommittedChanges,
            UncommittedChangesCount = uncommittedChangesCount,
            UnpushedCommitsCount = unpushedCommitsCount,
            IncomingCommitsCount = incomingCommitsCount
        };
    }

    /// <summary>
    /// Fast phase: just the (ETag-conditional) PR-by-number call, returning title/branches/conflicts - everything
    /// the dialog's header, title/branches row, and Conflicts row need. Returns null when the repository/connector
    /// is not GitHub-backed or the PR cannot be found.
    /// </summary>
    public async Task<PullRequestMergeSnapshot?> GetPullRequestSnapshotAsync(
        Repository repository,
        Connector? connector,
        int prNumber,
        CancellationToken cancellationToken = default)
    {
        if (repository == null || prNumber <= 0)
            return null;
        if (connector == null || connector.ConnectorType != ConnectorType.GitHub || string.IsNullOrWhiteSpace(connector.UserToken))
            return null;
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(repository.CloneUrl, out var owner, out var repo) || owner == null || repo == null)
            return null;

        var pr = await gitHubService.GetPullRequestByNumberAsync(connector, owner, repo, prNumber, cancellationToken);
        if (pr == null)
            return null;

        return new PullRequestMergeSnapshot(
            pr.Number,
            pr.Title ?? string.Empty,
            pr.Head?.Ref ?? string.Empty,
            pr.Base?.Ref ?? string.Empty,
            pr.Head?.Sha,
            pr.HtmlUrl ?? string.Empty,
            pr.ChangedFiles,
            pr.Mergeable,
            pr.MergeableState);
    }

    /// <summary>
    /// Background phase: the reviews/repo-settings/checks fan-out (all now ETag-conditional), returning approvals/
    /// outstanding reviewers/checks summary/allowed merge methods. Requires <paramref name="headSha"/> from a prior
    /// <see cref="GetPullRequestSnapshotAsync"/> call for the checks lookup. Returns null only when the repository/
    /// connector is not GitHub-backed (mirrors the snapshot phase's own guard).
    /// </summary>
    public async Task<PullRequestMergeReviewData?> GetMergeReviewDetailsAsync(
        Repository repository,
        Connector? connector,
        int prNumber,
        string? headSha,
        CancellationToken cancellationToken = default) =>
        await GetMergeReviewDetailsInternalAsync(repository, connector, prNumber, headSha, cancellationToken);

    private async Task<PullRequestMergeReviewData?> GetMergeReviewDetailsInternalAsync(
        Repository? repository,
        Connector? connector,
        int prNumber,
        string? headSha,
        CancellationToken cancellationToken)
    {
        if (repository == null || prNumber <= 0)
            return null;
        if (connector == null || connector.ConnectorType != ConnectorType.GitHub || string.IsNullOrWhiteSpace(connector.UserToken))
            return null;
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(repository.CloneUrl, out var owner, out var repo) || owner == null || repo == null)
            return null;

        // RequestedReviewers isn't returned by the reviews endpoint, only by the PR-by-number payload - re-fetched
        // here (ETag-cheap, usually a 304 right after the snapshot phase already pulled the same PR) rather than
        // threading it through as an extra parameter.
        var prTask = gitHubService.GetPullRequestByNumberAsync(connector, owner, repo, prNumber, cancellationToken);
        var reviewsTask = gitHubService.GetPullRequestReviewsAsync(connector, owner, repo, prNumber, cancellationToken);
        var settingsTask = gitHubService.GetRepositoryMergeSettingsAsync(connector, owner, repo, cancellationToken);
        var checksTask = string.IsNullOrWhiteSpace(headSha)
            ? Task.FromResult<List<GitHubCheckRunDto>?>(null)
            : gitHubService.GetCheckRunsForRefAsync(connector, owner, repo, headSha, cancellationToken);
        var workflowRunsTask = string.IsNullOrWhiteSpace(headSha)
            ? Task.FromResult<List<GitHubWorkflowRunDto>?>(null)
            : gitHubService.GetWorkflowRunsForCommitAsync(connector, owner, repo, headSha, cancellationToken);

        await Task.WhenAll(prTask, reviewsTask, settingsTask, checksTask, workflowRunsTask);

        var pr = prTask.Result;
        var reviews = reviewsTask.Result;
        var settings = settingsTask.Result;
        var checkRuns = checksTask.Result;
        var workflowRuns = workflowRunsTask.Result;

        var (approvedCount, changesRequestedCount, outstandingReviewers, approvedByUsers, hasReviewerComments) = SummarizeReviews(reviews, pr?.RequestedReviewers, pr?.RequestedTeams);
        var checksSummary = SummarizeChecks(checkRuns, workflowRuns, repository.CloneUrl, owner, repo, prNumber, connector.ApiBaseUrl);
        var rulesKey = $"{connector.ConnectorId}|{owner}/{repo}|{pr?.Base?.Ref}";
        var skipRules = _unreadableRules.TryGetValue(rulesKey, out var failedAt) && DateTime.UtcNow - failedAt < UnreadableRulesRetry;
        var methods = await ToOptionsAsync(connector, owner, repo, settings, skipRules ? null : pr?.Base?.Ref, cancellationToken);
        if (!skipRules && methods is { RulesRead: false })
            _unreadableRules[rulesKey] = DateTime.UtcNow;

        return new PullRequestMergeReviewData(
            approvedCount,
            changesRequestedCount,
            outstandingReviewers,
            approvedByUsers,
            hasReviewerComments,
            checksSummary,
            methods?.Allowed ?? [],
            methods?.Default);
    }

    /// <summary>
    /// The merge methods GitHub permits for one pull request, or into <paramref name="baseBranch"/> for one that is not
    /// open yet: repository switches narrowed by the base branch's rulesets. Null when GitHub did not answer (or the
    /// repository is not GitHub-backed); the caller must not assume any method is allowed then.
    /// </summary>
    public async Task<MergeMethodOptions?> GetMergeMethodsAsync(
        Repository repository, Connector? connector, int? prNumber, string? baseBranch, CancellationToken cancellationToken = default)
    {
        if (connector == null || connector.ConnectorType != ConnectorType.GitHub || string.IsNullOrWhiteSpace(connector.UserToken))
            return null;
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(repository.CloneUrl, out var owner, out var repo) || owner == null || repo == null)
            return null;

        if (string.IsNullOrWhiteSpace(baseBranch) && prNumber is { } number)
            baseBranch = (await gitHubService.GetPullRequestByNumberAsync(connector, owner, repo, number, cancellationToken))?.Base?.Ref;
        if (string.IsNullOrWhiteSpace(baseBranch))
            return null;

        var settings = await gitHubService.GetRepositoryMergeSettingsAsync(connector, owner, repo, cancellationToken);
        return await ToOptionsAsync(connector, owner, repo, settings, baseBranch, cancellationToken);
    }

    private async Task<MergeMethodOptions?> ToOptionsAsync(
        Connector connector, string owner, string repo, GitHubRepositoryMergeSettingsDto? settings, string? baseBranch, CancellationToken cancellationToken)
    {
        if (settings == null)
            return null;

        var rules = string.IsNullOrWhiteSpace(baseBranch)
            ? null
            : await gitHubService.GetBranchRulesAsync(connector, owner, repo, baseBranch, cancellationToken);
        var allowed = ApplyBranchRules(GetAllowedMergeMethods(settings), rules ?? []);
        return new MergeMethodOptions(
            allowed,
            allowed.Count == 0 ? null : DefaultMethodPriority.First(allowed.Contains),
            RulesRead: rules is not null);
    }

    /// <summary>
    /// Every rule of the branch applies at once: each <c>pull_request</c> rule that names methods narrows them, and
    /// <c>required_linear_history</c> excludes a merge commit.
    /// </summary>
    internal static IReadOnlyList<MergeMethod> ApplyBranchRules(IReadOnlyList<MergeMethod> allowed, IReadOnlyList<GitHubBranchRuleDto> rules)
    {
        foreach (var rule in rules)
        {
            if (string.Equals(rule.Type, "pull_request", StringComparison.OrdinalIgnoreCase) && rule.Parameters?.AllowedMergeMethods is { } named)
                allowed = [.. allowed.Where(m => named.Contains(m.ToGitHubValue(), StringComparer.OrdinalIgnoreCase))];
            else if (string.Equals(rule.Type, "required_linear_history", StringComparison.OrdinalIgnoreCase))
                allowed = [.. allowed.Where(m => m != MergeMethod.Merge)];
        }

        return allowed;
    }

    /// <summary>Merges the pull request via GitHub's merge endpoint. GitHub alone decides success/failure - this never pre-validates mergeability locally.</summary>
    public async Task<MergeResult> MergePullRequestAsync(Repository repository, Connector? connector, int prNumber, MergeMethod method, string? expectedHeadSha, CancellationToken cancellationToken = default)
    {
        if (repository == null || prNumber <= 0)
            return new MergeResult(false, "Invalid repository or pull request.");
        if (connector == null || connector.ConnectorType != ConnectorType.GitHub || string.IsNullOrWhiteSpace(connector.UserToken))
            return new MergeResult(false, "This repository is not connected to GitHub.");
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(repository.CloneUrl, out var owner, out var repo) || owner == null || repo == null)
            return new MergeResult(false, "Could not resolve the GitHub owner/repository from the clone URL.");

        try
        {
            var response = await gitHubService.MergePullRequestAsync(connector, owner, repo, prNumber, method.ToGitHubValue(), expectedHeadSha, cancellationToken);
            return new MergeResult(response.Merged, response.Message);
        }
        catch (HttpRequestException ex)
        {
            // Merges never went through the shared rate-limit gate before - only the GHA poller set it. A 429
            // here now pauses every poller for this connector too (grid, live-feed terminals, other merges).
            if (ex is GitHubHttpRequestException ghEx && GitHubApiErrorHelper.LooksLikeRateLimit(ghEx.StatusCode, ghEx.Message))
            {
                var resetEpoch = ghEx.RateLimit?.ResetEpochUtcSeconds;
                var resumeAt = resetEpoch.HasValue
                    ? DateTimeOffset.FromUnixTimeSeconds(resetEpoch.Value).AddSeconds(5)
                    : DateTimeOffset.UtcNow.AddSeconds(60);
                rateLimitTracker.PauseUntil(connector.ConnectorName, resumeAt);
            }

            var friendly = GitHubApiErrorHelper.FormatFriendlyGitHubHttpError(ex);
            logger.LogWarning(ex, "Merge PR failed for {Owner}/{Repo} PR #{Number}", owner, repo, prNumber);
            return new MergeResult(false, friendly, MethodNotAllowed: IsMethodRefusal(ex));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Merge PR errored for {Owner}/{Repo} PR #{Number}", owner, repo, prNumber);
            return new MergeResult(false, ex.Message);
        }
    }

    /// <summary>GitHub answers 405 both for a pull request that is not mergeable and for a method the repository or a ruleset forbids; only its text tells them apart.</summary>
    internal static bool IsMethodRefusal(HttpRequestException ex) =>
        ex.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed && ex.Message.Contains("not allowed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Closes an open pull request via GitHub without merging. Returns GitHub's own error text on failure.</summary>
    public async Task<MergeResult> ClosePullRequestAsync(Repository repository, Connector? connector, int prNumber, CancellationToken cancellationToken = default)
    {
        if (repository == null || prNumber <= 0)
            return new MergeResult(false, "Invalid repository or pull request.");
        if (connector == null || connector.ConnectorType != ConnectorType.GitHub || string.IsNullOrWhiteSpace(connector.UserToken))
            return new MergeResult(false, "This repository is not connected to GitHub.");
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(repository.CloneUrl, out var owner, out var repo) || owner == null || repo == null)
            return new MergeResult(false, "Could not resolve the GitHub owner/repository from the clone URL.");

        try
        {
            await gitHubService.ClosePullRequestAsync(connector, owner, repo, prNumber, cancellationToken);
            return new MergeResult(true, null);
        }
        catch (HttpRequestException ex)
        {
            var friendly = GitHubApiErrorHelper.FormatFriendlyGitHubHttpError(ex);
            logger.LogWarning(ex, "Close PR failed for {Owner}/{Repo} PR #{Number}", owner, repo, prNumber);
            return new MergeResult(false, friendly);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Close PR errored for {Owner}/{Repo} PR #{Number}", owner, repo, prNumber);
            return new MergeResult(false, ex.Message);
        }
    }

    /// <summary>Updates only the pull request title on GitHub. Does not change body, state, or base branch.</summary>
    public async Task<MergeResult> UpdatePullRequestTitleAsync(Repository repository, Connector? connector, int prNumber, string title, CancellationToken cancellationToken = default)
    {
        if (repository == null || prNumber <= 0)
            return new MergeResult(false, "Invalid repository or pull request.");
        if (string.IsNullOrWhiteSpace(title))
            return new MergeResult(false, "Title is required.");
        if (connector == null || connector.ConnectorType != ConnectorType.GitHub || string.IsNullOrWhiteSpace(connector.UserToken))
            return new MergeResult(false, "This repository is not connected to GitHub.");
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(repository.CloneUrl, out var owner, out var repo) || owner == null || repo == null)
            return new MergeResult(false, "Could not resolve the GitHub owner/repository from the clone URL.");

        try
        {
            await gitHubService.UpdatePullRequestTitleAsync(connector, owner, repo, prNumber, title.Trim(), cancellationToken);
            return new MergeResult(true, null);
        }
        catch (HttpRequestException ex)
        {
            var friendly = GitHubApiErrorHelper.FormatFriendlyGitHubHttpError(ex);
            logger.LogWarning(ex, "Update PR title failed for {Owner}/{Repo} PR #{Number}", owner, repo, prNumber);
            return new MergeResult(false, friendly);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Update PR title errored for {Owner}/{Repo} PR #{Number}", owner, repo, prNumber);
            return new MergeResult(false, ex.Message);
        }
    }

    private static (int Approved, int ChangesRequested, IReadOnlyList<string> Outstanding, IReadOnlyList<string> ApprovedBy, bool HasReviewerComments) SummarizeReviews(
        List<GitHubPullRequestReviewDto> reviews,
        List<GitHubUserDto>? requestedReviewers,
        List<GitHubTeamDto>? requestedTeams)
    {
        // GitHub returns one row per review event; only the latest review per user reflects their current stance.
        var latestByUser = reviews
            .Where(r => !string.IsNullOrWhiteSpace(r.User?.Login))
            .GroupBy(r => r.User!.Login!, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(r => r.SubmittedAt ?? DateTimeOffset.MinValue).Last())
            .ToList();

        var approvedByUsers = latestByUser
            .Where(r => string.Equals(r.State, "APPROVED", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.User!.Login!)
            .ToList();
        var changesRequested = latestByUser.Count(r => string.Equals(r.State, "CHANGES_REQUESTED", StringComparison.OrdinalIgnoreCase));

        var approvedLogins = approvedByUsers.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var outstanding = (requestedReviewers ?? [])
            .Where(u => !string.IsNullOrWhiteSpace(u.Login) && !approvedLogins.Contains(u.Login!))
            .Select(u => u.Login!)
            .Concat((requestedTeams ?? [])
                .Select(t => t.Slug)
                .Where(s => !string.IsNullOrWhiteSpace(s)))
            .ToList();

        // Any submitted review with a body or COMMENTED state, not only the latest stance, so an earlier
        // comment still surfaces the conversation icon after a later empty approval.
        var hasReviewerComments = reviews.Any(r =>
            !string.Equals(r.State, "PENDING", StringComparison.OrdinalIgnoreCase)
            && (!string.IsNullOrWhiteSpace(r.Body)
                || string.Equals(r.State, "COMMENTED", StringComparison.OrdinalIgnoreCase)));

        return (approvedByUsers.Count, changesRequested, outstanding, approvedByUsers, hasReviewerComments);
    }

    /// <summary>
    /// The check runs of a commit that say something about it now. Every check suite counts, so a job that ran for the push
    /// and for the pull request counts twice, except the suite of a workflow run that a newer run of the same workflow,
    /// event and branch replaced (a reopened pull request, a run its concurrency group cancelled). GitHub lists a run before
    /// its jobs, and a job that needs another one only when that one is done: a newest run without check runs, or one that is
    /// not completed while none of its check runs is open, counts by its own status too, else the commit could read as passed
    /// while the run goes on. Those runs are <c>ByThemselves</c>. A suite without a workflow run is another app's and counts.
    /// So every newest run is represented, and nothing is left to count only when GitHub lists neither runs nor check runs.
    /// </summary>
    private static (List<GitHubCheckRunDto> CheckRuns, List<GitHubWorkflowRunDto> ByThemselves) CountedRuns(
        List<GitHubCheckRunDto> checkRuns, List<GitHubWorkflowRunDto> workflowRuns)
    {
        var newest = workflowRuns
            .GroupBy(r => (r.WorkflowId, r.Event, r.HeadBranch))
            .Select(g => g.OrderByDescending(r => r.RunNumber).ThenByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).First())
            .ToList();
        var replaced = workflowRuns.Select(r => r.CheckSuiteId).OfType<long>()
            .Except(newest.Select(r => r.CheckSuiteId).OfType<long>())
            .ToHashSet();
        // Per suite with check runs: whether one of them is open.
        var open = checkRuns.Where(r => r.CheckSuite?.Id is not null)
            .GroupBy(r => r.CheckSuite!.Id!.Value)
            .ToDictionary(g => g.Key, g => g.Any(r => !IsCompleted(r.Status)));
        var byThemselves = newest
            .Where(r => r.CheckSuiteId is not { } suite || !open.TryGetValue(suite, out var hasOpen) || (!IsCompleted(r.Status) && !hasOpen))
            .ToList();

        return (
            [
                .. checkRuns.Where(r => r.CheckSuite?.Id is not { } suite || !replaced.Contains(suite)),
                .. byThemselves.Select(r => new GitHubCheckRunDto { Id = r.Id, Name = r.Name, Status = r.Status, Conclusion = r.Conclusion, HtmlUrl = r.HtmlUrl }),
            ],
            byThemselves);
    }

    private static bool IsCompleted(string? status) => string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
    private static ChecksSummary SummarizeChecks(
        List<GitHubCheckRunDto>? checkRuns,
        List<GitHubWorkflowRunDto>? workflowRuns,
        string? cloneUrl,
        string owner,
        string repo,
        int prNumber,
        string? connectorApiBaseUrl)
    {
        if (checkRuns is null || workflowRuns is null)
            return new ChecksSummary { State = ChecksState.Unknown };
        var (runs, byThemselves) = CountedRuns(checkRuns, workflowRuns);
        if (runs.Count == 0)
            return new ChecksSummary { State = ChecksState.None };

        // A later attempt replaces an earlier one of the same name only within its check suite. A run without a suite
        // cannot be told to be an attempt of another, so it counts by itself.
        var counted = runs
            .Where(r => r.CheckSuite?.Id is null)
            .Concat(runs
                .Where(r => r.CheckSuite?.Id is not null)
                .GroupBy(r => (Suite: r.CheckSuite!.Id, Name: r.Name.ToUpperInvariant()))
                .Select(g => g
                    .OrderBy(r => r.CompletedAt ?? r.StartedAt ?? DateTimeOffset.MinValue)
                    .ThenBy(r => r.Id)
                    .Last()))
            .ToList();

        var pending = counted.Count(r => !string.Equals(r.Status, "completed", StringComparison.OrdinalIgnoreCase));
        var failed = counted.Count(r => string.Equals(r.Status, "completed", StringComparison.OrdinalIgnoreCase)
            && r.Conclusion is not null
            && !string.Equals(r.Conclusion, "success", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(r.Conclusion, "neutral", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(r.Conclusion, "skipped", StringComparison.OrdinalIgnoreCase));
        var passed = counted.Count - pending - failed;

        var state = failed > 0 ? ChecksState.Failed : pending > 0 ? ChecksState.Pending : ChecksState.Passed;
        var jobUrls = counted
            .Select(r => ResolveCheckJobUrl(r, cloneUrl, owner, repo, prNumber, connectorApiBaseUrl))
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u!)
            .ToList();

        return new ChecksSummary
        {
            Passed = passed,
            Failed = failed,
            Pending = pending,
            State = state,
            JobUrls = jobUrls,
            WaitingRuns = [.. byThemselves.Where(r => !IsCompleted(r.Status)).Select(r => new ChecksWaitingRun($"{r.Name} #{r.RunNumber}", r.HtmlUrl))]
        };
    }

    private static string? ResolveCheckJobUrl(
        GitHubCheckRunDto run,
        string? cloneUrl,
        string owner,
        string repo,
        int prNumber,
        string? connectorApiBaseUrl)
    {
        var url = run.HtmlUrl;
        if (string.IsNullOrWhiteSpace(url))
            url = RepositoryUrlHelper.GetCheckRunWebUrl(cloneUrl, owner, repo, run.Id, connectorApiBaseUrl);
        if (string.IsNullOrWhiteSpace(url))
            return null;

        return RepositoryUrlHelper.AppendPrQuery(url, prNumber);
    }

    /// <summary>Missing/null flags are treated as allowed, matching GitHub's own default-visible behavior for API responses that omit these fields (e.g. reduced token scope).</summary>
    private static IReadOnlyList<MergeMethod> GetAllowedMergeMethods(GitHubRepositoryMergeSettingsDto? settings)
    {
        if (settings == null)
            return Array.Empty<MergeMethod>();

        var allowed = new List<MergeMethod>();
        if (settings.AllowMergeCommit != false)
            allowed.Add(MergeMethod.Merge);
        if (settings.AllowSquashMerge != false)
            allowed.Add(MergeMethod.Squash);
        if (settings.AllowRebaseMerge != false)
            allowed.Add(MergeMethod.Rebase);
        return allowed;
    }
}
