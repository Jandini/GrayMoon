using GrayMoon.Application.Repositories.Policy;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Repositories;

public sealed class WorkspaceRepository(
    AppDbContext dbContext,
    IDbContextFactory<AppDbContext> dbContextFactory,
    WorkspaceService workspaceService,
    IWorkspaceGitChangesNotifier gitChangesNotifier,
    ILogger<WorkspaceRepository> logger)
{
    private readonly AppDbContext _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
    private readonly WorkspaceService _workspaceService = workspaceService ?? throw new ArgumentNullException(nameof(workspaceService));
    private readonly IWorkspaceGitChangesNotifier _gitChangesNotifier = gitChangesNotifier ?? throw new ArgumentNullException(nameof(gitChangesNotifier));
    private readonly ILogger<WorkspaceRepository> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Shown when a repository is added or removed while a Feature still exists. A Feature is created
    /// with one worktree per repository in the Workspace at that moment, and that set is not revised later.
    /// </summary>
    public const string MembershipBlockedWhileFeaturesExist =
        "Cannot add or remove repositories while a Feature exists. A Feature keeps a worktree for every repository that was in the Workspace when the Feature was created, so that list cannot change until the Feature is removed.";

    public async Task<List<Workspace>> GetAllAsync()
    {
        return await _dbContext.Workspaces
            .AsNoTracking()
            .Include(workspace => workspace.Repositories)
            .OrderBy(workspace => workspace.Name)
            .ToListAsync();
    }

    public async Task<Workspace?> GetByIdAsync(int workspaceId)
    {
        return await _dbContext.Workspaces
            .AsNoTracking()
            .Include(workspace => workspace.Repositories)
            .ThenInclude(link => link.Repository)
            .ThenInclude(repository => repository!.Connector)
            .Include(workspace => workspace.Repositories)
            .ThenInclude(link => link.PullRequest)
            .FirstOrDefaultAsync(workspace => workspace.WorkspaceId == workspaceId);
    }

    /// <summary>Loads workspace metadata without repository links (for incremental list pages).</summary>
    public async Task<Workspace?> GetHeaderAsync(int workspaceId)
    {
        return await _dbContext.Workspaces
            .AsNoTracking()
            .FirstOrDefaultAsync(workspace => workspace.WorkspaceId == workspaceId);
    }

    /// <summary>
    /// Creates a Workspace with an explicit profile. The optional profile parameters default to the .NET triple
    /// because the create modal still defaults to the .NET triple. Callers that pass all three axes
    /// (the modal after Unit H) persist exactly those values. The parameter defaults are deliberately not the
    /// <see cref="Workspace"/> model default (Basic / None / None), which exists so a fresh database created
    /// by EnsureCreated() starts clean.
    /// </summary>
    public async Task<Workspace> AddAsync(
        string name,
        IReadOnlyCollection<int> repositoryIds,
        WorkspaceType type = WorkspaceType.DotNetDependency,
        WorkspaceVersioningMode versioningMode = WorkspaceVersioningMode.GitVersion,
        WorkspaceCiProvider ciProvider = WorkspaceCiProvider.GitHubActions)
    {
        var normalized = NormalizeName(name);

        // Fresh context: the injected AppDbContext is circuit-scoped and may still track
        // Workspace / WRL graphs loaded by Git Changes or other page services.
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        if (await NameExistsAsync(db, normalized))
        {
            throw new InvalidOperationException("Workspace name already exists.");
        }

        var workspace = new Workspace
        {
            Name = normalized,
            Type = type,
            VersioningMode = versioningMode,
            CiProvider = ciProvider
        };
        workspace.RootPath = await _workspaceService.GetRootPathAsync();
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync();
        _logger.LogInformation("Persistence: saved Workspace. Action=Add, WorkspaceId={WorkspaceId}, Name={Name}, Type={Type}, VersioningMode={VersioningMode}, CiProvider={CiProvider}", workspace.WorkspaceId, workspace.Name, workspace.Type, workspace.VersioningMode, workspace.CiProvider);

        await _workspaceService.CreateDirectoryAsync(workspace.Name, workspace.RootPath);

        await ReplaceRepositoriesAsync(db, workspace.WorkspaceId, repositoryIds);
        return workspace;
    }

    public async Task UpdateAsync(
        int workspaceId,
        string name,
        IReadOnlyCollection<int> repositoryIds,
        string? rootPath,
        WorkspaceType? type = null,
        WorkspaceVersioningMode? versioningMode = null,
        WorkspaceCiProvider? ciProvider = null)
    {
        var normalized = NormalizeName(name);
        var normalizedRootPath = string.IsNullOrWhiteSpace(rootPath) ? null : rootPath.Trim();

        // Fresh context: the injected AppDbContext is circuit-scoped and may still track
        // Workspace / WRL graphs loaded by Git Changes or other page services.
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        if (await NameExistsAsync(db, normalized, workspaceId))
        {
            throw new InvalidOperationException("Workspace name already exists.");
        }

        var workspace = await db.Workspaces
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId);

        if (workspace == null)
        {
            throw new InvalidOperationException("Workspace not found.");
        }

        var nameChanged = !string.Equals(workspace.Name, normalized, StringComparison.Ordinal);
        var rootPathChanged = !string.Equals(workspace.RootPath, normalizedRootPath, StringComparison.Ordinal);

        // A rename or root change would move the primary checkout, and every Feature worktree's
        // Git link points into that checkout's .git\worktrees, so it is refused up front, before
        // any write, whenever the Workspace has Features. An unchanged name and root path is never
        // blocked here, even when Features exist.
        if (nameChanged || rootPathChanged)
        {
            if (await db.WorkspaceFeatures.AnyAsync(f => f.WorkspaceId == workspaceId))
            {
                throw new InvalidOperationException(
                    "Rename and root changes are not possible while Features exist. Remove Features first.");
            }
        }

        // One transaction for the rename/root save and the membership change, so a membership
        // failure (Features exist and the repository set actually changed) rolls back the rename
        // instead of leaving a partial save.
        await using var transaction = await db.Database.BeginTransactionAsync();

        workspace.Name = normalized;
        workspace.RootPath = normalizedRootPath;
        if (type is { } profileType
            && versioningMode is { } profileVersioning
            && ciProvider is { } profileCi)
        {
            await WorkspaceProfileTransition.ApplyAsync(db, workspace, profileType, profileVersioning, profileCi);
        }

        await db.SaveChangesAsync();
        _logger.LogInformation("Persistence: saved Workspace. Action=Update, WorkspaceId={WorkspaceId}, Name={Name}", workspaceId, workspace.Name);

        await ReplaceRepositoriesCoreAsync(db, workspace.WorkspaceId, repositoryIds);

        await transaction.CommitAsync();
    }

    // A Workspace is removed through IWorkspaceRepositoryOperations.RemoveWorkspaceAsync, never here: its folders are
    // detached first (the Worker releases its watchers and removes GrayMoon's Git hooks), and the row goes only after that.

    public async Task UpdateSyncMetadataAsync(int workspaceId, DateTime lastSyncedAt, bool isInSync)
    {
        var workspace = await _dbContext.Workspaces
            .FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId);

        if (workspace != null)
        {
            workspace.LastSyncedAt = lastSyncedAt;
            workspace.IsInSync = isInSync;
            await _dbContext.SaveChangesAsync();
            _logger.LogInformation("Persistence: saved Workspace sync metadata. Action=UpdateSyncMetadata, WorkspaceId={WorkspaceId}, LastSyncedAt={LastSyncedAt:O}, IsInSync={IsInSync}", workspaceId, lastSyncedAt, isInSync);
        }
    }

    public async Task UpdateIsInSyncAsync(int workspaceId, bool isInSync)
    {
        var workspace = await _dbContext.Workspaces
            .FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId);

        if (workspace != null)
        {
            workspace.IsInSync = isInSync;
            await _dbContext.SaveChangesAsync();
            _logger.LogInformation("Persistence: saved Workspace. Action=UpdateIsInSync, WorkspaceId={WorkspaceId}, IsInSync={IsInSync}", workspaceId, isInSync);
        }
    }

    public async Task UpdateExcludeAiWorkflowsAsync(int workspaceId, bool excludeAiWorkflows)
    {
        var workspace = await _dbContext.Workspaces
            .FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId);

        if (workspace != null)
        {
            workspace.ExcludeAiWorkflows = excludeAiWorkflows;
            await _dbContext.SaveChangesAsync();
            _logger.LogInformation("Persistence: saved Workspace. Action=UpdateExcludeAiWorkflows, WorkspaceId={WorkspaceId}, ExcludeAiWorkflows={ExcludeAiWorkflows}", workspaceId, excludeAiWorkflows);
        }
    }

    public async Task<Workspace?> GetDefaultAsync()
    {
        return await _dbContext.Workspaces
            .AsNoTracking()
            .FirstOrDefaultAsync(workspace => workspace.IsDefault);
    }

    public async Task ToggleDefaultAsync(int workspaceId)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync();

        var workspace = await _dbContext.Workspaces
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId);

        if (workspace == null)
        {
            return;
        }

        if (workspace.IsDefault)
        {
            workspace.IsDefault = false;
            await _dbContext.SaveChangesAsync();
            await transaction.CommitAsync();
            _logger.LogInformation("Persistence: saved Workspace. Action=ToggleDefault (cleared), WorkspaceId={WorkspaceId}, Name={Name}", workspaceId, workspace.Name);
            return;
        }

        var currentDefaults = await _dbContext.Workspaces
            .Where(item => item.IsDefault && item.WorkspaceId != workspaceId)
            .ToListAsync();

        foreach (var existing in currentDefaults)
        {
            existing.IsDefault = false;
        }

        workspace.IsDefault = true;
        await _dbContext.SaveChangesAsync();
        await transaction.CommitAsync();
        _logger.LogInformation("Persistence: saved Workspace. Action=ToggleDefault (set), WorkspaceId={WorkspaceId}, Name={Name}", workspaceId, workspace.Name);
    }

    /// <summary>
    /// Lightweight check (no dependency-package lookup) for which of the given repositories have unpushed commits
    /// or a branch never pushed upstream, scoped to <paramref name="workspaceFeatureContextId"/>: reads
    /// <see cref="WorkspaceRepositoryContextState"/>'s own OutgoingCommits/BranchHasUpstream/CheckedOutTag when a
    /// row exists for that context, falling back to the shared <see cref="WorkspaceRepositoryLink"/> only for the
    /// special Workspace context (or when no context-state row has been persisted for that repo yet) - same rule
    /// as <c>WorkspaceProjectRepository.GetContextVersionAndLevelByRepoAsync</c>. A repo with neither a context
    /// row nor special-Workspace status is treated as "not needing push" rather than borrowing the Workspace's
    /// answer - see AGENTS.md "Feature-context scoping".
    /// </summary>
    /// <remarks>
    /// The selection is the table of the effective versions design (section 9.1): policy first; outgoing commits push;
    /// a branch with an upstream does not; a branch without one pushes unless it is still on the branch point GrayMoon
    /// recorded and either reuses its parent's verified packages or has no version consumer in the context. A branch
    /// without a recorded branch point, or whose stored decision is unresolved or not for its HEAD, keeps the old rule.
    /// Database reads only.
    /// </remarks>
    public async Task<IReadOnlySet<int>> GetRepositoryIdsNeedingPushAsync(
        int workspaceId,
        int workspaceFeatureContextId,
        IReadOnlySet<int> repositoryIds,
        CancellationToken cancellationToken = default)
        => (await DecidePushAsync(workspaceId, workspaceFeatureContextId, repositoryIds, cancellationToken))
            .Where(d => d.Value.Push)
            .Select(d => d.Key)
            .ToHashSet();

    /// <summary>
    /// The repositories <see cref="GetRepositoryIdsNeedingPushAsync"/> leaves out although they have no remote branch,
    /// one sentence each (rows 5 and 6 of the selection table): "no work", not a policy skip.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetPushNoWorkReasonsAsync(
        int workspaceId,
        int workspaceFeatureContextId,
        IReadOnlySet<int> repositoryIds,
        CancellationToken cancellationToken = default)
        => (await DecidePushAsync(workspaceId, workspaceFeatureContextId, repositoryIds, cancellationToken))
            .Values
            .Where(d => d.NoWorkReason != null)
            .Select(d => d.NoWorkReason!)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private sealed record PushDecision(bool Push, string? NoWorkReason);

    private async Task<Dictionary<int, PushDecision>> DecidePushAsync(
        int workspaceId,
        int workspaceFeatureContextId,
        IReadOnlySet<int> repositoryIds,
        CancellationToken cancellationToken)
    {
        if (repositoryIds.Count == 0)
            return new Dictionary<int, PushDecision>();

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var isSpecialWorkspace = await db.WorkspaceFeatureContexts
            .AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == workspaceFeatureContextId)
            .Select(c => c.Kind == WorkspaceFeatureContextKind.Workspace)
            .FirstOrDefaultAsync(cancellationToken);

        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(wr => wr.WorkspaceId == workspaceId && repositoryIds.Contains(wr.RepositoryId))
            .Select(wr => new { wr.WorkspaceRepositoryId, wr.RepositoryId, wr.CheckedOutTag, wr.OutgoingCommits, wr.BranchHasUpstream, wr.Role, wr.IsReference, wr.Repository!.Archived, Name = wr.Repository.RepositoryName })
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return new Dictionary<int, PushDecision>();

        var linkIds = links.Select(l => l.WorkspaceRepositoryId).ToList();
        var states = await db.WorkspaceRepositoryContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == workspaceFeatureContextId && linkIds.Contains(s.WorkspaceRepositoryId))
            .Select(s => new
            {
                s.WorkspaceRepositoryId, s.CheckedOutTag, s.OutgoingCommits, s.BranchHasUpstream, s.BranchName, s.HeadCommit,
                s.EffectiveVersion, s.EffectiveVersionKind, s.EffectiveVersionCommitSha,
            })
            .ToListAsync(cancellationToken);
        var stateByLinkId = states.ToDictionary(s => s.WorkspaceRepositoryId);
        var snapshotLinkIds = await LoadReferenceSnapshotLinkIdsAsync(db, workspaceFeatureContextId, isSpecialWorkspace, linkIds, cancellationToken);
        var baselines = await GrayMoon.App.Services.Versions.RepositoryBranchBaselineReader.LoadAsync(
            db, workspaceFeatureContextId, isSpecialWorkspace, states.ToDictionary(s => s.WorkspaceRepositoryId, s => s.BranchName), cancellationToken);
        Dictionary<int, GrayMoon.App.Services.Versions.VersionConsumers>? consumers = null;

        var result = new Dictionary<int, PushDecision>();
        foreach (var link in links)
        {
            string? checkedOutTag;
            int? outgoingCommits;
            bool? branchHasUpstream;

            if (stateByLinkId.TryGetValue(link.WorkspaceRepositoryId, out var state))
            {
                checkedOutTag = state.CheckedOutTag;
                outgoingCommits = state.OutgoingCommits;
                branchHasUpstream = state.BranchHasUpstream;
            }
            else if (isSpecialWorkspace)
            {
                checkedOutTag = link.CheckedOutTag;
                outgoingCommits = link.OutgoingCommits;
                branchHasUpstream = link.BranchHasUpstream;
            }
            else
            {
                continue;
            }

            var subject = RepositoryPolicySubject.ForCheckout(
                null,
                checkedOutTag,
                isWorkspaceRepository: link.Role == WorkspaceRepositoryRole.Workspace,
                isFeatureContext: !isSpecialWorkspace,
                isReference: link.IsReference,
                isReferenceSnapshot: snapshotLinkIds.Contains(link.WorkspaceRepositoryId),
                isArchived: link.Archived);
            // Row 1: policy first.
            if (!RepositoryOperationPolicy.IsAllowed(RepositoryOperation.Push, subject))
                continue;
            // Row 2: commits are always pushed (I3).
            if ((outgoingCommits ?? 0) > 0)
            {
                result[link.RepositoryId] = new PushDecision(true, null);
                continue;
            }

            // Row 3: a branch with an upstream (or unknown upstream state) and nothing outgoing has nothing to push.
            if (branchHasUpstream != false)
                continue;

            // Row 4: no upstream, and no recorded branch point or no longer on it: the old rule (D6).
            if (state is null
                || !baselines.TryGetValue(link.WorkspaceRepositoryId, out var baseline)
                || !string.Equals(state.HeadCommit?.Trim(), baseline.BaseCommitSha, StringComparison.OrdinalIgnoreCase))
            {
                result[link.RepositoryId] = new PushDecision(true, null);
                continue;
            }

            var name = link.Name ?? $"#{link.RepositoryId}";

            // Row 5: on the branch point and its packages are reused (I10 holds).
            if (EffectiveVersionRules.IsInherited(state.EffectiveVersionKind, state.EffectiveVersion, state.EffectiveVersionCommitSha, state.HeadCommit))
            {
                result[link.RepositoryId] = new PushDecision(false, state.EffectiveVersionKind == (int)EffectiveVersionKind.InheritedUnverified
                    ? $"Skipped push of {name}: no commits, version files use the parent version {state.EffectiveVersion}."
                    : $"Skipped push of {name}: no commits, required packages verified at {state.EffectiveVersion}.");
                continue;
            }

            // A decision that is unresolved, missing or for another commit is not evidence: the old rule (row 4's result).
            var ownForThisHead = state.EffectiveVersionKind == (int)EffectiveVersionKind.Own
                && string.Equals(state.EffectiveVersionCommitSha?.Trim(), state.HeadCommit?.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!ownForThisHead)
            {
                result[link.RepositoryId] = new PushDecision(true, null);
                continue;
            }

            // Rows 6 and 7: its own version; it must publish only when a repository of this context uses that version.
            consumers ??= await GrayMoon.App.Services.Versions.VersionConsumerReader.LoadAsync(
                db, workspaceId, workspaceFeatureContextId, isSpecialWorkspace, cancellationToken);
            var hasConsumer = consumers.TryGetValue(link.RepositoryId, out var used) && used.HasVersionConsumer;
            result[link.RepositoryId] = hasConsumer
                ? new PushDecision(true, null)
                : new PushDecision(false, $"Skipped push of {name}: no commits, and no repository in this context uses its version.");
        }
        return result;
    }

    /// <summary>
    /// Repo ids with at least one out-of-date file-version token in <paramref name="workspaceFeatureContextId"/>.
    /// A Feature context persists the count only on its <see cref="WorkspaceRepositoryContextState"/> (the shared
    /// <see cref="WorkspaceRepositoryLink"/> column is written for the special Workspace only), so a Feature reads
    /// the state row and never falls back to the link; the special Workspace falls back to the link when no state
    /// row exists yet.
    /// </summary>
    public async Task<IReadOnlySet<int>> GetRepositoryIdsWithOutOfDateFilesAsync(
        int workspaceId,
        int workspaceFeatureContextId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var isSpecialWorkspace = await db.WorkspaceFeatureContexts
            .AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == workspaceFeatureContextId)
            .Select(c => c.Kind == WorkspaceFeatureContextKind.Workspace)
            .FirstOrDefaultAsync(cancellationToken);

        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(wr => wr.WorkspaceId == workspaceId)
            .Select(wr => new { wr.WorkspaceRepositoryId, wr.RepositoryId, wr.OutOfDateFileRepos })
            .ToListAsync(cancellationToken);

        var states = await db.WorkspaceRepositoryContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == workspaceFeatureContextId)
            .Select(s => new { s.WorkspaceRepositoryId, s.OutOfDateFileRepos })
            .ToListAsync(cancellationToken);
        var stateByLinkId = states.ToDictionary(s => s.WorkspaceRepositoryId);

        var result = new HashSet<int>();
        foreach (var link in links)
        {
            int? outOfDate;
            if (stateByLinkId.TryGetValue(link.WorkspaceRepositoryId, out var state))
                outOfDate = state.OutOfDateFileRepos;
            else if (isSpecialWorkspace)
                outOfDate = link.OutOfDateFileRepos;
            else
                continue;

            if ((outOfDate ?? 0) > 0)
                result.Add(link.RepositoryId);
        }
        return result;
    }

    /// <summary>
    /// Repo ids that "need a push" scoped to <paramref name="workspaceFeatureContextId"/>, used only to decide
    /// whether the Workspace Action notification panel should show the synchronized-push modal (not which repos
    /// actually get pushed). Same fallback rule as <see cref="GetRepositoryIdsNeedingPushAsync"/>: a repo's
    /// effective CheckedOutTag/OutgoingCommits/BranchHasUpstream/DependencyLevel come from its own
    /// <see cref="WorkspaceRepositoryContextState"/> when a row exists for that context, falling back to the
    /// shared <see cref="WorkspaceRepositoryLink"/> only for the special Workspace context (or when no
    /// context-state row has been persisted for that repo yet - a Feature with no row is "not needing push", never
    /// the Workspace's answer). Keeps the notification panel's two historical predicates unchanged so the special
    /// Workspace's result never changes: <paramref name="includeNeverPushedUpstream"/> false matches the main Push
    /// button (outgoing commits only); true matches the per-repo push badge (outgoing commits or never pushed
    /// upstream). <paramref name="maxLevel"/> filters to repos at or below that dependency level (main Push button
    /// only; pass null to include every level).
    /// </summary>
    public async Task<IReadOnlySet<int>> GetRepositoryIdsThatNeedPushForNotificationAsync(
        int workspaceId,
        int workspaceFeatureContextId,
        IReadOnlySet<int> repositoryIds,
        int? maxLevel,
        bool includeNeverPushedUpstream,
        CancellationToken cancellationToken = default)
    {
        if (repositoryIds.Count == 0)
            return new HashSet<int>();

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var isSpecialWorkspace = await db.WorkspaceFeatureContexts
            .AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == workspaceFeatureContextId)
            .Select(c => c.Kind == WorkspaceFeatureContextKind.Workspace)
            .FirstOrDefaultAsync(cancellationToken);

        var links = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(wr => wr.WorkspaceId == workspaceId && repositoryIds.Contains(wr.RepositoryId))
            .Select(wr => new { wr.WorkspaceRepositoryId, wr.RepositoryId, wr.CheckedOutTag, wr.OutgoingCommits, wr.BranchHasUpstream, wr.DependencyLevel, wr.Role, wr.IsReference, wr.Repository!.Archived })
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return new HashSet<int>();

        var linkIds = links.Select(l => l.WorkspaceRepositoryId).ToList();
        var states = await db.WorkspaceRepositoryContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == workspaceFeatureContextId && linkIds.Contains(s.WorkspaceRepositoryId))
            .Select(s => new { s.WorkspaceRepositoryId, s.CheckedOutTag, s.OutgoingCommits, s.BranchHasUpstream, s.DependencyLevel })
            .ToListAsync(cancellationToken);
        var stateByLinkId = states.ToDictionary(s => s.WorkspaceRepositoryId);
        var snapshotLinkIds = await LoadReferenceSnapshotLinkIdsAsync(db, workspaceFeatureContextId, isSpecialWorkspace, linkIds, cancellationToken);

        var result = new HashSet<int>();
        foreach (var link in links)
        {
            string? checkedOutTag;
            int? outgoingCommits;
            bool? branchHasUpstream;
            int? dependencyLevel;

            if (stateByLinkId.TryGetValue(link.WorkspaceRepositoryId, out var state))
            {
                checkedOutTag = state.CheckedOutTag;
                outgoingCommits = state.OutgoingCommits;
                branchHasUpstream = state.BranchHasUpstream;
                dependencyLevel = state.DependencyLevel;
            }
            else if (isSpecialWorkspace)
            {
                checkedOutTag = link.CheckedOutTag;
                outgoingCommits = link.OutgoingCommits;
                branchHasUpstream = link.BranchHasUpstream;
                dependencyLevel = link.DependencyLevel;
            }
            else
            {
                continue;
            }

            var subject = RepositoryPolicySubject.ForCheckout(
                null,
                checkedOutTag,
                isWorkspaceRepository: link.Role == WorkspaceRepositoryRole.Workspace,
                isFeatureContext: !isSpecialWorkspace,
                isReference: link.IsReference,
                isReferenceSnapshot: snapshotLinkIds.Contains(link.WorkspaceRepositoryId),
                isArchived: link.Archived);
            if (!RepositoryOperationPolicy.IsAllowed(RepositoryOperation.Push, subject))
                continue;
            if (maxLevel.HasValue && (dependencyLevel ?? 0) > maxLevel.Value)
                continue;

            var needsPush = (outgoingCommits ?? 0) > 0 || (includeNeverPushedUpstream && branchHasUpstream == false);
            if (needsPush)
                result.Add(link.RepositoryId);
        }
        return result;
    }

    /// <summary>
    /// The additive membership write behind <c>IWorkspaceRepositoryOperations.AddRepositoriesAsync</c> (its caller holds
    /// the structural lock). Only inserts Source links in its own context and transaction; never removes or changes one.
    /// </summary>
    public async Task<GrayMoon.Application.Workspaces.AddRepositoriesResult> AddSourceLinksAsync(
        int workspaceId, IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId)
            .Select(w => new { w.ReferenceDefault })
            .FirstOrDefaultAsync(cancellationToken);
        if (workspace is null)
            return GrayMoon.Application.Workspaces.AddRepositoriesResult.Refused("Workspace not found.");
        if (await db.WorkspaceFeatures.AnyAsync(f => f.WorkspaceId == workspaceId, cancellationToken))
            return GrayMoon.Application.Workspaces.AddRepositoriesResult.Refused(MembershipBlockedWhileFeaturesExist);

        var requested = repositoryIds.Distinct().ToList();
        var known = (await db.Repositories.AsNoTracking()
            .Where(r => requested.Contains(r.RepositoryId))
            .Select(r => r.RepositoryId)
            .ToListAsync(cancellationToken)).ToHashSet();
        var unknown = requested.Where(id => !known.Contains(id)).ToList();
        if (unknown.Count > 0)
            return GrayMoon.Application.Workspaces.AddRepositoriesResult.Refused(
                $"GrayMoon does not know repository {string.Join(", ", unknown)}. Nothing was added.");

        var links = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && requested.Contains(l.RepositoryId))
            .Select(l => new { l.RepositoryId, l.Role })
            .ToListAsync(cancellationToken);
        if (links.FirstOrDefault(l => l.Role == WorkspaceRepositoryRole.Workspace) is { } role)
            return GrayMoon.Application.Workspaces.AddRepositoriesResult.Refused(
                $"Repository {role.RepositoryId} is the Workspace repository and cannot be added as a Source repository. Nothing was added.");

        var existing = links.Select(l => l.RepositoryId).ToHashSet();
        var toAdd = requested.Where(id => !existing.Contains(id)).ToList();
        if (toAdd.Count > 0)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            foreach (var repositoryId in toAdd)
            {
                db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink
                {
                    WorkspaceId = workspaceId,
                    RepositoryId = repositoryId,
                    SyncStatus = RepoSyncStatus.NeedsSync,
                    IsReference = workspace.ReferenceDefault,
                });
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            _logger.LogInformation(
                "Persistence: saved WorkspaceRepository links. Action=AddSourceLinks, WorkspaceId={WorkspaceId}, Added={AddedCount}, RepositoryIds=[{RepositoryIds}]",
                workspaceId, toAdd.Count, string.Join(", ", toAdd));
        }

        return new GrayMoon.Application.Workspaces.AddRepositoriesResult(toAdd, requested.Where(existing.Contains).ToList());
    }

    public async Task AddRepositoriesAsync(int workspaceId, IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken = default)
    {
        if (await _dbContext.WorkspaceFeatures.AnyAsync(f => f.WorkspaceId == workspaceId, cancellationToken))
            throw new InvalidOperationException(MembershipBlockedWhileFeaturesExist);

        var workspace = await _dbContext.Workspaces
            .Include(w => w.Repositories)
            .FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken);

        if (workspace == null)
            throw new InvalidOperationException("Workspace not found.");

        var existingRepoIds = workspace.Repositories.Select(wr => wr.RepositoryId).ToHashSet();
        var toAdd = repositoryIds.Distinct().Where(id => !existingRepoIds.Contains(id)).ToList();
        if (toAdd.Count == 0)
            return;

        // A new Source starts with the Workspace's read-only default. Read as a value from the database: this
        // context is circuit-scoped and may hold the Workspace as it was before the default changed.
        var referenceDefault = await _dbContext.Workspaces
            .AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId)
            .Select(w => w.ReferenceDefault)
            .FirstOrDefaultAsync(cancellationToken);
        foreach (var repositoryId in toAdd)
        {
            _dbContext.WorkspaceRepositories.Add(new WorkspaceRepositoryLink
            {
                WorkspaceId = workspaceId,
                RepositoryId = repositoryId,
                SyncStatus = RepoSyncStatus.NeedsSync,
                // Existing links are not touched.
                IsReference = referenceDefault
            });
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Persistence: saved WorkspaceRepository links. Action=AddRepositories, WorkspaceId={WorkspaceId}, Added={AddedCount}, RepositoryIds=[{RepositoryIds}]",
            workspaceId, toAdd.Count, string.Join(", ", toAdd));
    }

    private async Task ReplaceRepositoriesAsync(AppDbContext db, int workspaceId, IReadOnlyCollection<int> repositoryIds)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await ReplaceRepositoriesCoreAsync(db, workspaceId, repositoryIds);
        await transaction.CommitAsync();
    }

    /// <summary>What a membership save would change. The one copy of the rule: <see cref="ReplaceRepositoriesCoreAsync"/> applies it and <see cref="GetSourceLinkIdsToRemoveAsync"/> previews it.</summary>
    private sealed record MembershipPlan(
        List<WorkspaceRepositoryLink> Current,
        HashSet<int> ValidSet,
        List<int> InvalidIds,
        List<WorkspaceRepositoryLink> ToRemove,
        List<int> ToAdd,
        bool Unchanged);

    private static async Task<MembershipPlan> PlanMembershipAsync(AppDbContext db, int workspaceId, IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken = default)
    {
        var current = await db.WorkspaceRepositories
            .AsNoTracking()
            .Where(wr => wr.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

        var requestedIds = repositoryIds.Distinct().ToHashSet();

        var validRepoIds = await db.Repositories
            .AsNoTracking()
            .Where(r => requestedIds.Contains(r.RepositoryId))
            .Select(r => r.RepositoryId)
            .ToListAsync(cancellationToken);
        var validSet = validRepoIds.ToHashSet();
        var invalidIds = requestedIds.Except(validSet).ToList();

        // A Workspace-role link is never part of membership replacement: it is never removed here, and its
        // repository is never added again as a Source.
        var workspaceRoleRepoIds = current
            .Where(wr => wr.Role == WorkspaceRepositoryRole.Workspace)
            .Select(wr => wr.RepositoryId)
            .ToHashSet();
        validSet.ExceptWith(workspaceRoleRepoIds);

        var existingRepoIds = current
            .Where(wr => wr.Role != WorkspaceRepositoryRole.Workspace)
            .Select(wr => wr.RepositoryId)
            .ToHashSet();

        var toRemove = current
            .Where(wr => wr.Role != WorkspaceRepositoryRole.Workspace && !validSet.Contains(wr.RepositoryId))
            .ToList();
        var toAdd = validSet.Except(existingRepoIds).ToList();
        return new MembershipPlan(current, validSet, invalidIds, toRemove, toAdd, existingRepoIds.SetEquals(validSet));
    }

    /// <summary>
    /// The Source links that <see cref="UpdateAsync"/> with the same arguments would remove, by link id. Throws the
    /// same <see cref="InvalidOperationException"/> that <see cref="UpdateAsync"/> would for a taken name, a missing
    /// Workspace, or a change that Features block, so a caller can refuse before it touches anything on disk.
    /// </summary>
    public async Task<IReadOnlyList<int>> GetSourceLinkIdsToRemoveAsync(
        int workspaceId,
        string name,
        IReadOnlyCollection<int> repositoryIds,
        string? rootPath,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeName(name);
        var normalizedRootPath = string.IsNullOrWhiteSpace(rootPath) ? null : rootPath.Trim();
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        if (await NameExistsAsync(db, normalized, workspaceId))
            throw new InvalidOperationException("Workspace name already exists.");

        var workspace = await db.Workspaces.AsNoTracking()
            .FirstOrDefaultAsync(item => item.WorkspaceId == workspaceId, cancellationToken)
            ?? throw new InvalidOperationException("Workspace not found.");

        var hasFeatures = await db.WorkspaceFeatures.AnyAsync(f => f.WorkspaceId == workspaceId, cancellationToken);
        var nameChanged = !string.Equals(workspace.Name, normalized, StringComparison.Ordinal);
        var rootPathChanged = !string.Equals(workspace.RootPath, normalizedRootPath, StringComparison.Ordinal);
        if ((nameChanged || rootPathChanged) && hasFeatures)
            throw new InvalidOperationException("Rename and root changes are not possible while Features exist. Remove Features first.");

        var plan = await PlanMembershipAsync(db, workspaceId, repositoryIds, cancellationToken);
        if (plan.Unchanged)
            return [];
        if (hasFeatures)
            throw new InvalidOperationException(MembershipBlockedWhileFeaturesExist);
        return plan.ToRemove.Select(wr => wr.WorkspaceRepositoryId).ToList();
    }

    /// <summary>
    /// Does the actual repository-membership swap. Never opens its own transaction, so it can run
    /// either on its own (via <see cref="ReplaceRepositoriesAsync"/>) or inside a caller's existing
    /// transaction (<see cref="UpdateAsync"/>, so a membership failure rolls back a rename too).
    /// </summary>
    private async Task ReplaceRepositoriesCoreAsync(AppDbContext db, int workspaceId, IReadOnlyCollection<int> repositoryIds)
    {
        var plan = await PlanMembershipAsync(db, workspaceId, repositoryIds);
        if (plan.InvalidIds.Count > 0)
        {
            _logger.LogWarning(
                "ReplaceRepositories: WorkspaceId={WorkspaceId}, {InvalidCount} repository ID(s) requested by UI no longer exist in the database and will be skipped. StaleIds=[{StaleIds}]",
                workspaceId, plan.InvalidIds.Count, string.Join(", ", plan.InvalidIds));
        }

        // An unchanged membership set is a no-op: a save that does not actually add or remove any
        // repository must never be blocked by the Features-exist guard below.
        if (plan.Unchanged)
            return;

        // A Feature is created with one worktree per repository that belonged to the Workspace at
        // that moment, and nothing adds or drops a repository inside an existing Feature. Changing
        // the list would leave the Feature and the Workspace with different repositories.
        if (await db.WorkspaceFeatures.AnyAsync(f => f.WorkspaceId == workspaceId))
            throw new InvalidOperationException(MembershipBlockedWhileFeaturesExist);

        var current = plan.Current;
        var validSet = plan.ValidSet;
        var toRemove = plan.ToRemove;
        var toAdd = plan.ToAdd;

        _logger.LogDebug(
            "ReplaceRepositories: WorkspaceId={WorkspaceId}, CurrentLinks={CurrentLinks}, ToRemove={ToRemoveCount} [{ToRemoveIds}], ToAdd={ToAddCount} [{ToAddIds}]",
            workspaceId, current.Count, toRemove.Count, string.Join(", ", toRemove.Select(wr => wr.RepositoryId)),
            toAdd.Count, string.Join(", ", toAdd));

        if (toRemove.Count > 0)
        {
            var removedRepoIds = toRemove.Select(wr => wr.RepositoryId).ToList();
            var wrlIdsToRemove = toRemove.Select(wr => wr.WorkspaceRepositoryId).ToList();

            await WorkspaceRepositoryLinkCleanup.DeleteDependentsAsync(
                db, wrlIdsToRemove, removedRepoIds, workspaceId);

            _logger.LogDebug(
                "ReplaceRepositories: Removing WorkspaceRepositoryLink rows. WorkspaceId={WorkspaceId}, WrlIds=[{WrlIds}]",
                workspaceId, string.Join(", ", wrlIdsToRemove));

            await db.WorkspaceRepositories
                .Where(wr => wrlIdsToRemove.Contains(wr.WorkspaceRepositoryId))
                .ExecuteDeleteAsync();
        }

        // A new Source starts with the Workspace's read-only default. Links that stay keep their own state.
        var referenceDefault = toAdd.Count > 0
            && await db.Workspaces
                .Where(w => w.WorkspaceId == workspaceId)
                .Select(w => w.ReferenceDefault)
                .FirstOrDefaultAsync();
        foreach (var repositoryId in toAdd)
        {
            db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink
            {
                WorkspaceId = workspaceId,
                RepositoryId = repositoryId,
                SyncStatus = RepoSyncStatus.NeedsSync,
                IsReference = referenceDefault
            });
        }

        if (toAdd.Count > 0)
            await db.SaveChangesAsync();

        _logger.LogInformation(
            "Persistence: saved WorkspaceRepository links. Action=ReplaceRepositories, WorkspaceId={WorkspaceId}, Removed={RemovedCount}, Added={AddedCount}, RepositoryIds=[{RepositoryIds}]",
            workspaceId, toRemove.Count, toAdd.Count, string.Join(", ", validSet));

        if (toRemove.Count > 0)
            _gitChangesNotifier.Publish(workspaceId, IWorkspaceGitChangesNotifier.AllContexts);
    }

    /// <summary>Links the Feature context holds as detached reference snapshots. The Workspace itself has none.</summary>
    private static async Task<HashSet<int>> LoadReferenceSnapshotLinkIdsAsync(
        AppDbContext db,
        int workspaceFeatureContextId,
        bool isSpecialWorkspace,
        IReadOnlyCollection<int> linkIds,
        CancellationToken cancellationToken)
    {
        if (isSpecialWorkspace)
            return [];

        return (await db.WorkspaceFeatureRepositories
                .AsNoTracking()
                .Where(row => row.WorkspaceFeatureContextId == workspaceFeatureContextId
                    && row.IsReferenceSnapshot
                    && linkIds.Contains(row.WorkspaceRepositoryId))
                .Select(row => row.WorkspaceRepositoryId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    private async Task<bool> NameExistsAsync(string name, int? ignoreId = null) =>
        await NameExistsAsync(_dbContext, name, ignoreId);

    private static async Task<bool> NameExistsAsync(AppDbContext db, string name, int? ignoreId = null)
    {
        return await db.Workspaces.AnyAsync(workspace =>
            workspace.WorkspaceId != ignoreId &&
            workspace.Name.ToLower() == name.ToLower());
    }

    private static string NormalizeName(string name)
    {
        return string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim();
    }
}
