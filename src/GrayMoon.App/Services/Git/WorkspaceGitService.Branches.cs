using GrayMoon.App.Services.Features;
using System.Collections.Concurrent;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Abstractions.Exceptions;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Versions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;

namespace GrayMoon.App.Services.Git;

public sealed partial class WorkspaceGitService
{
    /// <summary>Refreshes branches for a single repository by calling the worker directly. Routes CommandOutput to TerminalSinkContext when called within a background job.</summary>
    public async Task<bool> RefreshBranchesForRepositoryAsync(int repositoryId, int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        var repo = await _repositoryRepository.GetByIdAsync(repositoryId, cancellationToken);
        if (repo == null) return false;

        var wr = await _dbContext.WorkspaceRepositories
            .FirstOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.RepositoryId == repositoryId, cancellationToken);
        if (wr == null) return false;

        if (await FeatureMembership.RefusalAsync(_dbContext, contextId, repositoryId, cancellationToken) is { } refusal)
        {
            _logger.LogWarning("Branches not refreshed: {Reason}", refusal.Message);
            return false;
        }

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null) return false;

        var workerArgs = await ResolveWorkerPathArgsAsync(workspace.WorkspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var response = await _workerBridge.SendCommandAsync("RefreshBranches", new
        {
            workspaceName = workspaceFolderName,
            repositoryId = repo.RepositoryId,
            repositoryName = repo.RepositoryName,
            workspaceRoot,
            workspaceRepositoryName
        }, cancellationToken);

        if (!response.Success) return false;

        var refreshResponse = WorkerResponseJson.DeserializeWorkerResponse<BranchesResponse>(response.Data);
        if (refreshResponse == null) return false;

        var localBranches = refreshResponse.LocalBranches.Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        var remoteBranches = refreshResponse.RemoteBranches.Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        var tags = refreshResponse.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

        await PersistBranchesAsync(contextId, wr.WorkspaceRepositoryId, localBranches, remoteBranches, refreshResponse.DefaultBranch, tags, refreshResponse.CurrentTag, cancellationToken);

        // BranchHasUpstream is only written from the worker's own git-config probe. Deriving it here by
        // matching the branch name against the remote list said "has upstream" for any branch that merely
        // shares a name with a remote ref, which is how a freshly checked-out default branch could end up
        // with the upstream badge instead of its commit counts.
        // It is the upstream of the checkout the refresh ran in, so it goes to that context's state; the writer
        // mirrors it onto the shared link only for the special Workspace.
        if (refreshResponse.UpstreamProbed && string.IsNullOrWhiteSpace(refreshResponse.CurrentTag))
        {
            await _stateWriter.ApplyAsync(contextId, workspaceId, repositoryId, new RepositoryStateSnapshot
            {
                UpstreamProbed = true,
                HasUpstream = refreshResponse.HasUpstream,
            }, cancellationToken: cancellationToken);
        }

        return true;
    }

    public async Task RefreshBranchesAndBroadcastAsync(int repositoryId, int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        await RefreshBranchesForRepositoryAsync(repositoryId, workspaceId, contextId, cancellationToken);
        if (_hubContext != null)
            await _hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken: cancellationToken);
    }

    /// <summary>Persists branches for a workspace repository. Removes branches not in the fetched list, adds new ones, updates LastSeenAt for existing ones. Optionally marks the default branch (e.g. main or master).</summary>
    public Task PersistBranchesAsync(
        int workspaceRepositoryId,
        IReadOnlyList<string>? localBranches,
        IReadOnlyList<string>? remoteBranches,
        string? defaultBranchName = null,
        CancellationToken cancellationToken = default)
        => _branchWriter.PersistAsync(workspaceRepositoryId, localBranches, remoteBranches, defaultBranchName, tags: null, cancellationToken);

    /// <summary>
    /// Persists branches and tags for a workspace repository. Removes branches/tags not in the fetched list, adds new ones, updates LastSeenAt for existing ones. Optionally marks the default branch (e.g. main or master).
    /// The branch and tag rows are shared by every context; the checked-out tag is recorded on <paramref name="contextId"/> (the context the refresh ran in).
    /// </summary>
    public async Task PersistBranchesAsync(
        WorkspaceFeatureContextId contextId,
        int workspaceRepositoryId,
        IReadOnlyList<string>? localBranches,
        IReadOnlyList<string>? remoteBranches,
        string? defaultBranchName,
        IReadOnlyList<string>? tags,
        string? currentTag,
        CancellationToken cancellationToken = default)
    {
        await _branchWriter.PersistAsync(workspaceRepositoryId, localBranches, remoteBranches, defaultBranchName, tags, cancellationToken);
        await _stateWriter.ApplyTagRefreshAsync(contextId, workspaceRepositoryId, tags, currentTag, cancellationToken);
    }

    /// <summary>Creates a new branch in all workspace repos (in parallel), then checks it out. baseBranch is "__default__" to use each repo's default, or a branch name. When <paramref name="repositoryIds"/> is set, only those repos are included. When <paramref name="syncState"/> is true, hooks are suppressed and the worker returns full state inline so the app can persist it without waiting for async hook syncs.</summary>
    public async Task<IReadOnlyDictionary<int, string>> CreateBranchesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string newBranchName,
        string baseBranch,
        Action<int, int>? onProgress = null,
        IReadOnlySet<int>? repositoryIds = null,
        bool syncState = false,
        CancellationToken cancellationToken = default)
        => (await CreateBranchesWithOutcomeAsync(
            workspaceId, contextId, newBranchName, baseBranch, onProgress, repositoryIds, syncState, cancellationToken)).ErrorsByRepositoryId;

    /// <summary>Same as <see cref="CreateBranchesAsync"/>, reporting which repositories were attempted and the branch each successful one reports checked out, so a caller can tell an unreported outcome from a success.</summary>
    public async Task<BranchCreationOutcome> CreateBranchesWithOutcomeAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string newBranchName,
        string baseBranch,
        Action<int, int>? onProgress = null,
        IReadOnlySet<int>? repositoryIds = null,
        bool syncState = false,
        CancellationToken cancellationToken = default)
    {
        if (!_workerBridge.IsWorkerConnected)
            throw new InvalidOperationException("Worker not connected. Start the GrayMoon Worker to create branches.");

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            throw new InvalidOperationException($"Workspace {workspaceId} not found.");

        var links = await _dbContext.WorkspaceRepositories
            .Where(wr => wr.WorkspaceId == workspaceId)
            .Include(wr => wr.Repository)
            .ToListAsync(cancellationToken);

        if (repositoryIds != null && repositoryIds.Count > 0)
            links = links.Where(wr => repositoryIds.Contains(wr.RepositoryId)).ToList();

        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(_dbContext, contextId, cancellationToken);
        links = links.Where(wr => memberIds.Contains(wr.RepositoryId)).ToList();

        if (links.Count == 0)
            return BranchCreationOutcome.Empty;

        // A reference repository gets no new branch. It is left out here, not in the page, so REST and Prepare
        // Workspace cannot reach it either.
        var eligibility = await _operationPolicy.PartitionAsync(
            workspaceId,
            contextId,
            GrayMoon.Application.Repositories.Policy.RepositoryOperation.CreateBranch,
            links.Select(wr => wr.RepositoryId).ToList(),
            cancellationToken: cancellationToken);
        if (eligibility.Skipped.Count > 0)
        {
            var skippedIds = eligibility.Skipped.Select(skip => skip.RepositoryId).ToHashSet();
            links = links.Where(wr => !skippedIds.Contains(wr.RepositoryId)).ToList();
            _logger.LogInformation(
                "Create branch left out {SkippedCount} repositories of workspace {WorkspaceId}: {Repositories}",
                eligibility.Skipped.Count, workspaceId, string.Join(", ", eligibility.Skipped.Select(skip => skip.RepositoryName)));
            if (links.Count == 0)
                return BranchCreationOutcome.Empty with { Skipped = eligibility.Skipped };
        }

        // Read before the state writes below clear the tag on these tracked links.
        var leavingTagRepositoryIds = links
            .Where(wr => !string.IsNullOrWhiteSpace(wr.CheckedOutTag))
            .Select(wr => wr.RepositoryId)
            .ToHashSet();

        var errors = new ConcurrentDictionary<int, string>();
        var branchNameByRepoId = new ConcurrentDictionary<int, string>();
        var checkedOutBranchByRepoId = new ConcurrentDictionary<int, string?>();
        var alreadyExistedByRepoId = new ConcurrentDictionary<int, string>();
        var syncResponseByRepoId = new ConcurrentDictionary<int, CreateBranchResponse>();
        var createdResponseByRepoId = new ConcurrentDictionary<int, (CreateBranchResponse Response, string BaseBranchName)>();
        var useDefaultBase = string.Equals(baseBranch, "__default__", StringComparison.OrdinalIgnoreCase);
        var completedCount = 0;
        var totalCount = links.Count;
        using var semaphore = new SemaphoreSlim(_maxConcurrent);
        var workerArgs = await ResolveWorkerPathArgsAsync(workspace.WorkspaceId, contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var capabilities = (await _capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).ToRepositoryOperationCapabilities();

        // Prefetch all default branches before the parallel section to avoid concurrent DbContext reads
        Dictionary<int, string>? defaultBranchByWrId = null;
        if (useDefaultBase)
        {
            var wrIds = links.Select(l => l.WorkspaceRepositoryId).ToList();
            var defaultRows = await _dbContext.RepositoryBranches
                .Where(rb => wrIds.Contains(rb.WorkspaceRepositoryId) && rb.IsDefault)
                .Select(rb => new { rb.WorkspaceRepositoryId, rb.BranchName })
                .ToListAsync(cancellationToken);
            defaultBranchByWrId = new Dictionary<int, string>();
            foreach (var row in defaultRows)
                defaultBranchByWrId.TryAdd(row.WorkspaceRepositoryId, row.BranchName);
        }

        async Task ProcessOne(WorkspaceRepositoryLink wr)
        {
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                var repo = wr.Repository;
                if (repo == null)
                    return;

                string baseBranchName;
                if (useDefaultBase)
                {
                    baseBranchName = defaultBranchByWrId?.GetValueOrDefault(wr.WorkspaceRepositoryId) ?? "main";
                }
                else
                {
                    baseBranchName = baseBranch;
                }

                var args = new
                {
                    workspaceName = workspaceFolderName,
                    repositoryName = repo.RepositoryName,
                    newBranchName,
                    baseBranchName,
                    workspaceRoot,
                    workspaceRepositoryName,
                    repositoryId = wr.RepositoryId,
                    workspaceId,
                    skipHooks = syncState,
                    capabilities
                };
                var response = await _workerBridge.SendCommandAsync("CreateBranch", args, cancellationToken);
                var createResponse = WorkerResponseJson.DeserializeWorkerResponse<CreateBranchResponse>(response.Data);
                var success = createResponse?.Success ?? response.Success;

                if (success)
                {
                    // Record results only - do not mutate wr/DbContext here (it is being shared across
                    // parallel tasks, and a Feature context's branch/version state must land on its own
                    // WorkspaceRepositoryContextState, not unconditionally on the shared link). Applied
                    // via WorkspaceRepositoryStateWriter in a sequential pass below.
                    branchNameByRepoId[wr.RepositoryId] = createResponse?.Branch ?? newBranchName;
                    checkedOutBranchByRepoId[wr.RepositoryId] = createResponse?.CurrentBranch;
                    if (createResponse?.AlreadyExisted == true)
                        alreadyExistedByRepoId[wr.RepositoryId] = repo.RepositoryName ?? string.Empty;
                    if (syncState && createResponse != null)
                        syncResponseByRepoId[wr.RepositoryId] = createResponse;
                    if (createResponse != null)
                        createdResponseByRepoId[wr.RepositoryId] = (createResponse, baseBranchName);
                }
                else
                {
                    var err = createResponse?.ErrorMessage ?? response.Error ?? "Failed to create branch.";
                    errors[wr.RepositoryId] = err;
                }
            }
            finally
            {
                var count = Interlocked.Increment(ref completedCount);
                onProgress?.Invoke(count, totalCount);
                semaphore.Release();
            }
        }

        // Read before any CreateBranch is sent: a hook snapshot received before this moment describes the checkouts
        // these commands leave.
        var fanOutStartedAt = RepositoryStateFreshness.Now();
        await Task.WhenAll(links.Select(ProcessOne));

        // EF Core not thread-safe; apply all state writes sequentially after the parallel worker calls.
        // WorkspaceRepositoryStateWriter scopes every write to the given context (mirroring onto the
        // shared WorkspaceRepositoryLink only for the special Workspace), so a Feature's branch creation
        // never overwrites the Workspace's own branch/version display and always leaves the Feature's own
        // context state populated - which downstream context-scoped dependency-update-plan reads depend on.
        var isSpecialWorkspace = (await _contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace;
        var baselineWarnings = new List<string>();
        foreach (var wr in links)
        {
            if (!branchNameByRepoId.TryGetValue(wr.RepositoryId, out var branchName))
                continue;

            syncResponseByRepoId.TryGetValue(wr.RepositoryId, out var createResponse);

            // Where the branch started, recorded before its state is applied (effective versions, design 5.2).
            createdResponseByRepoId.TryGetValue(wr.RepositoryId, out var created);
            var baselineWarning = await BranchBaselineRecorder.RecordAsync(
                _stateWriter, contextId, isSpecialWorkspace, wr.WorkspaceRepositoryId, wr.Repository?.RepositoryName ?? $"#{wr.RepositoryId}",
                newBranchName, created.BaseBranchName ?? baseBranch, created.Response, DateTime.UtcNow, _logger, cancellationToken);
            if (baselineWarning != null)
                baselineWarnings.Add(baselineWarning);
            // What the Worker read after the checkout: the base commit of a new branch, the tip of one that was
            // already there (Prepare Workspace onto an existing branch, hooks off: nothing else reports that HEAD).
            var newBranchHead = created.Response?.HeadCommitSha;

            // Hooks were suppressed when syncState is set - persist all state returned inline so the next
            // step (dependency update) sees a complete, consistent database for this context.
            var snapshot = new RepositoryStateSnapshot
            {
                IdentityProbed = true,
                BranchName = branchName,
                CheckedOutTag = null,
                HeadCommit = newBranchHead,
                GitVersionProbed = !string.IsNullOrWhiteSpace(createResponse?.Version),
                GitVersion = createResponse?.Version,
                CommitCountsProbed = createResponse != null,
                OutgoingCommits = createResponse?.OutgoingCommits,
                IncomingCommits = createResponse?.IncomingCommits,
                DefaultBranchBehind = createResponse?.DefaultBranchBehind,
                DefaultBranchAhead = createResponse?.DefaultBranchAhead,
                UpstreamProbed = createResponse?.HasUpstream.HasValue == true,
                HasUpstream = createResponse?.HasUpstream,
            };

            await _stateWriter.ApplyAsync(contextId, workspaceId, wr.RepositoryId, snapshot, new RepositoryStateWriteOptions
            {
                SyncStatus = SyncStatusWrite.Leave,
                OperationStartedAt = fanOutStartedAt,
            }, cancellationToken);
        }

        var pinError = await ClearTagPinsAfterBranchCreationAsync(
            workspaceId,
            contextId,
            workspaceRepositoryName,
            links.Where(wr => leavingTagRepositoryIds.Contains(wr.RepositoryId) && branchNameByRepoId.ContainsKey(wr.RepositoryId)).ToList(),
            cancellationToken);
        if (pinError is not null)
        {
            foreach (var repositoryId in leavingTagRepositoryIds.Where(branchNameByRepoId.ContainsKey))
                errors.TryAdd(repositoryId, pinError);
        }

        // Persist the new branch for each repo where creation succeeded (so it appears in branch lists without a manual refresh)
        var createdBranches = branchNameByRepoId
            .Where(pair => pair.Value == newBranchName)
            .Select(pair => (links.First(l => l.RepositoryId == pair.Key).WorkspaceRepositoryId, newBranchName))
            .ToList();
        await EnsureLocalBranchesPersistedAsync(createdBranches, cancellationToken);

        _hubContext?.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);
        return new BranchCreationOutcome(
            links.Select(l => l.RepositoryId).ToHashSet(),
            new Dictionary<int, string?>(checkedOutBranchByRepoId),
            new Dictionary<int, string>(errors))
        {
            Skipped = eligibility.Skipped,
            AlreadyExistedByRepositoryId = new Dictionary<int, string>(alreadyExistedByRepoId),
            BaselineWarnings = baselineWarnings,
        };
    }

    /// <summary>
    /// Clears the tag pin of every Source repository that left a tag by getting a new branch. Only the special
    /// Workspace with a Workspace repository records pins, so every other context is left alone. Returns the
    /// error to report, or null.
    /// </summary>
    private async Task<string?> ClearTagPinsAfterBranchCreationAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string? workspaceRepositoryName,
        IReadOnlyList<WorkspaceRepositoryLink> leftTag,
        CancellationToken cancellationToken)
    {
        var changes = leftTag
            .Where(wr => wr.Role == WorkspaceRepositoryRole.Source && wr.Repository is not null)
            .Select(wr => new WorkspaceRepositoryTagPinChange(wr.Repository!.CloneUrl, null, null))
            .ToList();
        if (changes.Count == 0 || string.IsNullOrWhiteSpace(workspaceRepositoryName))
            return null;
        if (!(await _contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken)).IsSpecialWorkspace)
            return null;

        var recorded = await _manifestService.SetRepositoryTagPinsAsync(workspaceId, changes, cancellationToken);
        return recorded.Success ? null : recorded.Error ?? "Could not clear the tag in the Workspace definition.";
    }

    /// <summary>Ensures a local branch is present in RepositoryBranches for the given workspace repository. Adds it if missing; does not remove other branches.</summary>
    public Task EnsureLocalBranchPersistedAsync(int workspaceRepositoryId, string branchName, CancellationToken cancellationToken = default)
        => EnsureLocalBranchesPersistedAsync([(workspaceRepositoryId, branchName)], cancellationToken);

    /// <summary>Adds every missing local branch in one query and one save.</summary>
    public Task EnsureLocalBranchesPersistedAsync(
        IReadOnlyList<(int WorkspaceRepositoryId, string BranchName)> branches,
        CancellationToken cancellationToken = default)
        => _branchWriter.AddLocalBranchesAsync(branches, cancellationToken);

    /// <summary>Ensures a remote branch row (<c>origin/&lt;name&gt;</c>) exists for the workspace repository. It leaves BranchHasUpstream alone: the branch is not necessarily the checked-out one, and upstream state belongs to a context.</summary>
    public Task EnsureRemoteBranchRowPersistedAsync(int workspaceRepositoryId, string branchName, CancellationToken cancellationToken = default)
        => _branchWriter.AddRemoteBranchAsync(workspaceRepositoryId, branchName, cancellationToken);

    /// <summary>Removes a branch that git no longer has from RepositoryBranches. A remote branch may be passed with or without the <c>origin/</c> prefix. Does not touch the checked-out branch or upstream state of the workspace repository.</summary>
    public Task RemoveBranchPersistedAsync(int workspaceRepositoryId, string branchName, bool isRemote, CancellationToken cancellationToken = default)
        => _branchWriter.RemoveBranchAsync(workspaceRepositoryId, branchName, isRemote, cancellationToken);
}
