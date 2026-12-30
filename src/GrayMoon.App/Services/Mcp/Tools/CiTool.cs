using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.Worker;
using GrayMoon.Common.Ai;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_ci</c>: what CI says about the commits of a context, in one call: the state of every repository and, for a
/// failure, the failed job, step and the log lines that say why. It asks the Workspace's
/// <see cref="IWorkspaceCiProvider"/> and knows no CI system itself, so a new provider needs no change here.
/// <para>
/// The commit is the head of the context's own checkout. A commit that is not pushed was never seen by CI: it is
/// reported as <c>not_pushed</c>, never as the result of the commit before it. A provider that did not answer is
/// <c>unknown</c>, never green. Read only: it starts, reruns and cancels nothing.
/// </para>
/// <para>
/// With <c>wait</c> it reads what is still open again, as long as the call may stay open (<see cref="McpCallWait"/>). A
/// commit whose run does not start stays <c>not_started</c>, never green, but is waited for only
/// <see cref="McpCiWaits.RunStartLimit"/>.
/// </para>
/// </summary>
public sealed class CiTool(
    McpWorkspaceAccess access,
    McpContextReads reads,
    IWorkspaceCiProviderResolver providers,
    IOptions<WorkspaceOptions> options,
    McpCallWait callWait,
    McpCiWaits ciWaits,
    TimeProvider clock,
    ILogger<CiTool> logger,
    IWorkerSyncNotificationBarrier? syncNotifications = null) : IMcpTool
{
    /// <summary>Failed jobs whose log is read in one call; the others are named, and naming their repository reads theirs.</summary>
    internal const int MaxLogs = 6;

    private const string NotPushed = "not_pushed";

    private static readonly TimeSpan FirstInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan LaterInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LaterIntervalPerRepository = TimeSpan.FromSeconds(2);

    public McpToolDefinition Definition { get; } = new(
        "gm_ci",
        "CI results",
        "CI of every repository of a context in one call, instead of gh or the CI website each: the state of each head commit, and for a failure its job, step and the log lines that say why. Use after a push. wait: true waits for running CI and returns at the first failure; call again while it is pending. Commits not pushed are reported as not_pushed.",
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
        /// <summary>Until when a commit without a run is waited for; null when it has one or none is expected.</summary>
        public DateTimeOffset? RunDue { get; init; }

        /// <summary>No run started in time. The state stays not_started, but nothing waits for it any more.</summary>
        public bool RunMissing { get; init; }

        public bool IsPending => Status is { } s && CiStates.IsPending(s.State) && !RunMissing;

        public bool HasNoAnswer => Status is { NoAnswer: true };

        public bool IsFailed => Status?.State == CiState.Failed;
    }

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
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
            return await reads.RefuseMissingAsync(context, missing, "", cancellationToken);

        // A read only repository is not the user's work; its CI is reported only when it is named.
        var rows = repositories.Where(r => ids is not null || !r.IsReadOnly).Select(Start).ToArray();
        await ReadAsync(provider, call, context.ContextId, rows, _ => true, cancellationToken);
        var unanswered = 0;
        // Shown on the Agents page while it goes on, also while the logs of a failure are read below.
        using var shown = call.Arguments.BoolOrNull("wait") == true && rows.Any(r => r.IsPending) && !rows.Any(r => r.IsFailed)
            ? ciWaits.Begin(call.Caller, workspaceId, context.ContextId, Shown(rows))
            : null;
        if (shown is not null)
        {
            var waited = await callWait.RunAsync(call, asked: null, expiresAt: null,
                (wait, token) => FollowAsync(provider, call, context.ContextId, rows, shown, wait, token), cancellationToken);
            if (waited.Refusal is not null)
                return waited.Refusal;
            // A person can close the Workspace to agents, or remove the Feature, while the call waits.
            var (_, closed) = await McpToolArguments.ResolveContextAsync(access, call.Arguments, cancellationToken);
            if (closed is not null)
                return closed;
            // Only a call that waited read these again; without a wait an answer nobody gave is reported and that is all.
            unanswered = rows.Count(r => r.HasNoAnswer);
            if (rows.Any(IsOpen) && !rows.Any(r => r.IsFailed))
                shown.ExpectNextCall();
        }

        var failures = await FailuresAsync(provider, rows, cancellationToken);
        return Answer(context, provider.Kind, rows, failures, unanswered);
    }

    /// <summary>What a wait reads again: CI goes on, or the provider did not answer the last read.</summary>
    private static bool IsOpen(Row row) => row.IsPending || row.HasNoAnswer;

    /// <summary>
    /// Reads the open rows again until none is open, one failed, or <paramref name="wait"/> is over. <paramref name="rows"/>
    /// always hold the last answer of each repository, also when the end of the wait interrupts a read.
    /// </summary>
    private async Task<Row[]> FollowAsync(
        IWorkspaceCiProvider provider, McpToolCall call, int contextId, Row[] rows, McpCiWaits.Call shown, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (wait <= TimeSpan.Zero)
            return rows;
        using var over = new CancellationTokenSource(wait, clock);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, over.Token);
        try
        {
            // The first failure ends the wait: it can be worked on while the others still run.
            while (rows.Any(IsOpen) && !rows.Any(r => r.IsFailed))
            {
                await Task.Delay(NextRead(call, rows), clock, ended.Token);
                await ReadAsync(provider, call, contextId, rows, IsOpen, ended.Token);
                shown.Report(Shown(rows));
            }
        }
        catch (OperationCanceledException) when (over.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The wait is over: what was read last is the answer.
        }

        return rows;
    }

    /// <summary>
    /// The time until the next read: often in the first minute of the call, when a run starts or fails early, then slower the
    /// more repositories are open. A commit whose run is due earlier is read then, so nobody waits longer for it.
    /// </summary>
    private TimeSpan NextRead(McpToolCall call, Row[] rows)
    {
        var now = clock.GetUtcNow();
        var perRepository = LaterIntervalPerRepository * rows.Count(IsOpen);
        var interval = now - call.StartedAt < TimeSpan.FromMinutes(1) ? FirstInterval
            : perRepository > LaterInterval ? perRepository : LaterInterval;
        if (rows.Where(r => r.IsPending).Min(r => r.RunDue) is not { } due || due - now >= interval)
            return interval;
        // At least a second: a timer may end a moment early, and that must not read again and again.
        return due - now > TimeSpan.FromSeconds(1) ? due - now : TimeSpan.FromSeconds(1);
    }

    /// <summary>The rows CI answered for, as the Agents page counts them; one it did not answer for is left out.</summary>
    private static IEnumerable<OperationRepositoryProgress> Shown(IEnumerable<Row> rows) =>
        from row in rows
        where row.Status is { State: not CiState.Unknown }
        let runs = row.Status!.Runs
        let phase = row.Status.State switch
        {
            CiState.None => OperationRepositoryPhase.NoChecks,
            CiState.NotStarted when row.RunMissing => OperationRepositoryPhase.NoChecks,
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

    /// <summary>Reads the rows <paramref name="which"/> names and puts each answer in its place as it comes.</summary>
    private async Task ReadAsync(
        IWorkspaceCiProvider provider, McpToolCall call, int contextId, Row[] rows, Func<Row, bool> which, CancellationToken cancellationToken)
    {
        // One time for all of them, so commits read together are also due together.
        var readAt = clock.GetUtcNow();
        using var gate = new SemaphoreSlim(Math.Max(1, options.Value.MaxParallelOperations));
        await Task.WhenAll(rows.Select(async (row, i) =>
        {
            if (row.Query is null || !which(row))
                return;
            await gate.WaitAsync(cancellationToken);
            try
            {
                var status = await provider.ReadCommitStatusAsync(row.Query, cancellationToken);
                // A read the end of the wait broke off says nothing about the provider.
                if (status.NoAnswer)
                    cancellationToken.ThrowIfCancellationRequested();
                rows[i] = Answered(row, status, call.Caller.GrantId, contextId, readAt);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    /// <summary>The row with what CI said. A commit without a run is pending only until its run is due.</summary>
    private Row Answered(Row row, CiCommitStatus status, int grantId, int contextId, DateTimeOffset readAt)
    {
        var (repositoryId, commit) = (row.Query!.RepositoryId, row.Query.Commit);
        var answered = row with { Status = status, State = McpResult.Name(status.State), Detail = status.Detail, RunDue = null, RunMissing = false };
        if (status.Runs.Count > 0)
            ciWaits.RunStarted(grantId, contextId, repositoryId, commit);
        if (status.State != CiState.NotStarted)
            return answered;
        var due = ciWaits.WithoutRunSince(grantId, contextId, repositoryId, commit, readAt) + McpCiWaits.RunStartLimit;
        return readAt < due
            ? answered with { RunDue = due }
            : answered with { RunMissing = true, Detail = $"No CI run started for this commit within {McpCiWaits.RunStartLimit.TotalMinutes:0} minutes." };
    }

    private sealed record Job(string Run, string Name, string? Step, IReadOnlyList<string>? Log);

    private sealed record Failure(IReadOnlyList<Job> Jobs, string? Error);

    private async Task<IReadOnlyDictionary<int, Failure>> FailuresAsync(IWorkspaceCiProvider provider, Row[] rows, CancellationToken cancellationToken)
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

    private static CallToolResult Answer(McpContextRef context, WorkspaceCiProvider provider, Row[] rows, IReadOnlyDictionary<int, Failure> failures, int unanswered)
    {
        var passed = McpResult.Name(CiState.Passed);
        var unknown = McpResult.Name(CiState.Unknown);
        var overall = rows.Any(r => r.IsFailed) ? McpResult.Name(CiState.Failed)
            : rows.Any(r => r.State == NotPushed) ? NotPushed
            : rows.Any(r => r.State == unknown) ? unknown
            : McpResult.Name(CiStates.Combine(rows.Where(r => r.Status is not null).Select(r => r.Status!.State)));
        var pending = rows.Count(r => r.IsPending);
        List<string> open = [];
        if (pending > 0)
            open.Add($"{pending} pending");
        if (unanswered > 0)
            open.Add($"{unanswered} without an answer");
        var withoutLog = failures.Where(f => f.Value.Jobs.Any(j => j.Log is null)).Select(f => f.Key).ToList();
        return McpResult.Query(
            rows.Length == 0 ? McpQueryState.EmptyScope : McpQueryState.Matches,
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
                nextAction = open.Count == 0 ? null : $"{string.Join(", ", open)}: call again with wait: true.",
                logsNotShown = withoutLog.Count == 0 ? null : withoutLog,
            });
    }
}
