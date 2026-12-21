using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.AgentSkills;

public enum AgentSkillFileOutcome
{
    /// <summary>The file was created.</summary>
    Installed,

    /// <summary>GrayMoon's earlier version was replaced; nobody had changed it.</summary>
    Updated,

    /// <summary>Already current; nothing was written.</summary>
    Unchanged,

    /// <summary>A person changed GrayMoon's file; it was kept as it is.</summary>
    KeptChanged,

    /// <summary>A file GrayMoon did not install is at this path; it was kept and is not GrayMoon's.</summary>
    KeptUnowned,

    /// <summary>A person deleted GrayMoon's file; it was not put back.</summary>
    Deleted,

    /// <summary>The Worker could not write it.</summary>
    Failed,

    /// <summary>GrayMoon's file was removed (or was already gone): the skills were turned off, or this release no longer ships it.</summary>
    Removed,

    /// <summary>The Worker could not remove it; it stays recorded as GrayMoon's.</summary>
    RemoveFailed,
}

public sealed record AgentSkillFileResult(string Path, AgentSkillFileOutcome Outcome, string? Detail = null);

/// <summary>What an install or update did. <see cref="Skipped"/> is set when nothing was looked at, with the reason.</summary>
public sealed record AgentSkillsInstallReport(string? Skipped, string? Error, IReadOnlyList<AgentSkillFileResult> Files)
{
    public static AgentSkillsInstallReport Skip(string reason) => new(reason, null, []);

    public static AgentSkillsInstallReport Fail(string error) => new(null, error, []);

    /// <summary>One line per file a person should know about (kept, deleted or failed), for the Settings message.</summary>
    public IReadOnlyList<string> Notices() =>
        Files.Where(f => f.Outcome is AgentSkillFileOutcome.KeptChanged or AgentSkillFileOutcome.KeptUnowned
                             or AgentSkillFileOutcome.Deleted or AgentSkillFileOutcome.Failed or AgentSkillFileOutcome.RemoveFailed)
            .Select(f => f.Outcome switch
            {
                AgentSkillFileOutcome.KeptChanged => $"GrayMoon skill {f.Path} was changed in the repository; your version was kept.",
                AgentSkillFileOutcome.RemoveFailed => $"GrayMoon skill {f.Path} could not be removed: {f.Detail}",
                AgentSkillFileOutcome.KeptUnowned => $"{f.Path} already exists and is not GrayMoon's; it was kept.",
                AgentSkillFileOutcome.Deleted => $"GrayMoon skill {f.Path} was deleted; it was not put back.",
                _ => $"GrayMoon skill {f.Path} could not be written: {f.Detail}",
            })
            .Concat(Error is null ? [] : [Error])
            .ToList();
}

/// <summary>
/// Retires the copies of GrayMoon's skills that older releases wrote into the Workspace repository root checkout
/// (<c>.agents/skills</c>, <c>.claude/skills</c>, recorded in <see cref="AgentSkillsManifest.FilePath"/>). GrayMoon
/// Desktop now installs the skills once per user, so this service never writes a skill file. Through the Worker's
/// compare-and-swap it deletes a recorded file only while it still has the bytes GrayMoon wrote, and only for a folder
/// whose user-level replacement Desktop reports as installed and current on this computer (or when the switch is
/// turned off). A file a person changed is kept and reported. The manifest is written only when its entries change,
/// with bundle <see cref="AgentSkillBundle.Version"/>, so an older GrayMoon leaves the folder alone. Nothing is staged
/// or committed: the deletions show in Git Changes for the person to commit. Feature worktrees and other branches are
/// never touched; their copies leave with the branch that carries them.
/// </summary>
public sealed class WorkspaceAgentSkillsService(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkerBridge workerBridge,
    OperationCoordinator coordinator,
    ILogger<WorkspaceAgentSkillsService> logger)
{
    internal const string NewerBundleMessage = "The skills were installed by a newer GrayMoon; they were left as they are.";
    internal const string BusyMessage = "An operation is running in the Workspace; the skills are updated another time.";
    internal const string TagMessage = "The Workspace repository is checked out on a tag; no skill file was written.";

    /// <summary>
    /// Removes the legacy copies whose replacement is in <paramref name="replacedTargets"/> (Desktop target ids from
    /// <see cref="AgentIntegrationStateStore"/>), and the files of retired templates. Writes nothing when there is no
    /// manifest or nothing to remove, so a Workspace without legacy skills never shows a change.
    /// </summary>
    public async Task<AgentSkillsInstallReport> MigrateAsync(int workspaceId, IReadOnlySet<string> replacedTargets, CancellationToken cancellationToken = default)
    {
        try
        {
            var (args, skip) = await PrepareAsync(workspaceId, cancellationToken);
            if (skip is not null)
                return AgentSkillsInstallReport.Skip(skip);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, AgentSkillsManifest.FilePath, cancellationToken);
            if (read.Error is not null)
                return AgentSkillsInstallReport.Fail(read.Error);
            if (!read.Found)
                return new AgentSkillsInstallReport(null, null, []);
            var (manifest, parseError) = AgentSkillsManifest.Parse(read.Content);
            if (manifest is null)
                return AgentSkillsInstallReport.Fail(parseError!);
            if (manifest.Bundle > AgentSkillBundle.Version)
                return AgentSkillsInstallReport.Skip(NewerBundleMessage);

            var retired = AgentSkillBundle.RetiredTemplates.ToHashSet(StringComparer.Ordinal);
            var kept = new List<AgentSkillsManifestEntry>();
            var results = new List<AgentSkillFileResult>();
            foreach (var entry in manifest.Entries)
            {
                var replaced = AgentSkillBundle.FindProjection(entry.Projection) is { } projection && replacedTargets.Contains(projection.ReplacedBy);
                if (!replaced && !retired.Contains(entry.Template))
                {
                    // No verified replacement on this computer yet: the copy stays, as it is, for the clients reading it.
                    kept.Add(entry);
                    continue;
                }

                var removed = await RemoveRecordedAsync(args, entry, cancellationToken);
                if (removed.Outcome == AgentSkillFileOutcome.RemoveFailed)
                    kept.Add(entry);
                results.Add(removed);
            }

            if (results.Count == 0)
                return new AgentSkillsInstallReport(null, null, []);
            var manifestError = await WriteManifestAsync(args, manifest, read.Content!, kept, AgentSkillBundle.Version, cancellationToken);
            return new AgentSkillsInstallReport(null,
                manifestError is null ? null : $"{AgentSkillsManifest.FilePath} could not be updated ({manifestError}); the next pass records the files again.",
                results);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Retiring the GrayMoon skills of the Workspace repository failed. WorkspaceId={WorkspaceId}", workspaceId);
            return AgentSkillsInstallReport.Fail("The GrayMoon skills in the Workspace repository could not be retired: " + ex.Message);
        }
    }

    /// <summary>
    /// Removes GrayMoon's skills (the "AI agent skills" switch turned off): each file the manifest records is deleted
    /// only while it still has the bytes GrayMoon wrote. A file a person changed is kept and is no longer GrayMoon's.
    /// The manifest is deleted when nothing is left in it, otherwise rewritten. Nothing is staged or committed.
    /// </summary>
    public async Task<AgentSkillsInstallReport> RemoveAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            var (args, skip) = await PrepareAsync(workspaceId, cancellationToken);
            if (skip is not null)
                return AgentSkillsInstallReport.Skip(skip);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, AgentSkillsManifest.FilePath, cancellationToken);
            if (read.Error is not null)
                return AgentSkillsInstallReport.Fail(read.Error);
            if (!read.Found)
                return new AgentSkillsInstallReport(null, null, []);
            var (manifest, parseError) = AgentSkillsManifest.Parse(read.Content);
            if (manifest is null)
                return AgentSkillsInstallReport.Fail(parseError!);

            var kept = new List<AgentSkillsManifestEntry>();
            var results = new List<AgentSkillFileResult>();
            foreach (var entry in manifest.Entries)
            {
                var removed = await RemoveRecordedAsync(args, entry, cancellationToken);
                if (removed.Outcome == AgentSkillFileOutcome.RemoveFailed)
                    kept.Add(entry);
                results.Add(removed);
            }

            var manifestError = await WriteManifestAsync(args, manifest, read.Content!, kept, manifest.Bundle ?? AgentSkillBundle.Version, cancellationToken);
            return new AgentSkillsInstallReport(null,
                manifestError is null ? null : $"{AgentSkillsManifest.FilePath} could not be updated ({manifestError}).",
                results);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Removing the GrayMoon skills failed. WorkspaceId={WorkspaceId}", workspaceId);
            return AgentSkillsInstallReport.Fail("The GrayMoon skills could not be removed: " + ex.Message);
        }
    }

    /// <summary>
    /// Deletes the manifest when it records nothing and holds no foreign entry, otherwise rewrites it with
    /// <paramref name="kept"/>; in both cases only while it still has the bytes read. Null, or why it failed.
    /// </summary>
    private async Task<string?> WriteManifestAsync(WorkerWorkspaceArgs args, AgentSkillsManifest manifest, string existing,
        IReadOnlyList<AgentSkillsManifestEntry> kept, int bundle, CancellationToken cancellationToken)
    {
        var existingSha = AgentSkillBundle.Hash(existing);
        if (kept.Count == 0 && !manifest.HasForeignEntries)
        {
            var deleted = await WorkspaceRepositoryFileAccess.DeleteConditionalAsync(
                workerBridge, args, AgentSkillsManifest.FilePath, existingSha, cancellationToken);
            return deleted.Error ?? (deleted.Conflict ? "it changed meanwhile" : null);
        }

        var content = manifest.Serialize(bundle, kept);
        if (string.Equals(content, existing, StringComparison.Ordinal))
            return null;
        var written = await WorkspaceRepositoryFileAccess.WriteConditionalAsync(
            workerBridge, args, AgentSkillsManifest.FilePath, content, existingSha, cancellationToken);
        return written.Error ?? (written.Conflict ? "it changed meanwhile" : null);
    }

    /// <summary>
    /// Deletes one recorded file while it still has the bytes GrayMoon wrote (or those with only other line endings).
    /// Removed: gone. KeptChanged: a person changed it, so it is theirs and leaves the manifest. RemoveFailed: still recorded.
    /// </summary>
    private async Task<AgentSkillFileResult> RemoveRecordedAsync(WorkerWorkspaceArgs args, AgentSkillsManifestEntry entry, CancellationToken cancellationToken)
    {
        var delete = await WorkspaceRepositoryFileAccess.DeleteConditionalAsync(
            workerBridge, args, entry.Path, entry.Sha256, cancellationToken);
        if (delete.Conflict && delete.CurrentSha256 is { } currentSha
            && await HasRecordedTextAsync(args, entry, cancellationToken))
        {
            // Only the line endings differ (a checkout with core.autocrlf): nobody changed it. Delete it while it
            // still has the bytes just seen, so a change made meanwhile is still kept.
            delete = await WorkspaceRepositoryFileAccess.DeleteConditionalAsync(
                workerBridge, args, entry.Path, currentSha, cancellationToken);
        }

        if (delete.Error is not null)
            return new(entry.Path, AgentSkillFileOutcome.RemoveFailed, delete.Error);
        return delete.Conflict
            ? new(entry.Path, AgentSkillFileOutcome.KeptChanged)
            : new(entry.Path, AgentSkillFileOutcome.Removed);
    }

    private async Task<bool> HasRecordedTextAsync(WorkerWorkspaceArgs args, AgentSkillsManifestEntry entry, CancellationToken cancellationToken)
    {
        var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, entry.Path, cancellationToken);
        return read is { Found: true, Content: { } content }
               && AgentSkillBundle.Hash(content.Replace("\r\n", "\n", StringComparison.Ordinal)) == entry.Sha256;
    }

    /// <summary>The Worker arguments of the Workspace repository root checkout, or why no skill file may be touched now.</summary>
    private async Task<(WorkerWorkspaceArgs Args, string? Skip)> PrepareAsync(int workspaceId, CancellationToken cancellationToken)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return (default!, unavailable);

        var contextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        if (coordinator.IsWorkspaceStructurallyBusy(workspaceId) || coordinator.IsContextBusy(contextId))
            return (default!, BusyMessage);

        var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        if (args.WorkspaceRepositoryName is null)
            return (args, WorkspaceManifestService.McpNeedsWorkspaceRepositoryMessage);
        if (await IsOnTagAsync(workspaceId, contextId, cancellationToken))
            return (args, TagMessage);
        return (args, null);
    }

    private async Task<bool> IsOnTagAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .AnyAsync(s => s.WorkspaceFeatureContextId == contextId.Value
                           && s.WorkspaceRepository != null
                           && s.WorkspaceRepository.WorkspaceId == workspaceId
                           && s.WorkspaceRepository.Role == WorkspaceRepositoryRole.Workspace
                           && s.CheckedOutTag != null, cancellationToken);
    }
}
