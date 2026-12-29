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

/// <summary>What "Let AI agents use GrayMoon" looks like for one Workspace.</summary>
/// <param name="Switch">The effective <c>mcp</c> value on this computer; null when not set or unreadable.</param>
/// <param name="HasWorkspaceRepository">False when the Workspace has no Workspace repository, so nothing can be stored.</param>
public sealed record McpWorkspaceStatus(bool? Switch, bool HasWorkspaceRepository)
{
    /// <summary>The shared value, this computer's override and the effective result; null without a Workspace repository or when it could not be read.</summary>
    public WorkspaceSwitchSetting? Setting { get; init; }

    /// <summary>The setting could not be read, which is not the same as off.</summary>
    public bool ReadFailed => HasWorkspaceRepository && Setting is null;
}

/// <summary>
/// Turns "Let AI agents use GrayMoon" on or off for one Workspace on this computer: <c>mcp</c> in graymoon.local.json, and
/// <c>.graymoon/context.json</c> in each context root. Turning it on also turns on the agent endpoint of this
/// installation. Writes no file Git tracks; <see cref="Components.AiOperations.McpClientConnector"/> makes the AI clients see GrayMoon.
/// </summary>
public sealed class McpWorkspaceSetup(
    IWorkspaceManifestService manifestService,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkerBridge workerBridge,
    McpAccessState accessState,
    IDbContextFactory<AppDbContext> dbContextFactory,
    ILogger<McpWorkspaceSetup> logger)
{
    public const string ContextFilePath = ".graymoon/context.json";
    private const string ContextFolderIgnorePath = ".graymoon/.gitignore";
    private const string ContextFolderIgnoreContent = "*\n";

    private static readonly JsonSerializerOptions ContextJsonOptions = new() { WriteIndented = true, IndentSize = 2 };

    public async Task<McpWorkspaceStatus> GetStatusAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var setting = await manifestService.GetMcpSettingAsync(workspaceId, cancellationToken);
        var args = await SpecialArgsAsync(workspaceId, cancellationToken);
        if (args.WorkspaceRepositoryName is null)
            return new McpWorkspaceStatus(null, false);

        return new McpWorkspaceStatus(setting?.Effective.Value, true) { Setting = setting };
    }

    internal const string SettingUnreadableMessage =
        "The choice was saved, but graymoon.json could not be read, so whether AI agents can use GrayMoon here is not known.";

    /// <summary>
    /// Writes the choice into graymoon.local.json, always as an explicit value so a later change of graymoon.json never
    /// flips it, then the context files and the agent endpoint when the result is on. Returns the problems, empty when
    /// all went well.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetLocalAsync(int workspaceId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (workerBridge.GetUnavailableReason() is { } unavailable)
            return [unavailable];

        var stored = await manifestService.SetMcpLocalAsync(workspaceId, enabled, cancellationToken);
        if (!stored.Success)
            return [stored.Error ?? "This computer's settings could not be written."];

        var setting = await manifestService.GetMcpSettingAsync(workspaceId, cancellationToken);
        if (setting is null)
            return [SettingUnreadableMessage];

        return setting.Effective.Value == true ? await TurnOnHereAsync(workspaceId, cancellationToken) : [];
    }

    /// <summary>What an effective "on" needs on this computer: context files and the agent endpoint.</summary>
    private async Task<IReadOnlyList<string>> TurnOnHereAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        problems.AddRange(await WriteContextFilesAsync(workspaceId, cancellationToken));
        if (problems.Count > 0)
            logger.LogWarning("AI agent context files of Workspace {WorkspaceId}: {Problems}", workspaceId, string.Join(" | ", problems));
        if (!accessState.Enabled)
            await accessState.SetEnabledAsync(true);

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
                            || (c.WorkspaceFeature != null
                                && c.WorkspaceFeature.LifecycleState != WorkspaceFeatureLifecycleState.Removing
                                && c.WorkspaceFeature.LifecycleState != WorkspaceFeatureLifecycleState.CreatingScoped)))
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
