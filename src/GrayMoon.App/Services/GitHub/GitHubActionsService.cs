using System.Text.RegularExpressions;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Ci;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.GitHub;

public sealed class GitHubActionsService(
    ConnectorRepository connectorRepository,
    IDbContextFactory<AppDbContext> dbContextFactory,
    GitHubRepositoryService repositoryService,
    GitHubService gitHubService,
    IMemoryCache memoryCache,
    IOptions<WorkspaceOptions> workspaceOptions,
    ILogger<GitHubActionsService> logger)
{
    /// <summary>Workflow list rarely changes; short TTL so new/removed workflows still show up promptly.</summary>
    private static readonly TimeSpan WorkflowListCacheTtl = TimeSpan.FromMinutes(5);

    /// <summary>Whether a workflow file supports <c>workflow_dispatch</c> essentially never changes for a given workflow id/path, so this is cached far longer than the run status itself.</summary>
    private static readonly TimeSpan WorkflowDispatchSupportCacheTtl = TimeSpan.FromHours(12);
    public async Task<List<GitHubActionEntry>> GetLatestActionsAsync()
    {
        var connectors = await connectorRepository.GetAllAsync();
        var repositories = await repositoryService.GetRepositoriesAsync();

        var work = new List<(Connector Connector, GitHubRepositoryEntry Repository)>();
        foreach (var connector in connectors)
        {
            foreach (var repository in repositories.Where(repo => repo.ConnectorName == connector.ConnectorName))
            {
                if (string.IsNullOrWhiteSpace(repository.OrgName) || string.IsNullOrWhiteSpace(repository.RepositoryName))
                {
                    continue;
                }

                work.Add((connector, repository));
            }
        }

        // Indexed slots keep the original connector/repository order regardless of completion order.
        var entries = new GitHubActionEntry?[work.Count];
        using var gate = CreateGate();
        await Task.WhenAll(work.Select(async (item, index) =>
        {
            await gate.WaitAsync();
            try
            {
                entries[index] = await LoadLatestActionAsync(item.Connector, item.Repository);
            }
            finally
            {
                gate.Release();
            }
        }));

        return entries.OfType<GitHubActionEntry>().ToList();
    }

    private SemaphoreSlim CreateGate() => new(Math.Max(1, workspaceOptions.Value.MaxParallelOperations));

    /// <summary>Loads the latest run for one repository; failures are logged and yield null so siblings are unaffected.</summary>
    private async Task<GitHubActionEntry?> LoadLatestActionAsync(Connector connector, GitHubRepositoryEntry repository)
    {
        try
        {
            var run = await gitHubService.GetLatestWorkflowRunAsync(
                connector,
                repository.OrgName!,
                repository.RepositoryName);

            if (run == null)
            {
                return null;
            }

            return new GitHubActionEntry
            {
                RunId = run.Id,
                WorkflowId = run.WorkflowId,
                ConnectorName = connector.ConnectorName,
                Owner = repository.OrgName ?? string.Empty,
                RepositoryName = repository.RepositoryName,
                WorkflowName = run.Name,
                Event = run.Event,
                Status = run.Status,
                Conclusion = run.Conclusion,
                UpdatedAt = run.UpdatedAt,
                HtmlUrl = RepositoryUrlHelper.GetWorkflowRunWebUrl(
                              repository.CloneUrl,
                              repository.OrgName,
                              repository.RepositoryName,
                              run.Id,
                              connector.ApiBaseUrl)
                          ?? run.HtmlUrl,
                HeadBranch = run.HeadBranch
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Error loading latest action for {Owner}/{Repo}", repository.OrgName, repository.RepositoryName);
            return null;
        }
    }

    public async Task<GitHubActionEntry?> GetLatestActionAsync(GitHubRepositoryEntry repository)
    {
        if (string.IsNullOrWhiteSpace(repository.RepositoryName) || string.IsNullOrWhiteSpace(repository.OrgName))
        {
            return null;
        }

        var connector = await FindConnectorAsync(repository.ConnectorName);
        if (connector == null)
        {
            logger.LogWarning("Connector {ConnectorName} not found for actions.", repository.ConnectorName);
            return null;
        }

        try
        {
            var run = await gitHubService.GetLatestWorkflowRunAsync(
                connector,
                repository.OrgName,
                repository.RepositoryName);

            if (run == null)
            {
                return null;
            }

            return new GitHubActionEntry
            {
                RunId = run.Id,
                WorkflowId = run.WorkflowId,
                ConnectorName = connector.ConnectorName,
                Owner = repository.OrgName ?? string.Empty,
                RepositoryName = repository.RepositoryName,
                WorkflowName = run.Name,
                Event = run.Event,
                Status = run.Status,
                Conclusion = run.Conclusion,
                UpdatedAt = run.UpdatedAt,
                HtmlUrl = RepositoryUrlHelper.GetWorkflowRunWebUrl(
                              repository.CloneUrl,
                              repository.OrgName,
                              repository.RepositoryName,
                              run.Id,
                              connector.ApiBaseUrl)
                          ?? run.HtmlUrl,
                HeadBranch = run.HeadBranch
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading latest action for {Owner}/{Repo}", repository.OrgName, repository.RepositoryName);
            return null;
        }
    }

    /// <summary>
    /// Fetches active workflows and, per workflow, the run of <paramref name="branch"/> to show (<see cref="ShownRun"/>).
    /// Each entry is independent (not cross-workflow aggregate). Always includes AI-driven workflows
    /// (see <see cref="AiWorkflowFilter"/>); the Actions page decides whether to show them.
    /// </summary>
    public async Task<IReadOnlyList<ActionStatusInfo>?> GetWorkflowStatusesForBranchAsync(GitHubRepositoryEntry repository, string branch, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repository.OrgName) || string.IsNullOrWhiteSpace(repository.RepositoryName))
            return null;

        if (string.IsNullOrWhiteSpace(branch))
            return [new ActionStatusInfo { Status = "none", BranchName = branch }];

        var connector = await FindConnectorAsync(repository.ConnectorName);
        if (connector == null)
        {
            logger.LogWarning("Connector {ConnectorName} not found for workflow statuses.", repository.ConnectorName);
            return null;
        }

        var owner = repository.OrgName!;
        var repoName = repository.RepositoryName;

        var workflows = (await GetCachedWorkflowsAsync(connector, owner, repoName, cancellationToken))
            .Where(w => string.Equals(w.State, "active", StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Live/dynamic - always fetched fresh, never cached.
        var runs = await GetBranchRunsConfirmingEmptyAsync(
            connector, owner, repoName, branch, expectRuns: workflows.Count > 0, cancellationToken);
        var latestByWorkflowId = runs
            .GroupBy(r => r.WorkflowId)
            .ToDictionary(g => g.Key, ShownRun);
        var lastActivityByRunId = await GetLastActivityAsync(connector, owner, repoName, latestByWorkflowId.Values, cancellationToken);

        var result = new List<ActionStatusInfo>();
        if (workflows.Count > 0)
        {
            var dispatchPairs = await Task.WhenAll(workflows.Select(async wf =>
            {
                var supports = await GetCachedDispatchSupportAsync(connector, owner, repoName, wf.Id, wf.Path, cancellationToken);
                return (wf.Id, Supports: supports);
            }));
            var dispatchById = dispatchPairs.ToDictionary(x => x.Id, x => x.Supports);

            foreach (var wf in workflows)
            {
                latestByWorkflowId.TryGetValue(wf.Id, out var run);
                var supportsDispatch = dispatchById.GetValueOrDefault(wf.Id, false);
                var workflowPageUrl = RepositoryUrlHelper.BuildWorkflowPageUrl(
                    wf.HtmlUrl,
                    repository.CloneUrl,
                    owner,
                    repoName,
                    wf.Id,
                    wf.Path,
                    connector.ApiBaseUrl);
                result.Add(ToPerWorkflowActionStatus(
                    branch,
                    wf.Id,
                    wf.Name,
                    run,
                    run == null ? null : lastActivityByRunId[run.Id],
                    supportsDispatch,
                    workflowPageUrl,
                    wf.Path,
                    owner,
                    repoName,
                    repository.CloneUrl,
                    connector.ApiBaseUrl));
            }
        }
        else
        {
            var orderedRuns = latestByWorkflowId.Values
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var statuses = new ActionStatusInfo[orderedRuns.Count];
            using var gate = CreateGate();
            await Task.WhenAll(orderedRuns.Select(async (run, index) =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var meta = await gitHubService.GetWorkflowByIdAsync(connector, owner, repoName, run.WorkflowId, cancellationToken);
                    var supportsDispatch = string.IsNullOrWhiteSpace(meta?.Path)
                        ? false
                        : await GetCachedDispatchSupportAsync(connector, owner, repoName, run.WorkflowId, meta.Path, cancellationToken);
                    var workflowPageUrl = RepositoryUrlHelper.BuildWorkflowPageUrl(
                        meta?.HtmlUrl,
                        repository.CloneUrl,
                        owner,
                        repoName,
                        run.WorkflowId,
                        meta?.Path,
                        connector.ApiBaseUrl);
                    statuses[index] = ToPerWorkflowActionStatus(
                        branch,
                        run.WorkflowId,
                        run.Name,
                        run,
                        lastActivityByRunId[run.Id],
                        supportsDispatch,
                        workflowPageUrl,
                        meta?.Path,
                        owner,
                        repoName,
                        repository.CloneUrl,
                        connector.ApiBaseUrl);
                }
                finally
                {
                    gate.Release();
                }
            }));
            result.AddRange(statuses);
        }

        return result;
    }

    /// <summary>
    /// The run that stands for one workflow. One commit can get a run per trigger (a push and a pull request), so the
    /// newest run alone can hide a failed one. Of the newest commit's latest run per trigger, the one with the worst state
    /// is shown (<see cref="CiStates.Combine"/>, the rule of <c>gm_ci</c>); among equals the newest.
    /// </summary>
    private static GitHubWorkflowRunDto ShownRun(IEnumerable<GitHubWorkflowRunDto> workflowRuns)
    {
        var runs = workflowRuns.NewestFirst().ToList();
        var ofCommit = runs
            .Where(r => string.Equals(r.HeadSha, runs[0].HeadSha, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(r => r.Event)
            .ToList();
        var worst = CiStates.Combine(ofCommit.Select(StateOfRun));
        return ofCommit.First(r => StateOfRun(r) == worst);

        static CiState StateOfRun(GitHubWorkflowRunDto run) => GitHubActionsCommitCi.StateOf(run.Status, run.Conclusion);
    }

    /// <summary>
    /// The runs of <paramref name="branch"/> (<see cref="GitHubService.GetWorkflowRunsForBranchAsync"/> reads the branch-filtered
    /// list and the repository's latest runs, because GitHub adds a new run to the filtered list only minutes later).
    /// GitHub's branch-filtered list also intermittently answers HTTP 200 with <c>total_count: 0</c> for a branch that
    /// has runs (observed more often under bursts of parallel requests, e.g. a full-grid refresh). Taken at face value
    /// that overwrites good state with "none" and persists it, so the row vanishes behind the hidden "none" filter until
    /// a later poll happens to succeed. An empty answer for a repository that has active workflows is therefore only
    /// accepted after it has been re-read and stayed empty.
    /// </summary>
    private async Task<List<GitHubWorkflowRunDto>> GetBranchRunsConfirmingEmptyAsync(
        Connector connector,
        string owner,
        string repoName,
        string branch,
        bool expectRuns,
        CancellationToken cancellationToken)
    {
        var runs = await gitHubService.GetWorkflowRunsForBranchAsync(connector, owner, repoName, branch, cancellationToken);
        for (var attempt = 1; expectRuns && runs.Count == 0 && attempt <= EmptyRunsConfirmAttempts; attempt++)
        {
            logger.LogDebug(
                "No runs returned for {Owner}/{Repo} branch {Branch} despite active workflows; re-reading ({Attempt}/{Max})",
                owner, repoName, branch, attempt, EmptyRunsConfirmAttempts);
            await Task.Delay(EmptyRunsConfirmDelay * attempt, cancellationToken);
            runs = await gitHubService.GetWorkflowRunsForBranchAsync(connector, owner, repoName, branch, cancellationToken);
        }

        return runs;
    }

    /// <summary>
    /// What Last Run shows per run: for a run still going GitHub's <c>updated_at</c>, for a finished run when it
    /// ended, which is its start plus its length (<see cref="GetCachedRunDurationAsync"/>). <c>updated_at</c> is not
    /// used for a finished run because GitHub rewrites it months later (issue 560). Null when GitHub reports no length.
    /// </summary>
    private async Task<Dictionary<long, DateTimeOffset?>> GetLastActivityAsync(
        Connector connector,
        string owner,
        string repoName,
        IReadOnlyCollection<GitHubWorkflowRunDto> runs,
        CancellationToken cancellationToken)
    {
        using var gate = CreateGate();
        var pairs = await Task.WhenAll(runs.Select(async run =>
        {
            if (!IsCompleted(run))
                return (run.Id, LastActivity: run.UpdatedAt);

            await gate.WaitAsync(cancellationToken);
            try
            {
                var duration = await GetCachedRunDurationAsync(connector, owner, repoName, run, cancellationToken);
                var started = run.RunStartedAt ?? run.CreatedAt;
                return (run.Id, LastActivity: started + duration);
            }
            finally
            {
                gate.Release();
            }
        }));

        return pairs.ToDictionary(pair => pair.Id, pair => pair.LastActivity);
    }

    /// <summary>The length of a finished run attempt never changes, so it is read from GitHub once per attempt.</summary>
    private async Task<TimeSpan?> GetCachedRunDurationAsync(Connector connector, string owner, string repoName, GitHubWorkflowRunDto run, CancellationToken cancellationToken)
    {
        var cacheKey = $"gha:run-duration:{connector.ConnectorName}:{owner}/{repoName}:{run.Id}:{run.RunAttempt}";
        if (memoryCache.TryGetValue(cacheKey, out TimeSpan cached))
            return cached;

        var duration = await gitHubService.GetWorkflowRunDurationAsync(connector, owner, repoName, run.Id, cancellationToken);
        if (duration is { } known)
            memoryCache.Set(cacheKey, known, RunDurationCacheTtl);
        return duration;
    }

    private static readonly TimeSpan RunDurationCacheTtl = TimeSpan.FromHours(12);

    private static bool IsCompleted(GitHubWorkflowRunDto run) =>
        string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase);

    private const int EmptyRunsConfirmAttempts = 2;
    private static readonly TimeSpan EmptyRunsConfirmDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>Cached workflow list - this rarely changes, unlike run status, which must stay live.</summary>
    private Task<List<GitHubWorkflowDto>> GetCachedWorkflowsAsync(Connector connector, string owner, string repoName, CancellationToken cancellationToken)
    {
        var cacheKey = $"gha:workflows:{connector.ConnectorName}:{owner}/{repoName}";
        return memoryCache.GetOrCreateAsync(cacheKey, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = WorkflowListCacheTtl;
            return gitHubService.GetWorkflowsAsync(connector, owner, repoName, cancellationToken);
        })!;
    }

    /// <summary>Cached <c>workflow_dispatch</c> support for a workflow file - fetches and parses the YAML at most once per TTL per workflow id/path, since this essentially never changes.</summary>
    private Task<bool> GetCachedDispatchSupportAsync(Connector connector, string owner, string repoName, long workflowId, string? workflowPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workflowPath))
            return Task.FromResult(false);

        var cacheKey = $"gha:dispatch:{connector.ConnectorName}:{owner}/{repoName}:{workflowId}:{workflowPath}";
        return memoryCache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = WorkflowDispatchSupportCacheTtl;
            var yaml = await gitHubService.GetRepositoryFileUtf8TextAsync(connector, owner, repoName, workflowPath, cancellationToken);
            return YamlAppearsToHaveWorkflowDispatch(yaml);
        });
    }

    /// <summary>Detects a <c>workflow_dispatch</c> trigger in workflow YAML without a full parser.</summary>
    private static bool YamlAppearsToHaveWorkflowDispatch(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return false;
        return WorkflowDispatchTriggerRegex.IsMatch(yaml);
    }

    private static readonly Regex WorkflowDispatchTriggerRegex = new(@"\bworkflow_dispatch\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static ActionStatusInfo ToPerWorkflowActionStatus(
        string branch,
        long workflowId,
        string workflowName,
        GitHubWorkflowRunDto? run,
        DateTimeOffset? lastActivity,
        bool supportsWorkflowDispatch,
        string? workflowPageUrl,
        string? workflowFilePath,
        string owner,
        string repoName,
        string cloneUrl,
        string? connectorApiBaseUrl)
    {
        if (run == null)
        {
            return new ActionStatusInfo
            {
                Status = "none",
                BranchName = branch,
                WorkflowId = workflowId,
                WorkflowName = workflowName,
                WorkflowHtmlUrl = workflowPageUrl,
                WorkflowPath = workflowFilePath,
                SupportsWorkflowDispatch = supportsWorkflowDispatch
            };
        }

        string status;
        if (IsFailureConclusion(run.Conclusion))
            status = "failed";
        else if (string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase)
                 && string.Equals(run.Conclusion, "cancelled", StringComparison.OrdinalIgnoreCase))
            status = "aborted";
        else if (!string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase))
            status = "running";
        else
            status = "success";

        var displayName = string.IsNullOrWhiteSpace(run.Name) ? workflowName : run.Name;
        var htmlUrl = RepositoryUrlHelper.GetWorkflowRunWebUrl(cloneUrl, owner, repoName, run.Id, connectorApiBaseUrl);
        if (string.IsNullOrWhiteSpace(htmlUrl) && Uri.TryCreate(run.HtmlUrl, UriKind.Absolute, out _))
            htmlUrl = run.HtmlUrl;

        return new ActionStatusInfo
        {
            Status = status,
            HtmlUrl = htmlUrl,
            UpdatedAt = lastActivity,
            RunStartedAt = run.RunStartedAt,
            BranchName = branch,
            RunId = run.Id,
            Event = run.Event,
            WorkflowId = workflowId,
            WorkflowName = displayName,
            WorkflowHtmlUrl = workflowPageUrl,
            WorkflowPath = workflowFilePath,
            SupportsWorkflowDispatch = supportsWorkflowDispatch
        };
    }

    /// <summary>
    /// On a context of its own: a bulk action asks for many workflows at once, while the page that started it loads with the
    /// context of the circuit.
    /// </summary>
    private async Task<Connector?> FindConnectorAsync(string connectorName)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync();
        return await ConnectorRepository.GetByNameAsync(db, connectorName);
    }

    private static bool IsFailureConclusion(string? conclusion) =>
        string.Equals(conclusion, "failure", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(conclusion, "timed_out", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(conclusion, "startup_failure", StringComparison.OrdinalIgnoreCase);

    public async Task RerunWorkflowAsync(GitHubActionEntry action)
    {
        if (action.RunId <= 0)
        {
            throw new InvalidOperationException("Workflow run id is not available.");
        }

        if (string.IsNullOrWhiteSpace(action.Owner) || string.IsNullOrWhiteSpace(action.RepositoryName))
        {
            throw new InvalidOperationException("Workflow owner and repository are required.");
        }

        var connector = await FindConnectorAsync(action.ConnectorName);
        if (connector == null)
        {
            logger.LogWarning("Connector {ConnectorName} not found for rerun.", action.ConnectorName);
            throw new InvalidOperationException("Connector not found for this action.");
        }

        await gitHubService.RerunWorkflowRunAsync(connector, action.Owner, action.RepositoryName, action.RunId);
    }

    public async Task RerunFailedJobsOnlyAsync(GitHubActionEntry action)
    {
        if (action.RunId <= 0)
            throw new InvalidOperationException("Workflow run id is not available.");

        if (string.IsNullOrWhiteSpace(action.Owner) || string.IsNullOrWhiteSpace(action.RepositoryName))
            throw new InvalidOperationException("Workflow owner and repository are required.");

        var connector = await FindConnectorAsync(action.ConnectorName);
        if (connector == null)
        {
            logger.LogWarning("Connector {ConnectorName} not found for rerun failed jobs.", action.ConnectorName);
            throw new InvalidOperationException("Connector not found for this action.");
        }

        await gitHubService.RerunFailedJobsAsync(connector, action.Owner, action.RepositoryName, action.RunId);
    }

    public async Task RunWorkflowAsync(GitHubActionEntry action)
    {
        if (action.WorkflowId <= 0)
        {
            throw new InvalidOperationException("Workflow id is not available.");
        }

        if (string.IsNullOrWhiteSpace(action.Owner) || string.IsNullOrWhiteSpace(action.RepositoryName))
        {
            throw new InvalidOperationException("Workflow owner and repository are required.");
        }

        if (string.IsNullOrWhiteSpace(action.HeadBranch))
        {
            throw new InvalidOperationException("Workflow branch is not available.");
        }

        var connector = await FindConnectorAsync(action.ConnectorName);
        if (connector == null)
        {
            logger.LogWarning("Connector {ConnectorName} not found for run.", action.ConnectorName);
            throw new InvalidOperationException("Connector not found for this action.");
        }

        await gitHubService.DispatchWorkflowAsync(
            connector,
            action.Owner,
            action.RepositoryName,
            action.WorkflowId,
            action.HeadBranch);
    }

    public async Task CancelWorkflowRunAsync(GitHubActionEntry action)
    {
        if (action.RunId <= 0)
            throw new InvalidOperationException("Workflow run id is not available.");

        if (string.IsNullOrWhiteSpace(action.Owner) || string.IsNullOrWhiteSpace(action.RepositoryName))
            throw new InvalidOperationException("Workflow owner and repository are required.");

        var connector = await FindConnectorAsync(action.ConnectorName);
        if (connector == null)
        {
            logger.LogWarning("Connector {ConnectorName} not found for cancel.", action.ConnectorName);
            throw new InvalidOperationException("Connector not found for this action.");
        }

        await gitHubService.CancelWorkflowRunAsync(connector, action.Owner, action.RepositoryName, action.RunId);
    }
}
