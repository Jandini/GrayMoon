using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Mcp;

/// <summary>The state of one client's project file in the Workspace repository.</summary>
public enum McpClientFileState
{
    Missing,
    Current,
    Outdated,
    Unreadable,
}

public sealed record McpClientFileStatus(McpClientInfo Client, string Path, McpClientFileState State);

/// <summary>What "Let AI agents use GrayMoon" looks like for one Workspace.</summary>
/// <param name="Switch">The <c>mcp</c> value of graymoon.json; null when absent or unreadable.</param>
/// <param name="HasWorkspaceRepository">False when the Workspace has no Workspace repository, so nothing can be stored.</param>
/// <param name="AgentSkills">The <c>agentSkills</c> value of graymoon.json; true when absent.</param>
public sealed record McpWorkspaceStatus(bool? Switch, bool HasWorkspaceRepository, IReadOnlyList<McpClientFileStatus> Files, bool AgentSkills = true);

/// <summary>
/// Turns "Let AI agents use GrayMoon" on or off for one Workspace (design, "Client setup"): the <c>mcp</c> switch in
/// graymoon.json, the <c>graymoon</c> entry in each client's project file in the Workspace repository, and
/// <c>.graymoon/context.json</c> in each context root. Turning it on also turns on the agent endpoint of this
/// installation. Never runs a client's own "mcp add" and never writes a token: the files name only an environment
/// variable. Every step reports its outcome; one that fails is named, and the others still run.
/// </summary>
public sealed class McpWorkspaceSetup(
    IWorkspaceManifestService manifestService,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkerBridge workerBridge,
    McpAccessState accessState,
    IDbContextFactory<AppDbContext> dbContextFactory,
    ILogger<McpWorkspaceSetup> logger,
    GrayMoon.App.Services.AgentSkills.WorkspaceAgentSkillsService? skills = null)
{
    public const string ContextFilePath = ".graymoon/context.json";
    private const string ContextFolderIgnorePath = ".graymoon/.gitignore";
    private const string ContextFolderIgnoreContent = "*\n";

    private static readonly JsonSerializerOptions ContextJsonOptions = new() { WriteIndented = true, IndentSize = 2 };

    public async Task<McpWorkspaceStatus> GetStatusAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var value = await manifestService.GetMcpSwitchAsync(workspaceId, cancellationToken);
        var args = await SpecialArgsAsync(workspaceId, cancellationToken);
        if (args.WorkspaceRepositoryName is null)
            return new McpWorkspaceStatus(null, false, []);

        var files = new List<McpClientFileStatus>();
        foreach (var file in McpClientConfigFiles.All)
        {
            var client = McpClients.Find(file.ClientId)!;
            var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, file.Path, cancellationToken);
            var state = read.Error is not null ? McpClientFileState.Unreadable
                : !read.Found ? McpClientFileState.Missing
                : McpClientConfigFiles.Apply(file, read.Content, enabled: true) switch
                {
                    { Error: not null } => McpClientFileState.Unreadable,
                    { Content: null } => McpClientFileState.Current,
                    _ => McpClientFileState.Outdated,
                };
            files.Add(new McpClientFileStatus(client, file.Path, state));
        }

        return new McpWorkspaceStatus(value, true, files, await IsAgentSkillsEnabledAsync(workspaceId, cancellationToken));
    }

    /// <summary>
    /// Turns GrayMoon's own agent skills on or off for one Workspace: the <c>agentSkills</c> switch in graymoon.json, then
    /// the skill files. While "Let AI agents use GrayMoon" is on, on installs them and off removes every one nobody has
    /// changed; while it is off only the switch is written. Returns the problems, empty when all went well.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetAgentSkillsEnabledAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return [unavailable];

        var stored = await manifestService.SetAgentSkillsEnabledAsync(workspaceId, enabled, cancellationToken);
        if (!stored.Success)
            return [stored.Error ?? "The Workspace definition could not be written."];

        if (skills is null || await manifestService.GetMcpSwitchAsync(workspaceId, cancellationToken) != true)
            return [];

        var report = enabled
            ? await skills.InstallAsync(workspaceId, cancellationToken)
            : await skills.RemoveAsync(workspaceId, cancellationToken);
        var problems = report.Notices().ToList();
        if (report.Skipped is { } skipped)
            problems.Add((enabled ? "GrayMoon skills were not installed: " : "GrayMoon skills were not removed: ") + skipped);
        return problems;
    }

    /// <summary>This computer's copy of <c>agentSkills</c>, as <see cref="IWorkspaceManifestService.GetMcpSwitchAsync"/> last stored it.</summary>
    private async Task<bool> IsAgentSkillsEnabledAsync(int workspaceId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).Select(w => w.AgentSkillsEnabled).SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>Turns the Workspace's switch on or off and brings the files in step. Returns the problems, empty when all went well.</summary>
    public async Task<IReadOnlyList<string>> SetEnabledAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return [unavailable];

        var stored = await manifestService.SetMcpEnabledAsync(workspaceId, enabled, cancellationToken);
        if (!stored.Success)
            return [stored.Error ?? "The Workspace definition could not be written."];

        var problems = new List<string>();
        problems.AddRange(await ApplyClientFilesAsync(workspaceId, enabled, cancellationToken));
        if (enabled)
        {
            problems.AddRange(await WriteContextFilesAsync(workspaceId, cancellationToken));
            // Reading the switch refreshes the stored agentSkills copy from graymoon.json (a failed read keeps the copy).
            if (skills is not null)
                await manifestService.GetMcpSwitchAsync(workspaceId, cancellationToken);
            if (skills is not null && await IsAgentSkillsEnabledAsync(workspaceId, cancellationToken))
            {
                // Turning it on installs GrayMoon's own skills once (unless the skills switch is off); later releases
                // update them (AgentSkillsUpdater).
                var report = await skills.InstallAsync(workspaceId, cancellationToken);
                problems.AddRange(report.Notices());
                if (report.Skipped is { } skipped)
                    problems.Add("GrayMoon skills were not installed: " + skipped);
            }

            if (!accessState.Enabled)
                await accessState.SetEnabledAsync(true);
        }

        return problems;
    }

    /// <summary>Adds or removes the <c>graymoon</c> entry in every client's project file of the Workspace repository.</summary>
    public async Task<IReadOnlyList<string>> ApplyClientFilesAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default)
    {
        var args = await SpecialArgsAsync(workspaceId, cancellationToken);
        if (args.WorkspaceRepositoryName is null)
            return [WorkspaceManifestService.McpNeedsWorkspaceRepositoryMessage];

        var problems = new List<string>();
        foreach (var file in McpClientConfigFiles.All)
        {
            var read = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, file.Path, cancellationToken);
            if (read.Error is not null)
            {
                problems.Add($"Could not read {file.Path}: {read.Error}");
                continue;
            }

            var merge = McpClientConfigFiles.Apply(file, read.Found ? read.Content : null, enabled);
            if (merge.Error is not null)
            {
                problems.Add(merge.Error);
                continue;
            }

            if (merge.Content is null)
                continue;
            var written = await WorkspaceRepositoryFileAccess.WriteAsync(workerBridge, args, file.Path, merge.Content, cancellationToken);
            if (!written.Success)
                problems.Add($"Could not write {file.Path}: {written.Error}");
        }

        if (problems.Count > 0)
            logger.LogWarning("MCP client files of Workspace {WorkspaceId}: {Problems}", workspaceId, string.Join(" | ", problems));
        return problems;
    }

    /// <summary>
    /// Writes <c>.graymoon/context.json</c> (ids and names, nothing secret) in the root of the special Workspace and of
    /// each Feature that has a Workspace repository checkout, and keeps that folder ignored by Git.
    /// </summary>
    public async Task<IReadOnlyList<string>> WriteContextFilesAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspaceName = await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).Select(w => w.Name).SingleAsync(cancellationToken);
        var contexts = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId
                        && (c.Kind == WorkspaceFeatureContextKind.Workspace
                            || (c.WorkspaceFeature != null && c.WorkspaceFeature.LifecycleState != WorkspaceFeatureLifecycleState.Removing)))
            .Select(c => new { c.WorkspaceFeatureContextId, c.Kind, FeatureName = c.WorkspaceFeature != null ? c.WorkspaceFeature.Name : null })
            .ToListAsync(cancellationToken);

        var problems = new List<string>();
        foreach (var context in contexts)
        {
            var args = await pathResolver.GetWorkerArgsAsync(new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId), cancellationToken);
            if (args.WorkspaceRepositoryName is null)
                continue;

            var content = JsonSerializer.Serialize(new McpContextFile(
                1,
                McpClients.ServerName,
                workspaceId,
                workspaceName,
                context.WorkspaceFeatureContextId,
                context.Kind == WorkspaceFeatureContextKind.Workspace ? "workspace" : "feature",
                context.FeatureName), ContextJsonOptions).Replace("\r\n", "\n") + "\n";

            var ignore = await WorkspaceRepositoryFileAccess.ReadAsync(workerBridge, args, ContextFolderIgnorePath, cancellationToken);
            if (ignore.Error is null && !ignore.Found)
                await WorkspaceRepositoryFileAccess.WriteAsync(workerBridge, args, ContextFolderIgnorePath, ContextFolderIgnoreContent, cancellationToken);

            var written = await WorkspaceRepositoryFileAccess.WriteAsync(workerBridge, args, ContextFilePath, content, cancellationToken);
            if (!written.Success)
                problems.Add($"Could not write {ContextFilePath} for {context.FeatureName ?? workspaceName}: {written.Error}");
        }

        return problems;
    }

    private async Task<WorkerWorkspaceArgs> SpecialArgsAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var contextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        return await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
    }

    private sealed record McpContextFile(
        [property: System.Text.Json.Serialization.JsonPropertyName("version")] int Version,
        [property: System.Text.Json.Serialization.JsonPropertyName("server")] string Server,
        [property: System.Text.Json.Serialization.JsonPropertyName("workspaceId")] int WorkspaceId,
        [property: System.Text.Json.Serialization.JsonPropertyName("workspaceName")] string WorkspaceName,
        [property: System.Text.Json.Serialization.JsonPropertyName("contextId")] int ContextId,
        [property: System.Text.Json.Serialization.JsonPropertyName("kind")] string Kind,
        [property: System.Text.Json.Serialization.JsonPropertyName("featureName"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? FeatureName);
}
