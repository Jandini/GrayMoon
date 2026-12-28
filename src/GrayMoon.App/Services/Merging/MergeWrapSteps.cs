using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.PullRequests;
using GrayMoon.Application;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Merging;

/// <summary>The outcome of opening the wrap's pull requests: one result per repository.</summary>
public sealed record WrapOpenResult(OperationOutcomeStatus Status, string Summary, IReadOnlyList<OperationTargetResult> Targets);

/// <summary>The wrap's last step: whether the Feature was removed, and what it kept and why.</summary>
public sealed record WrapRemoval(bool Removed, string Message, IReadOnlyList<OperationTargetResult> Targets);

/// <summary>
/// The existing services the wrap of a merge run adds to <see cref="IMergeSteps"/>; a seam so the engine is tested
/// without GitHub, an AI provider or a Worker.
/// </summary>
public interface IMergeWrapSteps
{
    /// <summary>
    /// The pull requests the New Pull Request dialog would open in the context, each to the base it preselects, or why
    /// they cannot be planned (a base that cannot be resolved).
    /// </summary>
    Task<(IReadOnlyList<WrapPullRequest> PullRequests, string? Refusal)> PlanPullRequestsAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>The AI provider pinned for the Workspace on this machine when it is available, else why there is none.</summary>
    Task<(string? ProviderId, string? Refusal)> PinnedProviderAsync(int workspaceId, CancellationToken cancellationToken);

    /// <summary>A Feature: the branch each repository's pull request merges into (the parent it was made from, else its default branch).</summary>
    Task<IReadOnlyDictionary<int, string>> BaseBranchesAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    Task<WorkspaceFeatureContextId> WorkspaceContextIdAsync(int workspaceId, CancellationToken cancellationToken);

    /// <summary>
    /// Plans the pull requests again, refuses when they are not the ones approved, writes their title and description
    /// with the pinned provider (no fallback text), then Push &amp; Create.
    /// </summary>
    Task<WrapOpenResult> OpenPullRequestsAsync(int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyList<WrapPullRequest> pullRequests, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);

    /// <summary>Pulls one main checkout (merge, never a push). Null, or why it failed.</summary>
    Task<string?> PullAsync(int workspaceId, WorkspaceFeatureContextId workspaceContextId, int repositoryId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Before the Feature is removed: fetches the main checkouts and pulls each one that is behind on the branch it is on,
    /// never a push. What could not be pulled is in the result; it never stops the removal.
    /// </summary>
    Task<PullBehindResult> PullMainCheckoutsAsync(int workspaceId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the Feature only when nothing can be lost: the Remove dialog's review is read now, and a repository with
    /// any risk keeps the whole Feature. Pushed Feature branches are deleted on the remote, as the dialog ticks.
    /// </summary>
    Task<WrapRemoval> RemoveFeatureAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>The Remove dialog's review of a Feature with nothing left to merge, by <see cref="FeatureRemoval.Risks(RemoveFeaturePlan)"/>.</summary>
    Task<LeftoverFeaturePlan> ReviewLeftoverFeatureAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a Feature with nothing left to merge as <see cref="RemoveFeatureAsync"/> does: the review is read again now,
    /// and any risk keeps the whole Feature. Remote branches are deleted only when the person read that they are.
    /// </summary>
    Task<WrapRemoval> RemoveLeftoverFeatureAsync(WorkspaceFeatureContextId contextId, LeftoverFeatureRemoval authorized, CancellationToken cancellationToken);
}

public sealed class MergeWrapSteps(
    IDbContextFactory<AppDbContext> dbContextFactory,
    McpWorkspaceAccess access,
    McpPullRequestPlans plans,
    McpPullRequestOpener opener,
    IWorkspaceAiGenerationOperations ai,
    IWorkspaceSyncOperations sync,
    IWorkspaceFeatureOperations features,
    IFeatureRemovalQueue removals,
    IWorkspaceFeatureContextResolver contexts,
    IHostApplicationLifetime lifetime,
    IMainCheckoutsPull mainCheckouts) : IMergeWrapSteps
{
    public async Task<(IReadOnlyList<WrapPullRequest> PullRequests, string? Refusal)> PlanPullRequestsAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        var context = await access.GetContextAsync(workspaceId, contextId.Value, cancellationToken);
        if (context is null)
            return ([], "The context was not found.");
        var plan = await plans.PlanAsync(context, null, cancellationToken, refuseWhenNone: false);
        if (plan.Refusal is not null)
            return ([], RefusalText(plan.Refusal));
        return ([.. plan.Planned.Select(p => new WrapPullRequest(p.Repository.RepositoryId, p.Repository.Name, p.Repository.State?.DependencyLevel, p.HeadBranch, p.BaseBranch))], null);
    }

    public Task<(string? ProviderId, string? Refusal)> PinnedProviderAsync(int workspaceId, CancellationToken cancellationToken) =>
        PinnedProviderAsync(ai, workspaceId, cancellationToken);

    /// <summary>The pinned provider that writes pull request text without a person choosing one: here and in <c>gm_pull_request_create</c>.</summary>
    internal static async Task<(string? ProviderId, string? Refusal)> PinnedProviderAsync(
        IWorkspaceAiGenerationOperations ai, int workspaceId, CancellationToken cancellationToken)
    {
        var menu = await ai.GetProvidersAsync(workspaceId, cancellationToken);
        return menu.Pinned switch
        {
            { IsAvailable: true } pinned => (pinned.Id, null),
            { } pinned => (null, $"The AI provider pinned for this Workspace ({pinned.Label}) is not available{(pinned.Problem is { } p ? $": {p}" : "")}."),
            null => (null, "No AI provider is pinned for this Workspace, so GrayMoon cannot write the pull request text. A person pins one in GrayMoon (New Pull Request or Git Changes)."),
        };
    }

    public async Task<IReadOnlyDictionary<int, string>> BaseBranchesAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkspaceFeatureRepositories.AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.State != WorkspaceFeatureRepositoryState.Removed)
            .Join(db.WorkspaceRepositories.AsNoTracking().Where(l => l.WorkspaceId == workspaceId),
                r => r.WorkspaceRepositoryId, l => l.WorkspaceRepositoryId,
                (r, l) => new { l.RepositoryId, r.ParentBranchName, l.DefaultBranchName })
            .ToListAsync(cancellationToken);
        var result = new Dictionary<int, string>();
        foreach (var row in rows)
        {
            var branch = !string.IsNullOrWhiteSpace(row.ParentBranchName) ? PullRequestBaseResolver.StripOrigin(row.ParentBranchName) : row.DefaultBranchName;
            if (!string.IsNullOrWhiteSpace(branch))
                result[row.RepositoryId] = branch;
        }

        return result;
    }

    public Task<WorkspaceFeatureContextId> WorkspaceContextIdAsync(int workspaceId, CancellationToken cancellationToken) =>
        contexts.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);

    public async Task<WrapOpenResult> OpenPullRequestsAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyList<WrapPullRequest> pullRequests, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        WrapOpenResult Failed(string why) => new(OperationOutcomeStatus.Failed, why,
            [.. pullRequests.Select(p => new OperationTargetResult(p.RepositoryName, OperationOutcomeStatus.Failed, "Not opened."))]);

        var context = await access.GetContextAsync(workspaceId, contextId.Value, cancellationToken);
        if (context is null)
            return Failed("The context was not found; no pull request was opened.");
        var plan = await plans.PlanAsync(context, [.. pullRequests.Select(p => p.RepositoryId)], cancellationToken, refuseWhenNone: false);
        if (plan.Refusal is not null)
            return Failed($"The pull requests could not be planned again: {RefusalText(plan.Refusal)} No pull request was opened.");
        var approved = pullRequests.Select(p => $"{p.RepositoryId}\t{p.HeadBranch}\t{p.BaseBranch}").Order().ToList();
        var now = plan.Planned.Select(p => $"{p.Repository.RepositoryId}\t{p.HeadBranch}\t{p.BaseBranch}").Order().ToList();
        if (!approved.SequenceEqual(now))
            return Failed("The pull requests to open changed since the plan was approved. No pull request was opened; plan again.");

        var (providerId, noProvider) = await PinnedProviderAsync(workspaceId, cancellationToken);
        if (providerId is null)
            return Failed($"{noProvider} No pull request was opened.");

        progress?.Report(new OperationProgress($"Writing the text of {plan.Planned.Count} pull requests..."));
        var text = await ai.GeneratePullRequestTextAsync(
            new AiPullRequestScope(workspaceId, contextId, [.. plan.Planned.Select(p => new AiPullRequestRepository(p.Repository.RepositoryId, p.HeadBranch, p.BaseBranch))]),
            providerId, cancellationToken);
        if (text.Value is null)
            return Failed($"GrayMoon could not write the pull request text: {text.Failure?.Message ?? "no text came back"}. No pull request was opened.");

        var opening = await opener.OpenAsync(context, plan.Planned, text.Value.Title, text.Value.Description, draft: false,
            m => progress?.Report(new OperationProgress(m)), cancellationToken);
        return new WrapOpenResult(opening.Status, opening.Summary, opening.Targets);
    }

    public async Task<string?> PullAsync(int workspaceId, WorkspaceFeatureContextId workspaceContextId, int repositoryId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var result = await sync.PullWithoutPushAsync(workspaceId, workspaceContextId, repositoryId, progress, cancellationToken);
        // The reason of the repository itself (a conflict, for example), not only that the pull failed.
        return result.Success ? null : result.RepoErrors?.GetValueOrDefault(repositoryId) ?? result.Error ?? "The pull failed.";
    }

    public Task<PullBehindResult> PullMainCheckoutsAsync(int workspaceId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken) =>
        mainCheckouts.RunAsync(workspaceId, progress, cancellationToken);

    public Task<WrapRemoval> RemoveFeatureAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        RemoveReviewedAsync(contextId, deleteRemoteBranches: null, cancellationToken);

    public async Task<LeftoverFeaturePlan> ReviewLeftoverFeatureAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        ReviewOf(await features.AnalyzeRemoveFeatureAsync(contextId, cancellationToken));

    // Only what the person read: a branch pushed since the plan stays on the remote.
    public Task<WrapRemoval> RemoveLeftoverFeatureAsync(WorkspaceFeatureContextId contextId, LeftoverFeatureRemoval authorized, CancellationToken cancellationToken) =>
        RemoveReviewedAsync(contextId, authorized.DeleteRemoteBranches, cancellationToken);

    /// <summary>Reads the review now and queues the removal, or keeps the Feature and names every risk.</summary>
    /// <param name="deleteRemoteBranches">Null at the end of a merge run or wrap: by the Remove dialog's rule (<see cref="FeatureRemoval.RemoteChoice"/>).</param>
    private async Task<WrapRemoval> RemoveReviewedAsync(WorkspaceFeatureContextId contextId, bool? deleteRemoteBranches, CancellationToken cancellationToken)
    {
        var plan = await features.AnalyzeRemoveFeatureAsync(contextId, cancellationToken);
        var review = ReviewOf(plan);
        if (review.Error is not null)
            return new WrapRemoval(false, $"The Feature was kept: its details could not be read ({review.Error}).", []);
        if (review.Risks.Count > 0)
        {
            // Only the end of a merge run or wrap follows merges; a leftover Feature's run merged nothing.
            var next = !review.RisksCanPass ? "A person removes it in GrayMoon."
                : $"{(deleteRemoteBranches is null ? "The pull requests are merged. " : "")}This can pass: call gm_merge for this Feature again later to remove it. "
                    + "That call plans only the removal and needs a new authorization from the person. A person can also remove it in GrayMoon.";
            // Before the names: the journal cuts a long summary at its end.
            var why = (review.Kinds & FeatureRemovalRiskKinds.Uncommitted) == 0
                ? "The Feature was kept, because removing it could lose work:"
                : $"The Feature was kept, because removing it could lose work. {WorkspaceMergeOperations.OwnFilesNote} What could be lost:";
            return new WrapRemoval(false, $"{why} {review.RiskText}. {next}",
                [.. review.Risks.Select(r => new OperationTargetResult(r.RepositoryName, OperationOutcomeStatus.Skipped, $"Kept: {string.Join(", ", r.Risks)}."))]);
        }

        return await QueueRemovalAsync(contextId, plan, deleteRemoteBranches ?? review.DeletesRemoteBranches);
    }

    private static LeftoverFeaturePlan ReviewOf(RemoveFeaturePlan plan) => plan.Success
        ? new LeftoverFeaturePlan(null, FeatureRemoval.Risks(plan), FeatureRemoval.RemoteChoice(plan))
        : new LeftoverFeaturePlan(plan.Error ?? "no reason given", [], false);

    /// <summary>The removal of a reviewed Feature through the Remove dialog's queue. Nothing is forced.</summary>
    private async Task<WrapRemoval> QueueRemovalAsync(WorkspaceFeatureContextId contextId, RemoveFeaturePlan plan, bool deleteRemoteBranches)
    {
        var completed = new TaskCompletionSource<OperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(FeatureRemovalCompleted c)
        {
            if (c.FeatureContextId == contextId)
                completed.TrySetResult(c.Result);
        }

        removals.Completed += OnCompleted;
        try
        {
            if (!await removals.TryEnqueueAsync(contextId, new RemoveFeatureOptions { AnalyzedPlan = plan, DeleteRemoteBranches = deleteRemoteBranches }, CancellationToken.None))
                return new WrapRemoval(false, "The Feature was kept: it is already being removed.", []);
            // Not cancellable once queued, as on the page; only shutdown stops the wait.
            var report = FeatureRemoval.ToReport(await completed.Task.WaitAsync(lifetime.ApplicationStopping), plan);
            return new WrapRemoval(report.Status == OperationOutcomeStatus.Succeeded, report.Message ?? "The removal did not report.", report.Targets ?? []);
        }
        finally
        {
            removals.Completed -= OnCompleted;
        }
    }

    /// <summary>The message of a gm_ refusal (its JSON payload after the status line).</summary>
    internal static string RefusalText(ModelContextProtocol.Protocol.CallToolResult refusal)
    {
        var text = refusal.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
        var json = text.IndexOf('\n') is var at and >= 0 ? text[(at + 1)..] : text;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            if (document.RootElement.TryGetProperty("message", out var message) && message.GetString() is { Length: > 0 } value)
                return value;
        }
        catch (System.Text.Json.JsonException)
        {
            // Not a refusal payload: the status line says what there is.
        }

        return text.Length > 0 ? text : "the pull requests could not be planned.";
    }
}