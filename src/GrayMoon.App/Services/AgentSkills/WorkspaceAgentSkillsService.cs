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
                             or AgentSkillFileOutcome.Deleted or AgentSkillFileOutcome.Failed)
            .Select(f => f.Outcome switch
            {
                AgentSkillFileOutcome.KeptChanged => $"GrayMoon skill {f.Path} was changed in the repository; your version was kept.",
                AgentSkillFileOutcome.KeptUnowned => $"{f.Path} already exists and is not GrayMoon's; it was kept.",
                AgentSkillFileOutcome.Deleted => $"GrayMoon skill {f.Path} was deleted; it was not put back.",
                _ => $"GrayMoon skill {f.Path} could not be written: {f.Detail}",
            })
            .Concat(Error is null ? [] : [Error])
            .ToList();
}

/// <summary>
/// Installs and updates GrayMoon's own agent skills (plan 6.2) in the Workspace repository root checkout, through
/// the Worker's compare-and-swap file write. A file is created only where nothing is, and replaced only while it
/// still has the bytes GrayMoon wrote; a changed, deleted or foreign file is kept and reported. The ownership
/// manifest is written last, only when it changes. Nothing is staged or committed: the files show in Git Changes.
/// Feature worktrees get the files through their branch, never from here.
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

    public async Task<AgentSkillsInstallReport> InstallAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        try
        {
            if (workerBridge.GetUnavailableReason() is { } unavailable)
                return AgentSkillsInstallReport.Skip(unavailable);

            var contextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
            if (coordinator.IsWorkspaceStructurallyBusy(workspaceId) || coordinator.IsContextBusy(contextId))
                return AgentSkillsInstallReport.Skip(BusyMessage);

            var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                return AgentSkillsInstallReport.Skip(WorkspaceManifestService.McpNeedsWorkspaceRepositoryMessage);
            if (await IsOnTagAsync(workspaceId, contextId, cancellationToken))
                return AgentSkillsInstallReport.Skip(TagMessage);

            var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, AgentSkillsManifest.FilePath, cancellationToken);
            if (read.Error is not null)
                return AgentSkillsInstallReport.Fail(read.Error);
            var (manifest, parseError) = AgentSkillsManifest.Parse(read.Found ? read.Content : null);
            if (manifest is null)
                return AgentSkillsInstallReport.Fail(parseError!);
            if (manifest.Bundle > AgentSkillBundle.Version)
                return AgentSkillsInstallReport.Skip(NewerBundleMessage);

            var recorded = manifest.Entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
            var owned = new Dictionary<string, AgentSkillsManifestEntry>(recorded, StringComparer.Ordinal);
            var results = new List<AgentSkillFileResult>();
            foreach (var file in AgentSkillBundle.Files())
            {
                recorded.TryGetValue(file.Path, out var previous);
                if (previous is not null && previous.Sha256 == file.Sha256)
                {
                    // Current as recorded: no read, no write (a person's later edit or deletion is theirs).
                    results.Add(new(file.Path, AgentSkillFileOutcome.Unchanged));
                    continue;
                }

                var write = await WorkspaceRepositoryFileAccess.WriteConditionalAsync(
                    workerBridge, args, file.Path, file.Content, expectedSha256: previous?.Sha256, cancellationToken);
                var entry = new AgentSkillsManifestEntry(file.Path, file.Template, file.Projection, file.Sha256);
                if (write.Error is not null)
                {
                    results.Add(new(file.Path, AgentSkillFileOutcome.Failed, write.Error));
                }
                else if (write.Written)
                {
                    owned[file.Path] = entry;
                    results.Add(new(file.Path, previous is null ? AgentSkillFileOutcome.Installed : AgentSkillFileOutcome.Updated));
                }
                else if (!write.Conflict)
                {
                    // The bytes are already the wanted ones. Ours when recorded; an identical foreign file stays foreign.
                    if (previous is not null)
                        owned[file.Path] = entry;
                    results.Add(new(file.Path, previous is null ? AgentSkillFileOutcome.KeptUnowned : AgentSkillFileOutcome.Unchanged));
                }
                else if (write.CurrentSha256 is null)
                {
                    results.Add(new(file.Path, AgentSkillFileOutcome.Deleted));
                }
                else
                {
                    results.Add(new(file.Path, previous is null ? AgentSkillFileOutcome.KeptUnowned : AgentSkillFileOutcome.KeptChanged));
                }
            }

            var content = manifest.Serialize(AgentSkillBundle.Version, owned.Values);
            var existing = read.Found ? read.Content : null;
            if (!string.Equals(content, existing, StringComparison.Ordinal))
            {
                var written = await WorkspaceRepositoryFileAccess.WriteConditionalAsync(
                    workerBridge, args, AgentSkillsManifest.FilePath, content,
                    expectedSha256: existing is null ? null : AgentSkillBundle.Hash(existing), cancellationToken);
                if (written.Error is not null || written.Conflict)
                {
                    return new AgentSkillsInstallReport(null,
                        $"{AgentSkillsManifest.FilePath} could not be written ({written.Error ?? "it changed meanwhile"}); the next update records the files again.",
                        results);
                }
            }

            return new AgentSkillsInstallReport(null, null, results);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Installing the GrayMoon skills failed. WorkspaceId={WorkspaceId}", workspaceId);
            return AgentSkillsInstallReport.Fail("The GrayMoon skills could not be installed: " + ex.Message);
        }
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
