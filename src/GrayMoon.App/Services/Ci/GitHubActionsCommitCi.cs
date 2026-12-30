using System.Net;
using System.Text.RegularExpressions;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Ci;

/// <summary>
/// What GitHub Actions says about one commit, in the neutral CI terms. Each call uses its own DI scope, so calls may run
/// in parallel. An answer GitHub did not give is <see cref="CiState.Unknown"/> with the reason, never "no CI".
/// </summary>
internal sealed partial class GitHubActionsCommitCi(IServiceScopeFactory scopeFactory, ILogger logger)
{
    // "2026-12-20T10:15:30.1234567Z " in front of every line of a job log.
    [GeneratedRegex(@"^\uFEFF?\d{4}-\d{2}-\d{2}T[\d:.]+Z ?")]
    private static partial Regex Timestamp();

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex Ansi();

    public async Task<CiCommitStatus> ReadStatusAsync(CiCommitQuery query, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            if (await FindAsync(scope, query.RepositoryId, cancellationToken) is not { } at)
                return CiCommitStatus.Unknown("The repository has no GitHub connector.");
            var gitHub = scope.ServiceProvider.GetRequiredService<GitHubService>();
            var branchRuns = await gitHub.GetWorkflowRunsForBranchAsync(at.Connector, at.Owner, at.Name, query.Branch, cancellationToken);
            var ofCommit = RunsOfCommit(branchRuns, query.Commit);
            if (ofCommit.Count > 0)
                return CiCommitStatus.Of(ofCommit);

            if (branchRuns.Count == 0)
            {
                var workflows = await gitHub.GetWorkflowsAsync(at.Connector, at.Owner, at.Name, cancellationToken);
                if (!workflows.Any(w => string.Equals(w.State, "active", StringComparison.OrdinalIgnoreCase)))
                    return new CiCommitStatus(CiState.None, [], "The repository has no active workflow.");
            }

            return WithoutRun(branchRuns, query.Branch);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the GitHub Actions runs of repository {RepositoryId}", query.RepositoryId);
            return IsRefusal(ex)
                ? CiCommitStatus.Unknown($"GitHub refused the read: {ex.Message}")
                : CiCommitStatus.WithoutAnswer($"GitHub did not answer: {ex.Message}");
        }
    }

    /// <summary>
    /// GitHub answered, and says no: a rejected token, no access, no such repository. The next read gets the same, so nobody
    /// waits for it. A rate limit and a request timeout pass by themselves.
    /// </summary>
    internal static bool IsRefusal(Exception ex) =>
        ex is GitHubHttpRequestException { StatusCode: { } status } refused
        && (int)status is >= 400 and < 500
        && status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
        // GitHub's own text and headers: the message of the exception mentions the rate limit for every 403.
        && refused.RateLimit?.Remaining is not <= 0
        && !GitHubApiErrorHelper.LooksLikeRateLimit(status, refused.RawErrorContent);

    public async Task<IReadOnlyList<CiJobFailure>> ReadFailuresAsync(int repositoryId, string runId, int maxLogs, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        if (await FindAsync(scope, repositoryId, cancellationToken) is not { } at || !long.TryParse(runId, out var id))
            return [];
        var gitHub = scope.ServiceProvider.GetRequiredService<GitHubService>();
        var jobs = (await gitHub.GetWorkflowRunJobsAsync(at.Connector, at.Owner, at.Name, id, cancellationToken))?.Jobs ?? [];
        var failures = new List<CiJobFailure>();
        foreach (var job in jobs.Where(j => StateOf(j.Status, j.Conclusion) == CiState.Failed))
        {
            var step = job.Steps.FirstOrDefault(s => StateOf(s.Status, s.Conclusion) == CiState.Failed)?.Name;
            var log = failures.Count < maxLogs
                ? await gitHub.GetJobLogsAsync(at.Connector, at.Owner, at.Name, job.Id, cancellationToken)
                : null;
            failures.Add(new CiJobFailure(job.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), job.Name, step, log is null ? null : CleanLog(log)));
        }

        return failures;
    }

    /// <summary>The newest run of each workflow and trigger that ran for <paramref name="commit"/>: a push run and a pull request run both count.</summary>
    internal static IReadOnlyList<CiRun> RunsOfCommit(IEnumerable<GitHubWorkflowRunDto> branchRuns, string commit) =>
        [.. branchRuns
            .Where(r => string.Equals(r.HeadSha, commit, StringComparison.OrdinalIgnoreCase))
            .GroupBy(r => (r.WorkflowId, r.Event))
            .Select(g => g.NewestFirst().First())
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Event, StringComparer.Ordinal)
            .Select(r => new CiRun(r.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), r.Name, StateOf(r.Status, r.Conclusion), r.HtmlUrl))];

    /// <summary>
    /// A commit without any run. As the merge run decides it: only an earlier run that a commit started says that this
    /// commit gets one too. A branch whose runs were all started by hand or on a schedule gets none. A branch with no run
    /// at all (just pushed) may still get one.
    /// </summary>
    internal static CiCommitStatus WithoutRun(IReadOnlyCollection<GitHubWorkflowRunDto> branchRuns, string branch)
    {
        if (branchRuns.Count == 0)
            return new CiCommitStatus(CiState.NotStarted, [], $"No run on {branch} yet. When none starts within a few minutes, no workflow runs on a push to it.");
        return branchRuns.Any(r => r.Event == "push" || r.Event.StartsWith("pull_request", StringComparison.Ordinal))
            ? new CiCommitStatus(CiState.NotStarted, [], $"No run for this commit yet; pushes to {branch} start workflows.")
            : new CiCommitStatus(CiState.None, [], $"No workflow starts on a push to {branch}.");
    }

    internal static CiState StateOf(string? status, string? conclusion) => status switch
    {
        "completed" => conclusion switch
        {
            "success" => CiState.Passed,
            "failure" or "timed_out" or "startup_failure" => CiState.Failed,
            "cancelled" => CiState.Cancelled,
            "skipped" or "neutral" => CiState.Skipped,
            "action_required" => CiState.WaitingForPerson,
            _ => CiState.Unknown,
        },
        "in_progress" => CiState.Running,
        "queued" or "requested" or "pending" => CiState.Queued,
        "waiting" => CiState.WaitingForPerson,
        _ => CiState.Unknown,
    };

    /// <summary>The log without timestamps, colors and group markers; <c>##[error]</c> reads as "error: ".</summary>
    internal static IReadOnlyList<string> CleanLog(string log) =>
        [.. log.Split('\n')
            .Select(l => Ansi().Replace(Timestamp().Replace(l.TrimEnd('\r'), string.Empty), string.Empty))
            .Where(l => !l.StartsWith("##[group]", StringComparison.Ordinal) && !l.StartsWith("##[endgroup]", StringComparison.Ordinal))
            .Select(l => l.StartsWith("##[error]", StringComparison.Ordinal) ? "error: " + l["##[error]".Length..] : l)];

    private static async Task<(Connector Connector, string Owner, string Name)?> FindAsync(AsyncServiceScope scope, int repositoryId, CancellationToken cancellationToken)
    {
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        var repository = await db.Repositories.AsNoTracking().Include(r => r.Connector)
            .SingleOrDefaultAsync(r => r.RepositoryId == repositoryId, cancellationToken);
        return repository?.Connector is { RemovedAtUtc: null } connector && !string.IsNullOrWhiteSpace(repository.OrgName)
            ? (connector, repository.OrgName, repository.RepositoryName)
            : null;
    }
}
