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
/// still has an open pull request in scope. The wave first runs Update and Push up to that level only, so its pull
/// requests carry the versions their merged producers have on the default branch (the push waits for those packages),
/// then reads the context again. Each merge needs the context's pushed head (upstream set, nothing
/// outgoing) to equal the provider's head and a clean mergeable state; a pending state (checks of the new push) is
/// waited for on the App's clock, a conflict or a moved head blocks. A merge whose reply is lost is Unknown and never
/// sent again. In the Workspace context the merged repositories then return to the default branch (safe returns only),
/// and the context is refreshed; the next wave reads everything again. The run stops at the first
/// wave that does not merge (or return) completely, at a repository that needs a pull request, at the wave limit, or
/// when the authorization is no longer active. When nothing is left to merge in the Workspace context, every other
/// repository still on the integrated branch returns to the default branch.
/// </summary>
public sealed class WorkspaceIntegrationOperations(
    IIntegrationSteps steps,
    TimeProvider clock,
    ILogger<WorkspaceIntegrationOperations> logger,
    IntegrationTiming? timing = null) : IWorkspaceIntegrationOperations
{
    private readonly IntegrationTiming _timing = timing ?? IntegrationTiming.Default;

    public Task<IntegrationPlan> PlanAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        PlanAsync(workspaceId, contextId, integratedBranches: null, cancellationToken);

    /// <param name="integratedBranches">
    /// The branches the run integrates, fixed at its first wave. Null derives them from the repositories that have a
    /// pull request now (open or merged) on a branch other than their default branch.
    /// </param>
    private async Task<IntegrationPlan> PlanAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlySet<string>? integratedBranches, CancellationToken cancellationToken)
    {
        var facts = await steps.LoadAsync(workspaceId, contextId, cancellationToken);
        if (facts is null)
            return new IntegrationPlan("The context was not found.", []);

        var targets = facts.Repositories.Select(Classify).ToList();
        var branches = integratedBranches ?? IntegratedBranches(targets);
        var byId = facts.Repositories.ToDictionary(r => r.RepositoryId);
        targets = targets.Select(t => NeedsPullRequest(t, byId[t.RepositoryId], branches) ?? t)
            .OrderBy(t => t.Level ?? int.MaxValue).ThenBy(t => t.RepositoryName, StringComparer.OrdinalIgnoreCase).ToList();
        return new IntegrationPlan(null, targets, IsWorkspaceContext: !facts.IsFeature);
    }

    internal static IntegrationTarget Classify(IntegrationRepositoryFacts r)
    {
        IntegrationTarget Target(IntegrationTargetState state, string? reason = null) =>
            new(r.RepositoryId, r.Name, r.Level, r.PullRequestNumber, r.HeadCommit, state, reason, r.BranchName, r.DefaultBranchName);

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

    /// <summary>The branches of the repositories with a pull request (open or merged) that are not on their default branch.</summary>
    internal static HashSet<string> IntegratedBranches(IEnumerable<IntegrationTarget> targets) =>
        targets.Where(t => t.PullRequestNumber is not null && t.State is not IntegrationTargetState.NoWork && IsOffDefault(t))
            .Select(t => t.Branch!)
            .ToHashSet(StringComparer.Ordinal);

    private static bool IsOffDefault(IntegrationTarget t) =>
        !string.IsNullOrWhiteSpace(t.Branch) && !string.Equals(t.Branch, t.DefaultBranch, StringComparison.Ordinal);

    /// <summary>
    /// A repository with no open pull request whose commits beyond the default branch sit on an integrated branch: they
    /// would never reach the default branch. An unknown count is not read as commits (nothing is blocked on a guess).
    /// </summary>
    private static IntegrationTarget? NeedsPullRequest(IntegrationTarget t, IntegrationRepositoryFacts r, IReadOnlySet<string> integratedBranches)
    {
        if (t.State != IntegrationTargetState.NoWork || r.IsReadOnly || r.AheadOfDefault is not > 0 || !IsOffDefault(t) || !integratedBranches.Contains(t.Branch!))
            return null;
        return t with
        {
            State = IntegrationTargetState.NeedsPullRequest,
            Reason = $"{r.AheadOfDefault} commits beyond {t.DefaultBranch ?? "the default branch"} on {t.Branch} and no open pull request; open one and plan again",
        };
    }

    public async Task<IntegrationRunResult> RunAsync(IntegrationRun run, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var results = new Dictionary<int, OperationTargetResult>();
        var merged = 0;
        IntegrationRunResult Stop(OperationOutcomeStatus status, string summary, int waves) =>
            new(merged > 0 && status is OperationOutcomeStatus.Blocked or OperationOutcomeStatus.Failed ? OperationOutcomeStatus.Partial : status,
                summary, results.Values.ToList(), waves);

        IReadOnlySet<string>? integratedBranches = null;
        for (var wave = 1; ; wave++)
        {
            var plan = await PlanAsync(run.WorkspaceId, run.ContextId, integratedBranches, cancellationToken);
            if (plan.Refusal is not null)
                return Stop(OperationOutcomeStatus.Blocked, plan.Refusal, wave - 1);
            // Fixed once: in the Workspace context the merged repositories leave the branch as the run goes on.
            integratedBranches ??= IntegratedBranches(plan.Targets.Where(t => run.RepositoryIds.Contains(t.RepositoryId)));

            var missing = plan.Targets.Where(t => t.State == IntegrationTargetState.NeedsPullRequest).ToList();
            if (missing.Count > 0)
            {
                foreach (var t in missing)
                    results[t.RepositoryId] = new(t.RepositoryName, OperationOutcomeStatus.Blocked, t.Reason);
                return Stop(OperationOutcomeStatus.Blocked,
                    $"{string.Join(", ", missing.Select(t => t.RepositoryName))} has commits beyond the default branch but no open pull request, so they would never reach it. "
                    + "Nothing more is merged; open the pull requests and plan again.", wave - 1);
            }

            var open = plan.Targets.Where(t => run.RepositoryIds.Contains(t.RepositoryId)
                && t.State is IntegrationTargetState.Pending or IntegrationTargetState.Blocked).ToList();
            if (open.Count == 0)
            {
                var done = merged == 0 ? "Nothing was left to merge." : $"{merged} pull requests were merged in {wave - 1} waves.";
                if (!plan.IsWorkspaceContext)
                    return Stop(OperationOutcomeStatus.Succeeded, done, wave - 1);
                return await ReturnTheRestAsync(plan, integratedBranches, done, wave - 1);
            }

            if (wave > run.MaxWaves)
                return Stop(OperationOutcomeStatus.Blocked, $"Stopped at the wave limit ({run.MaxWaves}); {open.Count} pull requests are still open.", wave - 1);

            var level = open.Min(t => t.Level ?? int.MaxValue);
            if (level == int.MaxValue)
            {
                foreach (var t in open)
                    results[t.RepositoryId] = new(t.RepositoryName, OperationOutcomeStatus.Blocked, t.Reason);
                return Stop(OperationOutcomeStatus.Blocked, "The dependency level of the remaining pull requests is unknown; nothing more is merged.", wave - 1);
            }

            // Before its merge a level gets the dependencies its producers now have on the default branch, and only that
            // level: Update and Push up to it commits and pushes the new pins after their packages exist, so its pull
            // requests merge with default-branch dependencies only and the levels above are not pushed again and again.
            progress.Report($"Wave {wave}: updating and pushing level {level}");
            var update = await steps.UpdateAndPushAsync(run.WorkspaceId, run.ContextId, level, progress, cancellationToken);
            if (update.Status is not (UpdateAndPushStatus.Completed or UpdateAndPushStatus.NothingToPush))
            {
                var why = update.Status == UpdateAndPushStatus.ApprovalRequired
                    ? "The push needs a person's approval for a normal push; a person decides in GrayMoon."
                    : update.Summary;
                return Stop(OperationOutcomeStatus.Blocked, $"Update and Push of level {level} before wave {wave} did not complete, so it was not merged: {why}", wave - 1);
            }

            // The push moved heads: the wave merges at what is pushed now, read again.
            plan = await PlanAsync(run.WorkspaceId, run.ContextId, integratedBranches, cancellationToken);
            if (plan.Refusal is not null)
                return Stop(OperationOutcomeStatus.Blocked, plan.Refusal, wave - 1);
            missing = plan.Targets.Where(t => t.State == IntegrationTargetState.NeedsPullRequest).ToList();
            if (missing.Count > 0)
            {
                foreach (var t in missing)
                    results[t.RepositoryId] = new(t.RepositoryName, OperationOutcomeStatus.Blocked, t.Reason);
                return Stop(OperationOutcomeStatus.Blocked,
                    $"{string.Join(", ", missing.Select(t => t.RepositoryName))} gained commits beyond the default branch from the Update and Push of level {level} but has no open pull request, so they would never reach it. "
                    + "Nothing more is merged; open the pull requests and plan again.", wave - 1);
            }

            var current = plan.Targets.Where(t => run.RepositoryIds.Contains(t.RepositoryId)
                && t.State is IntegrationTargetState.Pending or IntegrationTargetState.Blocked && t.Level == level).ToList();
            progress.Report($"Wave {wave}: level {level}, {current.Count} pull requests");
            // A level is merged whole or not at all as far as GrayMoon can tell: nothing of it merges while one of its
            // pull requests cannot be merged, and every one of them must pass its CI first.
            var blocked = current.Where(t => t.State == IntegrationTargetState.Blocked).ToList();
            if (blocked.Count > 0)
            {
                foreach (var t in blocked)
                    results[t.RepositoryId] = new(t.RepositoryName, OperationOutcomeStatus.Blocked, t.Reason);
                return Stop(OperationOutcomeStatus.Blocked,
                    $"Level {level}: {string.Join(", ", blocked.Select(t => t.RepositoryName))} cannot be merged; nothing of the level was merged and the integration stopped.", wave - 1);
            }

            foreach (var target in current)
            {
                progress.Report($"Wave {wave}: waiting for {target.RepositoryName} pull request {target.PullRequestNumber} (checks and mergeability)");
                var ready = await WaitUntilReadyAsync(run.WorkspaceId, target, progress, cancellationToken);
                if (ready is not null)
                {
                    results[target.RepositoryId] = new(target.RepositoryName, OperationOutcomeStatus.Blocked, ready);
                    return Stop(OperationOutcomeStatus.Blocked,
                        $"Level {level}: {target.RepositoryName} pull request {target.PullRequestNumber} cannot be merged: {ready} Nothing of the level was merged and the integration stopped.", wave - 1);
                }
            }

            var mergedNow = new List<int>();
            foreach (var target in current)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await run.CheckAuthorization(cancellationToken) is { } notAuthorized)
                    return Stop(OperationOutcomeStatus.Blocked, notAuthorized, wave);

                // Tried even when GitHub reports the pull request blocked (a required review): the person's token may be
                // allowed to override it. GitHub decides; a refusal stops the whole integration.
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

                if (!result.Success)
                {
                    results[target.RepositoryId] = new(target.RepositoryName, OperationOutcomeStatus.Failed, result.Message ?? "The provider did not merge it.");
                    var left = mergedNow.Count == 0
                        ? ""
                        : $" {string.Join(", ", mergedNow.Select(id => results[id].Target))} of this level merged and stay on the branch until a person returns them (Return to Default).";
                    return Stop(OperationOutcomeStatus.Blocked,
                        $"GitHub did not merge {target.RepositoryName} pull request {target.PullRequestNumber}: {result.Message ?? "no reason given"}. The integration stopped.{left}", wave);
                }

                merged++;
                mergedNow.Add(target.RepositoryId);
                results[target.RepositoryId] = new(target.RepositoryName, OperationOutcomeStatus.Succeeded, $"Pull request {target.PullRequestNumber} merged at {Short(target.HeadCommit)}.");
            }

            // The Workspace context: a merged producer's version is the default branch's, which its checkout must be on
            // before the dependents are updated.
            if (plan.IsWorkspaceContext && mergedNow.Count > 0)
            {
                progress.Report($"Wave {wave}: returning the merged repositories to the default branch");
                var back = await steps.ReturnToDefaultAsync(run.WorkspaceId, run.ContextId, mergedNow, progress, cancellationToken);
                if (back.Error is not null)
                {
                    return Stop(OperationOutcomeStatus.Blocked,
                        $"Wave {wave} merged, but its repositories could not be returned to the default branch: {back.Error} Their dependents would not get the merged versions, so nothing more is merged.", wave);
                }

                var notReturned = new List<string>();
                foreach (var id in mergedNow)
                {
                    var prior = results[id];
                    // A merged repository the return did not answer for was not returned.
                    var outcome = back.Repositories.FirstOrDefault(o => o.RepositoryId == id)
                        ?? new IntegrationReturnOutcome(id, prior.Target, false, "The return did not report it.");
                    if (outcome.Settled)
                    {
                        results[id] = prior with { Message = $"{prior.Message} Back on the default branch." };
                    }
                    else
                    {
                        notReturned.Add(prior.Target);
                        results[id] = prior with { Status = OperationOutcomeStatus.Blocked, Message = $"{prior.Message} Not returned to the default branch: {outcome.Message}" };
                    }
                }

                if (notReturned.Count > 0)
                {
                    return Stop(OperationOutcomeStatus.Blocked,
                        $"Wave {wave} merged, but {string.Join(", ", notReturned)} could not return to the default branch safely, so its dependents would not get the merged version. "
                        + "Nothing more is merged; a person returns it in GrayMoon (Return to Default) and plans again.", wave);
                }
            }

            progress.Report($"Wave {wave}: refreshing after the merge");
            if (await steps.RefreshAfterMergeAsync(run.WorkspaceId, run.ContextId, mergedNow, cancellationToken) is { } refreshError)
                return Stop(OperationOutcomeStatus.Blocked, refreshError, wave);
        }

        // The Workspace context, nothing left to merge: every repository still on an integrated branch (no pull request,
        // or a merged one a person had left there) returns to the default branch, safe returns only.
        async Task<IntegrationRunResult> ReturnTheRestAsync(IntegrationPlan plan, IReadOnlySet<string> branches, string done, int waves)
        {
            var rest = plan.Targets.Where(t => IsOffDefault(t) && branches.Contains(t.Branch!)
                && t.State is IntegrationTargetState.NoWork or IntegrationTargetState.Merged).ToList();
            if (rest.Count == 0)
                return Stop(OperationOutcomeStatus.Succeeded, done, waves);

            progress.Report($"Returning {rest.Count} repositories on {string.Join(", ", branches)} to the default branch");
            var back = await steps.ReturnToDefaultAsync(run.WorkspaceId, run.ContextId, [.. rest.Select(t => t.RepositoryId)], progress, cancellationToken);
            if (back.Error is not null)
                return Stop(OperationOutcomeStatus.Blocked, $"{done} The repositories still on the branch could not be returned to the default branch: {back.Error}", waves);

            var left = new List<string>();
            foreach (var t in rest)
            {
                var outcome = back.Repositories.FirstOrDefault(o => o.RepositoryId == t.RepositoryId)
                    ?? new IntegrationReturnOutcome(t.RepositoryId, t.RepositoryName, false, "The return did not report it.");
                if (outcome.Settled)
                {
                    results[t.RepositoryId] = new(t.RepositoryName, OperationOutcomeStatus.Succeeded, $"Back on the default branch. {outcome.Message}".Trim());
                }
                else
                {
                    left.Add(t.RepositoryName);
                    results[t.RepositoryId] = new(t.RepositoryName, OperationOutcomeStatus.Blocked, $"Left on {t.Branch}: {outcome.Message}");
                }
            }

            return left.Count == 0
                ? Stop(OperationOutcomeStatus.Succeeded, $"{done} Every repository is back on its default branch.", waves)
                : Stop(OperationOutcomeStatus.Blocked,
                    $"{done} {string.Join(", ", left)} stayed on the branch because a return could lose commits; a person returns it in GrayMoon (Return to Default).", waves);
        }
    }

    /// <summary>
    /// Null when the pull request can be tried: the provider's head is the pushed head, it has no conflict, and its CI
    /// passed (or the Workspace or branch has no CI). A pending state is waited for on the App's clock; a conflict, a
    /// failed check or the timeout is the reason it cannot. Reviews are not judged here: the merge itself is tried.
    /// </summary>
    private async Task<string?> WaitUntilReadyAsync(int workspaceId, IntegrationTarget target, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var deadline = clock.GetUtcNow() + _timing.ReadinessTimeout;
        string last = "no answer from the provider";
        string? reported = null;
        while (true)
        {
            var live = await steps.ReadPullRequestAsync(workspaceId, target.RepositoryId, target.PullRequestNumber!.Value, cancellationToken);
            if (live is not null)
            {
                var state = live.MergeableState?.ToLowerInvariant();
                if (!string.Equals(live.HeadSha, target.HeadCommit, StringComparison.OrdinalIgnoreCase))
                    last = $"the pull request's head {Short(live.HeadSha)} is not the pushed head {Short(target.HeadCommit)}";
                else if (state is "dirty" or "behind" or "draft" || live.Mergeable == false)
                    return $"not mergeable ({state ?? "conflicts"}); nothing is overridden.";
                else if (live.Mergeable is null)
                    last = "GitHub is still computing whether it can be merged";
                else
                {
                    var checks = await steps.ReadChecksAsync(workspaceId, target.RepositoryId, target.PullRequestNumber.Value, target.HeadCommit!, target.Branch, cancellationToken);
                    switch (checks?.State)
                    {
                        case IntegrationChecksState.Failed:
                            return $"CI failed on {Short(target.HeadCommit)} ({checks.Detail}).";
                        case IntegrationChecksState.Passed or IntegrationChecksState.NoChecks or IntegrationChecksState.NotGated:
                            return null;
                        case null:
                            last = "GitHub did not answer for the checks";
                            break;
                        default:
                            last = $"waiting for CI on {Short(target.HeadCommit)} ({checks.Detail})";
                            break;
                    }
                }
            }

            if (last != reported)
            {
                progress.Report($"{target.RepositoryName}: {last}");
                reported = last;
            }

            if (clock.GetUtcNow() >= deadline)
                return $"not ready after {_timing.ReadinessTimeout.TotalMinutes:0} minutes: {last}.";
            await Task.Delay(_timing.Poll, clock, cancellationToken);
        }
    }

    private static string Short(string? sha) => string.IsNullOrEmpty(sha) ? "unknown" : sha[..Math.Min(12, sha.Length)];
}
