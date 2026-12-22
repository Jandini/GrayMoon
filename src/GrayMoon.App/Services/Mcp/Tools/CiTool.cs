using System.Diagnostics;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.Worker;
using GrayMoon.Common.Ai;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// How long one <c>gm_ci</c> call with <c>wait</c> waits and how often it reads. The wait stays under the shortest tool
/// timeout of the supported clients (60 seconds), like <see cref="McpApprovalWait"/>; a run that takes longer is
/// followed by calling again.
/// </summary>
public sealed record McpCiWait(TimeSpan Limit, TimeSpan Interval)
{
    public McpCiWait()
        : this(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(6))
    {
    }
}

/// <summary>
/// <c>gm_ci</c>: what CI says about the commits of a context, in one call: the state of every repository and, for a
/// failure, the failed job, step and the log lines that say why. It asks the Workspace's
/// <see cref="IWorkspaceCiProvider"/> and knows no CI system itself, so a new provider needs no change here.
/// <para>
/// The commit is the head of the context's own checkout. A commit that is not pushed was never seen by CI: it is
/// reported as <c>not_pushed</c>, never as the result of the commit before it. A provider that did not answer is
/// <c>unknown</c>, never green. Read only: it starts, reruns and cancels nothing.
/// </para>
/// </summary>
public sealed class CiTool(
    McpWorkspaceAccess access,
    McpContextReads reads,
    IWorkspaceCiProviderResolver providers,
    IOptions<WorkspaceOptions> options,
    McpCiWait ciWait,
    McpCiWaits ciWaits,
    ILogger<CiTool> logger,
    IWorkerSyncNotificationBarrier? syncNotifications = null) : IMcpTool
{
    /// <summary>Failed jobs whose log is read in one call; the others are named, and naming their repository reads theirs.</summary>
    internal const int MaxLogs = 6;

    private const string NotPushed = "not_pushed";

    public McpToolDefinition Definition { get; } = new(
        "gm_ci",
        "CI results",
        "CI of every repository of a context in one call, instead of gh or the CI website each: the state of each head commit, and for a failure its job, step and the log lines that say why. Use after a push. wait: true waits up to 45 seconds for running CI and returns at the first failure; call again while it is pending. Commits not pushed are reported as not_pushed.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for all of the context.", maxItems: 200),
            McpProperty.Boolean("wait", "True to wait for running CI.")),
        McpCapabilities.Read,
        ReadOnly: true,
        OpenWorld: true);

    private sealed record Row(McpRepositoryRow Repository, CiCommitQuery? Query, string State, string? Detail, CiCommitStatus? Status)
    {
        public bool IsPending => Status is { } s && CiStates.IsPending(s.State);

        public bool IsFailed => Status?.State == CiState.Failed;
    }

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var (context, refusal) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var workspaceId = context!.Workspace.WorkspaceId;
        var provider = await providers.GetForWorkspaceAsync(workspaceId, cancellationToken);
        if (!provider.IsEnabled)
            return McpResult.Refused("NotSupportedByProfile", McpNextAction.None, "This Workspace has no CI provider, so GrayMoon knows no CI results for it.");
        var ids = call.Arguments.IntListOrNull("repositoryIds");
        if (ids is { Count: 0 })
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it for every repository.");

        // A commit or push made a moment ago may still be on its way into the stored state.
        if (syncNotifications is not null)
            await syncNotifications.WaitForPendingAsync(workspaceId, cancellationToken);
        var repositories = await reads.LoadAsync(context, ids?.ToList(), cancellationToken);
        var missing = ids?.Except(repositories.Select(r => r.RepositoryId)).ToList() ?? [];
        if (missing.Count > 0)
        {
            return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments,
                $"Not in this context: {string.Join(", ", missing)}.", new { repositoryIds = missing });
        }

        // A read only repository is not the user's work; its CI is reported only when it is named.
        var rows = repositories.Where(r => ids is not null || !r.IsReadOnly).Select(Start).ToList();
        rows = await ReadAsync(provider, rows, _ => true, cancellationToken);
        // Shown on the Agents page while it goes on, also while the logs of a failure are read below.
        using var shown = call.Arguments.BoolOrNull("wait") == true && rows.Any(r => r.IsPending) && !rows.Any(r => r.IsFailed)
            ? ciWaits.Begin(call.Caller, workspaceId, context.ContextId, Shown(rows))
            : null;
        if (shown is not null)
        {
            // The first failure ends the wait: it can be worked on while the others still run.
            while (rows.Any(r => r.IsPending) && !rows.Any(r => r.IsFailed) && Stopwatch.GetElapsedTime(started) + ciWait.Interval <= ciWait.Limit)
            {
                await Task.Delay(ciWait.Interval, cancellationToken);
                rows = await ReadAsync(provider, rows, r => r.IsPending, cancellationToken);
                shown.Report(Shown(rows));
            }

            if (rows.Any(r => r.IsPending) && !rows.Any(r => r.IsFailed))
                shown.ExpectNextCall();
        }

        var failures = await FailuresAsync(provider, rows, cancellationToken);
        return Answer(context, provider.Kind, rows, failures);
    }

    /// <summary>The rows CI answered for, as the Agents page counts them; one it did not answer for is left out.</summary>
    private static IEnumerable<OperationRepositoryProgress> Shown(IEnumerable<Row> rows) =>
        from row in rows
        where row.Status is { State: not CiState.Unknown }
        let runs = row.Status!.Runs
        let phase = row.Status.State switch
        {
            CiState.None => OperationRepositoryPhase.NoChecks,
            CiState.Passed or CiState.Skipped => OperationRepositoryPhase.ChecksPassed,
            CiState.Failed or CiState.Cancelled => OperationRepositoryPhase.ChecksFailed,
            _ => OperationRepositoryPhase.WaitingForChecks,
        }
        select new OperationRepositoryProgress(row.Repository.Name, phase, null, row.Query?.Commit,
            runs.Count(r => r.State == CiState.Passed), runs.Count(r => r.State == CiState.Failed), runs.Count(r => CiStates.IsPending(r.State)));

    /// <summary>What is known before CI is asked: which commit to ask about, or why there is none.</summary>
    private static Row Start(McpRepositoryRow r)
    {
        Row Known(CiState state, string detail) => new(r, null, McpResult.Name(state), detail, null);
        if (r.State is null)
            return Known(CiState.Unknown, "GrayMoon has not read this repository yet. Run gm_workspace_refresh.");
        if (!string.IsNullOrWhiteSpace(r.State.CheckedOutTag))
            return Known(CiState.None, $"On tag {r.State.CheckedOutTag}.");
        if (string.IsNullOrWhiteSpace(r.State.BranchName) || string.IsNullOrWhiteSpace(r.State.HeadCommit))
            return Known(CiState.Unknown, "The branch or its commit is not known. Run gm_workspace_refresh.");
        if (r.State.BranchHasUpstream == false && r.State.DefaultBranchAheadCommits == 0)
            return Known(CiState.None, "The branch has no commit of its own and is not pushed.");
        if (r.State.BranchHasUpstream == false || r.State.OutgoingCommits > 0)
            return new Row(r, null, NotPushed, "The head commit is not pushed, so CI has not seen it.", null);
        return new Row(r, new CiCommitQuery(r.RepositoryId, r.State.BranchName, r.State.HeadCommit), McpResult.Name(CiState.Unknown), null, null);
    }

    private async Task<List<Row>> ReadAsync(IWorkspaceCiProvider provider, List<Row> rows, Func<Row, bool> which, CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, options.Value.MaxParallelOperations));
        return [.. await Task.WhenAll(rows.Select(async row =>
        {
            if (row.Query is null || !which(row))
                return row;
            await gate.WaitAsync(cancellationToken);
            try
            {
                var status = await provider.ReadCommitStatusAsync(row.Query, cancellationToken);
                return row with { Status = status, State = McpResult.Name(status.State), Detail = status.Detail };
            }
            finally
            {
                gate.Release();
            }
        }))];
    }

    private sealed record Job(string Run, string Name, string? Step, IReadOnlyList<string>? Log);

    private sealed record Failure(IReadOnlyList<Job> Jobs, string? Error);

    private async Task<IReadOnlyDictionary<int, Failure>> FailuresAsync(IWorkspaceCiProvider provider, List<Row> rows, CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, Failure>();
        var logsLeft = MaxLogs;
        // Lowest dependency level first (the order of the rows): its failure is often the cause of the ones above it.
        foreach (var row in rows.Where(r => r.IsFailed))
        {
            var jobs = new List<Job>();
            string? error = null;
            foreach (var run in row.Status!.Runs.Where(r => r.State == CiState.Failed))
            {
                try
                {
                    var failed = await provider.ReadFailuresAsync(row.Repository.RepositoryId, run.Id, logsLeft, cancellationToken);
                    logsLeft -= failed.Count(f => f.Log is not null);
                    jobs.AddRange(failed.Select(f => new Job(run.Name, f.Name, f.Step, f.Log is null ? null : Excerpt(f.Log))));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not read the failed jobs of run {RunId} of {Repository}", run.Id, row.Repository.Name);
                    error = $"The failed jobs could not be read: {ex.Message}";
                }
            }

            result[row.Repository.RepositoryId] = new Failure(jobs, error);
        }

        return result;
    }

    private static IReadOnlyList<string> Excerpt(IReadOnlyList<string> log) =>
        EvidenceRedactor.Redact(string.Join('\n', CiLogExcerpt.Of(log)), out _).Split('\n');

    private static CallToolResult Answer(McpContextRef context, WorkspaceCiProvider provider, List<Row> rows, IReadOnlyDictionary<int, Failure> failures)
    {
        var passed = McpResult.Name(CiState.Passed);
        var unknown = McpResult.Name(CiState.Unknown);
        var overall = rows.Any(r => r.IsFailed) ? McpResult.Name(CiState.Failed)
            : rows.Any(r => r.State == NotPushed) ? NotPushed
            : rows.Any(r => r.State == unknown) ? unknown
            : McpResult.Name(CiStates.Combine(rows.Where(r => r.Status is not null).Select(r => r.Status!.State)));
        var pending = rows.Count(r => r.IsPending);
        var withoutLog = failures.Where(f => f.Value.Jobs.Any(j => j.Log is null)).Select(f => f.Key).ToList();
        return McpResult.Query(
            rows.Count == 0 ? McpQueryState.EmptyScope : McpQueryState.Matches,
            rows.Any(r => r.State == unknown) ? McpCoverage.Partial : McpCoverage.Complete,
            new
            {
                provider = provider.ToString(),
                contextId = context.ContextId,
                state = overall,
                counts = rows.GroupBy(r => r.State).ToDictionary(g => g.Key, g => g.Count()),
                // Passed repositories need no more than their name; the others say what and where.
                passed = rows.Where(r => r.State == passed).Select(r => r.Repository.Name).ToList() is { Count: > 0 } names ? names : null,
                repositories = rows.Where(r => r.State != passed).Select(r => new
                {
                    id = r.Repository.RepositoryId,
                    name = r.Repository.Name,
                    level = r.Repository.State?.DependencyLevel,
                    state = r.State,
                    branch = r.Query?.Branch,
                    commit = r.Query is { Commit: var c } ? c[..Math.Min(12, c.Length)] : null,
                    detail = r.Detail,
                    runs = r.Status?.Runs.Where(run => run.State != CiState.Passed).Select(run => new { name = run.Name, state = McpResult.Name(run.State), url = run.Url }).ToList() is { Count: > 0 } runs ? runs : null,
                    failedJobs = failures.GetValueOrDefault(r.Repository.RepositoryId)?.Jobs,
                    error = failures.GetValueOrDefault(r.Repository.RepositoryId)?.Error,
                }),
                nextAction = pending == 0 ? null : $"{pending} pending: call again with wait: true.",
                logsNotShown = withoutLog.Count == 0 ? null : withoutLog,
            });
    }
}
