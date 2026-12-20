using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Hubs;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Policy;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using GrayMoon.Common.Manifest;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.WorkspaceManifest;

/// <summary>How far <c>graymoon.local.json</c> can be trusted.</summary>
public enum WorkspaceLocalSettingsState
{
    /// <summary>The Workspace has no Workspace repository: there is no local file, the database keeps its state as before.</summary>
    NoWorkspaceRepository,

    /// <summary>No file: nothing is overridden on this computer.</summary>
    Missing,

    Valid,

    /// <summary>The Worker could not read the file.</summary>
    Unreadable,

    /// <summary>The file is not valid version 1 settings.</summary>
    Invalid,

    /// <summary>Git tracks the file, so it is no longer personal.</summary>
    Tracked,
}

/// <summary>One read of <c>graymoon.local.json</c>.</summary>
/// <param name="Manifest">The settings; empty unless <see cref="IsTrusted"/>.</param>
/// <param name="Sha256">The hash of the bytes read, for a compare-and-swap write; null when there is no file.</param>
public sealed record WorkspaceLocalSettingsRead(
    WorkspaceLocalSettingsState State,
    WorkspaceLocalManifest Manifest,
    string? Sha256,
    string? Error)
{
    /// <summary>The overrides can be applied: the file is valid, absent, or there is no Workspace repository.</summary>
    public bool IsTrusted => State is WorkspaceLocalSettingsState.Valid or WorkspaceLocalSettingsState.Missing or WorkspaceLocalSettingsState.NoWorkspaceRepository;

    public bool HasWorkspaceRepository => State != WorkspaceLocalSettingsState.NoWorkspaceRepository;

    /// <summary>The overrides to apply, or null when the file cannot be trusted (callers then fail closed).</summary>
    public WorkspaceLocalManifest? Trusted => IsTrusted ? Manifest : null;
}

/// <summary>What a reconcile of the database projection with the file did.</summary>
/// <param name="Changed">At least one effective read only state or the default changed.</param>
/// <param name="Problem">What keeps the file from being in effect as written, or null.</param>
public sealed record WorkspaceLocalReconcileResult(bool Changed, string? Problem);

/// <summary>
/// This computer's settings of a Workspace: <c>graymoon.local.json</c> in the root of the special Workspace's Workspace
/// repository checkout. Every context uses that one file, also when a shared operation targets a Feature, and it is never
/// copied into a Feature worktree. Writes are serialized per Workspace, made with the Worker's compare and swap (a file
/// changed meanwhile, by another GrayMoon or by hand, is read again and the change applied to it, at most
/// <see cref="MaxAttempts"/> times), and only after the Worker has confirmed Git ignores the file. A file that cannot be
/// read is never overwritten. The database holds a projection of the read only overrides (<c>LocalIsReference</c>,
/// <c>LocalReferenceDefault</c>), brought in step by <see cref="ReconcileAsync"/>; the file is the source of truth.
/// </summary>
public sealed class WorkspaceLocalSettings(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkerBridge workerBridge,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    ReferenceActivationChecker activationChecker,
    IHubContext<WorkspaceSyncHub> hubContext,
    ILogger<WorkspaceLocalSettings> logger)
{
    public const int MaxAttempts = 3;

    public const string NoWorkspaceRepositoryMessage =
        "Settings for this computer are stored next to graymoon.json and need a Workspace repository.";

    public static string TrackedMessage =>
        $"{WorkspaceLocalManifestFile.FileName} is tracked by Git, so it would be shared. Nothing was written. Run \"git rm --cached {WorkspaceLocalManifestFile.FileName}\" in the Workspace repository and commit, then try again.";

    private static readonly ConcurrentDictionary<int, SemaphoreSlim> Gates = new();

    /// <summary>The args of the special Workspace context: the one place the file lives.</summary>
    private async Task<WorkerWorkspaceArgs> CanonicalArgsAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var contextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        return await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
    }

    /// <summary>
    /// Reads the file. With <paramref name="checkGit"/> the Worker also says whether Git tracks it; a tracked file is not
    /// trusted. Never throws except for cancellation.
    /// </summary>
    public async Task<WorkspaceLocalSettingsRead> ReadAsync(int workspaceId, bool checkGit = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var args = await CanonicalArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return new(WorkspaceLocalSettingsState.NoWorkspaceRepository, WorkspaceLocalManifest.Empty, null, null);

            if (checkGit)
            {
                var git = await PrepareAsync(args, addExclude: false, cancellationToken);
                if (git.Error is not null)
                    return new(WorkspaceLocalSettingsState.Unreadable, WorkspaceLocalManifest.Empty, null, git.Error);
                if (git.Tracked)
                    return new(WorkspaceLocalSettingsState.Tracked, WorkspaceLocalManifest.Empty, null, TrackedMessage);
            }

            return await ReadFileAsync(args, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reading {File} failed. WorkspaceId={WorkspaceId}", WorkspaceLocalManifestFile.FileName, workspaceId);
            return new(WorkspaceLocalSettingsState.Unreadable, WorkspaceLocalManifest.Empty, null, ex.Message);
        }
    }

    private async Task<WorkspaceLocalSettingsRead> ReadFileAsync(WorkerWorkspaceArgs args, CancellationToken cancellationToken)
    {
        var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, WorkspaceLocalManifestFile.FileName, cancellationToken);
        if (read.Error is not null)
            return new(WorkspaceLocalSettingsState.Unreadable, WorkspaceLocalManifest.Empty, null, $"Could not read {WorkspaceLocalManifestFile.FileName}: {read.Error}");
        if (!read.Found)
            return new(WorkspaceLocalSettingsState.Missing, WorkspaceLocalManifest.Empty, null, null);

        var content = read.Content ?? string.Empty;
        var sha = Hash(content);
        return WorkspaceLocalManifestFile.TryParse(content, out var manifest, out var error)
            ? new(WorkspaceLocalSettingsState.Valid, manifest, sha, null)
            : new(WorkspaceLocalSettingsState.Invalid, WorkspaceLocalManifest.Empty, sha, error);
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the file and writes the result when it differs. Refuses when there is no
    /// Workspace repository, the file cannot be read or parsed, Git tracks it, or it cannot be ignored. Does not touch the
    /// database: the caller reconciles. Never throws except for cancellation.
    /// </summary>
    public async Task<OperationResult> UpdateAsync(
        int workspaceId,
        Func<WorkspaceLocalManifest, WorkspaceLocalManifest> change,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var gate = Gates.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var args = await CanonicalArgsAsync(workspaceId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return OperationResult.Fail(NoWorkspaceRepositoryMessage);

            // Ignored before the first byte is written; a tracked file is a leak the user fixes, never GrayMoon.
            var git = await PrepareAsync(args, addExclude: true, cancellationToken);
            if (git.Error is not null)
                return OperationResult.Fail(git.Error);
            if (git.Tracked)
                return OperationResult.Fail(TrackedMessage);
            if (!git.Ignored)
                return OperationResult.Fail($"{WorkspaceLocalManifestFile.FileName} is not ignored by Git, so nothing was written.");

            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = await ReadFileAsync(args, cancellationToken);
                if (current.State is WorkspaceLocalSettingsState.Unreadable or WorkspaceLocalSettingsState.Invalid)
                    return OperationResult.Fail($"{current.Error} Nothing was written; fix the file by hand.");

                var updated = change(current.Manifest);
                if (current.State == WorkspaceLocalSettingsState.Missing && updated.IsEmpty)
                    return OperationResult.Ok();

                var content = WorkspaceLocalManifestFile.Serialize(updated);
                if (current.Sha256 is not null && string.Equals(Hash(content), current.Sha256, StringComparison.Ordinal))
                    return OperationResult.Ok();

                var write = await WorkspaceRepositoryFileAccess.WriteConditionalAsync(
                    workerBridge, args, WorkspaceLocalManifestFile.FileName, content, current.Sha256, cancellationToken);
                if (write.Error is not null)
                    return OperationResult.Fail($"Could not write {WorkspaceLocalManifestFile.FileName}: {write.Error}");
                if (!write.Conflict)
                    return OperationResult.Ok();

                logger.LogInformation(
                    "{File} changed while it was being written; reading it again. WorkspaceId={WorkspaceId} Attempt={Attempt}",
                    WorkspaceLocalManifestFile.FileName, workspaceId, attempt);
            }

            return OperationResult.Fail($"{WorkspaceLocalManifestFile.FileName} kept changing while GrayMoon wrote it. Nothing was written; try again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Writing {File} failed. WorkspaceId={WorkspaceId}", WorkspaceLocalManifestFile.FileName, workspaceId);
            return OperationResult.Fail(ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Brings the database projection of the read only overrides in step with the file. A file that cannot be trusted
    /// leaves the last projection as it was and records the problem. A repository the file makes read only that is
    /// writable now goes through the activation check first when <paramref name="verifyActivation"/> is set (a change
    /// GrayMoon did not check itself: an edit by hand, a reset); one that is blocked, or cannot be checked, stays writable
    /// and is reported as pending, so work that is only on this machine is never stranded. Never throws except for
    /// cancellation; a failure is returned as the problem.
    /// </summary>
    public async Task<WorkspaceLocalReconcileResult> ReconcileAsync(
        int workspaceId,
        bool verifyActivation = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var read = await ReadAsync(workspaceId, checkGit: true, cancellationToken);
            // Without the Worker nothing is known about the file: the last projection and problem stay as they were.
            if (read.State == WorkspaceLocalSettingsState.Unreadable && !workerBridge.IsWorkerConnected)
                return new(false, null);

            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken);
            if (workspace is null)
                return new(false, null);

            var links = await db.WorkspaceRepositories
                .Include(link => link.Repository)
                .Where(link => link.WorkspaceId == workspaceId && link.Role == WorkspaceRepositoryRole.Source)
                .ToListAsync(cancellationToken);

            if (!read.IsTrusted)
            {
                var problem = read.Error ?? $"{WorkspaceLocalManifestFile.FileName} cannot be used.";
                if (!string.Equals(workspace.LocalSettingsProblem, problem, StringComparison.Ordinal))
                {
                    workspace.LocalSettingsProblem = problem;
                    await db.SaveChangesAsync(cancellationToken);
                    await NotifyAsync(workspaceId, cancellationToken);
                }

                return new(false, problem);
            }

            var local = read.Manifest;
            var proposed = links.ToDictionary(
                link => link.WorkspaceRepositoryId,
                link => local.Repository(link.Repository?.CloneUrl ?? string.Empty)?.Reference);

            var pending = new List<string>();
            var becoming = links
                .Where(link => !link.IsReference && WorkspaceReferenceProjection.Effective(link.SharedIsReference, proposed[link.WorkspaceRepositoryId]))
                .ToList();
            if (verifyActivation && becoming.Count > 0)
            {
                var blockedIds = new HashSet<int>();
                if (!workerBridge.IsWorkerConnected)
                {
                    blockedIds.UnionWith(becoming.Select(link => link.RepositoryId));
                    pending.Add($"{Names(becoming)} will be read only once the Worker is connected and has checked {(becoming.Count == 1 ? "it" : "them")}.");
                }
                else
                {
                    var report = await activationChecker.CheckAsync(workspaceId, [.. becoming.Select(link => link.RepositoryId)], cancellationToken);
                    foreach (var block in report.Blocks)
                    {
                        if (blockedIds.Add(block.RepositoryId))
                            pending.Add(block.Message);
                    }
                }

                // A blocked repository keeps its current (writable) state until its checkouts are safe.
                foreach (var link in becoming.Where(link => blockedIds.Contains(link.RepositoryId)))
                    proposed[link.WorkspaceRepositoryId] = link.LocalIsReference;
            }

            var changed = false;
            foreach (var link in links)
            {
                var before = (link.IsReference, link.LocalIsReference);
                WorkspaceReferenceProjection.SetLocal(link, proposed[link.WorkspaceRepositoryId]);
                changed |= before != (link.IsReference, link.LocalIsReference);
            }

            var defaultBefore = (workspace.ReferenceDefault, workspace.LocalReferenceDefault);
            WorkspaceReferenceProjection.SetLocalDefault(workspace, read.HasWorkspaceRepository ? local.ReferenceDefault : null);
            changed |= defaultBefore != (workspace.ReferenceDefault, workspace.LocalReferenceDefault);

            var pendingProblem = pending.Count == 0
                ? null
                : $"Read only on this computer is pending: {string.Join(" ", pending)}";
            var problemChanged = !string.Equals(workspace.LocalSettingsProblem, pendingProblem, StringComparison.Ordinal);
            workspace.LocalSettingsProblem = pendingProblem;

            if (changed || problemChanged)
            {
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation(
                    "Persistence: reconciled this computer's read only settings. WorkspaceId={WorkspaceId} Changed={Changed} Pending={Pending}",
                    workspaceId, changed, pending.Count);
                await NotifyAsync(workspaceId, cancellationToken);
            }

            return new(changed, pendingProblem);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reconciling {File} failed. WorkspaceId={WorkspaceId}", WorkspaceLocalManifestFile.FileName, workspaceId);
            return new(false, ex.Message);
        }
    }

    /// <summary>
    /// Applies this computer's default for new repositories to Sources that were just added: when it differs from the
    /// shared default, each gets a local override, written to the file and then reconciled (with the activation check).
    /// Returns a problem to show, or null.
    /// </summary>
    public async Task<string?> AdoptNewSourcesAsync(int workspaceId, IReadOnlyCollection<int> repositoryIds, CancellationToken cancellationToken = default)
    {
        if (repositoryIds.Count == 0)
            return null;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.WorkspaceId == workspaceId, cancellationToken);
        if (workspace?.LocalReferenceDefault is not { } localDefault || localDefault == workspace.SharedReferenceDefault)
            return null;

        var urls = await db.WorkspaceRepositories.AsNoTracking()
            .Where(link => link.WorkspaceId == workspaceId && link.Role == WorkspaceRepositoryRole.Source && repositoryIds.Contains(link.RepositoryId))
            .Select(link => link.Repository!.CloneUrl)
            .ToListAsync(cancellationToken);

        var write = await UpdateAsync(
            workspaceId,
            manifest => urls.Aggregate(manifest, (m, url) => m.Repository(url) is null ? m.WithRepository(url, localDefault, null) : m),
            cancellationToken);
        if (!write.Success)
            return $"This computer's default for new repositories was not applied: {write.Error}";

        return (await ReconcileAsync(workspaceId, verifyActivation: true, cancellationToken)).Problem;
    }

    private async Task<(bool Tracked, bool Ignored, string? Error)> PrepareAsync(WorkerWorkspaceArgs args, bool addExclude, CancellationToken cancellationToken)
    {
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.PrepareLocalSettingsFile,
            new
            {
                workspaceName = args.WorkspaceFolderName,
                workspaceRoot = args.WorkspaceRoot,
                workspaceRepositoryName = args.WorkspaceRepositoryName,
                repositoryName = args.WorkspaceRepositoryName,
                filePath = WorkspaceLocalManifestFile.FileName,
                addExclude,
            },
            cancellationToken);

        var data = response.Data is null ? null : WorkerResponseJson.DeserializeWorkerResponse<PrepareResponse>(response.Data);
        if (!response.Success || data is null)
            return (false, false, data?.ErrorMessage ?? response.Error ?? $"Could not check {WorkspaceLocalManifestFile.FileName} with Git.");
        if (!data.Success)
            return (false, false, data.ErrorMessage ?? $"Could not check {WorkspaceLocalManifestFile.FileName} with Git.");
        return (data.Tracked, data.Ignored, null);
    }

    private Task NotifyAsync(int workspaceId, CancellationToken cancellationToken) =>
        hubContext.Clients.All.SendAsync("WorkspaceSynced", workspaceId, cancellationToken);

    private static string Names(IReadOnlyList<WorkspaceRepositoryLink> links) =>
        string.Join(", ", links.Select(link => link.Repository?.RepositoryName ?? link.RepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    internal static string Hash(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private sealed class PrepareResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("success")]
        public bool Success { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("tracked")]
        public bool Tracked { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("ignored")]
        public bool Ignored { get; set; }
    }
}
