using System.Text.Json;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Common.Manifest;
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
public sealed record McpWorkspaceStatus(bool? Switch, bool HasWorkspaceRepository, IReadOnlyList<McpClientFileStatus> Files, bool AgentSkills = true)
{
    /// <summary>The shared value, this computer's override and the effective result; null without a Workspace repository.</summary>
    public WorkspaceSwitchSetting? Setting { get; init; }
}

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
    GrayMoon.App.Services.AgentSkills.WorkspaceAgentSkillsService? skills = null,
    GrayMoon.App.Services.AgentSkills.AgentIntegrationStateStore? integration = null)
{
    public const string ContextFilePath = ".graymoon/context.json";
    private const string ContextFolderIgnorePath = ".graymoon/.gitignore";
    private const string ContextFolderIgnoreContent = "*\n";

    private static readonly JsonSerializerOptions ContextJsonOptions = new() { WriteIndented = true, IndentSize = 2 };

    public async Task<McpWorkspaceStatus> GetStatusAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var setting = await manifestService.GetMcpSettingAsync(workspaceId, cancellationToken);
        var value = setting?.Effective.Value;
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

        return new McpWorkspaceStatus(value, true, files, await IsAgentSkillsEnabledAsync(workspaceId, cancellationToken)) { Setting = setting };
    }

    /// <summary>
    /// Turns the management of the legacy skill copies in the Workspace repository on or off: the <c>agentSkills</c>
    /// switch in graymoon.json, then the files. While "Let AI agents use GrayMoon" is on, on retires the copies whose
    /// user-level replacement GrayMoon Desktop installed, and off removes every copy nobody has changed; while it is off
    /// only the switch is written. GrayMoon writes no skill into a Workspace repository any more. Returns the problems, empty when all went well.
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
            ? await skills.MigrateAsync(workspaceId, await ReplacedTargetsAsync(cancellationToken), cancellationToken)
            : await skills.RemoveAsync(workspaceId, cancellationToken);
        var problems = report.Notices().ToList();
        if (report.Skipped is { } skipped)
            problems.Add((enabled ? "GrayMoon skills in the Workspace repository were not checked: " : "GrayMoon skills were not removed: ") + skipped);
        return problems;
    }

    private async Task<IReadOnlySet<string>> ReplacedTargetsAsync(CancellationToken cancellationToken) =>
        integration is null ? new HashSet<string>(StringComparer.Ordinal) : await integration.GetReplacedTargetsAsync(cancellationToken);

    /// <summary>This computer's copy of <c>agentSkills</c>, as <see cref="IWorkspaceManifestService.GetMcpSwitchAsync"/> last stored it.</summary>
    private async Task<bool> IsAgentSkillsEnabledAsync(int workspaceId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).Select(w => w.AgentSkillsEnabled).SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The team action: turns the shared switch in graymoon.json on or off and brings the tracked client files in step.
    /// This computer's override (graymoon.local.json) still wins, so the agent access of this computer follows the
    /// effective value. Returns the problems, empty when all went well.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetEnabledAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return [unavailable];

        var stored = await manifestService.SetMcpEnabledAsync(workspaceId, enabled, cancellationToken);
        if (!stored.Success)
            return [stored.Error ?? "The Workspace definition could not be written."];

        var problems = new List<string>();
        problems.AddRange(await ApplyClientFilesAsync(workspaceId, enabled, cancellationToken));
        var effective = await manifestService.GetMcpSwitchAsync(workspaceId, cancellationToken);
        if (enabled && effective != true)
            problems.Add(OverriddenOffMessage);
        else if (!enabled && effective == true)
            problems.Add(OverriddenOnMessage);

        if (effective == true)
            problems.AddRange(await TurnOnHereAsync(workspaceId, cancellationToken));

        return problems;
    }

    internal const string OverriddenOffMessage =
        "Saved for the team. This computer's setting keeps AI agents off here; choose Use shared to follow the team.";

    internal const string OverriddenOnMessage =
        "Saved for the team. This computer's setting keeps AI agents on here; choose Use shared to follow the team.";

    internal const string NoClientEntriesMessage =
        "The project files of the AI tools in the Workspace repository do not list GrayMoon. Save for the team to add them, or register GrayMoon in your AI tool yourself.";

    /// <summary>
    /// This computer only: writes <c>mcp</c> in graymoon.local.json (null removes the override, so the shared value
    /// applies), then the context files, skills and agent endpoint when the result is on. Never writes a tracked file
    /// of a client: when they do not list GrayMoon, says so. Returns the problems, empty when all went well.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetLocalAsync(int workspaceId, bool? enabled, CancellationToken cancellationToken = default)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return [unavailable];

        var stored = await manifestService.SetMcpLocalAsync(workspaceId, enabled, cancellationToken);
        if (!stored.Success)
            return [stored.Error ?? "This computer's settings could not be written."];

        if (await manifestService.GetMcpSwitchAsync(workspaceId, cancellationToken) != true)
            return [];

        var problems = new List<string>();
        var status = await GetStatusAsync(workspaceId, cancellationToken);
        if (status.Files.Count > 0 && status.Files.All(file => file.State != McpClientFileState.Current))
            problems.Add(NoClientEntriesMessage);
        problems.AddRange(await TurnOnHereAsync(workspaceId, cancellationToken));
        return problems;
    }

    /// <summary>What an effective "on" needs on this computer: context files, GrayMoon's skills (unless switched off) and the agent endpoint.</summary>
    private async Task<IReadOnlyList<string>> TurnOnHereAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        problems.AddRange(await WriteContextFilesAsync(workspaceId, cancellationToken));
        // The caller has just read the switch, which refreshed the stored agentSkills copy from graymoon.json.
        if (skills is not null && await IsAgentSkillsEnabledAsync(workspaceId, cancellationToken))
        {
            // GrayMoon Desktop installs the skills for the user; here only the legacy Workspace copies are retired
            // where their replacement is installed (AgentSkillsUpdater does the same at each trigger).
            var report = await skills.MigrateAsync(workspaceId, await ReplacedTargetsAsync(cancellationToken), cancellationToken);
            problems.AddRange(report.Notices());
            if (report.Skipped is { } skipped)
                problems.Add("GrayMoon skills in the Workspace repository were not checked: " + skipped);
        }

        if (!accessState.Enabled)
            await accessState.SetEnabledAsync(true);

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
