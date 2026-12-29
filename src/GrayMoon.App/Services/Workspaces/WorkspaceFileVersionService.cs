using System.Diagnostics;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Api;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.FileVersions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.Workspaces;

/// <summary>
/// Generic file versioning - token substitution and out-of-date checks over configured workspace files -
/// plus, for a workspace that uses the dependency graph, the .NET-specific interpretation of configured
/// <c>.csproj</c> version files as generated NuGet packages.
/// </summary>
/// <remarks>
/// The generic half works for every workspace type, except that the default <c>{@Repo}</c> token resolves the
/// repository's GitVersion and is therefore not applicable unless the workspace
/// <see cref="WorkspaceCapabilities.UsesRepositoryVersioning"/>. <c>{@Repo:branch}</c> and
/// <c>{@Repo:commit}</c> always apply.
/// </remarks>
public sealed class WorkspaceFileVersionService(
    IWorkerBridge workerBridge,
    WorkspaceRepository workspaceRepository,
    WorkspaceProjectRepository workspaceProjectRepository,
    WorkspaceFileVersionConfigRepository versionConfigRepository,
    AppDbContext dbContext,
    IHubContext<WorkspaceSyncHub> hubContext,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkspaceCapabilitiesResolver capabilitiesResolver,
    ILogger<WorkspaceFileVersionService> logger,
    FileVersionCheckCoalescer fileVersionCheckCoalescer,
    GrayMoon.Application.Repositories.Policy.IWorkspaceRepositoryOperationPolicy operationPolicy,
    IOptions<WorkspaceOptions>? workspaceOptions = null)
{
    /// <summary>
    /// Fan-out bound used by <c>UpdateAllVersionsAsync</c> when no <see cref="WorkspaceOptions"/> is supplied;
    /// equals the <see cref="WorkspaceOptions.MaxParallelOperations"/> default.
    /// </summary>
    private const int DefaultMaxParallelOperations = 16;

    private int MaxParallel => Math.Max(1, workspaceOptions?.Value?.MaxParallelOperations ?? DefaultMaxParallelOperations);

    /// <summary>Why a <c>{@Repo}</c> token is rejected in a workspace without repository versioning.</summary>
    public const string RepositoryVersioningRequiredMessage =
        "requires repository versioning (GitVersion) to be enabled for this workspace";

    /// <summary>
    /// The tokens in <paramref name="pattern"/> that cannot resolve in a workspace whose repository versioning is
    /// off: every default <c>{@Repo}</c> GitVersion token. Empty when versioning is on.
    /// </summary>
    public static IReadOnlyList<FileVersionToken> GetTokensRequiringRepositoryVersioning(string? pattern, bool usesRepositoryVersioning)
        => usesRepositoryVersioning
            ? []
            : FileVersionTokenParser.ExtractTokens(pattern).Where(t => t.Kind == FileVersionTokenKind.GitVersion).ToList();

    /// <summary>
    /// Runs at most one check per (workspace, context) at a time, and every caller waits for a check that started
    /// after it arrived. Injected as a process singleton (separate from the hook syncs'
    /// <see cref="SyncRecomputeCoalescer"/>) so a recompute that itself runs a check cannot nest on the same key.
    /// Tests register their own instance per host so parallel fixtures with the same workspace id do not share it.
    /// </summary>
    private static string CheckKey(int workspaceId, int contextId) => $"{workspaceId}:{contextId}";

    /// <summary>
    /// Returns per-file "missing on disk" flags scoped to <paramref name="contextId"/>: reads
    /// <see cref="WorkspaceFileContextState.IsMissingOnDisk"/> when a row exists for that context, falling back
    /// to the shared <see cref="WorkspaceFile.IsMissingOnDisk"/> only for the special Workspace context (or when
    /// no context-state row has been persisted for that file yet) - same rule as
    /// <c>WorkspaceProjectRepository.GetContextVersionAndLevelByRepoAsync</c>. Used to overlay an in-memory,
    /// detached (AsNoTracking) <see cref="WorkspaceFile"/>/<see cref="WorkspaceFileVersionConfig"/> graph so a
    /// Feature's decisions (skip missing file, counters, generated-package sync) never read the Workspace's own
    /// flag, and vice versa - see AGENTS.md "Feature-context scoping".
    /// </summary>
    public async Task<Dictionary<int, bool?>> GetMissingFlagsByFileIdAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        var isSpecialWorkspace = await dbContext.WorkspaceFeatureContexts
            .AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == contextId.Value)
            .Select(c => c.Kind == WorkspaceFeatureContextKind.Workspace)
            .FirstOrDefaultAsync(cancellationToken);

        var files = await dbContext.WorkspaceFiles
            .AsNoTracking()
            .Where(f => f.WorkspaceId == workspaceId)
            .Select(f => new { f.FileId, f.IsMissingOnDisk })
            .ToListAsync(cancellationToken);
        var result = new Dictionary<int, bool?>();
        if (files.Count == 0)
            return result;

        var fileIds = files.Select(f => f.FileId).ToList();
        var states = await dbContext.WorkspaceFileContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value && fileIds.Contains(s.FileId))
            .ToDictionaryAsync(s => s.FileId, cancellationToken);

        foreach (var f in files)
        {
            if (states.TryGetValue(f.FileId, out var state))
                result[f.FileId] = state.IsMissingOnDisk;
            else if (isSpecialWorkspace)
                result[f.FileId] = f.IsMissingOnDisk;
            else
                result[f.FileId] = null;
        }
        return result;
    }

    /// <summary>
    /// Overlays <paramref name="missingFlagsByFileId"/> onto each config's <c>File.IsMissingOnDisk</c> in place.
    /// Safe because <see cref="WorkspaceFileVersionConfigRepository.GetByWorkspaceIdAsync"/> returns AsNoTracking
    /// (detached) entities - mutating them here never risks a later <c>SaveChangesAsync</c> persisting the
    /// overlay back onto the shared row.
    /// </summary>
    private static void ApplyMissingFlagOverlay(IEnumerable<WorkspaceFileVersionConfig> configs, IReadOnlyDictionary<int, bool?> missingFlagsByFileId)
    {
        foreach (var cfg in configs)
        {
            if (cfg.File == null) continue;
            if (missingFlagsByFileId.TryGetValue(cfg.File.FileId, out var flag))
                cfg.File.IsMissingOnDisk = flag;
        }
    }

    /// <summary>
    /// The version files of the repositories the context has. The file of a repository that is not in the Feature is
    /// neither checked nor written there.
    /// </summary>
    private async Task<List<WorkspaceFileVersionConfig>> GetMemberConfigsAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(dbContext, contextId, cancellationToken);
        return (await versionConfigRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken))
            .Where(c => c.File is null || memberIds.Contains(c.File.RepositoryId))
            .ToList();
    }

    /// <summary>
    /// For every file in the workspace that has a version pattern configured:
    ///   1. Resolves the current version for each repo from the workspace's repository links (DB state); no GitVersion is run.
    ///   2. Calls UpdateFileVersions on the worker with those versions in the request to perform the in-place substitution.
    /// When <paramref name="selectedRepositoryIds"/> is set, only files in those repositories are updated.
    /// By default, version-pattern token lines are also filtered to selected repo names; set
    /// <paramref name="filterPatternTokensToSelectedRepositories"/> to false to keep all token lines
    /// while still limiting which files are updated.
    /// Returns (updatedLineCount, failedFileCount, fatalError, list of (RepositoryId, RepoName, FilePath) for each file that was updated).
    /// </summary>
    public async Task<(int Updated, int Failed, string? Error, IReadOnlyList<(int RepositoryId, string RepoName, string FilePath)> UpdatedFiles)> UpdateAllVersionsAsync(
        int workspaceId,
        IReadOnlySet<int>? selectedRepositoryIds = null,
        bool filterPatternTokensToSelectedRepositories = true,
        Action<string>? onFileUpdated = null,
        CancellationToken cancellationToken = default)
    {
        var contextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        return await UpdateAllVersionsAsync(
            workspaceId, contextId, selectedRepositoryIds, filterPatternTokensToSelectedRepositories, onFileUpdated, cancellationToken);
    }

    public async Task<(int Updated, int Failed, string? Error, IReadOnlyList<(int RepositoryId, string RepoName, string FilePath)> UpdatedFiles)> UpdateAllVersionsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlySet<int>? selectedRepositoryIds = null,
        bool filterPatternTokensToSelectedRepositories = true,
        Action<string>? onFileUpdated = null,
        CancellationToken cancellationToken = default)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null) return (0, 0, "Workspace not found.", []);
        if (!workerBridge.IsWorkerConnected) return (0, 0, "Worker is not connected.", []);

        var configs = await GetMemberConfigsAsync(workspaceId, contextId, cancellationToken);
        if (configs.Count == 0) return (0, 0, "No version configurations found. Use Configure on a file first.", []);

        var missingFlags = await GetMissingFlagsByFileIdAsync(workspaceId, contextId, cancellationToken);
        ApplyMissingFlagOverlay(configs, missingFlags);

        HashSet<string>? selectedRepoNames = null;
        if (selectedRepositoryIds != null && selectedRepositoryIds.Count > 0)
        {
            selectedRepoNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in workspace.Repositories)
            {
                if (link.RepositoryId != 0 && selectedRepositoryIds.Contains(link.RepositoryId) && !string.IsNullOrEmpty(link.Repository?.RepositoryName))
                    selectedRepoNames.Add(link.Repository.RepositoryName);
            }
            if (selectedRepoNames.Count == 0) return (0, 0, "No selected repositories.", []);
        }

        var patternsForResolve = new List<string>();
        foreach (var cfg in configs)
        {
            if (cfg.File?.Repository == null || cfg.File.IsMissingOnDisk == true) continue;
            if (selectedRepositoryIds != null && selectedRepositoryIds.Count > 0 && !selectedRepositoryIds.Contains(cfg.File.RepositoryId))
                continue;

            var pattern = cfg.VersionPattern;
            if (selectedRepoNames != null && filterPatternTokensToSelectedRepositories)
            {
                pattern = FilterPatternLinesToRepos(cfg.VersionPattern, selectedRepoNames);
                if (string.IsNullOrWhiteSpace(pattern)) continue;
            }
            patternsForResolve.Add(pattern);
        }

        var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var capabilities = await capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        // Live: the commit is written into a file that is then committed, so it is read from the checkout now.
        var tokenValues = (await ResolveTokenValuesAsync(
            workspace, contextId, capabilities.UsesRepositoryVersioning, workspaceRoot, workspaceFolderName, workspaceRepositoryName, patternsForResolve,
            CommitValueSource.Live, cancellationToken)).Values;

        // Collect the files to update. Configs that target the SAME file (same repository + path) form one group
        // and run in order: the Worker edits a file in place, so two concurrent edits of it would race. Distinct
        // files fan out, bounded by WorkspaceOptions.MaxParallelOperations. Nothing in the fan-out touches the
        // shared scoped DbContext: the configs are detached (AsNoTracking) and only read here.
        var groups = new Dictionary<string, List<FileUpdateWork>>(StringComparer.OrdinalIgnoreCase);
        var order = 0;

        // A file is never written in a repository that does not take version file updates (on a tag, read-only).
        // Its version can still be a token value in the files of other repositories.
        var notWritableRepositoryIds = (await operationPolicy.PartitionAsync(
                workspaceId,
                contextId,
                GrayMoon.Application.Repositories.Policy.RepositoryOperation.UpdateVersionFiles,
                cancellationToken: cancellationToken))
            .Skipped.Select(skip => skip.RepositoryId).ToHashSet();

        foreach (var cfg in configs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = cfg.File;
            if (file?.Repository == null) continue;

            if (file.IsMissingOnDisk == true)
                continue;

            if (notWritableRepositoryIds.Contains(file.RepositoryId))
                continue;

            if (selectedRepositoryIds != null && selectedRepositoryIds.Count > 0 && !selectedRepositoryIds.Contains(file.RepositoryId))
                continue;

            var versionPatternToSend = cfg.VersionPattern;
            if (selectedRepoNames != null && filterPatternTokensToSelectedRepositories)
            {
                versionPatternToSend = FilterPatternLinesToRepos(cfg.VersionPattern, selectedRepoNames);
                if (string.IsNullOrWhiteSpace(versionPatternToSend)) continue;
            }

            var groupKey = $"{file.RepositoryId}|{file.FilePath}";
            if (!groups.TryGetValue(groupKey, out var group))
                groups[groupKey] = group = [];
            group.Add(new FileUpdateWork(order++, file, versionPatternToSend));
        }

        var totalUpdated = 0;
        var totalFailed = 0;
        var updatedEntries = new List<(int Order, (int RepositoryId, string RepoName, string FilePath) Entry)>();
        var callbackGate = new object();

        await RunGroupsBoundedAsync(
            groups.Values.Select(g => (IReadOnlyList<FileUpdateWork>)g).ToList(),
            MaxParallel,
            async (work, ct) =>
            {
                var file = work.File;
                try
                {
                    var resp = await workerBridge.SendCommandAsync("UpdateFileVersions", new
                    {
                        workspaceName = workspaceFolderName,
                        repositoryName = file.Repository!.RepositoryName,
                        filePath = file.FilePath,
                        versionPattern = work.Pattern,
                        tokenValues,
                        workspaceRoot,
                        workspaceRepositoryName
                    }, ct);

                    if (resp.Success && resp.Data != null)
                    {
                        var result = WorkerResponseJson.DeserializeWorkerResponse<WorkerUpdateFileVersionsResponse>(resp.Data);
                        var updatedForFile = result?.UpdatedCount ?? 0;
                        Interlocked.Add(ref totalUpdated, updatedForFile);
                        if (updatedForFile > 0 && file.FilePath != null)
                        {
                            // The caller's callback and the result list are not thread-safe; serialize them.
                            lock (callbackGate)
                            {
                                onFileUpdated?.Invoke(file.FilePath);
                                updatedEntries.Add((work.Order, (file.RepositoryId, file.Repository.RepositoryName ?? "", file.FilePath)));
                            }
                        }
                        if (result?.ErrorMessage != null)
                        {
                            if (result.ErrorMessage.StartsWith("File not found:", StringComparison.OrdinalIgnoreCase))
                                logger.LogDebug("UpdateFileVersions skipped missing file {FilePath}", file.FilePath);
                            else
                                logger.LogWarning("UpdateFileVersions warning for {FilePath}: {Msg}", file.FilePath, result.ErrorMessage);
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref totalFailed);
                        logger.LogWarning("UpdateFileVersions failed for {FilePath}: {Error}", file.FilePath, resp.Error);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref totalFailed);
                    logger.LogError(ex, "Unexpected error updating versions in {FilePath}", file.FilePath);
                }
            },
            cancellationToken);

        // Config order, not completion order, so the result is deterministic.
        var updatedFiles = updatedEntries.OrderBy(e => e.Order).Select(e => e.Entry).ToList();

        return (totalUpdated, totalFailed, null, updatedFiles);
    }

    /// <summary>One configured file to update: its config order, the file and the pattern to send.</summary>
    private sealed record FileUpdateWork(int Order, WorkspaceFile File, string Pattern);

    /// <summary>
    /// Runs <paramref name="body"/> for every item. Groups run concurrently, at most <paramref name="maxParallel"/>
    /// at a time; items inside one group run sequentially, in order. <see cref="OperationCanceledException"/>
    /// propagates; the body owns any per-item error handling.
    /// </summary>
    internal static Task RunGroupsBoundedAsync<T>(
        IReadOnlyList<IReadOnlyList<T>> groups,
        int maxParallel,
        Func<T, CancellationToken, Task> body,
        CancellationToken cancellationToken)
    {
        return Parallel.ForEachAsync(
            groups,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallel), CancellationToken = cancellationToken },
            async (group, token) =>
            {
                foreach (var item in group)
                {
                    token.ThrowIfCancellationRequested();
                    await body(item, token);
                }
            });
    }

    /// <summary>Extracts structured file-version tokens from a version pattern string.</summary>
    public static IReadOnlyList<FileVersionToken> ExtractTokens(string? pattern)
        => FileVersionTokenParser.ExtractTokens(pattern);

    /// <summary>Removes leading whitespace from each line of the version pattern. Use when saving so stored patterns match without requiring leading spaces.</summary>
    public static string NormalizePatternLeadingWhitespace(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return pattern ?? "";
        var lines = pattern.Split('\n')
            .Select(l => l.TrimEnd('\r').TrimStart())
            .ToList();
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Returns version pattern with only lines whose token's <see cref="FileVersionToken.RepositoryName"/>
    /// is in <paramref name="allowedRepoNames"/> (selectors such as <c>:commit</c> do not affect matching).
    /// </summary>
    public static string FilterPatternLinesToRepos(string? versionPattern, IReadOnlySet<string> allowedRepoNames)
    {
        if (string.IsNullOrWhiteSpace(versionPattern) || allowedRepoNames.Count == 0) return string.Empty;
        var lines = new List<string>();
        foreach (var raw in versionPattern.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!FileVersionTokenParser.TryFindLineToken(line, out _, out _, out var token, out _) || token == null) continue;
            if (!allowedRepoNames.Contains(token.RepositoryName)) continue;
            lines.Add(line);
        }
        return string.Join("\n", lines);
    }

    /// <summary>Where the value of a <c>{@Repo:commit}</c> token comes from.</summary>
    private enum CommitValueSource
    {
        /// <summary>
        /// <see cref="WorkspaceRepositoryContextState.HeadCommit"/> of this context: what the last sync, hook or
        /// operation recorded. No Worker call. For the check, which runs after every hook sync.
        /// </summary>
        Stored,

        /// <summary>One Worker <c>GetHeadCommits</c> call. For the update, whose value is written into a file and committed.</summary>
        Live,
    }

    /// <summary>
    /// The values of the tokens that have one, and for each token the check cannot compare, why not
    /// (<see cref="WorkspaceFileLineStatus.NotCheckedReason"/>).
    /// </summary>
    private sealed record TokenResolution(Dictionary<string, string> Values, Dictionary<string, string> NotChecked);

    /// <summary>The reason shown for a <c>{@Repo:commit}</c> token of a repository whose commit this context has not recorded.</summary>
    internal static string CommitNotRecordedReason(string repositoryName) =>
        $"No commit is recorded for {repositoryName}. Sync the repository.";

    /// <summary>The reason shown for a <c>{@Repo}</c> token of a repository whose version could not be calculated.</summary>
    internal static string VersionNotKnownReason(string repositoryName) =>
        $"No version is known for {repositoryName}. Sync the repository.";

    /// <summary>
    /// Resolves all token values for the given patterns: GitVersion and branch from this context's stored state, and
    /// commit SHAs from <paramref name="commitSource"/>.
    /// GitVersion tokens get no value when <paramref name="usesRepositoryVersioning"/> is false, so they are
    /// neither substituted nor checked - not applicable, rather than a missing version. The same holds for every token
    /// of a repository the Feature does not have.
    /// A stored commit that is missing is reported in <see cref="TokenResolution.NotChecked"/>; it is never read from
    /// another context, the link or the Worker.
    /// </summary>
    private async Task<TokenResolution> ResolveTokenValuesAsync(
        Workspace workspace,
        WorkspaceFeatureContextId contextId,
        bool usesRepositoryVersioning,
        string? workspaceRoot,
        string workspaceFolderName,
        string? workspaceRepositoryName,
        IEnumerable<string?> patterns,
        CommitValueSource commitSource,
        CancellationToken cancellationToken)
    {
        var tokensByKey = new Dictionary<string, FileVersionToken>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in patterns)
        {
            foreach (var token in FileVersionTokenParser.ExtractTokens(pattern))
                tokensByKey.TryAdd(token.TokenKey, token);
        }

        var linksByName = new Dictionary<string, WorkspaceRepositoryLink>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in workspace.Repositories)
        {
            if (link.Repository == null || string.IsNullOrEmpty(link.Repository.RepositoryName)) continue;
            linksByName.TryAdd(link.Repository.RepositoryName, link);
        }

        var contextInfo = await contextResolver.GetRequiredAsync(contextId, workspace.WorkspaceId, cancellationToken);
        var contextStates = await dbContext.WorkspaceRepositoryContextStates
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId.Value)
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId, cancellationToken);

        // {@Repo} is the expected version, the same one the dependency update plan uses (the effective version).
        var (expectedVersionByRepoId, _) = await workspaceProjectRepository.GetContextVersionAndLevelByRepoAsync(
            workspace.WorkspaceId, contextId.Value, cancellationToken);

        var tokenValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var notChecked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var liveCommitRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(dbContext, contextId, cancellationToken);

        foreach (var token in tokensByKey.Values)
        {
            if (!linksByName.TryGetValue(token.RepositoryName, out var link))
            {
                logger.LogWarning(
                    "No workspace repository named {RepoName}; file-version token {TokenKey} will be skipped.",
                    token.RepositoryName, token.TokenKey);
                continue;
            }

            if (!memberIds.Contains(link.RepositoryId))
            {
                logger.LogDebug(
                    "Token {TokenKey} names a repository that context {ContextId} does not have; it is not applicable and will be skipped.",
                    token.TokenKey, contextId.Value);
                continue;
            }

            // Values come from this context only. A Feature without its own state row has no value: it never borrows the
            // Workspace's version or branch (I6). The special Workspace reads its link when it has no state row yet.
            var gitVersion = expectedVersionByRepoId.GetValueOrDefault(link.RepositoryId);
            contextStates.TryGetValue(link.WorkspaceRepositoryId, out var state);
            var branchName = state is not null
                ? state.BranchName
                : contextInfo.IsSpecialWorkspace ? link.BranchName : null;

            switch (token.Kind)
            {
                case FileVersionTokenKind.GitVersion:
                    if (!usesRepositoryVersioning)
                        logger.LogDebug(
                            "Token {TokenKey} {Reason}; it is not applicable and will be skipped.",
                            token.TokenKey, RepositoryVersioningRequiredMessage);
                    else if (!string.IsNullOrEmpty(gitVersion))
                        tokenValues[token.TokenKey] = gitVersion;
                    else if (state?.GitVersionPending == true)
                        // A new Feature whose version the Worker is still calculating: on its way, not missing.
                        logger.LogDebug(
                            "The version of repo {RepoName} is still being calculated; token {TokenKey} is skipped for now.",
                            token.RepositoryName, token.TokenKey);
                    else
                    {
                        // A version that could not be calculated: the line is not compared, and that is shown.
                        notChecked[token.TokenKey] = VersionNotKnownReason(token.RepositoryName);
                        logger.LogWarning(
                            "No version is known for repository {RepoName} in context {ContextId} of workspace {WorkspaceId}; token {TokenKey} is not checked.",
                            token.RepositoryName, contextId.Value, workspace.WorkspaceId, token.TokenKey);
                    }
                    break;

                case FileVersionTokenKind.Branch:
                    if (!string.IsNullOrEmpty(branchName))
                        tokenValues[token.TokenKey] = branchName;
                    else
                        logger.LogWarning(
                            "No branch name in workspace for repo {RepoName} (detached HEAD or unset); token {TokenKey} will be skipped and the existing file value left unchanged.",
                            token.RepositoryName, token.TokenKey);
                    break;

                case FileVersionTokenKind.Commit when commitSource == CommitValueSource.Live:
                    liveCommitRepos.Add(token.RepositoryName);
                    break;

                case FileVersionTokenKind.Commit:
                    var storedCommit = state?.HeadCommit?.Trim();
                    if (!string.IsNullOrEmpty(storedCommit))
                    {
                        tokenValues[token.TokenKey] = storedCommit;
                    }
                    else
                    {
                        notChecked[token.TokenKey] = CommitNotRecordedReason(token.RepositoryName);
                        logger.LogWarning(
                            "No HEAD commit is recorded for repository {RepoName} in context {ContextId} of workspace {WorkspaceId}; token {TokenKey} is not checked.",
                            token.RepositoryName, contextId.Value, workspace.WorkspaceId, token.TokenKey);
                    }
                    break;
            }
        }

        if (liveCommitRepos.Count > 0)
        {
            var live = await ReadLiveHeadCommitsAsync(
                workspace, workspaceRoot, workspaceFolderName, workspaceRepositoryName, liveCommitRepos, cancellationToken);
            foreach (var repoName in liveCommitRepos)
            {
                var tokenKey = new FileVersionToken(repoName, FileVersionTokenKind.Commit).TokenKey;
                if (live.Commits.TryGetValue(repoName, out var sha))
                    tokenValues[tokenKey] = sha;
                else if (live.Error is null)
                    logger.LogWarning(
                        "Could not resolve HEAD commit for repo {RepoName}; token {TokenKey} will be skipped and the existing file value left unchanged.",
                        repoName, tokenKey);
            }
        }

        return new TokenResolution(tokenValues, notChecked);
    }

    /// <summary>The HEAD commits the Worker read for <see cref="ReadLiveHeadCommitsAsync"/>; <see cref="Error"/> is set when the read as a whole failed.</summary>
    private sealed record LiveHeadCommits(Dictionary<string, string> Commits, string? Error);

    /// <summary>
    /// One Worker <c>GetHeadCommits</c> call for <paramref name="repositoryNames"/>. A repository the Worker could not
    /// read (missing, unborn) is left out of the result. A failed call is logged and returned as an error.
    /// </summary>
    private async Task<LiveHeadCommits> ReadLiveHeadCommitsAsync(
        Workspace workspace,
        string? workspaceRoot,
        string workspaceFolderName,
        string? workspaceRepositoryName,
        IReadOnlyCollection<string> repositoryNames,
        CancellationToken cancellationToken)
    {
        var commits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? error;
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            error = "The Workspace root is not configured.";
        }
        else if (!workerBridge.IsWorkerConnected)
        {
            error = "The Worker is not connected.";
        }
        else
        {
            try
            {
                var resp = await workerBridge.SendCommandAsync(WorkerHubMethods.GetHeadCommits, new
                {
                    workspaceName = workspaceFolderName,
                    workspaceRoot,
                    workspaceRepositoryName,
                    repositoryNames = repositoryNames.ToList()
                }, cancellationToken);

                if (resp.Success && resp.Data != null)
                {
                    var result = WorkerResponseJson.DeserializeWorkerResponse<GetHeadCommitsWorkerResponse>(resp.Data);
                    foreach (var (repoName, sha) in result?.Commits ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(sha))
                            commits[repoName] = sha.Trim();
                    }

                    return new LiveHeadCommits(commits, null);
                }

                error = resp.Error ?? "The Worker returned no commits.";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "GetHeadCommits failed for workspace {WorkspaceName}.", workspace.Name);
                error = ex.Message;
            }
        }

        logger.LogWarning(
            "HEAD commits were not read for workspace {WorkspaceName}: {Error} {Count} :commit token(s) have no value.",
            workspace.Name, error, repositoryNames.Count);
        return new LiveHeadCommits(commits, error);
    }

    /// <summary>
    /// The HEAD commit, read from the Worker now, of every repository a configured <c>{@Repo:commit}</c> token names
    /// in <paramref name="contextId"/>, keyed by RepositoryId. For an operation that decides from the file-version
    /// check (Update, Update and Push, Prepare Workspace): it stores the result before its first check, so a HEAD
    /// moved without a hook GrayMoon hears (git reset, a rebase, a foreign core.hooksPath) cannot make the operation
    /// decide from an old commit. <c>Error</c> names what could not be read; the operation then stops.
    /// Empty without an error when no version file uses a commit token: no Worker call is made.
    /// </summary>
    public async Task<(IReadOnlyDictionary<int, string> CommitsByRepositoryId, string? Error)> ReadLiveCommitTokenHeadsAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default)
    {
        var empty = new Dictionary<int, string>();
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
            return (empty, "Workspace not found.");

        var configs = await GetMemberConfigsAsync(workspaceId, contextId, cancellationToken);
        ApplyMissingFlagOverlay(configs, await GetMissingFlagsByFileIdAsync(workspaceId, contextId, cancellationToken));

        var repositoryIdByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(dbContext, contextId, cancellationToken);
        foreach (var link in workspace.Repositories)
        {
            if (memberIds.Contains(link.RepositoryId) && !string.IsNullOrEmpty(link.Repository?.RepositoryName))
                repositoryIdByName.TryAdd(link.Repository.RepositoryName, link.RepositoryId);
        }

        var names = configs
            .Where(c => c.File?.Repository != null && c.File.IsMissingOnDisk != true)
            .SelectMany(c => ExtractTokens(c.VersionPattern))
            .Where(t => t.Kind == FileVersionTokenKind.Commit && repositoryIdByName.ContainsKey(t.RepositoryName))
            .Select(t => t.RepositoryName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0)
            return (empty, null);

        var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        var live = await ReadLiveHeadCommitsAsync(
            workspace, workerArgs.WorkspaceRoot, workerArgs.WorkspaceFolderName, workerArgs.WorkspaceRepositoryName, names, cancellationToken);
        if (live.Error is not null)
            return (empty, $"The current commits could not be read: {live.Error}");

        var unread = names.Where(name => !live.Commits.ContainsKey(name)).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
        if (unread.Count > 0)
        {
            return (empty,
                $"The current commit of {string.Join(", ", unread)} could not be read (the repository is missing or has no commit). " +
                "Version files use it. Sync the Workspace and try again.");
        }

        return (live.Commits.ToDictionary(c => repositoryIdByName[c.Key], c => c.Value), null);
    }

    private sealed class GetHeadCommitsWorkerResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("commits")]
        public Dictionary<string, string>? Commits { get; set; }
    }

    /// <summary>
    /// Reads all configured version files via the worker, compares current values to expected repo GitVersions,
    /// and persists the results to WorkspaceFileLineStatuses and WorkspaceRepositoryLink file-config counters.
    /// Called at the same trigger points as csproj dependency stat recomputation.
    /// Checks of one context never overlap. A caller that arrives while a check runs waits for the next check, which
    /// starts after the caller's own writes, and callers arriving meanwhile share it: no caller goes on with a result
    /// read from files or versions older than its own writes (two-lane Update and Push runs the push lane's and the
    /// post-push syncs' checks while the update is still rewriting and committing the next level).
    /// </summary>
    public async Task CheckAndPersistFileVersionStatusAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var contextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        await CheckAndPersistFileVersionStatusAsync(workspaceId, contextId, cancellationToken);
    }

    public Task CheckAndPersistFileVersionStatusAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default,
        bool deferDependencyRecompute = false)
        => fileVersionCheckCoalescer.RunAsync(
            CheckKey(workspaceId, contextId.Value),
            () => CheckAndPersistFileVersionStatusCoreAsync(workspaceId, contextId, cancellationToken, deferDependencyRecompute));

    private async Task CheckAndPersistFileVersionStatusCoreAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken,
        bool deferDependencyRecompute = false)
    {
        var sw = Stopwatch.StartNew();
        logger.LogDebug("CheckAndPersist starting for workspace {WorkspaceId} context {ContextId}", workspaceId, contextId.Value);

        if (!workerBridge.IsWorkerConnected)
            return;

        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null) return;

        var contextInfo = await contextResolver.GetRequiredAsync(contextId, workspaceId, cancellationToken);
        var capabilities = await capabilitiesResolver.GetAsync(workspaceId, cancellationToken);

        if (await SyncGeneratedPackageDependenciesAsync(workspaceId, contextId, cancellationToken)
            && capabilities.UsesDependencyGraph
            && !deferDependencyRecompute)
            await workspaceProjectRepository.RecomputeAndPersistRepositoryDependencyStatsAsync(workspaceId, contextId.Value, cancellationToken);

        var configs = await GetMemberConfigsAsync(workspaceId, contextId, cancellationToken);
        ApplyMissingFlagOverlay(configs, await GetMissingFlagsByFileIdAsync(workspaceId, contextId, cancellationToken));
        var trackedFiles = await dbContext.WorkspaceFiles
            .Where(f => f.WorkspaceId == workspaceId)
            .ToListAsync(cancellationToken);

        // A line that names a repository the Feature does not have is not applicable: it is not compared, not reported
        // and not counted.
        var memberIds = await FeatureMembership.MemberRepositoryIdsAsync(dbContext, contextId, cancellationToken);
        var nameToRepoId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var absentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in workspace.Repositories)
        {
            if (link.Repository != null && !string.IsNullOrEmpty(link.Repository.RepositoryName))
            {
                var name = link.Repository.RepositoryName.Trim();
                if (!memberIds.Contains(link.RepositoryId))
                    absentNames.Add(name);
                else if (!nameToRepoId.ContainsKey(name))
                    nameToRepoId[name] = link.RepositoryId;
            }
        }

        var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
        var patterns = configs
            .Where(c => c.File?.Repository != null)
            .Select(c => c.VersionPattern)
            .ToList();
        // Stored: the check runs after every hook sync, and the state row already holds the commit that sync reported.
        var resolution = await ResolveTokenValuesAsync(
            workspace, contextId, capabilities.UsesRepositoryVersioning, workspaceRoot, workspaceFolderName, workspaceRepositoryName, patterns,
            CommitValueSource.Stored, cancellationToken);
        var tokenValues = resolution.Values;

        // Filled before the Worker is asked: a token that cannot be compared is reported as not checked. It counts as
        // out of date, because a file that was not compared must not look up to date.
        var repoOutOfDateTokens = new Dictionary<int, HashSet<string>>();
        var newStatuses = new List<WorkspaceFileLineStatus>();
        var seenStaleTokens = new Dictionary<int, HashSet<string>>();

        void AddNotChecked(WorkspaceFile file, string tokenKey, string reason)
        {
            if (!seenStaleTokens.TryGetValue(file.RepositoryId, out var seen))
                seenStaleTokens[file.RepositoryId] = seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!seen.Add(tokenKey)) return;

            if (!repoOutOfDateTokens.TryGetValue(file.RepositoryId, out var notCheckedTokens))
                repoOutOfDateTokens[file.RepositoryId] = notCheckedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            notCheckedTokens.Add(tokenKey);
            newStatuses.Add(new WorkspaceFileLineStatus
            {
                WorkspaceId = workspaceId,
                WorkspaceFeatureContextId = contextId.Value,
                RepositoryId = file.RepositoryId,
                FilePath = file.FilePath,
                FileName = file.FileName,
                TokenName = tokenKey,
                NotCheckedReason = reason
            });
        }

        var items = new List<object>();
        foreach (var cfg in configs)
        {
            if (cfg.File?.Repository == null) continue;
            var tokens = ExtractTokens(cfg.VersionPattern);
            var knownValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in tokens)
            {
                if (tokenValues.TryGetValue(token.TokenKey, out var value))
                {
                    knownValues[token.TokenKey] = value;
                }
                else if (cfg.File.IsMissingOnDisk != true && resolution.NotChecked.TryGetValue(token.TokenKey, out var reason))
                {
                    AddNotChecked(cfg.File, token.TokenKey, reason);
                }
            }
            // A file whose tokens all have no value is still sent, with nothing to compare: the Worker reports whether
            // the file is there, so its "missing on disk" state is refreshed by every check.

            items.Add(new
            {
                repositoryName = cfg.File.Repository.RepositoryName,
                filePath = cfg.File.FilePath,
                pattern = cfg.VersionPattern,
                expectedValues = knownValues
            });
        }

        var missingFlagChanged = false;

        if (items.Count == 0)
        {
            if (!await StoreCheckAsync(
                    workspaceId, contextId, contextInfo.IsSpecialWorkspace, configs, nameToRepoId, repoOutOfDateTokens, newStatuses, cancellationToken))
                return;

            await BroadcastCheckedAsync(workspaceId, contextId, contextInfo.IsSpecialWorkspace, deferDependencyRecompute, cancellationToken);
            logger.LogDebug("CheckAndPersist completed for workspace {WorkspaceId} context {ContextId} in {ElapsedMs}ms (no items)", workspaceId, contextId.Value, sw.ElapsedMilliseconds);
            return;
        }

        try
        {
            var workerSw = Stopwatch.StartNew();
            var resp = await workerBridge.SendCommandAsync("CheckFileVersions", new
            {
                workspaceName = workspaceFolderName,
                workspaceRoot,
                workspaceRepositoryName,
                files = items
            }, cancellationToken);
            logger.LogDebug("CheckAndPersist CheckFileVersions worker call completed for workspace {WorkspaceId} in {ElapsedMs}ms", workspaceId, workerSw.ElapsedMilliseconds);

            if (!resp.Success || resp.Data == null)
            {
                logger.LogWarning("CheckFileVersions failed for workspace {WorkspaceId}: {Error}", workspaceId, resp.Error);
                return;
            }

            var result = WorkerResponseJson.DeserializeWorkerResponse<CheckFileVersionsWorkerResponse>(resp.Data);
            if (result?.Files == null) return;

            var fileByRepoAndPath = trackedFiles.ToDictionary(
                f => (RepoId: f.RepositoryId, Path: f.FilePath),
                f => f);

            var fileStates = await dbContext.WorkspaceFileContextStates
                .Where(s => s.WorkspaceFeatureContextId == contextId.Value)
                .ToDictionaryAsync(s => s.FileId, cancellationToken);

            foreach (var fileResult in result.Files)
            {
                var repoLink = workspace.Repositories.FirstOrDefault(r =>
                    string.Equals(r.Repository?.RepositoryName, fileResult.RepositoryName, StringComparison.OrdinalIgnoreCase));
                if (repoLink == null) continue;
                var repoId = repoLink.RepositoryId;

                if (fileByRepoAndPath.TryGetValue((repoId, fileResult.FilePath ?? ""), out var trackedFile))
                {
                    var isMissing = fileResult.FileMissing;

                    // Context-scoped write (§7/AGENTS.md "Feature-context scoping"): persist onto this
                    // context's own WorkspaceFileContextState row, get-or-create. Only mirror onto the shared
                    // WorkspaceFile.IsMissingOnDisk when this context is the special Workspace - a Feature's
                    // file-missing check must never overwrite the Workspace's own flag (or another Feature's).
                    if (!fileStates.TryGetValue(trackedFile.FileId, out var state))
                    {
                        state = new WorkspaceFileContextState
                        {
                            WorkspaceFeatureContextId = contextId.Value,
                            FileId = trackedFile.FileId
                        };
                        dbContext.WorkspaceFileContextStates.Add(state);
                        fileStates[trackedFile.FileId] = state;
                    }
                    var wasMissingForContext = state.IsMissingOnDisk == true;
                    state.IsMissingOnDisk = isMissing ? true : null;
                    state.LastCheckedAt = DateTime.UtcNow;
                    if (wasMissingForContext != isMissing)
                        missingFlagChanged = true;

                    if (contextInfo.IsSpecialWorkspace)
                        trackedFile.IsMissingOnDisk = isMissing ? true : null;

                    // Keep the in-memory (detached) config's overlay consistent with what was just persisted,
                    // so the counters computed below from `configs` reflect this context's own answer rather
                    // than the shared row - mirrors the same overlay applied at the top of every other method
                    // in this file via ApplyMissingFlagOverlay/GetMissingFlagsByFileIdAsync.
                    foreach (var relatedCfg in configs.Where(c => c.File?.FileId == trackedFile.FileId))
                        relatedCfg.File!.IsMissingOnDisk = state.IsMissingOnDisk;
                }

                if (fileResult.FileMissing)
                {
                    // Nothing in a file that is not there is "not checked": drop what was noted for it before the Worker answered.
                    var missingPath = fileResult.FilePath ?? "";
                    foreach (var dropped in newStatuses.Where(s => s.RepositoryId == repoId && s.FilePath == missingPath && s.NotCheckedReason != null).ToList())
                    {
                        newStatuses.Remove(dropped);
                        if (!newStatuses.Any(s => s.RepositoryId == repoId && s.TokenName == dropped.TokenName))
                        {
                            if (repoOutOfDateTokens.TryGetValue(repoId, out var remaining))
                                remaining.Remove(dropped.TokenName);
                            if (seenStaleTokens.TryGetValue(repoId, out var seenTokens))
                                seenTokens.Remove(dropped.TokenName);
                        }
                    }

                    continue;
                }

                // The Worker did not read the file, so none of its tokens is known to be up to date.
                if (!string.IsNullOrWhiteSpace(fileResult.ErrorMessage))
                {
                    foreach (var cfg in configs.Where(c => c.File is { Repository: not null } f && f.RepositoryId == repoId && f.FilePath == fileResult.FilePath))
                    {
                        foreach (var token in ExtractTokens(cfg.VersionPattern).Where(t => !absentNames.Contains(t.RepositoryName)))
                            AddNotChecked(cfg.File!, token.TokenKey, fileResult.ErrorMessage);
                    }

                    continue;
                }

                if (fileResult.OutOfDateLines is not { Count: > 0 })
                    continue;

                if (!seenStaleTokens.TryGetValue(repoId, out var seen))
                    seenStaleTokens[repoId] = seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (!repoOutOfDateTokens.TryGetValue(repoId, out var staleTokens))
                    repoOutOfDateTokens[repoId] = staleTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var line in fileResult.OutOfDateLines)
                {
                    if (string.IsNullOrWhiteSpace(line.TokenName)) continue;
                    if (!seen.Add(line.TokenName)) continue;

                    staleTokens.Add(line.TokenName);
                    newStatuses.Add(new WorkspaceFileLineStatus
                    {
                        WorkspaceId = workspaceId,
                        WorkspaceFeatureContextId = contextId.Value,
                        RepositoryId = repoId,
                        FilePath = fileResult.FilePath ?? "",
                        FileName = fileResult.FileName ?? "",
                        TokenName = line.TokenName,
                        CurrentValue = line.CurrentValue,
                        ExpectedValue = line.ExpectedValue
                    });
                }
            }

            if (!await StoreCheckAsync(
                    workspaceId, contextId, contextInfo.IsSpecialWorkspace, configs, nameToRepoId, repoOutOfDateTokens, newStatuses, cancellationToken))
                return;

            if (missingFlagChanged && capabilities.UsesDependencyGraph && !deferDependencyRecompute)
                await workspaceProjectRepository.RecomputeAndPersistRepositoryDependencyStatsAsync(workspaceId, contextId.Value, cancellationToken);

            await BroadcastCheckedAsync(workspaceId, contextId, contextInfo.IsSpecialWorkspace, deferDependencyRecompute, cancellationToken);
            logger.LogDebug("CheckAndPersist completed for workspace {WorkspaceId} context {ContextId} in {ElapsedMs}ms", workspaceId, contextId.Value, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error checking file version status for workspace {WorkspaceId}", workspaceId);
        }
    }

    /// <summary>
    /// Tells the pages the file badges changed. Not sent when the caller deferred the dependency recompute: that
    /// caller is in the middle of a recompute and broadcasts once it is whole, so no page reloads with new file
    /// badges next to old dependency badges.
    /// </summary>
    private async Task BroadcastCheckedAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        bool isSpecialWorkspace,
        bool deferDependencyRecompute,
        CancellationToken cancellationToken)
    {
        if (deferDependencyRecompute)
            return;

        await hubContext.Clients.All.SendAsync("ContextSynced", workspaceId, contextId.Value, cancellationToken);
        if (isSpecialWorkspace)
            await hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);
    }

    /// <summary>
    /// Detects virtual/generated NuGet package dependencies from configured .csproj version files: for every
    /// configured file whose path is a .csproj, asks the worker to resolve which PackageReference (Include name)
    /// each version-pattern line refers to (via the real .csproj's XML-based PackageReference parsing, not
    /// line-based text matching), resolves the producer repository from the pattern's repo-name token, and syncs
    /// the resulting generated <see cref="WorkspaceProject"/>/<see cref="ProjectDependency"/> rows.
    /// Returns true if the worker call succeeded (regardless of whether any generated dependency changed).
    /// Returns false without touching anything for a workspace that does not
    /// <see cref="WorkspaceCapabilities.UsesGeneratedPackagesFromVersionFiles"/>: a configured version file is
    /// then plain file versioning and never becomes a synthetic package or a dependency edge.
    /// </summary>
    public async Task<bool> SyncGeneratedPackageDependenciesAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        CancellationToken cancellationToken = default)
    {
        if (!workerBridge.IsWorkerConnected) return false;

        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null) return false;

        var capabilities = await capabilitiesResolver.GetAsync(workspaceId, cancellationToken);
        if (!capabilities.UsesGeneratedPackagesFromVersionFiles) return false;

        var configs = await GetMemberConfigsAsync(workspaceId, contextId, cancellationToken);
        var missingFlags = await GetMissingFlagsByFileIdAsync(workspaceId, contextId, cancellationToken);
        ApplyMissingFlagOverlay(configs, missingFlags);
        var csprojConfigs = configs
            .Where(c => c.File?.Repository != null
                && c.File.IsMissingOnDisk != true
                && c.File.FilePath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(c.VersionPattern))
            .ToList();

        if (csprojConfigs.Count == 0)
        {
            // The repository scopes this to the calling context: a Feature that does not have the version file
            // only drops its own edges, never the Workspace's generated packages.
            await workspaceProjectRepository.SyncGeneratedPackageDependenciesAsync(workspaceId, contextId.Value, [], cancellationToken);
            return true;
        }

        var nameToRepoId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in workspace.Repositories)
        {
            if (link.Repository != null && !string.IsNullOrEmpty(link.Repository.RepositoryName))
            {
                var name = link.Repository.RepositoryName.Trim();
                if (!nameToRepoId.ContainsKey(name))
                    nameToRepoId[name] = link.RepositoryId;
            }
        }

        var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        var workspaceRoot = workerArgs.WorkspaceRoot;
        var workspaceFolderName = workerArgs.WorkspaceFolderName;
        var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;

        var requestItems = csprojConfigs
            .Select(cfg => new
            {
                repositoryName = cfg.File!.Repository!.RepositoryName,
                filePath = cfg.File.FilePath,
                pattern = cfg.VersionPattern
            })
            .ToList();

        try
        {
            var resp = await workerBridge.SendCommandAsync(WorkerHubMethods.ResolveGeneratedPackageReferences, new
            {
                workspaceName = workspaceFolderName,
                workspaceRoot,
                workspaceRepositoryName,
                files = requestItems
            }, cancellationToken);

            if (!resp.Success || resp.Data == null)
            {
                logger.LogWarning("ResolveGeneratedPackageReferences failed for workspace {WorkspaceId}: {Error}", workspaceId, resp.Error);
                return false;
            }

            var result = WorkerResponseJson.DeserializeWorkerResponse<ResolveGeneratedPackageReferencesWorkerResponse>(resp.Data);
            if (result?.Files == null)
                return false;

            var resolved = new List<GeneratedPackageDependencyInfo>();
            foreach (var fileResult in result.Files)
            {
                if (fileResult.Packages is not { Count: > 0 }) continue;

                var matchingCfg = csprojConfigs.FirstOrDefault(cfg =>
                    string.Equals(cfg.File!.Repository!.RepositoryName, fileResult.RepositoryName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(cfg.File.FilePath, fileResult.FilePath, StringComparison.OrdinalIgnoreCase));
                if (matchingCfg == null) continue;

                var consumerRepositoryId = matchingCfg.File!.RepositoryId;
                foreach (var pkg in fileResult.Packages)
                {
                    if (string.IsNullOrWhiteSpace(pkg.RepoNameToken) || string.IsNullOrWhiteSpace(pkg.PackageName)) continue;
                    if (!nameToRepoId.TryGetValue(pkg.RepoNameToken.Trim(), out var producerRepositoryId)) continue;

                    resolved.Add(new GeneratedPackageDependencyInfo(
                        consumerRepositoryId,
                        matchingCfg.File.FilePath,
                        producerRepositoryId,
                        pkg.PackageName,
                        string.IsNullOrWhiteSpace(pkg.Version) ? null : pkg.Version.Trim()));
                }
            }

            await workspaceProjectRepository.SyncGeneratedPackageDependenciesAsync(workspaceId, contextId.Value, resolved, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error syncing generated package dependencies for workspace {WorkspaceId}", workspaceId);
            return false;
        }
    }

    private sealed class ResolveGeneratedPackageReferencesWorkerResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("files")]
        public List<ResolveGeneratedPackageReferencesWorkerFileResult>? Files { get; set; }
    }

    private sealed class ResolveGeneratedPackageReferencesWorkerFileResult
    {
        [System.Text.Json.Serialization.JsonPropertyName("repositoryName")] public string? RepositoryName { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("filePath")] public string? FilePath { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("packages")] public List<ResolveGeneratedPackageReferencesWorkerPackageEntry>? Packages { get; set; }
    }

    private sealed class ResolveGeneratedPackageReferencesWorkerPackageEntry
    {
        [System.Text.Json.Serialization.JsonPropertyName("repoNameToken")] public string? RepoNameToken { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("packageName")] public string? PackageName { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("version")] public string? Version { get; set; }
    }

    /// <summary>
    /// Stores the result of a check: the line rows of the context in place of its earlier ones, its counters, and what the
    /// caller changed. Line rows name their context without a foreign key, so whether the context is still there is read in
    /// the same transaction: a Feature removed while the check ran gets no rows. Returns false then.
    /// </summary>
    private async Task<bool> StoreCheckAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        bool isSpecialWorkspace,
        IReadOnlyList<WorkspaceFileVersionConfig> configs,
        Dictionary<string, int> nameToRepoId,
        Dictionary<int, HashSet<string>> repoOutOfDateTokens,
        IReadOnlyList<WorkspaceFileLineStatus> newStatuses,
        CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        if (!await dbContext.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == contextId.Value, cancellationToken))
        {
            // Nothing of this check may reach a later save of the same scope.
            dbContext.ChangeTracker.Clear();
            logger.LogInformation(
                "File version check not stored: its Feature was removed meanwhile. WorkspaceId={WorkspaceId} ContextId={ContextId}", workspaceId, contextId.Value);
            return false;
        }

        await dbContext.WorkspaceFileLineStatuses
            .Where(s => s.WorkspaceId == workspaceId && s.WorkspaceFeatureContextId == contextId.Value)
            .ExecuteDeleteAsync(cancellationToken);
        dbContext.WorkspaceFileLineStatuses.AddRange(newStatuses);
        await ApplyFileConfigLinkCountersAsync(
            workspaceId, contextId, isSpecialWorkspace, configs, nameToRepoId, repoOutOfDateTokens, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task ApplyFileConfigLinkCountersAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        bool isSpecialWorkspace,
        IReadOnlyList<WorkspaceFileVersionConfig> configs,
        Dictionary<string, int> nameToRepoId,
        Dictionary<int, HashSet<string>> repoOutOfDateTokens,
        CancellationToken cancellationToken)
    {
        var totalConfigRepos = BuildTotalFileConfigReposByDependentRepo(configs, nameToRepoId);
        var selfReferencingRepoIds = BuildSelfReferencingRepoIds(configs, nameToRepoId);

        // Read in the transaction of the caller: a repository that left the Feature while the check ran gets no row.
        var members = await FeatureMembership.Members(dbContext, contextId).AsTracking().ToListAsync(cancellationToken);

        foreach (var link in members)
        {
            var outOfDate = repoOutOfDateTokens.TryGetValue(link.RepositoryId, out var tokens) && tokens.Count > 0
                ? tokens.Count
                : (int?)null;
            var totalConfig = totalConfigRepos.TryGetValue(link.RepositoryId, out var total) && total.Count > 0
                ? total.Count
                : (int?)null;
            var hasSelf = selfReferencingRepoIds.Contains(link.RepositoryId) ? true : (bool?)null;

            if (isSpecialWorkspace)
            {
                link.OutOfDateFileRepos = outOfDate;
                link.OutOfDateFileLines = null;
                link.TotalFileLines = null;
                link.TotalFileConfigRepos = totalConfig;
                link.HasSelfFileVersionToken = hasSelf;
            }

            var state = await dbContext.WorkspaceRepositoryContextStates
                .FirstOrDefaultAsync(
                    s => s.WorkspaceFeatureContextId == contextId.Value && s.WorkspaceRepositoryId == link.WorkspaceRepositoryId,
                    cancellationToken);
            if (state is null)
            {
                state = new WorkspaceRepositoryContextState
                {
                    WorkspaceFeatureContextId = contextId.Value,
                    WorkspaceRepositoryId = link.WorkspaceRepositoryId
                };
                dbContext.WorkspaceRepositoryContextStates.Add(state);
            }

            state.OutOfDateFileRepos = outOfDate;
            state.OutOfDateFileLines = null;
            state.TotalFileLines = null;
            state.TotalFileConfigRepos = totalConfig;
            state.HasSelfFileVersionToken = hasSelf;
        }

        // The state rows were read in the transaction of the caller, which holds the write lock: nobody stored one meanwhile.
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static Dictionary<int, HashSet<string>> BuildTotalFileConfigReposByDependentRepo(
        IEnumerable<WorkspaceFileVersionConfig> configs,
        IReadOnlyDictionary<string, int> nameToRepoId)
    {
        var result = new Dictionary<int, HashSet<string>>();
        foreach (var cfg in configs)
        {
            if (cfg.File?.IsMissingOnDisk == true) continue;
            var dependentRepoId = cfg.File!.RepositoryId;
            foreach (var token in ExtractTokens(cfg.VersionPattern))
            {
                if (!nameToRepoId.TryGetValue(token.RepositoryName, out var referencedRepoId)) continue;
                if (referencedRepoId == dependentRepoId) continue;
                if (!result.TryGetValue(dependentRepoId, out var set))
                    result[dependentRepoId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // Deduplicate by repository name, not full token key (branch/commit are the same edge).
                set.Add(token.RepositoryName);
            }
        }

        return result;
    }

    /// <summary>Returns the set of RepositoryIds whose own file-config version pattern(s) include a token referencing that same repo (self-stamping).</summary>
    private static HashSet<int> BuildSelfReferencingRepoIds(
        IEnumerable<WorkspaceFileVersionConfig> configs,
        IReadOnlyDictionary<string, int> nameToRepoId)
    {
        var result = new HashSet<int>();
        foreach (var cfg in configs)
        {
            if (cfg.File?.IsMissingOnDisk == true) continue;
            var dependentRepoId = cfg.File!.RepositoryId;
            foreach (var token in ExtractTokens(cfg.VersionPattern))
            {
                if (nameToRepoId.TryGetValue(token.RepositoryName, out var referencedRepoId) && referencedRepoId == dependentRepoId)
                    result.Add(dependentRepoId);
            }
        }
        return result;
    }

    /// <summary>Returns out-of-date file-config token rows for the workspace scoped to <paramref name="contextId"/>, grouped by dependent RepositoryId. <see cref="WorkspaceFileLineStatus"/> rows carry their own <c>WorkspaceFeatureContextId</c> (unlike <see cref="WorkspaceFile.IsMissingOnDisk"/>), so this is a plain filter rather than a context-state overlay.</summary>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<(string FileName, string TokenName, string CurrentValue, string ExpectedValue, string? NotCheckedReason)>>> GetMismatchedFileVersionLinesByRepoAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.WorkspaceFileLineStatuses
            .AsNoTracking()
            .Where(s => s.WorkspaceId == workspaceId && s.WorkspaceFeatureContextId == contextId.Value && s.TokenName != "")
            .ToListAsync(cancellationToken);
        return rows
            .GroupBy(s => s.RepositoryId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<(string, string, string, string, string?)>)g
                    .Select(s => (s.FileName, s.TokenName, s.CurrentValue ?? "", s.ExpectedValue ?? "", s.NotCheckedReason))
                    .ToList());
    }

    /// <summary>Out-of-date file-config token rows for a single repository scoped to <paramref name="contextId"/> (badge tooltip).</summary>
    public async Task<IReadOnlyList<(string FileName, string TokenName, string CurrentValue, string ExpectedValue, string? NotCheckedReason)>> GetMismatchedFileVersionLinesForRepoAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.WorkspaceFileLineStatuses
            .AsNoTracking()
            .Where(s => s.WorkspaceId == workspaceId && s.WorkspaceFeatureContextId == contextId.Value && s.RepositoryId == repositoryId && s.TokenName != "")
            .ToListAsync(cancellationToken);
        return rows
            .Select(s => (s.FileName, s.TokenName, s.CurrentValue ?? "", s.ExpectedValue ?? "", s.NotCheckedReason))
            .ToList();
    }

    /// <summary>Returns out-of-date file line statuses for the workspace scoped to <paramref name="contextId"/>, grouped by RepositoryId.</summary>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<WorkspaceFileLineStatus>>> GetFileLineStatusByWorkspaceAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.WorkspaceFileLineStatuses
            .AsNoTracking()
            .Where(s => s.WorkspaceId == workspaceId && s.WorkspaceFeatureContextId == contextId.Value)
            .ToListAsync(cancellationToken);
        return rows
            .GroupBy(s => s.RepositoryId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<WorkspaceFileLineStatus>)g.ToList());
    }

    /// <summary>Out-of-date file line statuses for a single repository scoped to <paramref name="contextId"/>.</summary>
    public async Task<IReadOnlyList<WorkspaceFileLineStatus>> GetFileLineStatusForRepoAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        CancellationToken cancellationToken = default)
    {
        return await dbContext.WorkspaceFileLineStatuses
            .AsNoTracking()
            .Where(s => s.WorkspaceId == workspaceId && s.WorkspaceFeatureContextId == contextId.Value && s.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Returns per-repo (FileName, TokenName, Version) triples for the OK badge tooltip.
    /// Each entry represents a tracked token in a version file whose expected value equals the current workspace GitVersion.
    /// Only repos present in <paramref name="repoVersionMap"/> contribute entries, and none at all when the
    /// workspace does not use repository versioning (a stale persisted GitVersion is not applicable then).
    /// </summary>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<(string FileName, string TokenName, string Version)>>> GetAllFileVersionLinesByRepoAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        IReadOnlyDictionary<string, string> repoVersionMap,
        CancellationToken cancellationToken = default)
    {
        if (!(await capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).UsesRepositoryVersioning)
            return new Dictionary<int, IReadOnlyList<(string, string, string)>>();

        var configs = await versionConfigRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken);
        ApplyMissingFlagOverlay(configs, await GetMissingFlagsByFileIdAsync(workspaceId, contextId, cancellationToken));
        var result = new Dictionary<int, List<(string FileName, string TokenName, string Version)>>();

        foreach (var cfg in configs)
        {
            if (cfg.File?.Repository == null || cfg.File.IsMissingOnDisk == true) continue;
            var repoId = cfg.File.RepositoryId;
            var fileName = cfg.File.FileName;
            var tokens = ExtractTokens(cfg.VersionPattern);

            foreach (var token in tokens)
            {
                if (token.Kind != FileVersionTokenKind.GitVersion) continue;
                if (!repoVersionMap.TryGetValue(token.RepositoryName, out var ver) || string.IsNullOrEmpty(ver)) continue;
                if (!result.TryGetValue(repoId, out var list))
                    result[repoId] = list = [];
                if (!list.Any(e => string.Equals(e.FileName, fileName, StringComparison.OrdinalIgnoreCase)
                                   && string.Equals(e.TokenName, token.TokenKey, StringComparison.OrdinalIgnoreCase)))
                    list.Add((fileName, token.TokenKey, ver));
            }
        }

        return result.ToDictionary(kvp => kvp.Key, kvp => (IReadOnlyList<(string, string, string)>)kvp.Value);
    }

    /// <summary>OK-badge file version lines for a single repository. Empty when the workspace does not use repository versioning.</summary>
    public async Task<IReadOnlyList<(string FileName, string TokenName, string Version)>> GetAllFileVersionLinesForRepoAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        int repositoryId,
        IReadOnlyDictionary<string, string> repoVersionMap,
        CancellationToken cancellationToken = default)
    {
        if (!(await capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).UsesRepositoryVersioning)
            return [];

        var configs = await versionConfigRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken);
        ApplyMissingFlagOverlay(configs, await GetMissingFlagsByFileIdAsync(workspaceId, contextId, cancellationToken));
        var list = new List<(string FileName, string TokenName, string Version)>();

        foreach (var cfg in configs)
        {
            if (cfg.File?.Repository == null || cfg.File.IsMissingOnDisk == true) continue;
            if (cfg.File.RepositoryId != repositoryId) continue;
            var fileName = cfg.File.FileName;
            var tokens = ExtractTokens(cfg.VersionPattern);

            foreach (var token in tokens)
            {
                if (token.Kind != FileVersionTokenKind.GitVersion) continue;
                if (!repoVersionMap.TryGetValue(token.RepositoryName, out var ver) || string.IsNullOrEmpty(ver)) continue;
                if (!list.Any(e => string.Equals(e.FileName, fileName, StringComparison.OrdinalIgnoreCase)
                                   && string.Equals(e.TokenName, token.TokenKey, StringComparison.OrdinalIgnoreCase)))
                    list.Add((fileName, token.TokenKey, ver));
            }
        }

        return list;
    }

    /// <summary>
    /// Checks which pattern lines from <paramref name="pattern"/> cannot be matched in the actual file on disk.
    /// Used by the version config dialog to highlight pattern lines that no longer exist in the file.
    /// Returns token names (repo names) whose pattern line was not found. Returns empty if the worker is
    /// not connected, the file is missing, or the call fails.
    /// </summary>
    public async Task<IReadOnlyList<string>> ValidatePatternAgainstFileAsync(
        int workspaceId,
        WorkspaceFeatureContextId contextId,
        string? repositoryName,
        string? filePath,
        string? pattern,
        CancellationToken cancellationToken = default)
    {
        if (!workerBridge.IsWorkerConnected) return [];
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(repositoryName) || string.IsNullOrWhiteSpace(filePath))
            return [];

        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null) return [];

        if (await FeatureMembership.RefusalByNameAsync(dbContext, contextId, repositoryName, cancellationToken) is { } refusal)
        {
            logger.LogWarning("Version pattern not validated: {Reason}", refusal.Message);
            return [];
        }

        try
        {
            var workerArgs = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            var workspaceRoot = workerArgs.WorkspaceRoot;
            var workspaceFolderName = workerArgs.WorkspaceFolderName;
            var workspaceRepositoryName = workerArgs.WorkspaceRepositoryName;
            var resp = await workerBridge.SendCommandAsync("CheckFileVersions", new
            {
                workspaceName = workspaceFolderName,
                workspaceRoot,
                workspaceRepositoryName,
                files = new[]
                {
                    new
                    {
                        repositoryName,
                        filePath,
                        pattern,
                        expectedValues = new Dictionary<string, string>()
                    }
                }
            }, cancellationToken);

            if (!resp.Success || resp.Data == null) return [];

            var result = WorkerResponseJson.DeserializeWorkerResponse<CheckFileVersionsWorkerResponse>(resp.Data);
            var fileResult = result?.Files?.FirstOrDefault();
            if (fileResult == null || fileResult.FileMissing) return [];

            return (IReadOnlyList<string>)(fileResult.NotMatchedTokens ?? []);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "ValidatePatternAgainstFile failed for {FilePath}", filePath);
            return [];
        }
    }

    private sealed class CheckFileVersionsWorkerResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("files")]
        public List<CheckFileVersionsWorkerFileResult>? Files { get; set; }
    }

    private sealed class CheckFileVersionsWorkerFileResult
    {
        [System.Text.Json.Serialization.JsonPropertyName("repositoryName")] public string? RepositoryName { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("filePath")] public string? FilePath { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("fileName")] public string? FileName { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("totalMatchedLines")] public int TotalMatchedLines { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("expectedTokenCount")] public int ExpectedTokenCount { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("fileMissing")] public bool FileMissing { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("errorMessage")] public string? ErrorMessage { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("outOfDateLines")] public List<CheckFileVersionsWorkerOutOfDateLine>? OutOfDateLines { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("notMatchedTokens")] public List<string>? NotMatchedTokens { get; set; }
    }

    private sealed class CheckFileVersionsWorkerOutOfDateLine
    {
        [System.Text.Json.Serialization.JsonPropertyName("tokenName")] public string? TokenName { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("currentValue")] public string? CurrentValue { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("expectedValue")] public string? ExpectedValue { get; set; }
    }
}
