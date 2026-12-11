using GrayMoon.App.Models;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Integration;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Integration;

/// <summary>How long a merge waits for its pull request to become ready, and how often it looks.</summary>
public sealed record IntegrationTiming(TimeSpan Poll, TimeSpan ReadinessTimeout)
{
    public static IntegrationTiming Default { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30));
}

/// <summary>
/// The integration engine (<see cref="IWorkspaceIntegrationOperations"/>). Per wave: the lowest dependency level that
/// still has an open pull request in scope. Each merge needs the context's pushed head (upstream set, nothing
/// outgoing) to equal the provider's head and a clean mergeable state; a pending state is waited for on the App's
/// clock, a conflict or a moved head blocks. A merge whose reply is lost is Unknown and never sent again. After a
/// wave the context is refreshed and Update and Push runs; the next wave reads everything again. The run stops at the
/// first wave that does not merge completely, at the wave limit, or when the authorization is no longer active.
/// </summary>
public sealed class WorkspaceIntegrationOperations(
    IIntegrationSteps steps,
    TimeProvider clock,
    ILogger<WorkspaceIntegrationOperations> logger,
    IntegrationTiming? timing = null) : IWorkspaceIntegrationOperations
{
    private readonly IntegrationTiming _timing = timing ?? IntegrationTiming.Default;

    public const string WorkspaceContextRefusal =
        "Integration runs in a Feature. In the Workspace context a merged producer's version is only known after its checkout returns to the default branch, which the workflow does not do.";

    public async Task<IntegrationPlan> PlanAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        var facts = await steps.LoadAsync(workspaceId, contextId, cancellationToken);
        if (facts is null)
            return new IntegrationPlan("The context was not found.", []);
        if (!facts.IsFeature)
            return new IntegrationPlan(WorkspaceContextRefusal, []);
        return new IntegrationPlan(null, facts.Repositories.Select(Classify)
            .OrderBy(t => t.Level ?? int.MaxValue).ThenBy(t => t.RepositoryName, StringComparer.OrdinalIgnoreCase).ToList());
    }

    internal static IntegrationTarget Classify(IntegrationRepositoryFacts r)
    {
        IntegrationTarget Target(IntegrationTargetState state, string? reason = null) =>
            new(r.RepositoryId, r.Name, r.Level, r.PullRequestNumber, r.HeadCommit, state, reason);

        if (r.IsReadOnly)
            return Target(IntegrationTargetState.NoWork, "read only");
        if (r.PullRequestMerged)
            return Target(IntegrationTargetState.Merged);
        if (r.PullRequestNumber is null || !string.Equals(r.PullRequestState, "open", StringComparison.OrdinalIgnoreCase))
            return Target(IntegrationTargetState.NoWork, "no open pull request");
        if (r.Level is null)
            return Target(IntegrationTargetState.Blocked, "dependency level unknown");
        if (string.IsNullOrWhiteSpace(r.HeadCommit) || r.HasUpstream != true || r.OutgoingCommits != 0)
            return Target(IntegrationTargetState.Blocked, "the branch is not pushed (or its state is unknown)");
        return Target(IntegrationTargetState.Pending);
    }

    public async Task<IntegrationRunResult> RunAsync(IntegrationRun run, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var results = new Dictionary<int, OperationTargetResult>();
        var merged = 0;
        IntegrationRunResult Stop(OperationOutcomeStatus status, string summary, int waves) =>
            new(merged > 0 && status is OperationOutcomeStatus.Blocked or OperationOutcomeStatus.Failed ? OperationOutcomeStatus.Partial : status,
                summary, results.Values.ToList(), waves);

        for (var wave = 1; ; wave++)
        {
            var plan = await PlanAsync(run.WorkspaceId, run.ContextId, cancellationToken);
            if (plan.Refusal is not null)
                return Stop(OperationOutcomeStatus.Blocked, plan.Refusal, wave - 1);

            var open = plan.Targets.Where(t => run.RepositoryIds.Contains(t.RepositoryId)
                && t.State is IntegrationTargetState.Pending or IntegrationTargetState.Blocked).ToList();
            if (open.Count == 0)
                return Stop(OperationOutcomeStatus.Succeeded, merged == 0 ? "Nothing was left to merge." : $"{merged} pull requests were merged in {wave - 1} waves.", wave - 1);
            if (wave > run.MaxWaves)
                return Stop(OperationOutcomeStatus.Blocked, $"Stopped at the wave limit ({run.MaxWaves}); {open.Count} pull requests are still open.", wave - 1);

            var level = open.Min(t => t.Level ?? int.MaxValue);
            var current = open.Where(t => (t.Level ?? int.MaxValue) == level).ToList();
            progress.Report($"Wave {wave}: level {level}, {current.Count} pull requests");
            var mergedNow = new List<int>();
            var stopped = false;
            foreach (var target in current)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (target.State == IntegrationTargetState.Blocked)
                {
                    results[target.RepositoryId] = new(target.RepositoryName, OperationOutcomeStatus.Blocked, target.Reason);
                    stopped = true;
                    continue;
                }

                if (await run.CheckAuthorization(cancellationToken) is { } notAuthorized)
                    return Stop(OperationOutcomeStatus.Blocked, notAuthorized, wave);

                var ready = await WaitUntilReadyAsync(run.WorkspaceId, target, cancellationToken);
                if (ready is not null)
                {
                    results[target.RepositoryId] = new(target.RepositoryName, OperationOutcomeStatus.Blocked, ready);
                    stopped = true;
                    continue;
                }

                MergeResult result;
                try
                {
                    result = await steps.MergeAsync(run.WorkspaceId, run.ContextId, target.RepositoryId, target.PullRequestNumber!.Value, run.Method, target.HeadCommit!, cancellationToken);
                }
                catch (Exception ex)
                {
                    // The request may have reached the provider: never send it again; a person reconciles.
                    logger.LogWarning(ex, "Integration merge reply lost. WorkspaceId={WorkspaceId} RepositoryId={RepositoryId}", run.WorkspaceId, target.RepositoryId);
                    results[target.RepositoryId] = new(target.RepositoryName, OperationOutcomeStatus.Unknown,
                        $"The provider's answer to the merge of pull request {target.PullRequestNumber} was lost. It is not sent again; check it on the provider.");
                    return new(OperationOutcomeStatus.Unknown, "A merge has an unknown outcome; the workflow stopped and sends nothing again.", results.Values.ToList(), wave);
                }

                if (result.Success)
                {
                    merged++;
                    mergedNow.Add(target.RepositoryId);
                    results[target.RepositoryId] = new(target.RepositoryName, OperationOutcomeStatus.Succeeded, $"Pull request {target.PullRequestNumber} merged at {Short(target.HeadCommit)}.");
                }
                else
                {
                    results[target.RepositoryId] = new(target.RepositoryName, OperationOutcomeStatus.Failed, result.Message ?? "The provider did not merge it.");
                    stopped = true;
                }
            }

            if (stopped)
                return Stop(OperationOutcomeStatus.Blocked, $"Wave {wave} did not merge completely; the workflow stopped before any dependent pull request.", wave);

            progress.Report($"Wave {wave}: refreshing after the merge");
            if (await steps.RefreshAfterMergeAsync(run.WorkspaceId, run.ContextId, mergedNow, cancellationToken) is { } refreshError)
                return Stop(OperationOutcomeStatus.Blocked, refreshError, wave);

            if (open.Any(t => (t.Level ?? int.MaxValue) > level))
            {
                progress.Report($"Wave {wave}: updating and pushing the dependents");
                var update = await steps.UpdateAndPushAsync(run.WorkspaceId, run.ContextId, progress, cancellationToken);
                if (update.Status is not (UpdateAndPushStatus.Completed or UpdateAndPushStatus.NothingToPush))
                {
                    var why = update.Status == UpdateAndPushStatus.ApprovalRequired
                        ? "The push needs a person's approval for a normal push; a person decides in GrayMoon."
                        : update.Summary;
                    return Stop(OperationOutcomeStatus.Blocked, $"Update and Push after wave {wave} did not complete: {why}", wave);
                }
            }
        }
    }

    /// <summary>Null when the pull request is ready at the expected head; otherwise why it is not (after waiting for a pending state).</summary>
    private async Task<string?> WaitUntilReadyAsync(int workspaceId, IntegrationTarget target, CancellationToken cancellationToken)
    {
        var deadline = clock.GetUtcNow() + _timing.ReadinessTimeout;
        string last = "no answer from the provider";
        while (true)
        {
            var live = await steps.ReadPullRequestAsync(workspaceId, target.RepositoryId, target.PullRequestNumber!.Value, cancellationToken);
            if (live is not null)
            {
                var state = live.MergeableState?.ToLowerInvariant();
                if (!string.Equals(live.HeadSha, target.HeadCommit, StringComparison.OrdinalIgnoreCase))
                    last = $"the pull request's head {Short(live.HeadSha)} is not the pushed head {Short(target.HeadCommit)}";
                else if (state is "dirty" or "behind" or "draft" || live.Mergeable == false)
                    return $"not mergeable ({state ?? "conflicts"}); nothing is overridden";
                else if (state is "clean" or "has_hooks" && live.Mergeable == true)
                    return null;
                else
                    last = $"waiting for checks or reviews ({state ?? "unknown"})";
            }

            if (clock.GetUtcNow() >= deadline)
                return $"not ready after {_timing.ReadinessTimeout.TotalMinutes:0} minutes: {last}";
            await Task.Delay(_timing.Poll, clock, cancellationToken);
        }
    }

    private static string Short(string? sha) => string.IsNullOrEmpty(sha) ? "unknown" : sha[..Math.Min(12, sha.Length)];
}
