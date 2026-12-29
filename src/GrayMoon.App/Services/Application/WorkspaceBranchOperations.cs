using GrayMoon.Abstractions.Notifications;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Api.Endpoints;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Policy;
using GrayMoon.App.Services.Versions;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Git;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Application;

public sealed class WorkspaceBranchOperations(
    IWorkerBridge workerBridge,
    WorkspaceRepository workspaceRepository,
    GitHubRepositoryRepository repoRepository,
    AppDbContext dbContext,
    IDbContextFactory<AppDbContext> dbContextFactory,
    WorkspaceGitService workspaceGitService,
    WorkspaceRepositoryStateWriter stateWriter,
    IHubContext<WorkspaceSyncHub> hubContext,
    ConnectorHealthService connectorHealthService,
    WorkspaceBranchUpdateHandler updateHandler,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkspaceContextPathResolver pathResolver,
    IFeatureBranchGuard featureBranchGuard,
    IWorkspaceCapabilitiesResolver capabilitiesResolver,
    IWorkspaceManifestService manifestService,
    IServiceScopeFactory scopeFactory,
    IWorkspaceRepositoryOperationPolicy operationPolicy,
    ReferenceRevisionRecorder revisionRecorder,
    ILogger<WorkspaceBranchOperations> logger) : IWorkspaceBranchOperations
{
    /// <summary>A bad-request outcome with the policy message when the operation may not run on this repository, else null.</summary>
    private async Task<BranchHttpOutcome?> RefuseByPolicyAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        RepositoryOperation operation,
        CancellationToken cancellationToken)
    {
        var decision = await operationPolicy.EvaluateAsync(
            workspaceId, contextId, operation, repositoryId, cancellationToken: cancellationToken);
        return decision.IsAllowed ? null : BranchHttpOutcome.BadRequest(decision.Message ?? "The operation is not possible for this repository.");
    }

    public Task<BranchHttpOutcome> GetBranchesAsync(int workspaceId, int repositoryId, CancellationToken cancellationToken = default)
        => GetBranchesAsync(workspaceId, contextId: null, repositoryId, cancellationToken);

    public async Task<BranchHttpOutcome> GetBranchesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        CancellationToken cancellationToken = default)
        => await GetBranchesAsync(workspaceId, (WorkspaceFeatureContextId?)contextId, repositoryId, cancellationToken);

    private async Task<BranchHttpOutcome> GetBranchesAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId,
        int repositoryId,
        CancellationToken cancellationToken)
    {
        var resolved = await TryResolveLinkedRepoAsync(workspaceId, contextId, repositoryId, requireWorker: false, cancellationToken);
        if (resolved.Error != null)
            return resolved.Error;

        try
        {
            // Fresh context: the circuit-scoped dbContext may still track a WorkspaceRepositoryLink
            // written by an earlier open (e.g. feature/x) after merge+sync persisted main elsewhere.
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var wr = await db.WorkspaceRepositories
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.RepositoryId == repositoryId, cancellationToken);
            if (wr == null)
                return BranchHttpOutcome.NotFound("Repository is not in the given workspace.");

            var rows = await db.RepositoryBranches
                .AsNoTracking()
                .Where(rb => rb.WorkspaceRepositoryId == wr.WorkspaceRepositoryId)
                .ToListAsync(cancellationToken);

            var featureView = contextId is { } cid
                ? await LoadFeatureBranchViewAsync(db, workspaceId, cid, [wr.WorkspaceRepositoryId], cancellationToken)
                : null;

            return BranchHttpOutcome.Ok(BuildSnapshot(wr, rows, featureView));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting branches for repository {RepositoryId}", repositoryId);
            return BranchHttpOutcome.Problem("An error occurred while getting branches", 500);
        }
    }

    public async Task<IReadOnlyDictionary<int, WorkspaceBranchesSnapshot>> GetBranchesForRepositoriesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> repositoryIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repositoryIds);
        if (repositoryIds.Count == 0)
            return new Dictionary<int, WorkspaceBranchesSnapshot>();

        var ids = repositoryIds.Distinct().ToList();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var links = await FeatureMembership.Members(db, contextId)
            .Where(x => x.WorkspaceId == workspaceId && ids.Contains(x.RepositoryId))
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return new Dictionary<int, WorkspaceBranchesSnapshot>();

        var linkIds = links.Select(l => l.WorkspaceRepositoryId).ToList();
        var rowsByLinkId = (await db.RepositoryBranches
                .AsNoTracking()
                .Where(rb => linkIds.Contains(rb.WorkspaceRepositoryId))
                .ToListAsync(cancellationToken))
            .ToLookup(rb => rb.WorkspaceRepositoryId);
        var featureView = await LoadFeatureBranchViewAsync(db, workspaceId, contextId, linkIds, cancellationToken);

        return links.ToDictionary(
            l => l.RepositoryId,
            l => BuildSnapshot(l, rowsByLinkId[l.WorkspaceRepositoryId].ToList(), featureView));
    }

    /// <summary>
    /// What a Feature context changes about the persisted branch view, read in bulk for <paramref name="workspaceRepositoryIds"/>:
    /// the Feature's own current branch / tag and its expected Feature branch. Null for the special Workspace context.
    /// </summary>
    private sealed record FeatureBranchView(
        IReadOnlyDictionary<int, WorkspaceRepositoryContextState> StateByLinkId,
        IReadOnlyDictionary<int, WorkspaceFeatureRepository> FeatureRepositoryByLinkId,
        string? FeatureName);

    private async Task<FeatureBranchView?> LoadFeatureBranchViewAsync(
        AppDbContext db,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyCollection<int> workspaceRepositoryIds,
        CancellationToken cancellationToken)
    {
        var info = await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken);
        if (info.IsSpecialWorkspace)
            return null;

        var states = await db.WorkspaceRepositoryContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value && workspaceRepositoryIds.Contains(s.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);
        var featureRepositories = await db.WorkspaceFeatureRepositories
            .AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value && workspaceRepositoryIds.Contains(r.WorkspaceRepositoryId))
            .ToListAsync(cancellationToken);

        return new FeatureBranchView(
            states.GroupBy(s => s.WorkspaceRepositoryId).ToDictionary(g => g.Key, g => g.First()),
            featureRepositories.GroupBy(r => r.WorkspaceRepositoryId).ToDictionary(g => g.Key, g => g.First()),
            info.FeatureName);
    }

    private static WorkspaceBranchesSnapshot BuildSnapshot(
        WorkspaceRepositoryLink wr,
        IReadOnlyList<RepositoryBranch> rows,
        FeatureBranchView? featureView)
    {
        var localBranches = rows
            .Where(b => !b.IsRemote && !b.IsTag)
            .Select(b => b.BranchName)
            .OrderBy(b => b)
            .ToList();

        var remoteBranches = rows
            .Where(b => b.IsRemote && !b.IsTag)
            .Select(b => b.BranchName)
            .OrderBy(b => b)
            .ToList();

        // Tags are persisted with SortIndex matching the worker's "newest first" (creator-date descending) order.
        var tags = rows
            .Where(b => b.IsTag)
            .OrderBy(b => b.SortIndex)
            .ThenBy(b => b.BranchName)
            .Select(b => b.BranchName)
            .ToList();

        string? currentBranch = wr.BranchName;
        string? currentTag = wr.CheckedOutTag;

        if (featureView is not null)
        {
            if (featureView.StateByLinkId.TryGetValue(wr.WorkspaceRepositoryId, out var state))
            {
                currentBranch = state.BranchName;
                currentTag = state.CheckedOutTag;
            }

            // Feature branch may not yet be in shared RepositoryBranches (until Fetch).
            AddLocalBranch(localBranches, currentBranch);

            // The App cannot see whether the branch still exists, so it is offered whenever the Feature
            // repository has a live worktree and is not pinned to a tag.
            if (featureView.FeatureRepositoryByLinkId.TryGetValue(wr.WorkspaceRepositoryId, out var featureRepository)
                && featureRepository.State is WorkspaceFeatureRepositoryState.Ready or WorkspaceFeatureRepositoryState.NeedsRepair
                && featureView.FeatureName is { } featureName)
            {
                AddLocalBranch(localBranches, FeatureBranchPolicy.ExpectedBranch(featureName, featureRepository.PinnedTag, featureRepository.IsReferenceSnapshot));
            }
        }

        var defaultBranchRow = rows.FirstOrDefault(b => b.IsDefault && !b.IsTag);
        var defaultBranch = defaultBranchRow?.BranchName;
        if (defaultBranch == null && remoteBranches.Count > 0)
        {
            if (remoteBranches.Contains("main")) defaultBranch = "main";
            else if (remoteBranches.Contains("master")) defaultBranch = "master";
            else defaultBranch = remoteBranches.FirstOrDefault();
        }

        return new WorkspaceBranchesSnapshot
        {
            LocalBranches = localBranches,
            RemoteBranches = remoteBranches,
            CurrentBranch = currentBranch,
            DefaultBranch = defaultBranch,
            Tags = tags,
            CurrentTag = currentTag
        };
    }

    private static void AddLocalBranch(List<string> localBranches, string? branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName) || localBranches.Contains(branchName, StringComparer.OrdinalIgnoreCase))
            return;

        localBranches.Add(branchName);
        localBranches.Sort(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<BranchHttpOutcome> RefreshBranchesAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default)
    {
        var resolved = await TryResolveLinkedRepoAsync(workspaceId, contextId, repositoryId, requireWorker: true, cancellationToken);
        if (resolved.Error != null)
            return resolved.Error;

        var workspace = resolved.Workspace!;
        var repo = resolved.Repo!;
        var wr = resolved.Link!;

        try
        {
            var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            var workspaceRoot = workerArgs.WorkspaceRoot;
            var workspaceFolderName = workerArgs.WorkspaceFolderName;
            var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
            var args = new
            {
                workspaceName = workspaceFolderName,
                repositoryId = repo.RepositoryId,
                repositoryName = repo.RepositoryName,
                workspaceRoot,
                workspaceRepositoryName
            };
            var response = await workerBridge.SendCommandAsync("RefreshBranches", args, cancellationToken);

            var refreshResponse = WorkerResponseJson.DeserializeWorkerResponse<BranchesResponse>(response.Data);
            if (refreshResponse?.Success == false)
                return BranchHttpOutcome.Problem(refreshResponse.ErrorMessage ?? "Failed to refresh branches", 500);

            if (!response.Success)
                return BranchHttpOutcome.Problem(response.Error ?? "Failed to refresh branches", 500);

            if (refreshResponse != null)
            {
                var localBranches = refreshResponse.LocalBranches?.Where(b => !string.IsNullOrWhiteSpace(b)).ToList() ?? [];
                var remoteBranches = refreshResponse.RemoteBranches?.Where(b => !string.IsNullOrWhiteSpace(b)).ToList() ?? [];
                var tags = refreshResponse.Tags?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList() ?? [];
                await workspaceGitService.PersistBranchesAsync(
                    contextId,
                    wr.WorkspaceRepositoryId,
                    localBranches,
                    remoteBranches,
                    refreshResponse.DefaultBranch,
                    tags,
                    refreshResponse.CurrentTag,
                    cancellationToken);
                // Only the worker's git-config probe may set this. Matching the branch name against the
                // remote list marked any same-named branch as having an upstream, which showed the upstream
                // badge on branches that had never been pushed.
                // It goes to the state of the context the refresh ran in; the writer mirrors it onto the shared
                // link only for the special Workspace.
                if (refreshResponse.UpstreamProbed && string.IsNullOrWhiteSpace(refreshResponse.CurrentTag))
                {
                    await stateWriter.ApplyAsync(contextId, workspaceId, repositoryId, new RepositoryStateSnapshot
                    {
                        UpstreamProbed = true,
                        HasUpstream = refreshResponse.HasUpstream,
                    }, cancellationToken: cancellationToken);
                }
                await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);
            }

            return BranchHttpOutcome.Ok(response.Data);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error refreshing branches for repository {RepositoryId}", repositoryId);
            return BranchHttpOutcome.Problem("An error occurred while refreshing branches", 500);
        }
    }

    public async Task<BranchHttpOutcome> CheckoutAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        string? branchName,
        bool isTag,
        CancellationToken cancellationToken = default)
    {
        branchName = branchName?.StartsWith("origin/", StringComparison.OrdinalIgnoreCase) == true
            ? branchName.Substring("origin/".Length)
            : branchName;

        if (workspaceId <= 0 || repositoryId <= 0 || string.IsNullOrWhiteSpace(branchName))
            return BranchHttpOutcome.BadRequest("workspaceId, repositoryId, and branchName are required.");

        var refusal = await featureBranchGuard.CheckAsync(contextId, repositoryId, FeatureBranchAction.Checkout, branchName, isTag, cancellationToken);
        if (refusal != null)
            return BranchHttpOutcome.BadRequest(refusal);

        var policyRefusal = await RefuseByPolicyAsync(workspaceId, contextId, repositoryId, RepositoryOperation.ManualCheckout, cancellationToken);
        if (policyRefusal != null)
            return policyRefusal;

        var resolved = await TryResolveLinkedRepoAsync(workspaceId, contextId, repositoryId, requireWorker: true, cancellationToken);
        if (resolved.Error != null)
            return resolved.Error;

        var workspace = resolved.Workspace!;
        var repo = resolved.Repo!;
        var wr = resolved.Link!;
        // Read before any state write: the state writer clears the tag on this same tracked link.
        var leavingTag = !string.IsNullOrWhiteSpace(wr.CheckedOutTag);

        try
        {
            var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            var workspaceRoot = workerArgs.WorkspaceRoot;
            var workspaceFolderName = workerArgs.WorkspaceFolderName;
            var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;

            if (isTag)
            {
                var tagArgs = new
                {
                    workspaceName = workspaceFolderName,
                    repositoryId = repo.RepositoryId,
                    repositoryName = repo.RepositoryName,
                    tagName = branchName,
                    workspaceRoot,
                    workspaceRepositoryName
                };
                // A hook snapshot received before this moment describes the checkout this command leaves.
                var tagStartedAt = RepositoryStateFreshness.Now();
                var tagResponse = await workerBridge.SendCommandAsync("CheckoutTag", tagArgs, cancellationToken);
                var tagCheckout = WorkerResponseJson.DeserializeWorkerResponse<CheckoutTagResponse>(tagResponse.Data);
                var tagSuccess = tagCheckout?.Success ?? tagResponse.Success;
                var tagError = tagCheckout?.ErrorMessage ?? tagResponse.Error ?? "Failed to checkout tag";

                if (!tagSuccess)
                    return BranchHttpOutcome.Ok(new CheckoutBranchApiResult(false, tagError));

                var checkedOutTag = tagCheckout?.CurrentTag ?? branchName.Trim();
                await stateWriter.ApplyAsync(contextId, workspaceId, repositoryId, new RepositoryStateSnapshot
                {
                    CheckedOutTag = checkedOutTag,
                    HeadCommit = tagCheckout?.Commit,
                    IdentityProbed = true,
                }, new RepositoryStateWriteOptions { ReconcilePullRequest = true, OperationStartedAt = tagStartedAt });

                await UpdateFeaturePinnedTagAsync(contextId, wr.WorkspaceRepositoryId, checkedOutTag, cancellationToken);

                var pinError = await SetRepositoryTagPinAsync(
                    workspaceId, contextId, wr, repo, workspaceRepositoryName, checkedOutTag, tagCheckout?.Commit, cancellationToken);
                if (pinError is not null)
                    return BranchHttpOutcome.Ok(new CheckoutBranchApiResult(false, pinError));

                await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);

                await TriggerManifestDriftCheckAsync(wr, workspaceId, contextId, cancellationToken);

                return BranchHttpOutcome.Ok(new CheckoutBranchApiResult(true, null) { CurrentBranch = null });
            }

            var args = new
            {
                workspaceName = workspaceFolderName,
                repositoryId = repo.RepositoryId,
                repositoryName = repo.RepositoryName,
                branchName,
                workspaceRoot,
                workspaceRepositoryName
            };
            // A hook snapshot received before this moment describes the checkout this command leaves.
            var checkoutStartedAt = RepositoryStateFreshness.Now();
            var response = await workerBridge.SendCommandAsync("CheckoutBranch", args, cancellationToken);

            var checkoutResponse = WorkerResponseJson.DeserializeWorkerResponse<CheckoutBranchResponse>(response.Data);
            var commandSuccess = checkoutResponse?.Success ?? response.Success;
            var errorMessage = checkoutResponse?.ErrorMessage ?? response.Error ?? "Failed to checkout branch";

            if (!commandSuccess)
                return BranchHttpOutcome.Ok(new CheckoutBranchApiResult(false, errorMessage));

            var localBranchName = checkoutResponse?.CurrentBranch?.Trim();
            if (string.IsNullOrWhiteSpace(localBranchName))
                localBranchName = branchName.StartsWith("origin/", StringComparison.OrdinalIgnoreCase)
                    ? branchName.Substring("origin/".Length)
                    : branchName;
            if (!string.IsNullOrWhiteSpace(localBranchName))
            {
                await workspaceGitService.EnsureLocalBranchPersistedAsync(wr.WorkspaceRepositoryId, localBranchName, cancellationToken);
                await stateWriter.ApplyAsync(contextId, workspaceId, repositoryId, new RepositoryStateSnapshot
                {
                    BranchName = localBranchName,
                    // The effective version is decided per HEAD; the checkout moved it.
                    HeadCommit = checkoutResponse?.Commit,
                    IdentityProbed = true,
                }, new RepositoryStateWriteOptions { ReconcilePullRequest = true, OperationStartedAt = checkoutStartedAt });
            }

            if (leavingTag)
            {
                var pinError = await ClearRepositoryTagPinAsync(
                    workspaceId, contextId, wr, repo, workspaceRepositoryName, cancellationToken);
                if (pinError is not null)
                    return BranchHttpOutcome.Ok(new CheckoutBranchApiResult(false, pinError));
            }

            // A read-only repository that was switched through GrayMoon: the Workspace definition records the
            // new branch and commit. A failed write is a warning; the switch itself succeeded.
            string? recordWarning = null;
            if (wr is { IsReference: true, Role: WorkspaceRepositoryRole.Source })
            {
                recordWarning = await revisionRecorder.RecordAsync(
                    workspaceId, contextId, repositoryId, localBranchName, checkoutResponse?.Commit, cancellationToken);
            }

            await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);

            await TriggerManifestDriftCheckAsync(wr, workspaceId, contextId, cancellationToken);

            return BranchHttpOutcome.Ok(new CheckoutBranchApiResult(true, null) { CurrentBranch = checkoutResponse?.CurrentBranch, Warning = recordWarning });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error checking out branch for repository {RepositoryId}", repositoryId);
            return BranchHttpOutcome.Problem("An error occurred while checking out branch", 500);
        }
    }

    /// <summary>
    /// D8: a checkout of the Workspace-role repository changes the Workspace definition on disk, so drift is re-checked.
    /// Special Workspace context only (Features never run drift detection). Failure-isolated: never throws.
    /// </summary>
    private async Task TriggerManifestDriftCheckAsync(
        WorkspaceRepositoryLink wr,
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken)
    {
        if (wr.Role != WorkspaceRepositoryRole.Workspace)
            return;

        try
        {
            if ((await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace)
                WorkspaceManifestHooks.DetectDriftInBackground(scopeFactory, logger, workspaceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not schedule Workspace definition drift detection. WorkspaceId={WorkspaceId}", workspaceId);
        }
    }

    public async Task<BranchHttpOutcome> ReturnToDefaultAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        string? currentBranchName,
        bool deleteRemoteBranch,
        bool allowForceDeleteLocalBranch,
        CancellationToken cancellationToken = default)
    {
        if (workspaceId <= 0 || repositoryId <= 0 || string.IsNullOrWhiteSpace(currentBranchName))
            return BranchHttpOutcome.BadRequest("workspaceId, repositoryId, and currentBranchName are required.");

        var refusal = await featureBranchGuard.CheckAsync(contextId, repositoryId, FeatureBranchAction.ReturnToDefault, currentBranchName, isTag: false, cancellationToken);
        if (refusal != null)
            return BranchHttpOutcome.BadRequest(refusal);

        var policyRefusal = await RefuseByPolicyAsync(workspaceId, contextId, repositoryId, RepositoryOperation.ReturnToDefault, cancellationToken);
        if (policyRefusal != null)
            return policyRefusal;

        // Where the clean-up is not allowed (a reference repository), Return to Default is a plain switch to the
        // default branch: no branch is deleted, locally or on the remote, and nothing is discarded.
        var cleanup = await operationPolicy.EvaluateAsync(
            workspaceId, contextId, RepositoryOperation.ReturnToDefaultCleanup, repositoryId, cancellationToken: cancellationToken);
        if (!cleanup.IsAllowed)
            return await SwitchToDefaultBranchAsync(workspaceId, contextId, repositoryId, cancellationToken);

        var resolved = await TryResolveLinkedRepoAsync(workspaceId, contextId, repositoryId, requireWorker: true, cancellationToken);
        if (resolved.Error != null)
            return resolved.Error;

        var repo = resolved.Repo!;

        try
        {
            await connectorHealthService.EnsureConnectorHealthyForRepositoryAsync(repo.RepositoryId, cancellationToken);

            var returned = await workspaceGitService.ReturnToDefaultDirectAsync(
                workspaceId,
                contextId,
                repositoryId,
                currentBranchName,
                deleteRemoteBranch,
                allowForceDeleteLocalBranch,
                cancellationToken);

            if (!returned.Success)
                return BranchHttpOutcome.Problem(returned.ErrorMessage ?? "Failed to return to default branch", 500);

            await workspaceGitService.RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);

            // "warning" is set when the repository returned but its remote or local branch could not be deleted.
            return BranchHttpOutcome.Ok(new ReturnToDefaultApiResult(true, returned.Warning));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error returning to default branch for repository {RepositoryId}", repositoryId);
            return BranchHttpOutcome.Problem("An error occurred while returning to default branch", 500);
        }
    }

    private async Task<BranchHttpOutcome> SwitchToDefaultBranchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        CancellationToken cancellationToken)
    {
        var resolved = await TryResolveLinkedRepoAsync(workspaceId, contextId, repositoryId, requireWorker: true, cancellationToken);
        if (resolved.Error != null)
            return resolved.Error;

        var defaultBranchName = resolved.Link!.DefaultBranchName;
        if (string.IsNullOrWhiteSpace(defaultBranchName))
            return BranchHttpOutcome.BadRequest("The default branch of this repository is not known yet. Sync the repository first.");

        var checkout = await CheckoutAsync(workspaceId, contextId, repositoryId, defaultBranchName, isTag: false, cancellationToken);
        if (checkout.Body is not CheckoutBranchApiResult result)
            return checkout;

        if (!result.Success)
            return BranchHttpOutcome.Problem(result.ErrorMessage ?? "Failed to return to default branch", 500);

        await workspaceGitService.RecomputeAndBroadcastWorkspaceSyncedAsync(workspaceId, contextId, cancellationToken);
        return BranchHttpOutcome.Ok(new ReturnToDefaultApiResult(true, result.Warning));
    }

    public async Task<BranchHttpOutcome> GetCommonBranchesAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        if (workspaceId <= 0)
            return BranchHttpOutcome.BadRequest("workspaceId is required.");

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspaceExists = await db.Workspaces
            .AsNoTracking()
            .AnyAsync(w => w.WorkspaceId == workspaceId, cancellationToken);
        if (!workspaceExists)
            return BranchHttpOutcome.NotFound("Workspace not found.");

        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(wr => wr.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

        // Repos checked out on a tag do not participate in the common-branch intersection, and neither do those a
        // Workspace-wide checkout does not depend on: a read only repository is switched when it has the branch, and
        // never decides which branches are listed.
        links = links
            .Where(wr => !wr.IsOnTag
                && wr.Allows(RepositoryOperation.WorkspaceCheckout)
                && !wr.IsOptionalFor(RepositoryOperation.WorkspaceCheckout))
            .ToList();

        // One query for every link (instead of one per link), grouped by WorkspaceRepositoryId.
        var linkIds = links.Select(wr => wr.WorkspaceRepositoryId).ToList();
        var branchRows = await db.RepositoryBranches
            .AsNoTracking()
            .Where(rb => linkIds.Contains(rb.WorkspaceRepositoryId) && !rb.IsTag)
            .Select(rb => new { rb.WorkspaceRepositoryId, rb.BranchName, rb.IsRemote, rb.IsDefault })
            .ToListAsync(cancellationToken);
        var branchesByLink = branchRows
            .GroupBy(rb => rb.WorkspaceRepositoryId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // A repository with no branch at all (no commits yet) has nothing to switch to. It would empty the list for
        // every other repository, so it is not asked either. A Workspace-wide checkout still tries it and reports
        // git's answer on its row.
        links = links.Where(wr => branchesByLink.ContainsKey(wr.WorkspaceRepositoryId)).ToList();

        if (links.Count == 0)
        {
            return BranchHttpOutcome.Ok(new CommonBranchesApiResult
            {
                CommonBranchNames = [],
                CommonLocalBranchNames = [],
                CommonRemoteBranchNames = [],
                DefaultDisplayText = "multiple"
            });
        }

        var localBranchSets = new List<HashSet<string>>();
        var remoteBranchSets = new List<HashSet<string>>();
        var defaultBranchNames = new List<string>();
        foreach (var wr in links)
        {
            var branches = branchesByLink[wr.WorkspaceRepositoryId];

            localBranchSets.Add(
                branches
                    .Where(b => !b.IsRemote)
                    .Select(b => b.BranchName)
                    .Where(b => !string.IsNullOrWhiteSpace(b))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));

            remoteBranchSets.Add(
                branches
                    .Where(b => b.IsRemote)
                    .Select(b => b.BranchName)
                    .Where(b => !string.IsNullOrWhiteSpace(b))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));

            var defaultRow = branches.FirstOrDefault(b => b.IsDefault)?.BranchName;
            defaultBranchNames.Add(defaultRow ?? "");
        }

        var commonLocal = localBranchSets[0];
        for (var i = 1; i < localBranchSets.Count; i++)
            commonLocal.IntersectWith(localBranchSets[i]);

        var commonRemote = remoteBranchSets[0];
        for (var i = 1; i < remoteBranchSets.Count; i++)
            commonRemote.IntersectWith(remoteBranchSets[i]);

        var distinctDefaults = defaultBranchNames
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var defaultDisplayText = distinctDefaults.Count == 1 ? distinctDefaults[0] : "multiple";

        if (distinctDefaults.Count == 1)
            commonLocal.Remove(distinctDefaults[0]);

        var commonLocalBranchNames = commonLocal.OrderBy(b => b, StringComparer.OrdinalIgnoreCase).ToList();
        var commonRemoteBranchNames = commonRemote.OrderBy(b => b, StringComparer.OrdinalIgnoreCase).ToList();

        return BranchHttpOutcome.Ok(new CommonBranchesApiResult
        {
            CommonBranchNames = commonLocalBranchNames,
            CommonLocalBranchNames = commonLocalBranchNames,
            CommonRemoteBranchNames = commonRemoteBranchNames,
            DefaultDisplayText = defaultDisplayText
        });
    }

    public async Task<BranchHttpOutcome> CountReposWithLocalBranchAsync(int workspaceId, string? branchName, CancellationToken cancellationToken = default)
    {
        branchName = branchName?.Trim();
        if (workspaceId <= 0 || string.IsNullOrWhiteSpace(branchName))
            return BranchHttpOutcome.BadRequest("workspaceId and branchName are required.");

        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return BranchHttpOutcome.NotFound("Workspace not found.");

        var count = await dbContext.WorkspaceRepositories
            .Where(wr => wr.WorkspaceId == workspaceId)
            .Where(wr => dbContext.RepositoryBranches
                .Any(rb => rb.WorkspaceRepositoryId == wr.WorkspaceRepositoryId
                    && !rb.IsRemote
                    && rb.BranchName == branchName))
            .CountAsync(cancellationToken);

        return BranchHttpOutcome.Ok(new BranchExistsCount { Count = count });
    }

    public async Task<BranchHttpOutcome> CreateBranchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        string? newBranchName,
        string? baseBranch,
        CancellationToken cancellationToken = default)
    {
        newBranchName = newBranchName?.Trim();
        if (workspaceId <= 0 || repositoryId <= 0 || string.IsNullOrWhiteSpace(newBranchName))
            return BranchHttpOutcome.BadRequest("workspaceId, repositoryId, and newBranchName are required.");

        var refusal = await featureBranchGuard.CheckAsync(contextId, repositoryId, FeatureBranchAction.CreateBranch, newBranchName, isTag: false, cancellationToken);
        if (refusal != null)
            return BranchHttpOutcome.BadRequest(refusal);

        var policyRefusal = await RefuseByPolicyAsync(workspaceId, contextId, repositoryId, RepositoryOperation.CreateBranch, cancellationToken);
        if (policyRefusal != null)
            return policyRefusal;

        var resolved = await TryResolveLinkedRepoAsync(workspaceId, contextId, repositoryId, requireWorker: true, cancellationToken);
        if (resolved.Error != null)
            return resolved.Error;

        var workspace = resolved.Workspace!;
        var repo = resolved.Repo!;
        var wr = resolved.Link!;

        try
        {
            string baseBranchName;
            if (string.Equals(baseBranch, "__default__", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(baseBranch))
            {
                var defaultRow = await dbContext.RepositoryBranches
                    .Where(rb => rb.WorkspaceRepositoryId == wr.WorkspaceRepositoryId && rb.IsDefault)
                    .Select(rb => rb.BranchName)
                    .FirstOrDefaultAsync(cancellationToken);
                baseBranchName = defaultRow ?? "main";
            }
            else
            {
                baseBranchName = baseBranch;
            }

            var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            var workspaceRoot = workerArgs.WorkspaceRoot;
            var workspaceFolderName = workerArgs.WorkspaceFolderName;
            var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
            var capabilities = (await capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).ToRepositoryOperationCapabilities();
            var args = new
            {
                workspaceName = workspaceFolderName,
                repositoryName = repo.RepositoryName,
                newBranchName,
                baseBranchName,
                workspaceRoot,
                workspaceRepositoryName,
                workspaceId,
                capabilities
            };
            // A hook snapshot received before this moment describes the checkout this command leaves.
            var createStartedAt = RepositoryStateFreshness.Now();
            var response = await workerBridge.SendCommandAsync("CreateBranch", args, cancellationToken);

            var createResponse = WorkerResponseJson.DeserializeWorkerResponse<CreateBranchResponse>(response.Data);
            var success = createResponse?.Success ?? response.Success;
            var errorMessage = createResponse?.ErrorMessage ?? response.Error;

            if (!success)
                return BranchHttpOutcome.Ok(new CreateBranchApiResult { Success = false, Error = errorMessage ?? "Failed to create branch" });

            await workspaceGitService.EnsureLocalBranchPersistedAsync(wr.WorkspaceRepositoryId, newBranchName, cancellationToken);

            // Where the branch started, before the state below is applied (effective versions, design 5.2).
            var isSpecialWorkspace = (await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace;
            var baselineWarning = await BranchBaselineRecorder.RecordAsync(
                stateWriter, contextId, isSpecialWorkspace, wr.WorkspaceRepositoryId, repo.RepositoryName ?? $"#{repositoryId}",
                newBranchName, baseBranchName, createResponse, DateTime.UtcNow, logger, cancellationToken);

            // The branch the Worker reports checked out is recorded here, like a checkout does. The post-checkout
            // hook normally reports it too, but git runs no hook when the repository has no commits, and the row
            // then kept showing the old branch.
            // Read before the state write below clears the tag on this tracked link.
            var leavingTag = !string.IsNullOrWhiteSpace(wr.CheckedOutTag);
            var checkedOutBranch = createResponse?.CurrentBranch?.Trim();
            if (!string.IsNullOrWhiteSpace(checkedOutBranch))
            {
                await stateWriter.ApplyAsync(contextId, workspaceId, repositoryId, new RepositoryStateSnapshot
                {
                    BranchName = checkedOutBranch,
                    // What the Worker read after the checkout: the base commit of a new branch, the tip of one that
                    // was already there. Blank for a repository with no commits, which clears the stored commit.
                    HeadCommit = createResponse?.HeadCommitSha,
                    IdentityProbed = true,
                }, new RepositoryStateWriteOptions { ReconcilePullRequest = true, OperationStartedAt = createStartedAt });
            }

            if (leavingTag)
            {
                var pinError = await ClearRepositoryTagPinAsync(
                    workspaceId, contextId, wr, repo, workspaceRepositoryName, cancellationToken);
                if (pinError is not null)
                    return BranchHttpOutcome.Ok(new CreateBranchApiResult { Success = false, Error = pinError });
            }

            await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);

            return BranchHttpOutcome.Ok(new CreateBranchApiResult { Success = true, AlreadyExisted = createResponse?.AlreadyExisted == true, Warning = baselineWarning });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating branch for repository {RepositoryId}", repositoryId);
            return BranchHttpOutcome.Problem("An error occurred while creating branch", 500);
        }
    }

    public async Task<BranchHttpOutcome> SetUpstreamAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        string? branchName,
        CancellationToken cancellationToken = default)
    {
        branchName = branchName?.Trim();
        if (workspaceId <= 0 || repositoryId <= 0 || string.IsNullOrWhiteSpace(branchName))
            return BranchHttpOutcome.BadRequest("workspaceId, repositoryId, and branchName are required.");

        var policyRefusal = await RefuseByPolicyAsync(workspaceId, contextId, repositoryId, RepositoryOperation.SetUpstream, cancellationToken);
        if (policyRefusal != null)
            return policyRefusal;

        var resolved = await TryResolveLinkedRepoAsync(workspaceId, contextId, repositoryId, requireWorker: true, cancellationToken);
        if (resolved.Error != null)
            return resolved.Error;

        var workspace = resolved.Workspace!;
        var repo = resolved.Repo!;
        var wr = resolved.Link!;

        try
        {
            var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            var workspaceRoot = workerArgs.WorkspaceRoot;
            var workspaceFolderName = workerArgs.WorkspaceFolderName;
            var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
            var args = new
            {
                workspaceName = workspaceFolderName,
                repositoryName = repo.RepositoryName,
                branchName,
                workspaceRoot,
                workspaceRepositoryName,
                repositoryId
            };
            var response = await workerBridge.SendCommandAsync("SetUpstreamBranch", args, cancellationToken);

            var upstreamResponse = WorkerResponseJson.DeserializeWorkerResponse<SetUpstreamBranchResponse>(response.Data);
            var success = upstreamResponse?.Success ?? response.Success;
            var errorMessage = upstreamResponse?.ErrorMessage ?? response.Error;

            if (!success)
                return BranchHttpOutcome.Ok(new CreateBranchApiResult { Success = false, Error = errorMessage ?? "Failed to set upstream" });

            await workspaceGitService.EnsureRemoteBranchRowPersistedAsync(wr.WorkspaceRepositoryId, branchName, cancellationToken);

            await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);

            return BranchHttpOutcome.Ok(new CreateBranchApiResult { Success = true });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error setting upstream for repository {RepositoryId}", repositoryId);
            return BranchHttpOutcome.Problem("An error occurred while setting upstream", 500);
        }
    }

    public async Task<BranchHttpOutcome> DeleteBranchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        string? branchName,
        bool isRemote,
        bool force,
        CancellationToken cancellationToken = default)
    {
        branchName = branchName?.Trim();
        if (workspaceId <= 0 || repositoryId <= 0 || string.IsNullOrWhiteSpace(branchName))
            return BranchHttpOutcome.BadRequest("workspaceId, repositoryId, and branchName are required.");

        // Deleting a remote branch, or a local one git would only delete by force, can lose commits.
        var deleteOperation = isRemote || force
            ? RepositoryOperation.DeleteBranchRemoteOrForced
            : RepositoryOperation.DeleteLocalBranch;
        var policyRefusal = await RefuseByPolicyAsync(workspaceId, contextId, repositoryId, deleteOperation, cancellationToken);
        if (policyRefusal != null)
            return policyRefusal;

        var resolved = await TryResolveLinkedRepoAsync(workspaceId, contextId, repositoryId, requireWorker: false, cancellationToken);
        if (resolved.Error != null)
            return resolved.Error;

        var workspace = resolved.Workspace!;
        var repo = resolved.Repo!;
        var wr = resolved.Link!;

        if (!isRemote)
        {
            var currentBranch = await GetCurrentBranchAsync(workspaceId, contextId, wr.WorkspaceRepositoryId, cancellationToken);

            if (string.Equals(currentBranch, branchName, StringComparison.OrdinalIgnoreCase))
                return BranchHttpOutcome.BadRequest("Cannot delete the current branch. Check out another branch first.");
        }

        if (!workerBridge.IsWorkerConnected)
            return BranchHttpOutcome.Problem("Worker not connected.", 503);

        try
        {
            var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            var workspaceRoot = workerArgs.WorkspaceRoot;
            var workspaceFolderName = workerArgs.WorkspaceFolderName;
            var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
            var args = new
            {
                workspaceName = workspaceFolderName,
                repositoryName = repo.RepositoryName,
                branchName,
                isRemote,
                force,
                bearerToken = ConnectorHelpers.UnprotectToken(repo.Connector?.UserToken),
                workspaceRoot,
                workspaceRepositoryName
            };
            var response = await workerBridge.SendCommandAsync("DeleteBranch", args, cancellationToken);

            var deleteResponse = WorkerResponseJson.DeserializeWorkerResponse<DeleteBranchResponse>(response.Data);
            var success = deleteResponse?.Success ?? response.Success;
            var errorMessage = deleteResponse?.ErrorMessage ?? response.Error;

            if (!success)
                return BranchHttpOutcome.Ok(new DeleteBranchApiResult { Success = false, Error = errorMessage ?? "Failed to delete branch" });

            await workspaceGitService.RemoveBranchPersistedAsync(wr.WorkspaceRepositoryId, branchName, isRemote, cancellationToken);
            if (!isRemote)
                await stateWriter.DeleteBranchBaselineAsync(contextId, wr.WorkspaceRepositoryId, branchName, cancellationToken);

            if (isRemote && string.Equals(await GetCurrentBranchAsync(workspaceId, contextId, wr.WorkspaceRepositoryId, cancellationToken), branchName, StringComparison.OrdinalIgnoreCase))
            {
                // The deleted remote branch was this context's upstream; the shared link changes only for the special Workspace.
                await stateWriter.ApplyAsync(contextId, workspaceId, repositoryId, new RepositoryStateSnapshot
                {
                    UpstreamProbed = true,
                    HasUpstream = false,
                }, cancellationToken: cancellationToken);
            }

            await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);

            return BranchHttpOutcome.Ok(new DeleteBranchApiResult { Success = true });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error deleting branch for repository {RepositoryId}", repositoryId);
            return BranchHttpOutcome.Problem("An error occurred while deleting branch", 500);
        }
    }

    public async Task<BranchHttpOutcome> UpdateBranchFromDefaultAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken = default)
    {
        if (workspaceId <= 0 || repositoryId <= 0)
            return BranchHttpOutcome.BadRequest("workspaceId and repositoryId are required.");

        var policyRefusal = await RefuseByPolicyAsync(workspaceId, contextId, repositoryId, RepositoryOperation.UpdateBranchFromDefault, cancellationToken);
        if (policyRefusal != null)
            return policyRefusal;

        var result = await updateHandler.UpdateBranchFromDefaultAsync(workspaceId, contextId, repositoryId, cancellationToken);

        if (result.Success || result.HasConflicts)
        {
            return BranchHttpOutcome.Ok(new UpdateBranchFromDefaultHttpBody
            {
                Success = result.Success,
                HasConflicts = result.HasConflicts,
                ConflictFiles = result.ConflictFiles
            });
        }

        var err = result.ErrorMessage ?? "Failed to update branch";
        if (err.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return BranchHttpOutcome.NotFound(err);
        if (err.Contains("Worker not connected", StringComparison.OrdinalIgnoreCase)
            || err.Contains("Worker not connected", StringComparison.OrdinalIgnoreCase))
            return BranchHttpOutcome.Problem("Worker not connected.", 503);
        if (err.Contains("unexpected", StringComparison.OrdinalIgnoreCase))
            return BranchHttpOutcome.Problem("An error occurred while updating branch from default", 500);

        return BranchHttpOutcome.Problem(err, 500);
    }

    /// <summary>
    /// A pinned-tag repository that moves to another tag in a Feature keeps its pin on the new tag. A repository
    /// without a pin is never given one, and a reference snapshot keeps the tag it was taken at.
    /// </summary>
    private async Task UpdateFeaturePinnedTagAsync(
        WorkspaceFeatureContextId contextId,
        int workspaceRepositoryId,
        string tagName,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value
                        && r.WorkspaceRepositoryId == workspaceRepositoryId
                        && r.PinnedTag != null
                        && !r.IsReferenceSnapshot)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PinnedTag, tagName), cancellationToken);
    }

    /// <summary>
    /// The branch the repository is on right now in the viewed context, read from a fresh untracked context.
    /// Never use the link returned by <see cref="TryResolveLinkedRepoAsync"/> for this: that comes from the
    /// circuit-scoped <c>dbContext</c>, which keeps tracking a link loaded earlier (for example while the repository
    /// was still on the branch the user has since switched away from) and does not see what the sync writer saved
    /// through another context.
    /// </summary>
    private async Task<string?> GetCurrentBranchAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int workspaceRepositoryId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var info = await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken);
        if (!info.IsSpecialWorkspace)
        {
            var state = await db.WorkspaceRepositoryContextStates
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    s => s.WorkspaceFeatureContextId == contextId.Value
                         && s.WorkspaceRepositoryId == workspaceRepositoryId,
                    cancellationToken);
            if (state != null)
                return state.BranchName;
        }

        return await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(w => w.WorkspaceRepositoryId == workspaceRepositoryId)
            .Select(w => w.BranchName)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Records the tag and its full commit on the source repository entry. Skipped unless this is the special
    /// Workspace context of a Workspace that has a Workspace repository. The file is not committed.
    /// </summary>
    private async Task<string?> SetRepositoryTagPinAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        WorkspaceRepositoryLink link,
        Repository repository,
        string? workspaceRepositoryName,
        string tag,
        string? commit,
        CancellationToken cancellationToken)
    {
        if (!await ShouldRecordRepositoryTagPinAsync(workspaceId, contextId, link, workspaceRepositoryName, cancellationToken))
            return null;

        if (!WorkspaceDefinitionTagPin.IsFullCommitHash(commit))
            return $"Repository '{repository.RepositoryName}' was checked out on tag '{tag}', but the full commit hash could not be read.";

        var recorded = await manifestService.SetRepositoryTagPinsAsync(
            workspaceId,
            [new WorkspaceRepositoryTagPinChange(repository.CloneUrl, tag, commit)],
            cancellationToken);
        return recorded.Success ? null : recorded.Error ?? "Could not record the tag in the Workspace definition.";
    }

    /// <summary>
    /// Clears the tag pin when the user leaves a tag through the app. Skipped for the same workspaces that do not record pins.
    /// </summary>
    private async Task<string?> ClearRepositoryTagPinAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        WorkspaceRepositoryLink link,
        Repository repository,
        string? workspaceRepositoryName,
        CancellationToken cancellationToken)
    {
        if (!await ShouldRecordRepositoryTagPinAsync(workspaceId, contextId, link, workspaceRepositoryName, cancellationToken))
            return null;

        var recorded = await manifestService.SetRepositoryTagPinsAsync(
            workspaceId,
            [new WorkspaceRepositoryTagPinChange(repository.CloneUrl, null, null)],
            cancellationToken);
        return recorded.Success ? null : recorded.Error ?? "Could not clear the tag in the Workspace definition.";
    }

    private async Task<bool> ShouldRecordRepositoryTagPinAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        WorkspaceRepositoryLink link,
        string? workspaceRepositoryName,
        CancellationToken cancellationToken)
    {
        if (link.Role != WorkspaceRepositoryRole.Source || string.IsNullOrWhiteSpace(workspaceRepositoryName))
            return false;

        return (await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace;
    }

    private async Task<(BranchHttpOutcome? Error, Workspace? Workspace, Repository? Repo, WorkspaceRepositoryLink? Link)> TryResolveLinkedRepoAsync(
        int workspaceId,
        WorkspaceFeatureContextId? contextId,
        int repositoryId,
        bool requireWorker,
        CancellationToken cancellationToken)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return (BranchHttpOutcome.NotFound("Workspace not found."), null, null, null);

        var repo = await repoRepository.GetByIdAsync(repositoryId, cancellationToken);
        if (repo == null)
            return (BranchHttpOutcome.NotFound("Repository not found."), null, null, null);

        var wr = await dbContext.WorkspaceRepositories
            .FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId && w.RepositoryId == repositoryId, cancellationToken);
        if (wr == null)
            return (BranchHttpOutcome.NotFound("Repository is not in the given workspace."), null, null, null);

        if (contextId is { } askedContextId
            && await FeatureMembership.RefusalAsync(dbContext, askedContextId, repositoryId, cancellationToken) is { } refusal)
            return (BranchHttpOutcome.BadRequest(refusal.Message), null, null, null);

        if (requireWorker && !workerBridge.IsWorkerConnected)
            return (BranchHttpOutcome.Problem("Worker not connected.", 503), null, null, null);

        return (null, workspace, repo, wr);
    }
}
